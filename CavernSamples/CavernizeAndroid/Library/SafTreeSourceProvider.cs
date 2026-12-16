#nullable enable

using System.Runtime.CompilerServices;

using Android.Content;
using Android.Database;
using Android.Provider;

using Cavernize.Logic.Capabilities;
using CavernizeAndroid.Services;

using IOPath = System.IO.Path;

namespace CavernizeAndroid.Library;

/// <summary>
/// Discovers audio and media tracks inside user-granted Android Storage Access Framework (SAF) directory trees.
/// </summary>
public sealed class SafTreeSourceProvider : IMusicSourceProvider {
    const int MaxDepth = 16;
    const int MaxEntries = 50000;

    static readonly string[] ChildProjection = [
        DocumentsContract.Document.ColumnDocumentId,
        DocumentsContract.Document.ColumnDisplayName,
        DocumentsContract.Document.ColumnMimeType,
        DocumentsContract.Document.ColumnSize,
        DocumentsContract.Document.ColumnLastModified
    ];

    readonly Context context;

    /// <summary>Initializes a new <see cref="SafTreeSourceProvider"/> bound to an Android context.</summary>
    public SafTreeSourceProvider(Context context) {
        ArgumentNullException.ThrowIfNull(context);
        this.context = context.ApplicationContext ?? context;
    }

    /// <inheritdoc />
    public string Id => "android.saf.tree";

    /// <inheritdoc />
    public string DisplayName => "SAF Document Tree";

    /// <inheritdoc />
    public int Priority => 90;

    /// <inheritdoc />
    public bool IsAvailable => context.ContentResolver != null;

    /// <inheritdoc />
    public bool CanHandleUri(string uri) =>
        !string.IsNullOrWhiteSpace(uri) &&
        uri.StartsWith("content://", StringComparison.OrdinalIgnoreCase) &&
        !uri.StartsWith("content://media/", StringComparison.OrdinalIgnoreCase);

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

            ContentResolver? cr = context.ContentResolver;
            if (cr == null) {
                return collected;
            }

            Android.Net.Uri? treeUri = Android.Net.Uri.Parse(rootUri);
            if (treeUri == null || !DocumentsContract.IsTreeUri(treeUri)) {
                return collected;
            }

            string? rootDocId = TryGetRootDocumentId(context, treeUri);
            if (string.IsNullOrEmpty(rootDocId)) {
                return collected;
            }

            Queue<(string DocId, int Depth)> queue = new();
            HashSet<string> visited = new(StringComparer.Ordinal);
            visited.Add(rootDocId);
            queue.Enqueue((rootDocId, 0));

            int entryCount = 0;

            while (queue.Count > 0 && entryCount < MaxEntries) {
                cancellationToken.ThrowIfCancellationRequested();

                (string docId, int depth) = queue.Dequeue();
                Android.Net.Uri? childrenUri = TryBuildChildrenUri(treeUri, docId);
                if (childrenUri == null) {
                    continue;
                }

                using ICursor? cursor = TryQueryChildren(cr, childrenUri);
                if (cursor == null) {
                    continue;
                }

                int idCol = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDocumentId);
                int nameCol = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName);
                int mimeCol = cursor.GetColumnIndex(DocumentsContract.Document.ColumnMimeType);
                int sizeCol = cursor.GetColumnIndex(DocumentsContract.Document.ColumnSize);
                int modCol = cursor.GetColumnIndex(DocumentsContract.Document.ColumnLastModified);

                while (entryCount < MaxEntries) {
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

                    entryCount++;
                    MediaSourceDescriptor? descriptor = TryProcessChildRow(
                        cursor,
                        treeUri,
                        depth,
                        idCol,
                        nameCol,
                        mimeCol,
                        sizeCol,
                        modCol,
                        visited,
                        queue);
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

    static string? TryGetRootDocumentId(Context ctx, Android.Net.Uri treeUri) {
        try {
            if (DocumentsContract.IsDocumentUri(ctx, treeUri)) {
                string? docId = DocumentsContract.GetDocumentId(treeUri);
                if (!string.IsNullOrEmpty(docId)) {
                    return docId;
                }
            }
            return DocumentsContract.GetTreeDocumentId(treeUri);
        } catch {
            return null;
        }
    }

    static Android.Net.Uri? TryBuildChildrenUri(Android.Net.Uri treeUri, string docId) {
        try {
            return DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, docId);
        } catch {
            return null;
        }
    }

    static ICursor? TryQueryChildren(ContentResolver cr, Android.Net.Uri childrenUri) {
        try {
            return cr.Query(childrenUri, ChildProjection, null, null, null);
        } catch {
            return null;
        }
    }

    static MediaSourceDescriptor? TryProcessChildRow(
        ICursor cursor,
        Android.Net.Uri treeUri,
        int depth,
        int idCol,
        int nameCol,
        int mimeCol,
        int sizeCol,
        int modCol,
        HashSet<string> visited,
        Queue<(string DocId, int Depth)> queue) {
        try {
            string? childDocId = idCol >= 0 ? cursor.GetString(idCol) : null;
            if (string.IsNullOrEmpty(childDocId)) {
                return null;
            }

            string? displayName = nameCol >= 0 ? cursor.GetString(nameCol) : null;
            string? mimeType = mimeCol >= 0 ? cursor.GetString(mimeCol) : null;

            if (string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal)) {
                if (depth < MaxDepth &&
                    (displayName == null || !displayName.StartsWith('.')) &&
                    visited.Add(childDocId)) {
                    queue.Enqueue((childDocId, depth + 1));
                }
                return null;
            }

            if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith('.')) {
                return null;
            }

            string ext = IOPath.GetExtension(displayName);
            if (!MediaLibraryService.IsSupportedMediaExtension(ext) &&
                !IsSupportedMediaMimeType(mimeType)) {
                return null;
            }

            if (!visited.Add(childDocId)) {
                return null;
            }

            Android.Net.Uri? docUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, childDocId);
            string? uriString = docUri?.ToString();
            if (string.IsNullOrEmpty(uriString)) {
                return null;
            }

            long sizeBytes = sizeCol >= 0 ? Math.Max(0L, cursor.GetLong(sizeCol)) : 0L;
            long lastModifiedUtcMs = modCol >= 0 ? Math.Max(0L, cursor.GetLong(modCol)) : 0L;
            string? normalizedMime = string.IsNullOrWhiteSpace(mimeType) ? null : mimeType;

            return new MediaSourceDescriptor(
                uriString,
                displayName,
                sizeBytes,
                lastModifiedUtcMs,
                normalizedMime);
        } catch {
            return null;
        }
    }

    static bool IsSupportedMediaMimeType(string? mimeType) {
        if (string.IsNullOrWhiteSpace(mimeType) ||
            string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        return mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mimeType, "application/ogg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mimeType, "application/x-matroska", StringComparison.OrdinalIgnoreCase);
    }
}
