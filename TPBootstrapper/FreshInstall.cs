using System.Text;
using static TPBootstrapper.UpgradeFiles;

namespace TPBootstrapper;

// Fresh installs have nothing to snapshot. Publish the private, verified extraction
// on the same volume with no-overwrite renames. A short-lived startup barrier binds
// an interrupted install to one package and holds off both launchers until it is complete.
internal static class FreshInstall
{
    private const string Prefix = "fresh-v1:";
    private sealed record Move(string Name, bool Directory, int Files);

    internal static string? PendingPackage(string marker)
    {
        using var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadDigest(file);
    }

    private static string? ReadDigest(Stream file)
    {
        if (file.Length != Prefix.Length + 64) return null;
        Span<byte> bytes = stackalloc byte[Prefix.Length + 64];
        file.ReadExactly(bytes);
        string text = Encoding.ASCII.GetString(bytes);
        return text.StartsWith(Prefix, StringComparison.Ordinal) && text[Prefix.Length..].All(Uri.IsHexDigit)
            ? text[Prefix.Length..] : null;
    }

    internal static FileStamp Install(InstallTarget target, CoreItem item, string stage,
        HashSet<string> payload, IProgress<PackageProgress> progress, CancellationToken token, string? localAppData)
    {
        if (!target.IsFresh || !LauncherUpgrade.OwnsStage(target.Root, stage))
            throw new IOException("Select the original installation folder again.");
        target.RequirePackage(item);
        Root(stage);
        LauncherUpgrade.VerifyLauncher(stage, item.Version.ToString(), payload, done =>
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new("Verifying Windows signatures", done, 2));
        });
        var player = Stamp(Under(stage, Player));
        Publish(target, item, stage, payload, progress, token, localAppData);
        return player;
    }

    internal static void Publish(InstallTarget target, CoreItem item, string stage, HashSet<string> payload,
        IProgress<PackageProgress> progress, CancellationToken token, string? localAppData)
    {
        string root = target.Root;
        if (!target.IsFresh || !LauncherUpgrade.OwnsStage(root, stage))
            throw new IOException("An empty folder and its own staging directory are required.");
        target.RequirePackage(item);
        target.RequireUnchanged(stage, localAppData);
        token.ThrowIfCancellationRequested();

        // Only recovery needs to read files in the destination. Never adopt an
        // edited file or silently combine two releases, even after a power loss.
        var existing = new HashSet<string>(Names);
        var checking = new PhaseProgress(progress, "Checking interrupted installation", payload.Count);
        if (target.Kind == InstallKind.Resume)
        {
            checking.Report(0);
            CheckExisting(new DirectoryInfo(root));
        }

        void CheckExisting(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Cannot resume through a linked folder.");
                if (entry is DirectoryInfo child)
                {
                    if (Names.Equals(child.FullName, stage)) continue;
                    if (Names.Equals(directory.FullName, root) && child.Name.StartsWith(StagePrefix, StringComparison.Ordinal))
                        continue; // Abandoned private extractions are never reused or removed.
                    CheckExisting(child);
                    continue;
                }
                var name = Path.GetRelativePath(root, entry.FullName);
                if (Names.Equals(name, Marker) || Names.Equals(entry.FullName, Environment.ProcessPath)) continue;
                if (!payload.Contains(name) || Stamp(entry.FullName) != Stamp(Under(stage, name)))
                    throw new IOException("A file in the interrupted installation has changed. It was kept. Choose an empty folder.");
                existing.Add(name);
                checking.Report(existing.Count);
            }
        }

        // Count names from directory metadata. Do not open thousands of destination
        // paths or rehash the extraction. Move intact directories as single units.
        var moves = new List<Move>();
        var pending = new HashSet<string>(payload, Names);
        Plan(new DirectoryInfo(Root(stage)), false);
        if (pending.Count != 0) throw new IOException("A launcher file is missing from the extraction.");

        int Plan(DirectoryInfo directory, bool moveParent)
        {
            int count = 0;
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("A linked file was found in the launcher package.");
                var name = Path.GetRelativePath(stage, entry.FullName);
                if (entry is DirectoryInfo child)
                {
                    bool whole = moveParent || !Directory.Exists(Under(root, name));
                    int files = Plan(child, whole);
                    if (files == 0) throw new IOException("Unexpected folder in the launcher extraction.");
                    if (!moveParent && whole) moves.Add(new(name, true, files));
                    count += files;
                }
                else
                {
                    if (!pending.Remove(name)) throw new IOException("Unexpected file in the launcher extraction.");
                    if (!moveParent && !existing.Contains(name)) moves.Add(new(name, false, 1));
                    count++;
                }
            }
            return count;
        }

        var installing = new PhaseProgress(progress, "Installing files", payload.Count);
        int installed = existing.Count;
        installing.Report(installed);
        token.ThrowIfCancellationRequested();
        var barrier = Under(root, Marker);
        bool resume = target.Kind == InstallKind.Resume;
        using (var file = new FileStream(barrier, resume ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (resume)
            {
                if (ReadDigest(file) != item.Sha256) throw new IOException("The installation changed. Refresh to retry.");
            }
            else
            {
                file.Write(Encoding.ASCII.GetBytes(Prefix + item.Sha256));
                file.Flush(true);
            }

            // Keep the barrier on interruption. A retry must verify the same ZIP
            // and match every already-published file before continuing.
            foreach (var move in moves.OrderBy(m => Names.Equals(m.Name, Player)))
            {
                token.ThrowIfCancellationRequested();
                string source = Under(stage, move.Name), destination = Under(root, move.Name);
                if (move.Directory) Directory.Move(source, destination);
                else File.Move(source, destination, overwrite: false);
                installed += move.Files;
                installing.Report(installed);
            }
        }
        File.Delete(barrier);
    }
}
