using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Battleship.Core.Network
{
    /// <summary>
    /// Discovers available hosts and keeps the selected two-player game on MQTT.
    /// </summary>
    public sealed class MqttLobbyService : ITransportService
    {
        private const string Root = "battelship/lobby/v2";
        private const string DiscoveryTopic = Root + "/discovery";
        private const int MaximumPayloadLength = 65536;
        private readonly object sync = new();
        private readonly SemaphoreSlim lifecycle = new(1, 1);
        private readonly SemaphoreSlim sender = new(1, 1);
        private readonly IMqttLobbyConnection connection;
        private readonly string username;
        private readonly string clientId = "bs" + Guid.NewGuid().ToString("N")[..20];
        private readonly TimeSpan heartbeatInterval;
        private readonly TimeSpan sessionLease;
        private readonly TimeSpan operationTimeout;
        private readonly TimeSpan joinTimeout;
        private readonly Dictionary<string, OnlineSession> sessions = new();
        private CancellationTokenSource? heartbeatCancellation;
        private bool connected;
        private bool closing;
        private bool hosting;
        private bool paired;
        private string? sessionId;
        private string? peerClientId;
        private string? reservedRequestId;
        private DateTime reservedUntilUtc;
        private ECDiffieHellman? agreement;
        private byte[]? gameKey;
        private long sentSequence;
        private long receivedSequence;
        private TaskCompletionSource<bool>? pendingJoin;
        private string? pendingRequestId;
        private string? expectedHostKey;

        public event Action? SessionsChanged;
        public event Action? PeerJoined;
        public event Action<PacketCategory, string>? OnDataReceived;
        public event Action? ConnectionLost;

        public IReadOnlyList<OnlineSession> Sessions
        {
            get { lock (sync) return sessions.Values.OrderBy(s => s.HostName).ThenBy(s => s.SessionId).ToArray(); }
        }

        public bool IsHosting { get { lock (sync) return hosting; } }
        public bool IsPaired { get { lock (sync) return paired; } }

        public MqttLobbyService(string username) : this(username, new MqttLobbyConnection()) { }

        public MqttLobbyService(
            string username,
            IMqttLobbyConnection connection,
            TimeSpan? heartbeatInterval = null,
            TimeSpan? sessionLease = null,
            TimeSpan? operationTimeout = null,
            TimeSpan? joinTimeout = null)
        {
            if (string.IsNullOrWhiteSpace(username) || username.Length > 128)
                throw new ArgumentException("A player name between 1 and 128 characters is required.", nameof(username));
            this.username = username;
            this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
            this.heartbeatInterval = Positive(heartbeatInterval ?? TimeSpan.FromSeconds(3));
            this.sessionLease = Positive(sessionLease ?? TimeSpan.FromSeconds(12));
            this.operationTimeout = Positive(operationTimeout ?? TimeSpan.FromSeconds(8));
            this.joinTimeout = Positive(joinTimeout ?? TimeSpan.FromSeconds(10));
            connection.MessageReceived += HandleMessage;
            connection.ConnectionLost += HandleConnectionLost;
        }

        private static TimeSpan Positive(TimeSpan value) => value > TimeSpan.Zero
            ? value : throw new ArgumentOutOfRangeException(nameof(value));

        private Task Bounded(Task operation) => operation.WaitAsync(operationTimeout);
        private string Inbox => Root + "/clients/" + clientId;
        private string GameTopic(string recipient, string category) => Root + "/games/" + sessionId + "/" + recipient + "/" + category;
        private Task Publish(string topic, object value) => Bounded(connection.PublishAsync(topic, JsonSerializer.Serialize(value)));

        public async Task ConnectLobbyAsync()
        {
            await lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                if (connected)
                    return;
                closing = false;
                await Bounded(connection.ConnectAsync(clientId)).ConfigureAwait(false);
                await Bounded(connection.SubscribeAsync(Inbox)).ConfigureAwait(false);
                await Bounded(connection.SubscribeAsync(DiscoveryTopic)).ConfigureAwait(false);
                lock (sync) connected = true;
                heartbeatCancellation = new CancellationTokenSource();
                _ = HeartbeatLoop(heartbeatCancellation.Token);
                await Publish(DiscoveryTopic, new LobbyMessage { Type = "query", ClientId = clientId }).ConfigureAwait(false);
            }
            catch
            {
                lock (sync) connected = false;
                heartbeatCancellation?.Cancel();
                try { await Bounded(connection.DisconnectAsync()).ConfigureAwait(false); } catch { }
                throw;
            }
            finally { lifecycle.Release(); }
        }

        public async Task HostAsync()
        {
            await ConnectLobbyAsync().ConfigureAwait(false);
            await lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (sync)
                {
                    if (hosting)
                        return;
                    if (paired || pendingJoin != null)
                        throw new InvalidOperationException("A game connection is already in progress.");
                    sessionId = Guid.NewGuid().ToString("N");
                    agreement?.Dispose();
                    agreement = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                    ClearPeer();
                }
                await Bounded(connection.SubscribeAsync(GameTopic(clientId, "+"))).ConfigureAwait(false);
                lock (sync) hosting = true;
                await PublishOffer().ConfigureAwait(false);
            }
            finally { lifecycle.Release(); }
        }

        public async Task StopHostingAsync()
        {
            string? oldSession;
            lock (sync)
            {
                oldSession = hosting ? sessionId : null;
                hosting = false;
                if (!paired && pendingJoin == null)
                    ClearPeer();
            }
            if (oldSession != null && connected)
                await Publish(DiscoveryTopic, new LobbyMessage { Type = "withdraw", SessionId = oldSession, ClientId = clientId }).ConfigureAwait(false);
        }

        public async Task JoinAsync(OnlineSession session, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(session);
            cancellationToken.ThrowIfCancellationRequested();
            await ConnectLobbyAsync().ConfigureAwait(false);
            TaskCompletionSource<bool> completion;
            LobbyMessage request;
            lock (sync)
            {
                if (hosting || paired || pendingJoin != null)
                    throw new InvalidOperationException("A game connection is already in progress.");
                if (session.HostClientId == clientId || !ValidId(session.SessionId) || !ValidId(session.HostClientId))
                    throw new ArgumentException("The selected session is invalid.", nameof(session));
                sessionId = session.SessionId;
                peerClientId = session.HostClientId;
                expectedHostKey = session.PublicKey;
                agreement?.Dispose();
                agreement = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                gameKey = DeriveKey(agreement, session.PublicKey, sessionId);
                sentSequence = receivedSequence = 0;
                pendingRequestId = Guid.NewGuid().ToString("N");
                completion = pendingJoin = new(TaskCreationOptions.RunContinuationsAsynchronously);
                request = new LobbyMessage
                {
                    Type = "join", SessionId = sessionId, ClientId = clientId,
                    RequestId = pendingRequestId, PublicKey = ExportKey(), ReplyTopic = Inbox,
                };
            }
            try
            {
                await Bounded(connection.SubscribeAsync(GameTopic(clientId, "+"))).ConfigureAwait(false);
                await Publish(Root + "/clients/" + session.HostClientId, request).ConfigureAwait(false);
                await completion.Task.WaitAsync(joinTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (sync)
                {
                    if (pendingJoin == completion || (paired && sessionId == session.SessionId && peerClientId == session.HostClientId))
                    {
                        pendingJoin = null;
                        pendingRequestId = null;
                        ClearPeer();
                    }
                }
                throw;
            }
        }

        public Task Connect(Action callback)
        {
            lock (sync)
            {
                if (!connected || gameKey == null || peerClientId == null)
                    throw new InvalidOperationException("Join a session before starting the game connection.");
            }
            callback();
            return Task.CompletedTask;
        }

        public async Task Send(PacketCategory category, string data)
        {
            ArgumentNullException.ThrowIfNull(category);
            ArgumentNullException.ThrowIfNull(data);
            if (Encoding.UTF8.GetByteCount(data) > 32768)
                throw new ArgumentException("The game message is too large.", nameof(data));
            await sender.WaitAsync().ConfigureAwait(false);
            try
            {
                string topic;
                GameMessage packet;
                lock (sync)
                {
                    if (!connected || gameKey == null || peerClientId == null)
                        throw new InvalidOperationException("No opponent is connected.");
                    topic = GameTopic(peerClientId, category.Value);
                    byte[] nonce = RandomNumberGenerator.GetBytes(12);
                    byte[] plaintext = Encoding.UTF8.GetBytes(data);
                    byte[] encrypted = new byte[plaintext.Length];
                    byte[] tag = new byte[16];
                    long sequence = checked(++sentSequence);
                    using var cipher = new AesGcm(gameKey, 16);
                    cipher.Encrypt(nonce, plaintext, encrypted, tag, AssociatedData(topic, sequence));
                    packet = new GameMessage
                    {
                        Sequence = sequence, Nonce = Convert.ToBase64String(nonce),
                        Ciphertext = Convert.ToBase64String(encrypted), Tag = Convert.ToBase64String(tag),
                    };
                }
                await Publish(topic, packet).ConfigureAwait(false);
            }
            finally { sender.Release(); }
        }

        public async Task Disconnect()
        {
            await lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                closing = true;
                heartbeatCancellation?.Cancel();
                try { await StopHostingAsync().ConfigureAwait(false); }
                finally
                {
                    lock (sync)
                    {
                        connected = false;
                        pendingJoin?.TrySetException(new IOException("The lobby was closed."));
                        pendingJoin = null;
                        pendingRequestId = null;
                        ClearPeer();
                        agreement?.Dispose();
                        agreement = null;
                        sessions.Clear();
                    }
                    SessionsChanged?.Invoke();
                    await Bounded(connection.DisconnectAsync()).ConfigureAwait(false);
                }
            }
            finally { lifecycle.Release(); }
        }

        private async Task HeartbeatLoop(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(heartbeatInterval, token).ConfigureAwait(false);
                    bool changed;
                    lock (sync)
                    {
                        DateTime now = DateTime.UtcNow;
                        var expired = sessions.Where(s => now - s.Value.LastSeenUtc > sessionLease).Select(s => s.Key).ToArray();
                        foreach (string id in expired) sessions.Remove(id);
                        changed = expired.Length != 0;
                        if (hosting && peerClientId != null && !paired && now >= reservedUntilUtc)
                            ClearPeer();
                    }
                    if (changed) SessionsChanged?.Invoke();
                    await PublishOffer().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch { HandleConnectionLost(); }
        }

        private Task PublishOffer()
        {
            LobbyMessage? offer = null;
            lock (sync)
            {
                if (connected && hosting && peerClientId == null)
                    offer = new LobbyMessage
                    {
                        Type = "offer", SessionId = sessionId, ClientId = clientId,
                        HostName = username, PublicKey = ExportKey(),
                    };
            }
            return offer == null ? Task.CompletedTask : Publish(DiscoveryTopic, offer);
        }

        private void HandleMessage(string topic, string payload) => _ = ProcessMessage(topic, payload);

        private async Task ProcessMessage(string topic, string payload)
        {
            try
            {
                if (closing || !connected || payload.Length > MaximumPayloadLength)
                    return;
                if (topic.StartsWith(Root + "/games/", StringComparison.Ordinal))
                {
                    ReceiveGame(topic, payload);
                    return;
                }
                if (topic != DiscoveryTopic && topic != Inbox)
                    return;
                var message = JsonSerializer.Deserialize<LobbyMessage>(payload);
                if (message == null || message.ClientId == clientId)
                    return;
                if (topic == DiscoveryTopic)
                {
                    if (message.Type == "query")
                        await PublishOffer().ConfigureAwait(false);
                    else if (message.Type == "offer")
                        ReceiveOffer(message);
                    else if (message.Type == "withdraw")
                    {
                        bool removed;
                        lock (sync)
                            removed = message.SessionId != null && sessions.TryGetValue(message.SessionId, out var item)
                                && item.HostClientId == message.ClientId && sessions.Remove(message.SessionId);
                        if (removed) SessionsChanged?.Invoke();
                    }
                }
                else if (message.Type == "join")
                    await ReceiveJoin(message).ConfigureAwait(false);
                else if (message.Type == "accept" || message.Type == "reject")
                    ReceiveJoinResult(message);
            }
            // Malformed or unauthenticated broker traffic must not escape the callback.
            catch (Exception exception) when (exception is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException or OverflowException) { }
            catch { HandleConnectionLost(); }
        }

        private void ReceiveOffer(LobbyMessage message)
        {
            if (!ValidId(message.SessionId) || !ValidId(message.ClientId)
                || string.IsNullOrWhiteSpace(message.HostName) || message.HostName.Length > 128 || !ValidPublicKey(message.PublicKey))
                return;
            bool changed;
            lock (sync)
            {
                if (sessions.Count >= 512 && !sessions.ContainsKey(message.SessionId!))
                    return;
                changed = !sessions.TryGetValue(message.SessionId!, out var previous)
                    || previous.HostName != message.HostName || previous.PublicKey != message.PublicKey;
                sessions[message.SessionId!] = new OnlineSession(message.SessionId!, message.HostName!, message.ClientId!, message.PublicKey!, DateTime.UtcNow);
            }
            if (changed) SessionsChanged?.Invoke();
        }

        private async Task ReceiveJoin(LobbyMessage message)
        {
            if (!ValidId(message.SessionId) || !ValidId(message.ClientId) || !ValidId(message.RequestId)
                || message.ReplyTopic != Root + "/clients/" + message.ClientId || !ValidPublicKey(message.PublicKey))
                return;
            LobbyMessage result;
            bool accepted = false;
            lock (sync)
            {
                bool sameReservation = reservedRequestId == message.RequestId && peerClientId == message.ClientId;
                if (hosting && !paired && sessionId == message.SessionId && (peerClientId == null || sameReservation))
                {
                    if (!sameReservation)
                    {
                        gameKey = DeriveKey(agreement!, message.PublicKey!, sessionId!);
                        peerClientId = message.ClientId;
                        reservedRequestId = message.RequestId;
                        reservedUntilUtc = DateTime.UtcNow + joinTimeout;
                        sentSequence = receivedSequence = 0;
                    }
                    accepted = true;
                }
                result = new LobbyMessage
                {
                    Type = accepted ? "accept" : "reject", SessionId = message.SessionId,
                    ClientId = clientId, RequestId = message.RequestId,
                    PublicKey = accepted ? ExportKey() : null,
                    Proof = accepted ? MakeProof(gameKey!, message.RequestId!) : null,
                };
            }
            if (accepted)
                await Publish(DiscoveryTopic, new LobbyMessage { Type = "withdraw", SessionId = message.SessionId, ClientId = clientId }).ConfigureAwait(false);
            await Publish(message.ReplyTopic!, result).ConfigureAwait(false);
        }

        private void ReceiveJoinResult(LobbyMessage message)
        {
            lock (sync)
            {
                if (pendingJoin == null || message.RequestId != pendingRequestId || message.SessionId != sessionId || message.ClientId != peerClientId)
                    return;
                if (message.Type == "reject")
                {
                    pendingJoin.TrySetException(new InvalidOperationException("The selected session is already occupied or no longer available."));
                    return;
                }
                if (message.PublicKey != expectedHostKey || gameKey == null || message.Proof == null
                    || !CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(message.Proof), Convert.FromBase64String(MakeProof(gameKey, pendingRequestId!))))
                    return;
                paired = true;
                var completion = pendingJoin;
                pendingJoin = null;
                pendingRequestId = null;
                completion.TrySetResult(true);
            }
        }

        private void ReceiveGame(string topic, string payload)
        {
            PacketCategory category;
            string plaintext;
            bool notifyPeer;
            lock (sync)
            {
                if (gameKey == null || peerClientId == null || !topic.StartsWith(GameTopic(clientId, ""), StringComparison.Ordinal))
                    return;
                string categoryName = topic[GameTopic(clientId, "").Length..];
                category = PacketCategory.Get(categoryName);
                var packet = JsonSerializer.Deserialize<GameMessage>(payload);
                if (packet == null || packet.Sequence <= receivedSequence || packet.Sequence <= 0)
                    return;
                byte[] nonce = Convert.FromBase64String(packet.Nonce ?? "");
                byte[] ciphertext = Convert.FromBase64String(packet.Ciphertext ?? "");
                byte[] tag = Convert.FromBase64String(packet.Tag ?? "");
                if (nonce.Length != 12 || tag.Length != 16 || ciphertext.Length > 32768)
                    return;
                byte[] bytes = new byte[ciphertext.Length];
                using var cipher = new AesGcm(gameKey, 16);
                cipher.Decrypt(nonce, ciphertext, tag, bytes, AssociatedData(topic, packet.Sequence));
                if (!paired && (!hosting || category != PacketCategory.CONNECT || DateTime.UtcNow >= reservedUntilUtc))
                    return;
                notifyPeer = !paired;
                if (notifyPeer)
                {
                    paired = true;
                    hosting = false;
                }
                receivedSequence = packet.Sequence;
                plaintext = Encoding.UTF8.GetString(bytes);
            }
            if (notifyPeer) PeerJoined?.Invoke();
            OnDataReceived?.Invoke(category, plaintext);
        }

        private void HandleConnectionLost()
        {
            lock (sync)
            {
                if (closing || !connected)
                    return;
                connected = false;
                hosting = false;
                heartbeatCancellation?.Cancel();
                pendingJoin?.TrySetException(new IOException("The MQTT connection was lost."));
                pendingJoin = null;
                pendingRequestId = null;
                ClearPeer();
                sessions.Clear();
            }
            SessionsChanged?.Invoke();
            ConnectionLost?.Invoke();
        }

        private void ClearPeer()
        {
            if (gameKey != null) CryptographicOperations.ZeroMemory(gameKey);
            gameKey = null;
            peerClientId = null;
            reservedRequestId = null;
            expectedHostKey = null;
            paired = false;
            sentSequence = receivedSequence = 0;
        }

        private string ExportKey() => Convert.ToBase64String(agreement!.ExportSubjectPublicKeyInfo());

        private static byte[] DeriveKey(ECDiffieHellman ownKey, string publicKey, string session)
        {
            using var other = ECDiffieHellman.Create();
            byte[] encoded = Convert.FromBase64String(publicKey);
            other.ImportSubjectPublicKeyInfo(encoded, out int consumed);
            if (consumed != encoded.Length || other.KeySize != 256)
                throw new CryptographicException("Invalid peer key.");
            return ownKey.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(Root + "/" + session), null);
        }

        private static bool ValidPublicKey(string? publicKey)
        {
            if (publicKey == null || publicKey.Length > 256)
                return false;
            try
            {
                using var other = ECDiffieHellman.Create();
                byte[] bytes = Convert.FromBase64String(publicKey);
                other.ImportSubjectPublicKeyInfo(bytes, out int consumed);
                return consumed == bytes.Length && other.KeySize == 256;
            }
            catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException) { return false; }
        }

        private static bool ValidId(string? value) => value != null && value.Length is >= 1 and <= 40
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

        private static byte[] AssociatedData(string topic, long sequence) => Encoding.UTF8.GetBytes(topic + "\n" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        private static string MakeProof(byte[] key, string requestId) => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("accept/" + requestId)));

        private sealed class LobbyMessage
        {
            public string? Type { get; set; }
            public string? SessionId { get; set; }
            public string? ClientId { get; set; }
            public string? HostName { get; set; }
            public string? PublicKey { get; set; }
            public string? RequestId { get; set; }
            public string? ReplyTopic { get; set; }
            public string? Proof { get; set; }
        }

        private sealed class GameMessage
        {
            public long Sequence { get; set; }
            public string? Nonce { get; set; }
            public string? Ciphertext { get; set; }
            public string? Tag { get; set; }
        }
    }
}
