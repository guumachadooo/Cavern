using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Builds and caches root Music Library tab containers (Albums/Tracks/Artists/Folders)
/// and performs idle off-screen pre-warming so category switches remain jank-free.
/// </summary>
public sealed class MusicLibraryTabCacheController {
    readonly MainUiContext ui;

    MusicLibraryIndexController IndexCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    MusicLibraryRowBuilder RowBuilder => ui.Controllers.GetOrCreate(() => new MusicLibraryRowBuilder(ui));
    MusicLibraryViewsController ViewsCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryViewsController(ui));

    internal sealed class CachedLibraryTabView {
        public LinearLayout Container;
        public MediaLibrarySnapshot Snap;
        public int Revision;
        public string Query = "";
        public int Limit;
        public string LoadedPath = "";
        public AudioTierCategory? PrefCategory;
        public string PrefFormatKey = "";
        public int ItemCount;
        public int RenderedCount;
        public int TotalShowCount;
        public int Step = 1;
        public Action<int> AppendAction;
        public Action OnCompleteAction;
        public bool IsComplete;
    }

    internal readonly CachedLibraryTabView[] CachedLibraryTabViews = new CachedLibraryTabView[4];

    public MusicLibraryTabCacheController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void ClearLibraryTabViewCache() {
        for (int i = 0; i < CachedLibraryTabViews.Length; i++) {
            CachedLibraryTabViews[i] = null;
        }
    }

    internal CachedLibraryTabView CreateRootLibraryTabCacheEntry(
        CavernizeAndroid.Ui.LibraryCategory category,
        string q,
        string loadedPath,
        string prefFmt,
        bool prefsMatchIndex,
        bool hasAnyActiveFilter,
        bool hasQuery) {
        IndexCtrl.EnsureLibraryQueryCache(q, category);

        LinearLayout tabContainer = new(ui.Activity) { Orientation = Orientation.Vertical };
        CachedLibraryTabView tabCacheEntry = new() {
            Container = tabContainer,
            Snap = ui.MusicRefs.librarySnapshot,
            Revision = ui.MusicRefs.libraryFilterRevision,
            Query = q,
            Limit = ui.MusicRefs.libraryRenderLimit,
            LoadedPath = loadedPath,
            PrefCategory = ui.ShellState.preferredAudioCategory,
            PrefFormatKey = prefFmt,
            IsComplete = false
        };

        if (category == CavernizeAndroid.Ui.LibraryCategory.Albums) {
            List<(LibraryAlbumGroup Alb, List<LibraryMergedTrack> Merged)> filtered = ui.MusicRefs.cachedQueryAlbums;
            tabCacheEntry.ItemCount = filtered.Count;
            if (filtered.Count == 0) {
                RowBuilder.RenderLibraryEmptyCard(hasAnyActiveFilter && ui.MusicRefs.librarySnapshot.Tracks.Count > 0, tabContainer);
                tabCacheEntry.IsComplete = true;
                return tabCacheEntry;
            }

            int showCount = Math.Min(filtered.Count, ui.MusicRefs.libraryRenderLimit);
            tabCacheEntry.TotalShowCount = showCount;
            tabCacheEntry.Step = 2;
            tabCacheEntry.AppendAction = i => {
                LinearLayout gridRow = new(ui.Activity) {
                    Orientation = Orientation.Horizontal,
                    BaselineAligned = false
                };
                gridRow.AddView(RowBuilder.BuildAlbumTileCard(filtered[i].Alb, filtered[i].Merged), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                if (i + 1 < showCount) {
                    gridRow.AddView(RowBuilder.BuildAlbumTileCard(filtered[i + 1].Alb, filtered[i + 1].Merged), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f));
                } else {
                    gridRow.AddView(new View(ui.Activity), new LinearLayout.LayoutParams(0, 1, 1f));
                }
                tabContainer.AddView(gridRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(10)
                });
            };
            tabCacheEntry.OnCompleteAction = () => RowBuilder.AddLoadMoreIfNeeded(filtered.Count, showCount, tabContainer);
            return tabCacheEntry;
        }

        if (category == CavernizeAndroid.Ui.LibraryCategory.Tracks) {
            List<LibraryMergedTrack> filtered = ui.MusicRefs.cachedQueryMergedTracks;
            tabCacheEntry.ItemCount = filtered.Count;
            if (filtered.Count == 0) {
                RowBuilder.RenderLibraryEmptyCard(hasAnyActiveFilter && ui.MusicRefs.librarySnapshot.Tracks.Count > 0, tabContainer);
                tabCacheEntry.IsComplete = true;
                return tabCacheEntry;
            }

            int showCount = Math.Min(filtered.Count, ui.MusicRefs.libraryRenderLimit);
            List<LibraryTrackItem> queue;
            if (!hasQuery && prefsMatchIndex && IndexCtrl.CachedMergedTrackQueue.Count == filtered.Count) {
                queue = IndexCtrl.CachedMergedTrackQueue;
            } else {
                queue = new List<LibraryTrackItem>(showCount);
                for (int i = 0; i < showCount; i++) {
                    LibraryTrackItem chosen = RowBuilder.PickPreferredVariant(filtered[i]);
                    if (chosen != null) {
                        queue.Add(chosen);
                    }
                }
            }
            int renderCount = Math.Min(showCount, queue.Count);
            tabCacheEntry.TotalShowCount = renderCount;
            tabCacheEntry.Step = 1;
            tabCacheEntry.AppendAction = i => {
                LibraryMergedTrack m = filtered[i];
                LibraryTrackItem chosen = queue[i];
                tabContainer.AddView(
                    RowBuilder.BuildLibraryTrackRow(
                        chosen,
                        queue,
                        i,
                        showThumb: true,
                        badgeOverride: m.Variants.Count > 1 ? m.CombinedBadgeLabel : null,
                        allVariantsForHighlight: m.Variants),
                    new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                        BottomMargin = ui.Shell.Helpers.Dp(6)
                    });
            };
            tabCacheEntry.OnCompleteAction = () => RowBuilder.AddLoadMoreIfNeeded(filtered.Count, renderCount, tabContainer);
            return tabCacheEntry;
        }

        if (category == CavernizeAndroid.Ui.LibraryCategory.Artists) {
            List<(LibraryArtistGroup Art, List<LibraryMergedTrack> Merged)> filtered = ui.MusicRefs.cachedQueryArtists;
            tabCacheEntry.ItemCount = filtered.Count;
            if (filtered.Count == 0) {
                RowBuilder.RenderLibraryEmptyCard(hasAnyActiveFilter && ui.MusicRefs.librarySnapshot.Tracks.Count > 0, tabContainer);
                tabCacheEntry.IsComplete = true;
                return tabCacheEntry;
            }

            int showCount = Math.Min(filtered.Count, ui.MusicRefs.libraryRenderLimit);
            tabCacheEntry.TotalShowCount = showCount;
            tabCacheEntry.Step = 1;
            tabCacheEntry.AppendAction = i => {
                LibraryArtistGroup art = filtered[i].Art;
                List<LibraryMergedTrack> merged = filtered[i].Merged;
                List<LibraryTrackItem> artQueue;
                int albumCnt;
                if (IndexCtrl.CachedArtistMeta.TryGetValue(art, out var meta) && meta.Queue != null && prefsMatchIndex) {
                    artQueue = meta.Queue;
                    albumCnt = meta.DistinctAlbumCount;
                } else {
                    artQueue = new List<LibraryTrackItem>(merged.Count);
                    HashSet<string> albums = meta.DistinctAlbumCount > 0 ? null : new(StringComparer.OrdinalIgnoreCase);
                    for (int j = 0; j < merged.Count; j++) {
                        LibraryTrackItem pref = RowBuilder.PickPreferredVariant(merged[j]);
                        if (pref != null) artQueue.Add(pref);
                        if (albums != null) {
                            string albKey = string.IsNullOrWhiteSpace(merged[j].Primary.Album)
                                ? merged[j].Primary.FolderPath
                                : merged[j].Primary.Album;
                            if (!string.IsNullOrEmpty(albKey)) albums.Add(albKey);
                        }
                    }
                    albumCnt = meta.DistinctAlbumCount > 0 ? meta.DistinctAlbumCount : Math.Max(1, albums.Count);
                }
                LinearLayout row = RowBuilder.BuildGroupRow(
                    art.Artist,
                    $"{string.Format(ui.S["LibAlbumsCount"], albumCnt)} • {string.Format(ui.S["LibSongsCount"], merged.Count)}",
                    artQueue.Count > 0 ? artQueue[0] : null,
                    artQueue,
                    () => {
                        ui.MusicRefs.selectedLibraryArtist = art.Artist;
                        ui.MusicRefs.libraryRenderLimit = 72;
                        ViewsCtrl.RenderLibraryView();
                    });
                tabContainer.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            };
            tabCacheEntry.OnCompleteAction = () => RowBuilder.AddLoadMoreIfNeeded(filtered.Count, showCount, tabContainer);
            return tabCacheEntry;
        }

        tabContainer.AddView(RowBuilder.BuildFoldersToolbar());
        List<(LibraryFolderGroup Fld, List<LibraryMergedTrack> Merged)> filteredFolders = ui.MusicRefs.cachedQueryFolders;
        tabCacheEntry.ItemCount = filteredFolders.Count;
        if (filteredFolders.Count == 0) {
            RowBuilder.RenderLibraryEmptyCard(hasAnyActiveFilter && ui.MusicRefs.librarySnapshot.Tracks.Count > 0, tabContainer);
            tabCacheEntry.IsComplete = true;
            return tabCacheEntry;
        }

        int showFolders = Math.Min(filteredFolders.Count, ui.MusicRefs.libraryRenderLimit);
        tabCacheEntry.TotalShowCount = showFolders;
        tabCacheEntry.Step = 1;
        tabCacheEntry.AppendAction = i => {
            LibraryFolderGroup fld = filteredFolders[i].Fld;
            List<LibraryMergedTrack> merged = filteredFolders[i].Merged;
            List<LibraryTrackItem> fldQueue;
            if (IndexCtrl.CachedFolderQueues.TryGetValue(fld, out var preQueue) && preQueue != null && prefsMatchIndex) {
                fldQueue = preQueue;
            } else {
                fldQueue = new List<LibraryTrackItem>(merged.Count);
                for (int j = 0; j < merged.Count; j++) {
                    LibraryTrackItem pref = RowBuilder.PickPreferredVariant(merged[j]);
                    if (pref != null) fldQueue.Add(pref);
                }
            }
            LibraryFolderGroup capturedFld = fld;
            LinearLayout row = RowBuilder.BuildGroupRow(
                fld.FolderName,
                $"{string.Format(ui.S["LibSongsCount"], merged.Count)} • {fld.FolderPath}",
                fldQueue.Count > 0 ? fldQueue[0] : null,
                fldQueue,
                () => {
                    ui.MusicRefs.selectedLibraryFolder = capturedFld;
                    ui.MusicRefs.libraryRenderLimit = 72;
                    ViewsCtrl.RenderLibraryView();
                },
                isFolder: true,
                onHideFolder: () => ViewsCtrl.HideFolderFromLibrary(capturedFld));
            tabContainer.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });
        };
        tabCacheEntry.OnCompleteAction = () => RowBuilder.AddLoadMoreIfNeeded(filteredFolders.Count, showFolders, tabContainer);
        return tabCacheEntry;
    }

    /// <summary>
    /// W62.6: Gently pre-warms the remaining cold root Library tabs (Albums/Tracks/Artists/Folders) into
    /// detached off-screen containers (3 items/frame) once the active tab finishes, eliminating cold-start
    /// category-switching jank while cancelling immediately on any user interaction.
    /// </summary>
    public void ScheduleLibraryIdlePrewarm(int myRenderGen) {
        if (ui.ShellState.uiDestroyed || ui.MusicRefs.libraryListHost == null || ui.MusicRefs.librarySnapshot == null || IndexCtrl.IsLibraryBaseIndexStale()) {
            return;
        }
        string q = (ui.MusicRefs.librarySearchQuery ?? "").Trim();
        if (!string.IsNullOrEmpty(q) ||
            ui.MusicRefs.selectedLibraryAlbum != null ||
            !string.IsNullOrEmpty(ui.MusicRefs.selectedLibraryArtist) ||
            ui.MusicRefs.selectedLibraryFolder != null) {
            return;
        }
        if (IndexCtrl.LibraryIdlePrewarmRunnable != null) {
            ui.MusicRefs.libraryListHost.RemoveCallbacks(IndexCtrl.LibraryIdlePrewarmRunnable);
            IndexCtrl.LibraryIdlePrewarmRunnable = null;
        }

        string loadedPath = ui.Host.LoadedFile?.Path ?? "";
        string prefFmt = ui.ShellState.preferredFormatVariantKey ?? "";
        bool prefsMatchIndex = IndexCtrl.CachedBuiltPrefCategory == ui.ShellState.preferredAudioCategory &&
            string.Equals(IndexCtrl.CachedBuiltPrefFormatKey, prefFmt, StringComparison.OrdinalIgnoreCase);
        bool hasAnyActiveFilter = ui.Store.LibraryFilterMode > 0
            || ui.Store.LibraryMediaTypeFilter > 0
            || ui.Store.LibraryFolderFilterMode > 0
            || ui.Store.SmartCleanHiddenFolders.Count > 0
            || ui.Store.LibraryHideNonMusic;

        int targetIdx = -1;
        for (int i = 0; i < CachedLibraryTabViews.Length; i++) {
            CachedLibraryTabView e = CachedLibraryTabViews[i];
            bool validAndDone = e != null &&
                e.IsComplete &&
                e.Container != null &&
                e.Snap == ui.MusicRefs.librarySnapshot &&
                e.Revision == ui.MusicRefs.libraryFilterRevision &&
                e.Limit == ui.MusicRefs.libraryRenderLimit &&
                e.PrefCategory == ui.ShellState.preferredAudioCategory &&
                string.Equals(e.PrefFormatKey, prefFmt, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Query, q, StringComparison.Ordinal) &&
                ((CavernizeAndroid.Ui.LibraryCategory)i != CavernizeAndroid.Ui.LibraryCategory.Tracks || string.Equals(e.LoadedPath, loadedPath, StringComparison.OrdinalIgnoreCase));
            if (!validAndDone) {
                targetIdx = i;
                break;
            }
        }
        if (targetIdx < 0) {
            return;
        }

        CavernizeAndroid.Ui.LibraryCategory targetCat = (CavernizeAndroid.Ui.LibraryCategory)targetIdx;
        CachedLibraryTabView existing = CachedLibraryTabViews[targetIdx];
        bool canResume = existing != null &&
            existing.Container != null &&
            existing.AppendAction != null &&
            existing.Snap == ui.MusicRefs.librarySnapshot &&
            existing.Revision == ui.MusicRefs.libraryFilterRevision &&
            existing.Limit == ui.MusicRefs.libraryRenderLimit &&
            existing.PrefCategory == ui.ShellState.preferredAudioCategory &&
            string.Equals(existing.PrefFormatKey, prefFmt, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.Query, q, StringComparison.Ordinal) &&
            (targetCat != CavernizeAndroid.Ui.LibraryCategory.Tracks || string.Equals(existing.LoadedPath, loadedPath, StringComparison.OrdinalIgnoreCase));

        CachedLibraryTabView entry = canResume ? existing : null;
        const int PrewarmBatchItems = 3;

        IndexCtrl.LibraryIdlePrewarmRunnable = new Java.Lang.Runnable(() => {
            if (ui.ShellState.uiDestroyed || myRenderGen != ui.MusicRefs.libraryRenderGeneration || ui.MusicRefs.libraryListHost == null || ui.MusicRefs.librarySnapshot == null) {
                IndexCtrl.LibraryIdlePrewarmRunnable = null;
                return;
            }
            if (entry == null) {
                entry = CreateRootLibraryTabCacheEntry(
                    targetCat, q, loadedPath, prefFmt, prefsMatchIndex, hasAnyActiveFilter, hasQuery: false);
                CachedLibraryTabViews[targetIdx] = entry;
            }
            if (entry.IsComplete || entry.AppendAction == null) {
                IndexCtrl.LibraryIdlePrewarmRunnable = null;
                ScheduleLibraryIdlePrewarm(myRenderGen);
                return;
            }
            int batchEnd = Math.Min(entry.TotalShowCount, entry.RenderedCount + PrewarmBatchItems * entry.Step);
            for (int idx = entry.RenderedCount; idx < batchEnd; idx += entry.Step) {
                entry.AppendAction(idx);
                entry.RenderedCount = Math.Min(entry.TotalShowCount, idx + entry.Step);
            }
            if (entry.RenderedCount < entry.TotalShowCount) {
                ui.MusicRefs.libraryListHost.PostOnAnimation(IndexCtrl.LibraryIdlePrewarmRunnable);
            } else {
                entry.OnCompleteAction?.Invoke();
                entry.IsComplete = true;
                IndexCtrl.LibraryIdlePrewarmRunnable = null;
                ScheduleLibraryIdlePrewarm(myRenderGen);
            }
        });
        ui.MusicRefs.libraryListHost.PostDelayed(IndexCtrl.LibraryIdlePrewarmRunnable, 200);
    }
}
