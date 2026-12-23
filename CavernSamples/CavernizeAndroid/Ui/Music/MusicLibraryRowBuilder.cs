using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Builds Music Library cards, group/track rows, action pills, empty/load-more cards,
/// and binds asynchronous artwork thumbnails via <see cref="CavernizeAndroid.Ui.Music.RoundedArtworkView"/>.
/// </summary>
public sealed class MusicLibraryRowBuilder {
    readonly MainUiContext ui;

    MusicLibraryController LibCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryController(ui));
    MusicLibraryIndexController IndexCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    MusicLibraryFilterModalController FilterModalCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryFilterModalController(ui));
    MusicLibraryViewsController ViewsCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryViewsController(ui));

    public MusicLibraryRowBuilder(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    // W62.6: NEVER use Drawable.ConstantState.NewDrawable(Resources) on programmatically created GradientDrawables:
    // Android GradientState defaults to 160 dpi while storing already-Dp()-scaled pixels, so NewDrawable(Resources)
    // re-multiplies corner radius (18dp -> ~68dp giant pill!) and stroke width (1dp -> ~4dp!) on every 2nd+ view.
    public Drawable GetCachedTrackRowDrawable(bool isPlaying) => isPlaying
        ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 64), 16f, ui.ColAccent, 1f)
        : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f, OneUiTheme.GlassRimMid, 1f);

    public Drawable GetCachedGroupCardDrawable() =>
        OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceCard, 18f, OneUiTheme.GlassRimTop, 1f);

    public Drawable GetCachedBadgeDrawable(bool anySpatial) => anySpatial
        ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 52), 6f)
        : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(40, 255, 255, 255), 6f);

    public Drawable GetCachedPillDrawable(bool primary, bool subtleDanger) {
        if (primary) {
            return OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ui.ColAccent, OneUiTheme.PillCornerDp);
        }
        if (subtleDanger) {
            return OneUiTheme.CreateRoundedDrawable(
                ui.Activity,
                OneUiTheme.WithAlpha(OneUiTheme.FunctionalRedFill, 42),
                OneUiTheme.PillCornerDp,
                OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 130),
                0.9f);
        }
        return OneUiTheme.CreateRoundedDrawable(
            ui.Activity,
            OneUiTheme.SurfaceSubTile,
            OneUiTheme.PillCornerDp,
            Color.Argb(40, 255, 255, 255),
            0.9f);
    }

    public LinearLayout BuildGroupActionPill(
        OneUiIconType? icon,
        string label,
        Action onClick,
        bool primary = false,
        bool subtleDanger = false) {
        LinearLayout pill = ui.Shell.Helpers.HRow();
        pill.SetGravity(GravityFlags.Center);
        pill.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5));
        pill.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
        pill.Background = GetCachedPillDrawable(primary, subtleDanger);
        OneUiTheme.AttachRecoil(pill, 0.94f);

        Color fg = subtleDanger ? OneUiTheme.FunctionalRed : ui.ColText;
        if (icon.HasValue) {
            OneUiIconView ico = new(ui.Activity, icon.Value, fg);
            pill.AddView(ico, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(13)) {
                RightMargin = string.IsNullOrEmpty(label) ? 0 : ui.Shell.Helpers.Dp(5)
            });
        }
        if (!string.IsNullOrEmpty(label)) {
            TextView tv = ui.Shell.Helpers.Label(label, 11f, fg);
            tv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Activity), TypefaceStyle.Bold);
            tv.SetIncludeFontPadding(false);
            tv.SetSingleLine(true);
            tv.Ellipsize = TextUtils.TruncateAt.End;
            pill.AddView(tv);
        }
        pill.Click += (_, _) => onClick?.Invoke();
        return pill;
    }

    public LinearLayout BuildFoldersToolbar() {
        LinearLayout bar = ui.Shell.Helpers.HRow();
        bar.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        List<string> dirs = ui.Store.GetLibraryFilterFolders();
        bool scopeActive = ui.Store.LibraryFolderFilterMode > 0 && dirs.Count > 0;
        string scopeTxt = scopeActive ? string.Format(ui.S["LibFoldersChipActive"], dirs.Count) : ui.S["LibFoldersFilter"];
        LinearLayout scopePill = BuildGroupActionPill(OneUiIconType.FolderFilter, scopeTxt, FilterModalCtrl.ShowLibraryFolderFilterDialog, primary: scopeActive);
        LinearLayout explorerPill = BuildGroupActionPill(OneUiIconType.Folder, ui.S["LibOpenExplorer"], () => ui.Shell.Explorer.OpenMediaWithExplorer(switchToTab: 0));
        bar.AddView(scopePill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        bar.AddView(explorerPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        return bar;
    }

    public void AddLoadMoreIfNeeded(int totalCount, int shown, LinearLayout targetHost = null) {
        if (shown >= totalCount) return;
        Button more = ui.Shell.Helpers.PillButton(string.Format(ui.S["LibShowMore"], totalCount - shown), () => {
            ui.MusicRefs.libraryRenderLimit += 72;
            ViewsCtrl.RenderLibraryView();
        });
        (targetHost ?? ui.MusicRefs.libraryListHost).AddView(more, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(6)
        });
    }

    public void RenderLibraryEmptyCard(bool isFilteredEmpty = false, LinearLayout targetHost = null) {
        LinearLayout card = ui.Shell.Helpers.Card();
        TextView tv = ui.Shell.Helpers.Label(isFilteredEmpty ? ui.S["LibEmptyFilteredMedia"] : ui.S["LibEmpty"], 12.5f, OneUiTheme.TextSub);
        tv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        card.AddView(tv);
        if (isFilteredEmpty) {
            LinearLayout btns = ui.Shell.Helpers.HRow();
            Button showAllBtn = ui.Shell.Helpers.PrimaryButton(ui.S["LibResetFiltersBtn"], () => {
                ui.Store.LibraryFilterMode = 0;
                ui.Store.LibraryMediaTypeFilter = 0;
                ui.Store.LibraryFolderFilterMode = 0;
                IndexCtrl.InvalidateLibraryIndexCache();
                LibCtrl.UpdateLibraryFilterStyles();
                ViewsCtrl.RenderLibraryView();
            });
            btns.AddView(showAllBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (ui.MusicRefs.cachedHiddenNoiseCount > 0) {
                Button inspectBtn = ui.Shell.Helpers.PillButton(string.Format(ui.S["LibInspectSmartCleanBtn"], ui.MusicRefs.cachedHiddenNoiseCount), FilterModalCtrl.ShowSmartCleanInspectorModal);
                btns.AddView(inspectBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { LeftMargin = ui.Shell.Helpers.Dp(8) });
            }
            card.AddView(btns);
        } else {
            Button openPicker = ui.Shell.Helpers.PrimaryButton(ui.S["LibOpenExplorer"], () => ui.Shell.Explorer.OpenMediaWithExplorer(switchToTab: 0));
            card.AddView(openPicker);
        }
        (targetHost ?? ui.MusicRefs.libraryListHost).AddView(card);
    }

    public LibraryTrackItem PickPreferredVariant(LibraryMergedTrack m) {
        if (m == null) return null;
        if (m.PreferredVariant != null &&
            IndexCtrl.CachedBuiltPrefCategory == ui.ShellState.preferredAudioCategory &&
            string.Equals(IndexCtrl.CachedBuiltPrefFormatKey, ui.ShellState.preferredFormatVariantKey ?? "", StringComparison.OrdinalIgnoreCase)) {
            return m.PreferredVariant;
        }
        return MediaLibraryService.ResolvePreferredVariant(m, ui.ShellState.preferredAudioCategory, ui.ShellState.preferredFormatVariantKey);
    }

    public LinearLayout BuildAlbumTileCard(LibraryAlbumGroup alb, List<LibraryMergedTrack> visibleMerged) {
        Typeface sfBold = OneUiTheme.GetAppleFontBold(ui.Activity);
        Typeface sfReg = OneUiTheme.GetAppleFontRegular(ui.Activity);

        LinearLayout tile = new(ui.Activity) { Orientation = Orientation.Vertical };
        tile.Background = GetCachedGroupCardDrawable();
        tile.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(10));
        OneUiTheme.AttachRecoil(tile, 0.96f);

        LibraryTrackItem thumbSample = (visibleMerged != null && visibleMerged.Count > 0)
            ? visibleMerged[0].Primary
            : (alb.Tracks.Count > 0 ? alb.Tracks[0] : null);
        int trackCount = visibleMerged?.Count ?? alb.Tracks.Count;

        CavernizeAndroid.Ui.Music.RoundedArtworkView art = new(ui.Activity) {
            PreferredSizeDp = 164,
            FillWidthSquare = true,
            ElevationDp = 0f,
            CornerDp = 14f
        };
        BindThumbAsync(art, thumbSample, alb.AlbumTitle);
        tile.AddView(art, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView titleTv = ui.Shell.Helpers.Label(alb.AlbumTitle, 13f, ui.ColText);
        titleTv.SetTypeface(sfBold, TypefaceStyle.Bold);
        titleTv.SetIncludeFontPadding(false);
        titleTv.SetSingleLine(false);
        titleTv.SetMaxLines(2);
        titleTv.Ellipsize = TextUtils.TruncateAt.End;
        tile.AddView(titleTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        TextView subTv = ui.Shell.Helpers.Label($"{alb.Artist} • {trackCount}", 11f, OneUiTheme.TextMuted);
        subTv.SetTypeface(sfReg, TypefaceStyle.Normal);
        subTv.SetIncludeFontPadding(false);
        subTv.SetSingleLine(false);
        subTv.SetMaxLines(2);
        subTv.Ellipsize = TextUtils.TruncateAt.End;
        tile.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(3)
        });

        tile.Click += (_, _) => {
            ui.MusicRefs.selectedLibraryAlbum = alb;
            ui.MusicRefs.libraryRenderLimit = 72;
            ViewsCtrl.RenderLibraryView();
        };
        return tile;
    }

    public LinearLayout BuildGroupRow(
        string title,
        string sub,
        LibraryTrackItem sample,
        List<LibraryTrackItem> queue,
        Action onOpen,
        bool isFolder = false,
        Action onHideFolder = null) {
        LinearLayout card = new(ui.Activity) { Orientation = Orientation.Vertical };
        card.Background = GetCachedGroupCardDrawable();
        card.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        OneUiTheme.AttachRecoil(card, 0.97f);

        LinearLayout topRow = ui.Shell.Helpers.HRow();
        if (isFolder) {
            topRow.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Folder, OneUiTheme.IconStudioExport, 44),
                new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(44), ui.Shell.Helpers.Dp(44)) { RightMargin = ui.Shell.Helpers.Dp(12) });
        } else {
            CavernizeAndroid.Ui.Music.RoundedArtworkView thumb = new(ui.Activity) { PreferredSizeDp = 44, CornerDp = 10f, ElevationDp = 0f };
            BindThumbAsync(thumb, sample, title);
            topRow.AddView(thumb, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(44), ui.Shell.Helpers.Dp(44)) { RightMargin = ui.Shell.Helpers.Dp(12) });
        }

        LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
        col.SetGravity(GravityFlags.CenterVertical);
        TextView tv = ui.Shell.Helpers.Label(title, 13.5f, ui.ColText);
        tv.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
        tv.SetIncludeFontPadding(false);
        tv.SetSingleLine(false);
        tv.SetMaxLines(2);
        tv.Ellipsize = TextUtils.TruncateAt.End;
        TextView stv = ui.Shell.Helpers.Label(sub, 11f, OneUiTheme.TextMuted);
        stv.SetIncludeFontPadding(false);
        stv.SetSingleLine(false);
        stv.SetMaxLines(2);
        stv.Ellipsize = TextUtils.TruncateAt.End;
        col.AddView(tv);
        col.AddView(stv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(3) });
        topRow.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        card.AddView(topRow);

        LinearLayout actRow = ui.Shell.Helpers.HRow();
        actRow.AddView(
            BuildGroupActionPill(OneUiIconType.Play, ui.S["Play"], () => {
                if (queue != null && queue.Count > 0) ViewsCtrl.OpenLibraryTrack(queue[0], queue, autoPlay: true);
            }, primary: true),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actRow.AddView(
            BuildGroupActionPill(null, ui.S["LibShuffleBtn"], () => ViewsCtrl.PlayLibraryQueueShuffled(queue)),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                RightMargin = isFolder && onHideFolder != null ? ui.Shell.Helpers.Dp(6) : 0
            });
        if (isFolder && onHideFolder != null) {
            actRow.AddView(
                BuildGroupActionPill(OneUiIconType.CleanFilter, ui.S["LibHideFolderBtn"], onHideFolder, subtleDanger: true),
                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        }
        card.AddView(actRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });

        topRow.Click += (_, _) => onOpen?.Invoke();
        card.Click += (_, _) => onOpen?.Invoke();
        return card;
    }

    public LinearLayout BuildLibraryTrackRow(
        LibraryTrackItem item,
        IReadOnlyList<LibraryTrackItem> queue,
        int indexInQueue,
        bool showThumb = true,
        string badgeOverride = null,
        IReadOnlyList<LibraryTrackItem> allVariantsForHighlight = null) {
        string loadedPath = ui.Host.LoadedFile?.Path;
        bool isPlayingThis = false;
        if (loadedPath != null) {
            if (string.Equals(loadedPath, item.FilePath, StringComparison.OrdinalIgnoreCase)) {
                isPlayingThis = true;
            } else if (allVariantsForHighlight != null) {
                for (int vIdx = 0; vIdx < allVariantsForHighlight.Count; vIdx++) {
                    if (string.Equals(loadedPath, allVariantsForHighlight[vIdx].FilePath, StringComparison.OrdinalIgnoreCase)) {
                        isPlayingThis = true;
                        break;
                    }
                }
            }
        }

        LinearLayout row = ui.Shell.Helpers.HRow();
        row.Background = GetCachedTrackRowDrawable(isPlayingThis);
        row.SetMinimumHeight(ui.Shell.Helpers.Dp(62));
        row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(9));
        OneUiTheme.AttachRecoil(row, 0.97f);

        if (showThumb) {
            CavernizeAndroid.Ui.Music.RoundedArtworkView thumb = new(ui.Activity) { PreferredSizeDp = 44, CornerDp = 10f, ElevationDp = 0f };
            BindThumbAsync(thumb, item, item.Title);
            row.AddView(thumb, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(44), ui.Shell.Helpers.Dp(44)) { RightMargin = ui.Shell.Helpers.Dp(11) });
        } else {
            string numStr = item.TrackNumber > 0 ? $"{item.TrackNumber}" : $"{indexInQueue + 1}";
            TextView numTv = ui.Shell.Helpers.Label(numStr, 12.5f, isPlayingThis ? OneUiTheme.PrimaryHigh : OneUiTheme.TextMuted);
            numTv.Gravity = GravityFlags.Center;
            numTv.SetIncludeFontPadding(false);
            numTv.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
            row.AddView(numTv, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(8) });
        }

        LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
        col.SetGravity(GravityFlags.CenterVertical);
        TextView titleTv = ui.Shell.Helpers.Label(item.Title, 13.5f, isPlayingThis ? OneUiTheme.PrimaryHigh : ui.ColText);
        titleTv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Activity), TypefaceStyle.Bold);
        titleTv.SetIncludeFontPadding(false);
        titleTv.SetSingleLine(false);
        titleTv.SetMaxLines(2);
        titleTv.Ellipsize = TextUtils.TruncateAt.End;

        bool hasArtist = !string.IsNullOrWhiteSpace(item.Artist);
        bool hasAlbum = !string.IsNullOrWhiteSpace(item.Album);
        string subLine = (hasArtist && hasAlbum)
            ? $"{item.Artist} — {item.Album}"
            : (hasArtist ? item.Artist : (hasAlbum ? item.Album : item.FolderName));
        TextView subTv = ui.Shell.Helpers.Label(subLine, 11f, OneUiTheme.TextMuted);
        subTv.SetIncludeFontPadding(false);
        subTv.SetSingleLine(false);
        subTv.SetMaxLines(2);
        subTv.Ellipsize = TextUtils.TruncateAt.End;
        col.AddView(titleTv);
        col.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(3) });
        row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

        // Spatial / Container format badge (or merged ATMOS + FLAC badge) & duration column
        LinearLayout rightCol = new(ui.Activity) { Orientation = Orientation.Vertical };
        rightCol.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
        string badgeLabel = !string.IsNullOrEmpty(badgeOverride)
            ? badgeOverride
            : (!string.IsNullOrEmpty(item.AudioBadge) && item.AudioBadge != item.FormatBadge
                ? $"{item.FormatBadge} • {item.AudioBadge}"
                : item.FormatBadge);
        if (string.IsNullOrWhiteSpace(badgeLabel)) {
            badgeLabel = item.IsVideo ? ui.S["LibVideoBadge"] : ui.S["AudioBadgeDefault"];
        }
        bool anySpatial = item.IsSpatial;
        bool anySurround = item.IsSurround;
        if ((!anySpatial || !anySurround) && allVariantsForHighlight != null) {
            for (int vIdx = 0; vIdx < allVariantsForHighlight.Count; vIdx++) {
                LibraryTrackItem v = allVariantsForHighlight[vIdx];
                if (v.IsSpatial) anySpatial = true;
                if (v.IsSurround) anySurround = true;
                if (anySpatial && anySurround) break;
            }
        }
        Color badgeTextCol = anySpatial
            ? OneUiTheme.PrimaryHigh
            : (anySurround ? OneUiTheme.PeachText : OneUiTheme.TextMuted);
        TextView fmtTv = ui.Shell.Helpers.Label(badgeLabel, 9.5f, badgeTextCol);
        fmtTv.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
        fmtTv.SetIncludeFontPadding(false);
        fmtTv.SetSingleLine(true);
        fmtTv.Ellipsize = TextUtils.TruncateAt.End;
        fmtTv.SetMaxWidth(ui.Shell.Helpers.Dp(126));
        fmtTv.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(3));
        fmtTv.Background = GetCachedBadgeDrawable(anySpatial);
        rightCol.AddView(fmtTv);

        if (item.DurationMs > 0) {
            TimeSpan ts = TimeSpan.FromMilliseconds(item.DurationMs);
            TextView durTv = ui.Shell.Helpers.Label(ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss"), 10f, OneUiTheme.TextMuted);
            durTv.SetIncludeFontPadding(false);
            durTv.SetPadding(0, ui.Shell.Helpers.Dp(3), 0, 0);
            rightCol.AddView(durTv);
        }
        row.AddView(rightCol);

        row.Click += (_, _) => ViewsCtrl.OpenLibraryTrack(item, queue, autoPlay: true);
        return row;
    }

    internal async void BindThumbAsync(CavernizeAndroid.Ui.Music.RoundedArtworkView target, LibraryTrackItem item, string seedTitle) {
        if (target == null) return;
        Bitmap cached = item != null ? MediaLibraryService.TryGetCachedThumbnail(item.CacheKey) : null;
        if (CavernizeAndroid.Ui.Music.MusicNowPlayingController.IsBitmapUsable(cached)) {
            target.SetArtwork(cached, OneUiTheme.Primary);
            return;
        }
        target.SetArtwork(ui.ShellState.defaultFallbackCover ??= MediaMetadataHelper.CreateSpatialFallbackArtwork("Cavernize", OneUiTheme.PrimaryHigh, OneUiTheme.Secondary, 256), OneUiTheme.Primary);
        if (item == null) return;

        string expectedKey = item.CacheKey;
        target.Tag = expectedKey;
        try {
            Bitmap loaded = await MediaLibraryService.LoadThumbnailAsync(ui.Activity, item, 220).ConfigureAwait(false);
            if (!CavernizeAndroid.Ui.Music.MusicNowPlayingController.IsBitmapUsable(loaded) || ui.ShellState.uiDestroyed) return;
            ui.Activity.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed || !CavernizeAndroid.Ui.Music.MusicNowPlayingController.IsBitmapUsable(loaded)) return;
                if (string.Equals(target.Tag?.ToString(), expectedKey, StringComparison.Ordinal)) {
                    target.SetArtwork(loaded, OneUiTheme.Primary);
                }
            });
        } catch {
            // Keep fallback cover safely
        }
    }
}
