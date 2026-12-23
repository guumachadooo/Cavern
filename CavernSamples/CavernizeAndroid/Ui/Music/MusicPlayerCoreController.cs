using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Orchestrates Tab 0 (Library + Now Playing view hierarchy), viewport-responsive spacing,
/// and reusable Apple/One UI 9 transport and pill button builders.
/// </summary>
public sealed class MusicPlayerCoreController {
    readonly MainUiContext ui;

    int lastMusicViewportHeightPx;
    int lastMusicViewportWidthPx;
    int lastMusicScrollHeightPx;
    int lastMusicViewportPadPx = -1;
    bool lastMusicViewportLandscape;
    CavernizeAndroid.Ui.PlayerStageMode? lastMusicViewportStageMode;

    /// <summary>Initializes a new <see cref="MusicPlayerCoreController"/> bound to <paramref name="ui"/>.</summary>
    public MusicPlayerCoreController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal CavernizeAndroid.Ui.PlayerStageMode MusicStageMode { get; set; } = CavernizeAndroid.Ui.PlayerStageMode.Cover;
    internal bool IsLibrarySectionOpen { get; set; } = true;
    internal LinearLayout MusicTabRootPage { get; private set; }
    internal ScrollView MusicNowPlayingScrollView { get; private set; }
    internal LinearLayout MusicNowPlayingSection { get; private set; }
    internal ScrollView MusicLibraryScrollView { get; private set; }
    internal LinearLayout MusicLibrarySection { get; private set; }
    internal FrameLayout MusicSectionStack { get; private set; }
    internal FrameLayout MediaStageFrame { get; private set; }
    internal FrameLayout MusicArtworkSlot { get; private set; }
    internal CavernizeAndroid.Ui.Music.RoundedArtworkView MusicArtworkView { get; private set; }
    internal FrameLayout MusicVideoSlot { get; private set; }
    internal SyncedVideoStageView MusicVideoStage { get; private set; }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;

    MusicPlayerSectionBuilder SectionBuilder => ui.Controllers.GetOrCreate(() => new MusicPlayerSectionBuilder(ui));
    NowPlayingSheetController NowPlayingSheet => ui.Controllers.GetOrCreate(() => new NowPlayingSheetController(ui));
    MiniPlayerBarController MiniPlayerBar => ui.Controllers.GetOrCreate(() => new MiniPlayerBarController(ui));

    public LinearLayout BuildMusicPlayerTab() {
        LinearLayout page = new(Host) { Orientation = Orientation.Vertical };
        MusicTabRootPage = page;
        page.SetGravity(GravityFlags.CenterHorizontal);
        page.SetPadding(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(10));

        Typeface sfBold = OneUiTheme.GetAppleFontBold(Host);
        Typeface sfSemi = OneUiTheme.GetAppleFontSemibold(Host);
        Typeface sfReg = OneUiTheme.GetAppleFontRegular(Host);

        // W55.4.1: Tab 0 is Library directly; Now Playing lives in the Full-Screen Now Playing Sheet (Cover | Lyrics | 3D Stage).

        // ============================================================
        // SECTION A: NOW PLAYING (Zero-Scroll Exact Viewport Fit)
        // ============================================================
        MusicNowPlayingSection = new LinearLayout(Host) { Orientation = Orientation.Vertical };
        MusicNowPlayingSection.SetGravity(GravityFlags.CenterHorizontal);

        // 1. Unified Flexible Stage Container (weight = 1f: fills exact remaining height with 0px scroll)
        MediaStageFrame = new FrameLayout(Host);

        MusicArtworkSlot = new FrameLayout(Host);
        MusicArtworkView = new CavernizeAndroid.Ui.Music.RoundedArtworkView(Host) {
            PreferredSizeDp = 340,
            CornerDp = 16f,
            ScaleX = 0.89f,
            ScaleY = 0.89f
        };
        MusicArtworkView.Click += (_, _) => {
            if (Host.LoadedFile == null) {
                ui.Music.NowPlaying.SetMusicPlayerSection(openLibrary: true);
            } else {
                ui.Music.NowPlaying.SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode.Lyrics);
            }
        };
        MusicArtworkSlot.AddView(MusicArtworkView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent) {
            Gravity = GravityFlags.Center,
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });
        MediaStageFrame.AddView(MusicArtworkSlot, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        // Video Stage (Samsung Video Player + YouTube HUD + CC Subtitles + Portrait/Landscape Fullscreen)
        MusicVideoSlot = new FrameLayout(Host) { Visibility = ViewStates.Gone };
        MusicVideoStage = new SyncedVideoStageView(Host, S["VideoSyncBadge"]);
        MusicVideoStage.PlayPauseRequested += ui.Sound.Transport.TogglePlayPause;
        MusicVideoStage.SeekDeltaRequested += ui.Sound.Transport.SeekRelative;
        MusicVideoStage.SeekAbsoluteRequested += ui.Sound.Transport.SeekAbsoluteSeconds;
        MusicVideoStage.SubtitlesRequested += ui.Music.VolumeSub.ShowSubtitlesDialog;
        MusicVideoStage.AudioTrackRequested += ui.Music.Modals.ShowTrackSelectorDialog;
        MusicVideoStage.LoopToggleRequested += ui.Sound.Transport.ToggleLoopMode;
        MusicVideoStage.SpatialOptionsRequested += ui.Music.Modals.ShowAudioSpecDialog;
        MusicVideoStage.FullscreenToggleRequested += ui.Music.VideoFullscreen.ToggleVideoFullscreen;
        MusicVideoSlot.AddView(MusicVideoStage, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent) {
            Gravity = GravityFlags.Center
        });
        MediaStageFrame.AddView(MusicVideoSlot, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        MediaStageFrame.AddView(SectionBuilder.BuildMusicPlayerLyricsAndSingStage(sfBold, sfSemi, sfReg), new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        MusicNowPlayingSection.AddView(MediaStageFrame, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            0,
            1f) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        SectionBuilder.BuildMusicPlayerTitleAndSeekSection(MusicNowPlayingSection, sfBold, sfSemi, sfReg);

        SectionBuilder.BuildMusicPlayerTransportAndUtilityControls(MusicNowPlayingSection, sfSemi);

        MusicNowPlayingScrollView = new ScrollView(Host) {
            FillViewport = true,
            VerticalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.IfContentScrolls
        };
        MusicNowPlayingScrollView.SetClipToPadding(false);
        MusicNowPlayingScrollView.AddView(MusicNowPlayingSection, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        // ============================================================
        // SECTION B: IN-APP LIBRARY (Internally Scrollable, Full Nav Bar Visible)
        // ============================================================
        MusicLibrarySection = ui.Music.Library.BuildInAppLibrarySection(sfBold, sfSemi, sfReg);
        MusicLibraryScrollView = new ScrollView(Host) {
            FillViewport = true,
            VerticalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.Never,
            Visibility = ViewStates.Visible
        };
        MusicLibraryScrollView.SetClipToPadding(false);
        MusicLibraryScrollView.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(162));
        MusicLibraryScrollView.ScrollChange += (_, ev) => {
            ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(180);
            MiniPlayerBar.MiniPlayerBarHost?.ScheduleDeferredBlur(180);
            MiniPlayerBar.UpdateTopShellHeaderScroll(ev.ScrollY);
        };
        MusicLibraryScrollView.AddView(MusicLibrarySection, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        // Tab 0 hosts Library directly; musicNowPlayingScrollView is mounted in BuildNowPlayingSheetOverlay
        MusicSectionStack = new FrameLayout(Host);
        MusicSectionStack.SetClipChildren(false);
        MusicSectionStack.SetClipToPadding(false);
        MusicSectionStack.AddView(MusicLibraryScrollView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        page.AddView(MusicSectionStack, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        page.LayoutChange += (_, _) => UpdatePlayTabSpacingForViewport();
        MusicNowPlayingScrollView.LayoutChange += (_, _) => {
            if (!IsLibrarySectionOpen) {
                UpdatePlayTabSpacingForViewport();
            }
        };

        ui.Shell.Modular.RegisterPlayModularBlocks(MusicNowPlayingSection);
        ui.Music.NowPlaying.UpdateSectionSwitcherStyle();
        ui.Music.NowPlaying.RefreshMusicPlayerUi();
        return page;
    }

    public void UpdatePlayTabSpacingForViewport(bool force = false) {
        if (MusicTabRootPage == null || MusicNowPlayingSection == null || MediaStageFrame == null) {
            return;
        }
        // Never shrink Now Playing layout while hidden behind Library (avoids stale/transient inset squishing)
        if (!NowPlayingSheet.IsNowPlayingSheetOpen || MusicNowPlayingScrollView?.Visibility != ViewStates.Visible) {
            return;
        }
        View hostView = (View)NowPlayingSheet.NowPlayingSheetContentHost ?? MusicTabRootPage;
        int vpH = hostView.Height;
        int vpW = hostView.Width;
        if (vpH <= 0) {
            return;
        }
        int scrollH = MusicNowPlayingScrollView?.Height ?? 0;
        // Ignore transient pre-layout / collapsing-IME frames smaller than 180dp
        if (scrollH > 0 && scrollH < ui.Shell.Helpers.Dp(180)) {
            return;
        }
        int padV = MusicTabRootPage.PaddingTop + MusicTabRootPage.PaddingBottom;
        bool isLandscape = Host.Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
        if (!force &&
            Math.Abs(vpH - lastMusicViewportHeightPx) < ui.Shell.Helpers.Dp(8) &&
            Math.Abs(vpW - lastMusicViewportWidthPx) < ui.Shell.Helpers.Dp(8) &&
            Math.Abs(scrollH - lastMusicScrollHeightPx) < ui.Shell.Helpers.Dp(8) &&
            padV == lastMusicViewportPadPx &&
            isLandscape == lastMusicViewportLandscape &&
            lastMusicViewportStageMode == MusicStageMode) {
            return;
        }
        lastMusicViewportHeightPx = vpH;
        lastMusicViewportWidthPx = vpW;
        lastMusicScrollHeightPx = scrollH;
        lastMusicViewportPadPx = padV;
        lastMusicViewportLandscape = isLandscape;
        lastMusicViewportStageMode = MusicStageMode;

        float density = Math.Max(1f, Host.Resources?.DisplayMetrics?.Density ?? 3f);
        int usableHPx = Math.Max(0, vpH - padV);
        int availHDp = (int)(usableHPx / density);
        bool isLyricsOrVideo = MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics || MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Video;
        bool isCompact = availHDp < 600 || isLandscape;

        // Adaptive breathing room scaled cleanly to usable viewport height while allowing inner scroll when crushed
        int gapDp = isCompact ? 3 : (availHDp < 690 ? 6 : (availHDp < 780 ? 8 : 11));
        int stageGapDp = isCompact ? 4 : (availHDp < 690 ? 7 : 10);

        if (MusicArtworkView != null) {
            int targetArtDp = isCompact ? Math.Clamp(availHDp - 310, 150, 220) : 340;
            if (vpW > 0) {
                int availWDp = (int)((vpW - MusicTabRootPage.PaddingLeft - MusicTabRootPage.PaddingRight) / density) - 4;
                if (availWDp > 0) {
                    targetArtDp = Math.Min(targetArtDp, Math.Clamp(availWDp, 150, 340));
                }
            }
            if (MusicArtworkView.PreferredSizeDp != targetArtDp) {
                MusicArtworkView.PreferredSizeDp = targetArtDp;
                MusicArtworkView.RequestLayout();
            }
        }

        void SetBottomMarginDp(View v, int dpVal) {
            if (v?.LayoutParameters is LinearLayout.LayoutParams lp && lp.BottomMargin != ui.Shell.Helpers.Dp(dpVal)) {
                lp.BottomMargin = ui.Shell.Helpers.Dp(dpVal);
                v.LayoutParameters = lp;
            }
        }

        SetBottomMarginDp(MediaStageFrame, stageGapDp);
        SetBottomMarginDp(ui.MusicRefs.musicTitleRow, Math.Max(3, gapDp - 1));
        SetBottomMarginDp(ui.MusicRefs.badgeFormatRow, gapDp);
        SetBottomMarginDp(ui.MusicRefs.musicTransportRow, gapDp);
        SetBottomMarginDp(ui.MusicRefs.musicVolRow, Math.Max(3, gapDp - 1));
        SetBottomMarginDp(ui.MusicRefs.musicSpatialToggleRow, Math.Max(3, gapDp - 1));

        // Guard stage height against compact/landscape vertical crush so Lyrics/Video/Cover never collapse <= 40dp
        int minStageDp = isLyricsOrVideo ? (isLandscape ? 230 : 250) : 170;
        int minStagePx = ui.Shell.Helpers.Dp(minStageDp);
        int otherControlsPx = 0;
        if (scrollH > 0) {
            for (int i = 0; i < MusicNowPlayingSection.ChildCount; i++) {
                View child = MusicNowPlayingSection.GetChildAt(i);
                if (child == null || child == MediaStageFrame || child.Visibility == ViewStates.Gone) {
                    continue;
                }
                int childH = child.MeasuredHeight > 0 ? child.MeasuredHeight : child.Height;
                if (child.LayoutParameters is ViewGroup.MarginLayoutParams mlp) {
                    childH += mlp.TopMargin + mlp.BottomMargin;
                }
                otherControlsPx += childH;
            }
        }
        bool needsScrollFloor = scrollH > 0 && otherControlsPx > 0
            ? (scrollH - otherControlsPx - ui.Shell.Helpers.Dp(stageGapDp)) < minStagePx
            : (availHDp < 600 || (isLandscape && isLyricsOrVideo));

        if (MediaStageFrame.LayoutParameters is LinearLayout.LayoutParams stageLp) {
            int targetH = needsScrollFloor ? minStagePx : 0;
            float targetW = needsScrollFloor ? 0f : 1f;
            if (stageLp.Height != targetH || Math.Abs(stageLp.Weight - targetW) > 0.01f) {
                stageLp.Height = targetH;
                stageLp.Weight = targetW;
                MediaStageFrame.LayoutParameters = stageLp;
            }
        }
    }

    internal (LinearLayout pill, OneUiIconView ico, TextView txt) MakeCompactSpatialPill(
        OneUiIconType iconType, string text, Typeface tf, Action onClick) {
        LinearLayout pill = ui.Shell.Helpers.HRow();
        pill.SetGravity(GravityFlags.Center);
        pill.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
        pill.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4));
        OneUiTheme.AttachRecoil(pill, 0.93f);

        OneUiIconView ico = new(Host, iconType, ColText);
        TextView tv = ui.Shell.Helpers.Label(text, 10.2f, ColText);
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

    internal FrameLayout MakeAppleCircleIconBtn(OneUiIconType iconType, Action onClick) {
        FrameLayout btn = new(Host);
        btn.Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(44, 255, 255, 255), 99f);
        OneUiTheme.AttachRecoil(btn, 0.88f);
        OneUiIconView ico = new(Host, iconType, ColText);
        btn.AddView(ico, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(17), ui.Shell.Helpers.Dp(17)) { Gravity = GravityFlags.Center });
        btn.Click += (_, _) => onClick?.Invoke();
        return btn;
    }

    internal FrameLayout MakeUnifiedGlassTransportBtn(
        OneUiIconType iconType, int sizeDp, int iconDp, bool frostedCircle,
        Color iconColor, Action onClick, out OneUiIconView iconOut) {
        FrameLayout btn = new(Host);
        if (frostedCircle) {
            btn.Background = OneUiTheme.CreateGlassCardDrawable(
                Host, Color.Argb(58, 255, 255, 255), 999f, Color.Argb(96, 255, 255, 255));
        } else {
            btn.Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Argb(10, 255, 255, 255), 999f);
        }
        OneUiTheme.AttachRecoil(btn, 0.86f);
        iconOut = new OneUiIconView(Host, iconType, iconColor);
        btn.AddView(iconOut, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(iconDp), ui.Shell.Helpers.Dp(iconDp)) { Gravity = GravityFlags.Center });
        btn.Click += (_, _) => onClick?.Invoke();
        return btn;
    }

    internal FrameLayout MakeBorderlessAppleIconBtn(OneUiIconType iconType, int iconDp, Action onClick, out OneUiIconView iconOut) {
        FrameLayout btn = new(Host);
        OneUiTheme.AttachRecoil(btn, 0.84f);
        iconOut = new OneUiIconView(Host, iconType, ColText);
        btn.AddView(iconOut, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(iconDp), ui.Shell.Helpers.Dp(iconDp)) { Gravity = GravityFlags.Center });
        btn.Click += (_, _) => onClick?.Invoke();
        return btn;
    }

    internal LinearLayout MakeCircleIconBtn(OneUiIconType icon, int sizeDp, bool primary, Action onClick, out OneUiIconView iconOut) {
        LinearLayout btn = new(Host) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        btn.SetGravity(GravityFlags.Center);
        btn.Background = primary
            ? OneUiTheme.CreateRippleRoundedDrawable(Host, ColAccent, 99f)
            : OneUiTheme.CreateGlassCardDrawable(Host, OneUiTheme.SurfaceElevated, 99f);
        OneUiTheme.AttachRecoil(btn, 0.92f);
        int icoPx = ui.Shell.Helpers.Dp(Math.Max(16, (int)(sizeDp * 0.44f)));
        iconOut = new OneUiIconView(Host, icon, primary ? OneUiTheme.OnPrimary : ColText);
        btn.AddView(iconOut, new LinearLayout.LayoutParams(icoPx, icoPx));
        btn.Click += (_, _) => onClick?.Invoke();
        return btn;
    }
}
