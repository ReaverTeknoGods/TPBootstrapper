using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using TeknoParrot.UpdateSecurity;

namespace TPBootstrapper;

internal readonly record struct PackageProgress(string Phase, long Completed, long Total, bool Bytes = false);

internal sealed class PhaseProgress(IProgress<PackageProgress>? progress, string phase, long total, bool bytes = false)
{
    private long _percent = -1;
    private long _lastUpdate;

    internal void Report(long completed)
    {
        if (progress == null) return;
        long percent = completed * 100 / total;
        long now = Environment.TickCount64;
        if (percent == _percent && now - _lastUpdate < 100) return;
        _percent = percent;
        _lastUpdate = now;
        progress.Report(new PackageProgress(phase, completed, total, bytes));
    }
}

internal sealed class PackageDelivery(HttpClient client, string cache)
{
    private const string Endpoint = "https://teknoparrot.com/api/updates/windows/";

    public async Task<WindowsCatalog> CatalogAsync(CancellationToken token)
    {
        var manifest = await UpdateManifest.FetchAsync(client, token);
        return WindowsCatalog.Parse(await client.GetStringAsync(Endpoint + "components", token), manifest);
    }

    public async Task CheckApprovalAsync(CoreItem launcher, CancellationToken token)
    {
        launcher.RequireSigned();
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "migration");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("Upgrades are temporarily unavailable. You can keep using 1.0 or restore a local backup.");
        var approval = JsonSerializer.Deserialize<MigrationApproval>(await response.Content.ReadAsStringAsync(token),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (approval == null) throw new InvalidDataException("Missing upgrade approval.");
        approval.RequireMatch(launcher, typeof(PackageDelivery).Assembly.GetName().Version);
    }

    // Recheck signed metadata before any request or cache access. Hash the actual bytes
    // once and hold the verified file open exclusively through extraction.
    public async Task<HashSet<string>> ExtractAsync(CoreItem package, string stage, IProgress<PackageProgress> progress,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        package.RequireSigned();
        SafePackage.CheckLinks(cache);
        Directory.CreateDirectory(cache);
        var path = Path.Combine(cache, package.Sha256 + ".partial");
        SafePackage.CheckLinks(path);
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        var download = new PhaseProgress(progress, "Downloading", package.Bytes, bytes: true);
        if (file.Length > package.Bytes) file.SetLength(0);
        if (file.Length < package.Bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, package.Url);
            if (file.Length != 0) request.Headers.Range = new RangeHeaderValue(file.Length, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK)
                file.SetLength(0);
            else if (response.StatusCode != HttpStatusCode.PartialContent ||
                response.Content.Headers.ContentRange?.From != file.Length ||
                response.Content.Headers.ContentRange?.Length != package.Bytes)
                throw new InvalidDataException("The download did not match the requested file range. Retry the download.");
            file.Position = file.Length;
            download.Report(file.Position);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var source = await response.Content.ReadAsStreamAsync(token);
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                int read = await source.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                if (file.Position + read > package.Bytes) throw new InvalidDataException("Download exceeds expected size.");
                await file.WriteAsync(buffer.AsMemory(0, read), token);
                download.Report(file.Position);
            }
        }
        else download.Report(file.Length);
        if (file.Length != package.Bytes)
            throw new InvalidDataException("Incomplete download. Retry to resume.");
        token.ThrowIfCancellationRequested();
        file.Position = 0;
        var verification = new PhaseProgress(progress, "Verifying download", package.Bytes, bytes: true);
        verification.Report(0);
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            int read;
            while ((read = await file.ReadAsync(buffer, token)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                verification.Report(file.Position);
            }
            token.ThrowIfCancellationRequested();
            byte[] digest = hash.GetHashAndReset();
            if (Convert.ToHexString(digest) != package.Sha256)
            {
                file.SetLength(0);
                throw new InvalidDataException("Package verification failed. Retry with a fresh download.");
            }
            package.VerifyDigest(file.Length, digest);
        }
        file.Position = 0;
        var files = await SafePackage.ExtractAsync(file, stage, token, progress);
        await file.DisposeAsync();
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return files;
    }
}

internal static class SafePackage
{
    private static readonly Regex Reserved = new(
        @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void CheckLinks(string path) => UpgradeFiles.Root(path);

    internal static async Task<HashSet<string>> ExtractAsync(Stream package, string stage, CancellationToken token,
        IProgress<PackageProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        CheckLinks(stage);
        if (Directory.EnumerateFileSystemEntries(stage).Any())
            throw new IOException("An empty staging area is required.");
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is 0 or > 100000)
            throw new InvalidDataException("Invalid archive entry count.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archiveDirectories = new List<string>();
        var files = new List<(ZipArchiveEntry Entry, string Destination)>();
        const long unpackedLimit = 12L * 1024 * 1024 * 1024;
        long budget = unpackedLimit;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName.Replace('/', '\\');
            bool directory = path.EndsWith('\\');
            if (directory) path = path[..^1];
            var kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if (path.Length > 1000 || !unique.Add(path) || Path.IsPathRooted(path) ||
                path.Split('\\').Any(part => string.IsNullOrWhiteSpace(part) || part.EndsWith('.') ||
                    part.EndsWith(' ') || Reserved.IsMatch(part) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (kind != 0 && kind != (directory ? 0x4000 : 0x8000)) || (directory && entry.Length != 0))
                throw new InvalidDataException("Archive contains an unsafe or duplicate path.");
            if (directory)
            {
                archiveDirectories.Add(path);
                continue;
            }
            if (entry.Length > budget) throw new InvalidDataException("Archive exceeds the unpacked size limit.");
            budget -= entry.Length;
            files.Add((entry, Path.Combine(stage, path)));
        }
        if (files.Count == 0) throw new InvalidDataException("The ZIP contains no files.");
        UpgradeFiles.EnsureSpace(stage, unpackedLimit - budget);
        unique.ExceptWith(archiveDirectories);
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { stage };
        var extraction = new PhaseProgress(progress, "Extracting files", files.Count);
        int completed = 0;
        extraction.Report(0);
        var buffer = new byte[81920];
        foreach (var (entry, target) in files)
        {
            token.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(target)!;
            if (created.Add(parent)) Directory.CreateDirectory(parent);
            await ExtractFileAsync(entry, target, buffer, token);
            extraction.Report(++completed);
        }
        token.ThrowIfCancellationRequested();
        return unique;
    }

    private static async Task ExtractFileAsync(ZipArchiveEntry entry, string target, byte[] buffer, CancellationToken token)
    {
        using var input = entry.Open();
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous);
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            if (output.Position + read > entry.Length)
                throw new InvalidDataException("An extracted file exceeds its declared size.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (output.Length != entry.Length) throw new InvalidDataException("An extracted file has an incorrect length.");
    }
}
