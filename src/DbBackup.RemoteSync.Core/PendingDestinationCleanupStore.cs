// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.Text.Json;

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
        if (pending.Count == 0 && !includeCurrentDestination)
        {
            return [];
        }

        var failures = new List<DestinationCleanupFailure>();
        string? current = null;
        try
        {
            var settings = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            current = SettingsStore.NormalizeDestinationPath(settings?.Destination?.LocalFolder);
            if (current is null && (settings is not null || File.Exists(paths.SettingsFile)))
            {
                throw new InvalidDataException("Cannot reconcile destination access while the current destination is invalid.");
            }
        }
        catch (Exception exception) when (includeCurrentDestination && exception is JsonException or InvalidDataException)
        {
            // Process known destinations, but keep the settings for recovery of the unknown current path.
            failures.Add(new(paths.SettingsFile, exception.Message));
        }
        catch (Exception exception) when (includeCurrentDestination && exception is IOException or UnauthorizedAccessException)
        {
            // A temporarily unreadable configuration may point to a journaled destination.
            return [new(paths.SettingsFile, exception.Message)];
        }

        var remaining = new List<string>();
        foreach (var destination in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(current, destination, StringComparison.OrdinalIgnoreCase))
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

        // Settings already record the active destination for retry. Revoke its rule only
        // after successful journal cleanup, as a failure above cancels uninstall.
        if (includeCurrentDestination && current is not null && failures.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                removeRule(current);
            }
            catch (Exception exception)
            {
                failures.Add(new(current, exception.Message));
            }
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
