using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TeknoParrot.UpdateSecurity;

// Run only in the trusted signing stage. No network or GitHub credentials are needed.
try
{
    switch (args)
    {
        case ["keygen", var secret, var pub]:
        {
            if (File.Exists(secret) || File.Exists(pub)) throw new IOException("Key already exists.");
            using var rsa = RSA.Create(3072);
            var pem = rsa.ExportEncryptedPkcs8PrivateKeyPem(Password(),
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600000));
            WriteNew(secret, Encoding.ASCII.GetBytes(pem), true);
            WriteNew(pub, PublicModulus(rsa));
            Console.WriteLine("Record this public key SHA-256 in the approved release configuration.");
            Console.WriteLine(Convert.ToHexString(SHA256.HashData(PublicModulus(rsa))));
            break;
        }
        case ["sign", var secret, var pub, var index, var output]:
        {
            var records = BuildRows(index);
            using var rsa = RSA.Create();
            rsa.ImportFromEncryptedPem(File.ReadAllText(secret), Password());
            var key = File.ReadAllBytes(pub);
            if (!PublicModulus(rsa).SequenceEqual(key)) throw new InvalidDataException("Signing key differs from the release key.");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var text = FormattableString.Invariant($"TP-UPDATES/1\t{now}\t{now + 7 * 86400}\n") + records;
            var payload = Encoding.ASCII.GetBytes(text);
            var signature = rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var result = payload.Concat(signature).ToArray();
            UpdateManifest.ParseWithKey(result, key);
            WriteNew(output, result);
            Console.WriteLine($"Signed {records.Count(c => c == '\n')} packages. Expires {DateTimeOffset.FromUnixTimeSeconds(now + 7 * 86400):O}");
            break;
        }
        case ["verify", var pub, var index, var input]:
        {
            var data = File.ReadAllBytes(input);
            var key = File.ReadAllBytes(pub);
            UpdateManifest.ParseWithKey(data, key);
            var text = Encoding.ASCII.GetString(data, 0, data.Length - key.Length);
            if (!text.AsSpan(text.IndexOf('\n') + 1).SequenceEqual(BuildRows(index)))
                throw new InvalidDataException("Signed catalog differs from the local package inventory.");
            Console.WriteLine("Signature, validity period, complete inventory and package hashes verified.");
            break;
        }
        default:
            Console.Error.WriteLine("""
                TPUpdateSigner keygen <encrypted.pem> <release.pub>
                TPUpdateSigner sign <encrypted.pem> <release.pub> <inventory.json> <updates-v1.tpm>
                TPUpdateSigner verify <release.pub> <inventory.json> <updates-v1.tpm>
                """);
            return 2;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Update signing failed. " + ex.Message);
    return 1;
}

static string Password()
{
    string? password = Environment.GetEnvironmentVariable("TP_UPDATE_KEY_PASSWORD");
    if (string.IsNullOrWhiteSpace(password) || password.Length < 20)
        throw new InvalidOperationException("Provide a strong TP_UPDATE_KEY_PASSWORD via the signing service (at least 20 characters).");
    return password;
}

static byte[] PublicModulus(RSA key)
{
    var parameters = key.ExportParameters(false);
    if (parameters.Modulus?.Length != 384 || !parameters.Exponent!.SequenceEqual(new byte[] { 1, 0, 1 }))
        throw new InvalidDataException("Expected RSA-3072 with the standard public exponent.");
    return parameters.Modulus;
}

static void WriteNew(string path, byte[] bytes, bool secret = false)
{
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
    if (secret && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using var stream = new FileStream(path, options);
    stream.Write(bytes);
    stream.Flush(true);
}

static string BuildRows(string index)
{
    var items = JsonSerializer.Deserialize<Artifact[]>(File.ReadAllBytes(index),
        new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
    if (items is not { Length: > 0 and <= 4096 }) throw new InvalidDataException("Supply a complete inventory.");
    var directory = Path.GetDirectoryName(Path.GetFullPath(index))!;
    var rows = new StringBuilder();
    foreach (var item in items.OrderBy(x => x.Platform, StringComparer.Ordinal).ThenBy(x => x.Component, StringComparer.Ordinal))
    {
        if (new[] { item.Platform, item.Component, item.Version, item.Url }.Any(
            field => string.IsNullOrEmpty(field) || field.Any(c => c < '!' || c > '~')))
            throw new InvalidDataException("Missing or invalid package metadata.");
        if (!item.Url.StartsWith("https://github.com/", StringComparison.Ordinal) ||
            !item.Url.Contains("/releases/download/", StringComparison.Ordinal))
        {
            if (item.Platform != "windows" || item.Component != "XDelta3" ||
                item.Url != "https://nzgamer41.win/TeknoParrot/TPRedists/xdelta3.zip")
                throw new InvalidDataException("Unexpected release URL for " + item.Component);
        }
        if (string.IsNullOrWhiteSpace(item.Path) || item.Path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Supply a trusted local package path.");
        using var file = new FileStream(Path.GetFullPath(item.Path, directory), FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = file.Length;
        var hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        if (file.Position != size || file.Length != size) throw new IOException("Package changed while hashing.");
        rows.AppendJoin('\t', item.Platform, item.Component, item.Version,
            size.ToString(CultureInfo.InvariantCulture), hash, item.Url).Append('\n');
    }
    return rows.ToString();
}

internal sealed record Artifact(string Platform, string Component, string Version, string Url, string Path);
