using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Battleship.Core.Security;

namespace Battleship.Core.Network
{
    /// <summary>
    /// Discovers available hosts and keeps the selected two-player game on MQTT.
    /// </summary>
    public sealed class MqttLobbyService : ITransportService
    {
        private const string Root = "battelship/lobby/v3";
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
        private readonly Func<string, CancellationToken, Task<bool>>? verifySecurityCode;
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
        private DiffieHellmanKeyExchange? agreement;
        private SessionSecrets? secrets;
        private string? ownPublicKey;
        private string? peerPublicKey;
        private string? handshakeRequestId;
        private bool isSessionHost;
        private bool verificationStarted;
        private bool locallyVerified;
        private bool verificationPublished;
        private bool remotelyVerified;
        private CancellationTokenSource? verificationCancellation;
        private long sentSequence;
        private long receivedSequence;
        private TaskCompletionSource<bool>? pendingJoin;
        private string? pendingRequestId;
        private string? expectedHostKey;

        public event Action? SessionsChanged;
        public event Action? PeerJoined;
        public event Action<PacketCategory, string>? OnDataReceived;
        public event Action? ConnectionLost;
        public event Action? SecurityVerificationFailed;

        public IReadOnlyList<OnlineSession> Sessions
        {
            get { lock (sync) return sessions.Values.OrderBy(s => s.HostName).ThenBy(s => s.SessionId).ToArray(); }
        }

        public bool IsHosting { get { lock (sync) return hosting; } }
        public bool IsPaired { get { lock (sync) return paired; } }

        public MqttLobbyService(string username, Func<string, CancellationToken, Task<bool>>? verifySecurityCode = null)
            : this(username, new MqttLobbyConnection(), verifySecurityCode: verifySecurityCode) { }

        public MqttLobbyService(
            string username,
            IMqttLobbyConnection connection,
            TimeSpan? heartbeatInterval = null,
            TimeSpan? sessionLease = null,
            TimeSpan? operationTimeout = null,
            TimeSpan? joinTimeout = null,
            Func<string, CancellationToken, Task<bool>>? verifySecurityCode = null)
        {
            if (string.IsNullOrWhiteSpace(username) || username.Length > 128)
                throw new ArgumentException("A player name between 1 and 128 characters is required.", nameof(username));
            this.username = username;
            this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
            this.heartbeatInterval = Positive(heartbeatInterval ?? TimeSpan.FromSeconds(3));
            this.sessionLease = Positive(sessionLease ?? TimeSpan.FromSeconds(12));
            this.operationTimeout = Positive(operationTimeout ?? TimeSpan.FromSeconds(8));
            this.joinTimeout = Positive(joinTimeout ?? TimeSpan.FromMinutes(2));
            this.verifySecurityCode = verifySecurityCode;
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
            RequireSecurityVerification();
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
                    ClearPeer();
                    CreateAgreement();
                    isSessionHost = true;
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
            LobbyMessage? cancel = null;
            string? cancelTopic = null;
            lock (sync)
            {
                oldSession = hosting ? sessionId : null;
                if (oldSession != null && !paired && secrets != null)
                {
                    cancel = ControlMessage("cancel");
                    cancelTopic = Root + "/clients/" + peerClientId;
                }
                hosting = false;
                if (!paired && pendingJoin == null)
                    ClearPeer();
            }
            if (cancel != null && connected)
                await Publish(cancelTopic!, cancel).ConfigureAwait(false);
            if (oldSession != null && connected)
                await Publish(DiscoveryTopic, new LobbyMessage { Type = "withdraw", SessionId = oldSession, ClientId = clientId }).ConfigureAwait(false);
        }

        public async Task JoinAsync(OnlineSession session, CancellationToken cancellationToken = default)
        {
            RequireSecurityVerification();
            ArgumentNullException.ThrowIfNull(session);
            cancellationToken.ThrowIfCancellationRequested();
            await ConnectLobbyAsync().ConfigureAwait(false);
            TaskCompletionSource<bool> completion;
            LobbyMessage request;
            lock (sync)
            {
                if (hosting || paired || pendingJoin != null)
                    throw new InvalidOperationException("A game connection is already in progress.");
                if (session.HostClientId == clientId || !ValidId(session.SessionId) || !ValidId(session.HostClientId)
                    || !DiffieHellmanKeyExchange.IsValidPublicKey(session.PublicKey))
                    throw new ArgumentException("The selected session is invalid.", nameof(session));
                ClearPeer();
                sessionId = session.SessionId;
                peerClientId = session.HostClientId;
                expectedHostKey = session.PublicKey;
                CreateAgreement();
                peerPublicKey = session.PublicKey;
                sentSequence = receivedSequence = 0;
                pendingRequestId = Guid.NewGuid().ToString("N");
                handshakeRequestId = pendingRequestId;
                secrets = agreement!.DeriveSession(session.PublicKey, sessionId, pendingRequestId,
                    session.HostClientId, clientId, isHost: false);
                agreement.Dispose();
                agreement = null;
                verificationCancellation = new CancellationTokenSource();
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
                LobbyMessage? cancel = null;
                string? cancelTopic = null;
                lock (sync)
                {
                    if (pendingJoin == completion || (paired && sessionId == session.SessionId && peerClientId == session.HostClientId))
                    {
                        if (secrets != null)
                        {
                            cancel = ControlMessage("cancel");
                            cancelTopic = Root + "/clients/" + peerClientId;
                        }
                        pendingJoin = null;
                        pendingRequestId = null;
                        ClearPeer();
                    }
                }
                if (cancel != null)
                    try { await Publish(cancelTopic!, cancel).ConfigureAwait(false); } catch { }
                throw;
            }
        }

        public Task Connect(Action callback)
        {
            lock (sync)
            {
                if (!connected || !SecurityVerified || peerClientId == null)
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
                    if (!connected || !SecurityVerified || peerClientId == null)
                        throw new InvalidOperationException("No opponent is connected.");
                    topic = GameTopic(peerClientId, category.Value);
                    byte[] nonce = RandomNumberGenerator.GetBytes(12);
                    byte[] plaintext = Encoding.UTF8.GetBytes(data);
                    byte[] encrypted = new byte[plaintext.Length];
                    byte[] tag = new byte[16];
                    long sequence = checked(++sentSequence);
                    using var cipher = new AesGcm(secrets!.SendingKey, 16);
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
                    LobbyMessage? cancel = null;
                    string? cancelTopic = null;
                    lock (sync)
                    {
                        if (secrets != null && peerClientId != null)
                        {
                            cancel = ControlMessage("cancel");
                            cancelTopic = Root + "/clients/" + peerClientId;
                        }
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
                    if (cancel != null)
                        try { await Publish(cancelTopic!, cancel).ConfigureAwait(false); } catch { }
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
                    LobbyMessage? cancel = null;
                    string? cancelTopic = null;
                    lock (sync)
                    {
                        DateTime now = DateTime.UtcNow;
                        var expired = sessions.Where(s => now - s.Value.LastSeenUtc > sessionLease).Select(s => s.Key).ToArray();
                        foreach (string id in expired) sessions.Remove(id);
                        changed = expired.Length != 0;
                        if (hosting && peerClientId != null && !paired && now >= reservedUntilUtc)
                        {
                            if (secrets != null)
                            {
                                cancel = ControlMessage("cancel");
                                cancelTopic = Root + "/clients/" + peerClientId;
                            }
                            ClearPeer();
                        }
                    }
                    if (changed) SessionsChanged?.Invoke();
                    if (cancel != null)
                    {
                        SecurityVerificationFailed?.Invoke();
                        await Publish(cancelTopic!, cancel).ConfigureAwait(false);
                    }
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
                {
                    if (agreement == null)
                        CreateAgreement();
                    offer = new LobbyMessage
                    {
                        Type = "offer", SessionId = sessionId, ClientId = clientId,
                        HostName = username, PublicKey = ExportKey(),
                    };
                }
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
                    await ReceiveJoinResult(message).ConfigureAwait(false);
                else if (message.Type is "ready" or "verified" or "cancel")
                    ReceiveSecurityControl(message);
            }
            // Malformed or unauthenticated broker traffic must not escape the callback.
            catch (Exception exception) when (exception is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException or OverflowException) { }
            catch { HandleConnectionLost(); }
        }

        private void ReceiveOffer(LobbyMessage message)
        {
            if (!ValidId(message.SessionId) || !ValidId(message.ClientId)
                || string.IsNullOrWhiteSpace(message.HostName) || message.HostName.Length > 128 || !DiffieHellmanKeyExchange.IsValidPublicKey(message.PublicKey))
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
                || message.ReplyTopic != Root + "/clients/" + message.ClientId || !DiffieHellmanKeyExchange.IsValidPublicKey(message.PublicKey))
                return;
            LobbyMessage result;
            bool accepted = false;
            lock (sync)
            {
                bool sameReservation = reservedRequestId == message.RequestId && peerClientId == message.ClientId
                    && peerPublicKey == message.PublicKey;
                if (hosting && !paired && sessionId == message.SessionId && (peerClientId == null || sameReservation))
                {
                    if (!sameReservation)
                    {
                        if (agreement == null)
                            CreateAgreement();
                        secrets = agreement!.DeriveSession(message.PublicKey!, sessionId!, message.RequestId!,
                            clientId, message.ClientId!, isHost: true);
                        agreement.Dispose();
                        agreement = null;
                        peerPublicKey = message.PublicKey;
                        handshakeRequestId = message.RequestId;
                        isSessionHost = true;
                        verificationCancellation = new CancellationTokenSource();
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
                    Proof = accepted ? secrets!.CreateProof("accept") : null,
                };
            }
            if (accepted)
                await Publish(DiscoveryTopic, new LobbyMessage { Type = "withdraw", SessionId = message.SessionId, ClientId = clientId }).ConfigureAwait(false);
            await Publish(message.ReplyTopic!, result).ConfigureAwait(false);
        }

        private async Task ReceiveJoinResult(LobbyMessage message)
        {
            SessionSecrets? current;
            LobbyMessage ready;
            lock (sync)
            {
                if (pendingJoin == null || message.RequestId != pendingRequestId || message.SessionId != sessionId || message.ClientId != peerClientId)
                    return;
                if (message.Type == "reject")
                {
                    pendingJoin.TrySetException(new InvalidOperationException("The selected session is already occupied or no longer available."));
                    return;
                }
                if (message.PublicKey != expectedHostKey || secrets == null || !secrets.VerifyProof("accept", message.Proof))
                    return;
                current = secrets;
                ready = ControlMessage("ready");
            }
            await Publish(Root + "/clients/" + message.ClientId, ready).ConfigureAwait(false);
            StartSecurityVerification(current);
        }

        private void ReceiveGame(string topic, string payload)
        {
            PacketCategory category;
            string plaintext;
            bool notifyPeer;
            lock (sync)
            {
                if (!SecurityVerified || peerClientId == null || !topic.StartsWith(GameTopic(clientId, ""), StringComparison.Ordinal))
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
                using var cipher = new AesGcm(secrets!.ReceivingKey, 16);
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

        private bool SecurityVerified => secrets != null && locallyVerified && remotelyVerified;

        private void RequireSecurityVerification()
        {
            if (verifySecurityCode == null)
                throw new InvalidOperationException("A security-code verification callback is required before connecting to another player.");
        }

        private void CreateAgreement()
        {
            agreement?.Dispose();
            agreement = new DiffieHellmanKeyExchange();
            ownPublicKey = agreement.PublicKey;
        }

        // The confirmation proof covers the complete handshake and the sender's role.
        private LobbyMessage ControlMessage(string type) => new()
        {
            Type = type, SessionId = sessionId, ClientId = clientId,
            RequestId = handshakeRequestId, Proof = secrets!.CreateProof(type),
        };

        private void ReceiveSecurityControl(LobbyMessage message)
        {
            SessionSecrets? current = null;
            bool failed = false;
            lock (sync)
            {
                if (secrets == null || message.SessionId != sessionId || message.ClientId != peerClientId
                    || message.RequestId != handshakeRequestId || !secrets.VerifyProof(message.Type!, message.Proof))
                    return;
                if (message.Type == "cancel")
                {
                    // A completed game cannot be torn down by replaying a handshake control packet.
                    if (paired)
                        return;
                    pendingJoin?.TrySetException(new CryptographicException("The other player rejected the security verification."));
                    pendingJoin = null;
                    pendingRequestId = null;
                    ClearPeer();
                    failed = true;
                }
                else if (message.Type == "verified" || (message.Type == "ready" && isSessionHost))
                {
                    current = secrets;
                    if (message.Type == "verified")
                        remotelyVerified = true;
                    CompleteVerifiedJoin();
                }
            }
            if (failed)
                SecurityVerificationFailed?.Invoke();
            if (current != null)
                StartSecurityVerification(current);
        }

        private void StartSecurityVerification(SessionSecrets current)
        {
            CancellationToken token;
            lock (sync)
            {
                if (secrets != current || verificationStarted || verificationCancellation == null)
                    return;
                verificationStarted = true;
                token = verificationCancellation.Token;
            }
            _ = VerifyPeerAsync(current, token);
        }

        private async Task VerifyPeerAsync(SessionSecrets current, CancellationToken token)
        {
            try
            {
                string code;
                lock (sync)
                {
                    if (secrets != current)
                        return;
                    code = current.VerificationCode;
                }
                bool accepted = await verifySecurityCode!(code, token).WaitAsync(joinTimeout, token).ConfigureAwait(false);
                if (!accepted)
                    throw new CryptographicException("The security codes were not confirmed as matching.");
                LobbyMessage verified;
                string topic;
                lock (sync)
                {
                    if (secrets != current || token.IsCancellationRequested)
                        return;
                    // The peer can receive this confirmation before the broker acknowledges it.
                    locallyVerified = true;
                    verified = ControlMessage("verified");
                    topic = Root + "/clients/" + peerClientId;
                }
                await Publish(topic, verified).ConfigureAwait(false);
                lock (sync)
                {
                    if (secrets != current || token.IsCancellationRequested)
                        return;
                    // Do not release JoinAsync until our confirmation was actually sent.
                    verificationPublished = true;
                    CompleteVerifiedJoin();
                }
            }
            catch (Exception error)
            {
                await RejectSecurityAsync(current, error is TimeoutException
                    ? new TimeoutException("The security-code comparison timed out.")
                    : new CryptographicException("Security verification was cancelled or failed.")).ConfigureAwait(false);
            }
        }

        private void CompleteVerifiedJoin()
        {
            if (!SecurityVerified || !verificationPublished || pendingJoin == null)
                return;
            paired = true;
            var completion = pendingJoin;
            pendingJoin = null;
            pendingRequestId = null;
            completion.TrySetResult(true);
        }

        private async Task RejectSecurityAsync(SessionSecrets current, Exception error)
        {
            LobbyMessage cancel;
            string topic;
            lock (sync)
            {
                if (secrets != current)
                    return;
                cancel = ControlMessage("cancel");
                topic = Root + "/clients/" + peerClientId;
                pendingJoin?.TrySetException(error);
                pendingJoin = null;
                pendingRequestId = null;
                ClearPeer();
            }
            SecurityVerificationFailed?.Invoke();
            try { await Publish(topic, cancel).ConfigureAwait(false); } catch { }
        }

        private void ClearPeer()
        {
            verificationCancellation?.Cancel();
            verificationCancellation?.Dispose();
            verificationCancellation = null;
            secrets?.Dispose();
            secrets = null;
            agreement?.Dispose();
            agreement = null;
            ownPublicKey = null;
            peerPublicKey = null;
            handshakeRequestId = null;
            verificationStarted = locallyVerified = remotelyVerified = verificationPublished = false;
            isSessionHost = false;
            peerClientId = null;
            reservedRequestId = null;
            expectedHostKey = null;
            paired = false;
            sentSequence = receivedSequence = 0;
        }

        private string ExportKey() => ownPublicKey!;

        private static bool ValidId(string? value) => value != null && value.Length is >= 1 and <= 40
            && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

        private static byte[] AssociatedData(string topic, long sequence) => Encoding.UTF8.GetBytes(topic + "\n" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));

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
