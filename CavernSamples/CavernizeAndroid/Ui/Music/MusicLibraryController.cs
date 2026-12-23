using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Builds and coordinates the In-App Music Library shell (search bar, category segmented capsule,
/// media/quality/sort/Smart-Clean filter bar, incremental media scan, and async index load).
/// </summary>
public sealed class MusicLibraryController {
    readonly MainUiContext ui;

    MusicLibraryIndexController IndexCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    MusicLibraryFilterModalController FilterModalCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryFilterModalController(ui));
    MusicLibraryViewsController ViewsCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryViewsController(ui));
    MusicLibraryTabCacheController TabCacheCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryTabCacheController(ui));

    public MusicLibraryController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    sealed class LibrarySearchClearIconView : View {
        readonly Paint strokePaint = new(PaintFlags.AntiAlias) {
            StrokeCap = Paint.Cap.Round
        };

        public LibrarySearchClearIconView(Context ctx, Color color) : base(ctx) {
            strokePaint.Color = color;
        }

        protected override void OnDraw(Canvas canvas) {
            base.OnDraw(canvas);
            float w = Width;
            float h = Height;
            if (w <= 0f || h <= 0f) return;
            float pad = Math.Min(w, h) * 0.28f;
            strokePaint.StrokeWidth = Math.Max(1.6f, Math.Min(w, h) * 0.14f);
            canvas.DrawLine(pad, pad, w - pad, h - pad, strokePaint);
            canvas.DrawLine(w - pad, pad, pad, h - pad, strokePaint);
        }
    }

    (LinearLayout pill, OneUiIconView ico, TextView txt) MakeCompactSpatialPill(
        OneUiIconType iconType, string text, Typeface tf, Action onClick) {
        LinearLayout pill = ui.Shell.Helpers.HRow();
        pill.SetGravity(GravityFlags.Center);
        pill.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
        pill.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4));
        OneUiTheme.AttachRecoil(pill, 0.93f);

        OneUiIconView ico = new(ui.Activity, iconType, ui.ColText);
        TextView tv = ui.Shell.Helpers.Label(text, 10.2f, ui.ColText);
        tv.SetTypeface(tf, TypefaceStyle.Bold);
        tv.SetIncludeFontPadding(false);
        tv.Gravity = GravityFlags.Center;
        tv.SetSingleLine(false);
        tv.SetMaxLines(2);
        tv.Ellipsize = TextUtils.TruncateAt.End;

        pill.AddView(ico, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(12)) { RightMargin = ui.Shell.Helpers.Dp(3) });
        pill.AddView(tv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        pill.Click += (_, _) => onClick?.Invoke();
        return (pill, ico, tv);
    }

    public LinearLayout BuildInAppLibrarySection(Typeface sfBold, Typeface sfSemi, Typeface sfReg) {
        LinearLayout box = new(ui.Activity) { Orientation = Orientation.Vertical };

        // 1. Search Pill (180ms debounce + Clear 'X') + Refresh Button
        LinearLayout searchRow = ui.Shell.Helpers.HRow();
        searchRow.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));

        LinearLayout searchPill = ui.Shell.Helpers.HRow();
        searchPill.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(5));
        searchPill.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceElevated, 999f);
        OneUiIconView srchIco = new(ui.Activity, OneUiIconType.Search, OneUiTheme.TextMuted);

        ui.MusicRefs.librarySearchInput = new EditText(ui.Activity) {
            Hint = ui.S["LibSearchHint"],
            TextSize = 12.5f,
            ImeOptions = Android.Views.InputMethods.ImeAction.Search
        };
        ui.MusicRefs.librarySearchInput.SetTypeface(sfReg, TypefaceStyle.Normal);
        ui.MusicRefs.librarySearchInput.SetTextColor(ui.ColText);
        ui.MusicRefs.librarySearchInput.SetHintTextColor(ui.ColMuted);
        ui.MusicRefs.librarySearchInput.SetBackgroundColor(Color.Transparent);
        ui.MusicRefs.librarySearchInput.SetSingleLine(true);
        ui.MusicRefs.librarySearchInput.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2));

        ui.MusicRefs.librarySearchClearBtn = new FrameLayout(ui.Activity) {
            Visibility = ViewStates.Gone,
            ContentDescription = ui.S["LibClearSearchDesc"]
        };
        ui.MusicRefs.librarySearchClearBtn.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(36, 255, 255, 255), 99f);
        OneUiTheme.AttachRecoil(ui.MusicRefs.librarySearchClearBtn, 0.88f);
        ui.MusicRefs.librarySearchClearBtn.AddView(new LibrarySearchClearIconView(ui.Activity, OneUiTheme.TextMuted),
            new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(12)) { Gravity = GravityFlags.Center });
        ui.MusicRefs.librarySearchClearBtn.Click += (_, _) => {
            CancelLibrarySearchDebounce();
            ui.MusicRefs.librarySearchQuery = "";
            ui.MusicRefs.libraryRenderLimit = 72;
            if (ui.MusicRefs.librarySearchInput != null && !string.IsNullOrEmpty(ui.MusicRefs.librarySearchInput.Text)) {
                ui.MusicRefs.librarySearchInput.Text = "";
            } else {
                ViewsCtrl.RenderLibraryView();
            }
        };

        ui.MusicRefs.librarySearchInput.TextChanged += (_, _) => {
            string raw = ui.MusicRefs.librarySearchInput.Text ?? "";
            if (ui.MusicRefs.librarySearchClearBtn != null) {
                ui.MusicRefs.librarySearchClearBtn.Visibility = string.IsNullOrEmpty(raw) ? ViewStates.Gone : ViewStates.Visible;
            }
            CancelLibrarySearchDebounce();
            if (string.IsNullOrEmpty(raw)) {
                bool changed = !string.IsNullOrEmpty(ui.MusicRefs.librarySearchQuery);
                ui.MusicRefs.librarySearchQuery = "";
                ui.MusicRefs.libraryRenderLimit = 72;
                if (changed || ui.Music.Core.IsLibrarySectionOpen) {
                    ViewsCtrl.RenderLibraryView();
                }
                return;
            }
            if (string.Equals(raw, ui.MusicRefs.librarySearchQuery, StringComparison.Ordinal)) {
                return;
            }
            ui.ShellState.uiHandler ??= new Handler(Looper.MainLooper);
            ui.MusicRefs.librarySearchDebounceRunnable = new Java.Lang.Runnable(() => {
                if (ui.ShellState.uiDestroyed) return;
                ui.MusicRefs.librarySearchQuery = ui.MusicRefs.librarySearchInput?.Text ?? "";
                ui.MusicRefs.libraryRenderLimit = 72;
                ViewsCtrl.RenderLibraryView();
            });
            ui.ShellState.uiHandler.PostDelayed(ui.MusicRefs.librarySearchDebounceRunnable, 180);
        };

        searchPill.AddView(srchIco, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        searchPill.AddView(ui.MusicRefs.librarySearchInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        searchPill.AddView(ui.MusicRefs.librarySearchClearBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ui.Shell.Helpers.Dp(26)));
        searchRow.AddView(searchPill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });

        FrameLayout refreshBtn = ui.Music.Core.MakeAppleCircleIconBtn(OneUiIconType.Refresh, () => RefreshLibraryScanAsync(force: true));
        searchRow.AddView(refreshBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ui.Shell.Helpers.Dp(38)));
        box.AddView(searchRow);

        // 2. Non-Scrolling Segmented Category Capsule: [ Albums | Tracks | Artists | Folders ]
        LinearLayout catCapsule = ui.Shell.Helpers.HRow();
        catCapsule.SetPadding(ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3));
        catCapsule.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(46, 255, 255, 255), 999f, Color.Argb(38, 255, 255, 255), 1f);
        (CavernizeAndroid.Ui.LibraryCategory cat, string title)[] cats = [
            (CavernizeAndroid.Ui.LibraryCategory.Albums, ui.S["LibAlbums"]),
            (CavernizeAndroid.Ui.LibraryCategory.Tracks, ui.S["LibTracks"]),
            (CavernizeAndroid.Ui.LibraryCategory.Artists, ui.S["LibArtists"]),
            (CavernizeAndroid.Ui.LibraryCategory.Folders, ui.S["LibFolders"])
        ];
        ui.MusicRefs.libCatTabs = new TextView[cats.Length];
        for (int i = 0; i < cats.Length; i++) {
            int idx = i;
            CavernizeAndroid.Ui.LibraryCategory c = cats[i].cat;
            TextView tabTv = new(ui.Activity) {
                Text = cats[i].title,
                TextSize = 11.5f,
                Gravity = GravityFlags.Center
            };
            tabTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
            tabTv.SetIncludeFontPadding(false);
            tabTv.SetSingleLine(true);
            tabTv.Ellipsize = TextUtils.TruncateAt.End;
            tabTv.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(6));
            OneUiTheme.AttachRecoil(tabTv, 0.94f);
            tabTv.Click += (_, _) => {
                if (ui.MusicRefs.libraryCategory == c &&
                    ui.MusicRefs.selectedLibraryAlbum == null &&
                    string.IsNullOrEmpty(ui.MusicRefs.selectedLibraryArtist) &&
                    ui.MusicRefs.selectedLibraryFolder == null &&
                    ui.MusicRefs.libraryListHost?.ChildCount > 0) {
                    return;
                }
                int prevCatIdx = (int)ui.MusicRefs.libraryCategory;
                int nextCatIdx = (int)c;
                ui.MusicRefs.libraryCategory = c;
                ui.MusicRefs.selectedLibraryAlbum = null;
                ui.MusicRefs.selectedLibraryArtist = null;
                ui.MusicRefs.selectedLibraryFolder = null;
                ui.MusicRefs.libraryRenderLimit = 72;
                UpdateLibraryCatStyles();
                bool animateSlide = ui.MusicRefs.libraryListHost != null && prevCatIdx != nextCatIdx;
                IndexCtrl.PendingLibraryCategorySlideDelayMs = animateSlide ? 185 : 0;
                ViewsCtrl.RenderLibraryView();
                if (animateSlide) {
                    int span = Math.Abs(nextCatIdx - prevCatIdx);
                    float dir = nextCatIdx > prevCatIdx ? 1f : -1f;
                    float distPx = ui.Shell.Helpers.Dp(Math.Min(72, 32 * span));
                    ui.MusicRefs.libraryListHost.Animate()?.Cancel();
                    OneUiMotionBlur.ClearMotionBlur(ui.MusicRefs.libraryListHost);
                    ui.MusicRefs.libraryListHost.TranslationX = dir * distPx;
                    ui.MusicRefs.libraryListHost.Alpha = 0.72f;
                    ui.MusicRefs.libraryListHost.ScaleX = 1f;
                    ui.MusicRefs.libraryListHost.ScaleY = 1f;
                    ui.MusicRefs.libraryListHost.Animate()
                        .TranslationX(0f)
                        .Alpha(1f)
                        .SetDuration(175)
                        .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
                        .Start();
                }
            };
            ui.MusicRefs.libCatTabs[idx] = tabTv;
            catCapsule.AddView(tabTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }
        box.AddView(catCapsule, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 3. Single Unified Chip & Action Bar: [All|Music|Videos] | [Audio Filter] | [Sort] | [Smart Clean (N)]
        HorizontalScrollView filtScroll = new(ui.Activity) {
            HorizontalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.Never
        };
        LinearLayout filtRow = ui.Shell.Helpers.HRow();
        filtRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));

        LinearLayout mediaTypeGroup = ui.Shell.Helpers.HRow();
        mediaTypeGroup.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2));
        mediaTypeGroup.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 999f, Color.Argb(34, 255, 255, 255), 0.8f);
        (int mediaMode, string mediaLabel)[] mediaChoices = [
            (0, ui.S["LibMediaAll"]),
            (1, ui.S["LibMediaMusic"]),
            (2, ui.S["LibMediaVideos"])
        ];
        ui.MusicRefs.libMediaTypeTabs = new TextView[mediaChoices.Length];
        for (int i = 0; i < mediaChoices.Length; i++) {
            int mMode = mediaChoices[i].mediaMode;
            TextView mTv = new(ui.Activity) {
                Text = mediaChoices[i].mediaLabel,
                TextSize = 10.8f,
                Gravity = GravityFlags.Center
            };
            mTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
            mTv.SetIncludeFontPadding(false);
            mTv.SetSingleLine(true);
            mTv.Ellipsize = TextUtils.TruncateAt.End;
            mTv.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
            mTv.SetMinimumHeight(ui.Shell.Helpers.Dp(26));
            OneUiTheme.AttachRecoil(mTv, 0.94f);
            mTv.Click += (_, _) => {
                if (ui.Store.LibraryMediaTypeFilter == mMode) return;
                ui.Store.LibraryMediaTypeFilter = mMode;
                ui.MusicRefs.libraryRenderLimit = 72;
                IndexCtrl.InvalidateLibraryIndexCache();
                UpdateLibraryFilterStyles();
                ViewsCtrl.RenderLibraryView();
            };
            ui.MusicRefs.libMediaTypeTabs[i] = mTv;
            mediaTypeGroup.AddView(mTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(26)));
        }
        filtRow.AddView(mediaTypeGroup, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(6) });

        (ui.MusicRefs.libQualityFilterBtn, ui.MusicRefs.libQualityFilterIcon, ui.MusicRefs.libQualityFilterText) = MakeCompactSpatialPill(
            OneUiIconType.Sparkles, ui.S["LibQualityAll"], sfSemi, FilterModalCtrl.ShowLibraryQualityFilterDialog);
        ui.MusicRefs.libQualityFilterBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5));
        filtRow.AddView(ui.MusicRefs.libQualityFilterBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(6) });

        (ui.MusicRefs.libSortBtn, ui.MusicRefs.libSortIcon, ui.MusicRefs.libSortText) = MakeCompactSpatialPill(
            OneUiIconType.Sliders, ui.S["LibSortPrefix"], sfSemi, FilterModalCtrl.ShowLibrarySortDialog);
        ui.MusicRefs.libSortBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5));
        filtRow.AddView(ui.MusicRefs.libSortBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(6) });

        (ui.MusicRefs.libNoiseToggleBtn, ui.MusicRefs.libNoiseToggleIcon, ui.MusicRefs.libNoiseToggleText) = MakeCompactSpatialPill(
            OneUiIconType.CleanFilter, ui.S["LibHideNoise"], sfSemi, FilterModalCtrl.ShowSmartCleanInspectorModal);
        ui.MusicRefs.libNoiseToggleBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5));
        filtRow.AddView(ui.MusicRefs.libNoiseToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(6) });

        (ui.MusicRefs.libFolderScopeChip, ui.MusicRefs.libFolderScopeIcon, ui.MusicRefs.libFolderScopeText) = MakeCompactSpatialPill(
            OneUiIconType.FolderFilter, ui.S["LibFoldersChipLabel"], sfSemi, FilterModalCtrl.ShowLibraryFolderFilterDialog);
        ui.MusicRefs.libFolderScopeChip.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(5));
        ui.MusicRefs.libFolderScopeChip.Visibility = ViewStates.Gone;
        filtRow.AddView(ui.MusicRefs.libFolderScopeChip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(30)));

        filtScroll.AddView(filtRow);
        box.AddView(filtScroll);

        ui.MusicRefs.libraryStatusText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextMuted);
        ui.MusicRefs.libraryStatusText.SetPadding(ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8));
        box.AddView(ui.MusicRefs.libraryStatusText);

        ui.MusicRefs.libraryListHost = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        TabCacheCtrl.ClearLibraryTabViewCache();
        box.AddView(ui.MusicRefs.libraryListHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        UpdateLibraryCatStyles();
        UpdateLibraryFilterStyles();
        return box;
    }

    public void CancelLibrarySearchDebounce() {
        if (ui.MusicRefs.librarySearchDebounceRunnable != null) {
            ui.ShellState.uiHandler?.RemoveCallbacks(ui.MusicRefs.librarySearchDebounceRunnable);
            ui.MusicRefs.librarySearchDebounceRunnable = null;
        }
    }

    public string GetLibrarySortShortLabel(int sortMode) => sortMode switch {
        1 => ui.S["LibSortArtistAsc"],
        2 => ui.S["LibSortRecentDesc"],
        3 => ui.S["LibSortQualityDesc"],
        _ => ui.S["LibSortTitleAsc"]
    };

    public void UpdateLibraryFilterStyles() {
        if (ui.MusicRefs.libMediaTypeTabs != null) {
            int mediaMode = ui.Store.LibraryMediaTypeFilter;
            for (int i = 0; i < ui.MusicRefs.libMediaTypeTabs.Length; i++) {
                bool sel = mediaMode == i;
                ui.MusicRefs.libMediaTypeTabs[i].Background = sel
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 170), OneUiTheme.PillCornerDp, OneUiTheme.PrimaryHigh, 0.8f)
                    : null;
                ui.MusicRefs.libMediaTypeTabs[i].SetTextColor(sel ? Color.White : OneUiTheme.TextSub);
            }
        }
        if (ui.MusicRefs.libQualityFilterBtn != null) {
            int qMode = Math.Clamp(ui.Store.LibraryFilterMode, 0, 2);
            ui.MusicRefs.libQualityFilterText.Text = qMode switch {
                1 => ui.S["LibFilterSurround"],
                2 => ui.S["LibFilterSpatialOnly"],
                _ => ui.S["LibQualityAll"]
            };
            bool active = qMode > 0;
            ui.MusicRefs.libQualityFilterBtn.Background = active
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 145), OneUiTheme.PillCornerDp, OneUiTheme.PrimaryHigh, 1f)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            Color fg = active ? Color.White : OneUiTheme.TextSub;
            ui.MusicRefs.libQualityFilterIcon.IconColor = fg;
            ui.MusicRefs.libQualityFilterText.SetTextColor(fg);
        }
        if (ui.MusicRefs.libSortBtn != null) {
            int sMode = ui.Store.LibrarySortMode;
            ui.MusicRefs.libSortText.Text = $"{ui.S["LibSortPrefix"]}: {GetLibrarySortShortLabel(sMode)}";
            bool active = sMode > 0;
            ui.MusicRefs.libSortBtn.Background = active
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Tertiary, 115), OneUiTheme.PillCornerDp, OneUiTheme.Tertiary, 1f)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            Color fg = active ? Color.White : OneUiTheme.TextSub;
            ui.MusicRefs.libSortIcon.IconColor = fg;
            ui.MusicRefs.libSortText.SetTextColor(fg);
        }
        SyncSmartCleanChipBadge();
        if (ui.MusicRefs.libFolderScopeChip != null) {
            int fMode = ui.Store.LibraryFolderFilterMode;
            List<string> dirs = ui.Store.GetLibraryFilterFolders();
            bool active = fMode > 0 && dirs.Count > 0;
            ui.MusicRefs.libFolderScopeChip.Visibility = active ? ViewStates.Visible : ViewStates.Gone;
            if (active) {
                ui.MusicRefs.libFolderScopeText.Text = string.Format(ui.S["LibFoldersChipActive"], dirs.Count);
                ui.MusicRefs.libFolderScopeChip.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Tertiary, 120), OneUiTheme.PillCornerDp, OneUiTheme.Tertiary, 1f);
                ui.MusicRefs.libFolderScopeIcon.IconColor = Color.White;
                ui.MusicRefs.libFolderScopeText.SetTextColor(Color.White);
            }
        }
    }

    public void UpdateLibraryCatStyles() {
        if (ui.MusicRefs.libCatTabs == null) return;
        CavernizeAndroid.Ui.LibraryCategory[] cats = [
            CavernizeAndroid.Ui.LibraryCategory.Albums,
            CavernizeAndroid.Ui.LibraryCategory.Tracks,
            CavernizeAndroid.Ui.LibraryCategory.Artists,
            CavernizeAndroid.Ui.LibraryCategory.Folders
        ];
        for (int i = 0; i < ui.MusicRefs.libCatTabs.Length && i < cats.Length; i++) {
            bool sel = ui.MusicRefs.libraryCategory == cats[i];
            ui.MusicRefs.libCatTabs[i].Background = sel
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, ui.ColAccent, OneUiTheme.PillCornerDp)
                : null;
            ui.MusicRefs.libCatTabs[i].SetTextColor(sel ? OneUiTheme.OnPrimary : OneUiTheme.TextSub);
        }
    }

    public void SyncSmartCleanChipBadge() {
        if (ui.MusicRefs.libNoiseToggleBtn == null || ui.MusicRefs.libNoiseToggleText == null || ui.MusicRefs.libNoiseToggleIcon == null) return;
        bool on = ui.Store.LibraryHideNonMusic;
        int hiddenCount = ui.MusicRefs.librarySnapshot != null ? ui.MusicRefs.cachedHiddenNoiseCount : 0;
        ui.MusicRefs.libNoiseToggleText.Text = hiddenCount > 0
            ? string.Format(ui.S["SmartCleanChipBadge"], hiddenCount)
            : ui.S["LibHideNoise"];
        ui.MusicRefs.libNoiseToggleBtn.Background = on
            ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Secondary, 115), OneUiTheme.PillCornerDp, OneUiTheme.Secondary, 1f)
            : (hiddenCount > 0
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalAmber, 70), OneUiTheme.PillCornerDp, OneUiTheme.FunctionalAmber, 1f)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp));
        Color fg = on || hiddenCount > 0 ? Color.White : OneUiTheme.TextSub;
        ui.MusicRefs.libNoiseToggleIcon.IconColor = fg;
        ui.MusicRefs.libNoiseToggleText.SetTextColor(fg);
    }

    public void RefreshLibraryScanAsync(bool force) {
        if (ui.MusicRefs.isLibraryScanning) return;
        ui.MusicRefs.isLibraryScanning = true;
        ui.MusicRefs.isIncrementalSyncRunning = true;
        if (ui.MusicRefs.librarySnapshot == null && ui.MusicRefs.libraryStatusText != null) {
            ui.MusicRefs.libraryStatusText.Text = ui.S["LibScanning"];
        }
        Context appCtx = ui.AppContext;
        Task.Run(async () => {
            try {
                var (snap, added, updated, removed) = await MediaLibraryService.ScanIncrementalAsync(appCtx, force).ConfigureAwait(false);
                if (!ui.IsUiAlive) {
                    ui.MusicRefs.isLibraryScanning = false;
                    ui.MusicRefs.isIncrementalSyncRunning = false;
                    return;
                }
                ui.RunOnUiThreadSafe(() => {
                    ui.MusicRefs.isLibraryScanning = false;
                    ui.MusicRefs.isIncrementalSyncRunning = false;
                    if (!ui.IsUiAlive) return;
                    bool firstLoad = ui.MusicRefs.librarySnapshot == null;
                    bool changed = firstLoad || force || added > 0 || updated > 0 || removed > 0;
                    if (changed) {
                        ui.MusicRefs.librarySnapshot = snap;
                        IndexCtrl.InvalidateLibraryIndexCache();
                    }
                    UpdateLibraryFilterStyles();
                    if (changed) {
                        ViewsCtrl.RenderLibraryView();
                        if ((added > 0 || updated > 0 || removed > 0) && ui.MusicRefs.libraryStatusText != null) {
                            int spatialCount = snap.Tracks.Count(t => t.IsSurround);
                            ui.MusicRefs.libraryStatusText.Text = string.Format(ui.S["LibIncrementalUpdate"], snap.Tracks.Count, spatialCount, added + updated, removed);
                        }
                    } else if (ui.Music.Core.IsLibrarySectionOpen && ui.MusicRefs.librarySnapshot != null && ui.MusicRefs.libraryListHost != null && ui.MusicRefs.libraryListHost.ChildCount == 0 && !ui.MusicRefs.isLibraryIndexBuilding) {
                        ViewsCtrl.RenderLibraryView();
                    }
                });
            } catch (Exception ex) {
                AppLogger.Error("RefreshLibraryScanAsync", ex);
                if (!ui.IsUiAlive) {
                    ui.MusicRefs.isLibraryScanning = false;
                    ui.MusicRefs.isIncrementalSyncRunning = false;
                    return;
                }
                ui.RunOnUiThreadSafe(() => {
                    ui.MusicRefs.isLibraryScanning = false;
                    ui.MusicRefs.isIncrementalSyncRunning = false;
                    if (!ui.IsUiAlive) return;
                });
            }
        });
    }

    public void ScheduleLibraryLoadAndRenderAsync(bool loadCacheFromDisk) {
        if (ui.ShellState.uiDestroyed || ui.Store == null) return;
        MediaLibrarySnapshot currentSnap = loadCacheFromDisk ? null : ui.MusicRefs.librarySnapshot;
        int rev = ui.MusicRefs.libraryFilterRevision;
        int spatialMode = Math.Clamp(ui.Store.LibraryFilterMode, 0, 2);
        int mediaMode = ui.Store.LibraryMediaTypeFilter;
        bool hideNoise = ui.Store.LibraryHideNonMusic;
        int sortMode = ui.Store.LibrarySortMode;
        int folderMode = ui.Store.LibraryFolderFilterMode;
        string foldersJson = ui.Store.LibraryFilterFoldersJson ?? "[]";
        AudioTierCategory? prefCat = ui.ShellState.preferredAudioCategory;
        string prefFmtKey = ui.ShellState.preferredFormatVariantKey ?? "";

        // W63.3: Coalesce duplicate in-flight index requests (e.g. cold startup + typing in search box)
        // so typing "Midnights" never cancels and restarts the single cold index build.
        string fingerprint = $"{(currentSnap != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(currentSnap) : 0)}|{rev}|{spatialMode}|{mediaMode}|{hideNoise}|{sortMode}|{folderMode}|{foldersJson}|{loadCacheFromDisk}|{(int?)prefCat ?? -1}|{prefFmtKey}";
        if (ui.MusicRefs.isLibraryIndexBuilding && string.Equals(ui.MusicRefs.inFlightLibIndexFingerprint, fingerprint, StringComparison.Ordinal)) {
            return;
        }
        ui.MusicRefs.inFlightLibIndexFingerprint = fingerprint;

        int mySeq = Interlocked.Increment(ref ui.MusicRefs.libraryIndexRequestSeq);
        ui.MusicRefs.isLibraryIndexBuilding = true;
        if (ui.MusicRefs.libraryListHost != null && ui.MusicRefs.librarySnapshot == null) {
            ui.MusicRefs.libraryListHost.RemoveAllViews();
        }
        if (ui.MusicRefs.libraryStatusText != null) {
            ui.MusicRefs.libraryStatusText.Text = ui.MusicRefs.isLibraryScanning ? ui.S["LibScanning"] : ui.S["LibraryLoadingCached"];
        }

        Context appCtx = ui.AppContext;
        List<string> selectedFolders = ui.Store.GetLibraryFilterFolders();

        _ = Task.Run(() => {
            try {
                MediaLibrarySnapshot loadedSnap = currentSnap;
                if (loadedSnap == null) {
                    MediaLibrarySnapshot cached = MediaLibraryService.TryLoadCachedSnapshot(appCtx);
                    if (cached != null && cached.Tracks.Count > 0) {
                        loadedSnap = cached;
                    }
                }
                MusicLibraryIndexController.LibraryBaseIndexData built = loadedSnap != null
                    ? MusicLibraryIndexController.BuildLibraryBaseIndexSnapshot(appCtx, loadedSnap, rev, spatialMode, mediaMode, hideNoise, sortMode, folderMode, foldersJson, selectedFolders, prefCat, prefFmtKey)
                    : null;

                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || mySeq != Volatile.Read(ref ui.MusicRefs.libraryIndexRequestSeq)) {
                        return;
                    }
                    ui.MusicRefs.isLibraryIndexBuilding = false;
                    ui.MusicRefs.inFlightLibIndexFingerprint = "";
                    if (loadedSnap != null) {
                        ui.MusicRefs.librarySnapshot = loadedSnap;
                    }
                    if (built != null) {
                        ui.MusicRefs.cachedVisibleTracks = built.VisibleTracks;
                        IndexCtrl.CachedVisibleSpatialCount = built.VisibleSpatialCount;
                        IndexCtrl.CachedBuiltPrefCategory = built.BuiltPrefCategory;
                        IndexCtrl.CachedBuiltPrefFormatKey = built.BuiltPrefFormatKey;
                        ui.MusicRefs.cachedSmartCleanEntries = built.SmartCleanEntries;
                        ui.MusicRefs.cachedHiddenNoiseCount = built.HiddenNoiseCount;
                        ui.MusicRefs.cachedMergedTracks = built.MergedTracks;
                        IndexCtrl.CachedMergedTrackQueue = built.MergedTrackQueue;
                        ui.MusicRefs.cachedAlbumEntries = built.AlbumEntries;
                        ui.MusicRefs.cachedArtistEntries = built.ArtistEntries;
                        ui.MusicRefs.cachedFolderEntries = built.FolderEntries;
                        IndexCtrl.CachedArtistMeta = built.ArtistMeta;
                        IndexCtrl.CachedFolderQueues = built.FolderQueues;
                        string baseBadge = string.Format(ui.S["LibCacheSynced"], built.VisibleTracks.Count, built.VisibleSpatialCount);
                        IndexCtrl.CachedLibraryBadgeText = built.HiddenNoiseCount > 0
                            ? $"{baseBadge} • {string.Format(ui.S["LibHiddenNoiseCount"], built.HiddenNoiseCount)}"
                            : baseBadge;
                        ui.MusicRefs.cachedLibIndexSnap = built.Snapshot;
                        ui.MusicRefs.cachedLibIndexRevision = built.Revision;
                        ui.MusicRefs.cachedLibSpatialMode = built.SpatialMode;
                        ui.MusicRefs.cachedLibMediaMode = built.MediaMode;
                        ui.MusicRefs.cachedLibHideNoise = built.HideNoise;
                        ui.MusicRefs.cachedLibSortMode = built.SortMode;
                        ui.MusicRefs.cachedLibFolderMode = built.FolderMode;
                        ui.MusicRefs.cachedLibFoldersJson = built.FoldersJson;
                        ui.MusicRefs.cachedQueryRevision = -1;
                        TabCacheCtrl.ClearLibraryTabViewCache();
                    }
                    UpdateLibraryFilterStyles();
                    ViewsCtrl.RenderLibraryView();
                    if (loadCacheFromDisk && loadedSnap == null && ui.MusicRefs.librarySnapshot == null &&
                        !ui.MusicRefs.isLibraryScanning && ui.Shell.Permissions.HasAnyMediaReadPermission()) {
                        RefreshLibraryScanAsync(force: false);
                    }
                });
            } catch (Exception ex) {
                AppLogger.Warn("LIBRARY", $"ScheduleLibraryLoadAndRenderAsync failed: {ex.Message}");
                if (!ui.IsUiAlive && mySeq == Volatile.Read(ref ui.MusicRefs.libraryIndexRequestSeq)) {
                    ui.MusicRefs.isLibraryIndexBuilding = false;
                    ui.MusicRefs.inFlightLibIndexFingerprint = null;
                }
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || mySeq != Volatile.Read(ref ui.MusicRefs.libraryIndexRequestSeq)) {
                        return;
                    }
                    ui.MusicRefs.isLibraryIndexBuilding = false;
                    ui.MusicRefs.inFlightLibIndexFingerprint = null;
                    if (ui.MusicRefs.libraryStatusText != null) {
                        ui.MusicRefs.libraryStatusText.Text = string.IsNullOrWhiteSpace(ex.Message)
                            ? ex.GetType().Name
                            : ex.Message;
                    }
                    UpdateLibraryFilterStyles();
                });
            }
        });
    }
}
