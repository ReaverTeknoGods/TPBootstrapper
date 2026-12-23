using TeknoParrot.UpdateSecurity;
using TeknoParrot.UpdateSecurity.Tests;

// Use a new temporary key and an isolated application-data directory per invocation.
const string url = "https://github.com/teknogods/TeknoParrot/releases/download/Tool/Tool.zip";
var package = new byte[] { 0, 1, 2, 3 };
const string version = "1.2.3.4";
if (args.Length == 1)
{
    UpdateManifest.Parse(File.ReadAllBytes(args[0])).Require("windows", "Tool", version, url)
        .Verify(new MemoryStream(package));
    Console.WriteLine("Signer output accepted by the embedded public key.");
    return;
}

var row = ManifestFixture.Row("windows", "Tool", version, url, package);
long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
byte[] Sign(string text, long created, long expires) =>
    ManifestFixture.Sign($"TP-UPDATES/1\t{created}\t{expires}\n{text}\n");

int rejected = 0;
void Reject(Action action)
{
    try { action(); }
    catch (InvalidDataException) { ++rejected; return; }
    throw new Exception("Expected rejection at case " + (rejected + 1));
}
var catalog = Sign(row, now - 120, now + 86400);
var verified = UpdateManifest.Parse(catalog);
var entry = verified.Require("windows", "Tool", version, url);
var stream = new MemoryStream(package) { Position = 1 };
entry.Verify(stream);
if (stream.Position != 0) throw new Exception("Stream not rewound");
Reject(() => verified.Require("windows", "Tool", version, url.ToLowerInvariant()));
Reject(() => verified.Require("windows", "Tool", "1.2.3.3", url));
Reject(() => verified.Require("linux", "Tool", version, url));
Reject(() => entry.Verify(new MemoryStream(new byte[4])));
Reject(() => entry.Verify(new MemoryStream(new byte[5])));
Reject(() => UpdateManifest.Parse(catalog[..^1]));
Reject(() => UpdateManifest.Parse(new byte[1024 * 1024 + 1]));
catalog[^1] ^= 1;
Reject(() => UpdateManifest.Parse(catalog));
Reject(() => UpdateManifest.Parse(Sign(row, now + 600, now + 86400)));
Reject(() => UpdateManifest.Parse(Sign(row, now - 300, now - 1)));
Reject(() => UpdateManifest.Parse(Sign(row, now, now + 15 * 86400)));
foreach (var invalid in new[] { "", row + "\n", row + "\n" + row.Replace("Tool", "tool"), row + "\t",
    row.Replace("https:", "http:"), row.Replace("\t4\t", "\t0\t"), row.Replace(version, "1.0"),
    row.Replace("Tool", "../Tool"), row.Replace("windows", "other"), row.Replace("\t", "\r") })
    Reject(() => UpdateManifest.Parse(Sign(invalid, now, now + 86400)));
UpdateManifest.Parse(Sign(row, now, now + 86400));
Reject(() => UpdateManifest.Parse(Sign(row, now - 120, now + 86400)));
Console.WriteLine($"Protocol checks passed, including {rejected} rejection cases and persisted rollback detection.");
