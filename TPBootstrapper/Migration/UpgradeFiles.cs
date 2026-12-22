using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace TPBootstrapper;

// The inventory consists of launcher-owned paths, never the surrounding game installation.
// A rollback can only touch files recorded in the plan for this installation.
internal static class UpgradeFiles
{
    internal const string Marker = ".tp-launcher-upgrade";
    internal const string StagePrefix = ".tp-ui-stage-";
    internal const string Player = "TeknoParrotUi.exe";
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal static readonly string[] DataFolders = {
        "UserProfiles", "InputBindings", "InputProfiles", "ControllerBackups", "LocalCabinets",
        "ThemePacks", "Arcade", "ChatSettings"
    };
    internal static readonly string[] DataFiles = {
        "ParrotData.xml", "UiOptions.json", "InstalledMods.xml", "DirectInputOverride.txt",
        "ChatSettings.json", "ArcadeJournal.json", "LocalCabinets.json"
    };
    internal static readonly string[] StockFolders = { "GameProfiles", "GameSetup", "GameDiscovery", "Metadata", "Icons" };
    // Shipped at the root by classic. Neither may shadow the new catalog or libs.
    internal static readonly string[] ClassicFiles = { "Metadata.catalog.json", "Utf8Json.dll" };
    internal static bool UserData(string name) => DataFolders.Contains(name.Split('\\')[0], Names)
        || DataFiles.Contains(name, Names);

    internal static bool LauncherFile(string name)
    {
        string first = name.Split('\\')[0];
        return StockFolders.Contains(first, Names) || new[] { "libs", "Native", "Haptics" }.Contains(first, Names)
            || new[] { Player, "TeknoParrotUi.dll", "TeknoParrotUi.runtimeconfig.json",
                "TeknoParrotUi.deps.json", "ParrotPatcher.exe", "HookedWindows.txt",
                "TeknoParrotUi.exe.config", "TeknoParrotUI.version", "version.txt",
                "LICENSE", "LICENSE.txt", "NOTICE.txt", "README.md" }.Contains(name, Names);
    }

    internal static string Root(string input)
    {
        if (!Path.IsPathFullyQualified(input)) throw new IOException("Choose an absolute installation folder.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        if (root.StartsWith(@"\\") || Path.GetPathRoot(root) == root)
            throw new IOException("Select a local installation folder, not a drive or network root.");
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            RejectLink(dir.FullName);
        return root;
    }

    internal static void RejectLink(string file)
    {
        try
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A migration path is a link or junction. Choose a regular local directory.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static string Under(string root, string relative)
    {
        string path = root;
        foreach (string part in relative.Split('\\'))
        {
            if (part.Length == 0 || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                part.EndsWith('.') || part.EndsWith(' '))
                throw new InvalidDataException("Invalid relative path in the migration inventory.");
            path = Path.Combine(path, part);
            RejectLink(path);
        }
        return path;
    }

    internal static void PrivateDirectory(string path)
    {
        var owner = WindowsIdentity.GetCurrent().User ?? throw new IOException("Windows user unavailable.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
    }

    internal static string Id(string root) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(root.ToUpperInvariant())));

    internal static string Store(string root, string? localAppData = null)
    {
        var local = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("A private local backup folder is required.");
        var path = Root(Path.Combine(local, "TeknoParrot", "MigrationBackups", Id(root)));
        if (path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The backup folder must be outside the installation.");
        return path;
    }

    internal static IEnumerable<string> Files(string path)
    {
        RejectLink(path);
        foreach (var item in Directory.EnumerateFileSystemEntries(path))
        {
            var flags = File.GetAttributes(item);
            if ((flags & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A launcher or profile folder contains a link. No linked files can be migrated.");
            if ((flags & FileAttributes.Directory) != 0)
            {
                foreach (var file in Files(item)) yield return file;
            }
            else yield return item;
        }
    }

    internal static IEnumerable<string> Preserved(string root)
    {
        foreach (var name in DataFiles.Concat(ClassicFiles).Concat(new[] { "HookedWindows.txt", "TeknoParrotUi.exe.config" }))
            if (File.Exists(Under(root, name))) yield return name;
        foreach (var folder in DataFolders.Concat(StockFolders))
        {
            var source = Under(root, folder);
            if (!Directory.Exists(source)) continue;
            foreach (var path in Files(source)) yield return Path.GetRelativePath(root, path);
        }
    }

    internal static FileStamp Stamp(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new(stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    internal static void Check(string file, FileStamp? expected)
    {
        RejectLink(file);
        if (Directory.Exists(file) || (expected == null ? File.Exists(file) : Stamp(file) != expected))
            throw new IOException("Files changed or verification failed. Close both launchers and try again.");
    }

    internal static void Publish(string file, byte[] bytes)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var io = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                io.Write(bytes);
                io.Flush(true);
            }
            RejectLink(file);
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    internal static void Replace(string source, string destination, FileStamp expected)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            Check(temp, expected);
            RejectLink(destination);
            File.Move(temp, destination, true);
            Check(destination, expected);
        }
        finally { File.Delete(temp); }
    }

    internal static void EnsureSpace(string location, long bytes)
    {
        if (new DriveInfo(Path.GetPathRoot(location)!).AvailableFreeSpace < bytes + 32 * 1024 * 1024)
            throw new IOException($"Not enough free space on {Path.GetPathRoot(location)} to complete this operation.");
    }
}

internal sealed record FileStamp(long Size, string Sha256);
