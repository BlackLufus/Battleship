using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Battleship.Core.Security
{
    public class AdvancedEncryptionStandard
    {
        public static readonly string pattern = @"[a-zA-Z0-9]";

        public static string CreateKey()
        {
            return RandomString(16);
        }

        private static string RandomString(int length)
        {
            // Generate each character with a cryptographically secure random source.
            const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            return new string(
                Enumerable.Range(0, length)
                    .Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)])
                    .ToArray()
            );
        }

        public static string? Encrypt(string plaintext, string key)
        {
            byte[]? keyBytes = GetKeyBytes(key);
            if (keyBytes == null)
                return null;

            // Create a new instance of the AES encryption algorithm
            using (Aes aes = Aes.Create())
            {
                aes.Key = keyBytes;
                // Preserve the existing wire format for legacy MQTT connections.
                aes.IV = new byte[16];
                // Create an encryptor to perform the stream transform
                ICryptoTransform encryptor = aes.CreateEncryptor(aes.Key, aes.IV);
                // Create the streams used for encryption
                using (MemoryStream ms = new MemoryStream())
                {
                    // Create a CryptoStream using the encryptor
                    using (
                        CryptoStream cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write)
                    )
                    {
                        using (StreamWriter sw = new StreamWriter(cs))
                        {
                            sw.Write(plaintext);
                        }
                    }
                    // Return the encrypted payload in the existing Base64 format.
                    var encryptedData = ms.ToArray();

                    return Convert.ToBase64String(encryptedData);
                }
            }
        }

        // Method to decrypt data
        public static string? Decrypt(string ciphertext, string key)
        {
            byte[]? keyBytes = GetKeyBytes(key);
            if (keyBytes == null || string.IsNullOrEmpty(ciphertext))
                return null;

            try
            {
                using (Aes aes = Aes.Create())
                {
                    aes.Key = keyBytes;
                    // Preserve the existing wire format for legacy MQTT connections.
                    aes.IV = new byte[16];
                    // Create a decryptor to perform the stream transform.
                    using ICryptoTransform decryptor = aes.CreateDecryptor(aes.Key, aes.IV);
                    using (MemoryStream ms = new MemoryStream(Convert.FromBase64String(ciphertext)))
                    {
                        using (CryptoStream cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read))
                        {
                            using (StreamReader sr = new StreamReader(cs))
                            {
                                return sr.ReadToEnd();
                            }
                        }
                    }
                }
            }
            catch (FormatException)
            {
                return null;
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static byte[]? GetKeyBytes(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;

            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            return keyBytes.Length is 16 or 24 or 32 ? keyBytes : null;
        }

        public static void test()
        {
            // Report only the round-trip result; never log keys or payloads.
            string plaintext = "This is some sensitive data!";
            string key = CreateKey();

            var ciphertext = Encrypt(plaintext, key);

            var decrypted = Decrypt(ciphertext!, key);

            Debug.WriteLine($"AES round-trip succeeded: {decrypted == plaintext}");
        }
    }
}
