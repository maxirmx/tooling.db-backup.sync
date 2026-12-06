// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

namespace DbBackup.RemoteSync.Core.Tests;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class PendingDestinationCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "pending-cleanup-tests", Guid.NewGuid().ToString("N"));

    [Test]
    public async Task JournalSurvivesClearAndReconcilesAfterReopening()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var old = Path.Combine(_root, "old");
        await settings.SaveAsync(CreateSettings(old));
        using (settings.TryAcquireWriteLock()!)
        {
            await new PendingDestinationCleanupStore(paths, settings).EnqueueAsync(old);
            settings.Delete();
        }

        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            var reopened = new PendingDestinationCleanupStore(paths, settings);
            Assert.That(await reopened.ReconcileAsync(removed.Add), Is.Empty);
        }

        Assert.That(removed, Is.EqualTo(new[] { old }));
        Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.False);
    }

    [Test]
    public async Task FailuresRemainForRetryAndDoNotPreventOtherCleanup()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        var old = Path.Combine(_root, "old");
        var other = Path.Combine(_root, "other");
        var current = Path.Combine(_root, "current");
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(old));
            await pending.EnqueueAsync(old);
            await pending.EnqueueAsync(other);
            await pending.EnqueueAsync(current);
            await pending.EnqueueAsync(old);
            await settings.SaveAsync(CreateSettings(current));
        }

        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            var failures = await pending.ReconcileAsync(path =>
            {
                if (path == old)
                {
                    throw new UnauthorizedAccessException("denied");
                }

                removed.Add(path);
            });
            Assert.That(failures.Select(failure => failure.Destination), Is.EqualTo(new[] { old }));
        }

        Assert.That(removed, Is.EqualTo(new[] { other }));
        Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.True);
        using (settings.TryAcquireWriteLock()!)
        {
            Assert.That(await new PendingDestinationCleanupStore(paths, settings).ReconcileAsync(removed.Add), Is.Empty);
        }

        Assert.That(removed, Is.EqualTo(new[] { other, old }));
        Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.False);
    }

    [Test]
    public async Task InvalidCurrentSettingsDoNotDiscardOrExecuteCleanup()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        using (settings.TryAcquireWriteLock()!)
        {
            await pending.EnqueueAsync(Path.Combine(_root, "old"));
            await File.WriteAllTextAsync(paths.SettingsFile, "{");
            var removed = new List<string>();
            await Assert.ThatAsync(async () => await pending.ReconcileAsync(removed.Add),
                Throws.TypeOf<System.Text.Json.JsonException>());
            Assert.That(removed, Is.Empty);
            Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.True);
        }
    }

    [TestCase("{")]
    [TestCase("""{"schemaVersion":999}""")]
    [TestCase("null")]
    [TestCase("""{"destination":{"localFolder":"relative"}}""")]
    public async Task UninstallReconcilesPendingPathsButKeepsUnreadableSettings(string contents)
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        var destination = Path.Combine(_root, "old");
        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            await pending.EnqueueAsync(destination);
            await File.WriteAllTextAsync(paths.SettingsFile, contents);

            var failures = await pending.ReconcileAsync(removed.Add, includeCurrentDestination: true);

            Assert.That(failures.Select(failure => failure.Destination), Is.EqualTo(new[] { paths.SettingsFile }));
            Assert.That(removed, Is.EqualTo(new[] { destination }));
            Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.False);
            Assert.That(await File.ReadAllTextAsync(paths.SettingsFile), Is.EqualTo(contents));
        }
    }

    [Test]
    public async Task UninstallPreservesPendingPathsWhenSettingsCannotBeRead()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        var destination = Path.Combine(_root, "old");
        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(Path.Combine(_root, "current")));
            await pending.EnqueueAsync(destination);
            using var unreadable = File.Open(paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None);

            var failures = await pending.ReconcileAsync(removed.Add, includeCurrentDestination: true);

            Assert.That(failures.Select(failure => failure.Destination), Is.EqualTo(new[] { paths.SettingsFile }));
            Assert.That(removed, Is.Empty);
            Assert.That(File.Exists(paths.PendingDestinationCleanupFile), Is.True);
        }
    }

    [TestCase(ProductConstants.SettingsSchemaVersion)]
    [TestCase(999)]
    public async Task UninstallRecoversCurrentDestinationWithoutJournalOrSupportedSchema(int schemaVersion)
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var destination = Path.Combine(_root, "current");
        await AtomicFile.WriteJsonAsync(paths.SettingsFile, CreateSettings(destination) with
        {
            SchemaVersion = schemaVersion,
        });
        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            Assert.That(await settings.LoadDestinationPathAsync(), Is.EqualTo(destination));
            var failures = await new PendingDestinationCleanupStore(paths, settings)
                .ReconcileAsync(removed.Add, includeCurrentDestination: true);

            Assert.That(failures, Is.Empty);
            Assert.That(removed, Is.EqualTo(new[] { destination }));
        }
    }

    [Test]
    public async Task FailedUninstallKeepsCurrentDestinationUsableUntilRetrySucceeds()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        var current = Path.Combine(_root, "current");
        var old = Path.Combine(_root, "old");
        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(current));
            await pending.EnqueueAsync(current);
            await pending.EnqueueAsync(old);
            var failures = await pending.ReconcileAsync(destination =>
            {
                if (destination == old)
                {
                    throw new UnauthorizedAccessException("denied");
                }

                removed.Add(destination);
            }, includeCurrentDestination: true);

            Assert.That(failures.Select(failure => failure.Destination), Is.EqualTo(new[] { old }));
            Assert.That(removed, Is.Empty);
            Assert.That(await pending.ReconcileAsync(removed.Add, includeCurrentDestination: true), Is.Empty);
            Assert.That(removed, Is.EqualTo(new[] { old, current }));
        }
    }

    [Test]
    public async Task FailedJournalDeletionLeavesTheActiveDestinationUsable()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var pending = new PendingDestinationCleanupStore(paths, settings);
        var current = Path.Combine(_root, "current");
        var old = Path.Combine(_root, "old");
        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(current));
            await pending.EnqueueAsync(old);
            using (File.Open(paths.PendingDestinationCleanupFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThatAsync(
                    async () => await pending.ReconcileAsync(removed.Add, includeCurrentDestination: true),
                    Throws.InstanceOf<IOException>());
                Assert.That(removed, Is.EqualTo(new[] { old }));
            }

            Assert.That(await pending.ReconcileAsync(removed.Add, includeCurrentDestination: true), Is.Empty);
            Assert.That(removed, Is.EqualTo(new[] { old, old, current }));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TransientUninstallLockWaitsForOtherWritersAndLeavesNoFile(bool alreadyHeld)
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<FileStream> acquiring;
        using (var held = alreadyHeld ? settings.TryAcquireWriteLock() : null)
        {
            acquiring = settings.AcquireTransientWriteLockAsync(timeout.Token);
            if (alreadyHeld)
            {
                Assert.That(acquiring.IsCompleted, Is.False);
            }
        }

        using (await acquiring)
        {
            using var competing = settings.TryAcquireWriteLock();
            Assert.That(competing, Is.Null);
        }

        Assert.That(File.Exists(paths.ConfigurationLockFile), Is.False);
    }

    [Test]
    public async Task UncommittedChangeDoesNotRemoveCurrentDestinationRule()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var current = Path.Combine(_root, "current");
        var pending = new PendingDestinationCleanupStore(paths, settings);
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(current));
            await pending.EnqueueAsync(current);
            var removed = new List<string>();
            Assert.That(await pending.ReconcileAsync(removed.Add), Is.Empty);
            Assert.That(removed, Is.Empty);
        }
    }

    [Test]
    public async Task ProspectiveGrantIsRetriedWhenSaveDoesNotCommit()
    {
        var paths = new ApplicationDataPaths(_root);
        var settings = new SettingsStore(paths);
        var old = Path.Combine(_root, "old");
        var prospective = Path.Combine(_root, "prospective");
        using (settings.TryAcquireWriteLock()!)
        {
            await settings.SaveAsync(CreateSettings(old));
            await new PendingDestinationCleanupStore(paths, settings).EnqueueAsync(prospective);
        }

        var removed = new List<string>();
        using (settings.TryAcquireWriteLock()!)
        {
            Assert.That(await new PendingDestinationCleanupStore(paths, settings).ReconcileAsync(removed.Add), Is.Empty);
        }

        Assert.That(removed, Is.EqualTo(new[] { prospective }));
        Assert.That((await settings.LoadAsync())?.Destination.LocalFolder, Is.EqualTo(old));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static RemoteSyncSettings CreateSettings(string destination) => new()
    {
        Connection = new ConnectionSettings
        {
            Host = "backup.example.test",
            Username = "backup",
            RemoteFolder = "/backup",
        },
        Destination = new DestinationSettings { LocalFolder = destination },
    };
}
