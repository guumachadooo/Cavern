using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Controls the Full-Screen Now Playing Sheet overlay unifying Cover (0) | Lyrics (1) | 3D Stage (2),
/// 120 Hz GPU-only morph transitions, sub-view switching, and background shell visibility.
/// </summary>
public sealed class NowPlayingSheetController : IDisposable {
    readonly MainUiContext ui;

    NowPlayingSheetContainer nowPlayingSheetContainer;
    SheetMorphOutlineProvider nowPlayingOutlineProvider;
    readonly TextView[] nowPlayingSubBtns = new TextView[3];
    int nowPlayingSheetAnimGen;
    ValueAnimator nowPlayingMorphAnimator;
    long lastMorphRecordedMs;

    /// <summary>Initializes a new <see cref="NowPlayingSheetController"/> bound to <paramref name="ui"/>.</summary>
    public NowPlayingSheetController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal LinearLayout NowPlayingSheetHost { get; private set; }
    internal LinearLayout NowPlayingSheetHeaderView { get; private set; }
    internal FrameLayout NowPlayingSheetContentHost { get; private set; }
    internal ScrollView Stage3dScrollView { get; private set; }
    internal bool IsNowPlayingSheetOpen { get; set; }
    internal int ActiveNowPlayingSubView { get; set; } // 0 = Cover, 1 = Lyrics, 2 = 3D Stage
    internal float NowPlayingMorphProgress { get; private set; }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColBg => ui.ColBg;
    Color ColText => ui.ColText;

    MusicPlayerCoreController CoreCtrl => ui.Controllers.GetOrCreate(() => new MusicPlayerCoreController(ui));
    MiniPlayerBarController MiniPlayerBar => ui.Controllers.GetOrCreate(() => new MiniPlayerBarController(ui));

    /// <summary>
    /// Full-Screen Now Playing Sheet overlay unifying Cover (0) | Lyrics (1) | 3D Stage (2).
    /// </summary>
    public LinearLayout BuildNowPlayingSheetOverlay(LinearLayout stage3dPage) {
        nowPlayingOutlineProvider = new SheetMorphOutlineProvider { CornerRadiusPx = 0f };
        nowPlayingSheetContainer = new NowPlayingSheetContainer(ui, this) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            Clickable = true,
            Focusable = true,
            OutlineProvider = nowPlayingOutlineProvider,
            ClipToOutline = true
        };
        NowPlayingSheetHost = nowPlayingSheetContainer;
        // W63.4: Translucent atmospheric scrim (alpha <= 80) so dynamic album-art backdropView stays vivid behind Cover, Lyrics, & 3D Stage
        NowPlayingSheetHost.SetBackgroundColor(Color.Argb(68, ColBg.R, ColBg.G, ColBg.B));

        // Top One UI 9 swipe-down grabber handle (full-header physics dismiss handled by NowPlayingSheetContainer)
        FrameLayout grabberHost = new(Host);
        grabberHost.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(2));
        View grabberPill = new(Host) {
            Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(96, 255, 255, 255), 99f)
        };
        grabberHost.AddView(grabberPill, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(40), ui.Shell.Helpers.Dp(4)) {
            Gravity = GravityFlags.CenterHorizontal
        });
        NowPlayingSheetHost.AddView(grabberHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Top Sheet Header: [Collapse Chevron]  [Cover | Lyrics | 3D Stage]  [Settings Gear]
        LinearLayout header = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6));
        NowPlayingSheetHeaderView = header;

        FrameLayout collapseBtn = new(Host) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["CloseBtn"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView collapseIcon = new(Host, OneUiIconType.ChevronDown, ColText);
        collapseBtn.AddView(collapseIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(20)) { Gravity = GravityFlags.Center });
        OneUiTheme.AttachRecoil(collapseBtn, 0.90f);
        collapseBtn.Click += (_, _) => CloseNowPlayingSheet();
        header.AddView(collapseBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ui.Shell.Helpers.Dp(38)) { RightMargin = ui.Shell.Helpers.Dp(8) });

        LinearLayout segWrap = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false,
            Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(44, 255, 255, 255), 999f, Color.Argb(38, 255, 255, 255), 1f)
        };
        segWrap.SetPadding(ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3));
        string[] subLabels = [S["NowPlayingCoverTab"], S["NowPlayingLyricsTab"], S["NowPlaying3dStageTab"]];
        Typeface sfSemi = OneUiTheme.GetAppleFontSemibold(Host);
        for (int i = 0; i < 3; i++) {
            int subIdx = i;
            TextView tv = new(Host) {
                Text = subLabels[i],
                TextSize = 11.8f,
                Gravity = GravityFlags.Center
            };
            tv.SetTypeface(sfSemi, TypefaceStyle.Bold);
            tv.SetSingleLine(true);
            tv.Ellipsize = TextUtils.TruncateAt.End;
            tv.SetIncludeFontPadding(false);
            tv.SetPadding(ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6));
            OneUiTheme.AttachRecoil(tv, 0.94f);
            tv.Click += (_, _) => SelectNowPlayingSubView(subIdx);
            nowPlayingSubBtns[i] = tv;
            segWrap.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }
        header.AddView(segWrap, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

        FrameLayout sheetGearBtn = new(Host) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["TabSettings"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView sheetGearIcon = new(Host, OneUiIconType.Gear, ColText);
        sheetGearBtn.AddView(sheetGearIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) { Gravity = GravityFlags.Center });
        OneUiTheme.AttachRecoil(sheetGearBtn, 0.90f);
        sheetGearBtn.Click += (_, _) => ui.Sound.Hub.ShowAppSettingsSheet();
        header.AddView(sheetGearBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ui.Shell.Helpers.Dp(38)));

        NowPlayingSheetHost.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Sheet Content Stack: musicNowPlayingScrollView (Cover / Lyrics) + stage3dScrollView (3D Stage)
        NowPlayingSheetContentHost = new FrameLayout(Host);
        ScrollView nowPlayingScroll = CoreCtrl.MusicNowPlayingScrollView;
        if (nowPlayingScroll != null) {
            if (nowPlayingScroll.Parent is ViewGroup oldParent) {
                oldParent.RemoveView(nowPlayingScroll);
            }
            nowPlayingScroll.SetPadding(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(14));
            nowPlayingScroll.Visibility = ViewStates.Visible;
            NowPlayingSheetContentHost.AddView(nowPlayingScroll, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent));
        }

        Stage3dScrollView = new ScrollView(Host) {
            FillViewport = true,
            VerticalScrollBarEnabled = true,
            Visibility = ViewStates.Gone
        };
        Stage3dScrollView.SetClipToPadding(false);
        Stage3dScrollView.SetBackgroundColor(Color.Transparent);
        if (stage3dPage != null) {
            stage3dPage.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(24));
            Stage3dScrollView.AddView(stage3dPage);
        }
        NowPlayingSheetContentHost.AddView(Stage3dScrollView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        NowPlayingSheetContentHost.LayoutChange += (_, _) => {
            if (IsNowPlayingSheetOpen && ActiveNowPlayingSubView != 2) {
                CoreCtrl.UpdatePlayTabSpacingForViewport();
            }
        };

        NowPlayingSheetHost.AddView(NowPlayingSheetContentHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        UpdateNowPlayingSubViewPillsUi();
        return NowPlayingSheetHost;
    }

    public void SetBackgroundShellHiddenForNowPlaying(bool hidden) {
        // W63.4: Keep dynamic album-art backdropView ALWAYS Visible behind the translucent Now Playing sheet;
        // hide only rootLayoutHost so Library/Sound/Export cards do not overdraw underneath.
        if (ui.ShellState.backdropView != null && ui.ShellState.backdropView.Visibility != ViewStates.Visible) {
            ui.ShellState.backdropView.Visibility = ViewStates.Visible;
        }
        ViewStates shellVis = hidden ? ViewStates.Invisible : ViewStates.Visible;
        if (ui.ShellState.rootLayoutHost != null && ui.ShellState.rootLayoutHost.Visibility != shellVis) {
            ui.ShellState.rootLayoutHost.Visibility = shellVis;
        }
    }

    internal void CancelNowPlayingMorphAnimator() {
        try {
            nowPlayingMorphAnimator?.Cancel();
            nowPlayingMorphAnimator?.Dispose();
        } catch {
            // Best-effort animator cleanup
        }
        nowPlayingMorphAnimator = null;
    }

    internal void PrepareNowPlayingSheetForInteractiveDrag() {
        if (ui.ShellState.uiDestroyed || NowPlayingSheetHost == null) {
            return;
        }
        CancelNowPlayingMorphAnimator();
        NowPlayingSheetHost.Animate()?.Cancel();
        if (NowPlayingSheetHost.Visibility != ViewStates.Visible) {
            ui.Music.NowPlaying.RefreshMusicPlayerUi();
            SelectNowPlayingSubView(0);
            NowPlayingSheetHost.Visibility = ViewStates.Visible;
        }
    }

    /// <summary>
    /// W63.5: Unified 120 Hz GPU-only modular morph (progress 0 = docked Mini-Player, 1 = full-screen Now Playing Sheet).
    /// Animates sheet bounds/translation/scale/alpha, dynamic ViewOutlineProvider corner radius (22dp -> 0dp),
    /// inverse mini-player transform, and shared hero artwork scale/translation with zero RequestLayout calls.
    /// </summary>
    internal void ApplyNowPlayingMorphProgress(float progress) {
        if (ui.ShellState.uiDestroyed || NowPlayingSheetHost == null) {
            return;
        }
        float p = Math.Clamp(progress, 0f, 1f);
        NowPlayingMorphProgress = p;
        if (DiagnosticFlightRecorderService.IsRecording) {
            long nowMs = SystemClock.ElapsedRealtime();
            if (p <= 0.01f || p >= 0.99f || nowMs - lastMorphRecordedMs >= 250L) {
                lastMorphRecordedMs = nowMs;
                DiagnosticFlightRecorderService.RecordEvent(
                    "ui_morph",
                    "SHEET",
                    $"nowPlaying morph p={p:0.00} open={IsNowPlayingSheetOpen} sub={ActiveNowPlayingSubView}");
            }
        }

        float sheetW = NowPlayingSheetHost.Width > 0
            ? NowPlayingSheetHost.Width
            : Math.Max(1f, Host.Resources?.DisplayMetrics?.WidthPixels ?? ui.Shell.Helpers.Dp(360));
        float sheetH = NowPlayingSheetHost.Height > 0
            ? NowPlayingSheetHost.Height
            : Math.Max(1f, Host.Resources?.DisplayMetrics?.HeightPixels ?? ui.Shell.Helpers.Dp(800));

        // 1. Sheet container GPU morph from bottom mini-player origin (scale 0.90 -> 1.0, radius 22dp -> 0dp)
        float sheetScale = 0.90f + 0.10f * p;
        NowPlayingSheetHost.PivotX = sheetW * 0.5f;
        NowPlayingSheetHost.PivotY = sheetH;
        NowPlayingSheetHost.ScaleX = sheetScale;
        NowPlayingSheetHost.ScaleY = sheetScale;
        NowPlayingSheetHost.TranslationY = (1f - p) * (sheetH * 0.24f);
        NowPlayingSheetHost.Alpha = Math.Clamp(p * 1.45f, 0f, 1f);

        if (nowPlayingOutlineProvider != null) {
            nowPlayingOutlineProvider.CornerRadiusPx = ui.Shell.Helpers.Dp(22) * (1f - p);
            NowPlayingSheetHost.InvalidateOutline();
        }

        // 2. Shared hero artwork GPU bloom (scale 0.72 -> 1.0, vertical lift)
        CavernizeAndroid.Ui.Music.RoundedArtworkView artView = CoreCtrl.MusicArtworkView;
        if (artView != null && ActiveNowPlayingSubView == 0) {
            float artScale = 0.72f + 0.28f * p;
            artView.PivotX = artView.Width > 0 ? artView.Width * 0.5f : ui.Shell.Helpers.Dp(120);
            artView.PivotY = artView.Height > 0 ? artView.Height * 0.5f : ui.Shell.Helpers.Dp(120);
            artView.ScaleX = artScale;
            artView.ScaleY = artScale;
            artView.TranslationY = (1f - p) * ui.Shell.Helpers.Dp(44);
        }

        // 3. Inverse mini-player capsule morph
        OneUiFrostedCapsuleView miniHost = MiniPlayerBar.MiniPlayerBarHost;
        if (miniHost != null) {
            float invAlpha = Math.Clamp(1f - p * 1.9f, 0f, 1f);
            float miniScale = 1f + 0.04f * p;
            miniHost.Alpha = invAlpha;
            miniHost.TranslationY = -ui.Shell.Helpers.Dp(22) * p;
            miniHost.ScaleX = miniScale;
            miniHost.ScaleY = miniScale;
        }
    }

    internal void AnimateNowPlayingMorphTo(float targetProgress, float startProgress, long durationMs, bool hideSheetOnEnd) {
        if (ui.ShellState.uiDestroyed || NowPlayingSheetHost == null) {
            return;
        }
        int myGen = ++nowPlayingSheetAnimGen;
        CancelNowPlayingMorphAnimator();
        NowPlayingSheetHost.Animate()?.Cancel();
        OneUiMotionBlur.ClearHardwareLayer(NowPlayingSheetHost);

        float from = Math.Clamp(startProgress, 0f, 1f);
        float to = Math.Clamp(targetProgress, 0f, 1f);
        ApplyNowPlayingMorphProgress(from);

        ValueAnimator anim = ValueAnimator.OfFloat(from, to);
        anim.SetDuration(Math.Max(90L, durationMs));
        anim.SetInterpolator(to >= from
            ? new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f)
            : new Android.Views.Animations.PathInterpolator(0.32f, 0f, 0.67f, 1f));
        anim.Update += (_, e) => {
            if (ui.ShellState.uiDestroyed || myGen != nowPlayingSheetAnimGen) return;
            if (e.Animation?.AnimatedValue is Java.Lang.Float jf) {
                ApplyNowPlayingMorphProgress(jf.FloatValue());
            }
        };
        anim.AnimationEnd += (_, _) => {
            if (ui.ShellState.uiDestroyed || myGen != nowPlayingSheetAnimGen) return;
            nowPlayingMorphAnimator = null;
            OneUiMotionBlur.ClearMotionBlur(NowPlayingSheetHost);
            OneUiMotionBlur.ClearHardwareLayer(NowPlayingSheetHost);
            ApplyNowPlayingMorphProgress(to);
            if (hideSheetOnEnd && !IsNowPlayingSheetOpen) {
                NowPlayingSheetHost.Visibility = ViewStates.Gone;
                NowPlayingSheetHost.TranslationY = 0f;
                NowPlayingSheetHost.ScaleX = 1f;
                NowPlayingSheetHost.ScaleY = 1f;
                NowPlayingSheetHost.Alpha = 1f;
                if (nowPlayingOutlineProvider != null) {
                    nowPlayingOutlineProvider.CornerRadiusPx = 0f;
                    NowPlayingSheetHost.InvalidateOutline();
                }
            } else if (IsNowPlayingSheetOpen && to >= 0.99f) {
                SetBackgroundShellHiddenForNowPlaying(true);
                if (ActiveNowPlayingSubView != 2) {
                    CoreCtrl.UpdatePlayTabSpacingForViewport(force: true);
                }
            }
        };
        nowPlayingMorphAnimator = anim;
        anim.Start();
    }

    public void OpenNowPlayingSheet(int subViewIndex = 0, float startProgress = 0f) {
        if (ui.ShellState.uiDestroyed || NowPlayingSheetHost == null) {
            return;
        }
        bool wasOpen = IsNowPlayingSheetOpen;
        IsNowPlayingSheetOpen = true;
        CoreCtrl.IsLibrarySectionOpen = false;
        if (!wasOpen) {
            ui.Music.NowPlaying.RefreshMusicPlayerUi();
        }
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_open",
                "SHEET",
                $"OpenNowPlayingSheet sub={subViewIndex} startP={startProgress:0.00} wasOpen={wasOpen}");
        }
        SelectNowPlayingSubView(Math.Clamp(subViewIndex, 0, 2));

        if (ui.MusicRefs.librarySearchInput != null) {
            try {
                ui.MusicRefs.librarySearchInput.ClearFocus();
                if (Host.GetSystemService(Context.InputMethodService) is Android.Views.InputMethods.InputMethodManager imm) {
                    imm.HideSoftInputFromWindow(ui.MusicRefs.librarySearchInput.WindowToken, Android.Views.InputMethods.HideSoftInputFlags.None);
                }
            } catch {
                // Best-effort keyboard dismissal
            }
        }

        if (!wasOpen) {
            NowPlayingSheetHost.Visibility = ViewStates.Visible;
            long dur = (long)Math.Max(140, OneUiTheme.SecQsDetailOpenMs * (1f - Math.Clamp(startProgress, 0f, 0.85f)));
            AnimateNowPlayingMorphTo(1f, startProgress, dur, hideSheetOnEnd: false);
        }
        ui.Shell.Navigation.SetBottomNavBarVisible(false, animate: !wasOpen);
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
    }

    public void CloseNowPlayingSheet() => CloseNowPlayingSheet(null);

    public void CloseNowPlayingSheet(float? fromProgress) {
        if (ui.ShellState.uiDestroyed || NowPlayingSheetHost == null) {
            return;
        }
        SetBackgroundShellHiddenForNowPlaying(false);
        if (!IsNowPlayingSheetOpen) {
            CoreCtrl.IsLibrarySectionOpen = true;
            return;
        }
        IsNowPlayingSheetOpen = false;
        CoreCtrl.IsLibrarySectionOpen = true;
        CoreCtrl.MusicVideoStage?.PauseVideoDecoderOnly();

        float startP = fromProgress ?? (NowPlayingMorphProgress > 0.01f ? NowPlayingMorphProgress : 1f);
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_close",
                "SHEET",
                $"CloseNowPlayingSheet fromP={startP:0.00}");
        }
        long dur = (long)Math.Max(130, 260f * Math.Clamp(startP, 0.25f, 1f));
        AnimateNowPlayingMorphTo(0f, startP, dur, hideSheetOnEnd: true);

        ui.Shell.Navigation.SetBottomNavBarVisible(true, animate: true);
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
    }

    public void SelectNowPlayingSubView(int subViewIndex) {
        int prevSub = ActiveNowPlayingSubView;
        ActiveNowPlayingSubView = Math.Clamp(subViewIndex, 0, 2);
        if (DiagnosticFlightRecorderService.IsRecording && prevSub != ActiveNowPlayingSubView) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_subview",
                "SHEET",
                $"subview {prevSub} -> {ActiveNowPlayingSubView}");
        }
        UpdateNowPlayingSubViewPillsUi();

        bool showStage3d = ActiveNowPlayingSubView == 2;
        if (CoreCtrl.MusicNowPlayingScrollView != null) {
            CoreCtrl.MusicNowPlayingScrollView.Visibility = showStage3d ? ViewStates.Gone : ViewStates.Visible;
        }
        if (Stage3dScrollView != null) {
            Stage3dScrollView.Visibility = showStage3d ? ViewStates.Visible : ViewStates.Gone;
        }

        if (showStage3d) {
            CoreCtrl.MusicVideoStage?.PauseVideoDecoderOnly();
            ui.Sound.XRay.Refresh3DStageProVisibility();
            if (ui.PlayerEngine != null) {
                ui.Sound.Transport.SyncPlaybackUi(ui.PlayerEngine.IsPlaying, ui.PlayerEngine.CurrentSeconds, ui.PlayerEngine.TotalSeconds);
            } else {
                ui.Sound.Room3D.UpdateRoomCanvas();
            }
            ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi();
        } else if (ActiveNowPlayingSubView == 1) {
            ui.Music.NowPlaying.SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode.Lyrics, animate: false);
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
            if (ui.PlayerEngine != null) {
                ui.Sound.Transport.SyncPlaybackUi(ui.PlayerEngine.IsPlaying, ui.PlayerEngine.CurrentSeconds, ui.PlayerEngine.TotalSeconds);
            }
        } else {
            bool hasVideo = ui.ShellState.currentMediaMeta?.HasVideo == true;
            ui.Music.NowPlaying.SetPlayerStageMode(hasVideo ? CavernizeAndroid.Ui.PlayerStageMode.Video : CavernizeAndroid.Ui.PlayerStageMode.Cover, animate: false);
            if (ui.PlayerEngine != null) {
                ui.Sound.Transport.SyncPlaybackUi(ui.PlayerEngine.IsPlaying, ui.PlayerEngine.CurrentSeconds, ui.PlayerEngine.TotalSeconds);
            }
            NowPlayingSheetContentHost?.Post(() => {
                if (!ui.IsUiAlive) return;
                ui.Controllers.Get<MusicPlayerCoreController>()?.UpdatePlayTabSpacingForViewport(force: true);
            });
        }
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
    }

    public void UpdateNowPlayingSubViewPillsUi() {
        for (int i = 0; i < nowPlayingSubBtns.Length; i++) {
            TextView btn = nowPlayingSubBtns[i];
            if (btn == null) continue;
            bool sel = i == ActiveNowPlayingSubView;
            btn.Background = sel
                ? OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(228, 255, 255, 255), 999f)
                : null;
            btn.SetTextColor(sel ? Color.Argb(255, 18, 19, 24) : Color.Argb(215, 240, 242, 248));
        }
    }

    public void Dispose() {
        CancelNowPlayingMorphAnimator();
    }
}
