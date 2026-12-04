using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Battleship.Core.Network;

namespace Battleship.Core.Tests
{
    public class MqttLobbyTests
    {
        [Fact]
        public async Task DiscoveryListsHostsForExistingAndLateClientsWithTheSameUsername()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Player");
            var observer = group.Create("Player");
            await host.Service.ConnectLobbyAsync();
            await observer.Service.ConnectLobbyAsync();

            Assert.Empty(observer.Service.Sessions);
            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);

            var lateObserver = group.Create("Player");
            await lateObserver.Service.ConnectLobbyAsync();
            await Eventually(() => lateObserver.Service.Sessions.Count == 1);

            Assert.Equal("Player", observer.Service.Sessions[0].HostName);
            Assert.Equal(observer.Service.Sessions[0].SessionId, lateObserver.Service.Sessions[0].SessionId);
            Assert.Empty(host.Service.Sessions);
            Assert.Equal(3, group.Broker.ClientIds.Distinct().Count());
            Assert.All(group.Broker.ClientIds, id => Assert.InRange(id.Length, 1, 23));
        }

        [Fact]
        public async Task CompetingJoinersCannotReplaceTheAcceptedPeer()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var first = group.Create("First");
            var second = group.Create("Second");
            await Connect(host, first, second);
            await host.Service.HostAsync();
            await Eventually(() => first.Service.Sessions.Count == 1 && second.Service.Sessions.Count == 1);
            int joined = 0;
            host.Service.PeerJoined += () => Interlocked.Increment(ref joined);

            Task<Exception?> firstJoin = Record.ExceptionAsync(() => first.Service.JoinAsync(first.Service.Sessions[0]));
            Task<Exception?> secondJoin = Record.ExceptionAsync(() => second.Service.JoinAsync(second.Service.Sessions[0]));
            Exception?[] results = await Task.WhenAll(firstJoin, secondJoin).WaitAsync(TimeSpan.FromSeconds(4));

            Assert.Single(results, result => result == null);
            Assert.Single(results, result => result != null);
            var winner = results[0] == null ? first : second;
            var loser = results[0] == null ? second : first;
            await winner.Service.Send(PacketCategory.CONNECT, "Winner");
            await Eventually(() => host.Service.IsPaired && Volatile.Read(ref joined) == 1);
            await Eventually(() => loser.Service.Sessions.Count == 0);

            string? received = null;
            host.Service.OnDataReceived += (category, data) =>
            {
                if (category == PacketCategory.MESSAGE)
                    received = data;
            };
            await winner.Service.Send(PacketCategory.MESSAGE, "1,still the accepted peer");
            await Eventually(() => received != null);

            Assert.Equal("1,still the accepted peer", received);
            Assert.Equal(1, joined);
            Assert.False(loser.Service.IsPaired);
        }

        [Fact]
        public async Task WithdrawAndDisconnectRemoveOffersAndRehostingCreatesANewSession()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var observer = group.Create("Observer");
            await Connect(host, observer);
            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);
            string originalSession = observer.Service.Sessions[0].SessionId;

            await host.Service.StopHostingAsync();
            await Eventually(() => observer.Service.Sessions.Count == 0);
            Assert.False(host.Service.IsHosting);

            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);
            Assert.NotEqual(originalSession, observer.Service.Sessions[0].SessionId);

            await host.Service.Disconnect();
            await Eventually(() => observer.Service.Sessions.Count == 0);
        }

        [Fact]
        public async Task MissingHeartbeatsExpireAnOffer()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var observer = group.Create("Observer");
            await Connect(host, observer);
            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);

            host.Connection.DropPublishedMessages = true;
            await Eventually(() => observer.Service.Sessions.Count == 0);
        }

        [Fact]
        public async Task BrokerConnectionLossClearsDiscoveryAndNotifiesOnce()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var observer = group.Create("Observer");
            await Connect(host, observer);
            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);
            int lost = 0;
            observer.Service.ConnectionLost += () => Interlocked.Increment(ref lost);

            observer.Connection.LoseConnection();
            observer.Connection.LoseConnection();

            Assert.Empty(observer.Service.Sessions);
            Assert.False(observer.Service.IsHosting);
            Assert.False(observer.Service.IsPaired);
            Assert.Equal(1, lost);
        }

        [Fact]
        public async Task AnUnfinishedJoinReleasesTheHostForAnotherPlayer()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var abandoned = group.Create("Abandoned");
            var next = group.Create("Next");
            await Connect(host, abandoned, next);
            await host.Service.HostAsync();
            await Eventually(() => abandoned.Service.Sessions.Count == 1 && next.Service.Sessions.Count == 1);

            await abandoned.Service.JoinAsync(abandoned.Service.Sessions[0]);
            await Eventually(() => next.Service.Sessions.Count == 0);
            Assert.False(host.Service.IsPaired);
            await Eventually(() => next.Service.Sessions.Count == 1);

            await next.Service.JoinAsync(next.Service.Sessions[0]);
            await next.Service.Send(PacketCategory.CONNECT, "Next");
            await Eventually(() => host.Service.IsPaired);
        }

        [Fact]
        public async Task CancelledJoinStopsWaitingAndDoesNotPairTheClient()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var guest = group.Create("Guest");
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);
            host.Connection.DropPublishedMessages = true;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => guest.Service.JoinAsync(guest.Service.Sessions[0], cancellation.Token));

            Assert.False(guest.Service.IsPaired);
        }

        [Fact]
        public async Task MalformedMessagesAndReplayedGamePacketsDoNotReachTheGame()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var guest = group.Create("Guest");
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);
            group.Broker.Inject("battelship/lobby/v2/discovery", "{invalid json");
            foreach (string topic in host.Connection.Subscriptions.Where(topic => !topic.Contains('#') && !topic.Contains('+')))
                group.Broker.Inject(topic, "null");
            await guest.Service.JoinAsync(guest.Service.Sessions[0]);
            await guest.Service.Send(PacketCategory.CONNECT, "Guest");
            await Eventually(() => host.Service.IsPaired);
            var received = new ConcurrentQueue<string>();
            host.Service.OnDataReceived += (category, data) =>
            {
                if (category == PacketCategory.MESSAGE)
                    received.Enqueue(data);
            };

            await guest.Service.Send(PacketCategory.MESSAGE, "1,original");
            await Eventually(() => received.Count == 1);
            PublishedMessage packet = guest.Connection.Published.Last(message => message.Topic.Contains("/games/"));
            group.Broker.Inject(packet.Topic, packet.Payload);
            JsonNode tampered = JsonNode.Parse(packet.Payload)!;
            tampered["Sequence"] = tampered["Sequence"]!.GetValue<long>() + 1;
            byte[] ciphertext = Convert.FromBase64String(tampered["Ciphertext"]!.GetValue<string>());
            ciphertext[0] ^= 1;
            tampered["Ciphertext"] = Convert.ToBase64String(ciphertext);
            group.Broker.Inject(packet.Topic, tampered.ToJsonString());
            group.Broker.Inject(packet.Topic, "{invalid encrypted packet");
            group.Broker.Inject(packet.Topic[..packet.Topic.LastIndexOf('/')] + "/UnknownCategory", packet.Payload);
            await guest.Service.Send(PacketCategory.MESSAGE, "2,after invalid messages");
            await Eventually(() => received.Count >= 2);

            Assert.Equal(new[] { "1,original", "2,after invalid messages" }, received.ToArray());
            Assert.DoesNotContain("original", packet.Payload);
        }

        [Fact]
        public async Task ParallelSessionsKeepBidirectionalGameTrafficIsolated()
        {
            await using var group = new LobbyGroup();
            var hostA = group.Create("Host A");
            var guestA = group.Create("Guest A");
            var hostB = group.Create("Host B");
            var guestB = group.Create("Guest B");
            await Connect(hostA, guestA, hostB, guestB);
            await hostA.Service.HostAsync();
            await hostB.Service.HostAsync();
            await Eventually(() => guestA.Service.Sessions.Count == 2 && guestB.Service.Sessions.Count == 2);
            OnlineSession sessionA = guestA.Service.Sessions.Single(session => session.HostName == "Host A");
            OnlineSession sessionB = guestB.Service.Sessions.Single(session => session.HostName == "Host B");
            await guestA.Service.JoinAsync(sessionA);
            await guestB.Service.JoinAsync(sessionB);
            await guestA.Service.Send(PacketCategory.CONNECT, "Guest A");
            await guestB.Service.Send(PacketCategory.CONNECT, "Guest B");
            await Eventually(() => hostA.Service.IsPaired && hostB.Service.IsPaired);
            var receivedA = new ConcurrentQueue<string>();
            var receivedB = new ConcurrentQueue<string>();
            hostA.Service.OnDataReceived += (category, data) => receivedA.Enqueue(data);
            guestA.Service.OnDataReceived += (category, data) => receivedA.Enqueue(data);
            hostB.Service.OnDataReceived += (category, data) => receivedB.Enqueue(data);
            guestB.Service.OnDataReceived += (category, data) => receivedB.Enqueue(data);

            await guestA.Service.Send(PacketCategory.SHOOT, "1,2");
            await hostA.Service.Send(PacketCategory.MISS, "1,2");
            await guestB.Service.Send(PacketCategory.SHOOT, "3,4");
            await hostB.Service.Send(PacketCategory.HIT, "3,4");
            await Eventually(() => receivedA.Count == 2 && receivedB.Count == 2);

            Assert.All(receivedA, data => Assert.Equal("1,2", data));
            Assert.All(receivedB, data => Assert.Equal("3,4", data));
        }

        [Fact]
        public async Task ExchangeHandlerCompletesHandshakeSettingsAndShotsThroughTheSelectedSession()
        {
            await using var group = new LobbyGroup();
            var host = group.Create("Host");
            var guest = group.Create("Guest");
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);
            ExchangeHandler? hostExchange = null;
            int connected = 0;
            host.Service.PeerJoined += () =>
            {
                hostExchange = new ExchangeHandler(host.Service, "Host", true);
                hostExchange.OnConnect += () => Interlocked.Increment(ref connected);
            };
            var guestExchange = new ExchangeHandler(guest.Service, "Guest", false);
            bool acknowledged = false;
            guestExchange.OnConnectAck += () => acknowledged = true;

            try
            {
                await guest.Service.JoinAsync(guest.Service.Sessions[0]);
                await guestExchange.Connect();
                await Eventually(() => acknowledged && hostExchange != null);
                Assert.Equal("Guest", hostExchange!.OpponentUsername);
                Assert.Equal("Host", guestExchange.OpponentUsername);

                bool settingsReceived = false;
                bool settingsAcknowledged = false;
                guestExchange.OnSettings += (size, hitBonus, restrictedArea, carriers, battleships, cruisers, submarines, destroyers) =>
                {
                    settingsReceived = size == 10 && hitBonus && restrictedArea
                        && carriers == 0 && battleships == 1 && cruisers == 2 && submarines == 3 && destroyers == 4;
                };
                hostExchange.OnSettingsAck += () => settingsAcknowledged = true;
                hostExchange.SendSettings(10, true, true, 0, 1, 2, 3, 4);
                await Eventually(() => settingsReceived && settingsAcknowledged);

                (int Row, int Column)? shot = null;
                (int Row, int Column)? miss = null;
                hostExchange.OnShoot += (row, column) => shot = (row, column);
                guestExchange.OnMiss += (row, column) => miss = (row, column);
                guestExchange.SendShoot(2, 3);
                await Eventually(() => shot.HasValue);
                hostExchange.SendMiss(2, 3);
                await Eventually(() => miss.HasValue);

                await guest.Service.Send(PacketCategory.CONNECT, "Replacement");
                await guest.Service.Send(PacketCategory.SHOOT, "4,5");
                await Eventually(() => shot == (4, 5));
                Assert.Equal((2, 3), miss);
                Assert.Equal("Guest", hostExchange.OpponentUsername);
                Assert.Equal(1, connected);
            }
            finally
            {
                await guestExchange.Close();
                if (hostExchange != null)
                    await hostExchange.Close();
            }
        }

        private static async Task Connect(params LobbyClient[] clients)
        {
            foreach (LobbyClient client in clients)
                await client.Service.ConnectLobbyAsync();
        }

        private static async Task Eventually(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (!condition())
                await Task.Delay(10, timeout.Token);
        }

        private sealed record LobbyClient(MqttLobbyService Service, FakeConnection Connection);

        private sealed class LobbyGroup : IAsyncDisposable
        {
            private readonly List<LobbyClient> clients = [];
            public FakeBroker Broker { get; } = new();

            public LobbyClient Create(string name)
            {
                FakeConnection connection = Broker.CreateConnection();
                var service = new MqttLobbyService(
                    name,
                    connection,
                    heartbeatInterval: TimeSpan.FromMilliseconds(40),
                    sessionLease: TimeSpan.FromMilliseconds(250),
                    operationTimeout: TimeSpan.FromSeconds(1),
                    joinTimeout: TimeSpan.FromMilliseconds(450));
                var client = new LobbyClient(service, connection);
                clients.Add(client);
                return client;
            }

            public async ValueTask DisposeAsync()
            {
                foreach (LobbyClient client in clients)
                    await client.Service.Disconnect().WaitAsync(TimeSpan.FromSeconds(2));
                await Broker.DisposeAsync();
            }
        }

        private sealed record PublishedMessage(string Topic, string Payload);

        private sealed class FakeBroker : IAsyncDisposable
        {
            private readonly object gate = new();
            private readonly List<FakeConnection> connections = [];
            private readonly Channel<PublishedMessage> messages = Channel.CreateUnbounded<PublishedMessage>();
            private readonly Task delivery;

            public FakeBroker()
            {
                delivery = Task.Run(async () =>
                {
                    // Queue delivery to preserve MQTT ordering without reentrant publish callbacks.
                    await foreach (PublishedMessage message in messages.Reader.ReadAllAsync())
                    {
                        FakeConnection[] recipients;
                        lock (gate)
                            recipients = connections.Where(connection => connection.IsSubscribed(message.Topic)).ToArray();
                        foreach (FakeConnection recipient in recipients)
                            recipient.Receive(message.Topic, message.Payload);
                    }
                });
            }

            public string[] ClientIds
            {
                get
                {
                    lock (gate)
                        return connections.Select(connection => connection.ClientId).Where(id => id != null).Cast<string>().ToArray();
                }
            }

            public FakeConnection CreateConnection()
            {
                var connection = new FakeConnection(this);
                lock (gate)
                    connections.Add(connection);
                return connection;
            }

            public void Connect(FakeConnection connection, string clientId)
            {
                lock (gate)
                {
                    foreach (FakeConnection previous in connections.Where(other => other != connection && other.ClientId == clientId))
                        previous.LoseConnection();
                    connection.ClientId = clientId;
                    connection.IsConnected = true;
                }
            }

            public void Inject(string topic, string payload)
            {
                if (!messages.Writer.TryWrite(new PublishedMessage(topic, payload)))
                    throw new InvalidOperationException("The fake broker is closed.");
            }

            public async ValueTask DisposeAsync()
            {
                messages.Writer.Complete();
                await delivery;
            }
        }

        private sealed class FakeConnection(FakeBroker broker) : IMqttLobbyConnection
        {
            private readonly ConcurrentDictionary<string, byte> subscriptions = new();
            public event Action<string, string>? MessageReceived;
            public event Action? ConnectionLost;
            public string? ClientId { get; set; }
            public bool IsConnected { get; set; }
            public bool DropPublishedMessages { get; set; }
            public ConcurrentQueue<PublishedMessage> Published { get; } = new();
            public string[] Subscriptions => subscriptions.Keys.ToArray();

            public Task ConnectAsync(string clientId)
            {
                broker.Connect(this, clientId);
                return Task.CompletedTask;
            }

            public Task SubscribeAsync(string topic)
            {
                Assert.True(IsConnected);
                subscriptions.TryAdd(topic, 0);
                return Task.CompletedTask;
            }

            public Task PublishAsync(string topic, string payload)
            {
                Assert.True(IsConnected);
                Published.Enqueue(new PublishedMessage(topic, payload));
                if (!DropPublishedMessages)
                    broker.Inject(topic, payload);
                return Task.CompletedTask;
            }

            public Task DisconnectAsync()
            {
                IsConnected = false;
                subscriptions.Clear();
                return Task.CompletedTask;
            }

            public void LoseConnection()
            {
                IsConnected = false;
                subscriptions.Clear();
                ConnectionLost?.Invoke();
            }

            public bool IsSubscribed(string topic)
            {
                if (!IsConnected)
                    return false;
                string[] levels = topic.Split('/');
                return subscriptions.Keys.Any(filter => Matches(filter.Split('/'), levels));
            }

            private static bool Matches(string[] filter, string[] topic)
            {
                for (int level = 0; level < filter.Length; level++)
                {
                    if (filter[level] == "#")
                        return level == filter.Length - 1;
                    if (level >= topic.Length || (filter[level] != "+" && filter[level] != topic[level]))
                        return false;
                }
                return filter.Length == topic.Length;
            }

            public void Receive(string topic, string payload)
            {
                if (IsConnected)
                    MessageReceived?.Invoke(topic, payload);
            }
        }
    }
}
