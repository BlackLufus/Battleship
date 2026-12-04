using Battleship.Core.Security;

namespace Battleship.Core.Tests
{
    public class EncryptionTests
    {
        [Theory]
        [InlineData("abcdefghijklmnop")]
        [InlineData("abcdefghijklmnopqrstuvwx")]
        [InlineData("abcdefghijklmnopqrstuvwxyz012345")]
        [InlineData("ääääääää")]
        public void LegacyPayloadRoundTripsWithValidUtf8KeyLength(string key)
        {
            const string plaintext = "Schuss,2,3 — Grüße";

            string? ciphertext = AdvancedEncryptionStandard.Encrypt(plaintext, key);

            Assert.NotNull(ciphertext);
            Assert.Equal(plaintext, AdvancedEncryptionStandard.Decrypt(ciphertext, key));
        }

        [Theory]
        [InlineData("")]
        [InlineData("short")]
        [InlineData("abcdefghijklmnopq")]
        public void InvalidKeyLengthIsRejectedWithoutThrowing(string key)
        {
            Assert.Null(AdvancedEncryptionStandard.Encrypt("payload", key));
            Assert.Null(AdvancedEncryptionStandard.Decrypt("not base64", key));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not base64")]
        [InlineData("AQIDBA==")]
        [InlineData("AAAAAAAAAAAAAAAAAAAA")]
        public void MalformedCiphertextIsRejectedWithoutThrowing(string ciphertext)
        {
            Assert.Null(AdvancedEncryptionStandard.Decrypt(ciphertext, "abcdefghijklmnop"));
        }

        [Fact]
        public void GeneratedKeysHaveTheExpectedFormatAndAreDistinct()
        {
            string[] keys = Enumerable.Range(0, 100)
                .Select(_ => AdvancedEncryptionStandard.CreateKey())
                .ToArray();

            Assert.All(keys, key => Assert.Matches("^[a-zA-Z0-9]{16}$", key));
            Assert.Equal(keys.Length, keys.Distinct().Count());
        }
    }
}
