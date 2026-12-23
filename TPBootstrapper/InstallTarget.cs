using System.Diagnostics;

namespace TPBootstrapper;

internal enum InstallKind { Empty, Resume, Classic, Modern, Unknown, Interrupted }

internal sealed record InstallTarget(string Root, InstallKind Kind, Version? Version = null)
{
    internal string? PendingPackage { get; init; }
    internal bool IsFresh => Kind is InstallKind.Empty or InstallKind.Resume;
    internal const string LauncherFile = "TeknoParrotUi.exe";

    internal static string? FromArguments(string[] args)
    {
        if (args.Length == 0) return null;
        if (args.Length != 2 || args[0] != "--migrate-from" || !Path.IsPathFullyQualified(args[1]) ||
            !Directory.Exists(args[1]))
            throw new ArgumentException("The 1.0 folder could not be opened. Choose Upgrade and select your 1.0 folder again.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
    }

    internal static InstallTarget Inspect(string path, string? stage = null, string? localAppData = null)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\"))
            throw new ArgumentException("Select a local Windows folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (root == Path.GetPathRoot(root)) throw new ArgumentException("Select a folder below the drive root.");
        SafePackage.CheckLinks(root);
        if (LauncherUpgrade.Open(root, localAppData).State().Pending != null)
            return new(root, InstallKind.Interrupted);
        var marker = UpgradeFiles.Under(root, UpgradeFiles.Marker);
        if (File.Exists(marker))
            return FreshInstall.PendingPackage(marker) is string digest
                ? new(root, InstallKind.Resume) { PendingPackage = digest }
                : new(root, InstallKind.Interrupted);
        var exe = Path.Combine(root, LauncherFile);
        if (!File.Exists(exe))
        {
            bool empty = !Directory.Exists(root) || new DirectoryInfo(root).EnumerateFileSystemInfos()
                .All(entry => SafeForFreshInstall(entry, stage));
            return new(root, empty ? InstallKind.Empty : InstallKind.Unknown);
        }
        var dll = Path.Combine(root, "TeknoParrotUi.dll");
        var config = Path.Combine(root, "TeknoParrotUi.runtimeconfig.json");
        foreach (var file in new[] { exe, dll, config }) SafePackage.CheckLinks(file);
        var version = FileVersion(exe);
        var managed = File.Exists(dll) ? FileVersion(dll) : null;
        var target = Classify(root, version, File.Exists(dll), managed, File.Exists(config));
        if (target.Kind == InstallKind.Classic)
        {
            var patcher = UpgradeFiles.Under(root, "ParrotPatcher.exe");
            var stock = UpgradeFiles.Under(root, "GameProfiles");
            if (!File.Exists(patcher) || !Directory.Exists(stock) || !Directory.EnumerateFiles(stock, "*.xml").Any())
                return new(root, InstallKind.Unknown);
        }
        return target;
    }

    // Rollback removes the files it added, but can leave empty directories.
    // A previous process's stage is never reused, executed or deleted.
    private static bool SafeForFreshInstall(FileSystemInfo entry, string? currentStage)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (entry is not DirectoryInfo directory)
            return UpgradeFiles.Names.Equals(entry.FullName, Environment.ProcessPath);

        const string prefix = UpgradeFiles.StagePrefix;
        bool isStage = directory.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            directory.Name.Length == prefix.Length + 32 &&
            Guid.TryParseExact(directory.Name.AsSpan(prefix.Length), "N", out _);
        if (!isStage && !LauncherDirectory(directory.Name)) return false;
        // A live extraction is private and validated against its ZIP before publication.
        // Keep checking abandoned stages, including any unfamiliar files inside them.
        if (isStage && UpgradeFiles.Names.Equals(directory.FullName, currentStage) &&
            LauncherUpgrade.OwnsStage(directory.Parent!.FullName, directory.FullName)) return true;

        var pending = new Stack<DirectoryInfo>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
        {
            foreach (var item in parent.EnumerateFileSystemInfos())
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (item is DirectoryInfo child)
                {
                    if (isStage && parent == directory && !LauncherDirectory(child.Name)) return false;
                    pending.Push(child);
                }
                else if (!isStage || !UpgradeFiles.LauncherFile(Path.GetRelativePath(directory.FullName, item.FullName)))
                    return false;
            }
        }
        return true;

        static bool LauncherDirectory(string name) => UpgradeFiles.StockFolders.Contains(name, UpgradeFiles.Names) ||
            UpgradeFiles.Names.Equals(name, "libs") || UpgradeFiles.Names.Equals(name, "Native") ||
            UpgradeFiles.Names.Equals(name, "Haptics");
    }

    private static Version FileVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    internal static InstallTarget Classify(string root, Version executable, bool hasDll, Version? dll, bool hasConfig)
    {
        if (executable.Major == 1 && !hasDll && !hasConfig)
            return new(root, InstallKind.Classic, executable);
        if (executable.Major == 2 && hasDll && dll == executable && hasConfig)
            return new(root, InstallKind.Modern, executable);
        return new(root, InstallKind.Unknown);
    }

    internal void RequirePackage(CoreItem package)
    {
        if (!package.IsLauncher || package.Version.Major != 2 || Kind is InstallKind.Interrupted or InstallKind.Unknown)
            throw new InvalidOperationException("Select an empty folder or a recognized installation.");
        if (Kind == InstallKind.Resume && package.Sha256 != PendingPackage)
            throw new InvalidOperationException("The interrupted install used a different package. Select a new empty folder to keep the existing files.");
        if (Kind == InstallKind.Classic && Environment.ProcessPath?.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("Run this installer from outside the 1.0 folder before upgrading.");
        if (Kind == InstallKind.Modern && package.Version < Version)
            throw new InvalidOperationException("A newer launcher is already installed. Downgrades are disabled.");
        package.RequireSigned();
    }

    internal void RequireUnchanged(string? stage = null, string? localAppData = null)
    {
        if (Inspect(Root, stage, localAppData) != this)
            throw new IOException("The installation changed. Refresh before continuing.");
    }

    internal void SuppressReminder(bool restored, string? localAppData = null)
    {
        // After a rollback the launcher on disk may differ from the one reviewed.
        // After a migration only the original target still has the 1.0 version.
        var file = Path.Combine(Root, LauncherFile);
        if (restored && !File.Exists(file)) return;
        var classic = restored ? FileVersion(file) : Version;
        if (classic?.Major != 1) return;
        var local = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("No local preference folder available.");
        var path = Path.Combine(local, "TeknoParrot", "Migration", UpgradeFiles.Id(Root), "classic-reminder-" + classic.ToString(4));
        SafePackage.CheckLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        UpgradeFiles.Publish(path, "keep"u8.ToArray());
    }
}

// Modules are add-only here. Updating an installed emulator, including its local
// version and exclusions, belongs to the 2.0 updater. Nothing here replaces files.
internal static class ModuleInstall
{
    internal static void Add(string root, string stage, CoreItem module, CancellationToken token)
    {
        module.RequireSigned();
        string folder = Path.Combine(root, ModuleLayout.Folder(module.Name));
        if (ModuleLayout.VersionMarker(module.Name))
        {
            using var marker = new StreamWriter(new FileStream(Path.Combine(stage, ".version"), FileMode.CreateNew));
            marker.Write(module.Version);
        }

        var plan = new List<(string Source, string Target)>();
        foreach (var file in UpgradeFiles.Files(stage))
        {
            var relative = Path.GetRelativePath(stage, file);
            var target = Path.Combine(folder, relative);
            plan.Add((file, target));
            if (module.Name == "SegaApi" && relative.Equals("SegaApi.dll", StringComparison.OrdinalIgnoreCase))
            {
                string mirror = Path.Combine(root, "ElfLdr2", "libs", "SegaApi.dll");
                plan.Add((file, mirror));
            }
        }
        foreach (var (_, dest) in plan)
        {
            SafePackage.CheckLinks(dest);
            if (Path.Exists(dest))
                throw new IOException("Existing files were kept. Use Updates in TeknoParrot UI for this module.");
        }
        var created = new List<string>();
        try
        {
            foreach (var (source, dest) in plan)
            {
                token.ThrowIfCancellationRequested();
                SafePackage.CheckLinks(dest);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(source, dest, overwrite: false);
                created.Add(dest);
            }
        }
        catch
        {
            foreach (var dest in created)
            {
                SafePackage.CheckLinks(dest);
                File.Delete(dest);
            }
            throw;
        }
    }
}
