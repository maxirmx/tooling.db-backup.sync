// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

namespace DbBackup.RemoteSync;

public sealed record DestinationCleanupFailure(string Destination, string Error);

public sealed class PendingDestinationCleanupStore(ApplicationDataPaths paths, SettingsStore settingsStore)
{
    // Call while holding the configuration write lock, before changing or deleting settings.
    public async Task EnqueueAsync(string? destination, CancellationToken cancellationToken = default)
    {
        var pending = await LoadAsync(cancellationToken).ConfigureAwait(false);
        destination = SettingsStore.NormalizeDestinationPath(destination);
        if (destination is null)
        {
            return;
        }

        if (!pending.Contains(destination, StringComparer.OrdinalIgnoreCase))
        {
            pending.Add(destination);
            await AtomicFile.WriteJsonAsync(paths.PendingDestinationCleanupFile, pending, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // Call while holding the configuration write lock. Failed entries remain durable.
    public async Task<IReadOnlyList<DestinationCleanupFailure>> ReconcileAsync(
        Action<string> removeRule,
        bool includeCurrentDestination = false,
        CancellationToken cancellationToken = default)
    {
        var pending = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return [];
        }

        var settings = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var folder = settings?.Destination?.LocalFolder;
        var current = SettingsStore.NormalizeDestinationPath(folder);
        if (settings is not null && current is null)
        {
            throw new InvalidDataException("Cannot reconcile destination access while the current destination is invalid.");
        }

        var remaining = new List<string>();
        var failures = new List<DestinationCleanupFailure>();
        foreach (var destination in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!includeCurrentDestination &&
                string.Equals(current, destination, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                removeRule(destination);
            }
            catch (Exception exception)
            {
                remaining.Add(destination);
                failures.Add(new(destination, exception.Message));
            }
        }

        if (remaining.Count == 0)
        {
            File.Delete(paths.PendingDestinationCleanupFile);
        }
        else
        {
            await AtomicFile.WriteJsonAsync(paths.PendingDestinationCleanupFile, remaining, cancellationToken)
                .ConfigureAwait(false);
        }

        return failures;
    }

    private async Task<List<string>> LoadAsync(CancellationToken cancellationToken)
    {
        var pending = await AtomicFile.ReadJsonAsync<List<string>>(paths.PendingDestinationCleanupFile, cancellationToken)
            .ConfigureAwait(false) ?? [];
        if (pending.Any(path => SettingsStore.NormalizeDestinationPath(path) is not { } normalized ||
                                !string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Invalid pending destination cleanup path.");
        }

        return pending.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
