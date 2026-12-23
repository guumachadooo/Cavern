using Android.Content;

using Cavern.Format.Common;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages the cached base library index snapshot, background index construction,
/// normalized search folding/matching, and query-result caching for the Music Library.
/// </summary>
public sealed class MusicLibraryIndexController {
    readonly MainUiContext ui;

    internal int CachedVisibleSpatialCount { get; set; }
    internal string CachedLibraryBadgeText { get; set; } = "";
    internal AudioTierCategory? CachedBuiltPrefCategory { get; set; }
    internal string CachedBuiltPrefFormatKey { get; set; } = "";
    internal List<LibraryTrackItem> CachedMergedTrackQueue { get; set; } = [];
    internal Dictionary<LibraryArtistGroup, (List<LibraryTrackItem> Queue, int DistinctAlbumCount)> CachedArtistMeta { get; set; } = [];
    internal Dictionary<LibraryFolderGroup, List<LibraryTrackItem>> CachedFolderQueues { get; set; } = [];
    internal Java.Lang.Runnable ActiveLibraryPumpRunnable { get; set; }
    internal Java.Lang.Runnable LibraryIdlePrewarmRunnable { get; set; }
    internal int PendingLibraryCategorySlideDelayMs { get; set; }

    public MusicLibraryIndexController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal sealed class LibraryBaseIndexData {
        public MediaLibrarySnapshot Snapshot;
        public int Revision;
        public int SpatialMode;
        public int MediaMode;
        public bool HideNoise;
        public int SortMode;
        public int FolderMode;
        public string FoldersJson = "[]";
        public List<LibraryTrackItem> VisibleTracks = [];
        public int VisibleSpatialCount;
        public AudioTierCategory? BuiltPrefCategory;
        public string BuiltPrefFormatKey = "";
        public List<SmartCleanInspectionEntry> SmartCleanEntries = [];
        public int HiddenNoiseCount;
        public List<LibraryMergedTrack> MergedTracks = [];
        public List<LibraryTrackItem> MergedTrackQueue = [];
        public List<(LibraryAlbumGroup Alb, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> AlbumEntries = [];
        public List<(LibraryArtistGroup Art, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> ArtistEntries = [];
        public List<(LibraryFolderGroup Fld, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> FolderEntries = [];
        public Dictionary<LibraryArtistGroup, (List<LibraryTrackItem> Queue, int DistinctAlbumCount)> ArtistMeta = [];
        public Dictionary<LibraryFolderGroup, List<LibraryTrackItem>> FolderQueues = [];
    }

    public void CancelLibraryRenderPump() {
        if (ActiveLibraryPumpRunnable != null) {
            ui.MusicRefs.libraryListHost?.RemoveCallbacks(ActiveLibraryPumpRunnable);
            ActiveLibraryPumpRunnable = null;
        }
        if (LibraryIdlePrewarmRunnable != null) {
            ui.MusicRefs.libraryListHost?.RemoveCallbacks(LibraryIdlePrewarmRunnable);
            LibraryIdlePrewarmRunnable = null;
        }
    }

    public void InvalidateLibraryIndexCache() {
        ui.MusicRefs.libraryFilterRevision++;
        ui.MusicRefs.cachedLibIndexSnap = null;
        ui.MusicRefs.cachedQuerySnap = null;
        ui.MusicRefs.cachedQueryRevision = -1;
        CachedVisibleSpatialCount = 0;
        CachedLibraryBadgeText = "";
        CachedMergedTrackQueue = [];
        CachedArtistMeta = [];
        CachedFolderQueues = [];
        CancelLibraryRenderPump();
        ui.Controllers.Get<MusicLibraryTabCacheController>()?.ClearLibraryTabViewCache();
    }

    public List<LibraryTrackItem> FilterLibraryTracks(IEnumerable<LibraryTrackItem> tracks) =>
        MediaLibraryService.FilterTracks(tracks, ui.Store);

    public static void ComputeGroupSortMetrics(
        Context ctx,
        List<LibraryMergedTrack> merged,
        int sortMode,
        out long maxMod,
        out double maxScore,
        out int bestTier) {
        maxMod = 0;
        maxScore = 0;
        bestTier = 2;
        for (int i = 0; i < merged.Count; i++) {
            LibraryTrackItem p = merged[i].Primary;
            if (p == null) continue;
            if (p.LastModifiedTicks > maxMod) maxMod = p.LastModifiedTicks;
            int tier = p.IsSpatial ? 0 : (p.IsSurround ? 1 : 2);
            if (tier < bestTier) bestTier = tier;
            if (sortMode == 3) {
                double sc = AudioQualityAnalyzer.EvaluateFast(p, ctx, allowIo: false).Score;
                if (sc > maxScore) maxScore = sc;
            }
        }
    }

    public bool IsLibraryBaseIndexStale() {
        if (ui.MusicRefs.librarySnapshot == null || ui.Store == null) return false;
        int spatialMode = Math.Clamp(ui.Store.LibraryFilterMode, 0, 2);
        int mediaMode = ui.Store.LibraryMediaTypeFilter;
        bool hideNoise = ui.Store.LibraryHideNonMusic;
        int sortMode = ui.Store.LibrarySortMode;
        int folderMode = ui.Store.LibraryFolderFilterMode;
        string foldersJson = ui.Store.LibraryFilterFoldersJson ?? "[]";

        return !(ui.MusicRefs.cachedLibIndexSnap == ui.MusicRefs.librarySnapshot &&
            ui.MusicRefs.cachedLibIndexRevision == ui.MusicRefs.libraryFilterRevision &&
            ui.MusicRefs.cachedLibSpatialMode == spatialMode &&
            ui.MusicRefs.cachedLibMediaMode == mediaMode &&
            ui.MusicRefs.cachedLibHideNoise == hideNoise &&
            ui.MusicRefs.cachedLibSortMode == sortMode &&
            ui.MusicRefs.cachedLibFolderMode == folderMode &&
            string.Equals(ui.MusicRefs.cachedLibFoldersJson, foldersJson, StringComparison.Ordinal));
    }

    internal static LibraryBaseIndexData BuildLibraryBaseIndexSnapshot(
        Context appCtx,
        MediaLibrarySnapshot snap,
        int rev,
        int spatialMode,
        int mediaMode,
        bool hideNoise,
        int sortMode,
        int folderMode,
        string foldersJson,
        List<string> selectedFolders,
        AudioTierCategory? prefCat,
        string prefFmtKey) {
        AppSettingsStore bgStore = new(appCtx);
        List<LibraryTrackItem> visible = MediaLibraryService.FilterTracks(snap.Tracks, bgStore);
        int visibleSpatialCount = 0;
        for (int i = 0; i < visible.Count; i++) {
            if (visible[i].IsSurround) {
                visibleSpatialCount++;
            }
        }

        List<LibraryTrackItem> scopeTracks = new(snap.Tracks.Count);
        for (int i = 0; i < snap.Tracks.Count; i++) {
            LibraryTrackItem t = snap.Tracks[i];
            if (t != null &&
                MediaLibraryService.PassesFilter(t, spatialMode) &&
                MediaLibraryService.PassesMediaTypeFilter(t, mediaMode) &&
                MediaLibraryService.PassesFolderFilter(t.FolderPath, folderMode, selectedFolders)) {
                scopeTracks.Add(t);
            }
        }
        List<SmartCleanInspectionEntry> cleanEntries = MediaLibraryService.GetSmartCleanInspectionList(scopeTracks, bgStore);
        int hiddenNoise = hideNoise
            ? cleanEntries.Count
            : cleanEntries.Count(e => e.Category == SmartCleanCategory.UserHiddenFolder);

        HashSet<LibraryTrackItem> visSet = new(visible);
        List<LibraryMergedTrack> mergedTracksRaw = MediaLibraryService.MergeTrackVariants(visible, appCtx);
        List<LibraryMergedTrack> sortedTracks = MediaLibraryService.SortMergedTracks(mergedTracksRaw, sortMode, appCtx);
        List<LibraryTrackItem> mergedTrackQueue = new(sortedTracks.Count);
        for (int i = 0; i < sortedTracks.Count; i++) {
            LibraryMergedTrack m = sortedTracks[i];
            LibraryTrackItem pref = MediaLibraryService.ResolvePreferredVariant(m, prefCat, prefFmtKey);
            m.PreferredVariant = pref;
            if (pref != null) {
                mergedTrackQueue.Add(pref);
            }
        }

        List<(LibraryAlbumGroup Alb, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> albEntries = new(snap.Albums.Count);
        for (int i = 0; i < snap.Albums.Count; i++) {
            LibraryAlbumGroup alb = snap.Albums[i];
            List<LibraryTrackItem> vt = new(alb.Tracks.Count);
            for (int k = 0; k < alb.Tracks.Count; k++) {
                if (visSet.Contains(alb.Tracks[k])) {
                    vt.Add(alb.Tracks[k]);
                }
            }
            if (vt.Count == 0) continue;
            List<LibraryMergedTrack> merged = MediaLibraryService.MergeAlbumTrackVariants(vt, appCtx);
            if (merged.Count == 0) continue;
            for (int j = 0; j < merged.Count; j++) {
                merged[j].PreferredVariant = MediaLibraryService.ResolvePreferredVariant(merged[j], prefCat, prefFmtKey);
            }
            ComputeGroupSortMetrics(appCtx, merged, sortMode, out long maxMod, out double maxScore, out int bestTier);
            albEntries.Add((alb, merged, maxMod, maxScore, bestTier));
        }
        albEntries.Sort((a, b) => sortMode switch {
            1 => string.Compare(a.Alb.Artist, b.Alb.Artist, StringComparison.OrdinalIgnoreCase) is int ac && ac != 0
                ? ac
                : string.Compare(a.Alb.AlbumTitle, b.Alb.AlbumTitle, StringComparison.OrdinalIgnoreCase),
            2 => b.MaxModTicks.CompareTo(a.MaxModTicks) is int tc && tc != 0
                ? tc
                : string.Compare(a.Alb.AlbumTitle, b.Alb.AlbumTitle, StringComparison.OrdinalIgnoreCase),
            3 => a.BestTier.CompareTo(b.BestTier) is int bc && bc != 0
                ? bc
                : (b.MaxScore.CompareTo(a.MaxScore) is int sc && sc != 0
                    ? sc
                    : string.Compare(a.Alb.AlbumTitle, b.Alb.AlbumTitle, StringComparison.OrdinalIgnoreCase)),
            _ => string.Compare(a.Alb.AlbumTitle, b.Alb.AlbumTitle, StringComparison.OrdinalIgnoreCase)
        });

        List<(LibraryArtistGroup Art, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> artEntries = new(snap.Artists.Count);
        Dictionary<LibraryArtistGroup, (List<LibraryTrackItem> Queue, int DistinctAlbumCount)> artistMeta = new(snap.Artists.Count);
        for (int i = 0; i < snap.Artists.Count; i++) {
            LibraryArtistGroup art = snap.Artists[i];
            List<LibraryTrackItem> vt = new(art.Tracks.Count);
            for (int k = 0; k < art.Tracks.Count; k++) {
                if (visSet.Contains(art.Tracks[k])) {
                    vt.Add(art.Tracks[k]);
                }
            }
            if (vt.Count == 0) continue;
            List<LibraryMergedTrack> merged = MediaLibraryService.SortMergedTracks(
                MediaLibraryService.MergeTrackVariants(vt, appCtx), sortMode, appCtx);
            if (merged.Count == 0) continue;
            List<LibraryTrackItem> artQueue = new(merged.Count);
            HashSet<string> albums = new(StringComparer.OrdinalIgnoreCase);
            for (int j = 0; j < merged.Count; j++) {
                LibraryMergedTrack m = merged[j];
                LibraryTrackItem pref = MediaLibraryService.ResolvePreferredVariant(m, prefCat, prefFmtKey);
                m.PreferredVariant = pref;
                if (pref != null) artQueue.Add(pref);
                string albKey = string.IsNullOrWhiteSpace(m.Primary.Album)
                    ? m.Primary.FolderPath
                    : m.Primary.Album;
                if (!string.IsNullOrEmpty(albKey)) albums.Add(albKey);
            }
            artistMeta[art] = (artQueue, Math.Max(1, albums.Count));
            ComputeGroupSortMetrics(appCtx, merged, sortMode, out long maxMod, out double maxScore, out int bestTier);
            artEntries.Add((art, merged, maxMod, maxScore, bestTier));
        }
        artEntries.Sort((a, b) => sortMode switch {
            2 => b.MaxModTicks.CompareTo(a.MaxModTicks) is int tc && tc != 0
                ? tc
                : string.Compare(a.Art.Artist, b.Art.Artist, StringComparison.OrdinalIgnoreCase),
            3 => a.BestTier.CompareTo(b.BestTier) is int bc && bc != 0
                ? bc
                : (b.MaxScore.CompareTo(a.MaxScore) is int sc && sc != 0
                    ? sc
                    : string.Compare(a.Art.Artist, b.Art.Artist, StringComparison.OrdinalIgnoreCase)),
            _ => string.Compare(a.Art.Artist, b.Art.Artist, StringComparison.OrdinalIgnoreCase)
        });

        List<(LibraryFolderGroup Fld, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> fldEntries = new(snap.Folders.Count);
        Dictionary<LibraryFolderGroup, List<LibraryTrackItem>> folderQueues = new(snap.Folders.Count);
        for (int i = 0; i < snap.Folders.Count; i++) {
            LibraryFolderGroup fld = snap.Folders[i];
            List<LibraryTrackItem> vt = new(fld.Tracks.Count);
            for (int k = 0; k < fld.Tracks.Count; k++) {
                if (visSet.Contains(fld.Tracks[k])) {
                    vt.Add(fld.Tracks[k]);
                }
            }
            if (vt.Count == 0) continue;
            List<LibraryMergedTrack> merged = MediaLibraryService.SortMergedTracks(
                MediaLibraryService.MergeTrackVariants(vt, appCtx), sortMode, appCtx);
            if (merged.Count == 0) continue;
            List<LibraryTrackItem> fldQueue = new(merged.Count);
            for (int j = 0; j < merged.Count; j++) {
                LibraryMergedTrack m = merged[j];
                LibraryTrackItem pref = MediaLibraryService.ResolvePreferredVariant(m, prefCat, prefFmtKey);
                m.PreferredVariant = pref;
                if (pref != null) fldQueue.Add(pref);
            }
            folderQueues[fld] = fldQueue;
            ComputeGroupSortMetrics(appCtx, merged, sortMode, out long maxMod, out double maxScore, out int bestTier);
            fldEntries.Add((fld, merged, maxMod, maxScore, bestTier));
        }
        fldEntries.Sort((a, b) => sortMode switch {
            2 => b.MaxModTicks.CompareTo(a.MaxModTicks) is int tc && tc != 0
                ? tc
                : string.Compare(a.Fld.FolderName, b.Fld.FolderName, StringComparison.OrdinalIgnoreCase),
            3 => a.BestTier.CompareTo(b.BestTier) is int bc && bc != 0
                ? bc
                : (b.MaxScore.CompareTo(a.MaxScore) is int sc && sc != 0
                    ? sc
                    : string.Compare(a.Fld.FolderName, b.Fld.FolderName, StringComparison.OrdinalIgnoreCase)),
            _ => string.Compare(a.Fld.FolderName, b.Fld.FolderName, StringComparison.OrdinalIgnoreCase)
        });

        return new LibraryBaseIndexData {
            Snapshot = snap,
            Revision = rev,
            SpatialMode = spatialMode,
            MediaMode = mediaMode,
            HideNoise = hideNoise,
            SortMode = sortMode,
            FolderMode = folderMode,
            FoldersJson = foldersJson,
            VisibleTracks = visible,
            VisibleSpatialCount = visibleSpatialCount,
            BuiltPrefCategory = prefCat,
            BuiltPrefFormatKey = prefFmtKey,
            SmartCleanEntries = cleanEntries,
            HiddenNoiseCount = hiddenNoise,
            MergedTracks = sortedTracks,
            MergedTrackQueue = mergedTrackQueue,
            AlbumEntries = albEntries,
            ArtistEntries = artEntries,
            FolderEntries = fldEntries,
            ArtistMeta = artistMeta,
            FolderQueues = folderQueues
        };
    }

    public static string NormalizeSearchFold(string text) {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string decomposed = text.Trim().Normalize(System.Text.NormalizationForm.FormD);
        System.Text.StringBuilder sb = new(decomposed.Length);
        for (int i = 0; i < decomposed.Length; i++) {
            char c = decomposed[i];
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    public static bool MatchesSearchQuery(string haystack, string normalizedQuery) {
        if (string.IsNullOrEmpty(normalizedQuery)) return true;
        if (string.IsNullOrEmpty(haystack)) return false;
        if (haystack.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)) return true;
        return NormalizeSearchFold(haystack).Contains(normalizedQuery, StringComparison.Ordinal);
    }

    public static bool ShouldFilterDrilldownTracks(string rawQuery, params string[] containerLabels) {
        string normQ = NormalizeSearchFold(rawQuery);
        if (string.IsNullOrEmpty(normQ)) return false;
        if (containerLabels != null) {
            for (int i = 0; i < containerLabels.Length; i++) {
                if (MatchesSearchQuery(containerLabels[i], normQ)) {
                    return false;
                }
            }
        }
        return true;
    }

    public void EnsureLibraryQueryCache(string q, CavernizeAndroid.Ui.LibraryCategory cat) {
        if (ui.MusicRefs.cachedQuerySnap == ui.MusicRefs.librarySnapshot &&
            ui.MusicRefs.cachedQueryRevision == ui.MusicRefs.libraryFilterRevision &&
            ui.MusicRefs.cachedQueryCat == cat &&
            string.Equals(ui.MusicRefs.cachedQueryStr, q, StringComparison.Ordinal)) {
            return;
        }
        string normQ = NormalizeSearchFold(q);
        bool hasQuery = !string.IsNullOrEmpty(normQ);
        if (cat == CavernizeAndroid.Ui.LibraryCategory.Albums) {
            ui.MusicRefs.cachedQueryAlbums = ui.MusicRefs.cachedAlbumEntries
                .Where(x => !hasQuery ||
                    MatchesSearchQuery(x.Alb.AlbumTitle, normQ) ||
                    MatchesSearchQuery(x.Alb.Artist, normQ) ||
                    x.Merged.Any(m =>
                        MatchesSearchQuery(m.Primary.Title, normQ) ||
                        MatchesSearchQuery(m.Primary.Artist, normQ) ||
                        MatchesSearchQuery(m.Primary.Album, normQ) ||
                        MatchesSearchQuery(m.Primary.AlbumArtist, normQ) ||
                        MatchesSearchQuery(m.Primary.FolderName, normQ) ||
                        m.Variants.Any(v =>
                            MatchesSearchQuery(v.Album, normQ) ||
                            MatchesSearchQuery(v.FolderName, normQ) ||
                            MatchesSearchQuery(v.Title, normQ) ||
                            MatchesSearchQuery(v.Artist, normQ))))
                .Select(x => (x.Alb, x.Merged))
                .ToList();
        } else if (cat == CavernizeAndroid.Ui.LibraryCategory.Tracks) {
            ui.MusicRefs.cachedQueryMergedTracks = hasQuery
                ? ui.MusicRefs.cachedMergedTracks.Where(m =>
                    MatchesSearchQuery(m.Primary.Title, normQ) ||
                    MatchesSearchQuery(m.Primary.Artist, normQ) ||
                    MatchesSearchQuery(m.Primary.AlbumArtist, normQ) ||
                    MatchesSearchQuery(m.Primary.Album, normQ) ||
                    MatchesSearchQuery(m.Primary.FolderName, normQ)).ToList()
                : ui.MusicRefs.cachedMergedTracks;
        } else if (cat == CavernizeAndroid.Ui.LibraryCategory.Artists) {
            ui.MusicRefs.cachedQueryArtists = ui.MusicRefs.cachedArtistEntries
                .Where(x => !hasQuery ||
                    MatchesSearchQuery(x.Art.Artist, normQ) ||
                    x.Merged.Any(m => MatchesSearchQuery(m.Primary.Title, normQ) || MatchesSearchQuery(m.Primary.Album, normQ)))
                .Select(x => (x.Art, x.Merged))
                .ToList();
        } else {
            ui.MusicRefs.cachedQueryFolders = ui.MusicRefs.cachedFolderEntries
                .Where(x => !hasQuery ||
                    MatchesSearchQuery(x.Fld.FolderName, normQ) ||
                    MatchesSearchQuery(x.Fld.FolderPath, normQ) ||
                    x.Merged.Any(m => MatchesSearchQuery(m.Primary.Title, normQ) || MatchesSearchQuery(m.Primary.Album, normQ)))
                .Select(x => (x.Fld, x.Merged))
                .ToList();
        }
        ui.MusicRefs.cachedQuerySnap = ui.MusicRefs.librarySnapshot;
        ui.MusicRefs.cachedQueryRevision = ui.MusicRefs.libraryFilterRevision;
        ui.MusicRefs.cachedQueryCat = cat;
        ui.MusicRefs.cachedQueryStr = q;
    }
}
