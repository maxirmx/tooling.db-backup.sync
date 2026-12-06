// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DbBackup.RemoteSync.Service;

public sealed class RemoteSyncWorker : BackgroundService, IServiceControl
{
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    // Keep revision checks, state writes, and run selection atomic with respect to control requests.
    private readonly SemaphoreSlim _evaluationCommit = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ApplicationDataPaths _paths;
    private readonly SettingsStore _settingsStore;
    private readonly HostTrustStore _trustStore;
    private readonly SchedulerStateStore _stateStore;
    private readonly DpapiCredentialStore _credentialStore;
    private readonly SynchronizationEngine _engine;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RemoteSyncWorker> _logger;
    private ServiceStatus _status = new() { ConfigurationError = "MissingSettings" };
    private bool _manualPending;
    private bool _firstScheduleEvaluation = true;
    private long _configurationRevision;
    private TaskCompletionSource<ControlResponse>? _clearRequest;
    private CancellationTokenSource? _activeRunCancellation;

    public RemoteSyncWorker(
        ApplicationDataPaths paths,
        SettingsStore settingsStore,
        HostTrustStore trustStore,
        SchedulerStateStore stateStore,
        DpapiCredentialStore credentialStore,
        SynchronizationEngine engine,
        TimeProvider timeProvider,
        ILogger<RemoteSyncWorker> logger)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _trustStore = trustStore;
        _stateStore = stateStore;
        _credentialStore = credentialStore;
        _engine = engine;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public ControlResponse GetStatus()
    {
        lock (_gate)
        {
            return Accepted("Status", _status with { RunQueued = _manualPending });
        }
    }

    public ControlResponse RequestReload() => SerializeRequest(() =>
    {
        lock (_gate)
        {
            if (_status.IsRunning)
            {
                return Rejected("Busy", "Configuration cannot be reloaded while synchronization is active.");
            }

            _configurationRevision++;
        }

        Wake();
        return Accepted("ReloadQueued");
    });

    public ControlResponse RequestReloadAndRunNow() => SerializeRequest(() =>
    {
        lock (_gate)
        {
            if (_clearRequest is not null)
            {
                return Rejected("Busy", "Configuration is being cleared.");
            }

            if (_status.IsRunning || _manualPending)
            {
                return Rejected("AlreadyRunning", "A synchronization is already active or queued.");
            }

            _manualPending = true;
            _configurationRevision++;
        }

        Wake();
        return Accepted("ReloadAndRunQueued");
    });

    public ControlResponse RequestRunNow() => SerializeRequest(() =>
    {
        lock (_gate)
        {
            if (_clearRequest is not null)
            {
                return Rejected("Busy", "Configuration is being cleared.");
            }

            if (_status.IsRunning || _manualPending)
            {
                return Rejected("AlreadyRunning", "A synchronization is already active or queued.");
            }

            if (!_status.ConfigurationValid)
            {
                return Rejected("NotConfigured", _status.ConfigurationError ?? "The configuration is invalid.");
            }

            _manualPending = true;
            _configurationRevision++;
        }

        Wake();
        return Accepted("RunQueued");
    });

    public ControlResponse RequestCancel()
    {
        lock (_gate)
        {
            if (!_status.IsRunning || _activeRunCancellation is null)
            {
                return Rejected("NotRunning", "No synchronization is currently active.");
            }

            if (_status.CancellationRequested)
            {
                return Accepted("CancellationAlreadyRequested", _status);
            }

            _status = _status with { CancellationRequested = true };
            _activeRunCancellation.Cancel();
            return Accepted("CancellationRequested", _status);
        }
    }

    public Task<ControlResponse> RequestClearConfigurationAsync(CancellationToken cancellationToken) => SerializeRequest(() =>
    {
        Task<ControlResponse> response;
        lock (_gate)
        {
            if (_status.IsRunning || _manualPending)
            {
                return Task.FromResult(Rejected("Busy", "Configuration cannot be cleared while synchronization is active or queued."));
            }

            _clearRequest ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            response = _clearRequest.Task;
        }

        Wake();
        return response.WaitAsync(cancellationToken);
    });

    private T SerializeRequest<T>(Func<T> request)
    {
        _evaluationCommit.Wait();
        try
        {
            return request();
        }
        finally
        {
            _evaluationCommit.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(_paths.RootDirectory);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = IdlePollInterval;
            long configurationRevision;
            lock (_gate)
            {
                configurationRevision = _configurationRevision;
            }

            try
            {
                if (await ClearConfigurationIfRequestedAsync(stoppingToken).ConfigureAwait(false))
                {
                    continue;
                }

                var context = await LoadConfigurationAsync(stoppingToken).ConfigureAwait(false);
                if (context is null)
                {
                    DropPendingRun(configurationRevision);
                    await WaitAsync(delay, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var state = await _stateStore.LoadAsync(stoppingToken).ConfigureAwait(false);
                var now = _timeProvider.GetUtcNow();
                var decision = context.DailyTime is { } dailyTime
                    ? SchedulePlanner.Evaluate(state, now, dailyTime, TimeZoneInfo.Local, _firstScheduleEvaluation)
                    : null;
                var updatedState = decision?.State ?? new SchedulerState { LastRun = state.LastRun };
                string? runReason = null;
                var isScheduled = false;
                CancellationTokenSource? runCancellation = null;
                await _evaluationCommit.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    lock (_gate)
                    {
                        if (_clearRequest is not null || configurationRevision != _configurationRevision)
                        {
                            continue;
                        }
                    }

                    if (updatedState != state)
                    {
                        await _stateStore.SaveAsync(updatedState, stoppingToken).ConfigureAwait(false);
                    }

                    lock (_gate)
                    {
                        _firstScheduleEvaluation = context.DailyTime is null;
                        _status = _status with
                        {
                            ConfigurationValid = true,
                            ConfigurationError = null,
                            ScheduleEnabled = context.Settings.Schedule.Enabled,
                            NextAttemptUtc = decision?.NextWakeUtc,
                            RetryNumber = updatedState.ScheduledStatus == ScheduledSlotStatus.Pending
                                ? updatedState.AttemptsCompleted
                                : 0,
                            LastRun = updatedState.LastRun,
                        };
                        if (_manualPending)
                        {
                            _manualPending = false;
                            runReason = "manual";
                        }
                        else if (decision?.Action == ScheduledAction.RunNow)
                        {
                            runReason = "scheduled";
                            isScheduled = true;
                        }

                        if (runReason is not null)
                        {
                            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                            _activeRunCancellation = runCancellation;
                            _status = _status with
                            {
                                IsRunning = true,
                                CancellationRequested = false,
                                ActiveReason = runReason,
                                ActiveFile = null,
                                ActiveBytesDownloaded = 0,
                                ActiveTotalBytes = 0,
                                ActiveFileNumber = 0,
                                ActiveFileCount = 0,
                                ActiveCompletedFiles = 0,
                                ActiveOverallBytesDownloaded = 0,
                                ActiveOverallTotalBytes = 0,
                                ActiveProgressUtc = null,
                                NextAttemptUtc = null,
                            };
                        }
                    }
                }
                finally
                {
                    _evaluationCommit.Release();
                }

                if (runReason is not null)
                {
                    try
                    {
                        await ExecuteRunAsync(
                            context,
                            updatedState,
                            runReason,
                            isScheduled,
                            runCancellation!.Token,
                            stoppingToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _activeRunCancellation = null;
                            _status = _status with
                            {
                                IsRunning = false,
                                CancellationRequested = false,
                                ActiveReason = null,
                                ActiveFile = null,
                                ActiveBytesDownloaded = 0,
                                ActiveTotalBytes = 0,
                                ActiveFileNumber = 0,
                                ActiveFileCount = 0,
                                ActiveCompletedFiles = 0,
                                ActiveOverallBytesDownloaded = 0,
                                ActiveOverallTotalBytes = 0,
                                ActiveProgressUtc = null,
                            };
                        }

                        runCancellation!.Dispose();
                    }
                    continue;
                }

                if (decision is not null)
                {
                    delay = ClampDelay(decision.NextWakeUtc - now);
                }

            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SetConfigurationError(Sanitize(exception.Message, null));
                DropPendingRun(configurationRevision);
                _logger.LogError(exception, "The service loop failed.");
            }

            await WaitAsync(delay, stoppingToken).ConfigureAwait(false);
        }
    }

    private void DropPendingRun(long configurationRevision)
    {
        lock (_gate)
        {
            if (configurationRevision == _configurationRevision)
            {
                _manualPending = false;
            }
        }
    }

    private async Task<bool> ClearConfigurationIfRequestedAsync(CancellationToken stoppingToken)
    {
        TaskCompletionSource<ControlResponse>? request;
        lock (_gate)
        {
            request = _clearRequest;
        }

        if (request is null)
        {
            return false;
        }

        ControlResponse response;
        try
        {
            response = await ClearConfigurationAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Could not clear the configuration.");
            response = Rejected("ClearConfigurationFailed", exception.Message);
        }

        lock (_gate)
        {
            _clearRequest = null;
        }

        request.SetResult(response);
        return true;
    }

    private async Task<ControlResponse> ClearConfigurationAsync(CancellationToken stoppingToken)
    {
        using var writeLock = _settingsStore.TryAcquireWriteLock();
        if (writeLock is null)
        {
            return Rejected("ConfigurationEditInProgress", "Another window is changing the configuration.");
        }

        string? destination = null;
        try
        {
            var settings = await _settingsStore.LoadAsync(stoppingToken).ConfigureAwait(false);
            destination = settings?.Destination?.LocalFolder;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(exception, "Could not read the previous destination while clearing configuration.");
        }

        await new PendingDestinationCleanupStore(_paths, _settingsStore)
            .EnqueueAsync(destination, stoppingToken).ConfigureAwait(false);

        // Remove the credential first to prevent runs after a partial clear.
        // Keep the settings until last so a retry can recover the destination.
        _credentialStore.Delete();
        _trustStore.Delete();
        _stateStore.Delete();
        _settingsStore.Delete();
        _firstScheduleEvaluation = true;
        lock (_gate)
        {
            _status = new() { ConfigurationError = "MissingSettings" };
            return Accepted("ConfigurationCleared", _status) with { ClearedDestination = destination };
        }
    }

    private async Task<ConfigurationContext?> LoadConfigurationAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (settings is null)
            {
                SetConfigurationError("MissingSettings");
                return null;
            }

            var issues = ConfigurationValidator.Validate(settings);
            if (issues.Count != 0)
            {
                SetConfigurationError(string.Join(", ", issues.Select(issue => issue.MessageKey)), settings.UiCulture);
                return null;
            }

            if (!_credentialStore.Exists)
            {
                SetConfigurationError("MissingCredential", settings.UiCulture);
                return null;
            }

            var trust = await _trustStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (trust is null || !trust.MatchesEndpoint(settings.Connection))
            {
                SetConfigurationError("MissingOrMismatchedHostTrust", settings.UiCulture);
                return null;
            }

            return new(settings, trust, settings.Schedule.Enabled ? settings.Schedule.GetTime() : null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetConfigurationError(Sanitize(exception.Message, null));
            return null;
        }
    }

    private async Task ExecuteRunAsync(
        ConfigurationContext context,
        SchedulerState state,
        string reason,
        bool isScheduled,
        CancellationToken cancellationToken,
        CancellationToken stoppingToken)
    {
        var started = _timeProvider.GetUtcNow();
        _logger.LogInformation(
            1000,
            MessageCatalog.Get(
                context.Settings.UiCulture,
                "RunStarted",
                MessageCatalog.DescribeReason(context.Settings.UiCulture, reason)));
        string? password = null;

        try
        {
            password = await _credentialStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var result = await _engine.SynchronizeAsync(
                context.Settings,
                password,
                context.Trust,
                cancellationToken,
                progress => UpdateStatus(current => current with
                {
                    ActiveFile = progress.RemoteFile,
                    ActiveBytesDownloaded = progress.DownloadedBytes,
                    ActiveTotalBytes = progress.TotalBytes,
                    ActiveFileNumber = progress.FileNumber,
                    ActiveFileCount = progress.FileCount,
                    ActiveCompletedFiles = progress.CompletedFiles,
                    ActiveOverallBytesDownloaded = progress.OverallDownloadedBytes,
                    ActiveOverallTotalBytes = progress.OverallTotalBytes,
                    ActiveProgressUtc = _timeProvider.GetUtcNow(),
                })).ConfigureAwait(false);
            var completed = _timeProvider.GetUtcNow();
            var updated = context.DailyTime is { } dailyTime
                ? SchedulePlanner.RecordSuccessfulRun(state, started, dailyTime, TimeZoneInfo.Local, isScheduled)
                : state;
            var lastRun = new LastRunState
            {
                Reason = reason,
                StartedUtc = started,
                CompletedUtc = completed,
                Succeeded = true,
                RemoteFiles = result.RemoteFiles,
                AlreadyPresent = result.AlreadyPresent,
                Downloaded = result.Downloaded,
                RaceSkipped = result.RaceSkipped,
                SkippedDirectories = result.SkippedDirectories,
                SkippedSymbolicLinks = result.SkippedSymbolicLinks,
                SkippedSpecialEntries = result.SkippedSpecialEntries,
            };
            updated = updated with { LastRun = lastRun };
            await _stateStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            UpdateStatus(current => current with
            {
                LastRun = lastRun,
                RetryNumber = 0,
            });
            _logger.LogInformation(
                1001,
                MessageCatalog.Get(
                    context.Settings.UiCulture,
                    "RunCompleted",
                    result.RemoteFiles,
                    result.Downloaded,
                    result.AlreadyPresent,
                    result.RaceSkipped,
                    result.SkippedDirectories,
                    result.SkippedSymbolicLinks,
                    result.SkippedSpecialEntries));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var updated = context.DailyTime is { } dailyTime
                ? SchedulePlanner.RecordCanceledRun(state, started, dailyTime, TimeZoneInfo.Local, isScheduled)
                : state;
            await _stateStore.SaveAsync(updated, stoppingToken).ConfigureAwait(false);
            UpdateStatus(current => current with
            {
                NextAttemptUtc = updated.NextAttemptUtc,
                RetryNumber = 0,
            });
            _logger.LogInformation(1003, MessageCatalog.Get(context.Settings.UiCulture, "RunCanceled"));
        }
        catch (Exception exception)
        {
            var completed = _timeProvider.GetUtcNow();
            var error = Sanitize(exception.Message, password);
            var lastRun = new LastRunState
            {
                Reason = reason,
                StartedUtc = started,
                CompletedUtc = completed,
                Succeeded = false,
                Error = error,
            };
            var updated = isScheduled
                ? SchedulePlanner.RecordScheduledFailure(state, completed)
                : state;
            updated = updated with { LastRun = lastRun };
            await _stateStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            UpdateStatus(current => current with
            {
                LastRun = lastRun,
                NextAttemptUtc = updated.NextAttemptUtc,
                RetryNumber = updated.AttemptsCompleted,
            });
            _logger.LogError(1002, MessageCatalog.Get(context.Settings.UiCulture, "RunFailed", error));
        }
    }

    private void SetConfigurationError(string error, string culture = "en")
    {
        bool changed;
        lock (_gate)
        {
            changed = _status.ConfigurationValid ||
                !string.Equals(_status.ConfigurationError, error, StringComparison.Ordinal);
            _status = _status with
            {
                ConfigurationValid = false,
                ConfigurationError = error,
                NextAttemptUtc = null,
            };
        }

        if (changed)
        {
            _logger.LogWarning(
                1100,
                MessageCatalog.Get(
                    culture,
                    "ConfigurationInvalid",
                    MessageCatalog.DescribeError(culture, error)));
        }
    }

    private void UpdateStatus(Func<ServiceStatus, ServiceStatus> update)
    {
        lock (_gate)
        {
            _status = update(_status);
        }
    }

    private void Wake()
    {
        try
        {
            _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await _wakeSignal.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static TimeSpan ClampDelay(TimeSpan delay) =>
        delay <= TimeSpan.Zero
            ? TimeSpan.Zero
            : delay < IdlePollInterval ? delay : IdlePollInterval;

    private static string Sanitize(string text, string? password)
    {
        var sanitized = string.IsNullOrEmpty(password)
            ? text
            : text.Replace(password, "***", StringComparison.Ordinal);
        return sanitized.Length <= 2000 ? sanitized : sanitized[..2000];
    }

    private static ControlResponse Accepted(string code, ServiceStatus? status = null) =>
        new(ProductConstants.ControlProtocolVersion, true, code, status);

    private static ControlResponse Rejected(string code, string error) =>
        new(ProductConstants.ControlProtocolVersion, false, code, Error: error);

    private sealed record ConfigurationContext(RemoteSyncSettings Settings, TrustedHostKey Trust, TimeOnly? DailyTime);
}
