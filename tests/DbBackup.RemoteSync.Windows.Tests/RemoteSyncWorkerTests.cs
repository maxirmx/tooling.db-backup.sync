// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.Security.AccessControl;
using System.Security.Principal;
using DbBackup.RemoteSync.Service;
using Microsoft.Extensions.Logging.Abstractions;

namespace DbBackup.RemoteSync.Windows.Tests;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class RemoteSyncWorkerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "remote-sync-worker-tests",
        Guid.NewGuid().ToString("N"));

    public RemoteSyncWorkerTests() => Directory.CreateDirectory(_root);

    [Test]
    public async Task StartupAfterDailyTimeDoesNotBeginSynchronization()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var remote = new FakeRemoteClient();
        await settingsStore.SaveAsync(CreateSettings());
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var worker = CreateWorker(
            paths,
            settingsStore,
            trustStore,
            stateStore,
            credentialStore,
            remote);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.NextAttemptUtc is not null);

            var status = worker.GetStatus().Status;
            Assert.That(status, Is.Not.Null);
            Assert.That(status.IsRunning, Is.False);
            Assert.That(status.LastRun, Is.Null);
            Assert.That(remote.DownloadCalls, Is.EqualTo(0));
            var state = await stateStore.LoadAsync();
            Assert.That(state.ScheduledStatus, Is.EqualTo(ScheduledSlotStatus.Skipped));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Test]
    public async Task ExplicitReloadAndRunAcceptsFirstConfigurationAndDoesNotDuplicateDueSlot()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var remote = new FakeRemoteClient();
        var worker = CreateWorker(
            paths,
            settingsStore,
            trustStore,
            stateStore,
            credentialStore,
            remote);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await settingsStore.SaveAsync(CreateSettings());
            await trustStore.SaveAsync(CreateTrust());
            await credentialStore.SaveAsync("secret");

            var response = worker.RequestReloadAndRunNow();

            Assert.That(response.Accepted, Is.True);
            Assert.That(response.Code, Is.EqualTo("ReloadAndRunQueued"));
            await WaitUntilAsync(() =>
            {
                var status = worker.GetStatus().Status;
                return status?.LastRun?.Succeeded == true && status.NextAttemptUtc is not null;
            });

            var finalStatus = worker.GetStatus().Status;
            Assert.That(finalStatus, Is.Not.Null);
            Assert.That(finalStatus.LastRun?.Reason, Is.EqualTo("manual"));
            Assert.That(finalStatus.LastRun?.RemoteFiles, Is.EqualTo(1));
            Assert.That(finalStatus.LastRun?.Downloaded, Is.EqualTo(1));
            Assert.That(remote.DownloadCalls, Is.EqualTo(1));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Test]
    public async Task ReloadAndRunIsRejectedWhileSynchronizationIsActive()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new FakeRemoteClient(releaseDownload.Task);
        await settingsStore.SaveAsync(CreateSettings());
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var worker = CreateWorker(
            paths,
            settingsStore,
            trustStore,
            stateStore,
            credentialStore,
            remote);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.ConfigurationValid == true);
            var runResponse = worker.RequestRunNow();
            Assert.That(runResponse.Accepted, Is.True);
            await WaitUntilAsync(() => worker.GetStatus().Status?.IsRunning == true);

            var response = worker.RequestReloadAndRunNow();

            Assert.That(response.Accepted, Is.False);
            Assert.That(response.Code, Is.EqualTo("AlreadyRunning"));
            var clearResponse = await worker.RequestClearConfigurationAsync(CancellationToken.None);
            Assert.That(clearResponse.Accepted, Is.False);
            Assert.That(clearResponse.Code, Is.EqualTo("Busy"));
            await WaitUntilAsync(() => worker.GetStatus().Status?.ActiveFile == "database.sql");
            var activeStatus = worker.GetStatus().Status;
            Assert.That(activeStatus, Is.Not.Null);
            Assert.That(activeStatus.ActiveBytesDownloaded, Is.EqualTo(0));
            Assert.That(activeStatus.ActiveTotalBytes, Is.EqualTo(4));
            Assert.That(activeStatus.ActiveFileNumber, Is.EqualTo(1));
            Assert.That(activeStatus.ActiveFileCount, Is.EqualTo(1));
            Assert.That(activeStatus.ActiveCompletedFiles, Is.EqualTo(0));
            Assert.That(activeStatus.ActiveOverallBytesDownloaded, Is.EqualTo(0));
            Assert.That(activeStatus.ActiveOverallTotalBytes, Is.EqualTo(4));
            releaseDownload.SetResult();
            await WaitUntilAsync(() => worker.GetStatus().Status?.LastRun?.Succeeded == true);
            Assert.That(worker.GetStatus().Status?.ActiveFile, Is.Null);
            Assert.That(remote.DownloadCalls, Is.EqualTo(1));
        }
        finally
        {
            releaseDownload.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    [Test]
    public async Task ClearRejectsInvalidJournalAndCanRetry()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var settings = CreateSettings() with { Schedule = new() { Enabled = false } };
        await settingsStore.SaveAsync(settings);
        using var worker = CreateWorker(
            paths, settingsStore, new HostTrustStore(paths), new SchedulerStateStore(paths),
            CreateCredentialStore(paths), new FakeRemoteClient());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await File.WriteAllTextAsync(paths.PendingDestinationCleanupFile, "[\"relative\"]");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var rejected = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(rejected.Code, Is.EqualTo("ClearConfigurationFailed"));
            Assert.That(File.Exists(paths.SettingsFile), Is.True);

            File.Delete(paths.PendingDestinationCleanupFile);

            var retry = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(retry.Accepted, Is.True, retry.Error);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TestCase("{")]
    [TestCase("{\"schemaVersion\":999}")]
    public async Task ClearPreservesSettingsWhenItCannotDetermineTheDestination(string invalidSettings)
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        await File.WriteAllTextAsync(paths.SettingsFile, invalidSettings);
        var credentials = CreateCredentialStore(paths);
        await credentials.SaveAsync("secret");
        using var worker = CreateWorker(
            paths, settingsStore, new HostTrustStore(paths), new SchedulerStateStore(paths),
            credentials, new FakeRemoteClient());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(response.Code, Is.EqualTo("ClearConfigurationFailed"), response.Error);
            Assert.That(await File.ReadAllTextAsync(paths.SettingsFile), Is.EqualTo(invalidSettings));
            Assert.That(credentials.Exists, Is.True);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task ClearRecoversTheDestinationFromAnUnsupportedSettingsSchema()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var settings = CreateSettings() with { SchemaVersion = 999 };
        await AtomicFile.WriteJsonAsync(paths.SettingsFile, settings);
        using var worker = CreateWorker(
            paths, settingsStore, new HostTrustStore(paths), new SchedulerStateStore(paths),
            CreateCredentialStore(paths), new FakeRemoteClient());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await worker.RequestClearConfigurationAsync(timeout.Token);

            Assert.That(response.Accepted, Is.True, response.Error);
            Assert.That(response.ClearedDestination, Is.EqualTo(settings.Destination.LocalFolder));
            var pending = await AtomicFile.ReadJsonAsync<List<string>>(paths.PendingDestinationCleanupFile);
            Assert.That(pending, Is.EqualTo(new[] { settings.Destination.LocalFolder }));
            Assert.That(File.Exists(paths.SettingsFile), Is.False);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ManualOnlyIgnoresPendingScheduleAndRunsOnRequest(bool succeeds)
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var remote = new FakeRemoteClient(succeeds ? null : Task.FromException(new IOException("Download failed.")));
        await settingsStore.SaveAsync(CreateSettings() with
        {
            Schedule = new() { Enabled = false, DailyLocalTime = "" },
        });
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        await stateStore.SaveAsync(new SchedulerState
        {
            ScheduledDate = DateOnly.FromDateTime(CreateDueTime().LocalDateTime),
            ScheduledStatus = ScheduledSlotStatus.Pending,
            AttemptsCompleted = 1,
            NextAttemptUtc = CreateDueTime().AddMinutes(-1),
        });
        using var worker = CreateWorker(paths, settingsStore, trustStore, stateStore, credentialStore, remote);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.ConfigurationValid == true);
            Assert.That(worker.GetStatus().Status?.ScheduleEnabled, Is.False);
            Assert.That(worker.GetStatus().Status?.NextAttemptUtc, Is.Null);
            Assert.That(remote.DownloadCalls, Is.Zero);

            Assert.That(worker.RequestRunNow().Accepted, Is.True);
            await WaitUntilAsync(() => worker.GetStatus().Status is { LastRun: not null, IsRunning: false });

            var state = await stateStore.LoadAsync();
            Assert.That(state.LastRun?.Reason, Is.EqualTo("manual"));
            Assert.That(state.LastRun?.Succeeded, Is.EqualTo(succeeds));
            Assert.That(state.ScheduledStatus, Is.EqualTo(ScheduledSlotStatus.None));
            Assert.That(state.NextAttemptUtc, Is.Null);
            Assert.That(worker.GetStatus().Status?.NextAttemptUtc, Is.Null);
            Assert.That(worker.GetStatus().Status?.RetryNumber, Is.Zero);
            Assert.That(remote.DownloadCalls, Is.EqualTo(1));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task ClearRemovesSavedConfigurationStateAndServiceAccessButKeepsDownloadsAndLogs()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var settings = CreateSettings();
        var destination = Directory.CreateDirectory(settings.Destination.LocalFolder);
        var originalAcl = destination.GetAccessControl(AccessControlSections.Access);
        var serviceSid = new SecurityIdentifier("S-1-5-80-348240635-1742019744-2267961197-2923289595-107149355");
        var accessManager = new ServiceDirectoryAccessManager(serviceSid);
        accessManager.GrantModify(destination.FullName);
        var explicitRules = destination.GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>();
        Assert.That(explicitRules.Any(rule =>
            rule.IdentityReference.Equals(serviceSid) &&
            rule.AccessControlType == AccessControlType.Allow &&
            rule.FileSystemRights.HasFlag(FileSystemRights.Modify)), Is.True);

        await settingsStore.SaveAsync(settings);
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        await File.WriteAllTextAsync(paths.DiagnosticLogFile, "diagnostics");
        using var worker = CreateWorker(
            paths, settingsStore, trustStore, stateStore, credentialStore, new FakeRemoteClient());

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.NextAttemptUtc is not null);
            Assert.That(worker.RequestRunNow().Accepted, Is.True);
            await WaitUntilAsync(() => worker.GetStatus().Status is { LastRun.Succeeded: true, IsRunning: false });

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using (var writeLock = settingsStore.TryAcquireWriteLock())
            {
                Assert.That(writeLock, Is.Not.Null);
                var blocked = await worker.RequestClearConfigurationAsync(timeout.Token);
                Assert.That(blocked.Code, Is.EqualTo("ConfigurationEditInProgress"), blocked.Error);
                Assert.That(File.Exists(paths.SettingsFile), Is.True);
                Assert.That(File.Exists(paths.CredentialFile), Is.True);
            }

            var response = await worker.RequestClearConfigurationAsync(timeout.Token);

            Assert.That(response.Accepted, Is.True, response.Error);
            Assert.That(response.ClearedDestination, Is.EqualTo(settings.Destination.LocalFolder));
            Assert.That(response.Status?.ConfigurationError, Is.EqualTo("MissingSettings"));
            Assert.That(response.Status?.LastRun, Is.Null);
            Assert.That(response.Status?.NextAttemptUtc, Is.Null);
            Assert.That(worker.RequestRunNow().Accepted, Is.False);
            Assert.That(File.Exists(paths.SettingsFile), Is.False);
            Assert.That(File.Exists(paths.TrustFile), Is.False);
            Assert.That(File.Exists(paths.CredentialFile), Is.False);
            Assert.That(File.Exists(paths.StateFile), Is.False);
            await accessManager.RemoveClearedDestinationRuleAsync(settingsStore, response.ClearedDestination!, timeout.Token);
            var clearedAcl = destination.GetAccessControl(AccessControlSections.Access);
            Assert.That(clearedAcl.AreAccessRulesProtected, Is.EqualTo(originalAcl.AreAccessRulesProtected));
            Assert.That(GetDaclBytes(clearedAcl), Is.EqualTo(GetDaclBytes(originalAcl)));
            var clearedRules = clearedAcl
                .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>();
            Assert.That(clearedRules.Any(rule =>
                rule.IdentityReference.Equals(serviceSid) &&
                rule.AccessControlType == AccessControlType.Allow &&
                rule.FileSystemRights.HasFlag(FileSystemRights.Modify)), Is.False);
            Assert.That(File.Exists(Path.Combine(settings.Destination.LocalFolder, "database.sql")), Is.True);
            Assert.That(File.Exists(paths.DiagnosticLogFile), Is.True);
            var repeated = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(repeated.Accepted, Is.True, repeated.Error);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ClearWaitsForQueuedRunAndCanRetryAfterAPreparationFailure(bool corruptState)
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        if (corruptState)
        {
            await settingsStore.SaveAsync(CreateSettings());
            await trustStore.SaveAsync(CreateTrust());
            await credentialStore.SaveAsync("secret");
            await File.WriteAllTextAsync(paths.StateFile, "{");
        }

        using var worker = CreateWorker(
            paths, settingsStore, trustStore, stateStore, credentialStore, new FakeRemoteClient());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.That(worker.RequestReloadAndRunNow().Accepted, Is.True);
        Assert.That(worker.GetStatus().Status?.RunQueued, Is.True);
        var busyResponse = await worker.RequestClearConfigurationAsync(timeout.Token);
        Assert.That(busyResponse.Code, Is.EqualTo("Busy"));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.RunQueued == false);
            var response = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(response.Accepted, Is.True, response.Error);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task ClearRemainsAvailableAfterStateWriteFailureDuringRun()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        await settingsStore.SaveAsync(CreateSettings());
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = CreateWorker(
            paths, settingsStore, trustStore, stateStore, credentialStore, new FakeRemoteClient(resume.Task));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.NextAttemptUtc is not null);
            Assert.That(worker.RequestRunNow().Accepted, Is.True);
            await WaitUntilAsync(() => worker.GetStatus().Status?.ActiveFile == "database.sql");
            using (File.Open(paths.StateFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                resume.SetResult();
                await WaitUntilAsync(() => worker.GetStatus().Status is { IsRunning: false, ConfigurationValid: false });
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await worker.RequestClearConfigurationAsync(timeout.Token);
            Assert.That(response.Accepted, Is.True, response.Error);
        }
        finally
        {
            resume.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task ReloadIntoManualOnlyPreventsAnInProgressDailyEvaluationFromStarting()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var remote = new FakeRemoteClient();
        var settings = CreateSettings();
        await settingsStore.SaveAsync(settings);
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var evaluatingDaily = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advance = 0;
        var clock = new CallbackTimeProvider(() =>
        {
            var step = Volatile.Read(ref advance);
            if (step == 0)
            {
                return CreateDueTime().AddHours(-11);
            }

            if (Interlocked.Exchange(ref advance, 2) == 1)
            {
                evaluatingDaily.SetResult();
                resume.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }

            return CreateDueTime();
        });
        using var worker = CreateWorker(paths, settingsStore, trustStore, stateStore, credentialStore, remote, clock);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.NextAttemptUtc is not null);
            Volatile.Write(ref advance, 1);
            Assert.That(worker.RequestReload().Accepted, Is.True);
            await evaluatingDaily.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await settingsStore.SaveAsync(settings with { Schedule = settings.Schedule with { Enabled = false } });
            Assert.That(worker.RequestReload().Accepted, Is.True);
            resume.SetResult();
            await WaitUntilAsync(() => worker.GetStatus().Status is { ConfigurationValid: true, ScheduleEnabled: false });

            Assert.That(worker.GetStatus().Status?.NextAttemptUtc, Is.Null);
            Assert.That(remote.DownloadCalls, Is.Zero);
        }
        finally
        {
            resume.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public async Task SupersededEvaluationDoesNotPersistSchedulerState(bool initiallyScheduled, bool runAfterReload)
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var settings = CreateSettings() with
        {
            Schedule = new() { Enabled = initiallyScheduled, DailyLocalTime = "02:00" },
        };
        await settingsStore.SaveAsync(settings);
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var staleEvaluation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshEvaluation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = 0;
        var clock = new CallbackTimeProvider(() =>
        {
            if (Interlocked.CompareExchange(ref step, 2, 1) == 1)
            {
                staleEvaluation.TrySetResult();
                resumeStale.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                return CreateDueTime();
            }

            if (Interlocked.CompareExchange(ref step, 3, 2) == 2)
            {
                freshEvaluation.TrySetResult();
                resumeFresh.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                return CreateDueTime();
            }

            return CreateDueTime().AddHours(-11);
        });
        using var worker = CreateWorker(
            paths, settingsStore, trustStore, stateStore, credentialStore, new FakeRemoteClient(), clock);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.ConfigurationValid == true);
            var originalState = new SchedulerState
            {
                ScheduledDate = DateOnly.FromDateTime(CreateDueTime().LocalDateTime).AddDays(-1),
                ScheduledStatus = ScheduledSlotStatus.Pending,
                AttemptsCompleted = 1,
                NextAttemptUtc = CreateDueTime().AddDays(-1),
            };
            await stateStore.SaveAsync(originalState);
            Volatile.Write(ref step, 1);
            Assert.That(worker.RequestReload().Accepted, Is.True);
            await staleEvaluation.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await settingsStore.SaveAsync(settings with
            {
                Schedule = settings.Schedule with { Enabled = !initiallyScheduled },
            });
            var response = runAfterReload ? worker.RequestReloadAndRunNow() : worker.RequestReload();
            Assert.That(response.Accepted, Is.True);
            resumeStale.SetResult();
            await freshEvaluation.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(await stateStore.LoadAsync(), Is.EqualTo(originalState));
        }
        finally
        {
            resumeStale.TrySetResult();
            resumeFresh.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task CancelStopsActiveSynchronizationAndRemovesPartialFile()
    {
        var paths = new ApplicationDataPaths(_root);
        var settingsStore = new SettingsStore(paths);
        var trustStore = new HostTrustStore(paths);
        var stateStore = new SchedulerStateStore(paths);
        var credentialStore = CreateCredentialStore(paths);
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new FakeRemoteClient(releaseDownload.Task);
        await settingsStore.SaveAsync(CreateSettings());
        await trustStore.SaveAsync(CreateTrust());
        await credentialStore.SaveAsync("secret");
        var worker = CreateWorker(
            paths,
            settingsStore,
            trustStore,
            stateStore,
            credentialStore,
            remote);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => worker.GetStatus().Status?.ConfigurationValid == true);
            Assert.That(worker.RequestRunNow().Accepted, Is.True);
            await WaitUntilAsync(() => worker.GetStatus().Status?.ActiveFile == "database.sql");

            var response = worker.RequestCancel();

            Assert.That(response.Accepted, Is.True);
            Assert.That(response.Code, Is.EqualTo("CancellationRequested"));
            await WaitUntilAsync(() => worker.GetStatus().Status?.IsRunning == false);
            Assert.That(remote.DownloadCalls, Is.EqualTo(1));
            Assert.That(worker.RequestCancel().Accepted, Is.False);
            var destination = CreateSettings().Destination.LocalFolder;
            Assert.That(Directory.EnumerateFiles(destination, ".db-backup-download-*.partial"), Is.Empty);
            var state = await stateStore.LoadAsync();
            Assert.That(state.ScheduledStatus, Is.EqualTo(ScheduledSlotStatus.Skipped));
        }
        finally
        {
            releaseDownload.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static byte[] GetDaclBytes(DirectorySecurity security)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var dacl = descriptor.DiscretionaryAcl
            ?? throw new InvalidOperationException("The destination has no discretionary ACL.");
        var bytes = new byte[dacl.BinaryLength];
        dacl.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static RemoteSyncWorker CreateWorker(
        ApplicationDataPaths paths,
        SettingsStore settingsStore,
        HostTrustStore trustStore,
        SchedulerStateStore stateStore,
        DpapiCredentialStore credentialStore,
        FakeRemoteClient remote,
        TimeProvider? timeProvider = null)
    {
        var engine = new SynchronizationEngine(
            new FakeRemoteFactory(remote),
            NullLogger<SynchronizationEngine>.Instance);
        return new RemoteSyncWorker(
            paths,
            settingsStore,
            trustStore,
            stateStore,
            credentialStore,
            engine,
            timeProvider ?? new FixedTimeProvider(CreateDueTime()),
            NullLogger<RemoteSyncWorker>.Instance);
    }

    private DpapiCredentialStore CreateCredentialStore(ApplicationDataPaths paths)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("The test identity has no SID.");
        return new DpapiCredentialStore(paths, sid);
    }

    private RemoteSyncSettings CreateSettings() => new()
    {
        Connection = new ConnectionSettings
        {
            Host = "backup.example.test",
            Port = 22,
            Username = "backup",
            RemoteFolder = "/backups",
        },
        Destination = new DestinationSettings
        {
            LocalFolder = Path.Combine(_root, "destination"),
        },
        Schedule = new ScheduleSettings { DailyLocalTime = "02:00" },
        UiCulture = "en",
    };

    private static TrustedHostKey CreateTrust() => new()
    {
        Host = "backup.example.test",
        Port = 22,
        Algorithm = "ssh-ed25519",
        Sha256Fingerprint = "SHA256:test",
    };

    private static DateTimeOffset CreateDueTime()
    {
        var localNoon = new DateTime(2026, 8, 11, 12, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localNoon, TimeZoneInfo.Local));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The worker did not reach the expected state.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class CallbackTimeProvider(Func<DateTimeOffset> utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow();
    }

    private sealed class FakeRemoteFactory(FakeRemoteClient client) : IRemoteFileClientFactory
    {
        public IRemoteFileClient Create(
            RemoteSyncSettings settings,
            string password,
            Func<PresentedHostKey, bool> hostKeyValidator)
        {
            Assert.That(password, Is.EqualTo("secret"));
            var hostKey = new PresentedHostKey(
                settings.Connection.Host,
                settings.Connection.Port,
                "ssh-ed25519",
                "SHA256:test");
            Assert.That(hostKeyValidator(hostKey), Is.True);
            return client;
        }
    }

    private sealed class FakeRemoteClient(Task? releaseDownload = null) : IRemoteFileClient
    {
        public int DownloadCalls { get; private set; }

        public Task<RemoteFileInventory> ListFilesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteFileInventory(
                [new RemoteFileEntry("database.sql", 4, new DateTimeOffset(2026, 8, 11, 1, 0, 0, TimeSpan.Zero))],
                SkippedDirectories: 0,
                SkippedSymbolicLinks: 0,
                SkippedSpecialEntries: 0));

        public Task TestFileReadAsync(RemoteFileEntry file, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task DownloadFileAsync(
            RemoteFileEntry file,
            Stream destination,
            CancellationToken cancellationToken)
        {
            DownloadCalls++;
            if (releaseDownload is not null)
            {
                await releaseDownload.WaitAsync(cancellationToken);
            }

            await destination.WriteAsync("data"u8.ToArray(), cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
