using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Android.Content;

using CavernizeAndroid.Language;

using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace CavernizeAndroid.Services;

/// <summary>
/// Evidence-based classification category assigned by Smart Clean v2.
/// </summary>
public enum SmartCleanCategory {
    None = 0,
    SystemSfx = 1,
    MessengersVoice = 2,
    CameraSocialVideo = 3,
    StemsExportsShort = 4,
    UserHiddenFolder = 5
}

/// <summary>
/// Result of evaluating a track against Smart Clean v2 rules and user overrides.
/// </summary>
public readonly record struct SmartCleanResult(
    SmartCleanCategory Category,
    string ReasonKey,
    string ReasonLabel,
    bool IsHidden);

/// <summary>
/// Inspection entry returned by <see cref="MediaLibraryService.GetSmartCleanInspectionList"/> for user review/allowlisting.
/// </summary>
public sealed record SmartCleanInspectionEntry(
    LibraryTrackItem Track,
    SmartCleanCategory Category,
    string ReasonKey,
    string ReasonLabel);

public sealed class LibraryTrackItem {
    public string FilePath { get; set; } = "";
    public string ContentUriString { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public Android.Net.Uri ContentUri {
        get => string.IsNullOrEmpty(ContentUriString) ? null : Android.Net.Uri.Parse(ContentUriString);
        set => ContentUriString = value?.ToString() ?? "";
    }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Album { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string FormatBadge { get; set; } = "";
    public long DurationMs { get; set; }
    public long AlbumId { get; set; }
    public int TrackNumber { get; set; }
    public int DiscNumber { get; set; }
    public bool IsVideo { get; set; }
    public bool HasNoAudioTrack { get; set; }
    public int ChannelCount { get; set; }
    public bool IsSpatial { get; set; }
    public string AudioBadge { get; set; } = "";
    public bool HasEmbeddedMusicTags { get; set; }
    public SmartCleanCategory SmartCleanCategory { get; set; } = SmartCleanCategory.None;
    public string SmartCleanReasonKey { get; set; } = "";
    public bool IsLikelyNonMusic { get; set; }
    public string NonMusicReason { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public long LastModifiedTicks { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSurround => IsSpatial || ChannelCount > 2;

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveAlbumArtist => !string.IsNullOrWhiteSpace(AlbumArtist) ? AlbumArtist : Artist;

    // Key per exact FilePath (or ContentUri under Scoped Storage) so tracks never share wrong covers
    [System.Text.Json.Serialization.JsonIgnore]
    public string CacheKey => !string.IsNullOrEmpty(FilePath) ? FilePath : ContentUriString;

    /// <summary>
    /// Normalized album + artist + title grouping key used for merging format variants (e.g. Atmos + FLAC).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string VariantGroupKey => MediaLibraryService.GetVariantGroupKey(this);
}

public sealed class LibraryMergedTrack {
    public LibraryTrackItem Primary { get; init; }
    public List<LibraryTrackItem> Variants { get; } = [];
    public string CombinedBadgeLabel { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryTrackItem PreferredVariant { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryTrackItem PreferredAtmosVariant { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryTrackItem PreferredSurroundVariant { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryTrackItem PreferredStereoVariant { get; set; }
}

public sealed class LibraryAlbumGroup {
    public string Key { get; init; } = "";
    public string AlbumTitle { get; init; } = "";
    public string Artist { get; init; } = "";
    public long AlbumId { get; init; }
    public string SampleTrackPath { get; init; } = "";
    public Android.Net.Uri SampleContentUri { get; init; }
    public List<LibraryTrackItem> Tracks { get; } = [];
}

public sealed class LibraryArtistGroup {
    public string Artist { get; init; } = "";
    public int AlbumCount { get; set; }
    public List<LibraryTrackItem> Tracks { get; } = [];
}

public sealed class LibraryFolderGroup {
    public string FolderPath { get; init; } = "";
    public string FolderName { get; init; } = "";
    public List<LibraryTrackItem> Tracks { get; } = [];
}

public sealed class MediaLibrarySnapshot {
    public List<LibraryTrackItem> Tracks { get; init; } = [];
    public List<LibraryAlbumGroup> Albums { get; init; } = [];
    public List<LibraryArtistGroup> Artists { get; init; } = [];
    public List<LibraryFolderGroup> Folders { get; init; } = [];
    public DateTime ScannedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Fast hybrid Samsung Music + Poweramp media library indexer featuring direct MP4/FLAC/ID3 tag reading,
/// rule-based non-music clutter classification, directory inclusion/exclusion filtering,
/// and smart multi-format track variant merging (e.g. FLAC + Dolby Atmos of the same album).
/// </summary>
public static partial class MediaLibraryService {
    public static readonly HashSet<string> SupportedAudioExts = new(StringComparer.OrdinalIgnoreCase) {
        ".flac", ".wav", ".mp3", ".m4a", ".aac", ".ogg", ".opus",
        ".ac3", ".eac3", ".ec3", ".thd", ".mlp", ".atmos", ".caf", ".laf", ".mka"
    };

    public static readonly HashSet<string> SupportedVideoExts = new(StringComparer.OrdinalIgnoreCase) {
        ".mkv", ".mp4", ".m4v", ".mov", ".webm", ".ts", ".m2ts"
    };

    public static bool IsSupportedMediaExtension(string ext) =>
        !string.IsNullOrEmpty(ext) && (SupportedAudioExts.Contains(ext) || SupportedVideoExts.Contains(ext));

    static readonly object cacheFileLock = new();
    static readonly SemaphoreSlim scanLock = new(1, 1);
    static readonly Dictionary<string, (long Size, long ModTicks)> cachedNoAudioTracks = new(StringComparer.OrdinalIgnoreCase);
    static MediaLibrarySnapshot cachedSnapshot;

    public static MediaLibrarySnapshot CachedSnapshot => cachedSnapshot;

    const string DiskCacheFileName = "library_cache_v5.json";
    const int MaxNoAudioCacheEntries = 4000;

    [GeneratedRegex(@"^(?:WA-)?(?:PTT|AUD|VID)[-_]\d{8}[-_]WA\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WhatsAppNameRegex();

    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{20,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UuidOrHexHashRegex();

    [GeneratedRegex(@"^(?:Emergency|Nota\s+\d+_W|Entrevista|Grava[cç][aã]o|Voice|Call|Rec|Audio|IMG|VID|Screen_?Recording)[-_ ]\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RecordingPrefixRegex();

    [GeneratedRegex(@"^(?:\d{8}[_-]\d{6}|\d{2}-\d{2}-\d{2}[,_ ]\d{2}-\d{2}|\d{10,13}[_-]|\d{1,5}$|[-+]?\d+\s*[A-G][#b]?$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TimestampOrCodeNameRegex();

    [GeneratedRegex(@"(?:_mdx(?:23c?|B)?|_dereverb|[-_]mvsep|_all_in_ensemble|_(?:vocalslead|vocalsback|instrum|backing\s*vocals|lead\s*vocals|vocals|karaoke|noreverb)$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StemFragmentRegex();

    [GeneratedRegex(@"\s*\((?:feat\.?|ft\.?|with|featuring)\s+[^)]+\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FeaturingClauseRegex();

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex SquareBracketsRegex();

    [GeneratedRegex(@"(?<![a-z0-9])adm(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SpatialNameAdmRegex();

    [GeneratedRegex(@"(?<![a-z0-9])joc(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SpatialNameJocRegex();

    [GeneratedRegex(@"(?:\s*\((?=[^)]*(?:dolby\s*atmos|atmos|spatial(?:\s+audio)?|360\s*ra|360\s*reality\s*audio|lossless|hi-?res|flac|alac|truehd|e-?ac-?3|eac3|joc|adm|binaural|24-?\s*bit|16-?\s*bit|\d{2,3}(?:\.\d)?\s*khz|deluxe(?:\s+edition)?|expanded(?:\s+edition)?|special\s+edition|anniversary(?:\s+edition)?|complete\s+edition|collector'?s?(?:\s+edition)?|super\s+deluxe|remaster(?:ed)?(?:\s+\d{4})?|\d{4}\s+remaster(?:ed)?|apple\s+digital\s+master|explicit|clean))[^)]*\)|\s+-\s+(?:dolby\s*atmos|atmos|spatial(?:\s+audio)?|360\s*ra|lossless|hi-?res|flac|alac|truehd|e-?ac-?3|eac3|deluxe(?:\s+edition)?|remaster(?:ed)?(?:\s+\d{4})?)\s*$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EditionAudioSuffixRegex();

    sealed class NoAudioTrackCacheEntry {
        public string FilePath { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public long LastModifiedTicks { get; set; }
    }

    sealed class DiskLibraryCache {
        public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
        public List<LibraryTrackItem> Tracks { get; set; } = [];
        public List<NoAudioTrackCacheEntry> NoAudioTracks { get; set; } = [];
    }

    public static bool PassesFilter(LibraryTrackItem item, int filterMode) {
        if (item == null) return false;
        return filterMode switch {
            1 => item.IsSurround, // Spatial + Surround (excludes stereo/mono)
            2 => item.IsSpatial,  // Spatial / Atmos / TrueHD / Objects only
            _ => true
        };
    }

    /// <summary>
    /// Filters by media kind: 0 = All, 1 = Music (non-video), 2 = Videos.
    /// </summary>
    public static bool PassesMediaTypeFilter(LibraryTrackItem item, int mediaTypeFilter) {
        if (item == null) return false;
        return mediaTypeFilter switch {
            1 => !item.IsVideo,
            2 => item.IsVideo,
            _ => true
        };
    }

    public static bool PassesFolderFilter(string folderPath, int folderFilterMode, IReadOnlyList<string> selectedFolders) {
        if (folderFilterMode == 0 || selectedFolders == null || selectedFolders.Count == 0) {
            return true;
        }
        string normFolder = (folderPath ?? "").TrimEnd('/');
        bool matchesAny = false;
        for (int i = 0; i < selectedFolders.Count; i++) {
            string sel = (selectedFolders[i] ?? "").TrimEnd('/');
            if (string.IsNullOrEmpty(sel)) continue;
            if (normFolder.Equals(sel, StringComparison.OrdinalIgnoreCase) ||
                normFolder.StartsWith(sel + "/", StringComparison.OrdinalIgnoreCase)) {
                matchesAny = true;
                break;
            }
        }
        return folderFilterMode switch {
            1 => !matchesAny, // All except selected
            2 => matchesAny,  // Only selected
            _ => true
        };
    }

    public static bool PassesAllFilters(
        LibraryTrackItem item,
        int spatialFilterMode,
        bool hideNonMusic,
        int folderFilterMode,
        IReadOnlyList<string> selectedFolders) {
        if (item == null) return false;
        if (!PassesFilter(item, spatialFilterMode)) return false;
        if (hideNonMusic && item.IsLikelyNonMusic) return false;
        if (!PassesFolderFilter(item.FolderPath, folderFilterMode, selectedFolders)) return false;
        return true;
    }

    /// <summary>
    /// Applies spatial, media type, Smart Clean v2, hidden-folder, and directory filters from <paramref name="store"/>.
    /// </summary>
    public static bool PassesAllFilters(
        LibraryTrackItem item,
        AppSettingsStore store,
        IReadOnlyList<string> selectedFoldersOverride = null) {
        if (item == null) return false;
        if (store == null) {
            return !IsHiddenBySmartClean(item, null);
        }
        SmartCleanRuleSnapshot rules = SmartCleanRuleSnapshot.FromStore(store);
        IReadOnlyList<string> selectedFolders = selectedFoldersOverride ?? store.GetLibraryFilterFolders();
        return PassesAllFiltersInternal(item, store.LibraryFilterMode, store.LibraryMediaTypeFilter, store.LibraryHideNonMusic,
            store.LibraryFolderFilterMode, selectedFolders, rules);
    }

    /// <summary>
    /// Filters a sequence of tracks in one pass against all <paramref name="store"/> criteria without repeated prefs deserialization.
    /// </summary>
    public static List<LibraryTrackItem> FilterTracks(IEnumerable<LibraryTrackItem> tracks, AppSettingsStore store) {
        if (tracks == null) return [];
        if (store == null) {
            SmartCleanRuleSnapshot defaultRules = SmartCleanRuleSnapshot.FromStore(null);
            return tracks.Where(t => t != null && !ClassifySmartCleanInternal(t, defaultRules).IsHidden).ToList();
        }
        int spatialMode = Math.Clamp(store.LibraryFilterMode, 0, 2);
        int mediaType = store.LibraryMediaTypeFilter;
        bool hideNoise = store.LibraryHideNonMusic;
        int folderMode = store.LibraryFolderFilterMode;
        List<string> selectedFolders = store.GetLibraryFilterFolders();
        SmartCleanRuleSnapshot rules = SmartCleanRuleSnapshot.FromStore(store);
        List<LibraryTrackItem> result = [];
        foreach (LibraryTrackItem t in tracks) {
            if (PassesAllFiltersInternal(t, spatialMode, mediaType, hideNoise, folderMode, selectedFolders, rules)) {
                result.Add(t);
            }
        }
        return result;
    }

    static bool PassesAllFiltersInternal(
        LibraryTrackItem item,
        int spatialFilterMode,
        int mediaTypeFilter,
        bool hideNonMusic,
        int folderFilterMode,
        IReadOnlyList<string> selectedFolders,
        SmartCleanRuleSnapshot rules) {
        if (item == null) return false;
        if (!PassesFilter(item, spatialFilterMode)) return false;
        if (!PassesMediaTypeFilter(item, mediaTypeFilter)) return false;
        SmartCleanResult sc = ClassifySmartCleanInternal(item, rules);
        if (sc.Category == SmartCleanCategory.UserHiddenFolder) return false;
        if (hideNonMusic && sc.IsHidden) return false;
        if (!PassesFolderFilter(item.FolderPath, folderFilterMode, selectedFolders)) return false;
        return true;
    }

    /// <summary>
    /// Sorts tracks according to <see cref="AppSettingsStore.LibrarySortMode"/> (0=TitleAsc, 1=ArtistAsc, 2=RecentDesc, 3=QualityDesc).
    /// </summary>
    public static List<LibraryTrackItem> SortTracks(IEnumerable<LibraryTrackItem> items, int sortMode, Context ctx = null) {
        List<LibraryTrackItem> list = (items ?? []).Where(t => t != null).ToList();
        if (list.Count <= 1) return list;

        if (sortMode == 3) {
            Dictionary<LibraryTrackItem, AudioQualityReport> scores = EvaluateFastMap(list, ctx);
            list.Sort((a, b) => CompareByQuality(scores[a], scores[b], a, b));
            return list;
        }

        list.Sort((a, b) => CompareTracksBySortMode(a, b, sortMode));
        return list;
    }

    /// <summary>
    /// Sorts merged track groups according to <see cref="AppSettingsStore.LibrarySortMode"/> (0=TitleAsc, 1=ArtistAsc, 2=RecentDesc, 3=QualityDesc).
    /// </summary>
    public static List<LibraryMergedTrack> SortMergedTracks(IEnumerable<LibraryMergedTrack> items, int sortMode, Context ctx = null) {
        List<LibraryMergedTrack> list = (items ?? []).Where(m => m?.Primary != null).ToList();
        if (list.Count <= 1) return list;

        if (sortMode == 3) {
            Dictionary<LibraryTrackItem, AudioQualityReport> scores = EvaluateFastMap(list.Select(m => m.Primary), ctx);
            list.Sort((a, b) => CompareByQuality(scores[a.Primary], scores[b.Primary], a.Primary, b.Primary));
            return list;
        }

        list.Sort((a, b) => CompareTracksBySortMode(a.Primary, b.Primary, sortMode));
        return list;
    }

    static int CompareTracksBySortMode(LibraryTrackItem a, LibraryTrackItem b, int sortMode) {
        return sortMode switch {
            1 => CompareArtistThenAlbum(a, b),
            2 => CompareRecentDesc(a, b),
            _ => CompareTitleAsc(a, b)
        };
    }

    static int CompareTitleAsc(LibraryTrackItem a, LibraryTrackItem b) {
        int cmp = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
        return cmp != 0 ? cmp : CompareTracksByDiscAndNumber(a, b);
    }

    static int CompareArtistThenAlbum(LibraryTrackItem a, LibraryTrackItem b) {
        int artCmp = string.Compare(a.EffectiveAlbumArtist, b.EffectiveAlbumArtist, StringComparison.OrdinalIgnoreCase);
        if (artCmp != 0) return artCmp;
        int albCmp = string.Compare(a.Album, b.Album, StringComparison.OrdinalIgnoreCase);
        return albCmp != 0 ? albCmp : CompareTracksByDiscAndNumber(a, b);
    }

    static int CompareRecentDesc(LibraryTrackItem a, LibraryTrackItem b) {
        int timeCmp = b.LastModifiedTicks.CompareTo(a.LastModifiedTicks);
        return timeCmp != 0 ? timeCmp : CompareTitleAsc(a, b);
    }

    static Dictionary<LibraryTrackItem, AudioQualityReport> EvaluateFastMap(IEnumerable<LibraryTrackItem> items, Context ctx) {
        Dictionary<LibraryTrackItem, AudioQualityReport> map = [];
        foreach (LibraryTrackItem item in items) {
            if (item != null && !map.ContainsKey(item)) {
                map[item] = AudioQualityAnalyzer.EvaluateFast(item, ctx);
            }
        }
        return map;
    }

    static int CompareByQuality(AudioQualityReport ra, AudioQualityReport rb, LibraryTrackItem a, LibraryTrackItem b) {
        int catCmp = ((int)ra.Category).CompareTo((int)rb.Category);
        if (catCmp != 0) return catCmp;
        int scoreCmp = rb.Score.CompareTo(ra.Score);
        if (scoreCmp != 0) return scoreCmp;
        int sizeCmp = b.FileSizeBytes.CompareTo(a.FileSizeBytes);
        return sizeCmp != 0 ? sizeCmp : CompareTitleAsc(a, b);
    }

    static void SeedCachedNoAudioTracks(IReadOnlyDictionary<string, (long Size, long ModTicks)> source) {
        if (source == null || source.Count == 0) return;
        lock (cacheFileLock) {
            cachedNoAudioTracks.Clear();
            int count = 0;
            foreach (KeyValuePair<string, (long Size, long ModTicks)> kv in source) {
                if (!string.IsNullOrEmpty(kv.Key)) {
                    cachedNoAudioTracks[kv.Key] = kv.Value;
                    if (++count >= MaxNoAudioCacheEntries) break;
                }
            }
        }
    }

    public static MediaLibrarySnapshot TryLoadCachedSnapshot(Context ctx) {
        MediaLibrarySnapshot existingSnapshot = cachedSnapshot;
        if (existingSnapshot != null && existingSnapshot.Tracks.Count > 0) {
            return existingSnapshot;
        }
        try {
            Context effectiveCtx = ctx ?? Android.App.Application.Context;
            SmartCleanRuleSnapshot rules = SmartCleanRuleSnapshot.FromStore(effectiveCtx != null ? new AppSettingsStore(effectiveCtx) : null);
            string cachePath = GetDiskCachePath(effectiveCtx);

            // Try SQLite WAL index first; gracefully falls back to legacy library_cache_v5.json.
            if (effectiveCtx != null) {
                try {
                    CavernizeAndroid.Library.SqliteLibraryIndexStore store = CavernizeAndroid.Library.SqliteLibraryIndexStore.GetShared(effectiveCtx);
                    store.MigrateLegacyJsonCacheIfNeededAsync(cachePath).GetAwaiter().GetResult();
                    List<LibraryTrackItem> sqlTracks = store.LoadSnapshotTracksAsync().GetAwaiter().GetResult();
                    Dictionary<string, (long Size, long ModTicks)> sqlNoAudio = store.LoadNoAudioTracksAsync().GetAwaiter().GetResult();
                    DateTime? scannedAt = store.GetLastScannedAtUtcAsync().GetAwaiter().GetResult();
                    if (sqlNoAudio.Count > 0) {
                        SeedCachedNoAudioTracks(sqlNoAudio);
                    }
                    if (sqlTracks.Count > 0) {
                        foreach (LibraryTrackItem tr in sqlTracks) {
                            ClassifyTrackRelevanceInternal(tr, rules);
                        }
                        MediaLibrarySnapshot sqlSnap = BuildSnapshotFromTracks(sqlTracks, scannedAt ?? DateTime.UtcNow);
                        cachedSnapshot = sqlSnap;
                        return sqlSnap;
                    }
                } catch (Exception ex) {
                    AppLogger.Warn($"MediaLibraryService.TryLoadCachedSnapshot SQLite fallback: {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(cachePath) || !IOFile.Exists(cachePath)) {
                return null;
            }
            string json;
            lock (cacheFileLock) {
                json = IOFile.ReadAllText(cachePath);
            }
            DiskLibraryCache disk;
            try {
                disk = JsonSerializer.Deserialize<DiskLibraryCache>(json);
            } catch (JsonException jex) {
                AppLogger.Warn($"MediaLibraryService corrupt disk cache removed: {jex.Message}");
                lock (cacheFileLock) {
                    try { IOFile.Delete(cachePath); } catch { }
                }
                return null;
            }
            if (disk?.Tracks == null || disk.Tracks.Count == 0) {
                return null;
            }
            lock (cacheFileLock) {
                cachedNoAudioTracks.Clear();
                if (disk.NoAudioTracks != null) {
                    int limit = Math.Min(disk.NoAudioTracks.Count, MaxNoAudioCacheEntries);
                    for (int i = 0; i < limit; i++) {
                        NoAudioTrackCacheEntry na = disk.NoAudioTracks[i];
                        if (!string.IsNullOrEmpty(na?.FilePath)) {
                            cachedNoAudioTracks[na.FilePath] = (na.FileSizeBytes, na.LastModifiedTicks);
                        }
                    }
                }
            }
            foreach (LibraryTrackItem tr in disk.Tracks) {
                ClassifyTrackRelevanceInternal(tr, rules);
            }
            MediaLibrarySnapshot snap = BuildSnapshotFromTracks(disk.Tracks, disk.ScannedAtUtc);
            cachedSnapshot = snap;
            return snap;
        } catch (Exception ex) {
            AppLogger.Error("MediaLibraryService.TryLoadCachedSnapshot", ex);
            return null;
        }
    }

    public static async Task<MediaLibrarySnapshot> ScanAsync(Context ctx, bool forceRefresh = false) {
        var res = await ScanIncrementalAsync(ctx, forceRefresh).ConfigureAwait(false);
        return res.Snapshot;
    }

    public static async Task<(MediaLibrarySnapshot Snapshot, int AddedCount, int UpdatedCount, int RemovedCount)> ScanIncrementalAsync(Context ctx, bool forceFullRescan = false) {
        await scanLock.WaitAsync().ConfigureAwait(false);
        try {
            return await Task.Run(() => {
                Context effectiveCtx = ctx ?? Android.App.Application.Context;
                AppSettingsStore settingsStore = effectiveCtx != null ? new AppSettingsStore(effectiveCtx) : null;
                SmartCleanRuleSnapshot rules = SmartCleanRuleSnapshot.FromStore(settingsStore);

                Dictionary<string, LibraryTrackItem> previousByPath = new(StringComparer.OrdinalIgnoreCase);
                MediaLibrarySnapshot prevSnap = cachedSnapshot ?? TryLoadCachedSnapshot(effectiveCtx);
                if (prevSnap != null) {
                    foreach (LibraryTrackItem old in prevSnap.Tracks) {
                        if (!string.IsNullOrEmpty(old.FilePath)) {
                            previousByPath[old.FilePath] = old;
                        }
                    }
                }
                if (previousByPath.Count == 0 && effectiveCtx != null) {
                    try {
                        CavernizeAndroid.Library.SqliteLibraryIndexStore store = CavernizeAndroid.Library.SqliteLibraryIndexStore.GetShared(effectiveCtx);
                        store.MigrateLegacyJsonCacheIfNeededAsync(GetDiskCachePath(effectiveCtx)).GetAwaiter().GetResult();
                        List<LibraryTrackItem> sqlTracks = store.LoadSnapshotTracksAsync().GetAwaiter().GetResult();
                        for (int i = 0; i < sqlTracks.Count; i++) {
                            LibraryTrackItem old = sqlTracks[i];
                            if (old != null && !string.IsNullOrEmpty(old.FilePath)) {
                                previousByPath[old.FilePath] = old;
                            }
                        }
                        bool needNoAudioSeed;
                        lock (cacheFileLock) {
                            needNoAudioSeed = cachedNoAudioTracks.Count == 0;
                        }
                        if (needNoAudioSeed) {
                            Dictionary<string, (long Size, long ModTicks)> sqlNoAudio = store.LoadNoAudioTracksAsync().GetAwaiter().GetResult();
                            if (sqlNoAudio.Count > 0) {
                                SeedCachedNoAudioTracks(sqlNoAudio);
                            }
                        }
                    } catch (Exception ex) {
                        AppLogger.Warn($"MediaLibraryService.ScanIncrementalAsync SQLite seed failed: {ex.Message}");
                    }
                }

                Dictionary<string, LibraryTrackItem> scannedByPath = new(StringComparer.OrdinalIgnoreCase);
                QueryMediaStore(effectiveCtx, isVideo: false, scannedByPath);
                QueryMediaStore(effectiveCtx, isVideo: true, scannedByPath);
                QueryDownloadsMediaStore(effectiveCtx, scannedByPath);
                ScanCommonMediaFolders(effectiveCtx, scannedByPath);

                Dictionary<string, (long Size, long ModTicks)> prevNoAudio;
                lock (cacheFileLock) {
                    prevNoAudio = new Dictionary<string, (long Size, long ModTicks)>(cachedNoAudioTracks, StringComparer.OrdinalIgnoreCase);
                }
                Dictionary<string, (long Size, long ModTicks)> nextNoAudio = new(StringComparer.OrdinalIgnoreCase);
                bool noAudioChanged = false;

                int added = 0;
                int updated = 0;
                int removed = 0;
                List<LibraryTrackItem> finalTracks = new(scannedByPath.Count);

                foreach (LibraryTrackItem current in scannedByPath.Values) {
                    long len = current.FileSizeBytes;
                    long modTicks = current.LastModifiedTicks;
                    if (!string.IsNullOrEmpty(current.FilePath) && !IsUriString(current.FilePath)) {
                        try {
                            FileInfo fi = new(current.FilePath);
                            if (fi.Exists) {
                                len = fi.Length;
                                modTicks = fi.LastWriteTimeUtc.Ticks;
                            }
                        } catch {
                            // Ignore stat error under scoped storage
                        }
                    }
                    current.FileSizeBytes = len;
                    current.LastModifiedTicks = modTicks;

                    // W63.3: 0 ms skip for unchanged silent video files cached in NoAudioTracks
                    if (!forceFullRescan &&
                        !string.IsNullOrEmpty(current.FilePath) &&
                        prevNoAudio.TryGetValue(current.FilePath, out (long Size, long ModTicks) cachedSilent) &&
                        cachedSilent.Size == len &&
                        cachedSilent.ModTicks == modTicks) {
                        current.HasNoAudioTrack = true;
                        if (nextNoAudio.Count < MaxNoAudioCacheEntries) {
                            nextNoAudio[current.FilePath] = cachedSilent;
                        }
                        continue;
                    }

                    bool hasPrev = previousByPath.TryGetValue(current.FilePath, out LibraryTrackItem prev);
                    bool matchedCache = !forceFullRescan
                        && hasPrev
                        && prev.FileSizeBytes == len
                        && prev.LastModifiedTicks == modTicks
                        && (prev.DurationMs > 0 || prev.HasNoAudioTrack)
                        && (!string.IsNullOrEmpty(prev.AudioBadge) || prev.ChannelCount > 0 || prev.IsSpatial || prev.HasNoAudioTrack);

                    if (matchedCache) {
                        current.ChannelCount = prev.ChannelCount;
                        current.IsSpatial = prev.IsSpatial;
                        current.AudioBadge = prev.AudioBadge;
                        current.IsVideo = prev.IsVideo;
                        current.HasNoAudioTrack = prev.HasNoAudioTrack;
                        current.HasEmbeddedMusicTags = prev.HasEmbeddedMusicTags;
                        if (prev.DurationMs > 0 && current.DurationMs <= 0) current.DurationMs = prev.DurationMs;
                        if (prev.TrackNumber > 0) current.TrackNumber = prev.TrackNumber;
                        if (prev.DiscNumber > 0) current.DiscNumber = prev.DiscNumber;
                        if (!string.IsNullOrWhiteSpace(prev.AlbumArtist)) current.AlbumArtist = prev.AlbumArtist;
                        if (!string.IsNullOrWhiteSpace(prev.Title)) current.Title = prev.Title;
                        if (!string.IsNullOrWhiteSpace(prev.Artist)) current.Artist = prev.Artist;
                        if (!string.IsNullOrWhiteSpace(prev.Album)) current.Album = prev.Album;
                        ClassifyTrackRelevanceInternal(current, rules);
                    } else {
                        ProbeTrackAudioPropertiesInternal(effectiveCtx, current, rules);
                        if (current.HasNoAudioTrack) {
                            if (!string.IsNullOrEmpty(current.FilePath) && nextNoAudio.Count < MaxNoAudioCacheEntries) {
                                nextNoAudio[current.FilePath] = (len, modTicks);
                                noAudioChanged = true;
                            }
                            if (hasPrev) {
                                removed++;
                            }
                            continue;
                        }
                        if (hasPrev) {
                            updated++;
                        } else {
                            added++;
                        }
                    }

                    if (!current.HasNoAudioTrack) {
                        finalTracks.Add(current);
                    } else if (!string.IsNullOrEmpty(current.FilePath) && nextNoAudio.Count < MaxNoAudioCacheEntries) {
                        nextNoAudio[current.FilePath] = (len, modTicks);
                        noAudioChanged = true;
                    }
                }

                if (!noAudioChanged && nextNoAudio.Count != prevNoAudio.Count) {
                    noAudioChanged = true;
                }
                lock (cacheFileLock) {
                    cachedNoAudioTracks.Clear();
                    foreach (KeyValuePair<string, (long Size, long ModTicks)> kv in nextNoAudio) {
                        cachedNoAudioTracks[kv.Key] = kv.Value;
                    }
                }

                foreach (string oldPath in previousByPath.Keys) {
                    if (!scannedByPath.ContainsKey(oldPath)) {
                        removed++;
                    }
                }

                string diskCachePath = GetDiskCachePath(effectiveCtx);
                bool cacheMissing = string.IsNullOrEmpty(diskCachePath) || !IOFile.Exists(diskCachePath);
                MediaLibrarySnapshot snap = BuildSnapshotFromTracks(finalTracks, DateTime.UtcNow);
                cachedSnapshot = snap;

                if (forceFullRescan || cacheMissing || noAudioChanged || added > 0 || updated > 0 || removed > 0) {
                    if (effectiveCtx != null) {
                        try {
                            CavernizeAndroid.Library.SqliteLibraryIndexStore.GetShared(effectiveCtx)
                                .SaveSnapshotAsync(snap.Tracks, nextNoAudio, snap.ScannedAtUtc)
                                .GetAwaiter()
                                .GetResult();
                        } catch (Exception ex) {
                            AppLogger.Warn($"MediaLibraryService.ScanIncrementalAsync SQLite save fallback: {ex.Message}");
                        }
                    }
                    SaveDiskCache(effectiveCtx, snap, nextNoAudio);
                }

                return (snap, added, updated, removed);
            }).ConfigureAwait(false);
        } finally {
            scanLock.Release();
        }
    }

    static string GetDiskCachePath(Context ctx) {
        Context effectiveCtx = ctx ?? Android.App.Application.Context;
        string dir = effectiveCtx?.FilesDir?.AbsolutePath ?? effectiveCtx?.CacheDir?.AbsolutePath;
        return string.IsNullOrEmpty(dir) ? "" : IOPath.Combine(dir, DiskCacheFileName);
    }

    static void SaveDiskCache(Context ctx, MediaLibrarySnapshot snap, Dictionary<string, (long Size, long ModTicks)> noAudioMap = null) {
        try {
            string cachePath = GetDiskCachePath(ctx);
            if (string.IsNullOrEmpty(cachePath) || snap == null) return;
            List<NoAudioTrackCacheEntry> noAudioList = [];
            if (noAudioMap != null) {
                foreach (KeyValuePair<string, (long Size, long ModTicks)> kv in noAudioMap) {
                    noAudioList.Add(new NoAudioTrackCacheEntry {
                        FilePath = kv.Key,
                        FileSizeBytes = kv.Value.Size,
                        LastModifiedTicks = kv.Value.ModTicks
                    });
                    if (noAudioList.Count >= MaxNoAudioCacheEntries) break;
                }
            } else {
                lock (cacheFileLock) {
                    foreach (KeyValuePair<string, (long Size, long ModTicks)> kv in cachedNoAudioTracks) {
                        noAudioList.Add(new NoAudioTrackCacheEntry {
                            FilePath = kv.Key,
                            FileSizeBytes = kv.Value.Size,
                            LastModifiedTicks = kv.Value.ModTicks
                        });
                        if (noAudioList.Count >= MaxNoAudioCacheEntries) break;
                    }
                }
            }
            DiskLibraryCache dto = new() {
                ScannedAtUtc = snap.ScannedAtUtc,
                Tracks = snap.Tracks,
                NoAudioTracks = noAudioList
            };
            string json = JsonSerializer.Serialize(dto);
            lock (cacheFileLock) {
                MediaServiceUtils.WriteTextAtomic(cachePath, json);
            }
        } catch (Exception ex) {
            AppLogger.Error("MediaLibraryService.SaveDiskCache", ex);
        }
    }

    static string GetStringOrDefault(string key, string fallback) {
        string val = AndroidStrings.Active[key];
        return string.Equals(val, key, StringComparison.Ordinal) ? fallback : val;
    }

    static bool IsGenericFolderName(string name) {
        if (string.IsNullOrWhiteSpace(name)) return true;
        string trimmed = name.Trim();
        string localizedUnknownArtist = AndroidStrings.Active["UnknownArtist"];
        string localizedUnknown = GetStringOrDefault("UnknownGenericLabel", "Unknown");
        return trimmed.Equals("Download", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Downloads", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Music", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Movies", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Audiobooks", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Cavernize", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("0", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("<unknown>", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unknown Album", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(localizedUnknown, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(localizedUnknownArtist, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsGenericRootFolderPath(string folderPath) {
        if (string.IsNullOrWhiteSpace(folderPath)) return true;
        string trimmed = folderPath.TrimEnd('/');
        string last = IOPath.GetFileName(trimmed) ?? "";
        string extRoot = Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath?.TrimEnd('/') ?? "/storage/emulated/0";
        return trimmed.Equals(extRoot, StringComparison.OrdinalIgnoreCase) || IsGenericFolderName(last);
    }

    static int CompareTracksByDiscAndNumber(LibraryTrackItem a, LibraryTrackItem b) {
        int da = a.DiscNumber > 0 ? a.DiscNumber : 1;
        int db = b.DiscNumber > 0 ? b.DiscNumber : 1;
        int dc = da.CompareTo(db);
        if (dc != 0) return dc;

        int ta = a.TrackNumber > 0 ? a.TrackNumber : int.MaxValue;
        int tb = b.TrackNumber > 0 ? b.TrackNumber : int.MaxValue;
        int tc = ta.CompareTo(tb);
        if (tc != 0) return tc;

        return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
    }

    static MediaLibrarySnapshot BuildSnapshotFromTracks(List<LibraryTrackItem> rawTracks, DateTime scannedAtUtc) {
        List<LibraryTrackItem> tracks = [.. rawTracks];
        tracks.Sort((a, b) => {
            int ac = string.Compare(a.Album, b.Album, StringComparison.OrdinalIgnoreCase);
            return ac != 0 ? ac : CompareTracksByDiscAndNumber(a, b);
        });

        Dictionary<string, LibraryAlbumGroup> albumMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LibraryArtistGroup> artistMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LibraryFolderGroup> folderMap = new(StringComparer.OrdinalIgnoreCase);

        string unknownArtist = AndroidStrings.Active["UnknownArtist"];
        foreach (LibraryTrackItem t in tracks) {
            bool genericAlbum = string.IsNullOrWhiteSpace(t.Album) || IsGenericFolderName(t.Album);
            string artName = string.IsNullOrWhiteSpace(t.EffectiveAlbumArtist) ? unknownArtist : t.EffectiveAlbumArtist;
            string albName;
            string albKey;
            if (genericAlbum) {
                if (!string.IsNullOrWhiteSpace(artName) && !string.Equals(artName, unknownArtist, StringComparison.OrdinalIgnoreCase)) {
                    albName = string.Format(CultureInfo.InvariantCulture, AndroidStrings.Active["SinglesAlbumFormat"], artName);
                    albKey = $"singles||{artName}";
                } else {
                    albName = string.IsNullOrWhiteSpace(t.Title) ? GetStringOrDefault("SingleTrackLabel", "Single") : t.Title;
                    albKey = $"track||{t.FilePath}";
                }
            } else {
                albName = t.Album.Trim();
                albKey = $"{NormalizeAlnum(albName)}||{NormalizeAlnum(artName)}";
            }

            if (!albumMap.TryGetValue(albKey, out LibraryAlbumGroup alb)) {
                alb = new LibraryAlbumGroup {
                    Key = albKey,
                    AlbumTitle = albName,
                    Artist = artName,
                    AlbumId = genericAlbum ? -1 : t.AlbumId,
                    SampleTrackPath = t.FilePath,
                    SampleContentUri = t.ContentUri
                };
                albumMap[albKey] = alb;
            }
            alb.Tracks.Add(t);

            string trackArtist = string.IsNullOrWhiteSpace(t.Artist) ? artName : t.Artist;
            if (!artistMap.TryGetValue(trackArtist, out LibraryArtistGroup art)) {
                art = new LibraryArtistGroup { Artist = trackArtist };
                artistMap[trackArtist] = art;
            }
            art.Tracks.Add(t);

            if (!string.IsNullOrEmpty(t.FolderPath)) {
                if (!folderMap.TryGetValue(t.FolderPath, out LibraryFolderGroup fld)) {
                    fld = new LibraryFolderGroup {
                        FolderPath = t.FolderPath,
                        FolderName = t.FolderName
                    };
                    folderMap[t.FolderPath] = fld;
                }
                fld.Tracks.Add(t);
            }
        }

        foreach (LibraryAlbumGroup alb in albumMap.Values) {
            alb.Tracks.Sort(CompareTracksByDiscAndNumber);
        }
        foreach (LibraryArtistGroup art in artistMap.Values) {
            art.AlbumCount = art.Tracks
                .Select(x => string.IsNullOrWhiteSpace(x.Album) || IsGenericFolderName(x.Album) ? x.Title : x.Album)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        }

        return new MediaLibrarySnapshot {
            Tracks = tracks,
            Albums = albumMap.Values.OrderBy(a => a.AlbumTitle, StringComparer.OrdinalIgnoreCase).ToList(),
            Artists = artistMap.Values.OrderBy(a => a.Artist, StringComparer.OrdinalIgnoreCase).ToList(),
            Folders = folderMap.Values.OrderBy(f => f.FolderName, StringComparer.OrdinalIgnoreCase).ToList(),
            ScannedAtUtc = scannedAtUtc
        };
    }

    // ============================================================
    // MULTI-FORMAT VARIANT MERGING (e.g. FLAC + Dolby Atmos)
    // ============================================================
    static string NormalizeAlnum(string raw) {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string decomposed = raw.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(decomposed.Length);
        foreach (char c in decomposed) {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    static string CanonicalTrackBaseTitle(string title) {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string s = SquareBracketsRegex().Replace(title, " ");
        s = FeaturingClauseRegex().Replace(s, " ");
        s = EditionAudioSuffixRegex().Replace(s, " ");
        return NormalizeAlnum(s);
    }

    static string CanonicalAlbumBase(string album) {
        if (string.IsNullOrWhiteSpace(album)) return "";
        string s = SquareBracketsRegex().Replace(album, " ");
        s = EditionAudioSuffixRegex().Replace(s, " ");
        return NormalizeAlnum(s);
    }

    static string ExtractDistinctVersionQualifier(string title) {
        if (string.IsNullOrWhiteSpace(title)) return "";
        StringBuilder sb = new();
        int idx = 0;
        while (idx < title.Length) {
            int open = title.IndexOf('(', idx);
            if (open < 0) break;
            int close = title.IndexOf(')', open + 1);
            if (close < 0) break;
            string inner = title.Substring(open + 1, close - open - 1);
            string stripped = EditionAudioSuffixRegex().Replace($"({inner})", " ");
            string norm = NormalizeAlnum(stripped);
            if (!string.IsNullOrEmpty(norm) &&
                norm is not ("explicit" or "clean" or "album version" or "single version" or "remaster" or "remastered")) {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(norm);
            }
            idx = close + 1;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Verifies that two candidate items represent the same recording/edit before merging or switching variants
    /// (prevents e.g. Track 22 "(feat. More Lana Del Rey)" 230s from matching Track 04 "(feat. Lana Del Rey)" 256s).
    /// </summary>
    internal static bool AreTrackVersionsCompatible(LibraryTrackItem a, LibraryTrackItem b) {
        if (a == null || b == null) return true;
        if (a.TrackNumber > 0 && b.TrackNumber > 0 && a.TrackNumber != b.TrackNumber) {
            return false;
        }
        if (a.DiscNumber > 0 && b.DiscNumber > 0 && a.DiscNumber != b.DiscNumber) {
            return false;
        }
        if (a.DurationMs > 0 && b.DurationMs > 0 && Math.Abs(a.DurationMs - b.DurationMs) > 8000) {
            return false;
        }
        string qA = ExtractDistinctVersionQualifier(a.Title);
        string qB = ExtractDistinctVersionQualifier(b.Title);
        if (!string.IsNullOrEmpty(qA) && !string.IsNullOrEmpty(qB) &&
            !string.Equals(qA, qB, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        return true;
    }

    public static string GetVariantShortLabel(LibraryTrackItem item) {
        if (item == null) return "";
        if (item.IsSpatial) {
            return string.IsNullOrWhiteSpace(item.AudioBadge) ? GetStringOrDefault("AtmosBadge", "ATMOS") : item.AudioBadge;
        }
        if (item.IsSurround) {
            return string.IsNullOrWhiteSpace(item.AudioBadge) ? GetStringOrDefault("SurroundBadge", "SURROUND") : item.AudioBadge;
        }
        return string.IsNullOrWhiteSpace(item.FormatBadge) ? GetStringOrDefault("AudioBadgeDefault", "AUDIO") : item.FormatBadge;
    }

    public static string GetDistinctVariantLabel(LibraryTrackItem item, IReadOnlyList<LibraryTrackItem> allVariants) {
        string baseLabel = GetVariantShortLabel(item);
        if (allVariants == null || allVariants.Count(v => string.Equals(GetVariantShortLabel(v), baseLabel, StringComparison.OrdinalIgnoreCase)) <= 1) {
            return baseLabel;
        }
        string extra = item.IsSpatial && !string.IsNullOrWhiteSpace(item.FormatBadge) && !item.FormatBadge.Equals(baseLabel, StringComparison.OrdinalIgnoreCase)
            ? $"{baseLabel} ({item.FormatBadge})"
            : $"{baseLabel} • {item.AudioBadge}";
        return extra.Trim(' ', '•');
    }

    static int VariantSortPriority(LibraryTrackItem item) {
        if (item == null) return 99;
        if (item.AudioBadge.Contains("TRUEHD", StringComparison.OrdinalIgnoreCase)) return 0;
        if (item.IsSpatial) return 1;
        if (item.IsSurround) return 2;
        if (item.FormatBadge is "FLAC" or "WAV" or "CAF" or "LAF") return 3;
        return 4;
    }

    /// <summary>
    /// Computes an album + artist scoped grouping key for matching format variants across all library tabs.
    /// </summary>
    public static string GetVariantGroupKey(LibraryTrackItem item) {
        if (item == null) return "";
        if (StemFragmentRegex().IsMatch(GetTrackStemName(item))) {
            return $"stem||{item.CacheKey}";
        }
        string baseTitle = CanonicalTrackBaseTitle(item.Title);
        if (string.IsNullOrEmpty(baseTitle)) {
            return $"raw||{item.CacheKey}";
        }
        string kind = item.IsVideo ? "vid" : "aud";
        string baseAlbum = !IsGenericFolderName(item.Album) ? CanonicalAlbumBase(item.Album) : "";
        string baseArtist = NormalizeAlnum(item.EffectiveAlbumArtist);
        if (!string.IsNullOrEmpty(baseAlbum)) {
            return $"{kind}||alb||{baseAlbum}||{baseArtist}||{baseTitle}";
        }
        if (!string.IsNullOrEmpty(baseArtist)) {
            return $"{kind}||art||{baseArtist}||{baseTitle}";
        }
        return $"{kind}||dir||{NormalizeAlnum(item.FolderPath)}||{baseTitle}";
    }

    /// <summary>
    /// Merges multi-format variants (e.g. Atmos + FLAC, Hi-Res vs lossy) scoped by album + artist
    /// while preserving caller track order; usable by Tracks, Albums, Artists, and Folders views.
    /// </summary>
    public static List<LibraryMergedTrack> MergeTrackVariants(IReadOnlyList<LibraryTrackItem> items, Context ctx = null) {
        if (items == null || items.Count == 0) return [];

        List<(LibraryMergedTrack Group, string Key, string Alb, string Art)> indexed = [];
        Dictionary<string, List<(LibraryMergedTrack Group, string Key, string Alb, string Art)>> byBucket = new(StringComparer.OrdinalIgnoreCase);

        for (int idx = 0; idx < items.Count; idx++) {
            LibraryTrackItem item = items[idx];
            if (item == null) continue;
            string baseTitle = CanonicalTrackBaseTitle(item.Title);
            bool isStem = StemFragmentRegex().IsMatch(GetTrackStemName(item));
            LibraryMergedTrack targetGroup = null;

            if (!isStem && !string.IsNullOrEmpty(baseTitle)) {
                string kind = item.IsVideo ? "vid" : "aud";
                string bucketKey = $"{kind}||{baseTitle}";
                if (!byBucket.TryGetValue(bucketKey, out var candidates)) {
                    candidates = [];
                    byBucket[bucketKey] = candidates;
                }
                string itemKey = GetVariantGroupKey(item);
                string itemAlb = !IsGenericFolderName(item.Album) ? CanonicalAlbumBase(item.Album) : "";
                string itemArt = NormalizeAlnum(item.EffectiveAlbumArtist);

                for (int i = 0; i < candidates.Count; i++) {
                    var cand = candidates[i];
                    LibraryTrackItem p = cand.Group.Primary;
                    if (!AreTrackVersionsCompatible(item, p)) continue;

                    if (string.Equals(itemKey, cand.Key, StringComparison.OrdinalIgnoreCase)) {
                        targetGroup = cand.Group;
                        break;
                    }
                    if (!string.IsNullOrEmpty(itemAlb) && string.Equals(itemAlb, cand.Alb, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(itemArt) || string.IsNullOrEmpty(cand.Art) || string.Equals(itemArt, cand.Art, StringComparison.OrdinalIgnoreCase))) {
                        targetGroup = cand.Group;
                        break;
                    }
                }
                if (targetGroup == null) {
                    targetGroup = new LibraryMergedTrack { Primary = item };
                    var entry = (targetGroup, itemKey, itemAlb, itemArt);
                    candidates.Add(entry);
                    indexed.Add(entry);
                }
            } else {
                targetGroup = new LibraryMergedTrack { Primary = item };
                indexed.Add((targetGroup, string.Empty, string.Empty, string.Empty));
            }
            targetGroup.Variants.Add(item);
        }

        List<LibraryMergedTrack> finalized = new(indexed.Count);
        foreach (var entry in indexed) {
            LibraryMergedTrack m = entry.Group;
            AudioQualityAnalyzer.SortVariantsIntelligently(m.Variants, ctx);
            LibraryTrackItem bestPrimary = m.Variants[0];
            List<string> labels = m.Variants
                .Select(GetVariantShortLabel)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string badge = labels.Count > 1 ? string.Join(" + ", labels.Take(2)) + (labels.Count > 2 ? $" +{labels.Count - 2}" : "") : GetVariantShortLabel(bestPrimary);
            LibraryTrackItem firstAtmos = null;
            LibraryTrackItem firstSurround = null;
            LibraryTrackItem firstStereo = null;
            for (int vIdx = 0; vIdx < m.Variants.Count; vIdx++) {
                LibraryTrackItem cand = m.Variants[vIdx];
                AudioTierCategory cat = AudioQualityAnalyzer.ClassifyCategory(cand);
                if (cat == AudioTierCategory.Atmos && firstAtmos == null) {
                    firstAtmos = cand;
                } else if (cat == AudioTierCategory.Surround && firstSurround == null) {
                    firstSurround = cand;
                } else if (cat == AudioTierCategory.Stereo && firstStereo == null) {
                    firstStereo = cand;
                }
            }
            LibraryMergedTrack finalItem = new() {
                Primary = bestPrimary,
                CombinedBadgeLabel = badge,
                PreferredVariant = bestPrimary,
                PreferredAtmosVariant = firstAtmos ?? firstSurround ?? firstStereo ?? bestPrimary,
                PreferredSurroundVariant = firstSurround ?? firstAtmos ?? firstStereo ?? bestPrimary,
                PreferredStereoVariant = firstStereo ?? firstAtmos ?? firstSurround ?? bestPrimary
            };
            finalItem.Variants.AddRange(m.Variants);
            finalized.Add(finalItem);
        }
        return finalized;
    }

    /// <summary>
    /// Resolves the preferred variant in O(1) using precomputed category slots without invoking AudioQualityAnalyzer.
    /// </summary>
    public static LibraryTrackItem ResolvePreferredVariant(
        LibraryMergedTrack m,
        AudioTierCategory? preferredCategory,
        string preferredFormatKey) {
        if (m == null) return null;
        if (m.Variants.Count <= 1) return m.PreferredVariant ?? m.Primary;
        if (preferredCategory.HasValue) {
            LibraryTrackItem catPick = preferredCategory.Value switch {
                AudioTierCategory.Atmos => m.PreferredAtmosVariant,
                AudioTierCategory.Surround => m.PreferredSurroundVariant,
                _ => m.PreferredStereoVariant
            };
            if (catPick != null) return catPick;
        }
        if (!string.IsNullOrEmpty(preferredFormatKey)) {
            for (int i = 0; i < m.Variants.Count; i++) {
                LibraryTrackItem v = m.Variants[i];
                if (string.Equals(GetDistinctVariantLabel(v, m.Variants), preferredFormatKey, StringComparison.OrdinalIgnoreCase)) {
                    return v;
                }
            }
        }
        return m.PreferredVariant ?? m.Primary;
    }

    public static List<LibraryMergedTrack> MergeAlbumTrackVariants(IEnumerable<LibraryTrackItem> sourceTracks, Context ctx = null) {
        List<LibraryTrackItem> sorted = (sourceTracks ?? []).Where(t => t != null).ToList();
        sorted.Sort(CompareTracksByDiscAndNumber);
        List<LibraryMergedTrack> finalized = MergeTrackVariants(sorted, ctx);
        finalized.Sort((a, b) => CompareTracksByDiscAndNumber(a.Primary, b.Primary));
        return finalized;
    }

    public static List<LibraryTrackItem> FindVariantsForTrack(
        MediaLibrarySnapshot snap,
        string filePath,
        string title,
        string artist,
        string album,
        Context ctx = null) {
        if (snap == null || string.IsNullOrEmpty(filePath)) return [];
        LibraryTrackItem current = snap.Tracks.FirstOrDefault(t =>
            string.Equals(t.FilePath, filePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.ContentUriString, filePath, StringComparison.OrdinalIgnoreCase));

        string targetTitle = CanonicalTrackBaseTitle(!string.IsNullOrWhiteSpace(current?.Title) ? current.Title : title);
        string targetAlbum = CanonicalAlbumBase(!string.IsNullOrWhiteSpace(current?.Album) ? current.Album : album);
        string targetArtist = NormalizeAlnum(!string.IsNullOrWhiteSpace(current?.EffectiveAlbumArtist) ? current.EffectiveAlbumArtist : artist);
        if (string.IsNullOrEmpty(targetTitle)) return current != null ? [current] : [];

        string currentStem = current != null
            ? GetTrackStemName(current)
            : (!IsUriString(filePath) ? IOPath.GetFileNameWithoutExtension(filePath) : title ?? "");
        bool isCurrentStem = StemFragmentRegex().IsMatch(currentStem);
        if (isCurrentStem) return current != null ? [current] : [];

        string targetFolder = current?.FolderPath ?? (!IsUriString(filePath) ? IOPath.GetDirectoryName(filePath) : "");
        string fallbackQualifier = current == null ? ExtractDistinctVersionQualifier(title) : "";
        List<LibraryTrackItem> matches = snap.Tracks.Where(t => {
            if (StemFragmentRegex().IsMatch(GetTrackStemName(t))) return false;
            if (CanonicalTrackBaseTitle(t.Title) != targetTitle) return false;
            if (current != null && !AreTrackVersionsCompatible(current, t)) return false;
            if (current == null && !string.IsNullOrEmpty(fallbackQualifier)) {
                string candQ = ExtractDistinctVersionQualifier(t.Title);
                if (!string.IsNullOrEmpty(candQ) && !string.Equals(fallbackQualifier, candQ, StringComparison.OrdinalIgnoreCase)) {
                    return false;
                }
            }

            string tAlbum = CanonicalAlbumBase(t.Album);
            string tArtist = NormalizeAlnum(t.EffectiveAlbumArtist);
            if (!string.IsNullOrEmpty(targetAlbum) && !string.IsNullOrEmpty(tAlbum)) {
                return tAlbum == targetAlbum && (string.IsNullOrEmpty(targetArtist) || string.IsNullOrEmpty(tArtist) || tArtist == targetArtist);
            }
            if (!string.IsNullOrEmpty(targetArtist) && !string.IsNullOrEmpty(tArtist)) {
                return tArtist == targetArtist;
            }
            return !string.IsNullOrEmpty(targetFolder) && string.Equals(t.FolderPath, targetFolder, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        if (current != null && !matches.Contains(current)) {
            matches.Add(current);
        }
        AudioQualityAnalyzer.SortVariantsIntelligently(matches, ctx);
        return matches;
    }

    // ============================================================
    // SMART CLEAN V2 EVIDENCE-BASED CLUTTER CLASSIFIER
    // ============================================================
    sealed class SmartCleanRuleSnapshot {
        public bool HideSystemSfx { get; init; } = true;
        public bool HideMessengers { get; init; } = true;
        public bool HideCameraSocialVideo { get; init; } = true;
        public bool HideStemsAndShort { get; init; } = true;
        public int MinDurationSec { get; init; } = 25;
        public HashSet<string> Allowlist { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> HiddenFolders { get; init; } = [];

        public static SmartCleanRuleSnapshot FromStore(AppSettingsStore store) {
            if (store == null) return new SmartCleanRuleSnapshot();
            return new SmartCleanRuleSnapshot {
                HideSystemSfx = store.SmartCleanHideSystemSfx,
                HideMessengers = store.SmartCleanHideMessengers,
                HideCameraSocialVideo = store.SmartCleanHideCameraSocialVideo,
                HideStemsAndShort = store.SmartCleanHideStemsAndShort,
                MinDurationSec = store.SmartCleanMinDurationSec,
                Allowlist = store.SmartCleanAllowlistPaths,
                HiddenFolders = store.SmartCleanHiddenFolders.ToList()
            };
        }
    }

    static readonly string[] SystemSfxPathTokens = [
        "/res/raw/", "/câmera.ver", "/camera.ver", "/sounds/gear/", "/cubasis 3/trash/",
        "/ringtones/", "/notifications/", "/alarms/", "/system/media/", "/product/media/",
        "/vendor/media/", "/touchsounds/", "/ui_sounds/"
    ];

    static readonly string[] MessengerPathTokens = [
        "/whatsapp audio/", "/whatsapp voice notes/", "/whatsapp video/", "/whatsapp voice/",
        "/whatsmediaconv/", "/whatsapp/", "/telegram/", "/messenger/", "/discord/",
        "/recordings/call/", "/record/call/", "/call recordings/", "/call/", "/calls/",
        "/voice recorder/", "/voice notes/", "/voice/", "/gravações de voz/", "/gravacoes de voz/",
        "/soundrecorder/"
    ];

    static readonly string[] CameraScreenPathTokens = [
        "/dcim/", "/camera/", "/câmera/", "/screenshots/", "/screenrecords/",
        "/screen recordings/", "/screenrecorder/", "/azscreenrecorder/"
    ];

    static readonly string[] SocialVideoPathTokens = [
        "/instaflow/", "/instaprime/", "/instagram/", "/tiktok/", "/snapchat/",
        "/kwai/", "/facebook/", "/reels/", "/shorts/", "/collage/", "/capcut/", "/inshot/"
    ];

    static readonly string[] StemFolderTokens = [
        "/stems/", "/projeto_stems_separados/", "/audiocutter/", "/mp3cutter/"
    ];

    /// <summary>
    /// Classifies <paramref name="item"/> using Smart Clean v2 evidence-based rules and <paramref name="store"/> overrides.
    /// </summary>
    public static SmartCleanResult ClassifySmartClean(LibraryTrackItem item, AppSettingsStore store = null) =>
        ClassifySmartCleanInternal(item, SmartCleanRuleSnapshot.FromStore(store));

    /// <summary>
    /// Returns true if <paramref name="item"/> is flagged for hiding under the active Smart Clean v2 rules.
    /// </summary>
    public static bool IsHiddenBySmartClean(LibraryTrackItem item, AppSettingsStore store = null) =>
        ClassifySmartCleanInternal(item, SmartCleanRuleSnapshot.FromStore(store)).IsHidden;

    /// <summary>
    /// Returns all tracks currently hidden by Smart Clean v2 along with category and localized reason for UI inspection.
    /// </summary>
    public static List<SmartCleanInspectionEntry> GetSmartCleanInspectionList(IEnumerable<LibraryTrackItem> tracks, AppSettingsStore store = null) {
        if (tracks == null) return [];
        SmartCleanRuleSnapshot rules = SmartCleanRuleSnapshot.FromStore(store);
        List<SmartCleanInspectionEntry> results = [];
        foreach (LibraryTrackItem t in tracks) {
            if (t == null) continue;
            SmartCleanResult res = ClassifySmartCleanInternal(t, rules);
            if (res.IsHidden) {
                results.Add(new SmartCleanInspectionEntry(t, res.Category, res.ReasonKey, res.ReasonLabel));
            }
        }
        results.Sort((a, b) => {
            int catCmp = ((int)a.Category).CompareTo((int)b.Category);
            if (catCmp != 0) return catCmp;
            int fldCmp = string.Compare(a.Track.FolderName, b.Track.FolderName, StringComparison.OrdinalIgnoreCase);
            return fldCmp != 0 ? fldCmp : string.Compare(a.Track.Title, b.Track.Title, StringComparison.OrdinalIgnoreCase);
        });
        return results;
    }

    static SmartCleanResult MakeHiddenSmartClean(SmartCleanCategory category, string reasonKey, string fallbackLabel) =>
        new(category, reasonKey, GetStringOrDefault(reasonKey, fallbackLabel), true);

    static bool ContainsAnyPathToken(string folderSlash, string fullPath, string[] tokens) {
        for (int i = 0; i < tokens.Length; i++) {
            string tok = tokens[i];
            if ((!string.IsNullOrEmpty(folderSlash) && folderSlash.Contains(tok, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(fullPath) && fullPath.Contains(tok, StringComparison.OrdinalIgnoreCase))) {
                return true;
            }
        }
        return false;
    }

    static bool IsLikelyFourDigitYearTitle(string fileBase) =>
        fileBase.Length == 4 && int.TryParse(fileBase, out int year) && year is >= 1900 and <= 2099;

    static SmartCleanResult ClassifySmartCleanInternal(LibraryTrackItem item, SmartCleanRuleSnapshot rules) {
        if (item == null || string.IsNullOrEmpty(item.FilePath)) {
            return new SmartCleanResult(SmartCleanCategory.None, "", "", false);
        }

        string path = (item.FilePath ?? "").Replace('\\', '/');
        string folderNorm = (item.FolderPath ?? "").Replace('\\', '/').TrimEnd('/');
        string folderSlash = string.IsNullOrEmpty(folderNorm) ? "" : (folderNorm + "/");

        // 1. Per-file allowlist always restores individual tracks cleanly
        if (rules.Allowlist.Count > 0 &&
            (rules.Allowlist.Contains(path) ||
             (!string.IsNullOrEmpty(item.FilePath) && rules.Allowlist.Contains(item.FilePath)) ||
             (!string.IsNullOrEmpty(item.ContentUriString) && rules.Allowlist.Contains(item.ContentUriString)))) {
            return new SmartCleanResult(SmartCleanCategory.None, "", "", false);
        }

        // 2. Explicit user-hidden folders
        if (rules.HiddenFolders.Count > 0 && !string.IsNullOrEmpty(folderNorm)) {
            for (int i = 0; i < rules.HiddenFolders.Count; i++) {
                string hidden = (rules.HiddenFolders[i] ?? "").Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(hidden)) continue;
                if (folderNorm.Equals(hidden, StringComparison.OrdinalIgnoreCase) ||
                    folderSlash.StartsWith(hidden + "/", StringComparison.OrdinalIgnoreCase)) {
                    return MakeHiddenSmartClean(SmartCleanCategory.UserHiddenFolder, "NonMusicHiddenFolder", "Hidden folder");
                }
            }
        }

        bool isUri = IsUriString(path);
        string fileBase = isUri ? (item.Title ?? "") : (IOPath.GetFileNameWithoutExtension(path) ?? "");
        string ext = isUri
            ? ("." + (item.FormatBadge ?? "").TrimStart('.').ToLowerInvariant())
            : IOPath.GetExtension(path).ToLowerInvariant();

        // 3. System / App SFX / Ringtones / Notifications / Alarms (before spatial exemption)
        if (rules.HideSystemSfx && ContainsAnyPathToken(folderSlash, path, SystemSfxPathTokens)) {
            return MakeHiddenSmartClean(SmartCleanCategory.SystemSfx, "NonMusicSystemSfx", "System / app sound");
        }

        // 4. Messengers / Voice / Call recordings (before spatial exemption)
        if (rules.HideMessengers &&
            (ContainsAnyPathToken(folderSlash, path, MessengerPathTokens) ||
             ext == ".amr" ||
             WhatsAppNameRegex().IsMatch(fileBase))) {
            return ext == ".amr"
                ? MakeHiddenSmartClean(SmartCleanCategory.MessengersVoice, "NonMusicVoiceNote", "Voice note (.amr)")
                : MakeHiddenSmartClean(SmartCleanCategory.MessengersVoice, "NonMusicRecording", "Recording / WhatsApp");
        }

        // 5. Camera / Screen / Social captures (before spatial exemption)
        if (rules.HideCameraSocialVideo) {
            if (ContainsAnyPathToken(folderSlash, path, CameraScreenPathTokens)) {
                return MakeHiddenSmartClean(SmartCleanCategory.CameraSocialVideo, "NonMusicCameraVideo", "Camera / screen recording");
            }
            if (ContainsAnyPathToken(folderSlash, path, SocialVideoPathTokens)) {
                return MakeHiddenSmartClean(SmartCleanCategory.CameraSocialVideo, "NonMusicSocialVideo", "Social media / screen capture");
            }
            if (item.IsVideo && !item.HasEmbeddedMusicTags && RecordingPrefixRegex().IsMatch(fileBase)) {
                return MakeHiddenSmartClean(SmartCleanCategory.CameraSocialVideo, "NonMusicCameraVideo", "Camera / screen recording");
            }
        }

        // 6. Stems / Exports / Short untagged clips (before spatial exemption)
        if (rules.HideStemsAndShort) {
            if (StemFragmentRegex().IsMatch(fileBase) || ContainsAnyPathToken(folderSlash, path, StemFolderTokens)) {
                return MakeHiddenSmartClean(SmartCleanCategory.StemsExportsShort, "NonMusicStemClip", "Stem / audio clip");
            }
            if (rules.MinDurationSec > 0 && item.DurationMs > 0 && item.DurationMs < rules.MinDurationSec * 1000L && !item.HasEmbeddedMusicTags) {
                return MakeHiddenSmartClean(SmartCleanCategory.StemsExportsShort, "NonMusicShortClip", "Short untagged clip");
            }
        }

        // 7. Real Spatial / Atmos / Surround music & films stay intact unless caught by explicit junk/stem/hidden rules above
        if (item.IsSpatial || item.IsSurround || item.ChannelCount > 2) {
            return new SmartCleanResult(SmartCleanCategory.None, "", "", false);
        }

        // 8. Remaining untagged non-spatial clutter (hashes, timestamps, voice prefixes)
        if (!item.HasEmbeddedMusicTags) {
            if (rules.HideMessengers && RecordingPrefixRegex().IsMatch(fileBase)) {
                return MakeHiddenSmartClean(SmartCleanCategory.MessengersVoice, "NonMusicRecording", "Recording / WhatsApp");
            }
            string folderLeaf = IOPath.GetFileName(folderNorm) ?? "";
            bool looksTimestamp = TimestampOrCodeNameRegex().IsMatch(fileBase) && !(item.IsVideo && IsLikelyFourDigitYearTitle(fileBase));
            if (looksTimestamp ||
                UuidOrHexHashRegex().IsMatch(fileBase) ||
                (folderLeaf.Length >= 32 && UuidOrHexHashRegex().IsMatch(folderLeaf))) {
                if (item.IsVideo && rules.HideCameraSocialVideo) {
                    return MakeHiddenSmartClean(SmartCleanCategory.CameraSocialVideo, "NonMusicGenericName", "Generic name / recording");
                }
                if (!item.IsVideo && rules.HideMessengers) {
                    return MakeHiddenSmartClean(SmartCleanCategory.MessengersVoice, "NonMusicGenericName", "Generic name / recording");
                }
            }
        }

        return new SmartCleanResult(SmartCleanCategory.None, "", "", false);
    }

    static void ClassifyTrackRelevance(LibraryTrackItem item, AppSettingsStore store = null) =>
        ClassifyTrackRelevanceInternal(item, SmartCleanRuleSnapshot.FromStore(store));

    static void ClassifyTrackRelevanceInternal(LibraryTrackItem item, SmartCleanRuleSnapshot rules) {
        if (item == null || string.IsNullOrEmpty(item.FilePath)) return;
        SmartCleanResult res = ClassifySmartCleanInternal(item, rules);
        item.SmartCleanCategory = res.Category;
        item.SmartCleanReasonKey = res.ReasonKey;
        item.IsLikelyNonMusic = res.IsHidden;
        item.NonMusicReason = res.ReasonLabel;
    }
}
