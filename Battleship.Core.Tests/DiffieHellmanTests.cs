using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Battleship.Core.Security;

namespace Battleship.Core.Tests
{
    public class DiffieHellmanTests
    {
        [Fact]
        public void PeersDeriveMatchingDirectionalKeysAndTheSameVerificationCode()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var hostSecrets = Derive(host, guest, true);
            using var guestSecrets = Derive(guest, host, false);

            Assert.True(DiffieHellmanKeyExchange.IsValidPublicKey(host.PublicKey));
            Assert.True(DiffieHellmanKeyExchange.IsValidPublicKey(guest.PublicKey));
            Assert.Equal(32, hostSecrets.SendingKey.Length);
            Assert.Equal(32, hostSecrets.ReceivingKey.Length);
            Assert.True(hostSecrets.SendingKey.SequenceEqual(guestSecrets.ReceivingKey));
            Assert.True(hostSecrets.ReceivingKey.SequenceEqual(guestSecrets.SendingKey));
            Assert.False(hostSecrets.SendingKey.SequenceEqual(hostSecrets.ReceivingKey));
            Assert.True(hostSecrets.VerificationCode == guestSecrets.VerificationCode);
            bool hasExpectedCodeFormat = Regex.IsMatch(hostSecrets.VerificationCode, "^[A-F0-9]{8}( [A-F0-9]{8}){7}$");
            Assert.True(hasExpectedCodeFormat);
        }

        [Theory]
        [InlineData("session")]
        [InlineData("request")]
        [InlineData("host")]
        [InlineData("guest")]
        public void ChangingAnyHandshakeIdentifierChangesTheKeysAndProofs(string changedField)
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var original = Derive(host, guest, true);
            using var changed = guest.DeriveSession(host.PublicKey,
                changedField == "session" ? "another-session" : "session",
                changedField == "request" ? "another-request" : "request",
                changedField == "host" ? "another-host" : "host",
                changedField == "guest" ? "another-guest" : "guest", false);

            Assert.False(original.SendingKey.SequenceEqual(changed.ReceivingKey));
            Assert.False(original.ReceivingKey.SequenceEqual(changed.SendingKey));
            Assert.False(original.VerificationCode == changed.VerificationCode);
            Assert.False(changed.VerifyProof("accept", original.CreateProof("accept")));
        }

        [Fact]
        public void ChangingThePeerKeyChangesTheSessionSecrets()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var replacementGuest = new DiffieHellmanKeyExchange();
            using var original = Derive(host, guest, true);
            using var replaced = Derive(host, replacementGuest, true);

            Assert.False(original.SendingKey.SequenceEqual(replaced.SendingKey));
            Assert.False(original.VerificationCode == replaced.VerificationCode);
        }

        [Fact]
        public void AManInTheMiddleCanConfirmBothLegsButCannotMatchTheRealPeersVerificationCodes()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var attackerTowardHost = new DiffieHellmanKeyExchange();
            using var attackerTowardGuest = new DiffieHellmanKeyExchange();

            // The attacker replaces each public key while preserving the visible identities.
            using var realHost = Derive(host, attackerTowardHost, true);
            using var attackerAsGuest = Derive(attackerTowardHost, host, false);
            using var realGuest = Derive(guest, attackerTowardGuest, false);
            using var attackerAsHost = Derive(attackerTowardGuest, guest, true);

            Assert.True(attackerAsGuest.VerifyProof("accept", realHost.CreateProof("accept")));
            Assert.True(realHost.VerifyProof("ready", attackerAsGuest.CreateProof("ready")));
            Assert.True(realGuest.VerifyProof("accept", attackerAsHost.CreateProof("accept")));
            Assert.True(attackerAsHost.VerifyProof("ready", realGuest.CreateProof("ready")));
            Assert.True(realHost.VerificationCode == attackerAsGuest.VerificationCode);
            Assert.True(realGuest.VerificationCode == attackerAsHost.VerificationCode);

            // Comparing the complete codes out of band detects the substituted keys.
            Assert.False(realHost.VerificationCode == realGuest.VerificationCode);
        }

        [Fact]
        public void LengthPrefixesDistinguishOtherwiseAmbiguousContexts()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var first = host.DeriveSession(guest.PublicKey, "ab", "c", "host", "guest", true);
            using var second = host.DeriveSession(guest.PublicKey, "a", "bc", "host", "guest", true);

            Assert.False(first.SendingKey.SequenceEqual(second.SendingKey));
            Assert.False(first.VerificationCode == second.VerificationCode);
        }

        [Fact]
        public void CanonicalPublicKeyEncodingProducesTheSameTranscript()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            string wrappedGuestKey = guest.PublicKey.Insert(40, "\r\n");
            using var hostSecrets = host.DeriveSession(wrappedGuestKey, "session", "request", "host", "guest", true);
            using var guestSecrets = Derive(guest, host, false);

            Assert.True(hostSecrets.SendingKey.SequenceEqual(guestSecrets.ReceivingKey));
            Assert.True(hostSecrets.VerificationCode == guestSecrets.VerificationCode);
        }

        [Fact]
        public void ProofsAreBoundToTheSenderRolePurposeAndTranscript()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var hostSecrets = Derive(host, guest, true);
            using var guestSecrets = Derive(guest, host, false);
            string hostProof = hostSecrets.CreateProof("accept");
            string guestProof = guestSecrets.CreateProof("accept");

            Assert.True(guestSecrets.VerifyProof("accept", hostProof));
            Assert.True(hostSecrets.VerifyProof("accept", guestProof));
            Assert.False(hostSecrets.VerifyProof("accept", hostProof));
            Assert.False(guestSecrets.VerifyProof("accept", guestProof));
            Assert.False(guestSecrets.VerifyProof("ready", hostProof));

            byte[] modifiedProof = Convert.FromBase64String(hostProof);
            modifiedProof[0] ^= 1;
            Assert.False(guestSecrets.VerifyProof("accept", Convert.ToBase64String(modifiedProof)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not base64")]
        [InlineData("AQIDBA==")]
        public void MalformedProofsAreRejected(string? proof)
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var secrets = Derive(host, guest, true);

            Assert.False(secrets.VerifyProof("accept", proof));
            Assert.False(secrets.VerifyProof("accept", new string('A', 1000)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("not base64")]
        [InlineData("AQIDBA==")]
        public void InvalidPublicKeysAreRejected(string? publicKey)
        {
            using var own = new DiffieHellmanKeyExchange();

            Assert.False(DiffieHellmanKeyExchange.IsValidPublicKey(publicKey));
            Assert.Throws<CryptographicException>(() => own.DeriveSession(publicKey!, "session", "request", "host", "guest", true));
            Assert.False(DiffieHellmanKeyExchange.IsValidPublicKey(new string('A', 1000)));
        }

        [Fact]
        public void OtherCurvesAndTrailingBytesAreRejected()
        {
            using var own = new DiffieHellmanKeyExchange();
            using var peer = new DiffieHellmanKeyExchange();
            using var wrongCurve = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
            string wrongKey = Convert.ToBase64String(wrongCurve.ExportSubjectPublicKeyInfo());
            // This public secp256k1 fixture also has 256 bits but is not P-256.
            const string wrongSameSizeKey = "MFYwEAYHKoZIzj0CAQYFK4EEAAoDQgAETuhcCxMdCpe//Q7UG95556gkuvRZTg8HJB0oOxvfYgT9Sm9IG2VrTSWVsjnWxHfkx7vJ+XyKgOS5MkuLyYca+g==";
            string trailingKey = Convert.ToBase64String(Convert.FromBase64String(peer.PublicKey).Concat(new byte[] { 0 }).ToArray());

            foreach (string key in new[] { wrongKey, wrongSameSizeKey, trailingKey })
            {
                Assert.False(DiffieHellmanKeyExchange.IsValidPublicKey(key));
                Assert.Throws<CryptographicException>(() => own.DeriveSession(key, "session", "request", "host", "guest", true));
            }
            Assert.Throws<CryptographicException>(() => own.DeriveSession(own.PublicKey, "session", "request", "host", "guest", true));
        }

        [Fact]
        public void DisposingSecretsClearsPreviouslyReturnedKeysAndPreventsReuse()
        {
            using var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            var secrets = Derive(host, guest, true);
            byte[] sendingKey = secrets.SendingKey;
            byte[] receivingKey = secrets.ReceivingKey;

            secrets.Dispose();
            secrets.Dispose();

            Assert.True(sendingKey.All(value => value == 0));
            Assert.True(receivingKey.All(value => value == 0));
            Assert.Throws<ObjectDisposedException>(() => secrets.SendingKey);
            Assert.Throws<ObjectDisposedException>(() => secrets.ReceivingKey);
            Assert.Throws<ObjectDisposedException>(() => secrets.VerificationCode);
            Assert.Throws<ObjectDisposedException>(() => secrets.CreateProof("accept"));
            Assert.Throws<ObjectDisposedException>(() => secrets.VerifyProof("accept", null));
        }

        [Fact]
        public void DisposingTheEphemeralKeyPreventsFurtherAgreementButKeepsDerivedSecretsUsable()
        {
            var host = new DiffieHellmanKeyExchange();
            using var guest = new DiffieHellmanKeyExchange();
            using var hostSecrets = Derive(host, guest, true);
            using var guestSecrets = Derive(guest, host, false);
            host.Dispose();
            host.Dispose();

            Assert.Throws<ObjectDisposedException>(() => host.PublicKey);
            Assert.Throws<ObjectDisposedException>(() => Derive(host, guest, true));
            Assert.True(guestSecrets.VerifyProof("accept", hostSecrets.CreateProof("accept")));
        }

        private static SessionSecrets Derive(DiffieHellmanKeyExchange own, DiffieHellmanKeyExchange peer, bool isHost)
            => own.DeriveSession(peer.PublicKey, "session", "request", "host", "guest", isHost);
    }
}
