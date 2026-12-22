using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace TPBootstrapper;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "TeknoParrotInstaller/2.0" } }
    };
    private static readonly PackageDelivery DefaultDelivery = new(Http, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeknoParrot", "InstallerDownloads"));
    private readonly PackageDelivery _delivery;
    private readonly Func<string, Task<string?>> _pickFolder;
    private readonly string? _localAppData;
    private WindowsCatalog? _catalog;
    private InstallTarget? _target;
    // The selected action restricts the operation, even if the folder changes.
    private InstallKind? _requested;
    private CancellationTokenSource? _running;
    private string? _stage;
    private UpgradeReview? _review;
    private RecoveryState? _recovery;
    private RecoveryState? _restore;
    private bool _closeRequested;
    private bool _picking;
    private string? _completion;
    private FileStamp? _installedLauncher;

    public MainWindow() : this(Array.Empty<string>()) { }

    internal MainWindow(string[] args, PackageDelivery? delivery = null, Func<string, Task<string?>>? pickFolder = null,
        string? localAppData = null)
    {
        _localAppData = localAppData;
        _delivery = delivery ?? DefaultDelivery;
        _pickFolder = pickFolder ?? PickFolderAsync;
        InitializeComponent();
        Closing += (_, e) =>
        {
            if (_running != null)
            {
                e.Cancel = true;
                _closeRequested = true;
                _running.Cancel();
                StatusText.Text = "Waiting for a safe stopping point…";
            }
            else DiscardReview();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _picking) return;
            if (_running != null) _running.Cancel();
            else if (ReviewPanel.IsVisible) CancelReview();
            else if (_requested != null) ShowChoices();
            else Close();
            e.Handled = true;
        };
        try
        {
            if (InstallTarget.FromArguments(args) is string root)
            {
                SelectFolder(InstallKind.Classic, root);
                Opened += async (_, _) => await RunAsync(token => RefreshAsync(token));
            }
        }
        catch (ArgumentException ex) { StatusText.Text = ex.Message; }
        UpdateButtons();
    }

    private static string FolderPrompt(InstallKind kind) => kind switch
    {
        InstallKind.Empty => "Choose an empty folder for TeknoParrot UI 2.0",
        InstallKind.Classic => "Choose the folder containing TeknoParrot UI 1.0",
        _ => "Choose the folder where TeknoParrot was installed"
    };

    private async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        using var folder = folders.FirstOrDefault();
        return folder?.TryGetLocalPath();
    }

    private async Task BrowseAsync(InstallKind kind)
    {
        if (_picking || _running != null || ReviewPanel.IsVisible) return;
        string? path;
        _picking = true;
        try
        {
            path = await _pickFolder(FolderPrompt(kind));
        }
        catch (Exception ex) { StatusText.Text = ex.Message; return; }
        finally { _picking = false; }
        if (path == null || !IsVisible) return;
        SelectFolder(kind, path);
        await RunAsync(token => RefreshAsync(token, preferLocal: true));
    }

    private void ResetFolder()
    {
        _target = null;
        _completion = null;
        _catalog = null;
        _recovery = null;
        _installedLauncher = null;
        Modules.ItemsSource = null;
        TargetText.Text = DetailsText.Text = ReportText.Text = StatusText.Text = "";
        Pages.ScrollToHome();
    }

    private void SelectFolder(InstallKind kind, string root)
    {
        ResetFolder();
        _requested = kind;
        InstallDirTextBox.Text = root;
    }

    private void ShowChoices()
    {
        ResetFolder();
        _requested = null;
        InstallDirTextBox.Text = "";
        UpdateButtons();
    }

    private void Inspect()
    {
        _target = null;
        _recovery = null;
        TargetText.Text = DetailsText.Text = "";
        if (_requested == null || string.IsNullOrWhiteSpace(InstallDirTextBox.Text)) return;
        var target = InstallTarget.Inspect(InstallDirTextBox.Text, localAppData: _localAppData);
        if (_requested == InstallKind.Modern)
        {
            var state = LauncherUpgrade.Open(target.Root, _localAppData).State();
            if (state.Pending != null || state.Classic != null) _recovery = state;
        }
        _target = target;
        TargetText.Text = target.Kind switch
        {
            InstallKind.Classic or InstallKind.Modern => $"TeknoParrot UI {target.Version} installed",
            InstallKind.Empty => "Empty folder",
            InstallKind.Resume => "Installation unfinished",
            InstallKind.Interrupted => "Installation interrupted",
            _ when _recovery != null => "A local backup is available",
            _ when _requested == InstallKind.Empty => "This folder already contains files",
            _ => "No complete TeknoParrot installation found here"
        };
        DetailsText.Text = target.Kind switch
        {
            _ when _completion != null && _catalog == null => "Your previous files are back in place. You can close the installer.",
            InstallKind.Modern when _completion != null && _installedLauncher == null => "Check your controls in TeknoParrot UI 2.0 before playing.",
            InstallKind.Modern when _completion != null => "You can open TeknoParrot now or add optional components below.",
            InstallKind.Classic when _requested == target.Kind => "Close TeknoParrot and any running games. You can review the backup and controls before switching to 2.0.",
            InstallKind.Modern when _requested == target.Kind => "Repair or update the launcher without replacing your settings or emulator modules.",
            InstallKind.Empty when _requested == target.Kind => "Install the launcher here. You can add optional components afterwards.",
            InstallKind.Resume when _requested == InstallKind.Empty => "Resume with the same package. Files already installed will be checked and kept.",
            InstallKind.Resume => "Go back and choose Install to finish installing the launcher.",
            _ when _recovery != null => "You can restore this installation from its local backup.",
            InstallKind.Interrupted when _requested == InstallKind.Modern => "No backup was found for this Windows account. Check the original folder and account.",
            InstallKind.Interrupted => "Go back and select Repair / Restore to recover this installation.",
            InstallKind.Classic => "To move this installation to 2.0, go back and select Upgrade from TeknoParrot UI 1.0.",
            InstallKind.Modern => "To update this installation, go back and select Repair / Restore.",
            _ => FolderPrompt(_requested.Value) + ". Existing files will stay in place."
        };
    }

    private bool MatchesAction => _target != null &&
        (_target.Kind == _requested || (_requested == InstallKind.Empty && _target.IsFresh));

    private void UpdateButtons()
    {
        bool idle = _running == null, reviewing = ReviewPanel.IsVisible;
        bool modern = _target?.Kind == InstallKind.Modern && MatchesAction;
        ChoicesPanel.IsVisible = _requested == null;
        ActionPanel.IsVisible = _requested != null;
        ActionTitle.Text = _completion ?? _requested switch
        {
            InstallKind.Empty => "Install TeknoParrot UI 2.0",
            InstallKind.Classic => "Upgrade from TeknoParrot UI 1.0",
            _ => "Repair / Restore"
        };
        FolderPanel.IsVisible = SetupPanel.IsVisible = !reviewing;
        FolderPanel.IsEnabled = SetupPanel.IsEnabled = ReviewPanel.IsEnabled = idle;
        CancelBtn.IsVisible = Progress.IsVisible = !idle;
        RestoreBtn.IsVisible = _recovery != null;
        LaunchBtn.IsVisible = modern && _installedLauncher != null;
        BrowseBtn.IsVisible = RefreshBtn.IsVisible = _completion == null;
        PrimaryBtn.IsVisible = MatchesAction && _catalog != null && _completion == null;
        PrimaryBtn.IsEnabled = _catalog != null && (!modern || _target!.Version <= _catalog.LauncherPackage.Version);
        PrimaryBtn.Content = _requested switch
        {
            InstallKind.Classic => "Prepare upgrade",
            InstallKind.Modern => "Review repair or update",
            _ => _target?.Kind == InstallKind.Resume ? "Resume installation" : "Install launcher"
        };
        RefreshBtn.Content = modern && _recovery != null && _catalog == null ? "Check for repair" : "Refresh";
        ModulePanel.IsVisible = modern && _catalog?.Modules.Count > 0;
        AddBtn.IsEnabled = Modules.SelectedItem is CoreItem;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_running != null) return;
        using var operation = _running = new CancellationTokenSource();
        UpdateButtons();
        Progress.Value = 0;
        Progress.IsIndeterminate = true;
        try { await action(operation.Token); }
        catch (OperationCanceledException)
        {
            StatusText.Text = operation.IsCancellationRequested ? "Cancelled. You can retry when ready." : "Download timed out. Retry to resume.";
        }
        catch (HttpRequestException)
        {
            StatusText.Text = "The update service is unavailable. Select Refresh to try again.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            Progress.IsIndeterminate = false;
            _running = null;
            try { if (!ReviewPanel.IsVisible) Inspect(); }
            catch (Exception ex) { StatusText.Text = ex.Message; }
            UpdateButtons();
            if (_closeRequested) Close();
        }
    }

    private async Task RefreshAsync(CancellationToken token, bool preferLocal = false)
    {
        _catalog = null;
        _installedLauncher = null;
        Modules.ItemsSource = null;
        ReportText.Text = "";
        Inspect();
        StatusText.Text = "";
        if (!MatchesAction) return;
        // Restoring a backup must never wait for a network timeout.
        if (preferLocal && _recovery != null)
        {
            StatusText.Text = "A local backup is available. Choose Check for repair to look for an update online.";
            return;
        }
        StatusText.Text = "Checking the Windows update service…";
        var catalog = await _delivery.CatalogAsync(token);
        if (_target!.IsFresh) _target.RequirePackage(catalog.LauncherPackage);
        if (_target.Kind == InstallKind.Classic) await _delivery.CheckApprovalAsync(catalog.LauncherPackage, token);
        _catalog = catalog;
        Modules.ItemsSource = catalog.Modules;
        if (_target.Kind != InstallKind.Classic && catalog.Unavailable.Count > 0)
            ReportText.Text = "Not available as verified Windows packages • " + string.Join(", ", catalog.Unavailable);
        StatusText.Text = _target.Version > catalog.LauncherPackage.Version
            ? "The installed launcher is newer than the available package. Downgrades are disabled."
            : catalog.LauncherPackage.ToString();
    }

    private async void Install_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(InstallKind.Empty);
    private async void Upgrade_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(InstallKind.Classic);
    private async void Repair_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(InstallKind.Modern);
    private async void Browse_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(_requested!.Value);
    private void Home_Click(object? sender, RoutedEventArgs e) => ShowChoices();
    private async void Refresh_Click(object? sender, RoutedEventArgs e) => await RunAsync(token => RefreshAsync(token));
    private void Cancel_Click(object? sender, RoutedEventArgs e) => _running?.Cancel();
    private void SelectionChanged_Module(object? sender, SelectionChangedEventArgs e) => AddBtn.IsEnabled = Modules.SelectedItem is CoreItem;

    private async void Prepare_Click(object? sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        if (!MatchesAction || _catalog == null || ReviewPanel.IsVisible) return;
        var target = _target!;
        var item = _catalog.LauncherPackage;
        bool migrate = target.Kind == InstallKind.Classic;
        target.RequireUnchanged(localAppData: _localAppData);
        target.RequirePackage(item);
        if (target.IsFresh)
        {
            await InstallFreshAsync(target, item, token);
            return;
        }
        if (migrate) await _delivery.CheckApprovalAsync(item, token);
        StatusText.Text = "Downloading and verifying the Windows launcher…";
        _stage = LauncherUpgrade.CreateStage(target.Root);
        try
        {
            await ExtractAsync(item, _stage, token);
            target.RequireUnchanged(_stage, _localAppData);
            Progress.IsIndeterminate = true;
            StatusText.Text = migrate ? "Backing up files and reviewing controls. This may take several minutes…" : "Checking launcher files and disk space…";
            var review = await LauncherUpgrade.PrepareAsync(LauncherUpgrade.Open(target.Root, _localAppData),
                _stage, item.Version.ToString(), migrate, token);
            token.ThrowIfCancellationRequested();
            _review = review;
            ReviewTitle.Text = migrate ? "Review your upgrade" : "Review launcher repair or update";
            ReviewText.Text = $"Source   {target.Version}   →   {item.Version}\n" +
                $"Destination   {target.Root}\nSpace required   {review.RequiredBytes / 1048576d:N1} MB\n" +
                (string.IsNullOrEmpty(review.BackupPath) ? "" : $"Local backup   {review.BackupPath}\n") +
                (migrate ? $"\nThe backup protects launcher files, profiles and settings. Games and emulator modules stay in place.\n\n" +
                    $"{review.Profiles} profiles   •   {review.Converted} converted   •   {review.Existing} already configured\n" +
                    $"{review.Pending} need a device   •   {review.Inactive} inactive   •   {review.Unsupported} unsupported   •   {review.Invalid} invalid\n" +
                    "Test each device in 2.0 before playing. See Controller review.txt in the backup for the full report.\n" : "") +
                string.Join("\n", review.Warnings.Take(12)) +
                (review.Warnings.Length > 12 ? $"\n{review.Warnings.Length - 12} more items in the report." : "");
            ConsentText.Text = migrate ? "I have reviewed the backup and any controls that need setup." : "Install these launcher files in the selected folder.";
            ConfirmBtn.Content = migrate ? "Switch to 2.0" : "Repair or update";
            Consent.IsChecked = false;
            Pages.ScrollToHome();
            ReviewPanel.IsVisible = true;
            StatusText.Text = "Review before continuing. Cancelling keeps the current launcher.";
        }
        catch { DiscardReview(); throw; }
    });

    private async Task InstallFreshAsync(InstallTarget target, CoreItem item, CancellationToken token)
    {
        StatusText.Text = "Starting download…";
        var progress = TrackProgress();
        _installedLauncher = await Task.Run(async () =>
        {
            var stage = LauncherUpgrade.CreateStage(target.Root);
            try
            {
                var payload = await _delivery.ExtractAsync(item, stage, progress, token);
                return FreshInstall.Install(target, item, stage, payload, progress, token, _localAppData);
            }
            finally { LauncherUpgrade.DiscardStage(stage); }
        }, token);
        _completion = "Installation complete";
        _requested = InstallKind.Modern;
        StatusText.Text = $"TeknoParrot UI {item.Version} installed.";
        Pages.ScrollToHome();
    }

    private IProgress<PackageProgress> TrackProgress()
    {
        var operation = _running;
        Progress.Value = 0;
        Progress.IsIndeterminate = false;
        return new Progress<PackageProgress>(step =>
        {
            if (_running != operation || _closeRequested || step.Total <= 0) return;
            Progress.Value = 100d * step.Completed / step.Total;
            string amount = step.Bytes
                ? $"{step.Completed / 1048576d:N1} / {step.Total / 1048576d:N1} MB"
                : $"{step.Completed:N0} / {step.Total:N0}";
            StatusText.Text = $"{step.Phase}   {amount}   ({(int)Progress.Value}%)";
        });
    }

    private Task ExtractAsync(CoreItem item, string stage, CancellationToken token)
    {
        var progress = TrackProgress();
        return Task.Run(() => _delivery.ExtractAsync(item, stage, progress, token), token);
    }

    private void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (_target == null || _recovery == null || ReviewPanel.IsVisible) return;
        _restore = _recovery;
        var point = _restore.Pending ?? _restore.Classic!;
        ReviewTitle.Text = _restore.Pending != null ? "Undo the interrupted installation" : "Restore TeknoParrot UI 1.0";
        ReviewText.Text = $"Installation   {_target.Root}\nLocal backup   {point.BackupName}\n\n" +
            "Close TeknoParrot and all games. The installer will verify the backup and save your current files before restoring the previous launcher and settings.";
        Pages.ScrollToHome();
        ConsentText.Text = "I understand the effect on my current settings.";
        ConfirmBtn.Content = "Restore backup";
        Consent.IsChecked = false;
        ReviewPanel.IsVisible = true;
        StatusText.Text = "Recovery works without an internet connection.";
        UpdateButtons();
    }

    private async void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (Consent.IsChecked != true || !ReviewPanel.IsVisible || _target == null) return;
        await RunAsync(async token =>
        {
            var target = _target!;
            _installedLauncher = null;
            Progress.IsIndeterminate = true;
            bool migrate = target.Kind == InstallKind.Classic;
            bool restoring = _restore != null;
            try
            {
                if (_restore != null)
                {
                    StatusText.Text = "Verifying the backup and restoring the installation…";
                    var expected = _restore;
                    await Task.Run(() => LauncherUpgrade.Open(target.Root, _localAppData).Restore(expected, token), token);
                    _catalog = null;
                    Modules.ItemsSource = null;
                    ReportText.Text = "";
                    _completion = "Backup restored";
                    StatusText.Text = "Backup restored. A separate copy of your later edits was saved.";
                }
                else
                {
                    var item = _catalog!.LauncherPackage;
                    target.RequireUnchanged(_stage, _localAppData);
                    if (migrate) await _delivery.CheckApprovalAsync(item, token);
                    target.RequirePackage(item);
                    StatusText.Text = "Installing and validating launcher files…";
                    var exe = UpgradeFiles.Stamp(UpgradeFiles.Under(_stage!, InstallTarget.LauncherFile));
                    await LauncherUpgrade.InstallAsync(_review!, token);
                    _completion = migrate ? "Upgrade complete" : "Repair complete";
                    _requested = InstallKind.Modern;
                    _installedLauncher = migrate ? null : exe;
                    StatusText.Text = $"TeknoParrot UI {item.Version} installed.";
                }
                if (restoring || migrate)
                {
                    try { target.SuppressReminder(restoring, _localAppData); }
                    catch (Exception) { StatusText.Text += " The 1.0 reminder preference could not be saved."; }
                }
            }
            finally { DiscardReview(); Pages.ScrollToHome(); }
        });
    }

    private void Back_Click(object? sender, RoutedEventArgs e) => CancelReview();

    private void CancelReview()
    {
        DiscardReview();
        StatusText.Text = "Cancelled. The current launcher was kept.";
        try { if (!ReviewPanel.IsVisible) Inspect(); } catch (Exception ex) { StatusText.Text = ex.Message; }
        UpdateButtons();
    }

    private void DiscardReview()
    {
        _restore = null;
        Consent.IsChecked = false;
        ReviewText.Text = "";
        _review = null;
        ReviewPanel.IsVisible = false;
        if (_stage == null) return;
        var stage = _stage;
        _stage = null;
        try { LauncherUpgrade.DiscardStage(stage); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportText.Text = "Some temporary files could not be removed from " + stage;
        }
    }

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        if (Modules.SelectedItem is CoreItem item) await AddAsync([item]);
    }

    private async void AddAll_Click(object? sender, RoutedEventArgs e) =>
        await AddAsync(_catalog!.Modules.Where(c => !ModuleLayout.Optional(c.Name)).ToList());

    private Task AddAsync(List<CoreItem> modules) => RunAsync(async token =>
    {
        var target = _target!;
        if (target.Kind != InstallKind.Modern) throw new InvalidOperationException("Install the launcher first.");
        var errors = new List<string>();
        int added = 0;
        ReportText.Text = "";
        foreach (var module in modules)
        {
            token.ThrowIfCancellationRequested();
            target.RequireUnchanged(localAppData: _localAppData);
            StatusText.Text = $"Adding {module.Name}…";
            var stage = LauncherUpgrade.CreateStage(target.Root);
            try
            {
                await ExtractAsync(module, stage, token);
                target.RequireUnchanged(localAppData: _localAppData);
                await Task.Run(() =>
                {
                    var transaction = LauncherUpgrade.Open(target.Root, _localAppData);
                    using var held = transaction.Lock();
                    transaction.CheckIdle();
                    target.RequireUnchanged(localAppData: _localAppData);
                    ModuleInstall.Add(target.Root, stage, module, token);
                }, token);
                added++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{module.Name} • {ex.Message}");
            }
            finally
            {
                LauncherUpgrade.DiscardStage(stage);
                ReportText.Text = $"Added {added} of {modules.Count}. Skipped or failed {errors.Count}.\n" + string.Join("\n", errors);
            }
        }
        StatusText.Text = errors.Count == 0 ? "Selected components installed." : "Some components were skipped. Review the report above.";
    });

    private void Launch_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_installedLauncher == null || _target?.Kind != InstallKind.Modern) return;
            _target.RequireUnchanged(localAppData: _localAppData);
            var executable = UpgradeFiles.Under(_target.Root, InstallTarget.LauncherFile);
            UpgradeFiles.Check(executable, _installedLauncher);
            Process.Start(new ProcessStartInfo(executable) { WorkingDirectory = _target.Root });
            Close();
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
}
