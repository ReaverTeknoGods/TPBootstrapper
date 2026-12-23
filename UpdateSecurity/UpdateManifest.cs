// Shared by TPBootstrapper, both launchers and their patchers. Keep these copies identical.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TeknoParrot.UpdateSecurity
{
    public sealed class UpdateManifest
    {
        public const string CatalogUrl = "https://github.com/teknogods/TeknoParrot/releases/download/TPUpdateManifest/updates-v1.tpm";
        private const string PublicKeyName = "TeknoParrot.UpdatePublicKey";
        private const int SignatureBytes = 384;
        private const int MaxBytes = 1024 * 1024;
        private readonly Dictionary<string, Package> packages = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        private readonly byte[] signedBytes;
        private readonly long issued, expires;

        private UpdateManifest(byte[] data, long issued, long expires)
        {
            signedBytes = data;
            this.issued = issued;
            this.expires = expires;
        }

        public static async Task<UpdateManifest> FetchAsync(HttpClient client, CancellationToken ct)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var token = timeout.Token;
                using (var response = await client.GetAsync(CatalogUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaxBytes)
                        throw new InvalidDataException("The signed update manifest is too large.");
                    using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var cancel = token.Register(source.Dispose))
                    using (var buffer = new MemoryStream())
                    {
                        byte[] chunk = new byte[16384];
                        int count;
                        while ((count = await source.ReadAsync(chunk, 0, chunk.Length, token).ConfigureAwait(false)) != 0)
                        {
                            if (buffer.Length + count > MaxBytes)
                                throw new InvalidDataException("The signed update manifest is too large.");
                            buffer.Write(chunk, 0, count);
                        }
                        token.ThrowIfCancellationRequested();
                        return Parse(buffer.ToArray());
                    }
                }
            }
        }

        public static UpdateManifest LoadForArchive(string zipPath)
        {
            using (var file = new FileStream(zipPath + ".tpm", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length <= SignatureBytes || file.Length > MaxBytes)
                    throw new InvalidDataException("Invalid staged manifest size.");
                using (var reader = new BinaryReader(file))
                    return Parse(reader.ReadBytes((int)file.Length));
            }
        }

        public void SaveForArchive(string zipPath)
        {
            CheckTime();
            var path = zipPath + ".tpm";
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(signedBytes, 0, signedBytes.Length);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        public static UpdateManifest Parse(byte[] bytes)
        {
            using (var key = typeof(UpdateManifest).Assembly.GetManifestResourceStream(PublicKeyName))
            {
                if (key == null || key.Length != SignatureBytes)
                    throw new InvalidDataException("This build has no valid update key. Install a signed-update build.");
                using (var reader = new BinaryReader(key))
                {
                    var modulus = reader.ReadBytes(SignatureBytes);
                    var verified = ParseWithKey(bytes, modulus);
                    verified.RememberIssueTime(modulus);
                    return verified;
                }
            }
        }

        // Shared by the launcher, installer and patcher within one user profile.
        // A signed but superseded snapshot must not reauthorize an older package.
        private void RememberIssueTime(byte[] modulus)
        {
            var root = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (Path.DirectorySeparatorChar != '\\' || string.IsNullOrWhiteSpace(root))
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
                throw new InvalidDataException("No private application directory for update verification.");

            var directory = Path.Combine(root, "TeknoParrot", "UpdateTrust");
            Directory.CreateDirectory(directory);
            string path;
            using (var hash = SHA256.Create())
                path = Path.Combine(directory, BitConverter.ToString(hash.ComputeHash(modulus)).Replace("-", "") + ".stamp");

            // Serialize readers and writers across processes. If busy, fail closed and let the user retry.
            using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                bool existing = File.Exists(path);
                if (existing)
                {
                    if (new FileInfo(path).Length > 20) throw Malformed();
                    long previous = Positive(File.ReadAllText(path));
                    if (issued < previous)
                        throw new InvalidDataException("An older signed update manifest was returned. Refresh and try again.");
                    if (issued == previous) return;
                }
                string temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temp, issued.ToString(CultureInfo.InvariantCulture));
                    if (existing) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }

        // The separate signing tool uses this parser for a pre-publication self-check.
        internal static UpdateManifest ParseWithKey(byte[] bytes, byte[] modulus)
        {
            if (bytes == null || bytes.Length <= SignatureBytes || bytes.Length > MaxBytes)
                throw new InvalidDataException("Invalid signed update manifest size.");
            if (modulus.Length != SignatureBytes || modulus[0] < 128 || (modulus[SignatureBytes - 1] & 1) == 0)
                throw new InvalidDataException("Invalid update public key.");
            var data = (byte[])bytes.Clone();
            int length = data.Length - SignatureBytes;
            var signature = new byte[SignatureBytes];
            Buffer.BlockCopy(data, length, signature, 0, signature.Length);
            using (var rsa = RSA.Create())
            {
                rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = new byte[] { 1, 0, 1 } });
                if (!rsa.VerifyData(data, 0, length, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw new InvalidDataException("Invalid update manifest signature. No update was authorized.");
            }
            for (int i = 0; i < length; i++)
            {
                byte b = data[i];
                if (b != '\t' && b != '\n' && (b < 32 || b > 126)) throw Malformed();
            }
            var lines = Encoding.ASCII.GetString(data, 0, length).Split('\n');
            if (lines.Length < 3 || lines.Length > 4098 || lines[lines.Length - 1] != "") throw Malformed();
            var header = lines[0].Split('\t');
            if (header.Length != 3 || header[0] != "TP-UPDATES/1") throw Malformed();
            var manifest = new UpdateManifest(data, Positive(header[1]), Positive(header[2]));
            manifest.CheckTime();
            for (int i = 1; i < lines.Length - 1; i++)
            {
                var fields = lines[i].Split('\t');
                if (fields.Length != 6 || !ValidIdentity(fields[0], fields[1]) ||
                    !Version.TryParse(fields[2], out var version) || version.Revision < 0 || version.ToString() != fields[2] ||
                    fields[4].Length != 64 || !ValidUrl(fields[5])) throw Malformed();
                var digest = new byte[32];
                for (int j = 0; j < digest.Length; j++)
                {
                    if (!byte.TryParse(fields[4].Substring(j * 2, 2), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out digest[j])) throw Malformed();
                }
                var identity = fields[0] + "\t" + fields[1];
                if (manifest.packages.ContainsKey(identity)) throw Malformed();
                manifest.packages.Add(identity, new Package(manifest, fields[2], Positive(fields[3]), digest, fields[5]));
            }
            return manifest;
        }

        private static InvalidDataException Malformed() => new InvalidDataException("Malformed or ambiguous signed update manifest.");

        private static long Positive(string text)
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value <= 0 || text[0] == '0') throw Malformed();
            return value;
        }

        private static bool ValidIdentity(string platform, string component)
        {
            if ((platform != "windows" && platform != "linux" && platform != "android") ||
                string.IsNullOrEmpty(component) || component.Length > 128 || component[0] == '.') return false;
            foreach (var c in component)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
                    c == '_' || c == '-' || c == '.' || c == '+')) return false;
            return true;
        }

        private static bool ValidUrl(string text)
        {
            return text.Length <= 2048 && text.StartsWith("https://", StringComparison.Ordinal) &&
                text.IndexOfAny(new[] { ' ', '\\', '#', '?' }) == -1 &&
                Uri.TryCreate(text, UriKind.Absolute, out var url) && url.IsDefaultPort &&
                url.UserInfo.Length == 0 && url.Host.Length > 0 && url.AbsoluteUri == text;
        }

        private void CheckTime()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (issued > now + 300 || expires <= now || expires <= issued || expires - issued > 14 * 86400)
                throw new InvalidDataException("The signed update manifest is expired or outside its validity period. Check the clock and refresh.");
        }

        public Package RequireStaged(string platform, string component, string version)
        {
            CheckTime();
            if (!ValidIdentity(platform, component) || !packages.TryGetValue(platform + "\t" + component, out var entry) ||
                entry.Version != version)
                throw new InvalidDataException("This component and version are absent from the signed update manifest. Refresh and try again.");
            return entry;
        }

        public Package Require(string platform, string component, string version, string downloadUrl)
        {
            var entry = RequireStaged(platform, component, version);
            if (entry.Url != downloadUrl)
                throw new InvalidDataException("The download URL differs from the signed update manifest.");
            return entry;
        }

        public sealed class Package
        {
            private readonly UpdateManifest catalog;
            private readonly byte[] digest;
            internal string Version { get; }
            internal string Url { get; }
            public long Size { get; }

            internal Package(UpdateManifest catalog, string version, long size, byte[] digest, string url)
            {
                this.catalog = catalog;
                Version = version;
                Size = size;
                this.digest = digest;
                Url = url;
            }

            public void Verify(Stream stream)
            {
                if (!stream.CanRead || !stream.CanSeek || stream.Length != Size)
                    throw new InvalidDataException("Unexpected update package length.");
                stream.Position = 0;
                try
                {
                    using (var hash = SHA256.Create())
                        VerifyDigest(stream.Length, hash.ComputeHash(stream));
                }
                finally { stream.Position = 0; }
            }

            public void VerifyDigest(long size, byte[] sha256)
            {
                catalog.CheckTime();
                if (size != Size || sha256 == null || sha256.Length != digest.Length)
                    throw new InvalidDataException("Unexpected update package length or digest.");
                for (int i = 0; i < digest.Length; i++)
                    if (sha256[i] != digest[i])
                        throw new InvalidDataException("The update does not match the signed SHA-256 digest. Discard it and retry.");
            }
        }
    }
}
