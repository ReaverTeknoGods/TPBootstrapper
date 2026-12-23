using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TeknoParrot.UpdateSecurity;
using TeknoParrot.UpdateSecurity.Tests;
using TPBootstrapper;

if (args is ["--catalog", var responseFile])
{
    // Replay saved responses locally. Never emit package digests, URLs or release notes.
    string body = File.ReadAllText(responseFile);
    var result = WindowsCatalog.Parse(body);
    Console.WriteLine("Feed format only. This diagnostic does not verify signatures or authorize installation.");
    using var document = JsonDocument.Parse(body);
    var components = document.RootElement.EnumerateArray().ToArray();
    var main = result.LauncherPackage;
    Console.WriteLine($"{components.Length} entries. Launcher {main.Name} {main.Version} {Path.GetFileName(main.Url.LocalPath)}");
    Console.WriteLine($"{result.Modules.Count} modules accepted, {result.Unavailable.Count} unavailable.");
    foreach (var component in components)
    {
        string name = component.GetProperty("component").GetString()!;
        if (name == main.Name) continue;
        var accepted = result.Modules.SingleOrDefault(m => m.Name == name);
        if (accepted != null)
            Console.WriteLine($"Accepted {name} {accepted.Version} -> {ModuleLayout.Folder(name)}");
        else if (result.Unavailable.Contains(name))
            Console.WriteLine($"Unavailable {name}");
        else
            Console.WriteLine($"Excluded {name}");
    }
    return;
}

int passed = 0;
void Expect(bool result, string label)
{
    if (!result) throw new Exception("FAIL " + label);
    Console.WriteLine("PASS " + label);
    passed++;
}

void Reject(Action action, string label)
{
    try { action(); }
    catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
    { Expect(true, label); return; }
    throw new Exception("Accepted " + label);
}

async Task RejectAsync(Func<Task> action, string label)
{
    try { await action(); }
    catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or OperationCanceledException or HttpRequestException)
    { Expect(true, label); return; }
    throw new Exception("Accepted " + label);
}

static byte[] Zip(params (string Name, int Attributes)[] files)
{
    using var bytes = new MemoryStream();
    using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        foreach (var (name, attributes) in files)
        {
            var entry = zip.CreateEntry(name);
            entry.ExternalAttributes = attributes;
            using var output = entry.Open();
            output.Write("test"u8);
        }
    return bytes.ToArray();
}

WindowsFeedFixture.Check(Expect);
var workspace = Directory.CreateTempSubdirectory("tp-installer-tests-");
string Folder(string name) => Directory.CreateDirectory(Path.Combine(workspace.FullName, name)).FullName;
Console.WriteLine("Synthetic installations in " + workspace.FullName);
var archive = Zip(("libs/test.dll", 0));
var digest = Convert.ToHexString(SHA256.HashData(archive));
const string releaseName = "2.0.0.234";
const string packageName = "TeknoParrotUi-2.0.0.234-win-x64.zip";
const string key = WindowsCatalog.Launcher;
object Asset(string name, string tag = key) => new
{
    name, size = archive.Length, digest = "sha256:" + digest,
    browser_download_url = $"https://github.com/teknogods/TeknoParrot/releases/download/{tag}/{name}"
};
object Entry(string name, string version, params object[] assets) => new
{
    component = name, release = new { name = version, tag_name = name, assets }
};
var classic = Entry("TeknoParrotUI", "1.0.0.999", Asset("TeknoParrotUi.zip", "TeknoParrotUi"));
var launcher = Entry(key, releaseName, Asset("TeknoParrotUi-2.0.0.234-linux-x64.zip"), Asset(packageName), Asset("checksums.txt"));
var module = Entry("TeknoH1", "TeknoH1_1.0.0.45", Asset("TeknoH1.sha256", "TeknoH1"), Asset("TeknoH1.zip", "TeknoH1"));
string Feed(params object[] entries) => JsonSerializer.Serialize(entries);
var feed = Feed(classic, launcher, module, Entry("Unknown", "1.0.0.0", Asset("unknown.zip")));
var catalog = WindowsCatalog.Parse(feed);
var ui = catalog.LauncherPackage;
Expect(ui.Name == key && ui.Url.AbsoluteUri.EndsWith(packageName) && ui.Version == new Version(releaseName), "select 2.0 Windows ZIP only");
Expect(catalog.Modules.Count == 1 && catalog.Modules[0].Name == "TeknoH1" && catalog.Unavailable.SequenceEqual(["Unknown"]), "filter inherited classic, retired and unknown components");
Expect(WindowsCatalog.Parse(feed.Replace(releaseName + "\",\"tag_name", "TeknoParrotUI_" + releaseName + "\",\"tag_name")).LauncherPackage == ui, "prefixed release title");
Reject(() => WindowsCatalog.Parse(Feed(classic)), "no fallback to classic");
Reject(() => WindowsCatalog.Parse(Feed(launcher, launcher)), "duplicate channel");
Reject(() => WindowsCatalog.Parse(Feed(Entry(key, releaseName, Asset(packageName), Asset(packageName)))), "ambiguous Windows assets");
Reject(() => WindowsCatalog.Parse(Feed(Entry(key, releaseName, Asset("TeknoParrotUi-2.0.0.234-linux-x64.zip")))), "wrong platform");
Reject(() => WindowsCatalog.Parse(Feed(Entry(key, "2.0.0.235", Asset(packageName)))), "disagreeing versions");
Reject(() => WindowsCatalog.Parse(feed.Replace("github.com/", "example.org/")), "untrusted URL");
Reject(() => WindowsCatalog.Parse(feed.Replace("sha256:", "")), "missing digest");
Reject(() => WindowsCatalog.Parse(feed.Replace("/download/" + key, "/download/Other")), "different release tag");
Expect(ModuleLayout.Folder("SegaApi") == "TeknoParrot" && ModuleLayout.Folder("TeknoParrotN2") == "N2" &&
    ModuleLayout.Folder("EXVSonTP") == @"Tools\EXVSonTP", "module Windows destinations");
Reject(() => ModuleLayout.Folder(@"..\UserProfiles"), "unknown module path");

var approval = new MigrationApproval("2.0.0.12", releaseName, ui.Url.AbsoluteUri, digest);
var installer = typeof(WindowsCatalog).Assembly.GetName().Version;
approval.RequireMatch(ui, installer);
Expect(installer == new Version(2, 0, 0, 12), "approved installer version");
Reject(() => approval.RequireMatch(ui with { Sha256 = new string('0', 64) }, installer), "changed approved digest");
Reject(() => approval.RequireMatch(ui, new Version("2.0.0.11")), "retired installer");
var stub = new Stub();
using var client = new HttpClient(stub);
var cache = Folder("cache");
var delivery = new PackageDelivery(client, cache);
const string manifestUrl = "https://github.com/teknogods/TeknoParrot/releases/download/TPUpdateManifest/updates-v1.tpm";
var unsigned = catalog;
var deniedStage = Folder("rejected packages");
var noProgress = new InlineProgress(_ => throw new Exception("Unauthenticated download started"));
await RejectAsync(() => delivery.ExtractAsync(ui, deniedStage, noProgress, default), "unsigned diagnostic parse cannot authorize a download");
await RejectAsync(() => delivery.CheckApprovalAsync(ui, default), "website approval cannot authorize an unsigned launcher");
Reject(() => ModuleInstall.Add(deniedStage, deniedStage, catalog.Modules.Single(), default), "unsigned module cannot be installed");
static string Row(CoreItem item, byte[] data) =>
    ManifestFixture.Row("windows", item.Name, item.Version.ToString(), item.Url.AbsoluteUri, data);
var signed = ManifestFixture.Create(Row(ui, archive), Row(catalog.Modules.Single(), archive));
byte[]? manifest = null;
stub.Response = request =>
{
    if (request.RequestUri!.AbsoluteUri == manifestUrl)
        return manifest == null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest) };
    Expect(request.RequestUri!.AbsolutePath == "/api/updates/windows/components", "Windows catalog endpoint");
    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) };
};
await RejectAsync(() => delivery.CatalogAsync(default), "missing signed manifest");
var tampered = signed.ToArray();
tampered[^1] ^= 1;
manifest = tampered;
await RejectAsync(() => delivery.CatalogAsync(default), "invalid signature");
manifest = signed.ToArray();
manifest[manifest.AsSpan().IndexOf("TeknoH1"u8) + 6] ^= 1;
await RejectAsync(() => delivery.CatalogAsync(default), "modified manifest payload");
var expired = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();
manifest = ManifestFixture.Sign($"TP-UPDATES/1\t{expired}\t{expired + 86400}\n{Row(ui, archive)}\n");
await RejectAsync(() => delivery.CatalogAsync(default), "correctly signed expired manifest");
var previous = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
manifest = ManifestFixture.Sign($"TP-UPDATES/1\t{previous}\t{previous + 86400}\n{Row(ui, archive)}\n");
await RejectAsync(() => delivery.CatalogAsync(default), "signed but superseded launcher manifest still within its validity period");
manifest = ManifestFixture.Create(ManifestFixture.Row("linux", ui.Name, ui.Version.ToString(), ui.Url.AbsoluteUri, archive));
await RejectAsync(() => delivery.CatalogAsync(default), "signed package from a different platform");
manifest = ManifestFixture.Create(Row(ui, new byte[archive.Length]));
await RejectAsync(() => delivery.CatalogAsync(default), "launcher digest differs from signed release");
manifest = ManifestFixture.Create(Row(ui, archive));
var limited = await delivery.CatalogAsync(default);
Expect(limited.Modules.Count == 0 && limited.Unavailable.Contains("TeknoH1"), "unsigned optional components stay unavailable");
manifest = signed;
catalog = await delivery.CatalogAsync(default);
ui = catalog.LauncherPackage;
Expect(catalog.Modules.Single().Name == "TeknoH1", "signed optional component available");
stub.Response = _ => throw new Exception("Unexpected package request before authentication");
foreach (var mismatch in new[]
{
    ui with { Bytes = ui.Bytes + 1 },
    ui with { Version = new Version("2.0.0.235") },
    ui with { Url = catalog.Modules.Single().Url },
    ui with { Name = "TeknoH1" },
    ui with { Sha256 = new string('0', 64) }
})
    await RejectAsync(() => delivery.ExtractAsync(mismatch, deniedStage, noProgress, default), "changed release metadata rejected before transfer");
Expect(!Directory.EnumerateFileSystemEntries(deniedStage).Any() && !Directory.EnumerateFileSystemEntries(cache).Any(),
    "rejected updates leave cache and destination untouched");
stub.Response = request =>
{
    Expect(request.RequestUri!.AbsolutePath == "/api/updates/windows/migration" &&
        request.Headers.CacheControl?.NoStore == true, "fresh upgrade approval on demand");
    return new HttpResponseMessage(HttpStatusCode.NotFound);
};
await RejectAsync(() => delivery.CheckApprovalAsync(ui, default), "paused upgrade");
stub.Response = _ => new HttpResponseMessage(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(approval, new JsonSerializerOptions(JsonSerializerDefaults.Web))) };
await delivery.CheckApprovalAsync(ui, default);

var empty = Folder("empty installation");
Expect(InstallTarget.FromArguments(["--migrate-from", empty]) == empty, "absolute path with spaces");
Reject(() => InstallTarget.FromArguments(["--migrate-from", "."]), "relative handoff");
Reject(() => InstallTarget.FromArguments(["--migrate-from", empty, "--yes"]), "unexpected silent option");
var target = InstallTarget.Inspect(empty);
Expect(target.Kind == InstallKind.Empty, "empty directory");
var oldVersion = new Version("1.0.0.999");
var preferences = Folder("preferences");
var source = InstallTarget.Classify(empty, oldVersion, false, null, false);
source.SuppressReminder(true, preferences);
Expect(!Directory.EnumerateFileSystemEntries(preferences).Any(), "restoring an empty folder leaves reminder choices alone");
source.SuppressReminder(false, preferences);
var reminders = Path.Combine(preferences, "TeknoParrot", "Migration", UpgradeFiles.Id(empty));
Expect(File.ReadAllText(Path.Combine(reminders, "classic-reminder-1.0.0.999")) == "keep" &&
    Directory.GetFiles(reminders).Length == 1, "migration dismisses only the source 1.0 build");
Expect(InstallTarget.Classify(empty, oldVersion, false, null, false).Kind == InstallKind.Classic, "classic x86 launcher");
Expect(InstallTarget.Classify(empty, oldVersion, true, ui.Version, true).Kind == InstallKind.Unknown, "mixed install");
Expect(InstallTarget.Classify(empty, ui.Version, true, ui.Version, false).Kind == InstallKind.Unknown, "missing host configuration");
var modern = InstallTarget.Classify(empty, ui.Version, true, ui.Version, true);
modern.RequirePackage(ui);
Expect(modern.Kind == InstallKind.Modern, "same-version repair");
Reject(() => modern.RequirePackage(ui with { Version = new Version("2.0.0.230") }), "no downgrade");
Reject(() => modern.RequirePackage(catalog.Modules.Single()), "module cannot act as launcher");
File.WriteAllText(Path.Combine(empty, "ParrotData.xml"), "untouched");
Expect(InstallTarget.Inspect(empty).Kind == InstallKind.Unknown, "settings without launcher require review");
Reject(() => target.RequireUnchanged(), "changed installation after review");
File.WriteAllText(Path.Combine(empty, UpgradeFiles.Marker), "pending");
Expect(InstallTarget.Inspect(empty).Kind == InstallKind.Interrupted, "interrupted install before detection");

// Failed fresh installs can leave empty nested launcher folders and a private stage
// from a process which never got as far as its normal cleanup handler.
var retryRoot = Folder("failed fresh install");
var retryTx = new UpgradeTransaction(retryRoot, Folder("retry snapshots"));
var abandoned = LauncherUpgrade.CreateStage(retryRoot);
var retryPayload = new Dictionary<string, FileStamp?>();
foreach (var file in new[] { UpgradeFiles.Player, @"libs\fr\test.dll", @"GameProfiles\demo.xml", @"Native\SDL3\win-x64\SDL3.dll" })
{
    var path = Path.Combine(abandoned, file);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, "fixture");
    retryPayload.Add(file, UpgradeFiles.Stamp(path));
}
var beforeInstall = retryTx.Snapshot(retryPayload.Keys, default);
var trial = retryTx.Seal(beforeInstall, releaseName, false, UpgradeTransaction.ReadSnapshot(beforeInstall), retryPayload);
await RejectAsync(() => retryTx.InstallAsync(trial, abandoned, () => throw new IOException("interrupted"), default), "fresh install interrupted after writes");
Expect(retryTx.State().Pending == null && !File.Exists(Path.Combine(retryRoot, UpgradeFiles.Player)) &&
    Directory.Exists(Path.Combine(retryRoot, "libs", "fr")), "transaction reverted the files and left empty launcher folders");
Expect(InstallTarget.Inspect(retryRoot).Kind == InstallKind.Empty && File.Exists(Path.Combine(abandoned, UpgradeFiles.Player)),
    "retry after a crash preserves the old private stage");
var newStage = LauncherUpgrade.CreateStage(retryRoot);
new InstallTarget(retryRoot, InstallKind.Empty).RequireUnchanged(newStage);
LauncherUpgrade.DiscardStage(newStage);
File.WriteAllText(Path.Combine(abandoned, "unrecognized.txt"), "keep");
Expect(InstallTarget.Inspect(retryRoot).Kind == InstallKind.Unknown, "protect unrelated content even under a valid stage name");
File.Delete(Path.Combine(abandoned, "unrecognized.txt"));
LauncherUpgrade.DiscardStage(abandoned);
Expect(InstallTarget.Inspect(retryRoot).Kind == InstallKind.Empty, "retry after automatic rollback with empty launcher folders");
File.WriteAllText(Path.Combine(retryRoot, "libs", "fr", "other.dll"), "keep");
Expect(InstallTarget.Inspect(retryRoot).Kind == InstallKind.Unknown, "nested files in otherwise empty launcher folders block fresh install");
foreach (var folder in new[] { "UserProfiles", "Games", UpgradeFiles.StagePrefix + "not-a-guid",
    UpgradeFiles.StagePrefix + new string('a', 32) + "-copy" })
{
    var otherRoot = Folder("protect " + folder);
    Directory.CreateDirectory(Path.Combine(otherRoot, folder));
    Expect(InstallTarget.Inspect(otherRoot).Kind == InstallKind.Unknown, "protect folder " + folder);
}
var fakeStage = Folder("invalid stage");
File.WriteAllText(Path.Combine(fakeStage, UpgradeFiles.StagePrefix + Guid.NewGuid().ToString("N")), "keep");
Expect(InstallTarget.Inspect(fakeStage).Kind == InstallKind.Unknown, "a file with a stage-like name must be kept");
var linksRoot = Folder("linked leftover");
var nested = Directory.CreateDirectory(Path.Combine(linksRoot, "Haptics")).FullName;
try
{
    Directory.CreateSymbolicLink(Path.Combine(nested, "linked"), Folder("link target"));
    Expect(InstallTarget.Inspect(linksRoot).Kind == InstallKind.Unknown, "a link inside empty launcher folders blocks retry");
    var redirected = Folder("redirected stage");
    Directory.CreateSymbolicLink(Path.Combine(redirected, UpgradeFiles.StagePrefix + Guid.NewGuid().ToString("N")), nested);
    Expect(InstallTarget.Inspect(redirected).Kind == InstallKind.Unknown, "a stage symlink is never ignored");
}
catch (UnauthorizedAccessException) { Console.WriteLine("SKIP symlink creation needs Developer Mode or permission"); }

var root = Folder("new");
var stage = LauncherUpgrade.CreateStage(root);
var fresh = new InstallTarget(root, InstallKind.Empty);
fresh.RequireUnchanged(stage);
var partial = Path.Combine(cache, digest + ".partial");
await File.WriteAllBytesAsync(partial, archive);
await RejectAsync(() => delivery.ExtractAsync(unsigned.LauncherPackage, stage, noProgress, default), "complete cache still requires signed metadata");
Expect(!Directory.EnumerateFileSystemEntries(stage).Any(), "no extraction from an unauthorized cache");
await File.WriteAllBytesAsync(partial, archive[..12]);
stub.Response = request =>
{
    Expect(request.Headers.Range?.Ranges.Single().From == 12, "resumable transfer");
    var content = new ByteArrayContent(archive[12..]);
    content.Headers.ContentRange = new ContentRangeHeaderValue(12, archive.Length - 1, archive.Length);
    return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
};
var updates = new List<PackageProgress>();
var progress = new InlineProgress(updates.Add);
var paths = await delivery.ExtractAsync(ui, stage, progress, default);
Expect(paths.SetEquals([@"LIBS\test.dll"]) && paths.Single() == @"libs\test.dll", "case-insensitive relative Windows paths");
Expect(updates.SequenceEqual([
    new PackageProgress("Downloading", 12, archive.Length, true),
    new PackageProgress("Downloading", archive.Length, archive.Length, true),
    new PackageProgress("Verifying download", 0, archive.Length, true),
    new PackageProgress("Verifying download", archive.Length, archive.Length, true),
    new PackageProgress("Extracting files", 0, 1),
    new PackageProgress("Extracting files", 1, 1)
]), "resumed byte counts, full digest and file progress in order");
Expect(File.ReadAllText(Path.Combine(stage, "libs", "test.dll")) == "test" && !File.Exists(partial), "verified extraction to isolated stage");
LauncherUpgrade.DiscardStage(stage);
Expect(!Directory.EnumerateFileSystemEntries(root).Any(), "cancelled fresh install");
var moduleRoot = Folder("components");
var moduleStage = LauncherUpgrade.CreateStage(moduleRoot);
var signedModule = catalog.Modules.Single();
var changedBytes = archive.ToArray();
changedBytes[0] ^= 1;
stub.Response = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(changedBytes) };
await RejectAsync(() => delivery.ExtractAsync(signedModule, moduleStage, progress, default), "same-size modified module download rejected");
Expect(!Directory.EnumerateFileSystemEntries(moduleStage).Any(), "no module staging after digest mismatch");
stub.Response = request =>
{
    Expect(request.RequestUri == signedModule.Url, "signed module download URL");
    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
};
await delivery.ExtractAsync(signedModule, moduleStage, progress, default);
ModuleInstall.Add(moduleRoot, moduleStage, signedModule, default);
Expect(File.ReadAllText(Path.Combine(moduleRoot, signedModule.Name, "libs", "test.dll")) == "test", "install signed optional component");
LauncherUpgrade.DiscardStage(moduleStage);
stage = LauncherUpgrade.CreateStage(root);
await File.WriteAllBytesAsync(partial, new byte[archive.Length]);
updates.Clear();
await RejectAsync(() => delivery.ExtractAsync(ui, stage, progress, default), "corrupt complete cache");
Expect(!Directory.EnumerateFileSystemEntries(stage).Any() && updates.All(p => p.Phase != "Extracting files") &&
    new FileInfo(partial).Length == 0, "corrupt cache cleared before extraction");
stub.Response = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
await RejectAsync(() => delivery.ExtractAsync(ui, stage, progress, new CancellationToken(true)), "cancel download");
foreach (string path in new[] { "../escape", @"..\escape", "C:/escape", "/absolute", "dir//file", "lib/a:stream", "AUX.txt", "file.", "x /child" })
    await RejectAsync(() => SafePackage.ExtractAsync(new MemoryStream(Zip(("innocent", 0), (path, 0))), stage, default), "reject " + path);
await RejectAsync(() => SafePackage.ExtractAsync(new MemoryStream(Zip(("a", 0), ("A", 0))), stage, default), "case collision");
await RejectAsync(() => SafePackage.ExtractAsync(new MemoryStream(Zip(("link", unchecked((int)0xA0000000)))), stage, default), "ZIP link");
await RejectAsync(() => SafePackage.ExtractAsync(new MemoryStream(Zip(("junction", 0x400))), stage, default), "ZIP reparse point");
Expect(!Directory.EnumerateFileSystemEntries(stage).Any(), "validate whole archive before extraction");
var moduleFile = Path.Combine(stage, "TeknoH1.exe");
File.WriteAllText(moduleFile, "new");
ModuleInstall.Add(root, stage, catalog.Modules.Single(), default);
File.WriteAllText(moduleFile, "different");
Reject(() => ModuleInstall.Add(root, stage, catalog.Modules.Single(), default), "do not replace installed modules");
Expect(File.ReadAllText(Path.Combine(root, "TeknoH1", "TeknoH1.exe")) == "new", "module unchanged");
LauncherUpgrade.DiscardStage(stage);

// The first file spans multiple transfer and digest buffers. Explicit directories are not files.
using var multi = new MemoryStream();
using (var zip = new ZipArchive(multi, ZipArchiveMode.Create, true))
{
    zip.CreateEntry("libs/");
    using (var first = zip.CreateEntry("libs/first.bin", CompressionLevel.NoCompression).Open())
        first.Write(new byte[256 * 1024]);
    using var second = zip.CreateEntry("libs/second.bin").Open();
    second.Write("second"u8);
}
var payload = multi.ToArray();
var large = ui with { Bytes = payload.Length, Sha256 = Convert.ToHexString(SHA256.HashData(payload)) };
large = large with { Manifest = UpdateManifest.Parse(ManifestFixture.Create(Row(large, payload))) };
var saved = Path.Combine(cache, large.Sha256 + ".partial");
stub.Response = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
foreach (string phase in new[] { "Downloading", "Verifying download", "Extracting files" })
{
    stage = LauncherUpgrade.CreateStage(root);
    using var stop = new CancellationTokenSource();
    updates.Clear();
    var cancel = new InlineProgress(p =>
    {
        updates.Add(p);
        if (p.Phase == phase && p.Completed > 0 && p.Completed < p.Total) stop.Cancel();
    });
    try
    {
        await delivery.ExtractAsync(large, stage, cancel, stop.Token);
        throw new Exception("Ignored cancellation during " + phase);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    var last = updates.Last();
    bool unpacking = phase == "Extracting files";
    Expect(last.Phase == phase && last.Completed > 0 && last.Completed < last.Total &&
        last.Total == (unpacking ? 2 : large.Bytes) && last.Bytes == !unpacking &&
        new FileInfo(saved).Length == (phase == "Downloading" ? last.Completed : large.Bytes),
        "cancel at intermediate progress and preserve received bytes during " + phase);
    Expect(unpacking
        ? new FileInfo(Path.Combine(stage, "libs", "first.bin")).Length == 256 * 1024 &&
            !File.Exists(Path.Combine(stage, "libs", "second.bin"))
        : !Directory.EnumerateFileSystemEntries(stage).Any(), "stop staging on cancellation during " + phase);
    LauncherUpgrade.DiscardStage(stage);
}
stage = LauncherUpgrade.CreateStage(root);
stub.Response = _ => throw new Exception("Unexpected request for a complete download");
updates.Clear();
paths = await delivery.ExtractAsync(large, stage, progress, default);
Expect(updates.First() == new PackageProgress("Downloading", large.Bytes, large.Bytes, true) &&
    updates.Any(p => p.Phase == "Verifying download" && p.Completed == large.Bytes) &&
    updates.Last() == new PackageProgress("Extracting files", 2, 2) && !File.Exists(saved),
    "retry rechecks a complete cache and counts only files");
Expect(paths.SetEquals([@"libs\first.bin", @"libs\second.bin"]) &&
    File.ReadAllText(Path.Combine(stage, "libs", "second.bin")) == "second", "extract multiple files in one directory");
LauncherUpgrade.DiscardStage(stage);

// Exercise the publication boundary after package validation with tiny, local files.
var freshData = Folder("isolated fresh preferences");
var freshFiles = new HashSet<string>(UpgradeFiles.Names)
{
    @"GameProfiles\1.xml", @"GameProfiles\2.xml", @"libs\fr\sample.dll", "TeknoParrotUi.dll",
    "TeknoParrotUi.runtimeconfig.json", "ParrotPatcher.exe", UpgradeFiles.Player
};
string ExtractFixture(string destination)
{
    var dir = LauncherUpgrade.CreateStage(destination);
    foreach (var name in freshFiles)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture " + name);
    }
    return dir;
}
var installed = Folder("direct install");
Directory.CreateDirectory(Path.Combine(installed, "libs", "fr"));
var initial = InstallTarget.Inspect(installed, localAppData: freshData);
var sourceStage = ExtractFixture(installed);
var steps = new List<PackageProgress>();
var reporter = new InlineProgress(steps.Add);
File.WriteAllText(Path.Combine(sourceStage, "libs", "extra.dll"), "unexpected");
Reject(() => FreshInstall.Publish(initial, ui, sourceStage, freshFiles, reporter, default, freshData),
    "unlisted file cannot ride along in a directory move");
File.Delete(Path.Combine(sourceStage, "libs", "extra.dll"));
var settings = Path.Combine(installed, "ParrotData.xml");
File.WriteAllText(settings, "keep me");
Reject(() => FreshInstall.Publish(initial, ui, sourceStage, freshFiles, reporter, default, freshData),
    "new settings appearing during extraction block publication");
Expect(File.ReadAllText(settings) == "keep me" && !File.Exists(Path.Combine(installed, UpgradeFiles.Marker)),
    "no writes before the final empty folder check");
File.Delete(settings);
var playerPath = Path.Combine(installed, UpgradeFiles.Player);
using (var cancel = new CancellationTokenSource())
{
    var stop = new InlineProgress(step =>
    {
        if (step.Completed > 0) cancel.Cancel();
    });
    try
    {
        FreshInstall.Publish(initial, ui, sourceStage, freshFiles, stop, cancel.Token, freshData);
        throw new Exception("Missing cancellation after first move.");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
}
LauncherUpgrade.DiscardStage(sourceStage);
var interrupted = InstallTarget.Inspect(installed, localAppData: freshData);
Expect(interrupted.Kind == InstallKind.Resume && interrupted.PendingPackage == ui.Sha256 && !File.Exists(playerPath),
    "interrupted fresh install can resume and never exposes the launcher early");
Reject(() => interrupted.RequirePackage(ui with { Sha256 = new string('0', 64) }), "resume requires the original release");
var moved = freshFiles.First(name => File.Exists(Path.Combine(installed, name)));
var changed = Path.Combine(installed, moved);
File.WriteAllText(changed, "later edit");
sourceStage = ExtractFixture(installed);
Reject(() => FreshInstall.Publish(interrupted, ui, sourceStage, freshFiles, reporter, default, freshData),
    "resume refuses to replace a file changed after interruption");
Expect(File.ReadAllText(changed) == "later edit" && !File.Exists(playerPath), "edits stay in place");
File.WriteAllText(changed, "fixture " + moved);
steps.Clear();
FreshInstall.Publish(interrupted, ui, sourceStage, freshFiles, reporter, default, freshData);
LauncherUpgrade.DiscardStage(sourceStage);
Expect(freshFiles.All(name => File.ReadAllText(Path.Combine(installed, name)) == "fixture " + name) &&
    !File.Exists(Path.Combine(installed, UpgradeFiles.Marker)) && !Directory.EnumerateFileSystemEntries(freshData).Any(),
    "resume finishes in place without creating migration or backup data");
Expect(steps.Last().Completed == freshFiles.Count && steps.Last().Total == freshFiles.Count &&
    steps.Any(s => s.Phase == "Installing files" && s.Completed > 0 && s.Completed < s.Total),
    "publishing counts committed files, including whole folders");
var raceRoot = Folder("last moment collision");
var race = InstallTarget.Inspect(raceRoot, localAppData: freshData);
var raceStage = ExtractFixture(raceRoot);
var occupied = Path.Combine(raceRoot, UpgradeFiles.Player);
var collide = new InlineProgress(step =>
{
    if (step.Completed == 0) File.WriteAllText(occupied, "other launcher");
});
Reject(() => FreshInstall.Publish(race, ui, raceStage, freshFiles, collide, default, freshData),
    "a late launcher collision cannot overwrite another file");
Expect(File.ReadAllText(occupied) == "other launcher" && File.Exists(Path.Combine(raceRoot, UpgradeFiles.Marker)),
    "late collision leaves the other file untouched and blocks startup");
LauncherUpgrade.DiscardStage(raceStage);

// Exercise real transaction commits and rollback on temporary files, without a network request or process launch.
var repair = Folder("repair");
var storage = Folder("snapshots");
var tx = new UpgradeTransaction(repair, storage);
var entryPoint = Path.Combine(repair, UpgradeFiles.Player);
File.WriteAllText(entryPoint, "previous");
File.WriteAllText(Path.Combine(repair, "ParrotData.xml"), "settings");
string stage2 = LauncherUpgrade.CreateStage(repair);
var stagedExe = Path.Combine(stage2, UpgradeFiles.Player);
File.WriteAllText(stagedExe, "next");
var snapshot = tx.Snapshot([UpgradeFiles.Player], default);
var checkpoint = tx.Seal(snapshot, releaseName, true, UpgradeTransaction.ReadSnapshot(snapshot),
    new() { [UpgradeFiles.Player] = UpgradeFiles.Stamp(stagedExe) });
await tx.InstallAsync(checkpoint, stage2, () => Task.CompletedTask, default);
Expect(File.ReadAllText(entryPoint) == "next" && tx.State().Classic == checkpoint, "commit with explicit health success");
tx.Restore(tx.State(), default);
Expect(File.ReadAllText(entryPoint) == "previous" && File.ReadAllText(Path.Combine(repair, "ParrotData.xml")) == "settings", "offline restore");
await RejectAsync(() => tx.InstallAsync(checkpoint, stage2, () => throw new IOException("health failure"), default), "failed health probe");
Expect(File.ReadAllText(entryPoint) == "previous" && tx.State().Pending == null, "automatic rollback");
LauncherUpgrade.DiscardStage(stage2);
bool paused = false;
bool badSignature = false;
int windowRequests = 0;
stub.Response = request =>
{
    Interlocked.Increment(ref windowRequests);
    if (request.RequestUri!.AbsoluteUri == manifestUrl)
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(badSignature ? tampered : signed) };
    if (request.RequestUri!.AbsolutePath.EndsWith("/migration"))
        return new HttpResponseMessage(paused ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(approval, new JsonSerializerOptions(JsonSerializerDefaults.Web))) };
    return new HttpResponseMessage(HttpStatusCode.OK)
        { Content = request.RequestUri!.AbsolutePath.EndsWith(".zip") ? new ByteArrayContent(archive) : new StringContent(feed) };
};
WindowTests.Run(Folder("window"), delivery, ui.Sha256, value => paused = value, value => badSignature = value,
    () => windowRequests, Expect);
Console.WriteLine($"{passed} checks passed.");

sealed class InlineProgress(Action<PackageProgress> action) : IProgress<PackageProgress>
{
    public void Report(PackageProgress value) => action(value);
}

sealed class Stub : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Response { get; set; } = _ => throw new NotSupportedException();
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Response(request));
    }
}
