using System.Text.Json;
using TeknoParrot.UpdateSecurity;
using TeknoParrot.UpdateSecurity.Tests;
using TPBootstrapper;

// Reproduce the Windows response layout, including older release names and absent
// digests. Build uses synthetic metadata. CheckLegacyPins replays public asset metadata only.
internal static class WindowsFeedFixture
{
    private const string Standard = """
        TeknoViper TeknoVegas TeknoModel1 TeknoG4 TeknoHNG64 TeknoHornet TeknoZeus TeknoModel2 TeknoM2
        TeknoAGX TeknoCobra TeknoS11 TeknoS21 TeknoS22 TeknoMVS TeknoCPS TeknoSS32 TeknoS23 TeknoVUnit
        TeknoGClub TeknoAir TeknoTPJC TeknoHDrive TeknoMagic TeknoModel3 TeknoNaomi ScoreSubmission
        TeknoDraw SegaApi FFBBlaster CrediarDolphin Play GTonTP EXVSonTP TekkenOnTP PokkenOnTP cxbxr
        pcsx2x6 TeknoSTV TeknoFL TeknoVP TeknoEagle Tekno3DO TeknoCoJag TeknoG3D TeknoGRE TeknoTJC
        TeknoPNet TeknoPsikyo TeknoChi TeknoTZ TeknoRender0 TeknoDOS TeknoTZero TeknoAppoooh TeknoBankP
        TeknoMrJong TeknoSpyHunter TeknoMCR TeknoWilliams TeknoYUnit TeknoRunGun TeknoTUnit TeknoKI TeknoXUnit
        TeknoFunkyBee TeknoDrMicro TeknoMJKidai TeknoHigemaru TeknoMouser TeknoTimeLimit TeknoH1 TeknoWUnit
        """;

    internal static void Check(Action<bool, string> expect)
    {
        var catalog = WindowsCatalog.Parse(Build(restoreMissingDigests: false));
        expect(catalog.LauncherPackage.Url.AbsolutePath.EndsWith("/TeknoParrotUi-2.0.0.177-win-x64.zip") &&
            catalog.LauncherPackage.Version == new Version(2, 0, 0, 177), "Windows second on a shared prerelease with a prefixed title");
        expect(catalog.Modules.Count == 79 && catalog.Modules.All(m => m.Name is not ("TeknoParrotUI" or "OpenSegaAPI")) &&
            catalog.Modules.Count(m => ModuleLayout.Optional(m.Name)) == 4, "79 supported Windows modules including four opt-in tools");
        expect(catalog.Unavailable.SequenceEqual(["TeknoParrotN2", "OpenSndGaelco", "OpenSndVoyager"]),
            "reject only missing digests in known Windows modules");
        expect(catalog.Modules.Single(m => m.Name == "RPCS3").Version == new Version(1, 0, 0, 9) &&
            catalog.Modules.Single(m => m.Name == "TeknoZR107").Version == new Version(0, 1, 0, 9),
            "honor the RPCS3 repository override and the TeknoZR107 filename without a separator");
        var fullFeed = Build(restoreMissingDigests: true);
        var replenished = WindowsCatalog.Parse(fullFeed);
        expect(replenished.Modules.Count == 82 && replenished.Unavailable.Count == 0,
            "N2 and sound package formats are accepted once digests are present");
        var signed = WindowsCatalog.Parse(fullFeed, Sign(replenished.Modules.Append(replenished.LauncherPackage)));
        expect(signed.Modules.Count == 82 && signed.Unavailable.Count == 0,
            "signed manifest covers launcher, all Windows components and their repository overrides");
        expect(!ModuleLayout.VersionMarker("TeknoKI"), "read TeknoKI version from the executable");
        CheckLegacyPins(expect);
    }

    private static UpdateManifest Sign(IEnumerable<CoreItem> items) =>
        UpdateManifest.Parse(ManifestFixture.Create(items.Select(item => ManifestFixture.Row("windows", item.Name,
            item.Version.ToString(), item.Url.AbsoluteUri, item.Bytes, Convert.FromHexString(item.Sha256))).ToArray()));

    private static void CheckLegacyPins(Action<bool, string> expect)
    {
        using var document = JsonDocument.Parse(Build(restoreMissingDigests: false));
        var launcher = document.RootElement.EnumerateArray().Single(e =>
            e.GetProperty("component").GetString() == WindowsCatalog.Launcher);
        foreach (var (component, releaseId, title, assetId, file, size, hash) in new[]
        {
            ("TeknoParrotN2", 17147148, "TeknoParrotN2Core_1.0.0.1", 12382209, "TeknoParrotN2Core_1.0.0.1.zip", 38_250_694,
                "1562819DF10924D5134522BAF46C0AB9E3E6C3996DD7A62015F2A908577BBBB6"),
            ("OpenSndGaelco", 29466182, "1.0.0.4", 186401062, "OpenSndGaelco.zip", 42_597,
                "343144920EFE7537F19CF5F2796314F1CF1D43C5B3B4EE064E43B727397C3704"),
            ("OpenSndVoyager", 29478200, "1.0.0.1", 23729173, "OpenSndVoyager.zip", 60_789,
                "21E4B9D2B1658FA847C14751F70015576B825C6F470F9F7D2A545243894A42C5")
        })
        {
            var repo = component == "TeknoParrotN2" ? "TeknoParrot" : component;
            var url = $"https://github.com/teknogods/{repo}/releases/download/{component}/{file}";
            var asset = new { id = assetId, name = file, size, browser_download_url = url, digest = (string?)null };
            var release = new { id = releaseId, name = title, tag_name = component, draft = false,
                prerelease = false, assets = new[] { asset } };
            CoreItem? Read(object release) => WindowsCatalog.Parse(JsonSerializer.Serialize(
                new object[] { launcher, new { component, release } })).Modules.SingleOrDefault();
            expect(Read(release)?.Sha256 == hash, $"pin original {component} archive");
            var body = JsonSerializer.Serialize(new object[] { launcher, new { component, release } });
            var ui = WindowsCatalog.Parse(body).LauncherPackage;
            expect(WindowsCatalog.Parse(body, Sign([ui])).Modules.Count == 0 &&
                WindowsCatalog.Parse(body, Sign([ui, Read(release)!])).Modules.Single().Sha256 == hash,
                $"reviewed {component} checksum still needs a signed entry");
            expect(Read(release with { id = releaseId + 1 }) == null &&
                Read(release with { name = "1.0.0.5" }) == null &&
                Read(release with { prerelease = true }) == null &&
                Read(release with { assets = [asset with { id = assetId + 1 }] }) == null &&
                Read(release with { assets = [asset with { size = size + 1 }] }) == null &&
                Read(release with { assets = [asset with { browser_download_url = url.ToUpperInvariant() }] }) == null,
                $"never reuse {component} pin for a different release or asset");
            var replacement = "sha256:" + new string('a', 64);
            expect(Read(release with { assets = [asset with { digest = "" }] }) == null &&
                Read(release with { assets = [asset with { digest = replacement }] }) == null &&
                Read(release with { assets = [asset with { id = assetId + 1, digest = replacement }] })?.Sha256 == new string('A', 64),
                $"reject invalid or conflicting {component} digest and allow a checksummed replacement");
        }
    }

    private static string Build(bool restoreMissingDigests)
    {
        const string main = "teknogods/TeknoParrot";
        var entries = new List<object>();
        void Add(string component, string title, string[] files, string repo = main, string? tag = null, bool legacy = false)
        {
            tag ??= component;
            var assets = files.Select(name => new
            {
                name, size = 1234,
                digest = legacy && !restoreMissingDigests ? null : "sha256:" + new string('b', 64),
                browser_download_url = $"https://github.com/{repo}/releases/download/{tag}/{name}"
            });
            entries.Add(new { component, release = new
                { name = title, tag_name = tag, draft = false, prerelease = component == "TeknoParrotUI-net8", assets } });
        }
        Add("TeknoParrotUI", "TeknoParrotUI_1.0.0.2388", ["TeknoParrotUi.zip"], tag: "TeknoParrotUi");
        Add("OpenSegaAPI", "1.0.0.134", ["Opensegaapi.zip"], "teknogods/OpenSegaAPI");
        foreach (var name in new[] { "OpenParrotWin32", "OpenParrotx64" })
            Add(name, name + "_1.0.0.787", [name + ".zip"], "teknogods/OpenParrot");
        foreach (var name in Standard.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            Add(name, name + "_0.1.0.5", [name + "_0.1.0.5.zip"]);
        foreach (var name in new[] { "TeknoParrot", "TeknoParrotElfLdr2", "TeknoParrotN2" })
            Add(name, name + "Core_1.0.0.1", [name + "Core_1.0.0.1.zip"], legacy: name == "TeknoParrotN2");
        foreach (var name in new[] { "OpenSndGaelco", "OpenSndVoyager" })
            Add(name, "1.0.0.1", [name + ".zip"], "teknogods/" + name, legacy: true);
        Add("RPCS3", "RPCS3_1.0.0.9", ["RPCS3_1.0.0.9.zip"], "ReaverTeknoGods/rpcs3", "rpcs3x6-windows");
        Add("TeknoZR107", "TeknoZR107_0.1.0.9", ["TeknoZR1070.1.0.9.zip"]);
        Add("TeknoParrotUI-net8", "TeknoParrotUI_2.0.0.177",
            ["TeknoParrotUi-2.0.0.177-linux-x64.zip", "TeknoParrotUi-2.0.0.177-win-x64.zip"]);
        return JsonSerializer.Serialize(entries);
    }
}
