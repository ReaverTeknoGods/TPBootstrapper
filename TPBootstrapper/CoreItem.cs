using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TeknoParrot.UpdateSecurity;

namespace TPBootstrapper;

internal sealed record CoreItem(string Name, Version Version, Uri Url, long Bytes, string Sha256)
{
    // Keep the verified snapshot with its own selection, including during a multi-module install.
    internal UpdateManifest? Manifest { get; init; }

    internal void RequireSigned() => VerifyDigest(Bytes, Convert.FromHexString(Sha256));

    internal void VerifyDigest(long length, byte[] digest)
    {
        if (Manifest == null)
            throw new InvalidDataException("Missing signed update manifest. Refresh and try again.");
        Manifest.Require("windows", Name, Version.ToString(), Url.AbsoluteUri).VerifyDigest(length, digest);
    }

    public bool IsLauncher => Name == WindowsCatalog.Launcher;
    public override string ToString() => $"{(IsLauncher ? "TeknoParrot UI" : Name)}   {Version}   ({Bytes / 1048576d:N1} MB)";
}

// The Windows feed inherits the classic key. The two launchers must never compete for the root slot.
internal sealed record WindowsCatalog(CoreItem LauncherPackage, List<CoreItem> Modules, List<string> Unavailable)
{
    internal const string Launcher = "TeknoParrotUI-net8";
    private sealed record Entry(string Component, Release? Release);
    private sealed record Release(string Name, [property: JsonPropertyName("tag_name")] string TagName,
        bool? Draft, bool? Prerelease, long? Id, Asset[] Assets);
    private sealed record Asset(string Name, [property: JsonPropertyName("browser_download_url")] string Url,
        long Size, long? Id, string? Digest);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex FourPart = new(@"(?<![0-9.])[0-9]+(?:\.[0-9]+){3}(?![0-9])",
        RegexOptions.CultureInvariant);

    // An unsigned parse is only useful for offline feed diagnostics. It cannot authorize an install.
    internal static WindowsCatalog Parse(string body, UpdateManifest? manifest = null)
    {
        var entries = JsonSerializer.Deserialize<Entry[]>(body, Json) ?? throw new InvalidDataException("Missing Windows catalog.");
        var modules = new List<CoreItem>();
        var unavailable = new List<string>();
        CoreItem? launcher = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var name = entry?.Component;
            // Both entries are inherited from the older feed. UI 2.0 replaced OpenSegaAPI
            // with SegaApi, including a second copy of the DLL for the ELF loader.
            if (string.IsNullOrEmpty(name) || name == "OpenSegaAPI" || name.Equals("TeknoParrotUI", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(name))
                throw new InvalidDataException("The Windows catalog contains duplicate components.");
            try
            {
                if (name != Launcher && !ModuleLayout.IsKnown(name))
                    throw new InvalidDataException("Unrecognized component.");
                var item = SelectAsset(name, entry!.Release) with { Manifest = manifest };
                if (manifest != null) item.RequireSigned();
                if (item.IsLauncher) launcher = item;
                else modules.Add(item);
            }
            catch (InvalidDataException) when (name != Launcher)
            {
                unavailable.Add(name);
            }
        }
        return new(launcher ?? throw new InvalidDataException("No Windows 2.0 launcher release is available."), modules, unavailable);
    }

    private static CoreItem SelectAsset(string name, Release? release)
    {
        bool launcher = name == Launcher;
        var (repository, tag) = ModuleLayout.Repository(name);
        if (release == null || release.Draft == true || release.TagName != tag || release.Assets == null)
            throw new InvalidDataException($"Missing or invalid release for {name}.");
        var candidates = release.Assets.Where(a => a != null && !string.IsNullOrEmpty(a.Name) &&
            (launcher ? Regex.IsMatch(a.Name, @"\ATeknoParrotUi-[0-9]+(?:\.[0-9]+){3}-win-x64\.zip\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : ModuleLayout.Accepts(name, a.Name))).ToArray();
        if (candidates.Length != 1)
            throw new InvalidDataException($"Expected exactly one compatible Windows ZIP for {name}.");
        var asset = candidates[0];
        var text = launcher ? release.Name : FourPart.Match(release.Name ?? "").Value;
        if (launcher && text?.StartsWith("TeknoParrotUI_", StringComparison.OrdinalIgnoreCase) == true)
            text = text["TeknoParrotUI_".Length..];
        if (!launcher && string.IsNullOrEmpty(text)) text = FourPart.Match(asset.Name).Value;
        if (!Version.TryParse(text, out var version) || version.Revision < 0 ||
            (launcher && (version.Major != 2 || version.ToString() != text ||
                !asset.Name.Equals($"TeknoParrotUi-{version}-win-x64.zip", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException($"The release version and package do not match for {name}.");
        var expected = $"https://github.com/{repository}/releases/download/{tag}/{Uri.EscapeDataString(asset.Name)}";
        var pin = ReviewedLegacyDigest(name, release, asset, expected);
        var digest = asset.Digest ?? pin;
        if (!string.Equals(asset.Url, expected, StringComparison.OrdinalIgnoreCase) ||
            asset.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            asset.Size is <= 0 or > 4L * 1024 * 1024 * 1024 ||
            digest == null || !Regex.IsMatch(digest, @"\Asha256:[A-Fa-f0-9]{64}\z") ||
            (pin != null && !pin.Equals(digest, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"The update service did not provide a verified Windows ZIP for {name}.");
        return new(name, version, new Uri(asset.Url), asset.Size, digest[7..].ToUpperInvariant());
    }

    // These three GitHub assets predate published checksums. The pins cover the ZIP bytes,
    // cross-checked against two existing installations. Replacements need their own digest.
    private static string? ReviewedLegacyDigest(string name, Release release, Asset asset, string expected)
    {
        if (release.Draft != false || release.Prerelease != false || asset.Url != expected) return null;
        return (name, release.Id, release.Name, asset.Id, asset.Name, asset.Size) switch
        {
            ("TeknoParrotN2", 17147148, "TeknoParrotN2Core_1.0.0.1", 12382209, "TeknoParrotN2Core_1.0.0.1.zip", 38_250_694)
                => "sha256:1562819DF10924D5134522BAF46C0AB9E3E6C3996DD7A62015F2A908577BBBB6",
            ("OpenSndGaelco", 29466182, "1.0.0.4", 186401062, "OpenSndGaelco.zip", 42_597)
                => "sha256:343144920EFE7537F19CF5F2796314F1CF1D43C5B3B4EE064E43B727397C3704",
            ("OpenSndVoyager", 29478200, "1.0.0.1", 23729173, "OpenSndVoyager.zip", 60_789)
                => "sha256:21E4B9D2B1658FA847C14751F70015576B825C6F470F9F7D2A545243894A42C5",
            _ => null
        };
    }
}

internal sealed record MigrationApproval(string InstallerVersion, string LauncherVersion,
    string LauncherUrl, string LauncherSha256)
{
    internal void RequireMatch(CoreItem launcher, Version? installer)
    {
        if (!launcher.IsLauncher || installer == null || InstallerVersion != installer.ToString() ||
            LauncherVersion != launcher.Version.ToString() || LauncherUrl != launcher.Url.AbsoluteUri ||
            !string.Equals(LauncherSha256, launcher.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This upgrade is no longer approved. Refresh or download the current installer.");
    }
}
