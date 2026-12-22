using System.Text.Json;
using System.Text;
using static TPBootstrapper.UpgradeFiles;

namespace TPBootstrapper;

internal sealed record Inventory(string Installation, string Version, bool Classic,
    Dictionary<string, FileStamp> Before, Dictionary<string, FileStamp?> Changes);

internal sealed record Checkpoint(string BackupName, FileStamp Manifest);
internal sealed record RecoveryState(Checkpoint? Pending = null, Checkpoint? Classic = null);

internal sealed class UpgradeTransaction
{
    internal string Installation { get; }
    internal string Storage { get; }
    private string Journal => Under(Storage, "recovery.json");
    private string Barrier => Under(Installation, Marker);

    internal UpgradeTransaction(string root, string storage)
    {
        Installation = Root(root);
        Storage = Root(storage);
        if (Storage.StartsWith(Installation + "\\", StringComparison.OrdinalIgnoreCase) || Names.Equals(Installation, Storage))
            throw new IOException("Keep backups outside the installation.");
    }

    internal FileStream Lock()
    {
        if (!Directory.Exists(Storage)) PrivateDirectory(Storage);
        return new FileStream(Under(Storage, "installer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal RecoveryState State() => !File.Exists(Journal) ? new() :
        JsonSerializer.Deserialize<RecoveryState>(File.ReadAllBytes(Journal))
            ?? throw new InvalidDataException("Cannot read the recovery journal.");

    private void Record(RecoveryState state) => Publish(Journal, JsonSerializer.SerializeToUtf8Bytes(state));

    internal void CheckIdle()
    {
        if (State().Pending != null || File.Exists(Barrier))
            throw new IOException("Restore the interrupted installation before starting a new update.");
        CheckProcessesClosed();
    }

    private void CheckProcessesClosed()
    {
        foreach (string name in new[] { Player, "ParrotPatcher.exe" })
        {
            var file = Under(Installation, name);
            if (File.Exists(file))
            {
                try { using var handle = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("Close TeknoParrot and its patcher and check write access before continuing.");
                }
            }
        }
    }

    private string NewBackup()
    {
        var path = Under(Storage, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        PrivateDirectory(path);
        return path;
    }

    internal string Snapshot(IEnumerable<string> targets, CancellationToken token)
    {
        var backup = NewBackup();
        var files = Path.Combine(backup, "Files");
        Directory.CreateDirectory(files);
        var paths = Preserved(Installation).Concat(targets).Distinct(Names)
            .Where(name => File.Exists(Under(Installation, name))).ToArray();
        EnsureSpace(backup, paths.Sum(name => new FileInfo(Under(Installation, name)).Length));
        var entries = new System.Collections.Concurrent.ConcurrentDictionary<string, FileStamp>(Names);
        RunFileJobs(paths, token, name =>
        {
            string source = Under(Installation, name);
            var stamp = Stamp(source);
            // Copy from a read-locked source and check the actual bytes on disk.
            Replace(source, Under(files, name), stamp);
            entries[name] = stamp;
        });
        var inventory = paths.ToDictionary(name => name, name => entries[name], Names);
        Publish(Path.Combine(backup, "files.json"), JsonSerializer.SerializeToUtf8Bytes(inventory));
        return backup;
    }

    // Bound concurrent disk flushes when copying thousands of launcher files.
    // Wait for every writer to finish before touching the journal or rolling back.
    private static void RunFileJobs(IEnumerable<string> names, CancellationToken token, Action<string> work)
    {
        try
        {
            Parallel.ForEach(names, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, work);
        }
        catch (AggregateException error)
        {
            throw new IOException("Copy or verification failed. " + error.GetBaseException().Message, error);
        }
    }

    internal long CheckRecoverySpace(Dictionary<string, FileStamp> before, Dictionary<string, FileStamp?> changes)
    {
        // In addition to the verified backup already on disk, leave room for a
        // second snapshot, even if startup fails partway through the switch.
        long install = changes.Values.Sum(file => file?.Size ?? 0);
        long recovery = before.Values.Sum(file => file.Size) +
            changes.Sum(p => Math.Max(0L, (p.Value?.Size ?? 0) - (before.GetValueOrDefault(p.Key)?.Size ?? 0)));
        if (Names.Equals(Path.GetPathRoot(Storage), Path.GetPathRoot(Installation)))
            EnsureSpace(Storage, install + recovery);
        else
        {
            EnsureSpace(Storage, recovery);
            EnsureSpace(Installation, install);
        }
        return install + recovery;
    }

    internal static Dictionary<string, FileStamp> ReadSnapshot(string backup)
    {
        var saved = JsonSerializer.Deserialize<Dictionary<string, FileStamp>>(
            File.ReadAllBytes(Under(backup, "files.json"))) ?? throw new InvalidDataException("Unreadable backup.");
        return new(saved, Names);
    }

    internal Checkpoint Seal(string backup, string version, bool migrate,
        Dictionary<string, FileStamp> before, Dictionary<string, FileStamp?> changes)
    {
        var file = Under(backup, "manifest.json");
        Publish(file, JsonSerializer.SerializeToUtf8Bytes(new Inventory(Installation, version, migrate, before, changes)));
        return new(Path.GetFileName(backup), Stamp(file));
    }

    private Inventory Verify(Checkpoint point, CancellationToken token)
    {
        if (point.BackupName != Path.GetFileName(point.BackupName))
            throw new InvalidDataException("Invalid recovery folder.");
        var folder = Under(Storage, point.BackupName);
        var manifest = Under(folder, "manifest.json");
        Check(manifest, point.Manifest);
        var data = JsonSerializer.Deserialize<Inventory>(File.ReadAllBytes(manifest));
        if (data == null || !Names.Equals(data.Installation, Installation))
            throw new InvalidDataException("Backup belongs to another installation.");
        var files = Under(folder, "Files");
        foreach (var (name, stamp) in data.Before)
        {
            token.ThrowIfCancellationRequested();
            if (!UserData(name) && !LauncherFile(name) && !ClassicFiles.Contains(name, Names))
                throw new InvalidDataException("Backup contains a file outside the launcher inventory.");
            Check(Under(files, name), stamp);
        }
        foreach (var name in data.Changes.Keys)
        {
            if (!LauncherFile(name) && !UserData(name) && !(data.Classic && ClassicFiles.Contains(name, Names)
                && data.Before.ContainsKey(name) && data.Changes[name] == null))
                throw new InvalidDataException("Recovery inventory contains an unexpected path.");
            Under(Installation, name);
        }
        return data with { Before = new(data.Before, Names), Changes = new(data.Changes, Names) };
    }

    internal async Task InstallAsync(Checkpoint point, string stage,
        Func<Task> validateLaunch, CancellationToken token)
    {
        using var held = Lock();
        CheckIdle();
        var state = State();
        var plan = Verify(point, token);
        if (Preserved(Installation).Any(path => !plan.Before.ContainsKey(path)))
            throw new IOException("A new profile or setting appeared. Please review the migration again.");
        foreach (var (name, previous) in plan.Before)
        {
            token.ThrowIfCancellationRequested();
            Check(Under(Installation, name), previous);
        }
        foreach (var (name, next) in plan.Changes)
        {
            token.ThrowIfCancellationRequested();
            if (next != null) Check(Under(stage, name), next);
            if (!plan.Before.ContainsKey(name)) Check(Under(Installation, name), null);
        }
        CheckIdle();
        token.ThrowIfCancellationRequested();
        CheckRecoverySpace(plan.Before, plan.Changes);
        // The journal is durable before the first live write. Install the entry point last.
        Record(state with { Pending = point });
        try
        {
            Publish(Barrier, Encoding.UTF8.GetBytes(point.BackupName));
            void Apply(string name)
            {
                token.ThrowIfCancellationRequested();
                var next = plan.Changes[name];
                var dest = Under(Installation, name);
                Check(dest, plan.Before.GetValueOrDefault(name));
                if (next == null) File.Delete(dest);
                else Replace(Under(stage, name), dest, next);
            }
            RunFileJobs(plan.Changes.Keys.Where(name => !Names.Equals(name, Player)), token, Apply);
            if (plan.Changes.ContainsKey(Player)) Apply(Player);
            foreach (var (name, next) in plan.Changes) Check(Under(Installation, name), next);
            await validateLaunch().ConfigureAwait(false);
            File.Delete(Barrier);
            Record(new(null, plan.Classic ? point : state.Classic));
        }
        catch (Exception failure)
        {
            try { RestoreCore(State(), CancellationToken.None); }
            catch (Exception ex)
            {
                throw new IOException("Update interrupted. Close both launchers and use Restore in TeknoParrot Installer. " +
                    "Your verified backup is in " + Storage, new AggregateException(failure, ex));
            }
            throw new IOException("The previous installation was restored. " + failure.Message, failure);
        }
    }

    internal void Restore(RecoveryState expected, CancellationToken token)
    {
        using var held = Lock();
        // Another installer can change which backup takes priority during review.
        var current = State();
        if (current != expected)
            throw new IOException("The recovery options changed. Review the backup again before restoring.");
        RestoreCore(current, token);
    }

    private void RestoreCore(RecoveryState state, CancellationToken token)
    {
        CheckProcessesClosed();
        var point = state.Pending ?? state.Classic ?? throw new IOException("There is no restore point for this folder.");
        var plan = Verify(point, token);
        var source = Under(Storage, point.BackupName + "\\Files");
        // Preserve all later edits before touching anything. No emulator, save or game directories
        // are part of this inventory. A retry after power loss also keeps the first recovery copy.
        // An initially identical file can have changed in a later 2.0 update.
        // Restore the entire verified original inventory, including those files.
        var touched = plan.Changes.Keys.Concat(plan.Before.Keys).Distinct(Names).ToArray();
        var current = Snapshot(touched, token);
        var latest = ReadSnapshot(current);
        token.ThrowIfCancellationRequested();
        CheckProcessesClosed();
        Record(state with { Pending = point });
        Publish(Barrier, Encoding.UTF8.GetBytes(point.BackupName));
        foreach (var name in touched.OrderBy(p => Names.Equals(p, Player)))
        {
            string dest = Under(Installation, name);
            var original = plan.Before.GetValueOrDefault(name);
            var live = latest.GetValueOrDefault(name);
            if (original == live) continue;
            Check(dest, live);
            if (original == null) File.Delete(dest);
            else Replace(Under(source, name), dest, original);
        }
        foreach (var name in touched)
            Check(Under(Installation, name), plan.Before.GetValueOrDefault(name));
        File.Delete(Barrier);
        Record(new(null, point == state.Classic ? null : state.Classic));
    }
}
