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
            string originalPublicKey = observer.Service.Sessions[0].PublicKey;

            await host.Service.StopHostingAsync();
            await Eventually(() => observer.Service.Sessions.Count == 0);
            Assert.False(host.Service.IsHosting);

            await host.Service.HostAsync();
            await Eventually(() => observer.Service.Sessions.Count == 1);
            Assert.NotEqual(originalSession, observer.Service.Sessions[0].SessionId);
            Assert.NotEqual(originalPublicKey, observer.Service.Sessions[0].PublicKey);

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
            var verificationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var verification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = group.Create("Host");
            var abandoned = group.Create("Abandoned", (code, cancellationToken) =>
            {
                verificationStarted.TrySetResult(true);
                return verification.Task.WaitAsync(cancellationToken);
            });
            var next = group.Create("Next");
            await Connect(host, abandoned, next);
            await host.Service.HostAsync();
            await Eventually(() => abandoned.Service.Sessions.Count == 1 && next.Service.Sessions.Count == 1);

            Task abandonedJoin = abandoned.Service.JoinAsync(abandoned.Service.Sessions[0]);
            await verificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await Eventually(() => next.Service.Sessions.Count == 0);
            Assert.False(host.Service.IsPaired);
            Assert.NotNull(await Record.ExceptionAsync(() => abandonedJoin));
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
            group.Broker.Inject("battelship/lobby/v3/discovery", "{invalid json");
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

        [Fact]
        public async Task BothPlayersMustConfirmTheSameSecurityCodeBeforeGameTrafficIsAllowed()
        {
            await using var group = new LobbyGroup();
            var hostCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostVerified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestVerified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = group.Create("Host", (code, cancellationToken) =>
            {
                hostCode.TrySetResult(code);
                return hostVerified.Task.WaitAsync(cancellationToken);
            }, joinTimeout: TimeSpan.FromSeconds(4));
            var guest = group.Create("Guest", (code, cancellationToken) =>
            {
                guestCode.TrySetResult(code);
                return guestVerified.Task.WaitAsync(cancellationToken);
            }, joinTimeout: TimeSpan.FromSeconds(4));
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);

            Task join = guest.Service.JoinAsync(guest.Service.Sessions[0]);
            string[] codes = await Task.WhenAll(hostCode.Task, guestCode.Task).WaitAsync(TimeSpan.FromSeconds(4));

            Assert.Equal(codes[0], codes[1]);
            Assert.Matches("^[0-9A-F]{8}(?:[ -][0-9A-F]{8}){7}$", codes[0]);
            Assert.False(join.IsCompleted);
            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Service.Send(PacketCategory.MESSAGE, "too early"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => guest.Service.Send(PacketCategory.CONNECT, "too early"));

            hostVerified.SetResult(true);
            await Eventually(() => host.Connection.Published.Any(message => MessageType(message) == "verified"));
            Assert.False(join.IsCompleted);
            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Service.Send(PacketCategory.MESSAGE, "still too early"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => guest.Service.Send(PacketCategory.CONNECT, "still too early"));

            guestVerified.SetResult(true);
            await join.WaitAsync(TimeSpan.FromSeconds(4));
            await guest.Service.Send(PacketCategory.CONNECT, "Guest");
            await Eventually(() => host.Service.IsPaired && guest.Service.IsPaired);
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published),
                message => message.Payload.Contains(codes[0], StringComparison.Ordinal));
        }

        [Fact]
        public async Task HostAcceptsTheVerifiedGuestBeforeItsVerificationPublishIsAcknowledged()
        {
            await using var group = new LobbyGroup();
            var verificationPublished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var publishAcknowledged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = group.Create("Host", (_, _) => Task.FromResult(true),
                joinTimeout: TimeSpan.FromSeconds(10), operationTimeout: TimeSpan.FromSeconds(20));
            var guest = group.Create("Guest", (_, _) => Task.FromResult(true), joinTimeout: TimeSpan.FromSeconds(10));
            host.Connection.AfterPublish = message =>
            {
                if (MessageType(message) != "verified")
                    return Task.CompletedTask;
                verificationPublished.TrySetResult(true);
                return publishAcknowledged.Task;
            };
            int joined = 0;
            string? connectMessage = null;
            string? reply = null;
            host.Service.PeerJoined += () => Interlocked.Increment(ref joined);
            host.Service.OnDataReceived += (category, data) =>
            {
                if (category == PacketCategory.CONNECT)
                    connectMessage = data;
            };
            guest.Service.OnDataReceived += (category, data) =>
            {
                if (category == PacketCategory.MESSAGE)
                    reply = data;
            };

            try
            {
                await Connect(host, guest);
                await host.Service.HostAsync();
                await Eventually(() => guest.Service.Sessions.Count == 1);
                Task join = guest.Service.JoinAsync(guest.Service.Sessions[0]);
                await verificationPublished.Task.WaitAsync(TimeSpan.FromSeconds(4));
                await join.WaitAsync(TimeSpan.FromSeconds(4));

                await guest.Service.Send(PacketCategory.CONNECT, "Guest");
                await Eventually(() => host.Service.IsPaired && Volatile.Read(ref joined) == 1 && connectMessage == "Guest");
                await host.Service.Send(PacketCategory.MESSAGE, "reply before verification PUBACK");
                await Eventually(() => reply != null);

                Assert.Equal("reply before verification PUBACK", reply);
                Assert.False(publishAcknowledged.Task.IsCompleted);
            }
            finally
            {
                publishAcknowledged.TrySetResult(true);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RejectingTheSecurityCodePreventsPairingAndAllowsANewAttempt(bool hostRejects)
        {
            await using var group = new LobbyGroup();
            int attempts = 0;
            Task<bool> Verify(string code, CancellationToken cancellationToken) =>
                Task.FromResult(Interlocked.Increment(ref attempts) > 1);
            var host = hostRejects ? group.Create("Host", Verify) : group.Create("Host");
            var guest = hostRejects ? group.Create("Guest") : group.Create("Guest", Verify);
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);

            Exception? error = await Record.ExceptionAsync(() => guest.Service.JoinAsync(guest.Service.Sessions[0]));

            Assert.NotNull(error);
            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published), message => message.Topic.Contains("/games/"));
            await Eventually(() => guest.Service.Sessions.Count == 1);
            await guest.Service.JoinAsync(guest.Service.Sessions[0]);
            await guest.Service.Send(PacketCategory.CONNECT, "Guest");
            await Eventually(() => host.Service.IsPaired && guest.Service.IsPaired);
            Assert.Equal(2, attempts);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClosingTheHostCancelsBothSecurityPromptsAndAbortsTheJoin(bool disconnect)
        {
            await using var group = new LobbyGroup();
            var hostPromptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestPromptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostPromptCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var guestPromptCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var verification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> WaitForVerification(TaskCompletionSource<bool> started, TaskCompletionSource<bool> cancelled,
                CancellationToken cancellationToken)
            {
                started.TrySetResult(true);
                try
                {
                    return await verification.Task.WaitAsync(cancellationToken);
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested)
                        cancelled.TrySetResult(true);
                }
            }
            var host = group.Create("Host", (_, cancellationToken) =>
                WaitForVerification(hostPromptStarted, hostPromptCancelled, cancellationToken), joinTimeout: TimeSpan.FromSeconds(10));
            var guest = group.Create("Guest", (_, cancellationToken) =>
                WaitForVerification(guestPromptStarted, guestPromptCancelled, cancellationToken), joinTimeout: TimeSpan.FromSeconds(10));
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);
            Task join = guest.Service.JoinAsync(guest.Service.Sessions[0]);
            await Task.WhenAll(hostPromptStarted.Task, guestPromptStarted.Task).WaitAsync(TimeSpan.FromSeconds(4));

            if (disconnect)
                await host.Service.Disconnect();
            else
                await host.Service.StopHostingAsync();

            Exception? error = await Record.ExceptionAsync(() => join).WaitAsync(TimeSpan.FromSeconds(4));
            await Task.WhenAll(hostPromptCancelled.Task, guestPromptCancelled.Task).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.NotNull(error);
            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published), message => message.Topic.Contains("/games/"));
        }

        [Fact]
        public async Task CancellingDuringSecurityVerificationDoesNotPairEitherPlayer()
        {
            await using var group = new LobbyGroup();
            var verificationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var verification = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = group.Create("Host");
            var guest = group.Create("Guest", (code, cancellationToken) =>
            {
                verificationStarted.TrySetResult(true);
                return verification.Task.WaitAsync(cancellationToken);
            });
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);
            using var cancellation = new CancellationTokenSource();
            Task join = guest.Service.JoinAsync(guest.Service.Sessions[0], cancellation.Token);
            await verificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);
            await Eventually(() => !host.Service.IsPaired && !guest.Service.IsPaired);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guest.Service.Send(PacketCategory.CONNECT, "cancelled"));
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published), message => message.Topic.Contains("/games/"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MissingSecurityVerifierFailsClosed(bool hostHasNoVerifier)
        {
            await using var group = new LobbyGroup();
            var host = hostHasNoVerifier ? group.Create("Host", null) : group.Create("Host");
            var guest = hostHasNoVerifier ? group.Create("Guest") : group.Create("Guest", null);
            await Connect(host, guest);

            if (hostHasNoVerifier)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => host.Service.HostAsync());
                Assert.Empty(guest.Service.Sessions);
            }
            else
            {
                await host.Service.HostAsync();
                await Eventually(() => guest.Service.Sessions.Count == 1);
                await Assert.ThrowsAsync<InvalidOperationException>(() => guest.Service.JoinAsync(guest.Service.Sessions[0]));
            }

            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published), message => message.Topic.Contains("/games/"));
        }

        [Theory]
        [InlineData("accept", "Proof")]
        [InlineData("accept", "PublicKey")]
        [InlineData("join", "PublicKey")]
        public async Task TamperedHandshakeMessagesCannotPairClients(string messageType, string field)
        {
            await using var group = new LobbyGroup();
            int intercepted = 0;
            group.Broker.Transform = message =>
            {
                if (MessageType(message) != messageType)
                    return message;
                JsonNode payload = JsonNode.Parse(message.Payload)!;
                payload[field] = field == "Proof" ? Convert.ToBase64String(new byte[32]) : "invalid public key";
                Interlocked.Increment(ref intercepted);
                return message with { Payload = payload.ToJsonString() };
            };
            var host = group.Create("Host");
            var guest = group.Create("Guest");
            await Connect(host, guest);
            await host.Service.HostAsync();
            await Eventually(() => guest.Service.Sessions.Count == 1);

            Exception? error = await Record.ExceptionAsync(() => guest.Service.JoinAsync(guest.Service.Sessions[0]));

            Assert.NotNull(error);
            Assert.True(Volatile.Read(ref intercepted) > 0);
            Assert.False(host.Service.IsPaired);
            Assert.False(guest.Service.IsPaired);
            Assert.DoesNotContain(host.Connection.Published.Concat(guest.Connection.Published), message => message.Topic.Contains("/games/"));
        }

        private static string? MessageType(PublishedMessage message) => JsonNode.Parse(message.Payload)?["Type"]?.GetValue<string>();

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

            public LobbyClient Create(string name) => Create(name, (_, _) => Task.FromResult(true));

            public LobbyClient Create(string name, Func<string, CancellationToken, Task<bool>>? verifySecurityCode,
                TimeSpan? joinTimeout = null, TimeSpan? operationTimeout = null)
            {
                FakeConnection connection = Broker.CreateConnection();
                var service = new MqttLobbyService(
                    name,
                    connection,
                    heartbeatInterval: TimeSpan.FromMilliseconds(40),
                    sessionLease: TimeSpan.FromMilliseconds(250),
                    operationTimeout: operationTimeout ?? TimeSpan.FromSeconds(1),
                    joinTimeout: joinTimeout ?? TimeSpan.FromMilliseconds(450),
                    verifySecurityCode: verifySecurityCode);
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
            public Func<PublishedMessage, PublishedMessage?>? Transform { get; set; }

            public FakeBroker()
            {
                delivery = Task.Run(async () =>
                {
                    // Queue delivery to preserve MQTT ordering without reentrant publish callbacks.
                    await foreach (PublishedMessage queued in messages.Reader.ReadAllAsync())
                    {
                        PublishedMessage? message = Transform == null ? queued : Transform(queued);
                        if (message == null)
                            continue;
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
            public Func<PublishedMessage, Task>? AfterPublish { get; set; }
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
                var message = new PublishedMessage(topic, payload);
                Published.Enqueue(message);
                if (!DropPublishedMessages)
                    broker.Inject(topic, payload);
                return AfterPublish?.Invoke(message) ?? Task.CompletedTask;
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
