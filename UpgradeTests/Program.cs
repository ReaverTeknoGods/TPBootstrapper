using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TPBootstrapper;
using static TPBootstrapper.UpgradeFiles;

// Real filesystem transactions under a private, dynamically created temp directory.
// No production download, publisher, or signature gate is disabled by this harness.
const string Profile = @"UserProfiles\SR3.xml";
const string Bindings = @"InputBindings\SR3.json";
const string Preset = @"UserProfiles\Profiles\My cabinet\SR3.xml";
const string Custom = @"GameProfiles\Unmatched.xml";
const string Shared = @"GameProfiles\SameAtUpgrade.xml";
const string Save = @"Games\User\Saves\local.save";
const string Library = @"libs\TeknoParrotUi.Common.dll";
const string Settings = "ParrotData.xml";
int checks = 0;
void Expect(bool pass, string reason)
{
    if (!pass) throw new InvalidOperationException(reason);
    checks++;
}

var basePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "tp-upgrade-" + Guid.NewGuid().ToString("N")));
if (args.Length == 2 && args[0] == "--interrupt")
{
    // The child cannot choose an arbitrary installation or backups.
    if (!Guid.TryParseExact(args[1], "N", out _)) return 2;
    basePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "tp-upgrade-" + args[1]));
    var interrupted = Create("power");
    await interrupted.Switch(() => { Environment.Exit(37); return Task.CompletedTask; });
    return 2;
}
Directory.CreateDirectory(basePath);

static void Write(string parent, string name, string content)
{
    var target = Under(parent, name);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllText(target, content, Encoding.UTF8);
}

Trial Create(string title, bool classic = true)
{
    string folder = Under(basePath, title);
    string live = Under(folder, "遊び room");
    string stage = Under(folder, "stage");
    Directory.CreateDirectory(stage);
    foreach (var name in new[] { Profile, Preset, Player, Library, Settings, Custom, Shared, Save })
        Write(live, name, "original " + name);
    var transaction = new UpgradeTransaction(live, Under(folder, "private"));
    using var held = transaction.Lock();
    transaction.CheckIdle();
    var changes = new Dictionary<string, FileStamp?>(Names);
    foreach (var name in new[] { Profile, Player, Library, Bindings, "UiOptions.json" })
    {
        Write(stage, name, "converted " + name);
        changes[name] = Stamp(Under(stage, name));
    }
    foreach (string name in ClassicFiles) Write(live, name, "legacy " + name);
    var payload = new HashSet<string>(Names) { @"libs\Utf8Json.dll", Library, Shared };
    foreach (var retired in LauncherUpgrade.RetiredFiles(live, payload, classic))
        changes[retired] = null;
    string backup = transaction.Snapshot(changes.Keys, default);
    var before = UpgradeTransaction.ReadSnapshot(backup);
    var point = transaction.Seal(backup, "2.0.0.12", classic, before, changes);
    return new(transaction, live, stage, backup, point, before);
}

void Intact(Trial t)
{
    foreach (var item in t.Before)
        Expect(Stamp(Under(t.Live, item.Key)) == item.Value, "Original file changed: " + item.Key);
    foreach (var name in new[] { Bindings, Marker, "UiOptions.json" })
        Expect(!File.Exists(Under(t.Live, name)), "A migrated file remained: " + name);
    Expect(File.ReadAllText(Under(t.Live, Save)) == "original " + Save, "The game save changed.");
}
async Task Fails(Func<Task> action)
{
    try { await action(); }
    catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
    {
        checks++;
        return;
    }
    throw new InvalidOperationException("A failed transaction was accepted.");
}

try
{
    var cancel = Create("cancel");
    const string config = "TeknoParrotUi.runtimeconfig.json";
    Write(cancel.Stage, config, """{"runtimeOptions":{"configProperties":{}}}""");
    await Fails(() => Task.Run(() => LauncherUpgrade.RequireMigrationSupport(cancel.Stage)));
    Write(cancel.Stage, config, """{"runtimeOptions":{"configProperties":{"TeknoParrot.ClassicMigration":"v1"}}}""");
    LauncherUpgrade.RequireMigrationSupport(cancel.Stage);
    Intact(cancel);
    await Fails(() => cancel.Transaction.InstallAsync(cancel.Point, cancel.Stage, () => Task.CompletedTask, new(true)));
    Intact(cancel);
    var changed = Create("changed");
    Write(changed.Live, Profile, "changed during review");
    await Fails(() => changed.Switch());
    Expect(File.ReadAllText(Under(changed.Live, Profile)) == "changed during review", "Concurrent edit lost.");
    var appeared = Create("new");
    Write(appeared.Live, @"UserProfiles\New.xml", "new profile");
    await Fails(() => appeared.Switch());
    Intact(appeared);
    foreach (string victim in new[] { "manifest", "backup", "stage" })
    {
        var trial = Create(victim);
        if (victim == "manifest") Write(trial.Backup, "manifest.json", "{}");
        if (victim == "backup") Write(trial.Backup, @"Files\" + Preset, "damaged");
        if (victim == "stage") Write(trial.Stage, Library, "damaged");
        await Fails(() => trial.Switch());
        Intact(trial);
    }
    var failed = Create("startup");
    await Fails(() => failed.Switch(() => throw new IOException("Failed confirmation")));
    Intact(failed);

    var success = Create("success");
    foreach (var name in ClassicFiles)
        Expect(!LauncherFile(name) && success.Before.ContainsKey(name), "Legacy file is missing from backup or allowed in package.");
    await Fails(() => Task.Run(() => LauncherUpgrade.RetiredFiles(success.Live, new(Names) { @"libs\Utf8Json.dll" }, false)));
    using (var handle = File.Open(Under(success.Live, Player), FileMode.Open, FileAccess.Read, FileShare.Read))
        await Fails(() => success.Switch());
    await success.Switch(() =>
    {
        Expect(File.Exists(Under(success.Live, Marker)), "Startup barrier is missing.");
        Expect(File.ReadAllText(Under(success.Live, Profile)) == "converted " + Profile, "Profile conversion missing.");
        Expect(!File.Exists(Under(success.Live, Custom)), "Unverified stock template was published.");
        foreach (string name in ClassicFiles)
            Expect(!File.Exists(Under(success.Live, name)), "Classic artifact still active.");
        return Task.CompletedTask;
    });
    var reviewed = success.Transaction.State();
    Expect(reviewed.Classic == success.Point, "No classic recovery checkpoint.");
    // A valid backup on disk must not replace the one the user reviewed, even
    // if the folder is the same and only the manifest stamp has changed.
    var other = success.Point with { BackupName = "previous-backup" };
    var changedManifest = success.Point with { Manifest = success.Point.Manifest with { Size = 0 } };
    foreach (var stale in new[] { new RecoveryState(Classic: other), new RecoveryState(Classic: changedManifest),
        reviewed with { Pending = other } })
        await Fails(() => Task.Run(() => success.Transaction.Restore(stale, default)));
    Expect(success.Transaction.State() == reviewed && !File.Exists(Under(success.Live, Marker)) &&
        Directory.GetDirectories(success.Transaction.Storage).Length == 1 &&
        File.ReadAllText(Under(success.Live, Player)) == "converted " + Player,
        "A stale restore request touched the installation or recovery data.");
    using (var handle = File.Open(Under(success.Live, Player), FileMode.Open, FileAccess.Read, FileShare.Read))
        await Fails(() => Task.Run(() => success.Transaction.Restore(reviewed, default)));
    Write(success.Live, Bindings, "controls changed after upgrade");
    Write(success.Live, Preset, "new preset");
    Write(success.Live, Shared, "later launcher update");
    Write(success.Live, @"UserProfiles\New.xml", "new game");
    success.Transaction.Restore(reviewed, default);
    Intact(success);
    await Fails(() => Task.Run(() => success.Transaction.Restore(reviewed, default)));
    Expect(Directory.GetDirectories(success.Transaction.Storage).Any(folder =>
        File.Exists(Under(folder, @"Files\" + Bindings)) &&
        File.ReadAllText(Under(folder, @"Files\" + Bindings)) == "controls changed after upgrade" &&
        File.ReadAllText(Under(folder, @"Files\" + Preset)) == "new preset"), "Later edits were discarded.");
    Expect(File.ReadAllText(Under(success.Live, @"UserProfiles\New.xml")) == "new game", "Newly added game disappeared.");

    // Abrupt exit between file replacement and ready acknowledgement cannot run finally handlers.
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Names.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet"))
        start.ArgumentList.Add(typeof(Trial).Assembly.Location);
    start.ArgumentList.Add("--interrupt");
    start.ArgumentList.Add(Path.GetFileName(basePath)["tp-upgrade-".Length..]);
    using var child = Process.Start(start)!;
    await child.WaitForExitAsync();
    Expect(child.ExitCode == 37, "Interruption fixture failed.");
    var path = Under(basePath, "power");
    var recovery = new UpgradeTransaction(Under(path, "遊び room"), Under(path, "private"));
    var interruptedReview = recovery.State();
    var pending = interruptedReview.Pending ?? throw new InvalidOperationException("Missing interruption journal.");
    var pointPath = Under(recovery.Storage, pending.BackupName);
    var power = new Trial(recovery, recovery.Installation, "", pointPath, pending, UpgradeTransaction.ReadSnapshot(pointPath));
    await Fails(() => Task.Run(recovery.CheckIdle));
    // A pending rollback takes priority over a classic restore. Even an
    // identical manifest cannot authorize a different recovery operation.
    await Fails(() => Task.Run(() => recovery.Restore(new RecoveryState(Classic: pending), default)));
    Expect(recovery.State() == interruptedReview && File.Exists(Under(power.Live, Marker)),
        "Unreviewed interruption recovery cleared the startup barrier.");
    recovery.Restore(interruptedReview, default);
    Intact(power);
    Expect(recovery.State().Pending == null, "Recovery journal was not cleared.");
    foreach (var outside in new[] { @"..\outside", @"UserProfiles\..\attack", @"D:\test", @"file:stream", @"\root" })
        await Fails(() => Task.Run(() => Under(basePath, outside)));
    Console.WriteLine($"PASS {checks} upgrade transaction checks including abrupt exit, startup failure, and restored bytes.");
    return 0;
}
finally
{
    if (Path.GetDirectoryName(basePath) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
        Path.GetFileName(basePath).StartsWith("tp-upgrade-") && Root(basePath) == basePath)
    {
        // Never follow reparse points in temporary folders.
        _ = Files(basePath).ToArray();
        Directory.Delete(basePath, true);
    }
}

internal sealed record Trial(UpgradeTransaction Transaction, string Live, string Stage, string Backup,
    Checkpoint Point, Dictionary<string, FileStamp> Before)
{
    internal Task Switch(Func<Task>? callback = null) =>
        Transaction.InstallAsync(Point, Stage, callback ?? (() => Task.CompletedTask), default);
}
