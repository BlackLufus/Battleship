using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Battleship.Core.Security
{
    /// <summary>
    /// Creates ephemeral P-256 keys and binds derived secrets to the complete handshake.
    /// </summary>
    internal sealed class DiffieHellmanKeyExchange : IDisposable
    {
        internal const string Protocol = "battelship/lobby/v3";
        private const string P256Oid = "1.2.840.10045.3.1.7";
        private readonly ECDiffieHellman agreement = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] publicKey;
        private bool disposed;

        public DiffieHellmanKeyExchange()
        {
            publicKey = agreement.ExportSubjectPublicKeyInfo();
        }

        public string PublicKey
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return Convert.ToBase64String(publicKey);
            }
        }

        public static bool IsValidPublicKey(string? encodedKey)
        {
            try
            {
                using var peer = ImportPublicKey(encodedKey);
                return true;
            }
            catch (CryptographicException) { return false; }
        }

        public SessionSecrets DeriveSession(string peerPublicKey, string sessionId, string requestId,
            string hostClientId, string guestClientId, bool isHost)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentException.ThrowIfNullOrEmpty(sessionId);
            ArgumentException.ThrowIfNullOrEmpty(requestId);
            ArgumentException.ThrowIfNullOrEmpty(hostClientId);
            ArgumentException.ThrowIfNullOrEmpty(guestClientId);
            if (hostClientId == guestClientId)
                throw new ArgumentException("The host and guest must have distinct client IDs.");

            using var peer = ImportPublicKey(peerPublicKey);
            byte[] peerKey = peer.ExportSubjectPublicKeyInfo();
            if (publicKey.AsSpan().SequenceEqual(peerKey))
                throw new CryptographicException("A peer must use a distinct ephemeral public key.");

            // Length prefixes and canonical SPKI encodings avoid ambiguous transcripts.
            byte[] transcript = EncodeFields(
                Encoding.UTF8.GetBytes(Protocol), Encoding.UTF8.GetBytes(sessionId),
                Encoding.UTF8.GetBytes(requestId), Encoding.UTF8.GetBytes(hostClientId),
                Encoding.UTF8.GetBytes(guestClientId), isHost ? publicKey : peerKey,
                isHost ? peerKey : publicKey);
            byte[] transcriptHash = SHA256.HashData(transcript);
            byte[]? rawSecret = null;
            byte[]? hostToGuest = null;
            byte[]? guestToHost = null;
            byte[]? confirmationKey = null;
            byte[]? verificationMaterial = null;
            bool transferred = false;
            try
            {
                rawSecret = agreement.DeriveRawSecretAgreement(peer.PublicKey);
                hostToGuest = Derive("host-to-guest");
                guestToHost = Derive("guest-to-host");
                confirmationKey = Derive("key-confirmation");
                verificationMaterial = Derive("verification-code");
                string hex = Convert.ToHexString(verificationMaterial);
                string verificationCode = string.Join(" ", Enumerable.Range(0, 8).Select(index => hex.Substring(index * 8, 8)));
                var secrets = new SessionSecrets(isHost ? hostToGuest : guestToHost,
                    isHost ? guestToHost : hostToGuest, confirmationKey, transcriptHash, verificationCode, isHost);
                transferred = true;
                return secrets;

                byte[] Derive(string label) => HKDF.DeriveKey(HashAlgorithmName.SHA256,
                    rawSecret!, 32, transcriptHash, Encoding.UTF8.GetBytes(Protocol + "/" + label));
            }
            finally
            {
                if (rawSecret != null) CryptographicOperations.ZeroMemory(rawSecret);
                if (verificationMaterial != null) CryptographicOperations.ZeroMemory(verificationMaterial);
                if (!transferred)
                {
                    if (hostToGuest != null) CryptographicOperations.ZeroMemory(hostToGuest);
                    if (guestToHost != null) CryptographicOperations.ZeroMemory(guestToHost);
                    if (confirmationKey != null) CryptographicOperations.ZeroMemory(confirmationKey);
                    CryptographicOperations.ZeroMemory(transcriptHash);
                }
            }
        }

        private static ECDiffieHellman ImportPublicKey(string? encodedKey)
        {
            if (string.IsNullOrWhiteSpace(encodedKey) || encodedKey.Length > 256)
                throw new CryptographicException("Invalid peer public key.");
            var peer = ECDiffieHellman.Create();
            try
            {
                byte[] bytes = Convert.FromBase64String(encodedKey);
                peer.ImportSubjectPublicKeyInfo(bytes, out int consumed);
                ECParameters parameters = peer.ExportParameters(false);
                if (consumed != bytes.Length || !parameters.Curve.IsNamed
                    || parameters.Curve.Oid.Value != P256Oid || peer.KeySize != 256)
                    throw new CryptographicException("The peer must use a complete P-256 public key.");
                return peer;
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
            {
                peer.Dispose();
                throw new CryptographicException("Invalid peer public key.", exception);
            }
            catch
            {
                peer.Dispose();
                throw;
            }
        }

        internal static byte[] EncodeFields(params byte[][] fields)
        {
            using var stream = new MemoryStream();
            Span<byte> length = stackalloc byte[sizeof(int)];
            foreach (byte[] field in fields)
            {
                BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
                stream.Write(length);
                stream.Write(field);
            }
            return stream.ToArray();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            agreement.Dispose();
        }
    }

    /// <summary>
    /// Owns the directional session keys and role-bound handshake confirmations.
    /// </summary>
    internal sealed class SessionSecrets : IDisposable
    {
        private readonly byte[] sendingKey;
        private readonly byte[] receivingKey;
        private readonly byte[] confirmationKey;
        private readonly byte[] transcriptHash;
        private readonly bool isHost;
        private string verificationCode;
        private bool disposed;

        internal SessionSecrets(byte[] sendingKey, byte[] receivingKey, byte[] confirmationKey,
            byte[] transcriptHash, string verificationCode, bool isHost)
        {
            this.sendingKey = sendingKey;
            this.receivingKey = receivingKey;
            this.confirmationKey = confirmationKey;
            this.transcriptHash = transcriptHash;
            this.verificationCode = verificationCode;
            this.isHost = isHost;
        }

        public byte[] SendingKey { get { ObjectDisposedException.ThrowIf(disposed, this); return sendingKey; } }
        public byte[] ReceivingKey { get { ObjectDisposedException.ThrowIf(disposed, this); return receivingKey; } }
        public string VerificationCode { get { ObjectDisposedException.ThrowIf(disposed, this); return verificationCode; } }

        public string CreateProof(string purpose)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            byte[] proof = ComputeProof(purpose, isHost);
            try { return Convert.ToBase64String(proof); }
            finally { CryptographicOperations.ZeroMemory(proof); }
        }

        public bool VerifyProof(string purpose, string? proof)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (proof == null || proof.Length > 64)
                return false;
            Span<byte> supplied = stackalloc byte[32];
            if (!Convert.TryFromBase64String(proof, supplied, out int written) || written != supplied.Length)
                return false;
            byte[] expected = ComputeProof(purpose, !isHost);
            try { return CryptographicOperations.FixedTimeEquals(expected, supplied); }
            finally
            {
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(supplied);
            }
        }

        private byte[] ComputeProof(string purpose, bool senderIsHost)
        {
            ArgumentException.ThrowIfNullOrEmpty(purpose);
            byte[] input = DiffieHellmanKeyExchange.EncodeFields(
                Encoding.UTF8.GetBytes(DiffieHellmanKeyExchange.Protocol + "/proof"),
                transcriptHash, Encoding.UTF8.GetBytes(senderIsHost ? "host" : "guest"),
                Encoding.UTF8.GetBytes(purpose));
            return HMACSHA256.HashData(confirmationKey, input);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            CryptographicOperations.ZeroMemory(sendingKey);
            CryptographicOperations.ZeroMemory(receivingKey);
            CryptographicOperations.ZeroMemory(confirmationKey);
            CryptographicOperations.ZeroMemory(transcriptHash);
            verificationCode = string.Empty;
        }
    }
}
