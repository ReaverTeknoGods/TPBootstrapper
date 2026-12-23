using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TPBootstrapper;

internal static class WindowTests
{
    internal static void Run(string workspace, PackageDelivery delivery, string packageHash, Action<bool> setPaused,
        Action<bool> rejectManifest, Func<int> requests, Action<bool, string> expect)
    {
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(workspace, name)).FullName;
        var local = Folder("private");
        var empty = Folder("fresh");
        var other = Folder("debug output");
        File.WriteAllText(Path.Combine(other, "unrelated.dll"), "untouched");
        string? selection = null;
        int picks = 0;
        MainWindow Open(params string[] args)
        {
            var window = new MainWindow(args, delivery, _ =>
            {
                picks++;
                return Task.FromResult(selection);
            }, local);
            window.Show();
            Wait(window);
            return window;
        }
        static T Find<T>(MainWindow w, string name) where T : Control => w.FindControl<T>(name)!;
        static Button ButtonOf(MainWindow w, string name) => Find<Button>(w, name);
        static string? Status(MainWindow w) => Find<TextBlock>(w, "StatusText").Text;
        static void Wait(MainWindow w)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            while (Find<ProgressBar>(w, "Progress").IsVisible)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException(Status(w));
                Thread.Sleep(5);
                Dispatcher.UIThread.RunJobs();
            }
        }
        static void Click(MainWindow w, string name)
        {
            var button = ButtonOf(w, name);
            if (!button.IsEffectivelyVisible || !button.IsEffectivelyEnabled)
                throw new Exception($"'{name}' unavailable. {Status(w)}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(w);
        }
        static bool AtHome(MainWindow w) =>
            Find<StackPanel>(w, "ChoicesPanel").IsVisible && !Find<StackPanel>(w, "ActionPanel").IsVisible &&
            new[] { "InstallBtn", "UpgradeBtn", "RepairBtn" }.All(id => ButtonOf(w, id).IsEffectivelyVisible) &&
            string.IsNullOrEmpty(Find<TextBox>(w, "InstallDirTextBox").Text) &&
            !Find<ProgressBar>(w, "Progress").IsVisible && !ButtonOf(w, "CancelBtn").IsVisible;
        static bool NoActions(MainWindow w) =>
            !ButtonOf(w, "PrimaryBtn").IsVisible && !ButtonOf(w, "RestoreBtn").IsVisible &&
            !ButtonOf(w, "LaunchBtn").IsVisible && !Find<StackPanel>(w, "ModulePanel").IsVisible &&
            !Find<StackPanel>(w, "ReviewPanel").IsVisible;

        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = other;
        try
        {
            int initial = requests();
            var normal = Open();
            expect(AtHome(normal) && string.IsNullOrEmpty(Status(normal)) && picks == 0 && requests() == initial,
                "starting in a non-empty debug directory shows only three choices without network access");
            foreach (string id in new[] { "InstallBtn", "UpgradeBtn", "RepairBtn" })
            {
                Click(normal, id);
                expect(AtHome(normal) && requests() == initial, "cancelled folder selection leaves choices intact for " + id);
            }
            selection = other;
            Click(normal, "InstallBtn");
            expect(NoActions(normal) && requests() == initial && Find<TextBlock>(normal, "DetailsText").Text!.Contains("empty folder"),
                "occupied folder gets specific installation guidance and no download");
            selection = empty;
            Click(normal, "BrowseBtn");
            var primary = ButtonOf(normal, "PrimaryBtn");
            expect(primary.IsVisible && primary.IsEnabled && primary.Content?.ToString() == "Install launcher",
                "empty folder offers a direct install");
            rejectManifest(true);
            Click(normal, "RefreshBtn");
            expect(NoActions(normal) && !string.IsNullOrWhiteSpace(Status(normal)) && !Directory.EnumerateFileSystemEntries(empty).Any(),
                "failed manifest refresh clears a previously valid launcher and blocks install");
            rejectManifest(false);
            Click(normal, "RefreshBtn");
            expect(Find<CheckBox>(normal, "Consent").IsChecked != true && !ButtonOf(normal, "ConfirmBtn").IsEnabled &&
                !Find<StackPanel>(normal, "ModulePanel").IsVisible, "no implicit consent or early component install");
            primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(Find<ProgressBar>(normal, "Progress").IsVisible && ButtonOf(normal, "CancelBtn").IsVisible &&
                !ButtonOf(normal, "HomeBtn").IsEffectivelyEnabled, "progress and cancellation during processing only");
            Wait(normal);
            expect(Status(normal)?.Contains("incomplete Windows launcher") == true &&
                !Directory.EnumerateFileSystemEntries(empty).Any() && !Find<StackPanel>(normal, "ReviewPanel").IsVisible &&
                !Directory.EnumerateFileSystemEntries(local).Any(), "invalid fresh package leaves no backup, user files or open review");
            Click(normal, "HomeBtn");
            expect(AtHome(normal) && NoActions(normal) && string.IsNullOrEmpty(Status(normal)), "back clears stale folder and status");

            Directory.CreateDirectory(Path.Combine(empty, "libs", "de"));
            Directory.CreateDirectory(Path.Combine(empty, "GameProfiles"));
            Click(normal, "InstallBtn");
            expect(primary.IsEnabled && primary.IsVisible && primary.Content?.ToString() == "Install launcher",
                "empty launcher directories after recovery permit a fresh install");
            Click(normal, "HomeBtn");
            initial = requests();
            var stale = Open("--migrate-from", empty);
            expect(NoActions(stale) && requests() == initial, "stale handoff never installs into an empty folder");
            stale.Close();
            var invalid = Open("--migrate-from", "relative");
            expect(AtHome(invalid) && !string.IsNullOrEmpty(Status(invalid)) && requests() == initial,
                "invalid arguments do not fall back to the working directory");
            invalid.Close();

            var resume = Folder("unfinished fresh install");
            var marker = Path.Combine(resume, UpgradeFiles.Marker);
            File.WriteAllText(marker, "fresh-v1:" + new string('0', 64));
            selection = resume;
            Click(normal, "InstallBtn");
            expect(NoActions(normal) && Status(normal)?.Contains("different package") == true,
                "a different release cannot be installed over an interrupted fresh install");
            File.WriteAllText(marker, "fresh-v1:" + packageHash);
            Click(normal, "RefreshBtn");
            expect(primary.IsVisible && primary.Content?.ToString() == "Resume installation" &&
                !ButtonOf(normal, "RestoreBtn").IsVisible, "same package can resume without entering migration recovery");
            Click(normal, "HomeBtn");
            initial = requests();

            var classic = Folder("classic 1.0 日本語");
            var player = Path.Combine(classic, UpgradeFiles.Player);
            File.Copy(Path.ChangeExtension(typeof(WindowTests).Assembly.Location, ".exe"), player);
            expect(InstallTarget.Inspect(classic).Kind == InstallKind.Unknown, "lone executable does not qualify as a classic installation");
            File.WriteAllText(Path.Combine(classic, "ParrotPatcher.exe"), "fixture");
            Directory.CreateDirectory(Path.Combine(classic, "GameProfiles"));
            File.WriteAllText(Path.Combine(classic, "GameProfiles", "demo.xml"), "<GameProfile />");
            var modern = Folder("modern");
            var assembly = typeof(App).Assembly.Location;
            File.Copy(Path.ChangeExtension(assembly, ".exe"), Path.Combine(modern, UpgradeFiles.Player));
            File.Copy(assembly, Path.Combine(modern, "TeknoParrotUi.dll"));
            File.WriteAllText(Path.Combine(modern, "TeknoParrotUi.runtimeconfig.json"), "{}");

            foreach (var (action, wrong) in new[] { ("InstallBtn", classic), ("InstallBtn", modern),
                ("UpgradeBtn", empty), ("UpgradeBtn", modern), ("RepairBtn", classic), ("RepairBtn", empty) })
            {
                selection = wrong;
                Click(normal, action);
                expect(NoActions(normal) && requests() == initial, $"{action} rejects {Path.GetFileName(wrong)} before any request");
                Click(normal, "HomeBtn");
            }
            selection = classic;
            Click(normal, "UpgradeBtn");
            expect(primary.IsVisible && primary.IsEnabled && primary.Content?.ToString() == "Prepare upgrade" &&
                requests() == initial + 3, "manual upgrade checks manifest, catalog and approval");
            Click(normal, "HomeBtn");
            var priorPicks = picks;
            var direct = Open("--migrate-from", classic);
            expect(!Find<StackPanel>(direct, "ChoicesPanel").IsVisible && picks == priorPicks &&
                Find<TextBox>(direct, "InstallDirTextBox").Text == classic &&
                ButtonOf(direct, "PrimaryBtn").Content?.ToString() == "Prepare upgrade" &&
                ButtonOf(direct, "PrimaryBtn").IsEffectivelyEnabled &&
                !Find<StackPanel>(direct, "ModulePanel").IsVisible && !Find<StackPanel>(direct, "ReviewPanel").IsVisible &&
                Find<CheckBox>(direct, "Consent").IsChecked != true, "1.0 opens only its own opt-in upgrade without a picker");
            setPaused(true);
            Click(direct, "PrimaryBtn");
            expect(Status(direct)?.Contains("temporarily unavailable") == true &&
                !Directory.EnumerateDirectories(classic, ".tp-ui-stage-*").Any(), "paused upgrade leaves 1.0 unchanged");
            Click(direct, "RefreshBtn");
            expect(NoActions(direct), "paused catalog clears a previous approval");
            selection = empty;
            Click(direct, "BrowseBtn");
            expect(NoActions(direct), "changing the handoff folder preserves the upgrade restriction");
            Click(direct, "HomeBtn");
            expect(AtHome(direct), "back from a classic handoff clears the source folder");
            direct.Close();

            selection = modern;
            Click(normal, "RepairBtn");
            expect(primary.Content?.ToString() == "Review repair or update" &&
                Find<StackPanel>(normal, "ModulePanel").IsEffectivelyVisible, "recognized 2.0 offers repair and add-only components");
            rejectManifest(true);
            Click(normal, "RefreshBtn");
            expect(NoActions(normal), "unauthenticated update cannot offer repair or component downloads");
            rejectManifest(false);
            Click(normal, "RefreshBtn");
            selection = null;
            Click(normal, "BrowseBtn");
            expect(Find<TextBox>(normal, "InstallDirTextBox").Text == modern && primary.IsVisible,
                "cancelled folder change preserves the selected installation");
            Click(normal, "HomeBtn");
            expect(AtHome(normal) && NoActions(normal), "back hides components and repair controls");
            File.WriteAllText(Path.Combine(modern, UpgradeFiles.Marker), "test");
            selection = modern;
            initial = requests();
            Click(normal, "RepairBtn");
            expect(NoActions(normal) && initial == requests(), "interrupted install blocks ordinary repairs");
            Click(normal, "HomeBtn");

            // Give the window a real, recoverable checkpoint without touching the user's backup folder.
            var tx = LauncherUpgrade.Open(classic, local);
            var beforePlayer = UpgradeFiles.Stamp(player);
            var profile = Path.Combine(classic, "UserProfiles", "demo.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
            File.WriteAllText(profile, "original controls");
            var stage = LauncherUpgrade.CreateStage(classic);
            var names = new[] { UpgradeFiles.Player, "TeknoParrotUi.dll", "TeknoParrotUi.runtimeconfig.json" };
            foreach (var name in names) File.Copy(Path.Combine(modern, name), Path.Combine(stage, name));
            var backup = tx.Snapshot(names, default);
            var point = tx.Seal(backup, "2.0.0.12", true, UpgradeTransaction.ReadSnapshot(backup),
                names.ToDictionary(n => n, n => (FileStamp?)UpgradeFiles.Stamp(Path.Combine(stage, n))));
            tx.InstallAsync(point, stage, () => Task.CompletedTask, default).GetAwaiter().GetResult();
            LauncherUpgrade.DiscardStage(stage);
            File.WriteAllText(profile, "new controls");
            selection = classic;
            Click(normal, "RepairBtn");
            expect(ButtonOf(normal, "RestoreBtn").IsEffectivelyVisible && requests() == initial &&
                !primary.IsVisible, "backup is available immediately offline, even while upgrades are paused");
            Click(normal, "RestoreBtn");
            var consent = Find<CheckBox>(normal, "Consent");
            expect(Find<SelectableTextBlock>(normal, "ReviewText").Text!.Contains(point.BackupName) &&
                consent.IsChecked != true && !ButtonOf(normal, "ConfirmBtn").IsEnabled, "restore identifies the exact backup and requires consent");
            consent.IsChecked = true;
            Click(normal, "BackBtn");
            expect(consent.IsChecked != true && File.ReadAllText(profile) == "new controls", "cancelling clears consent and preserves edits");
            Click(normal, "RestoreBtn");
            consent.IsChecked = true;
            Click(normal, "ConfirmBtn");
            expect(requests() == initial && Status(normal)?.Contains("Backup restored") == true &&
                UpgradeFiles.Stamp(player) == beforePlayer && File.ReadAllText(profile) == "original controls" &&
                tx.State().Classic == null && NoActions(normal), "offline restore reinstates the original launcher and controls");
            expect(Directory.EnumerateFiles(tx.Storage, "demo.xml", SearchOption.AllDirectories)
                .Any(file => File.ReadAllText(file) == "new controls"), "restore keeps the later control edits in a separate snapshot");
            normal.Close();
        }
        finally { Environment.CurrentDirectory = previous; }
    }
}
