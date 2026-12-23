using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages the One UI 9 Top Shell Header (tab title, GPU scroll compaction, settings gear + OTA dot)
/// and the persistent frosted Mini-Player capsule docked above the 3-tab navigation bar.
/// </summary>
public sealed class MiniPlayerBarController {
    readonly MainUiContext ui;

    LinearLayout topShellHeader;
    TextView topShellTitleText;
    FrameLayout topShellSettingsGearBtn;

    CavernizeAndroid.Ui.Music.RoundedArtworkView miniPlayerThumbView;
    TextView miniPlayerTitleText, miniPlayerSubText;
    FrameLayout miniPlayerPlayBtn, miniPlayerNextBtn;
    OneUiIconView miniPlayerPlayIcon;
    View miniPlayerProgressFill;
    FrameLayout miniPlayerProgressTrack;
    float lastMiniPlayerScaleX = -1f;

    /// <summary>Initializes a new <see cref="MiniPlayerBarController"/> bound to <paramref name="ui"/>.</summary>
    public MiniPlayerBarController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal OneUiFrostedCapsuleView MiniPlayerBarHost { get; private set; }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;

    MusicQueueNavigationController QueueNav => ui.Controllers.GetOrCreate(() => new MusicQueueNavigationController(ui));
    NowPlayingSheetController NowPlayingSheet => ui.Controllers.GetOrCreate(() => new NowPlayingSheetController(ui));

    /// <summary>
    /// Compact One UI 9 Top Shell Header showing active tab title + top-right Settings Gear with OTA indicator dot.
    /// </summary>
    public LinearLayout BuildTopShellHeader() {
        topShellHeader = new LinearLayout(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        topShellHeader.SetGravity(GravityFlags.CenterVertical);
        topShellHeader.SetPadding(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(4));

        topShellTitleText = new TextView(Host) {
            Text = GetActiveTabHeaderTitle(),
            TextSize = 21f
        };
        topShellTitleText.SetTextColor(ColText);
        topShellTitleText.Typeface = OneUiTheme.GetAppleFontBold(Host);
        topShellTitleText.SetSingleLine(true);
        topShellTitleText.Ellipsize = TextUtils.TruncateAt.End;
        topShellTitleText.SetIncludeFontPadding(false);
        topShellHeader.AddView(topShellTitleText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        topShellSettingsGearBtn = new FrameLayout(Host) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["TabSettings"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView gearIcon = new(Host, OneUiIconType.Gear, ColText);
        topShellSettingsGearBtn.AddView(gearIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(20)) {
            Gravity = GravityFlags.Center
        });

        ui.Sound.Hub.SettingsGearOtaDot = new View(Host) {
            Background = OneUiTheme.CreateRoundedDrawable(Host, OneUiTheme.IconAtmosUpmix, 99f),
            Visibility = ui.Shell.Navigation.ShouldShowSettingsDot() ? ViewStates.Visible : ViewStates.Gone
        };
        ui.ShellState.settingsUpdateDot = ui.Sound.Hub.SettingsGearOtaDot;
        topShellSettingsGearBtn.AddView(ui.Sound.Hub.SettingsGearOtaDot, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(7)) {
            Gravity = GravityFlags.Top | GravityFlags.End,
            TopMargin = ui.Shell.Helpers.Dp(7),
            RightMargin = ui.Shell.Helpers.Dp(7)
        });
        OneUiTheme.AttachRecoil(topShellSettingsGearBtn, 0.92f);
        topShellSettingsGearBtn.Click += (_, _) => ui.Sound.Hub.ShowAppSettingsSheet();

        topShellHeader.AddView(topShellSettingsGearBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(40), ui.Shell.Helpers.Dp(40)));
        return topShellHeader;
    }

    internal string GetActiveTabHeaderTitle() => ui.ShellState.activeTab switch {
        1 => S["TabSound"],
        2 => S["TabExport"],
        _ => S["TabLibrary"]
    };

    public void UpdateTopShellHeaderTitle() {
        if (topShellTitleText != null) {
            topShellTitleText.Text = GetActiveTabHeaderTitle();
        }
        UpdateTopShellHeaderScroll(0);
    }

    /// <summary>
    /// 120 Hz GPU-composited scroll-driven top-bar compaction (zero RequestLayout / zero jank).
    /// Smoothly scales title (1.0 -> 0.88) and tucks header slightly as the user scrolls down.
    /// </summary>
    public void UpdateTopShellHeaderScroll(int scrollY) {
        if (topShellHeader == null || topShellTitleText == null) {
            return;
        }
        float collapseRange = Math.Max(1f, ui.Shell.Helpers.Dp(72));
        float progress = Math.Clamp(scrollY / collapseRange, 0f, 1f);
        topShellTitleText.PivotX = 0f;
        topShellTitleText.PivotY = topShellTitleText.Height > 0 ? topShellTitleText.Height * 0.5f : ui.Shell.Helpers.Dp(12);
        float scale = 1f - 0.12f * progress;
        topShellTitleText.ScaleX = scale;
        topShellTitleText.ScaleY = scale;
        topShellHeader.TranslationY = -ui.Shell.Helpers.Dp(4) * progress;
        topShellTitleText.Alpha = 1f - 0.08f * progress;
    }

    /// <summary>
    /// Persistent One UI 9 frosted glass Mini-Player bar docked above the 3-tab floating capsule.
    /// Tapping or swiping up smoothly morphs into the Full-Screen Now Playing Sheet (Cover | Lyrics | 3D Stage).
    /// </summary>
    public OneUiFrostedCapsuleView BuildPersistentMiniPlayerBar(View behindContentView) {
        MiniPlayerBarHost = new OneUiFrostedCapsuleView(Host) {
            CornerRadiusDp = 22f,
            GlazeTopColor = OneUiTheme.SurfaceFloatingBar,
            GlazeBottomColor = OneUiTheme.SurfaceFloatingBar,
            BehindViewsProvider = () => [ui.ShellState.backdropView],
            Elevation = ui.Shell.Helpers.Dp(6)
        };
        MiniPlayerBarHost.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));

        LinearLayout outerCol = new(Host) { Orientation = Orientation.Vertical };

        LinearLayout row = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        row.SetGravity(GravityFlags.CenterVertical);

        miniPlayerThumbView = new CavernizeAndroid.Ui.Music.RoundedArtworkView(Host) {
            PreferredSizeDp = 40,
            CornerDp = 10f
        };
        row.AddView(miniPlayerThumbView, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(40), ui.Shell.Helpers.Dp(40)) {
            RightMargin = ui.Shell.Helpers.Dp(10)
        });

        LinearLayout textCol = new(Host) { Orientation = Orientation.Vertical };
        miniPlayerTitleText = new TextView(Host) {
            Text = S["PlayerNoTrackTitle"],
            TextSize = 13.5f
        };
        miniPlayerTitleText.SetTextColor(ColText);
        miniPlayerTitleText.Typeface = OneUiTheme.GetAppleFontSemibold(Host);
        miniPlayerTitleText.SetSingleLine(true);
        miniPlayerTitleText.Ellipsize = TextUtils.TruncateAt.End;
        miniPlayerTitleText.SetIncludeFontPadding(false);
        textCol.AddView(miniPlayerTitleText);

        miniPlayerSubText = new TextView(Host) {
            Text = S["MiniPlayerTapHint"],
            TextSize = 11.2f
        };
        miniPlayerSubText.SetTextColor(OneUiTheme.TextSecondary);
        miniPlayerSubText.Typeface = OneUiTheme.GetAppleFontRegular(Host);
        miniPlayerSubText.SetSingleLine(true);
        miniPlayerSubText.Ellipsize = TextUtils.TruncateAt.End;
        miniPlayerSubText.SetIncludeFontPadding(false);
        textCol.AddView(miniPlayerSubText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2)
        });
        row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
            RightMargin = ui.Shell.Helpers.Dp(6)
        });

        miniPlayerPlayBtn = new FrameLayout(Host) {
            Clickable = true,
            Focusable = true,
            ContentDescription = !string.IsNullOrWhiteSpace(S["Play"]) ? S["Play"] : "Play",
            Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Argb(36, 255, 255, 255), 99f)
        };
        miniPlayerPlayIcon = new OneUiIconView(Host, OneUiIconType.Play, ColText);
        miniPlayerPlayBtn.AddView(miniPlayerPlayIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) {
            Gravity = GravityFlags.Center
        });
        OneUiTheme.AttachRecoil(miniPlayerPlayBtn, 0.90f);
        miniPlayerPlayBtn.Click += (_, _) => ui.Sound.Transport.TogglePlayPause();
        row.AddView(miniPlayerPlayBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ui.Shell.Helpers.Dp(38)) {
            RightMargin = ui.Shell.Helpers.Dp(4)
        });

        miniPlayerNextBtn = new FrameLayout(Host) {
            Clickable = true,
            Focusable = true,
            Background = OneUiTheme.CreateRippleRoundedDrawable(Host, Color.Transparent, 99f)
        };
        OneUiIconView nextIcon = new(Host, OneUiIconType.SkipNext, OneUiTheme.TextSecondary);
        miniPlayerNextBtn.AddView(nextIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) {
            Gravity = GravityFlags.Center
        });
        OneUiTheme.AttachRecoil(miniPlayerNextBtn, 0.90f);
        miniPlayerNextBtn.Click += (_, _) => QueueNav.HandleMusicSkipNext();
        row.AddView(miniPlayerNextBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(34), ui.Shell.Helpers.Dp(38)));

        outerCol.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        miniPlayerProgressTrack = new FrameLayout(Host) {
            Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(40, 255, 255, 255), 99f)
        };
        miniPlayerProgressFill = new View(Host) {
            Background = OneUiTheme.CreateRoundedDrawable(Host, ColAccent, 99f),
            PivotX = 0f,
            ScaleX = 0f
        };
        miniPlayerProgressTrack.AddView(miniPlayerProgressFill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        outerCol.AddView(miniPlayerProgressTrack, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(2)) {
            TopMargin = ui.Shell.Helpers.Dp(5)
        });

        MiniPlayerBarHost.AddView(outerCol, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        MiniPlayerBarHost.SetOnTouchListener(new MiniPlayerSwipeUpTouchListener(
            ui,
            NowPlayingSheet,
            startP => NowPlayingSheet.OpenNowPlayingSheet(subViewIndex: 0, startProgress: startP)));
        return MiniPlayerBarHost;
    }

    public void RefreshMiniPlayerUi() {
        if (ui.ShellState.uiDestroyed || MiniPlayerBarHost == null) {
            return;
        }
        string title = string.IsNullOrWhiteSpace(ui.MusicRefs.musicTitleText?.Text) ? S["PlayerNoTrackTitle"] : ui.MusicRefs.musicTitleText.Text;
        string sub = string.IsNullOrWhiteSpace(ui.MusicRefs.musicArtistText?.Text) ? S["MiniPlayerTapHint"] : ui.MusicRefs.musicArtistText.Text;
        if (miniPlayerTitleText != null) {
            miniPlayerTitleText.Text = title;
        }
        if (miniPlayerSubText != null) {
            miniPlayerSubText.Text = sub;
        }
        if (miniPlayerThumbView != null) {
            Color accent = ui.ShellState.currentMediaMeta?.PrimaryAccent ?? OneUiTheme.Primary;
            Bitmap activeArt = (Host.LoadedFile != null && CavernizeAndroid.Ui.Music.MusicNowPlayingController.IsBitmapUsable(ui.ShellState.currentMediaMeta?.ArtworkBitmap))
                ? ui.ShellState.currentMediaMeta.ArtworkBitmap
                : ui.ShellState.defaultFallbackCover;
            miniPlayerThumbView.SetArtwork(activeArt, Host.LoadedFile != null ? accent : OneUiTheme.Primary);
        }
        if (miniPlayerPlayIcon != null) {
            miniPlayerPlayIcon.IconType = ui.PlayerEngine?.IsPlaying == true ? OneUiIconType.Pause : OneUiIconType.Play;
        }
    }

    public void RefreshMiniPlayerPlaybackUi(bool isPlaying, double curSeconds, double totSeconds) {
        if (ui.ShellState.uiDestroyed || MiniPlayerBarHost == null) {
            return;
        }
        if (miniPlayerPlayIcon != null) {
            OneUiIconType targetIcon = isPlaying ? OneUiIconType.Pause : OneUiIconType.Play;
            if (miniPlayerPlayIcon.IconType != targetIcon) {
                miniPlayerPlayIcon.IconType = targetIcon;
            }
        }
        if (miniPlayerProgressFill != null) {
            float targetScale = totSeconds > 0.01 ? (float)Math.Clamp(curSeconds / totSeconds, 0.0, 1.0) : 0f;
            if (MathF.Abs(targetScale - lastMiniPlayerScaleX) >= 0.0025f ||
                (targetScale == 0f && lastMiniPlayerScaleX != 0f) ||
                (targetScale >= 1f && lastMiniPlayerScaleX < 1f)) {
                lastMiniPlayerScaleX = targetScale;
                miniPlayerProgressFill.PivotX = 0f;
                miniPlayerProgressFill.ScaleX = targetScale;
            }
        }
    }

    sealed class MiniPlayerSwipeUpTouchListener(MainUiContext ui, NowPlayingSheetController sheet, Action<float> onOpenSheet)
        : Java.Lang.Object, View.IOnTouchListener {
        float downRawY;
        float downRawX;
        long downTimeMs;
        bool draggingUp;
        float liveDragProgress;

        public bool OnTouch(View v, MotionEvent e) {
            if (v == null || e == null) {
                return false;
            }
            float slop = ViewConfiguration.Get(ui.Host)?.ScaledTouchSlop ?? ui.Shell.Helpers.Dp(8);
            switch (e.ActionMasked) {
                case MotionEventActions.Down:
                    downRawX = e.RawX;
                    downRawY = e.RawY;
                    downTimeMs = e.EventTime;
                    draggingUp = false;
                    liveDragProgress = 0f;
                    v.Animate()?.Cancel();
                    v.Animate().ScaleX(0.98f).ScaleY(0.98f).SetDuration(90).Start();
                    return true;
                case MotionEventActions.Move: {
                    float dy = e.RawY - downRawY;
                    float dx = e.RawX - downRawX;
                    if (!draggingUp && dy < -slop && MathF.Abs(dy) > MathF.Abs(dx) * 1.15f) {
                        draggingUp = true;
                        v.Parent?.RequestDisallowInterceptTouchEvent(true);
                        sheet.PrepareNowPlayingSheetForInteractiveDrag();
                    }
                    if (draggingUp) {
                        float dragSpan = Math.Max(ui.Shell.Helpers.Dp(260), (sheet.NowPlayingSheetHost?.Height ?? ui.Shell.Helpers.Dp(640)) * 0.45f);
                        liveDragProgress = Math.Clamp(-dy / dragSpan, 0f, 0.92f);
                        sheet.ApplyNowPlayingMorphProgress(liveDragProgress);
                        return true;
                    }
                    return true;
                }
                case MotionEventActions.Up: {
                    float dy = e.RawY - downRawY;
                    float dx = e.RawX - downRawX;
                    long dt = Math.Max(1L, e.EventTime - downTimeMs);
                    float velocityUpPxPerSec = (-dy * 1000f) / dt;
                    bool isCleanTap = !draggingUp && MathF.Abs(dx) <= slop && MathF.Abs(dy) <= slop;
                    bool commitSwipe = draggingUp && (-dy >= ui.Shell.Helpers.Dp(42) || velocityUpPxPerSec >= ui.Shell.Helpers.Dp(420));
                    float startP = draggingUp ? liveDragProgress : 0f;
                    draggingUp = false;
                    liveDragProgress = 0f;
                    if (isCleanTap || commitSwipe) {
                        onOpenSheet?.Invoke(startP);
                    } else if (startP > 0.001f) {
                        sheet.AnimateNowPlayingMorphTo(0f, startP, 220, hideSheetOnEnd: true);
                    } else {
                        v.Animate()
                            .ScaleX(1f)
                            .ScaleY(1f)
                            .TranslationY(0f)
                            .Alpha(1f)
                            .SetDuration(220)
                            .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
                            .Start();
                    }
                    return true;
                }
                case MotionEventActions.Cancel: {
                    float startP = draggingUp ? liveDragProgress : 0f;
                    draggingUp = false;
                    liveDragProgress = 0f;
                    if (startP > 0.001f) {
                        sheet.AnimateNowPlayingMorphTo(0f, startP, 200, hideSheetOnEnd: true);
                    } else {
                        v.Animate()
                            .ScaleX(1f)
                            .ScaleY(1f)
                            .TranslationY(0f)
                            .Alpha(1f)
                            .SetDuration(220)
                            .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
                            .Start();
                    }
                    return true;
                }
            }
            return false;
        }
    }
}
