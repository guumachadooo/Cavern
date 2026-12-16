#nullable enable

using Cavernize.Logic.Capabilities;
using Cavernize.Logic.Media;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Library;

/// <summary>
/// Scans media sources through <see cref="IMusicSourceProvider"/>, extracts container metadata
/// via <see cref="ContainerTagReader"/> and <see cref="IMediaFileSystem"/>, and batches upserts
/// into <see cref="ILibraryIndexStore"/>.
/// </summary>
public sealed class LibraryIndexer {
    const int DefaultBatchSize = 100;

    static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".mkv", ".mp4", ".m4v", ".mov", ".webm", ".ts", ".m2ts"
    };

    static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".flac", ".wav", ".alac", ".aiff", ".aif", ".wv", ".ape", ".caf", ".laf", ".thd", ".mlp"
    };

    readonly IMusicSourceProvider sourceProvider;
    readonly IMediaFileSystem fileSystem;
    readonly ILibraryIndexStore indexStore;
    readonly int batchSize;

    /// <summary>
    /// Creates a new <see cref="LibraryIndexer"/> coordinating source discovery, tag extraction, and store persistence.
    /// </summary>
    public LibraryIndexer(
        IMusicSourceProvider sourceProvider,
        IMediaFileSystem fileSystem,
        ILibraryIndexStore indexStore,
        int batchSize = DefaultBatchSize) {
        this.sourceProvider = sourceProvider ?? throw new ArgumentNullException(nameof(sourceProvider));
        this.fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        this.indexStore = indexStore ?? throw new ArgumentNullException(nameof(indexStore));
        this.batchSize = batchSize > 0 ? batchSize : DefaultBatchSize;
    }

    /// <summary>
    /// Scans <paramref name="rootUri"/> using <see cref="IMusicSourceProvider"/>, extracts container tags via
    /// <see cref="IMediaFileSystem"/> and <see cref="ContainerTagReader"/>, and batch-upserts into <see cref="ILibraryIndexStore"/>.
    /// </summary>
    public async Task<LibraryIndexSummary> IndexAsync(
        string rootUri,
        IProgress<LibraryIndexProgress>? progress = null,
        CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootUri);
        await indexStore.InitializeAsync(ct).ConfigureAwait(false);

        int scanned = 0;
        int upserted = 0;
        int failed = 0;
        List<LibraryTrackRecord> batch = new(batchSize);

        await foreach (MediaSourceDescriptor descriptor in sourceProvider.EnumerateTracksAsync(rootUri, ct).ConfigureAwait(false)) {
            ct.ThrowIfCancellationRequested();
            scanned++;

            try {
                LibraryTrackRecord record = BuildTrackRecord(descriptor);
                batch.Add(record);
            } catch (OperationCanceledException) {
                throw;
            } catch {
                failed++;
            }

            if (batch.Count >= batchSize) {
                await FlushBatchAsync().ConfigureAwait(false);
            }

            progress?.Report(new LibraryIndexProgress(scanned, upserted, failed, descriptor.Uri));
        }

        if (batch.Count > 0) {
            await FlushBatchAsync().ConfigureAwait(false);
            progress?.Report(new LibraryIndexProgress(scanned, upserted, failed, null));
        }

        return new LibraryIndexSummary(scanned, upserted, failed);

        async Task FlushBatchAsync() {
            try {
                await indexStore.UpsertTracksAsync(batch, ct).ConfigureAwait(false);
                upserted += batch.Count;
            } catch (OperationCanceledException) {
                throw;
            } catch {
                failed += batch.Count;
            } finally {
                batch.Clear();
            }
        }
    }

    LibraryTrackRecord BuildTrackRecord(MediaSourceDescriptor descriptor) {
        string fallbackTitle = Path.GetFileNameWithoutExtension(
            string.IsNullOrWhiteSpace(descriptor.FileName) ? descriptor.Uri : descriptor.FileName);
        if (string.IsNullOrWhiteSpace(fallbackTitle)) {
            fallbackTitle = descriptor.Uri;
        }

        AudioContainerTags? tags = null;
        if (fileSystem.FileExists(descriptor.Uri)) {
            using Stream stream = fileSystem.OpenRead(descriptor.Uri);
            tags = ContainerTagReader.Read(stream, descriptor.FileName);
        }

        string title = !string.IsNullOrWhiteSpace(tags?.Title) ? tags!.Title! : fallbackTitle;
        string? artist = !string.IsNullOrWhiteSpace(tags?.Artist) ? tags!.Artist : null;
        string? album = !string.IsNullOrWhiteSpace(tags?.Album) ? tags!.Album : null;
        string ext = Path.GetExtension(string.IsNullOrWhiteSpace(descriptor.FileName) ? descriptor.Uri : descriptor.FileName);
        string codec = !string.IsNullOrWhiteSpace(tags?.Codec)
            ? tags!.Codec!
            : ext.TrimStart('.').ToUpperInvariant();

        int sampleRate = tags?.SampleRate ?? 0;
        int bitsPerSample = tags?.BitsPerSample ?? 0;
        int channels = tags?.Channels ?? 0;
        double durationSeconds = tags?.DurationSeconds ?? 0d;

        bool isVideo = VideoExtensions.Contains(ext)
            || (!string.IsNullOrWhiteSpace(descriptor.MimeType)
                && descriptor.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase));
        bool hasAtmos = codec.Contains("atmos", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("joc", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("adm", StringComparison.OrdinalIgnoreCase)
            || title.Contains("atmos", StringComparison.OrdinalIgnoreCase);
        bool isLossless = LosslessExtensions.Contains(ext)
            || codec.Contains("flac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("alac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("pcm", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("truehd", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("mlp", StringComparison.OrdinalIgnoreCase);

        long sizeBytes = descriptor.SizeBytes > 0
            ? descriptor.SizeBytes
            : (fileSystem.FileExists(descriptor.Uri) ? fileSystem.GetFileLength(descriptor.Uri) : 0);

        string? folderPath = ExtractFolderPath(descriptor.Uri);

        LibraryTrackRecord preliminary = new(
            Id: descriptor.Uri,
            Uri: descriptor.Uri,
            Title: title,
            Artist: artist,
            Album: album,
            Codec: codec,
            SampleRate: sampleRate,
            BitsPerSample: bitsPerSample,
            Channels: channels,
            DurationSeconds: durationSeconds,
            SizeBytes: sizeBytes,
            LastModifiedUtcMs: descriptor.LastModifiedUtcMs,
            IsVideo: isVideo,
            HasAtmos: hasAtmos,
            IsLossless: isLossless,
            VariantGroupKey: null,
            FolderPath: folderPath);

        string groupKey = VariantGroupMerger.ComputeGroupKey(preliminary);
        return preliminary with { VariantGroupKey = groupKey };
    }

    static string? ExtractFolderPath(string uri) {
        if (string.IsNullOrWhiteSpace(uri)) {
            return null;
        }
        string normalized = uri.Trim().Replace('\\', '/');
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0) {
            return null;
        }
        if (normalized.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) {
            return lastSlash == 7 ? "/" : normalized.Substring(7, lastSlash - 7);
        }
        if (lastSlash == 0) {
            return "/";
        }
        return normalized.Substring(0, lastSlash);
    }
}
