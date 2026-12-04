namespace Battleship.Core.Network
{
    public sealed class OnlineSession
    {
        public string SessionId { get; }
        public string HostName { get; }
        internal string HostClientId { get; }
        internal string PublicKey { get; }
        internal DateTime LastSeenUtc { get; }

        internal OnlineSession(string sessionId, string hostName, string hostClientId, string publicKey, DateTime lastSeenUtc)
        {
            SessionId = sessionId;
            HostName = hostName;
            HostClientId = hostClientId;
            PublicKey = publicKey;
            LastSeenUtc = lastSeenUtc;
        }
    }
}
