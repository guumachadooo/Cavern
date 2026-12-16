#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Cavernize.Logic.Capabilities;

/// <summary>Thread-safe registry for prioritized <see cref="ICapabilityProvider"/> implementations.</summary>
public sealed class CapabilityRegistry {
    readonly object syncLock = new();
    readonly List<ICapabilityProvider> providers = new();

    /// <summary>Registers or replaces a provider instance keyed by its <see cref="ICapabilityProvider.Id"/>.</summary>
    /// <typeparam name="T">Provider contract type.</typeparam>
    /// <param name="provider">Provider instance to register.</param>
    public void Register<T>(T provider) where T : class, ICapabilityProvider {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.Id)) {
            throw new ArgumentException("Provider Id must not be null or whitespace.", nameof(provider));
        }

        lock (syncLock) {
            providers.RemoveAll(existing => string.Equals(existing.Id, provider.Id, StringComparison.Ordinal));
            providers.Add(provider);
        }
    }

    /// <summary>Unregisters any provider matching <paramref name="id"/>.</summary>
    /// <param name="id">Provider identifier to remove.</param>
    /// <returns>True when at least one provider was removed.</returns>
    public bool Unregister(string id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return false;
        }

        lock (syncLock) {
            return providers.RemoveAll(existing => string.Equals(existing.Id, id, StringComparison.Ordinal)) > 0;
        }
    }

    /// <summary>Returns registered providers implementing <typeparamref name="T"/> ordered by <see cref="ICapabilityProvider.Priority"/> descending.</summary>
    /// <typeparam name="T">Provider contract type.</typeparam>
    /// <param name="onlyAvailable">When true, excludes providers whose <see cref="ICapabilityProvider.IsAvailable"/> is false.</param>
    public IReadOnlyList<T> GetProviders<T>(bool onlyAvailable = false) where T : class, ICapabilityProvider {
        lock (syncLock) {
            return providers
                .OfType<T>()
                .Where(provider => !onlyAvailable || provider.IsAvailable)
                .OrderByDescending(provider => provider.Priority)
                .ToArray();
        }
    }

    /// <summary>
    /// Invokes <paramref name="resolver"/> across available <typeparamref name="TProvider"/> instances in descending priority order
    /// and returns the first non-null/non-default result.
    /// </summary>
    /// <typeparam name="TProvider">Provider contract type.</typeparam>
    /// <typeparam name="TResult">Resolved result type.</typeparam>
    /// <param name="resolver">Asynchronous resolver delegate applied to each candidate provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<TResult?> ResolveFirstAsync<TProvider, TResult>(
        Func<TProvider, CancellationToken, Task<TResult?>> resolver,
        CancellationToken cancellationToken = default) where TProvider : class, ICapabilityProvider {
        ArgumentNullException.ThrowIfNull(resolver);

        IReadOnlyList<TProvider> candidates = GetProviders<TProvider>(onlyAvailable: true);
        foreach (TProvider provider in candidates) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                TResult? result = await resolver(provider, cancellationToken).ConfigureAwait(false);
                if (result is not null && !EqualityComparer<TResult?>.Default.Equals(result, default)) {
                    return result;
                }
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } catch {
                // Continue falling back to lower-priority providers
            }
        }

        return default;
    }
}
