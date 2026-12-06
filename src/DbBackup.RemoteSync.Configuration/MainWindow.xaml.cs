// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DbBackup.RemoteSync.Configuration;

public partial class MainWindow : Window
{
    private readonly ApplicationDataPaths _paths = ApplicationDataPaths.Default;
    private readonly SettingsStore _settingsStore;
    private readonly HostTrustStore _trustStore;
    private readonly DpapiCredentialStore _credentialStore;
    private readonly ServiceControlClient _controlClient = new();
    private readonly IRemoteFileClientFactory _remoteFactory = new SftpRemoteFileClientFactory();
    private readonly DispatcherTimer _statusTimer;
    private string _culture;
    private TrustedHostKey? _pendingTrust;
    private ServiceStatus? _serviceStatus;
    private bool _initializing = true;
    private bool _busy;
    private bool _stopRequestPending;
    private bool _cleanupRunning;
    private string? _cleanupError;

    public MainWindow(string culture)
    {
        _culture = culture;
        _settingsStore = new SettingsStore(_paths);
        _trustStore = new HostTrustStore(_paths);
        _credentialStore = new DpapiCredentialStore(_paths);
        InitializeComponent();
        VersionText.Text = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? string.Empty;
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, StatusTimer_Tick, Dispatcher);
        Loaded += Window_Loaded;
        Closed += (_, _) => _statusTimer.Stop();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs eventArgs)
    {
        PopulateSettingsFields(null);
        try
        {
            var settings = await _settingsStore.LoadAsync();
            PopulateSettingsFields(settings);
            _culture = settings?.UiCulture ?? _culture;
            LanguageCombo.SelectedIndex = _culture == "ru" ? 1 : 0;
            Localization.Apply(Application.Current, _culture);
            await RefreshTrustAsync();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            _initializing = false;
        }

        await RefreshStatusAsync();
        _statusTimer.Start();
    }

    private void PopulateSettingsFields(RemoteSyncSettings? settings)
    {
        settings ??= new RemoteSyncSettings { Schedule = new() { Enabled = false } };
        HostText.Text = settings.Connection.Host;
        PortText.Text = settings.Connection.Port.ToString(CultureInfo.InvariantCulture);
        UsernameText.Text = settings.Connection.Username;
        PasswordInput.Clear();
        RemoteFolderText.Text = settings.Connection.RemoteFolder;
        LocalFolderText.Text = settings.Destination.LocalFolder;
        RecursiveCheck.IsChecked = settings.Destination.Recursive;
        DailyScheduleRadio.IsChecked = settings.Schedule.Enabled;
        ManualScheduleRadio.IsChecked = !settings.Schedule.Enabled;
        DailyTimeText.Text = settings.Schedule.DailyLocalTime;
    }

    private void Browse_Click(object sender, RoutedEventArgs eventArgs)
    {
        var dialog = new OpenFolderDialog
        {
            Title = L("LocalFolder"),
            Multiselect = false,
        };
        if (Directory.Exists(LocalFolderText.Text))
        {
            dialog.InitialDirectory = LocalFolderText.Text;
        }

        if (dialog.ShowDialog(this) == true)
        {
            LocalFolderText.Text = dialog.FolderName;
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs eventArgs) =>
        await RunUiOperationAsync(TestConnectionAsync);

    private async Task TestConnectionAsync()
    {
        var settings = BuildSettings();
        EnsureValid(settings);
        var password = await GetPasswordAsync();
        var existingTrust = await _trustStore.LoadAsync();
        TrustedHostKey? acceptedTrust = null;

        bool ValidateHostKey(PresentedHostKey presented)
        {
            if (existingTrust?.Matches(presented) == true)
            {
                return true;
            }

            var confirmed = Dispatcher.Invoke(() =>
            {
                var changed = existingTrust?.MatchesEndpoint(settings.Connection) == true;
                var message = changed
                    ? Format("ReplaceTrustPrompt", existingTrust!.Sha256Fingerprint, presented.Sha256Fingerprint)
                    : Format("TrustPrompt", presented.Algorithm, presented.Sha256Fingerprint);
                return MessageBox.Show(
                    this,
                    message,
                    ProductConstants.ProductName,
                    MessageBoxButton.YesNo,
                    changed ? MessageBoxImage.Warning : MessageBoxImage.Question) == MessageBoxResult.Yes;
            });
            if (confirmed)
            {
                acceptedTrust = new TrustedHostKey
                {
                    Host = presented.Host,
                    Port = presented.Port,
                    Algorithm = presented.Algorithm,
                    Sha256Fingerprint = presented.Sha256Fingerprint,
                };
            }

            return confirmed;
        }

        await using var remote = _remoteFactory.Create(settings, password, ValidateHostKey);
        var inventory = await remote.ListFilesAsync(CancellationToken.None);
        RemoteFileEntry? readProbeFile = null;
        if (inventory.Files.Count != 0)
        {
            readProbeFile = inventory.Files.FirstOrDefault(file => file.Length > 0)
                ?? inventory.Files[0];
            await remote.TestFileReadAsync(readProbeFile, CancellationToken.None);
        }

        if (acceptedTrust is not null)
        {
            _pendingTrust = acceptedTrust;
        }
        else
        {
            _pendingTrust = null;
        }

        await RefreshTrustAsync();
        var noFiles = inventory.Files.Count == 0;
        var message = noFiles
            ? Format(
                "ConnectionSucceededNoFiles",
                inventory.SkippedDirectories,
                inventory.SkippedSymbolicLinks,
                inventory.SkippedSpecialEntries)
            : Format(
                "ConnectionSucceeded",
                inventory.Files.Count,
                inventory.SkippedDirectories,
                inventory.SkippedSymbolicLinks,
                inventory.SkippedSpecialEntries);
        if (readProbeFile is not null)
        {
            message += Environment.NewLine + Format("ReadProbeSucceeded", readProbeFile.RelativePath);
        }

        MessageBox.Show(
            this,
            message,
            ProductConstants.ProductName,
            MessageBoxButton.OK,
            noFiles ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private async void Save_Click(object sender, RoutedEventArgs eventArgs) =>
        await RunUiOperationAsync(SaveAsync);

    private async void Clear_Click(object sender, RoutedEventArgs eventArgs) =>
        await RunUiOperationAsync(ClearConfigurationAsync);

    private async Task ClearConfigurationAsync()
    {
        var dialog = new ClearConfigurationDialog { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var response = await _controlClient.SendAsync(ControlCommand.ClearConfiguration, TimeSpan.FromSeconds(5));
        if (!response.Accepted)
        {
            var error = Application.Current.TryFindResource(response.Code) as string ?? response.Error ?? response.Code;
            throw new InvalidOperationException(Format("CommandRejected", error));
        }

        _pendingTrust = null;
        PopulateSettingsFields(null);

        var cleanupError = await ReconcileDestinationCleanupAsync();
        if (cleanupError is not null)
        {
            MessageBox.Show(this, Format("PendingAccessCleanupFailed", cleanupError),
                ProductConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        await RefreshTrustAsync();
        await RefreshStatusAsync();
    }

    private async Task SaveAsync()
    {
        var currentStatus = await TryGetStatusAsync();
        if (currentStatus is { IsRunning: true } or { RunQueued: true })
        {
            MessageBox.Show(this, L("BusySave"), ProductConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var settings = BuildSettings();
        EnsureValid(settings);
        await PersistSettingsAsync(settings, PasswordInput.Password);
        string? serviceNotificationError = null;
        try
        {
            var response = await _controlClient.SendAsync(
                ControlCommand.ReloadConfiguration,
                TimeSpan.FromSeconds(3));
            if (!response.Accepted)
            {
                serviceNotificationError = response.Error ?? response.Code;
            }
        }
        catch (Exception exception)
        {
            serviceNotificationError = exception.Message;
        }

        var cleanupError = await ReconcileDestinationCleanupAsync();
        _pendingTrust = null;
        PasswordInput.Clear();
        if (serviceNotificationError is null && cleanupError is null)
        {
            MessageBox.Show(
                this,
                L("Saved"),
                ProductConstants.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        else
        {
            var message = serviceNotificationError is null
                ? L("Saved")
                : Format("SavedServiceNotificationFailed", serviceNotificationError);
            if (cleanupError is not null)
            {
                message += Environment.NewLine + Format("PendingAccessCleanupFailed", cleanupError);
            }

            MessageBox.Show(
                this,
                message,
                ProductConstants.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        await RefreshStatusAsync();
    }

    private async Task PersistSettingsAsync(RemoteSyncSettings settings, string password)
    {
        using var writeLock = _settingsStore.TryAcquireWriteLock()
            ?? throw new InvalidOperationException(L("ConfigurationEditInProgress"));
        var trust = _pendingTrust ?? await _trustStore.LoadAsync();
        if (trust is null || !trust.MatchesEndpoint(settings.Connection))
        {
            throw new InvalidOperationException(L("TrustRequired"));
        }

        if (!_credentialStore.Exists && string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(L("PasswordRequired"));
        }

        var oldFolder = await _settingsStore.LoadDestinationPathAsync();
        var pendingCleanup = new PendingDestinationCleanupStore(_paths, _settingsStore);
        var accessManager = new ServiceDirectoryAccessManager();
        await accessManager.GrantModifyAsync(settings.Destination.LocalFolder,
            () => pendingCleanup.EnqueueAsync(settings.Destination.LocalFolder));
        if (!string.IsNullOrEmpty(password))
        {
            await _credentialStore.SaveAsync(password);
        }

        await _trustStore.SaveAsync(trust);
        if (oldFolder is not null &&
            !string.Equals(
                oldFolder,
                SettingsStore.NormalizeDestinationPath(settings.Destination.LocalFolder),
                StringComparison.OrdinalIgnoreCase))
        {
            await pendingCleanup.EnqueueAsync(oldFolder);
        }

        await _settingsStore.SaveAsync(settings);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs eventArgs) => await RefreshStatusAsync();

    private async void RunNow_Click(object sender, RoutedEventArgs eventArgs)
    {
        await RunUiOperationAsync(async () =>
        {
            var response = await _controlClient.SendAsync(ControlCommand.RunNow, TimeSpan.FromSeconds(3));
            if (!response.Accepted)
            {
                throw new InvalidOperationException(Format("CommandRejected", response.Error ?? response.Code));
            }

            MessageBox.Show(this, L("RunQueued"), ProductConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshStatusAsync();
        });
    }

    private async void Stop_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_stopRequestPending)
        {
            return;
        }

        _stopRequestPending = true;
        UpdateActionButtons();
        try
        {
            var response = await _controlClient.SendAsync(ControlCommand.CancelRun, TimeSpan.FromSeconds(3));
            if (!response.Accepted)
            {
                throw new InvalidOperationException(Format("CommandRejected", response.Error ?? response.Code));
            }

            MessageBox.Show(this, L("StopQueued"), ProductConstants.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshStatusAsync();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            _stopRequestPending = false;
            UpdateActionButtons();
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            if (!File.Exists(_paths.DiagnosticLogFile))
            {
                MessageBox.Show(
                    this,
                    L("DiagnosticLogMissing"),
                    ProductConstants.ProductName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var startInfo = new ProcessStartInfo("notepad.exe") { UseShellExecute = true };
            startInfo.ArgumentList.Add(_paths.DiagnosticLogFile);
            Process.Start(startInfo);
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (_initializing || LanguageCombo.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        _culture = string.Equals(item.Tag as string, "ru", StringComparison.Ordinal) ? "ru" : "en";
        Localization.Apply(Application.Current, _culture);
        UpdateCleanupStatus();
    }

    private async void StatusTimer_Tick(object? sender, EventArgs eventArgs) => await RefreshStatusAsync();

    private async Task<string?> ReconcileDestinationCleanupAsync()
    {
        if (_cleanupRunning)
        {
            return _cleanupError;
        }

        if (!File.Exists(_paths.PendingDestinationCleanupFile))
        {
            _cleanupError = null;
            UpdateCleanupStatus();
            return null;
        }

        _cleanupRunning = true;
        try
        {
            using var writeLock = _settingsStore.TryAcquireWriteLock();
            if (writeLock is null)
            {
                return _cleanupError;
            }

            var manager = new ServiceDirectoryAccessManager();
            var failures = await new PendingDestinationCleanupStore(_paths, _settingsStore)
                .ReconcileAsync(manager.RemoveManagedRule);
            _cleanupError = failures.Count == 0 ? null : string.Join(Environment.NewLine,
                failures.Select(failure => $"{failure.Destination}: {failure.Error}"));
        }
        catch (Exception exception)
        {
            _cleanupError = exception.Message;
        }
        finally
        {
            _cleanupRunning = false;
        }

        UpdateCleanupStatus();
        return _cleanupError;
    }

    private void UpdateCleanupStatus()
    {
        CleanupStatusText.Visibility = _cleanupError is null ? Visibility.Collapsed : Visibility.Visible;
        CleanupStatusText.Text = _cleanupError is null ? string.Empty : Format("PendingAccessCleanupFailed", _cleanupError);
    }

    private async Task RefreshTrustAsync()
    {
        var trust = _pendingTrust ?? await _trustStore.LoadAsync();
        TrustedKeyText.Text = trust is null
            ? L("NotTrusted")
            : $"{trust.Algorithm}  {trust.Sha256Fingerprint}";
    }

    private async Task<ServiceStatus?> TryGetStatusAsync()
    {
        try
        {
            var response = await _controlClient.SendAsync(ControlCommand.GetStatus, TimeSpan.FromSeconds(2));
            return response.Status;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task RefreshStatusAsync()
    {
        _ = await ReconcileDestinationCleanupAsync();
        var status = await TryGetStatusAsync();
        _serviceStatus = status;
        UpdateActionButtons();
        if (status is null)
        {
            ServiceStatusText.Text = L("ServiceUnavailable");
            DownloadProgressBar.Visibility = Visibility.Collapsed;
            return;
        }

        var lines = new List<string>
        {
            status.ConfigurationValid
                ? L("ConfigurationValid")
                : status.ConfigurationError == "MissingSettings"
                    ? L("NoConfigurationSaved")
                    : Format("ConfigurationInvalid", LocalizeCode(status.ConfigurationError ?? "Unknown")),
            status.IsRunning ? Format("Running", status.ActiveReason ?? string.Empty)
                : L(status.RunQueued ? "RunQueued" : "Idle"),
        };
        if (status.CancellationRequested)
        {
            lines.Add(L("Stopping"));
        }
        if (status.IsRunning && status.ActiveFile is not null && status.ActiveFileCount > 0)
        {
            var currentRatio = status.ActiveTotalBytes > 0
                ? Math.Clamp((double)status.ActiveBytesDownloaded / status.ActiveTotalBytes, 0, 1)
                : status.ActiveCompletedFiles >= status.ActiveFileNumber ? 1 : 0;
            var overallRatio = status.ActiveOverallTotalBytes > 0
                ? Math.Clamp(
                    (double)status.ActiveOverallBytesDownloaded / status.ActiveOverallTotalBytes,
                    0,
                    1)
                : Math.Clamp((double)status.ActiveCompletedFiles / status.ActiveFileCount, 0, 1);
            DownloadProgressBar.Value = overallRatio * 100;
            DownloadProgressBar.Visibility = Visibility.Visible;
            lines.Add(Format(
                "DownloadProgress",
                status.ActiveFileNumber,
                status.ActiveFileCount,
                status.ActiveFile,
                FormatBytes(status.ActiveBytesDownloaded),
                FormatBytes(status.ActiveTotalBytes),
                currentRatio));
            lines.Add(Format(
                "OverallProgress",
                FormatBytes(status.ActiveOverallBytesDownloaded),
                FormatBytes(status.ActiveOverallTotalBytes),
                overallRatio,
                status.ActiveCompletedFiles,
                status.ActiveFileCount));
        }
        else
        {
            DownloadProgressBar.Visibility = Visibility.Collapsed;
        }

        if (status.NextAttemptUtc is { } next)
        {
            lines.Add(Format("NextAttempt", next.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)));
        }
        else if (status.ConfigurationValid && !status.IsRunning && !status.ScheduleEnabled)
        {
            lines.Add(L("NoScheduledRuns"));
        }
        if (status.RetryNumber > 0)
        {
            lines.Add(Format("RetryNumber", status.RetryNumber));
        }

        if (status.LastRun is { } last)
        {
            lines.Add(last.Succeeded
                ? Format(
                    "LastSucceeded",
                    last.CompletedUtc.ToLocalTime().ToString("G", CultureInfo.CurrentCulture),
                    last.RemoteFiles,
                    last.Downloaded,
                    last.AlreadyPresent,
                    last.RaceSkipped,
                    last.SkippedDirectories,
                    last.SkippedSymbolicLinks,
                    last.SkippedSpecialEntries)
                : Format(
                    "LastFailed",
                    last.CompletedUtc.ToLocalTime().ToString("G", CultureInfo.CurrentCulture),
                    last.Error ?? "Unknown"));
        }

        ServiceStatusText.Text = string.Join(Environment.NewLine, lines);
    }

    private RemoteSyncSettings BuildSettings() => new()
    {
        Connection = new ConnectionSettings
        {
            Host = HostText.Text.Trim(),
            Port = int.TryParse(PortText.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0,
            Username = UsernameText.Text.Trim(),
            RemoteFolder = RemoteFolderText.Text,
        },
        Destination = new DestinationSettings
        {
            LocalFolder = LocalFolderText.Text,
            Recursive = RecursiveCheck.IsChecked == true,
        },
        Schedule = new ScheduleSettings
        {
            Enabled = DailyScheduleRadio.IsChecked == true,
            DailyLocalTime = DailyTimeText.Text.Trim(),
        },
        UiCulture = _culture,
    };

    private void EnsureValid(RemoteSyncSettings settings)
    {
        var issues = ConfigurationValidator.Validate(settings);
        if (issues.Count != 0)
        {
            throw new InvalidDataException(Format(
                "InvalidFields",
                string.Join(", ", issues.Select(issue => LocalizeCode(issue.MessageKey)))));
        }
    }

    private async Task<string> GetPasswordAsync()
    {
        if (!string.IsNullOrEmpty(PasswordInput.Password))
        {
            return PasswordInput.Password;
        }

        if (_credentialStore.Exists)
        {
            return await _credentialStore.LoadAsync();
        }

        throw new InvalidOperationException(L("PasswordRequired"));
    }

    private async Task RunUiOperationAsync(Func<Task> operation)
    {
        if (_busy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        TestButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        var idle = _serviceStatus is { IsRunning: false, RunQueued: false };
        ClearButton.IsEnabled = !_busy && idle;
        RunButton.IsEnabled = !_busy && idle && _serviceStatus?.ConfigurationValid == true;
        StopButton.IsEnabled = !_stopRequestPending && _serviceStatus is { IsRunning: true, CancellationRequested: false };
    }

    private void ShowError(Exception exception) =>
        MessageBox.Show(
            this,
            Format("OperationFailed", exception.Message),
            ProductConstants.ProductName,
            MessageBoxButton.OK,
            MessageBoxImage.Error);

    private static string L(string key) => (string)Application.Current.FindResource(key);

    private static string LocalizeCode(string code) =>
        Application.Current.TryFindResource(code) is string localized ? localized : code;

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    private static string Format(string key, params object[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, L(key), arguments);
}
