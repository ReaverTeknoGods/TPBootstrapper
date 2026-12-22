namespace TPBootstrapper;

// Only known Windows components may select an installation directory. Editor tools
// are opt-in, as in TeknoParrotUi.Common/Updater/UpdaterCore.BuildDefaultComponents.
internal static class ModuleLayout
{
    private static readonly HashSet<string> Arcade = new(StringComparer.Ordinal)
    {
        "TeknoAppoooh", "TeknoBankP", "TeknoFunkyBee", "TeknoHigemaru", "TeknoMCR", "TeknoMJKidai",
        "TeknoMouser", "TeknoMrJong", "TeknoRunGun", "TeknoSpyHunter", "TeknoTimeLimit", "TeknoWilliams"
    };

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "OpenParrotWin32", "OpenParrotx64", "TeknoParrot", "TeknoViper", "TeknoVegas", "TeknoModel1",
        "TeknoG4", "TeknoHNG64", "TeknoHornet", "TeknoZeus", "TeknoModel2", "TeknoM2", "TeknoAGX",
        "TeknoCobra", "TeknoS11", "TeknoS21", "TeknoS22", "TeknoMVS", "TeknoCPS", "TeknoSS32",
        "TeknoS23", "TeknoVUnit", "TeknoGClub", "TeknoAir", "TeknoTPJC", "TeknoHDrive", "TeknoMagic",
        "TeknoModel3", "TeknoNaomi", "TeknoParrotN2", "OpenSndGaelco", "OpenSndVoyager", "ScoreSubmission",
        "TeknoDraw", "TeknoParrotElfLdr2", "SegaApi", "FFBBlaster", "CrediarDolphin", "Play", "RPCS3",
        "cxbxr", "pcsx2x6", "TeknoCV", "TeknoSTV", "TeknoFL", "TeknoVP", "TeknoEagle", "Tekno3DO",
        "TeknoCoJag", "TeknoG3D", "TeknoGRE", "TeknoTJC", "TeknoPNet", "TeknoPsikyo", "TeknoChi",
        "TeknoTZ", "TeknoRender0", "TeknoDOS", "TeknoZR107", "TeknoTZero", "TeknoYUnit", "TeknoH1",
        "TeknoWUnit", "TeknoTUnit", "TeknoKI", "TeknoXUnit", "TeknoDrMicro"
    };

    internal static bool Optional(string name) => name is "GTonTP" or "EXVSonTP" or "TekkenOnTP" or "PokkenOnTP";
    internal static bool IsKnown(string name) => Known.Contains(name) || Arcade.Contains(name) || Optional(name);
    internal static bool VersionMarker(string name) => Arcade.Contains(name) || Optional(name) ||
        name is "TeknoParrotElfLdr2" or "CrediarDolphin" or "Play" or "TeknoTUnit" or "TeknoWUnit"
            or "TeknoYUnit" or "TeknoXUnit";

    internal static string Folder(string name) => name switch
    {
        "SegaApi" or "OpenSndGaelco" or "OpenSndVoyager" or "ScoreSubmission" or "TeknoDraw" => "TeknoParrot",
        "TeknoParrotN2" => "N2",
        "TeknoParrotElfLdr2" => "ElfLdr2",
        _ when Optional(name) => Path.Combine("Tools", name),
        _ when IsKnown(name) => name,
        _ => throw new InvalidDataException("Unrecognized module.")
    };

    internal static (string Repository, string Tag) Repository(string name) => name switch
    {
        "RPCS3" => ("ReaverTeknoGods/rpcs3", "rpcs3x6-windows"),
        "OpenParrotWin32" or "OpenParrotx64" => ("teknogods/OpenParrot", name),
        "OpenSndGaelco" or "OpenSndVoyager" => ("teknogods/" + name, name),
        _ => ("teknogods/TeknoParrot", name)
    };

    internal static bool Accepts(string name, string file)
    {
        if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            new[] { "linux", "android", "macos", "osx", "arm64", "symbols" }
                .Any(p => file.Contains(p, StringComparison.OrdinalIgnoreCase))) return false;
        return name switch
        {
            "OpenParrotWin32" or "OpenParrotx64" => file.Equals(name + ".zip", StringComparison.OrdinalIgnoreCase),
            "TeknoParrot" or "TeknoParrotElfLdr2" => file.StartsWith(name + "Core_", StringComparison.OrdinalIgnoreCase),
            "cxbxr" or "pcsx2x6" => file.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }
}
