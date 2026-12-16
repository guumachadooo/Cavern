#nullable enable

using System.Globalization;
using System.Text;
using System.Text.Json;

using Android.Content;
using Android.Database;
using Android.Database.Sqlite;

using Cavernize.Logic.Library;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Library;

/// <summary>
/// Android SQLite (WAL + FTS4) implementation of <see cref="ILibraryIndexStore"/> with
/// snapshot persistence, no-audio negative caching, device profile storage, and idempotent JSON migration.
/// </summary>
public sealed class SqliteLibraryIndexStore : SQLiteOpenHelper, ILibraryIndexStore {
    public const string DbName = "cavernize_library.db";
    public const int DbVersion = 2;

    const int BatchChunkSize = 250;
    const long MaxUnixTimeMs = 253_402_300_799_999L;
    const string MetaMigratedV5Json = "migrated_v5_json";
    const string MetaMigratedDeviceProfilesV1 = "migrated_device_profiles_v1";
    const string MetaLastScannedAtUtcMs = "last_scanned_at_utc_ms";
    const string MetaScannedAtUtcTicks = "scanned_at_utc_ticks";

    const string UpsertTrackSql = @"
INSERT OR REPLACE INTO tracks (
    uri, id, file_path, title, artist, album_artist, album, codec,
    format_badge, audio_badge, sample_rate, bits_per_sample, channels,
    duration_ms, size_bytes, last_modified_utc_ms, last_modified_ticks, album_id, track_number,
    disc_number, is_video, is_spatial, has_atmos, is_lossless,
    has_embedded_tags, variant_group_key, folder_path, folder_name
) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)";

    const string DeleteFtsByDocIdSql = "DELETE FROM tracks_fts WHERE docid = ?";
    const string InsertFtsLastRowIdSql = "INSERT INTO tracks_fts (docid, title, artist, album, folder_path) VALUES (last_insert_rowid(), ?, ?, ?, ?)";
    const string InsertNoAudioSql = "INSERT OR REPLACE INTO no_audio_tracks (file_path, size_bytes, last_modified_ticks) VALUES (?, ?, ?)";
    const string UpsertDeviceProfileSql = "INSERT OR REPLACE INTO device_profiles (device_key, json, updated_utc_ms) VALUES (?, ?, ?)";
    const string UpsertMetaSql = "INSERT OR REPLACE INTO meta (key, value) VALUES (?, ?)";

    static readonly object sharedLock = new();
    static SqliteLibraryIndexStore? sharedInstance;
    static Context? sharedAppContext;

    static readonly JsonSerializerOptions MigrationJsonOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    readonly SemaphoreSlim writeGate = new(1, 1);
    volatile bool legacyJsonMigrationChecked;

    /// <summary>
    /// Initializes a new <see cref="SqliteLibraryIndexStore"/> bound to the application context.
    /// </summary>
    public SqliteLibraryIndexStore(Context context)
        : base(ResolveAppContext(context), DbName, null, DbVersion) {
    }

    /// <summary>
    /// Returns the process-wide singleton <see cref="SqliteLibraryIndexStore"/> per <see cref="Context.ApplicationContext"/>.
    /// </summary>
    public static SqliteLibraryIndexStore GetShared(Context context) {
        Context appCtx = ResolveAppContext(context);
        lock (sharedLock) {
            if (sharedInstance == null || !ReferenceEquals(sharedAppContext, appCtx)) {
                sharedAppContext = appCtx;
                sharedInstance = new SqliteLibraryIndexStore(appCtx);
            }
            return sharedInstance;
        }
    }

    static Context ResolveAppContext(Context? context) {
        Context fallback = Android.App.Application.Context;
        if (context == null) {
            return fallback;
        }
        return context.ApplicationContext ?? context;
    }

    /// <summary>
    /// Enables Write-Ahead Logging (WAL) before opening the database connection.
    /// </summary>
    public override void OnConfigure(SQLiteDatabase? db) {
        base.OnConfigure(db);
        db?.EnableWriteAheadLogging();
    }

    /// <summary>
    /// Applies performance and concurrency pragmas whenever the SQLite database is opened.
    /// </summary>
    public override void OnOpen(SQLiteDatabase? db) {
        base.OnOpen(db);
        if (db == null) {
            return;
        }
        ExecutePragma(db, "PRAGMA synchronous=NORMAL;");
        ExecutePragma(db, "PRAGMA busy_timeout=5000;");
        ExecutePragma(db, "PRAGMA foreign_keys=ON;");
        if (!db.IsReadOnly) {
            EnsureLastModifiedTicksColumn(db);
        }
    }

    /// <summary>
    /// Creates all relational tables, secondary indexes, and the FTS4 virtual search table.
    /// </summary>
    public override void OnCreate(SQLiteDatabase? db) {
        if (db == null) {
            return;
        }
        EnsureSchema(db);
    }

    /// <summary>
    /// Ensures schema forward-compatibility on database version upgrades.
    /// </summary>
    public override void OnUpgrade(SQLiteDatabase? db, int oldVersion, int newVersion) {
        if (db == null) {
            return;
        }
        EnsureSchema(db);
        if (oldVersion < 2) {
            EnsureLastModifiedTicksColumn(db);
            NormalizeLegacyTrackTimestampsV1(db);
            RebuildFtsTableV2(db);
        }
    }

    static void ExecutePragma(SQLiteDatabase db, string sql) {
        try {
            using ICursor? c = db.RawQuery(sql, null);
            c?.MoveToFirst();
        } catch (Exception ex) {
            AppLogger.Warn($"SqliteLibraryIndexStore PRAGMA failed ({sql}): {ex.Message}");
        }
    }

    static void EnsureSchema(SQLiteDatabase db) {
        db.ExecSQL(@"
CREATE TABLE IF NOT EXISTS tracks (
    uri TEXT PRIMARY KEY,
    id TEXT NOT NULL,
    file_path TEXT NOT NULL,
    title TEXT NOT NULL,
    artist TEXT,
    album_artist TEXT,
    album TEXT,
    codec TEXT NOT NULL,
    format_badge TEXT,
    audio_badge TEXT,
    sample_rate INTEGER,
    bits_per_sample INTEGER,
    channels INTEGER,
    duration_ms INTEGER,
    size_bytes INTEGER,
    last_modified_utc_ms INTEGER,
    last_modified_ticks INTEGER NOT NULL DEFAULT 0,
    album_id INTEGER,
    track_number INTEGER,
    disc_number INTEGER,
    is_video INTEGER,
    is_spatial INTEGER,
    has_atmos INTEGER,
    is_lossless INTEGER,
    has_embedded_tags INTEGER,
    variant_group_key TEXT,
    folder_path TEXT,
    folder_name TEXT
)");
        EnsureLastModifiedTicksColumn(db);
        db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_tracks_folder ON tracks(folder_path)");
        db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_tracks_video_title ON tracks(is_video, title)");
        db.ExecSQL("CREATE INDEX IF NOT EXISTS idx_tracks_variant ON tracks(variant_group_key)");
        db.ExecSQL("CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts4(title, artist, album, folder_path, tokenize=simple)");
        db.ExecSQL("CREATE TABLE IF NOT EXISTS no_audio_tracks (file_path TEXT PRIMARY KEY, size_bytes INTEGER, last_modified_ticks INTEGER)");
        db.ExecSQL("CREATE TABLE IF NOT EXISTS device_profiles (device_key TEXT PRIMARY KEY, json TEXT NOT NULL, updated_utc_ms INTEGER NOT NULL)");
        db.ExecSQL("CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
    }

    static void EnsureLastModifiedTicksColumn(SQLiteDatabase db) {
        bool hasColumn = false;
        using (ICursor? cursor = db.RawQuery("PRAGMA table_info(tracks)", null)) {
            if (cursor != null) {
                int nameIdx = cursor.GetColumnIndex("name");
                while (cursor.MoveToNext()) {
                    string colName = nameIdx >= 0 ? GetStringOrEmpty(cursor, nameIdx) : GetStringOrEmpty(cursor, 1);
                    if (string.Equals(colName, "last_modified_ticks", StringComparison.OrdinalIgnoreCase)) {
                        hasColumn = true;
                        break;
                    }
                }
            }
        }
        if (!hasColumn) {
            db.ExecSQL("ALTER TABLE tracks ADD COLUMN last_modified_ticks INTEGER NOT NULL DEFAULT 0");
        }
    }

    static void NormalizeLegacyTrackTimestampsV1(SQLiteDatabase db) {
        long epochTicks = DateTimeOffset.UnixEpoch.Ticks;
        db.ExecSQL(
            $"UPDATE tracks SET last_modified_ticks = last_modified_utc_ms, last_modified_utc_ms = (last_modified_utc_ms - {epochTicks}) / {TimeSpan.TicksPerMillisecond} " +
            $"WHERE last_modified_ticks = 0 AND last_modified_utc_ms >= {epochTicks}");
        db.ExecSQL(
            $"UPDATE tracks SET last_modified_utc_ms = {MaxUnixTimeMs} WHERE last_modified_utc_ms > {MaxUnixTimeMs}");
    }

    static void RebuildFtsTableV2(SQLiteDatabase db) {
        db.ExecSQL("DROP TABLE IF EXISTS tracks_fts");
        db.ExecSQL("CREATE VIRTUAL TABLE IF NOT EXISTS tracks_fts USING fts4(title, artist, album, folder_path, tokenize=simple)");
        db.ExecSQL(
            "INSERT INTO tracks_fts (docid, title, artist, album, folder_path) " +
            "SELECT rowid, COALESCE(title, ''), COALESCE(artist, ''), COALESCE(album, ''), COALESCE(folder_path, '') FROM tracks");
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db != null) {
                    EnsureSchema(db);
                }
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpsertTracksAsync(IReadOnlyList<LibraryTrackRecord> tracks, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (tracks == null || tracks.Count == 0) {
            return;
        }
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                UpsertTrackRecordsInChunks(db, tracks, ct);
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveByUriAsync(string uri, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(uri)) {
            return;
        }
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                db.BeginTransaction();
                try {
                    long? existingRowId = LookupTrackRowId(db, uri);
                    if (existingRowId.HasValue) {
                        using SQLiteStatement delFtsStmt = db.CompileStatement(DeleteFtsByDocIdSql);
                        delFtsStmt.BindLong(1, existingRowId.Value);
                        delFtsStmt.ExecuteUpdateDelete();
                    }
                    db.Delete("tracks", "uri = ?", [uri]);
                    db.SetTransactionSuccessful();
                } finally {
                    db.EndTransaction();
                }
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LibraryTrackRecord>> QueryTracksAsync(
        string? searchText = null,
        bool? isVideo = null,
        int limit = 500,
        int offset = 0,
        CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) {
            return Array.Empty<LibraryTrackRecord>();
        }
        int safeOffset = offset < 0 ? 0 : offset;

        return await Task.Run<IReadOnlyList<LibraryTrackRecord>>(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            if (db == null) {
                return Array.Empty<LibraryTrackRecord>();
            }
            if (string.IsNullOrWhiteSpace(searchText)) {
                return QueryTracksWithoutSearch(db, isVideo, limit, safeOffset, ct);
            }

            string trimmed = searchText.Trim();
            if (TryBuildFtsPrefixQuery(trimmed, out string ftsQuery)) {
                try {
                    return QueryTracksWithFts(db, ftsQuery, isVideo, limit, safeOffset, ct);
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception ex) {
                    AppLogger.Warn($"SqliteLibraryIndexStore FTS query fallback to LIKE: {ex.Message}");
                }
            }
            return QueryTracksWithLike(db, trimmed, isVideo, limit, safeOffset, ct);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> GetDeviceProfileJsonAsync(string deviceKey, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(deviceKey)) {
            return null;
        }
        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            if (db == null) {
                return null;
            }
            using ICursor? cursor = db.RawQuery(
                "SELECT json FROM device_profiles WHERE device_key = ? LIMIT 1",
                [deviceKey]);
            if (cursor != null && cursor.MoveToFirst()) {
                ct.ThrowIfCancellationRequested();
                return cursor.IsNull(0) ? null : cursor.GetString(0);
            }
            return null;
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SaveDeviceProfileJsonAsync(string deviceKey, string json, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(deviceKey)) {
            return;
        }
        string safeJson = json ?? "{}";
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                db.BeginTransaction();
                try {
                    using SQLiteStatement stmt = db.CompileStatement(UpsertDeviceProfileSql);
                    stmt.BindString(1, deviceKey);
                    stmt.BindString(2, safeJson);
                    stmt.BindLong(3, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    stmt.ExecuteInsert();
                    db.SetTransactionSuccessful();
                } finally {
                    db.EndTransaction();
                }
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Loads all indexed tracks from SQLite into Android <see cref="LibraryTrackItem"/> models.
    /// </summary>
    public async Task<List<LibraryTrackItem>> LoadSnapshotTracksAsync(CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            List<LibraryTrackItem> results = [];
            if (db == null) {
                return results;
            }
            const string sql = @"
SELECT uri, file_path, title, artist, album_artist, album, codec, format_badge, audio_badge,
       channels, duration_ms, size_bytes, last_modified_utc_ms, last_modified_ticks, album_id, track_number,
       disc_number, is_video, is_spatial, has_atmos, has_embedded_tags, folder_path, folder_name
FROM tracks";
            using ICursor? cursor = db.RawQuery(sql, null);
            if (cursor == null) {
                return results;
            }
            while (cursor.MoveToNext()) {
                ct.ThrowIfCancellationRequested();
                string uri = GetStringOrEmpty(cursor, 0);
                string filePath = GetStringOrEmpty(cursor, 1);
                string codec = GetStringOrEmpty(cursor, 6);
                string formatBadge = GetStringOrEmpty(cursor, 7);
                bool hasContentScheme = !string.IsNullOrEmpty(uri)
                    && (uri.Contains("://", StringComparison.Ordinal) || !string.Equals(uri, filePath, StringComparison.Ordinal));
                long rawUnixMs = GetLongOrDefault(cursor, 12);
                long rawTicks = GetLongOrDefault(cursor, 13);

                results.Add(new LibraryTrackItem {
                    FilePath = filePath,
                    ContentUriString = hasContentScheme ? uri : string.Empty,
                    Title = GetStringOrEmpty(cursor, 2),
                    Artist = GetStringOrEmpty(cursor, 3),
                    AlbumArtist = GetStringOrEmpty(cursor, 4),
                    Album = GetStringOrEmpty(cursor, 5),
                    FormatBadge = !string.IsNullOrEmpty(formatBadge) ? formatBadge : codec,
                    AudioBadge = GetStringOrEmpty(cursor, 8),
                    ChannelCount = GetIntOrDefault(cursor, 9),
                    DurationMs = GetLongOrDefault(cursor, 10),
                    FileSizeBytes = GetLongOrDefault(cursor, 11),
                    LastModifiedTicks = rawTicks > 0 ? rawTicks : UnixMsToUtcTicks(rawUnixMs),
                    AlbumId = GetLongOrDefault(cursor, 14),
                    TrackNumber = GetIntOrDefault(cursor, 15),
                    DiscNumber = GetIntOrDefault(cursor, 16),
                    IsVideo = GetIntOrDefault(cursor, 17) != 0,
                    IsSpatial = GetIntOrDefault(cursor, 18) != 0 || GetIntOrDefault(cursor, 19) != 0,
                    HasEmbeddedMusicTags = GetIntOrDefault(cursor, 20) != 0,
                    FolderPath = GetStringOrEmpty(cursor, 21),
                    FolderName = GetStringOrEmpty(cursor, 22)
                });
            }
            return results;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Atomically replaces persisted library tracks, negative no-audio cache entries, and scan timestamp.
    /// </summary>
    public async Task SaveSnapshotAsync(
        IReadOnlyList<LibraryTrackItem> tracks,
        IReadOnlyDictionary<string, (long Size, long ModTicks)> noAudioTracks,
        DateTime scannedAtUtc,
        CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                SaveSnapshotInternal(db, tracks, noAudioTracks, scannedAtUtc, ct);
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Loads cached file paths known to contain no playable audio streams.
    /// </summary>
    public async Task<Dictionary<string, (long Size, long ModTicks)>> LoadNoAudioTracksAsync(CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            Dictionary<string, (long Size, long ModTicks)> map = new(StringComparer.OrdinalIgnoreCase);
            if (db == null) {
                return map;
            }
            using ICursor? cursor = db.RawQuery(
                "SELECT file_path, size_bytes, last_modified_ticks FROM no_audio_tracks",
                null);
            if (cursor == null) {
                return map;
            }
            while (cursor.MoveToNext()) {
                ct.ThrowIfCancellationRequested();
                string filePath = GetStringOrEmpty(cursor, 0);
                if (!string.IsNullOrEmpty(filePath)) {
                    map[filePath] = (GetLongOrDefault(cursor, 1), GetLongOrDefault(cursor, 2));
                }
            }
            return map;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the UTC timestamp of the last persisted library snapshot, or <c>null</c> if never scanned.
    /// </summary>
    public async Task<DateTime?> GetLastScannedAtUtcAsync(CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return await Task.Run<DateTime?>(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            if (db == null) {
                return null;
            }
            string? rawMs = GetMetaValue(db, MetaLastScannedAtUtcMs);
            if (!string.IsNullOrEmpty(rawMs)
                && long.TryParse(rawMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out long utcMs)
                && utcMs > 0) {
                long clampedMs = utcMs > MaxUnixTimeMs ? MaxUnixTimeMs : utcMs;
                return DateTimeOffset.FromUnixTimeMilliseconds(clampedMs).UtcDateTime;
            }
            string? rawTicks = GetMetaValue(db, MetaScannedAtUtcTicks);
            if (!string.IsNullOrEmpty(rawTicks)
                && long.TryParse(rawTicks, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks)
                && ticks > 0 && ticks <= DateTime.MaxValue.Ticks) {
                return new DateTime(ticks, DateTimeKind.Utc);
            }
            return null;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Idempotently migrates legacy <c>library_cache_v5.json</c> snapshot data into SQLite.
    /// </summary>
    public async Task MigrateLegacyJsonCacheIfNeededAsync(string jsonPath, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (legacyJsonMigrationChecked || string.IsNullOrWhiteSpace(jsonPath)) {
            return;
        }
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            if (legacyJsonMigrationChecked) {
                return;
            }
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                if (string.Equals(GetMetaValue(db, MetaMigratedV5Json), "1", StringComparison.Ordinal)) {
                    legacyJsonMigrationChecked = true;
                    return;
                }
                if (GetTrackRowCount(db) > 0) {
                    SetMetaValue(db, MetaMigratedV5Json, "1");
                    legacyJsonMigrationChecked = true;
                    return;
                }
                if (!File.Exists(jsonPath)) {
                    SetMetaValue(db, MetaMigratedV5Json, "1");
                    legacyJsonMigrationChecked = true;
                    return;
                }

                string json;
                try {
                    json = File.ReadAllText(jsonPath);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    AppLogger.Warn($"SqliteLibraryIndexStore failed reading legacy cache {jsonPath}: {ex.Message}");
                    return;
                }

                LegacyDiskLibraryCache? legacy;
                try {
                    legacy = JsonSerializer.Deserialize<LegacyDiskLibraryCache>(json, MigrationJsonOptions);
                } catch (JsonException jex) {
                    AppLogger.Warn($"SqliteLibraryIndexStore corrupt legacy v5 cache ignored: {jex.Message}");
                    SetMetaValue(db, MetaMigratedV5Json, "1");
                    legacyJsonMigrationChecked = true;
                    return;
                }

                List<LibraryTrackItem> tracks = legacy?.Tracks ?? [];
                Dictionary<string, (long Size, long ModTicks)> noAudio = new(StringComparer.OrdinalIgnoreCase);
                if (legacy?.NoAudioTracks != null) {
                    for (int i = 0; i < legacy.NoAudioTracks.Count; i++) {
                        LegacyNoAudioTrackEntry entry = legacy.NoAudioTracks[i];
                        if (entry != null && !string.IsNullOrEmpty(entry.FilePath)) {
                            noAudio[entry.FilePath] = (entry.FileSizeBytes, entry.LastModifiedTicks);
                        }
                    }
                }
                if (legacy == null || (tracks.Count == 0 && noAudio.Count == 0)) {
                    SetMetaValue(db, MetaMigratedV5Json, "1");
                    legacyJsonMigrationChecked = true;
                    return;
                }

                DateTime scannedAt = legacy.ScannedAtUtc != default
                    ? (legacy.ScannedAtUtc.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(legacy.ScannedAtUtc, DateTimeKind.Utc)
                        : legacy.ScannedAtUtc.ToUniversalTime())
                    : DateTime.UtcNow;

                SaveSnapshotInternal(db, tracks, noAudio, scannedAt, ct);
                SetMetaValue(db, MetaMigratedV5Json, "1");
                legacyJsonMigrationChecked = true;
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Idempotently migrates legacy JSON array device profile preferences into the <c>device_profiles</c> table.
    /// </summary>
    public async Task MigrateLegacyDeviceProfilesAsync(string deviceProfilesJson, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                if (string.Equals(GetMetaValue(db, MetaMigratedDeviceProfilesV1), "1", StringComparison.Ordinal)) {
                    return;
                }
                if (string.IsNullOrWhiteSpace(deviceProfilesJson)) {
                    SetMetaValue(db, MetaMigratedDeviceProfilesV1, "1");
                    return;
                }

                List<(string Key, string Json)> items = [];
                try {
                    using JsonDocument doc = JsonDocument.Parse(deviceProfilesJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array) {
                        foreach (JsonElement elem in doc.RootElement.EnumerateArray()) {
                            ct.ThrowIfCancellationRequested();
                            if (elem.ValueKind != JsonValueKind.Object) {
                                continue;
                            }
                            string? key = ExtractDeviceKey(elem);
                            if (!string.IsNullOrWhiteSpace(key)) {
                                items.Add((key, elem.GetRawText()));
                            }
                        }
                    }
                } catch (JsonException jex) {
                    AppLogger.Warn($"SqliteLibraryIndexStore corrupt legacy device profiles ignored: {jex.Message}");
                    SetMetaValue(db, MetaMigratedDeviceProfilesV1, "1");
                    return;
                }

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int offset = 0; offset < items.Count; offset += BatchChunkSize) {
                    ct.ThrowIfCancellationRequested();
                    int end = Math.Min(offset + BatchChunkSize, items.Count);
                    db.BeginTransaction();
                    try {
                        using SQLiteStatement stmt = db.CompileStatement(UpsertDeviceProfileSql);
                        for (int i = offset; i < end; i++) {
                            ct.ThrowIfCancellationRequested();
                            stmt.ClearBindings();
                            stmt.BindString(1, items[i].Key);
                            stmt.BindString(2, items[i].Json);
                            stmt.BindLong(3, nowMs);
                            stmt.ExecuteInsert();
                        }
                        db.SetTransactionSuccessful();
                    } finally {
                        db.EndTransaction();
                    }
                }

                SetMetaValue(db, MetaMigratedDeviceProfilesV1, "1");
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Deletes a persisted device audio profile by <paramref name="deviceKey"/>.
    /// </summary>
    public async Task DeleteDeviceProfileAsync(string deviceKey, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(deviceKey)) {
            return;
        }
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                SQLiteDatabase? db = WritableDatabase;
                if (db == null) {
                    return;
                }
                db.BeginTransaction();
                try {
                    db.Delete("device_profiles", "device_key = ?", [deviceKey]);
                    db.SetTransactionSuccessful();
                } finally {
                    db.EndTransaction();
                }
            }, ct).ConfigureAwait(false);
        } finally {
            writeGate.Release();
        }
    }

    /// <summary>
    /// Retrieves all persisted device profile JSON blobs ordered by most recently updated.
    /// </summary>
    public async Task<List<string>> GetAllDeviceProfilesJsonAsync(CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();
            SQLiteDatabase? db = ReadableDatabase;
            List<string> results = [];
            if (db == null) {
                return results;
            }
            using ICursor? cursor = db.RawQuery(
                "SELECT json FROM device_profiles ORDER BY updated_utc_ms DESC",
                null);
            if (cursor == null) {
                return results;
            }
            while (cursor.MoveToNext()) {
                ct.ThrowIfCancellationRequested();
                string? json = cursor.IsNull(0) ? null : cursor.GetString(0);
                if (!string.IsNullOrWhiteSpace(json)) {
                    results.Add(json);
                }
            }
            return results;
        }, ct).ConfigureAwait(false);
    }

    static void UpsertTrackRecordsInChunks(SQLiteDatabase db, IReadOnlyList<LibraryTrackRecord> tracks, CancellationToken ct) {
        for (int offset = 0; offset < tracks.Count; offset += BatchChunkSize) {
            ct.ThrowIfCancellationRequested();
            int end = Math.Min(offset + BatchChunkSize, tracks.Count);
            db.BeginTransaction();
            try {
                using SQLiteStatement trackStmt = db.CompileStatement(UpsertTrackSql);
                using SQLiteStatement delFtsStmt = db.CompileStatement(DeleteFtsByDocIdSql);
                using SQLiteStatement insFtsStmt = db.CompileStatement(InsertFtsLastRowIdSql);

                for (int i = offset; i < end; i++) {
                    ct.ThrowIfCancellationRequested();
                    LibraryTrackRecord? track = tracks[i];
                    if (track == null) {
                        continue;
                    }
                    string uri = !string.IsNullOrEmpty(track.Uri) ? track.Uri : track.Id;
                    if (string.IsNullOrEmpty(uri)) {
                        continue;
                    }
                    string id = !string.IsNullOrEmpty(track.Id) ? track.Id : uri;
                    string filePath = ResolveFilePathFromUri(uri);
                    string title = track.Title ?? string.Empty;
                    string codec = track.Codec ?? string.Empty;
                    long durationMs = (long)Math.Round(track.DurationSeconds * 1000.0);
                    string folderName = ResolveFolderName(track.FolderPath);
                    long unixMs = SafeUnixMsToUnixMs(track.LastModifiedUtcMs);
                    long rawTicks = UnixMsToUtcTicks(unixMs);

                    long? existingRowId = LookupTrackRowId(db, uri);
                    if (existingRowId.HasValue) {
                        delFtsStmt.ClearBindings();
                        delFtsStmt.BindLong(1, existingRowId.Value);
                        delFtsStmt.ExecuteUpdateDelete();
                    }

                    trackStmt.ClearBindings();
                    trackStmt.BindString(1, uri);
                    trackStmt.BindString(2, id);
                    trackStmt.BindString(3, filePath);
                    trackStmt.BindString(4, title);
                    BindStringOrNull(trackStmt, 5, track.Artist);
                    trackStmt.BindNull(6); // album_artist
                    BindStringOrNull(trackStmt, 7, track.Album);
                    trackStmt.BindString(8, codec);
                    trackStmt.BindString(9, codec);
                    trackStmt.BindNull(10); // audio_badge
                    trackStmt.BindLong(11, track.SampleRate);
                    trackStmt.BindLong(12, track.BitsPerSample);
                    trackStmt.BindLong(13, track.Channels);
                    trackStmt.BindLong(14, durationMs);
                    trackStmt.BindLong(15, track.SizeBytes);
                    trackStmt.BindLong(16, unixMs);
                    trackStmt.BindLong(17, rawTicks);
                    trackStmt.BindLong(18, 0); // album_id
                    trackStmt.BindLong(19, 0); // track_number
                    trackStmt.BindLong(20, 0); // disc_number
                    trackStmt.BindLong(21, track.IsVideo ? 1L : 0L);
                    trackStmt.BindLong(22, track.HasAtmos ? 1L : 0L);
                    trackStmt.BindLong(23, track.HasAtmos ? 1L : 0L);
                    trackStmt.BindLong(24, track.IsLossless ? 1L : 0L);
                    trackStmt.BindLong(25, 0); // has_embedded_tags
                    BindStringOrNull(trackStmt, 26, track.VariantGroupKey);
                    BindStringOrNull(trackStmt, 27, track.FolderPath);
                    trackStmt.BindString(28, folderName);
                    trackStmt.ExecuteInsert();

                    InsertFtsForLastInsertedTrack(insFtsStmt, title, track.Artist, track.Album, track.FolderPath);
                }

                db.SetTransactionSuccessful();
            } finally {
                db.EndTransaction();
            }
        }
    }

    static void SaveSnapshotInternal(
        SQLiteDatabase db,
        IReadOnlyList<LibraryTrackItem>? tracks,
        IReadOnlyDictionary<string, (long Size, long ModTicks)>? noAudioTracks,
        DateTime scannedAtUtc,
        CancellationToken ct) {
        db.BeginTransaction();
        try {
            db.Delete("tracks", null, null);
            db.Delete("tracks_fts", null, null);
            db.Delete("no_audio_tracks", null, null);

            if (tracks != null && tracks.Count > 0) {
                using SQLiteStatement trackStmt = db.CompileStatement(UpsertTrackSql);
                using SQLiteStatement insFtsStmt = db.CompileStatement(InsertFtsLastRowIdSql);

                for (int i = 0; i < tracks.Count; i++) {
                    ct.ThrowIfCancellationRequested();
                    LibraryTrackItem? item = tracks[i];
                    if (item == null) {
                        continue;
                    }
                    string uri = !string.IsNullOrEmpty(item.ContentUriString) ? item.ContentUriString : item.FilePath;
                    if (string.IsNullOrEmpty(uri)) {
                        continue;
                    }
                    string id = !string.IsNullOrEmpty(item.CacheKey) ? item.CacheKey : uri;
                    string filePath = item.FilePath ?? string.Empty;
                    string title = item.Title ?? string.Empty;
                    string codec = item.FormatBadge ?? string.Empty;
                    bool hasAtmos = item.IsSpatial
                        || (!string.IsNullOrEmpty(item.AudioBadge) && item.AudioBadge.Contains("ATMOS", StringComparison.OrdinalIgnoreCase));
                    bool isLossless = codec is "FLAC" or "WAV" or "CAF" or "LAF" or "ALAC" or "MLP"
                        || (!string.IsNullOrEmpty(item.AudioBadge) && item.AudioBadge.Contains("TRUEHD", StringComparison.OrdinalIgnoreCase));
                    long rawTicks = item.LastModifiedTicks > 0 ? item.LastModifiedTicks : 0L;
                    long unixMs = UtcTicksToUnixMs(rawTicks);

                    trackStmt.ClearBindings();
                    trackStmt.BindString(1, uri);
                    trackStmt.BindString(2, id);
                    trackStmt.BindString(3, filePath);
                    trackStmt.BindString(4, title);
                    trackStmt.BindString(5, item.Artist ?? string.Empty);
                    trackStmt.BindString(6, item.AlbumArtist ?? string.Empty);
                    trackStmt.BindString(7, item.Album ?? string.Empty);
                    trackStmt.BindString(8, codec);
                    trackStmt.BindString(9, codec);
                    trackStmt.BindString(10, item.AudioBadge ?? string.Empty);
                    trackStmt.BindLong(11, 0); // sample_rate
                    trackStmt.BindLong(12, 0); // bits_per_sample
                    trackStmt.BindLong(13, item.ChannelCount);
                    trackStmt.BindLong(14, item.DurationMs);
                    trackStmt.BindLong(15, item.FileSizeBytes);
                    trackStmt.BindLong(16, unixMs);
                    trackStmt.BindLong(17, rawTicks);
                    trackStmt.BindLong(18, item.AlbumId);
                    trackStmt.BindLong(19, item.TrackNumber);
                    trackStmt.BindLong(20, item.DiscNumber);
                    trackStmt.BindLong(21, item.IsVideo ? 1L : 0L);
                    trackStmt.BindLong(22, item.IsSpatial ? 1L : 0L);
                    trackStmt.BindLong(23, hasAtmos ? 1L : 0L);
                    trackStmt.BindLong(24, isLossless ? 1L : 0L);
                    trackStmt.BindLong(25, item.HasEmbeddedMusicTags ? 1L : 0L);
                    trackStmt.BindString(26, item.VariantGroupKey ?? string.Empty);
                    trackStmt.BindString(27, item.FolderPath ?? string.Empty);
                    trackStmt.BindString(28, item.FolderName ?? string.Empty);
                    trackStmt.ExecuteInsert();

                    InsertFtsForLastInsertedTrack(insFtsStmt, title, item.Artist, item.Album, item.FolderPath);
                }
            }

            if (noAudioTracks != null && noAudioTracks.Count > 0) {
                using SQLiteStatement stmt = db.CompileStatement(InsertNoAudioSql);
                foreach (KeyValuePair<string, (long Size, long ModTicks)> kv in noAudioTracks) {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(kv.Key)) {
                        continue;
                    }
                    stmt.ClearBindings();
                    stmt.BindString(1, kv.Key);
                    stmt.BindLong(2, kv.Value.Size);
                    stmt.BindLong(3, kv.Value.ModTicks);
                    stmt.ExecuteInsert();
                }
            }

            DateTime utc = scannedAtUtc.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(scannedAtUtc, DateTimeKind.Utc)
                : scannedAtUtc.ToUniversalTime();
            long scannedUtcMs = UtcTicksToUnixMs(utc.Ticks);
            UpsertMetaInTransaction(db, MetaLastScannedAtUtcMs, scannedUtcMs.ToString(CultureInfo.InvariantCulture));
            UpsertMetaInTransaction(db, MetaScannedAtUtcTicks, utc.Ticks.ToString(CultureInfo.InvariantCulture));

            db.SetTransactionSuccessful();
        } finally {
            db.EndTransaction();
        }
    }

    static void InsertFtsForLastInsertedTrack(
        SQLiteStatement insFtsStmt,
        string? title,
        string? artist,
        string? album,
        string? folderPath) {
        insFtsStmt.ClearBindings();
        insFtsStmt.BindString(1, title ?? string.Empty);
        insFtsStmt.BindString(2, artist ?? string.Empty);
        insFtsStmt.BindString(3, album ?? string.Empty);
        insFtsStmt.BindString(4, folderPath ?? string.Empty);
        insFtsStmt.ExecuteInsert();
    }

    static IReadOnlyList<LibraryTrackRecord> QueryTracksWithoutSearch(
        SQLiteDatabase db,
        bool? isVideo,
        int limit,
        int offset,
        CancellationToken ct) {
        StringBuilder sql = new(@"
SELECT uri, id, title, artist, album, codec,
       sample_rate, bits_per_sample, channels, duration_ms,
       size_bytes, last_modified_utc_ms, is_video, has_atmos,
       is_lossless, variant_group_key, folder_path
FROM tracks");
        List<string> args = [];
        if (isVideo.HasValue) {
            sql.Append(" WHERE is_video = ?");
            args.Add(isVideo.Value ? "1" : "0");
        }
        sql.Append(" ORDER BY title COLLATE NOCASE ASC LIMIT ? OFFSET ?");
        args.Add(limit.ToString(CultureInfo.InvariantCulture));
        args.Add(offset.ToString(CultureInfo.InvariantCulture));

        return ExecuteTrackRecordQuery(db, sql.ToString(), args.ToArray(), ct);
    }

    static IReadOnlyList<LibraryTrackRecord> QueryTracksWithFts(
        SQLiteDatabase db,
        string ftsQuery,
        bool? isVideo,
        int limit,
        int offset,
        CancellationToken ct) {
        StringBuilder sql = new(@"
SELECT tracks.uri, tracks.id, tracks.title, tracks.artist, tracks.album, tracks.codec,
       tracks.sample_rate, tracks.bits_per_sample, tracks.channels, tracks.duration_ms,
       tracks.size_bytes, tracks.last_modified_utc_ms, tracks.is_video, tracks.has_atmos,
       tracks.is_lossless, tracks.variant_group_key, tracks.folder_path
FROM tracks
INNER JOIN tracks_fts ON tracks.rowid = tracks_fts.docid
WHERE tracks_fts MATCH ?");
        List<string> args = [ftsQuery];
        if (isVideo.HasValue) {
            sql.Append(" AND tracks.is_video = ?");
            args.Add(isVideo.Value ? "1" : "0");
        }
        sql.Append(" ORDER BY tracks.title COLLATE NOCASE ASC LIMIT ? OFFSET ?");
        args.Add(limit.ToString(CultureInfo.InvariantCulture));
        args.Add(offset.ToString(CultureInfo.InvariantCulture));

        return ExecuteTrackRecordQuery(db, sql.ToString(), args.ToArray(), ct);
    }

    static IReadOnlyList<LibraryTrackRecord> QueryTracksWithLike(
        SQLiteDatabase db,
        string searchText,
        bool? isVideo,
        int limit,
        int offset,
        CancellationToken ct) {
        string pattern = $"%{EscapeLikePattern(searchText)}%";
        StringBuilder sql = new(@"
SELECT uri, id, title, artist, album, codec,
       sample_rate, bits_per_sample, channels, duration_ms,
       size_bytes, last_modified_utc_ms, is_video, has_atmos,
       is_lossless, variant_group_key, folder_path
FROM tracks
WHERE (
    title LIKE ? ESCAPE '\'
    OR IFNULL(artist, '') LIKE ? ESCAPE '\'
    OR IFNULL(album, '') LIKE ? ESCAPE '\'
    OR IFNULL(folder_path, '') LIKE ? ESCAPE '\'
)");
        List<string> args = [pattern, pattern, pattern, pattern];
        if (isVideo.HasValue) {
            sql.Append(" AND is_video = ?");
            args.Add(isVideo.Value ? "1" : "0");
        }
        sql.Append(" ORDER BY title COLLATE NOCASE ASC LIMIT ? OFFSET ?");
        args.Add(limit.ToString(CultureInfo.InvariantCulture));
        args.Add(offset.ToString(CultureInfo.InvariantCulture));

        return ExecuteTrackRecordQuery(db, sql.ToString(), args.ToArray(), ct);
    }

    static IReadOnlyList<LibraryTrackRecord> ExecuteTrackRecordQuery(
        SQLiteDatabase db,
        string sql,
        string[] args,
        CancellationToken ct) {
        List<LibraryTrackRecord> results = [];
        using ICursor? cursor = db.RawQuery(sql, args);
        if (cursor == null) {
            return results;
        }
        while (cursor.MoveToNext()) {
            ct.ThrowIfCancellationRequested();
            string uri = GetStringOrEmpty(cursor, 0);
            string id = GetStringOrEmpty(cursor, 1);
            string title = GetStringOrEmpty(cursor, 2);
            string? artist = GetStringOrNull(cursor, 3);
            string? album = GetStringOrNull(cursor, 4);
            string codec = GetStringOrEmpty(cursor, 5);
            int sampleRate = GetIntOrDefault(cursor, 6);
            int bitsPerSample = GetIntOrDefault(cursor, 7);
            int channels = GetIntOrDefault(cursor, 8);
            long durationMs = GetLongOrDefault(cursor, 9);
            long sizeBytes = GetLongOrDefault(cursor, 10);
            long lastModifiedUtcMs = SafeUnixMsToUnixMs(GetLongOrDefault(cursor, 11));
            bool isVideo = GetIntOrDefault(cursor, 12) != 0;
            bool hasAtmos = GetIntOrDefault(cursor, 13) != 0;
            bool isLossless = GetIntOrDefault(cursor, 14) != 0;
            string? variantGroupKey = GetStringOrNull(cursor, 15);
            string? folderPath = GetStringOrNull(cursor, 16);

            results.Add(new LibraryTrackRecord(
                Id: id,
                Uri: uri,
                Title: title,
                Artist: artist,
                Album: album,
                Codec: codec,
                SampleRate: sampleRate,
                BitsPerSample: bitsPerSample,
                Channels: channels,
                DurationSeconds: durationMs / 1000.0,
                SizeBytes: sizeBytes,
                LastModifiedUtcMs: lastModifiedUtcMs,
                IsVideo: isVideo,
                HasAtmos: hasAtmos,
                IsLossless: isLossless,
                VariantGroupKey: variantGroupKey,
                FolderPath: folderPath));
        }
        return results;
    }

    static bool TryBuildFtsPrefixQuery(string trimmed, out string ftsQuery) {
        ftsQuery = string.Empty;
        if (string.IsNullOrEmpty(trimmed)) {
            return false;
        }
        List<string> tokens = [];
        StringBuilder current = new();
        for (int i = 0; i < trimmed.Length; i++) {
            char ch = trimmed[i];
            if (IsAsciiFtsTokenChar(ch)) {
                current.Append(ch);
            } else if (char.IsWhiteSpace(ch)) {
                if (current.Length > 0) {
                    tokens.Add(current.ToString() + "*");
                    current.Clear();
                }
            } else {
                // Non-ASCII or punctuation present: prefer LIKE fallback for diacritics/special chars.
                return false;
            }
        }
        if (current.Length > 0) {
            tokens.Add(current.ToString() + "*");
        }
        if (tokens.Count == 0) {
            return false;
        }
        ftsQuery = string.Join(" ", tokens);
        return true;
    }

    static bool IsAsciiFtsTokenChar(char ch) =>
        (ch >= 'A' && ch <= 'Z')
        || (ch >= 'a' && ch <= 'z')
        || (ch >= '0' && ch <= '9');

    static long UtcTicksToUnixMs(long ticks) {
        if (ticks <= DateTimeOffset.UnixEpoch.Ticks) {
            return 0L;
        }
        long unixMs = (ticks - DateTimeOffset.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
        return unixMs > MaxUnixTimeMs ? MaxUnixTimeMs : unixMs;
    }

    static long UnixMsToUtcTicks(long unixMs) {
        if (unixMs <= 0L) {
            return 0L;
        }
        long clamped = unixMs > MaxUnixTimeMs ? MaxUnixTimeMs : unixMs;
        return DateTimeOffset.FromUnixTimeMilliseconds(clamped).UtcTicks;
    }

    static long SafeUnixMsToUnixMs(long rawUnixMs) {
        if (rawUnixMs <= 0L) {
            return 0L;
        }
        if (rawUnixMs > MaxUnixTimeMs) {
            return rawUnixMs >= DateTimeOffset.UnixEpoch.Ticks
                ? UtcTicksToUnixMs(rawUnixMs)
                : MaxUnixTimeMs;
        }
        return rawUnixMs;
    }

    static long? LookupTrackRowId(SQLiteDatabase db, string uri) {
        using ICursor? cursor = db.RawQuery("SELECT rowid FROM tracks WHERE uri = ? LIMIT 1", [uri]);
        if (cursor != null && cursor.MoveToFirst() && !cursor.IsNull(0)) {
            return cursor.GetLong(0);
        }
        return null;
    }

    static long GetTrackRowCount(SQLiteDatabase db) {
        using ICursor? cursor = db.RawQuery("SELECT COUNT(*) FROM tracks", null);
        if (cursor != null && cursor.MoveToFirst()) {
            return GetLongOrDefault(cursor, 0);
        }
        return 0L;
    }

    static string EscapeLikePattern(string input) => input
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    static string? GetMetaValue(SQLiteDatabase db, string key) {
        using ICursor? cursor = db.RawQuery("SELECT value FROM meta WHERE key = ? LIMIT 1", [key]);
        if (cursor != null && cursor.MoveToFirst()) {
            return cursor.IsNull(0) ? null : cursor.GetString(0);
        }
        return null;
    }

    static void SetMetaValue(SQLiteDatabase db, string key, string value) {
        db.BeginTransaction();
        try {
            UpsertMetaInTransaction(db, key, value);
            db.SetTransactionSuccessful();
        } finally {
            db.EndTransaction();
        }
    }

    static void UpsertMetaInTransaction(SQLiteDatabase db, string key, string value) {
        using SQLiteStatement stmt = db.CompileStatement(UpsertMetaSql);
        stmt.BindString(1, key);
        stmt.BindString(2, value);
        stmt.ExecuteInsert();
    }

    static string? ExtractDeviceKey(JsonElement elem) {
        foreach (JsonProperty prop in elem.EnumerateObject()) {
            if (string.Equals(prop.Name, "DeviceKey", StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String) {
                return prop.Value.GetString();
            }
        }
        return null;
    }

    static void BindStringOrNull(SQLiteStatement stmt, int index, string? value) {
        if (value == null) {
            stmt.BindNull(index);
        } else {
            stmt.BindString(index, value);
        }
    }

    static string ResolveFilePathFromUri(string uri) {
        if (string.IsNullOrEmpty(uri)) {
            return string.Empty;
        }
        if (uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && System.Uri.TryCreate(uri, UriKind.Absolute, out System.Uri? parsed)
            && parsed.IsFile) {
            return parsed.LocalPath;
        }
        return uri;
    }

    static string ResolveFolderName(string? folderPath) {
        if (string.IsNullOrWhiteSpace(folderPath)) {
            return string.Empty;
        }
        string trimmed = folderPath.TrimEnd('/', '\\');
        return trimmed.Length == 0 ? folderPath : Path.GetFileName(trimmed);
    }

    static string GetStringOrEmpty(ICursor cursor, int index) =>
        cursor.IsNull(index) ? string.Empty : (cursor.GetString(index) ?? string.Empty);

    static string? GetStringOrNull(ICursor cursor, int index) =>
        cursor.IsNull(index) ? null : cursor.GetString(index);

    static int GetIntOrDefault(ICursor cursor, int index) =>
        cursor.IsNull(index) ? 0 : cursor.GetInt(index);

    static long GetLongOrDefault(ICursor cursor, int index) =>
        cursor.IsNull(index) ? 0L : cursor.GetLong(index);

    sealed class LegacyNoAudioTrackEntry {
        public string FilePath { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public long LastModifiedTicks { get; set; }
    }

    sealed class LegacyDiskLibraryCache {
        public DateTime ScannedAtUtc { get; set; }
        public List<LibraryTrackItem>? Tracks { get; set; }
        public List<LegacyNoAudioTrackEntry>? NoAudioTracks { get; set; }
    }
}
