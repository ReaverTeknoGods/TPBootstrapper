using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using static TPBootstrapper.UpgradeFiles;

namespace TPBootstrapper;

internal sealed class UpgradeReview
{
    internal required UpgradeTransaction Transaction { get; init; }
    internal required Checkpoint Point { get; init; }
    internal required string Stage { get; init; }
    internal required bool Migrate { get; init; }
    internal required UpgradeCounts Counts { get; init; }
    internal required long RequiredBytes { get; init; }
    internal string BackupPath => Path.Combine(Transaction.Storage, Point.BackupName);
    internal int Profiles => Counts.Profiles;
    internal int Converted => Counts.Converted;
    internal int Pending => Counts.Pending;
    internal int Inactive => Counts.Inactive;
    internal int Existing => Counts.Existing;
    internal int Unsupported => Counts.Unsupported;
    internal int Invalid => Counts.Invalid;
    internal string[] Warnings => Counts.Warnings;
}

internal sealed record UpgradeCounts(int Profiles, int Converted, int Pending, int Inactive,
    int Existing, int Unsupported, int Invalid, string[] Warnings, string LibraryHash);

internal static class LauncherUpgrade
{
    private static readonly ConcurrentDictionary<string, string> Stages = new(Names);

    internal static string CreateStage(string root)
    {
        root = Root(root);
        Directory.CreateDirectory(root);
        var stage = Under(root, StagePrefix + Guid.NewGuid().ToString("N"));
        PrivateDirectory(stage);
        Stages.TryAdd(stage, root);
        return stage;
    }

    internal static bool OwnsStage(string root, string stage) =>
        Stages.TryGetValue(stage, out var owner) && Names.Equals(root, owner);

    internal static void DiscardStage(string stage)
    {
        if (!Stages.TryRemove(stage, out var root)) return;
        if (!Names.Equals(Root(stage), stage) || !Names.Equals(Path.GetDirectoryName(stage), root) ||
            !Path.GetFileName(stage).StartsWith(StagePrefix, StringComparison.Ordinal)) return;
        if (!Directory.Exists(stage)) return;
        // Only this process's own randomly named, private staging directory is eligible.
        foreach (var file in Files(stage).ToArray()) File.Delete(file);
        RemoveEmpty(stage);
        static void RemoveEmpty(string path)
        {
            RejectLink(path);
            foreach (var dir in Directory.EnumerateDirectories(path)) RemoveEmpty(dir);
            Directory.Delete(path);
        }
    }

    internal static UpgradeTransaction Open(string path, string? localAppData = null)
    {
        string root = Root(path);
        return new(root, Store(root, localAppData));
    }

    internal static Task InstallAsync(UpgradeReview review, CancellationToken token) =>
        Task.Run(() => review.Transaction.InstallAsync(review.Point, review.Stage, () =>
            review.Migrate ? FirstStart(review) : Task.CompletedTask, token), token);

    internal static Task<UpgradeReview> PrepareAsync(UpgradeTransaction transaction, string stage, string version, bool migrate,
        CancellationToken token) => Task.Run(() => Prepare(transaction, Root(stage), version, migrate, token), token);

    internal static async Task<UpgradeReview> Prepare(UpgradeTransaction transaction, string stage, string version, bool migrate, CancellationToken token)
    {
        var root = transaction.Installation;
        if (!OwnsStage(root, stage))
            throw new IOException("Select the original installation again.");
        using var held = transaction.Lock();
        transaction.CheckIdle();
        var payload = Files(stage).Select(p => Path.GetRelativePath(stage, p)).ToHashSet(Names);
        VerifyLauncher(stage, version, payload);
        if (migrate) RequireMigrationSupport(stage);
        if (migrate && (!File.Exists(Under(root, Player)) || File.Exists(Under(root, "TeknoParrotUi.runtimeconfig.json"))))
            throw new InvalidOperationException("Select an existing classic installation.");
        if (!migrate && File.Exists(Under(root, Player)) && !File.Exists(Under(root, "TeknoParrotUi.runtimeconfig.json")))
            throw new InvalidOperationException("Use the upgrade assistant for this installation.");

        var remove = RetiredFiles(root, payload, migrate);
        // A user's window detection overrides are independent of the new stock defaults.
        if (File.Exists(Under(root, "HookedWindows.txt"))) payload.Remove("HookedWindows.txt");
        var original = payload.ToDictionary(p => p, p => Stamp(Under(stage, p)), Names);
        var backup = transaction.Snapshot(payload, token);
        var before = UpgradeTransaction.ReadSnapshot(backup);
        UpgradeCounts counts = new(0, 0, 0, 0, 0, 0, 0, [], "");
        if (migrate)
        {
            EnsureSpace(stage, before.Where(p => UserData(p.Key)).Sum(p => p.Value.Size));
            counts = await ConvertProfiles(stage, backup, token).ConfigureAwait(false);
            if (counts.Invalid != 0)
                throw new InvalidDataException("Some settings could not be converted safely. The original installation has not changed.");
            foreach (var file in Files(stage))
            {
                string name = Path.GetRelativePath(stage, file);
                if (UserData(name) && !name.EndsWith(".write.lock", StringComparison.OrdinalIgnoreCase))
                    payload.Add(name);
            }
        }

        var changes = new Dictionary<string, FileStamp?>(Names);
        foreach (string path in payload)
        {
            token.ThrowIfCancellationRequested();
            var stamp = Stamp(Under(stage, path));
            if (original.TryGetValue(path, out var expected) && expected != stamp)
                throw new IOException("The staged launcher changed during conversion.");
            if (before.GetValueOrDefault(path) != stamp) changes.Add(path, stamp);
        }
        foreach (string path in remove) changes.Add(path, null);
        var space = transaction.CheckRecoverySpace(before, changes);
        var point = transaction.Seal(backup, version, migrate, before, changes);
        return new UpgradeReview { Transaction = transaction, Point = point, Stage = stage, Counts = counts,
            RequiredBytes = space + before.Values.Sum(s => s.Size), Migrate = migrate };
    }

    internal static void VerifyLauncher(string stage, string version, HashSet<string> payload,
        Action<int>? signatures = null)
    {
        string[] required = { Player, "TeknoParrotUi.dll", "TeknoParrotUi.runtimeconfig.json",
            "ParrotPatcher.exe", @"libs\TeknoParrotUi.Common.dll", @"Native\SDL3\win-x64\SDL3.dll" };
        if (!required.All(payload.Contains) || !payload.Any(IsStock) || !payload.All(LauncherFile))
            throw new InvalidDataException("Unexpected or incomplete Windows launcher package.");
        if (!Environment.Is64BitOperatingSystem || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("This update requires 64-bit Windows.");
        var exe = Under(stage, Player);
        VerifyRelease(exe, version);
        VerifyRelease(Under(stage, "TeknoParrotUi.dll"), version);
        signatures?.Invoke(0);
        if (!LauncherSignature.IsTrusted(exe))
            throw new InvalidDataException("The Windows launcher signature could not be verified.");
        signatures?.Invoke(1);
        if (!LauncherSignature.IsTrusted(Under(stage, "ParrotPatcher.exe")))
            throw new InvalidDataException("The Windows patcher signature could not be verified.");
        signatures?.Invoke(2);
        CheckRuntime();
    }

    internal static void RequireMigrationSupport(string stage)
    {
        // Older 2.0 launchers ignore unknown switches and start a regular session.
        using var config = JsonDocument.Parse(File.ReadAllText(Under(stage, "TeknoParrotUi.runtimeconfig.json")));
        if (!config.RootElement.TryGetProperty("runtimeOptions", out var runtime) ||
            !runtime.TryGetProperty("configProperties", out var options) ||
            !options.TryGetProperty("TeknoParrot.ClassicMigration", out var protocol) ||
            protocol.ValueKind != JsonValueKind.String || !protocol.ValueEquals("v1"))
            throw new InvalidDataException("This launcher does not support migration. Keep using 1.0 until a compatible update is available.");
    }

    internal static HashSet<string> RetiredFiles(string root, HashSet<string> payload, bool migrate)
    {
        var binaries = payload.Where(IsLibrary).Select(path => Path.GetFileName(path)).ToHashSet(Names);
        var remove = new HashSet<string>(Names);
        foreach (var file in Directory.EnumerateFiles(root))
        {
            var name = Path.GetFileName(file);
            if (migrate && ClassicFiles.Contains(name, Names))
                remove.Add(name);
            else if (binaries.Contains(name) && !payload.Contains(name))
                throw new IOException("A conflicting library in the installation root requires manual review: " + name);
        }
        // A classic-only template must not become an unreviewed launcher definition.
        if (migrate)
            foreach (var path in Preserved(root).Where(name => IsStock(name) && !payload.Contains(name)))
                remove.Add(path);
        return remove;
    }

    private static bool IsLibrary(string value) => Names.Equals(Path.GetDirectoryName(value), "libs")
        && value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    private static bool IsStock(string value) => Names.Equals(Path.GetDirectoryName(value), "GameProfiles")
        && value.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);

    private static void VerifyRelease(string file, string version)
    {
        var info = FileVersionInfo.GetVersionInfo(file);
        if (!Version.TryParse(version, out var expected) || expected.Major < 2 || expected.Revision < 0 ||
            new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) != expected)
            throw new InvalidDataException("The launcher version does not match the reviewed Windows release.");
    }

    private static void CheckRuntime()
    {
        var shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "dotnet", "shared", "Microsoft.NETCore.App");
        if (!Directory.Exists(shared) || !Directory.EnumerateDirectories(shared)
            .Any(folder => Version.TryParse(Path.GetFileName(folder), out var v) && v.Major == 8 &&
                File.Exists(Path.Combine(folder, "coreclr.dll"))))
            throw new InvalidOperationException("Install the Microsoft .NET 8 x64 runtime for Windows and try again.");
    }

    private static ProcessStartInfo StartInfo(string folder, string argument)
    {
        var start = new ProcessStartInfo(Under(folder, Player)) { WorkingDirectory = folder, UseShellExecute = false };
        start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task<UpgradeCounts> ConvertProfiles(string stage, string backup, CancellationToken token)
    {
        var start = StartInfo(stage, "--prepare-classic-migration");
        start.ArgumentList.Add(Path.Combine(backup, "Files"));
        using var process = Process.Start(start) ?? throw new IOException("Could not start the profile converter.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync().ConfigureAwait(false); }
            throw;
        }
        string output = Under(stage, ".tp-migration-review.json");
        if (process.ExitCode != 0 || !File.Exists(output))
            throw new IOException("Profile preparation failed. Check the original XML, bindings and pending imports. The backup is in " + backup);
        var review = JsonSerializer.Deserialize<UpgradeCounts>(File.ReadAllBytes(output));
        if (review == null || review.LibraryHash?.Length != 64 || review.Warnings == null || review.Profiles < 0)
            throw new InvalidDataException("The staged launcher did not produce a complete review.");
        Publish(Under(backup, "Controller review.txt"), File.ReadAllBytes(Under(stage, ".tp-migration-details.txt")));
        return review;
    }

    private static async Task FirstStart(UpgradeReview review)
    {
        string root = review.Transaction.Installation;
        string nonce = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\TPUI-ready-" + nonce);
        var start = StartInfo(root, "--finish-classic-migration");
        start.Environment["TPUI_UPGRADE_ID"] = review.Point.BackupName;
        start.Environment["TPUI_UPGRADE_NONCE"] = nonce;
        start.Environment["TPUI_UPGRADE_LIBRARY"] = review.Counts.LibraryHash;
        using var process = Process.Start(start) ?? throw new IOException("Could not start the new launcher.");
        var exit = process.WaitForExitAsync();
        var startTime = Stopwatch.StartNew();
        while (!exit.IsCompleted && startTime.Elapsed < TimeSpan.FromMinutes(3))
        {
            if (ready.WaitOne(0) && !process.HasExited) return;
            await Task.WhenAny(exit, Task.Delay(200)).ConfigureAwait(false);
        }
        // Only terminate the unresponsive first-launch process started above.
        if (!process.HasExited)
        {
            process.CloseMainWindow();
            if (await Task.WhenAny(exit, Task.Delay(5000)).ConfigureAwait(false) != exit && !process.HasExited)
                process.Kill();
            await exit.ConfigureAwait(false);
        }
        throw new IOException("The new launcher could not confirm the migrated library and controls.");
    }
}
