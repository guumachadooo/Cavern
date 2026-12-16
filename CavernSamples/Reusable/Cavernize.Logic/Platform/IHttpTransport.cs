#nullable enable

using Cavernize.Logic.Exceptions;

namespace Cavernize.Logic.Platform;

/// <summary>
/// Platform-agnostic HTTP transport abstraction for metadata, lyrics, artwork, and external tool downloads.
/// </summary>
public interface IHttpTransport {
    /// <summary>
    /// Fetches the response body of <paramref name="url"/> as a UTF-8 string, or null on error/non-success status.
    /// </summary>
    Task<string?> GetStringAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the response body of <paramref name="url"/> as a byte array, or null on error/non-success status.
    /// </summary>
    Task<byte[]?> GetBytesAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads <paramref name="url"/> directly to <paramref name="destinationPath"/> with optional normalized [0, 1] progress reporting.
    /// </summary>
    Task DownloadToFileAsync(string url, string destinationPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronously fetches the response body of <paramref name="url"/> as a string with the specified timeout in seconds, or null on failure.
    /// </summary>
    string? GetStringSync(string url, int timeoutSeconds = 5);
}

/// <summary>
/// Default <see cref="IHttpTransport"/> implementation backed by <see cref="HttpClient"/>.
/// </summary>
public sealed class SystemHttpTransport : IHttpTransport {
    static readonly HttpClient sharedClient = CreateClient();

    /// <summary>
    /// Shared singleton <see cref="SystemHttpTransport"/> instance.
    /// </summary>
    public static SystemHttpTransport Shared { get; } = new();

    static HttpClient CreateClient() {
        HttpClient client = new() {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return client;
    }

    /// <inheritdoc/>
    public async Task<string?> GetStringAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) {
        using CancellationTokenSource? linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (linkedCts != null) {
            linkedCts.CancelAfter(timeout!.Value);
        }
        CancellationToken effectiveToken = linkedCts?.Token ?? cancellationToken;
        try {
            using HttpResponseMessage response = await sharedClient.GetAsync(url, effectiveToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                return null;
            }
            return await response.Content.ReadAsStringAsync(effectiveToken).ConfigureAwait(false);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch {
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task<byte[]?> GetBytesAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) {
        using CancellationTokenSource? linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (linkedCts != null) {
            linkedCts.CancelAfter(timeout!.Value);
        }
        CancellationToken effectiveToken = linkedCts?.Token ?? cancellationToken;
        try {
            using HttpResponseMessage response = await sharedClient.GetAsync(url, effectiveToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                return null;
            }
            return await response.Content.ReadAsByteArrayAsync(effectiveToken).ConfigureAwait(false);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch {
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task DownloadToFileAsync(
        string url,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) {
        string fileName = Path.GetFileName(destinationPath);
        const int bufferSize = 8192;
        using HttpResponseMessage response = await sharedClient
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            throw new NetworkException($"Failed to download {fileName}. HTTP Status: {response.StatusCode}");
        }

        string? parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent)) {
            Directory.CreateDirectory(parent);
        }

        long? totalBytes = response.Content.Headers.ContentLength;
        using Stream contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using FileStream file = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
        byte[] buffer = new byte[bufferSize];
        long totalRead = 0;
        int bytesRead;
        DateTime nextUpdate = default;
        while ((bytesRead = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0) {
            await file.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            totalRead += bytesRead;
            if (totalBytes.HasValue && totalBytes.Value > 0 && (nextUpdate < DateTime.UtcNow || totalRead == totalBytes.Value)) {
                nextUpdate = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                progress?.Report(Math.Clamp(totalRead / (double)totalBytes.Value, 0.0, 1.0));
            }
        }
    }

    /// <inheritdoc/>
    public string? GetStringSync(string url, int timeoutSeconds = 5) {
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds));
        return Task.Run(() => GetStringAsync(url, timeout, CancellationToken.None)).GetAwaiter().GetResult();
    }
}
