#nullable enable

namespace Cavernize.Logic.Library;

/// <summary>
/// Persistence contract for indexed media tracks and per-output-device audio profiles.
/// Implemented by platform storage backends (e.g., Android SQLite WAL store).
/// </summary>
public interface ILibraryIndexStore {
    /// <summary>
    /// Initializes underlying tables, indexes, and schema migrations if required.
    /// </summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a batch of <see cref="LibraryTrackRecord"/> entries atomically.
    /// </summary>
    Task UpsertTracksAsync(IReadOnlyList<LibraryTrackRecord> tracks, CancellationToken ct = default);

    /// <summary>
    /// Removes any indexed track matching <paramref name="uri"/>.
    /// </summary>
    Task RemoveByUriAsync(string uri, CancellationToken ct = default);

    /// <summary>
    /// Queries indexed tracks with optional search text, media-type filter, and pagination.
    /// </summary>
    Task<IReadOnlyList<LibraryTrackRecord>> QueryTracksAsync(
        string? searchText = null,
        bool? isVideo = null,
        int limit = 500,
        int offset = 0,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves persisted serialized profile JSON for <paramref name="deviceKey"/>, or <c>null</c> if absent.
    /// </summary>
    Task<string?> GetDeviceProfileJsonAsync(string deviceKey, CancellationToken ct = default);

    /// <summary>
    /// Saves serialized profile JSON for <paramref name="deviceKey"/>.
    /// </summary>
    Task SaveDeviceProfileJsonAsync(string deviceKey, string json, CancellationToken ct = default);
}
