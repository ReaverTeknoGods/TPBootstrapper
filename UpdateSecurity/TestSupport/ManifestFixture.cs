// Test assembly only. The ephemeral private key is never part of the application.
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TeknoParrot.UpdateSecurity.Tests
{
    public static class ManifestFixture
    {
        public static string Row(string platform, string component, string version, string downloadUrl, byte[] packageBytes)
        {
            using (var hash = SHA256.Create())
                return Row(platform, component, version, downloadUrl, packageBytes.LongLength, hash.ComputeHash(packageBytes));
        }

        public static string Row(string platform, string component, string version, string downloadUrl, long length, byte[] sha256)
        {
            return string.Join("\t", platform, component, version, length.ToString(CultureInfo.InvariantCulture),
                BitConverter.ToString(sha256).Replace("-", "").ToLowerInvariant(), downloadUrl);
        }

        // Freeze the clock for independent fixture catalogs in one test run.
        private static readonly long issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        public static byte[] Create(params string[] rows)
        {
            return Sign("TP-UPDATES/1\t" + issued + "\t" + (issued + 86400) + "\n" + string.Join("\n", rows) + "\n");
        }

        public static byte[] Sign(string text)
        {
            var payload = Encoding.ASCII.GetBytes(text);
            using (var key = RSA.Create())
            {
                key.FromXmlString(File.ReadAllText(Environment.GetEnvironmentVariable("TP_TEST_UPDATE_KEY")
                    ?? throw new InvalidOperationException("Set TP_TEST_UPDATE_KEY to the temporary TestKey.xml path.")));
                var signature = key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var result = new byte[payload.Length + signature.Length];
                payload.CopyTo(result, 0);
                signature.CopyTo(result, payload.Length);
                return result;
            }
        }
    }
}
