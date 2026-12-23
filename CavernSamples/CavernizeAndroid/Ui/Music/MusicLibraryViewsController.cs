using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Renders root Music Library views, Album/Artist/Folder drill-down views,
/// incremental render batching, queue shuffle/hide actions, and track playback opening.
/// </summary>
public sealed class MusicLibraryViewsController {
    readonly MainUiContext ui;

    MusicLibraryController LibCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryController(ui));
    MusicLibraryIndexController IndexCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    MusicLibraryTabCacheController TabCacheCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryTabCacheController(ui));
    MusicLibraryRowBuilder RowBuilder => ui.Controllers.GetOrCreate(() => new MusicLibraryRowBuilder(ui));

    public MusicLibraryViewsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void PlayLibraryQueueShuffled(IReadOnlyList<LibraryTrackItem> queue) {
        if (queue == null || queue.Count == 0) return;
        List<LibraryTrackItem> shuffled = queue.Where(t => t != null).ToList();
        if (shuffled.Count == 0) return;
        for (int i = shuffled.Count - 1; i > 0; i--) {
            int j = Random.Shared.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }
        OpenLibraryTrack(shuffled[0], shuffled, autoPlay: true);
    }

    public void HideFolderFromLibrary(LibraryFolderGroup fld) {
        if (fld == null || string.IsNullOrWhiteSpace(fld.FolderPath)) return;
        ui.Store.HideLibraryFolder(fld.FolderPath);
        if (ui.MusicRefs.selectedLibraryFolder == fld) {
            ui.MusicRefs.selectedLibraryFolder = null;
        }
        ui.MusicRefs.libraryRenderLimit = 72;
        IndexCtrl.InvalidateLibraryIndexCache();
        LibCtrl.UpdateLibraryFilterStyles();
        RenderLibraryView();
        Toast.MakeText(ui.Activity, string.Format(ui.S["LibFolderHiddenToast"], fld.FolderName), ToastLength.Short).Show();
    }

    public void ScheduleLibraryIncrementalRender(
        int myRenderGen,
        int startIndex,
        int endIndex,
        int step,
        int incrementalBatchItems,
        Action<int> appendItem,
        Action onDone,
        int initialDelayMs = 0,
        Action<int> onBatchProgress = null) {
        int cursor = startIndex;
        if (cursor >= endIndex) {
            onBatchProgress?.Invoke(endIndex);
            onDone?.Invoke();
            return;
        }
        IndexCtrl.ActiveLibraryPumpRunnable = new Java.Lang.Runnable(() => {
            if (ui.ShellState.uiDestroyed || myRenderGen != ui.MusicRefs.libraryRenderGeneration || ui.MusicRefs.libraryListHost == null) {
                return;
            }
            int batchEnd = Math.Min(endIndex, cursor + incrementalBatchItems);
            for (int idx = cursor; idx < batchEnd; idx += step) {
                appendItem(idx);
            }
            cursor = batchEnd;
            onBatchProgress?.Invoke(cursor);
            if (cursor < endIndex) {
                ui.MusicRefs.libraryListHost.PostOnAnimation(IndexCtrl.ActiveLibraryPumpRunnable);
            } else {
                IndexCtrl.ActiveLibraryPumpRunnable = null;
                onDone?.Invoke();
            }
        });
        if (initialDelayMs > 0) {
            ui.MusicRefs.libraryListHost.PostDelayed(IndexCtrl.ActiveLibraryPumpRunnable, initialDelayMs);
        } else {
            ui.MusicRefs.libraryListHost.PostOnAnimation(IndexCtrl.ActiveLibraryPumpRunnable);
        }
    }

    public string FormatRootTabStatusText(CavernizeAndroid.Ui.LibraryCategory cat, int count, string cacheTag) => cat switch {
        CavernizeAndroid.Ui.LibraryCategory.Albums => $"{count} {ui.S["LibAlbums"].ToLowerInvariant()} • {cacheTag}",
        CavernizeAndroid.Ui.LibraryCategory.Tracks => $"{string.Format(ui.S["LibSongsCount"], count)} • {cacheTag}",
        CavernizeAndroid.Ui.LibraryCategory.Artists => $"{count} {ui.S["LibArtists"].ToLowerInvariant()} • {cacheTag}",
        _ => $"{count} {ui.S["LibFolders"].ToLowerInvariant()} • {cacheTag}"
    };

    public void RenderLibraryView() {
        if (ui.MusicRefs.libraryListHost == null) return;
        long recStartTs = DiagnosticFlightRecorderService.IsRecording ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        IndexCtrl.CancelLibraryRenderPump();
        int myRenderGen = ++ui.MusicRefs.libraryRenderGeneration;
        ui.MusicRefs.libraryListHost.RemoveAllViews();
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();

        if (ui.MusicRefs.librarySnapshot == null) {
            ui.MusicRefs.libraryStatusText.Text = ui.MusicRefs.isLibraryScanning
                ? ui.S["LibScanning"]
                : (ui.MusicRefs.isLibraryIndexBuilding ? ui.S["LibraryLoadingCached"] : ui.S["LibEmpty"]);
            return;
        }

        if (IndexCtrl.IsLibraryBaseIndexStale()) {
            LibCtrl.ScheduleLibraryLoadAndRenderAsync(loadCacheFromDisk: false);
            return;
        }
        LibCtrl.SyncSmartCleanChipBadge();

        string q = (ui.MusicRefs.librarySearchQuery ?? "").Trim();
        bool hasQuery = !string.IsNullOrEmpty(q);
        string cacheTag = ui.MusicRefs.isIncrementalSyncRunning
            ? ui.S["LibSyncing"]
            : (!string.IsNullOrEmpty(IndexCtrl.CachedLibraryBadgeText)
                ? IndexCtrl.CachedLibraryBadgeText
                : string.Format(ui.S["LibCacheSynced"], ui.MusicRefs.cachedVisibleTracks.Count, IndexCtrl.CachedVisibleSpatialCount));

        bool hasAnyActiveFilter = ui.Store.LibraryFilterMode > 0
            || ui.Store.LibraryMediaTypeFilter > 0
            || ui.Store.LibraryFolderFilterMode > 0
            || ui.Store.SmartCleanHiddenFolders.Count > 0
            || ui.Store.LibraryHideNonMusic;

        // Detail Drill-Down inside Album / Artist / Folder (all merged via MergeTrackVariants + paginated)
        if (ui.MusicRefs.selectedLibraryAlbum != null) {
            RenderAlbumDetailView(ui.MusicRefs.selectedLibraryAlbum, q, myRenderGen);
            return;
        }
        if (ui.MusicRefs.selectedLibraryFolder != null) {
            var fldMatch = ui.MusicRefs.cachedFolderEntries.FirstOrDefault(f => f.Fld == ui.MusicRefs.selectedLibraryFolder ||
                string.Equals(f.Fld.FolderPath, ui.MusicRefs.selectedLibraryFolder.FolderPath, StringComparison.OrdinalIgnoreCase));
            List<LibraryMergedTrack> fldMerged = fldMatch.Fld != null
                ? fldMatch.Merged
                : MediaLibraryService.SortMergedTracks(
                    MediaLibraryService.MergeTrackVariants(IndexCtrl.FilterLibraryTracks(ui.MusicRefs.selectedLibraryFolder.Tracks), ui.Activity),
                    ui.Store.LibrarySortMode, ui.Activity);
            if (MusicLibraryIndexController.ShouldFilterDrilldownTracks(q, ui.MusicRefs.selectedLibraryFolder.FolderName, ui.MusicRefs.selectedLibraryFolder.FolderPath)) {
                string normQ = MusicLibraryIndexController.NormalizeSearchFold(q);
                List<LibraryMergedTrack> narrowed = fldMerged.Where(m =>
                    MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Title, normQ) ||
                    MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Artist, normQ) ||
                    MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Album, normQ)).ToList();
                if (narrowed.Count > 0) {
                    fldMerged = narrowed;
                }
            }
            LibraryFolderGroup capturedFld = ui.MusicRefs.selectedLibraryFolder;
            RenderGroupTracksDrilldown(
                ui.MusicRefs.selectedLibraryFolder.FolderName,
                $"{string.Format(ui.S["LibSongsCount"], fldMerged.Count)} • {ui.MusicRefs.selectedLibraryFolder.FolderPath}",
                fldMerged,
                () => { ui.MusicRefs.selectedLibraryFolder = null; RenderLibraryView(); },
                onHideFolder: () => HideFolderFromLibrary(capturedFld),
                myRenderGen: myRenderGen);
            return;
        }
        if (!string.IsNullOrEmpty(ui.MusicRefs.selectedLibraryArtist)) {
            var artMatch = ui.MusicRefs.cachedArtistEntries.FirstOrDefault(a =>
                string.Equals(a.Art.Artist, ui.MusicRefs.selectedLibraryArtist, StringComparison.OrdinalIgnoreCase));
            LibraryArtistGroup art = artMatch.Art ?? ui.MusicRefs.librarySnapshot.Artists.FirstOrDefault(a =>
                string.Equals(a.Artist, ui.MusicRefs.selectedLibraryArtist, StringComparison.OrdinalIgnoreCase));
            if (art != null) {
                List<LibraryMergedTrack> artMerged = artMatch.Art != null
                    ? artMatch.Merged
                    : MediaLibraryService.SortMergedTracks(
                        MediaLibraryService.MergeTrackVariants(IndexCtrl.FilterLibraryTracks(art.Tracks), ui.Activity),
                        ui.Store.LibrarySortMode, ui.Activity);
                if (MusicLibraryIndexController.ShouldFilterDrilldownTracks(q, art.Artist)) {
                    string normQ = MusicLibraryIndexController.NormalizeSearchFold(q);
                    List<LibraryMergedTrack> narrowed = artMerged.Where(m =>
                        MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Title, normQ) ||
                        MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Album, normQ)).ToList();
                    if (narrowed.Count > 0) {
                        artMerged = narrowed;
                    }
                }
                RenderGroupTracksDrilldown(
                    art.Artist,
                    string.Format(ui.S["LibSongsCount"], artMerged.Count),
                    artMerged,
                    () => { ui.MusicRefs.selectedLibraryArtist = null; RenderLibraryView(); },
                    myRenderGen: myRenderGen);
                return;
            }
        }

        int slideDelayMs = IndexCtrl.PendingLibraryCategorySlideDelayMs;
        IndexCtrl.PendingLibraryCategorySlideDelayMs = 0;

        int tabIdx = Math.Clamp((int)ui.MusicRefs.libraryCategory, 0, TabCacheCtrl.CachedLibraryTabViews.Length - 1);
        string loadedPath = ui.Host.LoadedFile?.Path ?? "";
        string prefFmt = ui.ShellState.preferredFormatVariantKey ?? "";
        bool prefsMatchIndex = IndexCtrl.CachedBuiltPrefCategory == ui.ShellState.preferredAudioCategory &&
            string.Equals(IndexCtrl.CachedBuiltPrefFormatKey, prefFmt, StringComparison.OrdinalIgnoreCase);

        const int InitialBatchItems = 8;
        const int IncrementalBatchItems = 6;

        MusicLibraryTabCacheController.CachedLibraryTabView cachedTab = TabCacheCtrl.CachedLibraryTabViews[tabIdx];
        bool cacheMetadataMatches = cachedTab != null &&
            cachedTab.Container != null &&
            cachedTab.Snap == ui.MusicRefs.librarySnapshot &&
            cachedTab.Revision == ui.MusicRefs.libraryFilterRevision &&
            cachedTab.Limit == ui.MusicRefs.libraryRenderLimit &&
            cachedTab.PrefCategory == ui.ShellState.preferredAudioCategory &&
            string.Equals(cachedTab.PrefFormatKey, prefFmt, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(cachedTab.Query, q, StringComparison.Ordinal) &&
            (ui.MusicRefs.libraryCategory != CavernizeAndroid.Ui.LibraryCategory.Tracks || string.Equals(cachedTab.LoadedPath, loadedPath, StringComparison.OrdinalIgnoreCase));

        if (cacheMetadataMatches) {
            ui.MusicRefs.libraryStatusText.Text = FormatRootTabStatusText(ui.MusicRefs.libraryCategory, cachedTab.ItemCount, cacheTag);
            if (recStartTs != 0L) {
                double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - recStartTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                string safeQ = hasQuery ? DiagnosticRecorderSecurity.SanitizeText(q.Length > 24 ? q[..24] : q) : "";
                DiagnosticFlightRecorderService.RecordEvent(
                    "lib_search",
                    "LIBRARY",
                    $"cat={ui.MusicRefs.libraryCategory} qLen={q.Length} q='{safeQ}' matches={cachedTab.ItemCount} cacheHit=true ms={elapsedMs:0.00}");
            }
            if (cachedTab.Container.Parent is ViewGroup oldParent) {
                oldParent.RemoveView(cachedTab.Container);
            }
            ui.MusicRefs.libraryListHost.AddView(cachedTab.Container, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            if (cachedTab.IsComplete) {
                TabCacheCtrl.ScheduleLibraryIdlePrewarm(myRenderGen);
                return;
            }
            // W62.6: Resume partially built tab cleanly from RenderedCount instead of discarding & rebuilding from 0
            if (cachedTab.AppendAction != null) {
                int minInitial = Math.Min(cachedTab.TotalShowCount, InitialBatchItems);
                while (cachedTab.RenderedCount < minInitial) {
                    cachedTab.AppendAction(cachedTab.RenderedCount);
                    cachedTab.RenderedCount = Math.Min(cachedTab.TotalShowCount, cachedTab.RenderedCount + cachedTab.Step);
                }
                ScheduleLibraryIncrementalRender(
                    myRenderGen,
                    cachedTab.RenderedCount,
                    cachedTab.TotalShowCount,
                    cachedTab.Step,
                    IncrementalBatchItems,
                    cachedTab.AppendAction,
                    () => {
                        cachedTab.OnCompleteAction?.Invoke();
                        cachedTab.IsComplete = true;
                        TabCacheCtrl.ScheduleLibraryIdlePrewarm(myRenderGen);
                    },
                    initialDelayMs: slideDelayMs,
                    onBatchProgress: nextCursor => cachedTab.RenderedCount = nextCursor);
                return;
            }
        }

        MusicLibraryTabCacheController.CachedLibraryTabView tabCacheEntry = TabCacheCtrl.CreateRootLibraryTabCacheEntry(
            ui.MusicRefs.libraryCategory, q, loadedPath, prefFmt, prefsMatchIndex, hasAnyActiveFilter, hasQuery);
        TabCacheCtrl.CachedLibraryTabViews[tabIdx] = tabCacheEntry;
        ui.MusicRefs.libraryStatusText.Text = FormatRootTabStatusText(ui.MusicRefs.libraryCategory, tabCacheEntry.ItemCount, cacheTag);
        if (recStartTs != 0L) {
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - recStartTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            string safeQ = hasQuery ? DiagnosticRecorderSecurity.SanitizeText(q.Length > 24 ? q[..24] : q) : "";
            DiagnosticFlightRecorderService.RecordEvent(
                "lib_search",
                "LIBRARY",
                $"cat={ui.MusicRefs.libraryCategory} qLen={q.Length} q='{safeQ}' matches={tabCacheEntry.ItemCount} cacheHit=false ms={elapsedMs:0.00}");
        }
        ui.MusicRefs.libraryListHost.AddView(tabCacheEntry.Container, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        if (tabCacheEntry.IsComplete || tabCacheEntry.AppendAction == null) {
            TabCacheCtrl.ScheduleLibraryIdlePrewarm(myRenderGen);
            return;
        }

        int firstEnd = Math.Min(tabCacheEntry.TotalShowCount, InitialBatchItems);
        for (int i = 0; i < firstEnd; i += tabCacheEntry.Step) {
            tabCacheEntry.AppendAction(i);
            tabCacheEntry.RenderedCount = Math.Min(tabCacheEntry.TotalShowCount, i + tabCacheEntry.Step);
        }
        ScheduleLibraryIncrementalRender(
            myRenderGen,
            tabCacheEntry.RenderedCount,
            tabCacheEntry.TotalShowCount,
            tabCacheEntry.Step,
            IncrementalBatchItems,
            tabCacheEntry.AppendAction,
            () => {
                tabCacheEntry.OnCompleteAction?.Invoke();
                tabCacheEntry.IsComplete = true;
                TabCacheCtrl.ScheduleLibraryIdlePrewarm(myRenderGen);
            },
            initialDelayMs: slideDelayMs,
            onBatchProgress: nextCursor => tabCacheEntry.RenderedCount = nextCursor);
    }

    public void RenderAlbumDetailView(LibraryAlbumGroup alb, string q = "", int myRenderGen = 0) {
        Typeface sfBold = OneUiTheme.GetAppleFontBold(ui.Activity);
        var albMatch = ui.MusicRefs.cachedAlbumEntries.FirstOrDefault(a => a.Alb == alb ||
            string.Equals(a.Alb.Key, alb.Key, StringComparison.OrdinalIgnoreCase));
        List<LibraryMergedTrack> merged;
        if (albMatch.Alb != null) {
            merged = albMatch.Merged;
        } else {
            List<LibraryTrackItem> filteredRaw = IndexCtrl.FilterLibraryTracks(alb.Tracks);
            if (filteredRaw.Count == 0 &&
                ui.Store.LibraryFilterMode == 0 &&
                ui.Store.LibraryMediaTypeFilter == 0 &&
                ui.Store.LibraryFolderFilterMode == 0 &&
                ui.Store.SmartCleanHiddenFolders.Count == 0 &&
                !ui.Store.LibraryHideNonMusic) {
                filteredRaw = alb.Tracks;
            }
            merged = MediaLibraryService.MergeAlbumTrackVariants(filteredRaw, ui.Activity);
        }
        if (MusicLibraryIndexController.ShouldFilterDrilldownTracks(q, alb.AlbumTitle, alb.Artist)) {
            string normQ = MusicLibraryIndexController.NormalizeSearchFold(q);
            List<LibraryMergedTrack> narrowed = merged.Where(m =>
                MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Title, normQ) ||
                MusicLibraryIndexController.MatchesSearchQuery(m.Primary.Artist, normQ)).ToList();
            if (narrowed.Count > 0) {
                merged = narrowed;
            }
        }
        List<LibraryTrackItem> albumQueue = new(merged.Count);
        for (int i = 0; i < merged.Count; i++) {
            LibraryTrackItem pref = RowBuilder.PickPreferredVariant(merged[i]);
            if (pref != null) albumQueue.Add(pref);
        }

        ui.MusicRefs.libraryStatusText.Text = $"{alb.AlbumTitle} — {string.Format(ui.S["LibSongsCount"], merged.Count)}";

        LinearLayout hdrCard = ui.Shell.Helpers.Card();
        LinearLayout backRow = ui.Shell.Helpers.HRow();
        backRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        LinearLayout backPill = OneUiPillFactory.CreateIconActionPill(ui.Activity, OneUiIconType.ChevronLeft, ui.S["LibAlbums"], () => {
            ui.MusicRefs.selectedLibraryAlbum = null;
            ui.MusicRefs.libraryRenderLimit = 72;
            RenderLibraryView();
        });
        backRow.AddView(backPill);
        hdrCard.AddView(backRow);

        LinearLayout hero = ui.Shell.Helpers.HRow();
        CavernizeAndroid.Ui.Music.RoundedArtworkView cover = new(ui.Activity) { PreferredSizeDp = 88, CornerDp = 14f, ElevationDp = 2f };
        RowBuilder.BindThumbAsync(cover, albumQueue.Count > 0 ? albumQueue[0] : null, alb.AlbumTitle);
        hero.AddView(cover, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(88), ui.Shell.Helpers.Dp(88)) { RightMargin = ui.Shell.Helpers.Dp(12) });

        LinearLayout meta = new(ui.Activity) { Orientation = Orientation.Vertical };
        meta.SetGravity(GravityFlags.CenterVertical);
        TextView tTv = ui.Shell.Helpers.Label(alb.AlbumTitle, 16f, ui.ColText);
        tTv.SetTypeface(sfBold, TypefaceStyle.Bold);
        tTv.SetIncludeFontPadding(false);
        TextView aTv = ui.Shell.Helpers.Label(alb.Artist, 13f, OneUiTheme.PeachText);
        aTv.SetIncludeFontPadding(false);
        meta.AddView(tTv);
        meta.AddView(aTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(3) });

        LinearLayout albActions = ui.Shell.Helpers.HRow();
        albActions.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        LinearLayout playPill = RowBuilder.BuildGroupActionPill(OneUiIconType.Play, ui.S["Play"], () => {
            if (albumQueue.Count > 0) {
                OpenLibraryTrack(albumQueue[0], albumQueue, autoPlay: true);
            }
        }, primary: true);
        LinearLayout shufPill = RowBuilder.BuildGroupActionPill(null, ui.S["LibShuffleBtn"], () => PlayLibraryQueueShuffled(albumQueue));
        albActions.AddView(playPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
        albActions.AddView(shufPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        meta.AddView(albActions);

        hero.AddView(meta, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        hdrCard.AddView(hero);
        ui.MusicRefs.libraryListHost.AddView(hdrCard);

        if (merged.Count == 0) {
            RowBuilder.RenderLibraryEmptyCard(true);
            return;
        }

        bool multiDisc = merged.Select(m => m.Primary.DiscNumber).Where(d => d > 0).Distinct().Count() > 1;
        int lastDisc = -1;
        int showCount = Math.Min(merged.Count, Math.Min(ui.MusicRefs.libraryRenderLimit, albumQueue.Count));
        void AppendAlbumTrackRow(int i) {
            LibraryMergedTrack m = merged[i];
            if (multiDisc && m.Primary.DiscNumber > 0 && m.Primary.DiscNumber != lastDisc) {
                lastDisc = m.Primary.DiscNumber;
                TextView discTv = ui.Shell.Helpers.Label(string.Format(ui.S["LibDiscHeader"], lastDisc), 11.5f, OneUiTheme.PeachText);
                discTv.SetTypeface(sfBold, TypefaceStyle.Bold);
                discTv.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4));
                ui.MusicRefs.libraryListHost.AddView(discTv);
            }
            LibraryTrackItem chosen = albumQueue[i];
            ui.MusicRefs.libraryListHost.AddView(
                RowBuilder.BuildLibraryTrackRow(
                    chosen,
                    albumQueue,
                    i,
                    showThumb: false,
                    badgeOverride: m.Variants.Count > 1 ? m.CombinedBadgeLabel : null,
                    allVariantsForHighlight: m.Variants),
                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });
        }

        const int InitialBatchItems = 6;
        const int IncrementalBatchItems = 6;
        int firstEnd = Math.Min(showCount, InitialBatchItems);
        for (int i = 0; i < firstEnd; i++) {
            AppendAlbumTrackRow(i);
        }
        ScheduleLibraryIncrementalRender(myRenderGen, firstEnd, showCount, 1, IncrementalBatchItems, AppendAlbumTrackRow,
            () => RowBuilder.AddLoadMoreIfNeeded(merged.Count, showCount));
    }

    public void RenderGroupTracksDrilldown(
        string title,
        string sub,
        List<LibraryMergedTrack> mergedTracks,
        Action onBack,
        Action onHideFolder = null,
        int myRenderGen = 0) {
        ui.MusicRefs.libraryStatusText.Text = $"{title} • {sub}";
        List<LibraryTrackItem> queue = new(mergedTracks.Count);
        for (int i = 0; i < mergedTracks.Count; i++) {
            LibraryTrackItem pref = RowBuilder.PickPreferredVariant(mergedTracks[i]);
            if (pref != null) queue.Add(pref);
        }

        LinearLayout hdrCard = ui.Shell.Helpers.Card();
        LinearLayout topRow = ui.Shell.Helpers.HRow();
        topRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        topRow.AddView(OneUiPillFactory.CreateIconActionPill(ui.Activity, OneUiIconType.ChevronLeft, ui.S["PlayerLibrary"], onBack));
        hdrCard.AddView(topRow);

        TextView titleTv = ui.Shell.Helpers.Label(title, 15.5f, ui.ColText);
        titleTv.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
        titleTv.SetSingleLine(false);
        titleTv.SetMaxLines(2);
        titleTv.Ellipsize = TextUtils.TruncateAt.End;
        hdrCard.AddView(titleTv);

        TextView subTv = ui.Shell.Helpers.Label(sub, 11.5f, OneUiTheme.TextMuted);
        subTv.SetSingleLine(true);
        subTv.Ellipsize = TextUtils.TruncateAt.Middle;
        subTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));
        hdrCard.AddView(subTv);

        HorizontalScrollView actScroll = new(ui.Activity) {
            HorizontalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.Never
        };
        LinearLayout actRow = ui.Shell.Helpers.HRow();
        actRow.AddView(
            RowBuilder.BuildGroupActionPill(OneUiIconType.Play, ui.S["Play"], () => {
                if (queue.Count > 0) OpenLibraryTrack(queue[0], queue, autoPlay: true);
            }, primary: true),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actRow.AddView(
            RowBuilder.BuildGroupActionPill(null, ui.S["LibShuffleBtn"], () => PlayLibraryQueueShuffled(queue)),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                RightMargin = onHideFolder != null ? ui.Shell.Helpers.Dp(6) : 0
            });
        if (onHideFolder != null) {
            actRow.AddView(
                RowBuilder.BuildGroupActionPill(OneUiIconType.CleanFilter, ui.S["LibHideFolderBtn"], onHideFolder, subtleDanger: true),
                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        }
        actScroll.AddView(actRow);
        hdrCard.AddView(actScroll);
        ui.MusicRefs.libraryListHost.AddView(hdrCard);

        if (mergedTracks.Count == 0) {
            RowBuilder.RenderLibraryEmptyCard(true);
            return;
        }

        int showCount = Math.Min(mergedTracks.Count, Math.Min(ui.MusicRefs.libraryRenderLimit, queue.Count));
        void AppendDrilldownRow(int i) {
            LibraryMergedTrack m = mergedTracks[i];
            LibraryTrackItem chosen = queue[i];
            ui.MusicRefs.libraryListHost.AddView(
                RowBuilder.BuildLibraryTrackRow(
                    chosen,
                    queue,
                    i,
                    showThumb: true,
                    badgeOverride: m.Variants.Count > 1 ? m.CombinedBadgeLabel : null,
                    allVariantsForHighlight: m.Variants),
                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });
        }

        const int InitialBatchItems = 6;
        const int IncrementalBatchItems = 6;
        int firstEnd = Math.Min(showCount, InitialBatchItems);
        for (int i = 0; i < firstEnd; i++) {
            AppendDrilldownRow(i);
        }
        ScheduleLibraryIncrementalRender(myRenderGen, firstEnd, showCount, 1, IncrementalBatchItems, AppendDrilldownRow,
            () => RowBuilder.AddLoadMoreIfNeeded(mergedTracks.Count, showCount));
    }

    public void OpenLibraryTrack(LibraryTrackItem item, IReadOnlyList<LibraryTrackItem> queue, bool autoPlay, bool preserveCategoryPreference = false) {
        if (item == null) return;
        if (!preserveCategoryPreference) {
            ui.ShellState.preferredAudioCategory = AudioQualityAnalyzer.ClassifyCategory(item);
        }
        ui.MusicRefs.activeLibraryQueue.Clear();
        if (queue != null) {
            ui.MusicRefs.activeLibraryQueue.AddRange(queue);
            ui.MusicRefs.activeLibraryQueueIndex = ui.MusicRefs.activeLibraryQueue.IndexOf(item);
        } else {
            ui.MusicRefs.activeLibraryQueue.Add(item);
            ui.MusicRefs.activeLibraryQueueIndex = 0;
        }
        ui.ShellState.currentMediaUri = item.ContentUri;
        ui.Music.NowPlaying.SetMusicPlayerSection(openLibrary: false);
        ui.Media.Loader.OpenLocalPathWithFallbackAsync(item.FilePath, switchToTab: 0, autoPlay: autoPlay);
    }
}
