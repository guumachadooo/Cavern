#nullable enable

using System.Runtime.CompilerServices;

using Android.Content;
using Android.Database;
using Android.Provider;

using Cavernize.Logic.Capabilities;
using CavernizeAndroid.Services;

using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace CavernizeAndroid.Library;

/// <summary>
/// Discovers audio and media tracks indexed by Android's <see cref="MediaStore"/>.
/// </summary>
public sealed class MediaStoreSourceProvider : IMusicSourceProvider {
    static readonly string[] FallbackProjection = [
        "_id",
        "_data",
        "_display_name",
        IOpenableColumns.Size,
        "date_modified"
    ];

    readonly Context context;

    /// <summary>Initializes a new <see cref="MediaStoreSourceProvider"/> bound to an Android context.</summary>
    public MediaStoreSourceProvider(Context context) {
        ArgumentNullException.ThrowIfNull(context);
        this.context = context.ApplicationContext ?? context;
    }

    /// <inheritdoc />
    public string Id => "android.mediastore";

    /// <inheritdoc />
    public string DisplayName => "Android MediaStore";

    /// <inheritdoc />
    public int Priority => 100;

    /// <inheritdoc />
    public bool IsAvailable => AndroidFileHelper.HasMediaReadPermission(context);

    /// <inheritdoc />
    public bool CanHandleUri(string uri) =>
        string.IsNullOrWhiteSpace(uri) ||
        uri.StartsWith("mediastore://", StringComparison.OrdinalIgnoreCase) ||
        uri.StartsWith("content://media/", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async IAsyncEnumerable<MediaSourceDescriptor> EnumerateTracksAsync(
        string rootUri,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        if (!CanHandleUri(rootUri)) {
            yield break;
        }

        List<MediaSourceDescriptor> results = await Task.Run(() => {
            List<MediaSourceDescriptor> collected = new();
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAvailable || context.ContentResolver == null) {
                return collected;
            }

            List<Android.Net.Uri> targetUris = new(3);
            if (MediaStore.Audio.Media.ExternalContentUri != null) {
                targetUris.Add(MediaStore.Audio.Media.ExternalContentUri);
            }
            if (MediaStore.Video.Media.ExternalContentUri != null) {
                targetUris.Add(MediaStore.Video.Media.ExternalContentUri);
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && MediaStore.Downloads.ExternalContentUri != null) {
                targetUris.Add(MediaStore.Downloads.ExternalContentUri);
            }

            List<string> cols = [
                "_id",
                "_data",
                "_display_name",
                IOpenableColumns.Size,
                "date_modified",
                "mime_type"
            ];
            if (OperatingSystem.IsAndroidVersionAtLeast(29)) {
                cols.Add(MediaStore.IMediaColumns.RelativePath);
            }
            string[] projection = [.. cols];

            bool hasAllAccess = AndroidFileHelper.HasAllFilesAccess();
            HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);
            HashSet<(string RelFolderLower, string NameLower, long SizeBytes, long LastModifiedMs)> seenSignatures = new();

            foreach (Android.Net.Uri baseUri in targetUris) {
                cancellationToken.ThrowIfCancellationRequested();

                using ICursor? cursor = TryQueryCursor(context, baseUri, projection, FallbackProjection);
                if (cursor == null) {
                    continue;
                }

                int idCol = cursor.GetColumnIndex("_id");
                int dataCol = cursor.GetColumnIndex("_data");
                int dispCol = cursor.GetColumnIndex("_display_name");
                int sizeCol = cursor.GetColumnIndex(IOpenableColumns.Size);
                int dateModCol = cursor.GetColumnIndex("date_modified");
                int mimeCol = cursor.GetColumnIndex("mime_type");
                int relCol = OperatingSystem.IsAndroidVersionAtLeast(29)
                    ? cursor.GetColumnIndex(MediaStore.IMediaColumns.RelativePath)
                    : -1;

                while (true) {
                    cancellationToken.ThrowIfCancellationRequested();

                    bool hasNext;
                    try {
                        hasNext = cursor.MoveToNext();
                    } catch {
                        break;
                    }
                    if (!hasNext) {
                        break;
                    }

                    MediaSourceDescriptor? descriptor = TryReadDescriptor(
                        cursor,
                        baseUri,
                        idCol,
                        dataCol,
                        dispCol,
                        sizeCol,
                        dateModCol,
                        mimeCol,
                        relCol,
                        hasAllAccess,
                        seenKeys,
                        seenSignatures);
                    if (descriptor != null) {
                        collected.Add(descriptor);
                    }
                }
            }

            return collected;
        }, cancellationToken).ConfigureAwait(false);

        foreach (MediaSourceDescriptor descriptor in results) {
            cancellationToken.ThrowIfCancellationRequested();
            yield return descriptor;
        }
    }

    static ICursor? TryQueryCursor(
        Context ctx,
        Android.Net.Uri baseUri,
        string[] preferredCols,
        string[] fallbackCols) {
        ContentResolver? resolver = ctx.ContentResolver;
        if (resolver == null) {
            return null;
        }
        try {
            return resolver.Query(baseUri, preferredCols, null, null, null);
        } catch {
            try {
                return resolver.Query(baseUri, fallbackCols, null, null, null);
            } catch {
                return null;
            }
        }
    }

    static MediaSourceDescriptor? TryReadDescriptor(
        ICursor cursor,
        Android.Net.Uri baseUri,
        int idCol,
        int dataCol,
        int dispCol,
        int sizeCol,
        int dateModCol,
        int mimeCol,
        int relCol,
        bool hasAllAccess,
        HashSet<string> seenKeys,
        HashSet<(string RelFolderLower, string NameLower, long SizeBytes, long LastModifiedMs)> seenSignatures) {
        try {
            string rawPath = dataCol >= 0 ? (cursor.GetString(dataCol) ?? string.Empty) : string.Empty;
            if (!string.IsNullOrEmpty(rawPath) && IsIgnoredSystemPath(rawPath)) {
                return null;
            }

            string relPath = relCol >= 0 ? (cursor.GetString(relCol) ?? string.Empty).Trim('/') : string.Empty;
            if (!string.IsNullOrEmpty(relPath) && IsIgnoredSystemPath($"/{relPath}/")) {
                return null;
            }

            string disp = dispCol >= 0 ? (cursor.GetString(dispCol) ?? string.Empty) : string.Empty;
            string fileName = !string.IsNullOrWhiteSpace(disp)
                ? disp
                : (!string.IsNullOrEmpty(rawPath) ? IOPath.GetFileName(rawPath) : string.Empty);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith('.')) {
                return null;
            }

            string ext = IOPath.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext) && !string.IsNullOrEmpty(rawPath)) {
                ext = IOPath.GetExtension(rawPath);
            }
            if (!MediaLibraryService.IsSupportedMediaExtension(ext)) {
                return null;
            }

            long id = idCol >= 0 ? cursor.GetLong(idCol) : -1L;
            Android.Net.Uri? itemUri = id >= 0 ? ContentUris.WithAppendedId(baseUri, id) : null;
            bool directReadable = !string.IsNullOrEmpty(rawPath) &&
                (hasAllAccess ? IOFile.Exists(rawPath) : CanOpenFileForRead(rawPath));
            string canonicalKey = directReadable ? rawPath : (itemUri?.ToString() ?? string.Empty);
            if (string.IsNullOrEmpty(canonicalKey) || seenKeys.Contains(canonicalKey)) {
                return null;
            }

            long sizeBytes = sizeCol >= 0 ? Math.Max(0L, cursor.GetLong(sizeCol)) : 0L;
            long modSec = dateModCol >= 0 ? cursor.GetLong(dateModCol) : 0L;
            long lastModifiedUtcMs = modSec > 0L && modSec <= long.MaxValue / 1000L
                ? modSec * 1000L
                : 0L;
            if (!directReadable) {
                string relFolderLower = !string.IsNullOrEmpty(relPath)
                    ? relPath.Replace('\\', '/').Trim('/').ToLowerInvariant()
                    : (IOPath.GetDirectoryName(rawPath)?.Replace('\\', '/').Trim('/').ToLowerInvariant() ?? string.Empty);
                long sigSize = sizeBytes > 0 && lastModifiedUtcMs > 0 ? sizeBytes : -1L;
                long sigMod = sizeBytes > 0 && lastModifiedUtcMs > 0 ? lastModifiedUtcMs : -1L;
                if (!seenSignatures.Add((relFolderLower, fileName.ToLowerInvariant(), sigSize, sigMod))) {
                    return null;
                }
            }

            seenKeys.Add(canonicalKey);
            string? mimeType = mimeCol >= 0 ? cursor.GetString(mimeCol) : null;
            if (string.IsNullOrWhiteSpace(mimeType)) {
                mimeType = null;
            }

            return new MediaSourceDescriptor(
                canonicalKey,
                fileName,
                sizeBytes,
                lastModifiedUtcMs,
                mimeType);
        } catch {
            return null;
        }
    }

    static bool CanOpenFileForRead(string path) {
        try {
            using FileStream fs = IOFile.OpenRead(path);
            return true;
        } catch {
            return false;
        }
    }

    static bool IsIgnoredSystemPath(string path) {
        if (string.IsNullOrEmpty(path)) {
            return true;
        }
        return path.Contains("/Android/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/.", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Alarms/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Ringtones/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Notifications/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/WhatsApp/Media/WhatsApp Voice", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Cavernize/Logs/", StringComparison.OrdinalIgnoreCase);
    }
}
