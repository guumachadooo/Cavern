using Android.Animation;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid;

public partial class MainActivity {
    // W55.4.1: 3-Tab Shell Top Header, Persistent Frosted Mini-Player, & Full-Screen Now Playing Sheet
    LinearLayout topShellHeader;
    TextView topShellTitleText;
    FrameLayout topShellSettingsGearBtn;

    OneUiFrostedCapsuleView miniPlayerBarHost;
    RoundedArtworkView miniPlayerThumbView;
    TextView miniPlayerTitleText, miniPlayerSubText;
    FrameLayout miniPlayerPlayBtn, miniPlayerNextBtn;
    OneUiIconView miniPlayerPlayIcon;
    View miniPlayerProgressFill;
    FrameLayout miniPlayerProgressTrack;

    LinearLayout nowPlayingSheetHost;
    NowPlayingSheetContainer nowPlayingSheetContainer;
    SheetMorphOutlineProvider nowPlayingOutlineProvider;
    LinearLayout nowPlayingSheetHeaderView;
    FrameLayout nowPlayingSheetContentHost;
    ScrollView stage3dScrollView;
    TextView[] nowPlayingSubBtns = new TextView[3];
    bool isNowPlayingSheetOpen;
    int activeNowPlayingSubView; // 0 = Cover, 1 = Lyrics, 2 = 3D Stage
    int nowPlayingSheetAnimGen;
    float nowPlayingMorphProgress;
    ValueAnimator nowPlayingMorphAnimator;

    /// <summary>
    /// Compact One UI 9 Top Shell Header showing active tab title + top-right Settings Gear with OTA indicator dot.
    /// </summary>
    LinearLayout BuildTopShellHeader() {
        topShellHeader = new LinearLayout(this) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        topShellHeader.SetGravity(GravityFlags.CenterVertical);
        topShellHeader.SetPadding(Dp(20), Dp(8), Dp(14), Dp(4));

        topShellTitleText = new TextView(this) {
            Text = GetActiveTabHeaderTitle(),
            TextSize = 21f
        };
        topShellTitleText.SetTextColor(ColText);
        topShellTitleText.Typeface = OneUiTheme.GetAppleFontBold(this);
        topShellTitleText.SetSingleLine(true);
        topShellTitleText.Ellipsize = TextUtils.TruncateAt.End;
        topShellTitleText.SetIncludeFontPadding(false);
        topShellHeader.AddView(topShellTitleText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        topShellSettingsGearBtn = new FrameLayout(this) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["TabSettings"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(this, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView gearIcon = new(this, OneUiIconType.Gear, ColText);
        topShellSettingsGearBtn.AddView(gearIcon, new FrameLayout.LayoutParams(Dp(20), Dp(20)) {
            Gravity = GravityFlags.Center
        });

        settingsGearOtaDot = new View(this) {
            Background = OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.IconAtmosUpmix, 99f),
            Visibility = ShouldShowSettingsDot() ? ViewStates.Visible : ViewStates.Gone
        };
        settingsUpdateDot = settingsGearOtaDot;
        topShellSettingsGearBtn.AddView(settingsGearOtaDot, new FrameLayout.LayoutParams(Dp(7), Dp(7)) {
            Gravity = GravityFlags.Top | GravityFlags.End,
            TopMargin = Dp(7),
            RightMargin = Dp(7)
        });
        OneUiTheme.AttachRecoil(topShellSettingsGearBtn, 0.92f);
        topShellSettingsGearBtn.Click += (_, _) => ShowAppSettingsSheet();

        topShellHeader.AddView(topShellSettingsGearBtn, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        return topShellHeader;
    }

    string GetActiveTabHeaderTitle() => activeTab switch {
        1 => S["TabSound"],
        2 => S["TabExport"],
        _ => S["TabLibrary"]
    };

    void UpdateTopShellHeaderTitle() {
        if (topShellTitleText != null) {
            topShellTitleText.Text = GetActiveTabHeaderTitle();
        }
        UpdateTopShellHeaderScroll(0);
    }

    /// <summary>
    /// 120 Hz GPU-composited scroll-driven top-bar compaction (zero RequestLayout / zero jank).
    /// Smoothly scales title (1.0 -> 0.88) and tucks header slightly as the user scrolls down.
    /// </summary>
    void UpdateTopShellHeaderScroll(int scrollY) {
        if (topShellHeader == null || topShellTitleText == null) {
            return;
        }
        float collapseRange = Math.Max(1f, Dp(72));
        float progress = Math.Clamp(scrollY / collapseRange, 0f, 1f);
        topShellTitleText.PivotX = 0f;
        topShellTitleText.PivotY = topShellTitleText.Height > 0 ? topShellTitleText.Height * 0.5f : Dp(12);
        float scale = 1f - 0.12f * progress;
        topShellTitleText.ScaleX = scale;
        topShellTitleText.ScaleY = scale;
        topShellHeader.TranslationY = -Dp(4) * progress;
        topShellTitleText.Alpha = 1f - 0.08f * progress;
    }

    /// <summary>
    /// Persistent One UI 9 frosted glass Mini-Player bar docked above the 3-tab floating capsule.
    /// Tapping or swiping up smoothly morphs into the Full-Screen Now Playing Sheet (Cover | Lyrics | 3D Stage).
    /// </summary>
    OneUiFrostedCapsuleView BuildPersistentMiniPlayerBar(View behindContentView) {
        miniPlayerBarHost = new OneUiFrostedCapsuleView(this) {
            CornerRadiusDp = 22f,
            GlazeTopColor = OneUiTheme.SurfaceFloatingBar,
            GlazeBottomColor = OneUiTheme.SurfaceFloatingBar,
            BehindViewsProvider = () => [backdropView],
            Elevation = Dp(6)
        };
        miniPlayerBarHost.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));

        LinearLayout outerCol = new(this) { Orientation = Orientation.Vertical };

        LinearLayout row = new(this) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        row.SetGravity(GravityFlags.CenterVertical);

        miniPlayerThumbView = new RoundedArtworkView(this) {
            PreferredSizeDp = 40,
            CornerDp = 10f
        };
        row.AddView(miniPlayerThumbView, new LinearLayout.LayoutParams(Dp(40), Dp(40)) {
            RightMargin = Dp(10)
        });

        LinearLayout textCol = new(this) { Orientation = Orientation.Vertical };
        miniPlayerTitleText = new TextView(this) {
            Text = S["PlayerNoTrackTitle"],
            TextSize = 13.5f
        };
        miniPlayerTitleText.SetTextColor(ColText);
        miniPlayerTitleText.Typeface = OneUiTheme.GetAppleFontSemibold(this);
        miniPlayerTitleText.SetSingleLine(true);
        miniPlayerTitleText.Ellipsize = TextUtils.TruncateAt.End;
        miniPlayerTitleText.SetIncludeFontPadding(false);
        textCol.AddView(miniPlayerTitleText);

        miniPlayerSubText = new TextView(this) {
            Text = S["MiniPlayerTapHint"],
            TextSize = 11.2f
        };
        miniPlayerSubText.SetTextColor(OneUiTheme.TextSecondary);
        miniPlayerSubText.Typeface = OneUiTheme.GetAppleFontRegular(this);
        miniPlayerSubText.SetSingleLine(true);
        miniPlayerSubText.Ellipsize = TextUtils.TruncateAt.End;
        miniPlayerSubText.SetIncludeFontPadding(false);
        textCol.AddView(miniPlayerSubText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = Dp(2)
        });
        row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
            RightMargin = Dp(6)
        });

        miniPlayerPlayBtn = new FrameLayout(this) {
            Clickable = true,
            Focusable = true,
            ContentDescription = !string.IsNullOrWhiteSpace(S["Play"]) ? S["Play"] : "Play",
            Background = OneUiTheme.CreateRippleRoundedDrawable(this, Color.Argb(36, 255, 255, 255), 99f)
        };
        miniPlayerPlayIcon = new OneUiIconView(this, OneUiIconType.Play, ColText);
        miniPlayerPlayBtn.AddView(miniPlayerPlayIcon, new FrameLayout.LayoutParams(Dp(18), Dp(18)) {
            Gravity = GravityFlags.Center
        });
        OneUiTheme.AttachRecoil(miniPlayerPlayBtn, 0.90f);
        miniPlayerPlayBtn.Click += (_, _) => TogglePlayPause();
        row.AddView(miniPlayerPlayBtn, new LinearLayout.LayoutParams(Dp(38), Dp(38)) {
            RightMargin = Dp(4)
        });

        miniPlayerNextBtn = new FrameLayout(this) {
            Clickable = true,
            Focusable = true,
            Background = OneUiTheme.CreateRippleRoundedDrawable(this, Color.Transparent, 99f)
        };
        OneUiIconView nextIcon = new(this, OneUiIconType.SkipNext, OneUiTheme.TextSecondary);
        miniPlayerNextBtn.AddView(nextIcon, new FrameLayout.LayoutParams(Dp(18), Dp(18)) {
            Gravity = GravityFlags.Center
        });
        OneUiTheme.AttachRecoil(miniPlayerNextBtn, 0.90f);
        miniPlayerNextBtn.Click += (_, _) => HandleMusicSkipNext();
        row.AddView(miniPlayerNextBtn, new LinearLayout.LayoutParams(Dp(34), Dp(38)));

        outerCol.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        miniPlayerProgressTrack = new FrameLayout(this) {
            Background = OneUiTheme.CreateRoundedDrawable(this, Color.Argb(40, 255, 255, 255), 99f)
        };
        miniPlayerProgressFill = new View(this) {
            Background = OneUiTheme.CreateRoundedDrawable(this, ColAccent, 99f),
            PivotX = 0f,
            ScaleX = 0f
        };
        miniPlayerProgressTrack.AddView(miniPlayerProgressFill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        outerCol.AddView(miniPlayerProgressTrack, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(2)) {
            TopMargin = Dp(5)
        });

        miniPlayerBarHost.AddView(outerCol, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        miniPlayerBarHost.SetOnTouchListener(new MiniPlayerSwipeUpTouchListener(
            this,
            startP => OpenNowPlayingSheet(subViewIndex: 0, startProgress: startP)));
        return miniPlayerBarHost;
    }

    sealed class SheetMorphOutlineProvider : ViewOutlineProvider {
        public float CornerRadiusPx { get; set; }

        public override void GetOutline(View view, Outline outline) {
            if (view == null || outline == null) {
                return;
            }
            outline.SetRoundRect(0, 0, view.Width, view.Height, Math.Max(0f, CornerRadiusPx));
        }
    }

    sealed class MiniPlayerSwipeUpTouchListener(MainActivity owner, Action<float> onOpenSheet) : Java.Lang.Object, View.IOnTouchListener {
        float downRawY;
        float downRawX;
        long downTimeMs;
        bool draggingUp;
        float liveDragProgress;

        public bool OnTouch(View v, MotionEvent e) {
            if (v == null || e == null) {
                return false;
            }
            float slop = ViewConfiguration.Get(owner)?.ScaledTouchSlop ?? owner.Dp(8);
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
                        owner.PrepareNowPlayingSheetForInteractiveDrag();
                    }
                    if (draggingUp) {
                        float dragSpan = Math.Max(owner.Dp(260), (owner.nowPlayingSheetHost?.Height ?? owner.Dp(640)) * 0.45f);
                        liveDragProgress = Math.Clamp(-dy / dragSpan, 0f, 0.92f);
                        owner.ApplyNowPlayingMorphProgress(liveDragProgress);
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
                    bool commitSwipe = draggingUp && (-dy >= owner.Dp(42) || velocityUpPxPerSec >= owner.Dp(420));
                    float startP = draggingUp ? liveDragProgress : 0f;
                    draggingUp = false;
                    liveDragProgress = 0f;
                    if (isCleanTap || commitSwipe) {
                        onOpenSheet?.Invoke(startP);
                    } else if (startP > 0.001f) {
                        owner.AnimateNowPlayingMorphTo(0f, startP, 220, hideSheetOnEnd: true);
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
                        owner.AnimateNowPlayingMorphTo(0f, startP, 200, hideSheetOnEnd: true);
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

    /// <summary>
    /// W63.5: Full-header &amp; scroll-top swipe-down intercepting container for the Now Playing Sheet.
    /// Captures downward vertical swipes across the grabber, full header (including over buttons/pills once touch slop is exceeded),
    /// and top-of-scroll content while strictly excluding interactive sliders, horizontal scrollers, and the 3D RoomSimulatorView.
    /// </summary>
    sealed class NowPlayingSheetContainer(MainActivity owner) : LinearLayout(owner) {
        float downRawX;
        float downRawY;
        float downLocalY;
        long downTimeMs;
        bool draggingDown;
        bool downInExcludedWidget;
        readonly int[] locBuf = new int[2];

        bool IsTouchInsideExcludedWidget(View view, float rawX, float rawY) {
            if (view == null || view.Visibility != ViewStates.Visible) {
                return false;
            }
            view.GetLocationOnScreen(locBuf);
            float left = locBuf[0];
            float top = locBuf[1];
            float right = left + view.Width;
            float bottom = top + view.Height;
            if (rawX < left || rawX > right || rawY < top || rawY > bottom) {
                return false;
            }
            if (view is OneUiSeekBar ||
                view is OneUiWaveMediaSeekBar ||
                view is SeekBar ||
                view is HorizontalScrollView ||
                view is RoomSimulatorView) {
                return true;
            }
            if (view is ViewGroup vg) {
                for (int i = vg.ChildCount - 1; i >= 0; i--) {
                    if (IsTouchInsideExcludedWidget(vg.GetChildAt(i), rawX, rawY)) {
                        return true;
                    }
                }
            }
            return false;
        }

        bool IsActiveScrollAtTop() {
            ScrollView activeScroll = owner.activeNowPlayingSubView == 2
                ? owner.stage3dScrollView
                : owner.musicNowPlayingScrollView;
            return activeScroll == null || activeScroll.ScrollY <= 2;
        }

        int GetHeaderZoneBottomPx() {
            int hdrBottom = owner.nowPlayingSheetHeaderView != null
                ? owner.nowPlayingSheetHeaderView.Bottom + owner.Dp(8)
                : 0;
            return Math.Max(hdrBottom, owner.Dp(96));
        }

        public override bool OnInterceptTouchEvent(MotionEvent ev) {
            if (ev == null || !owner.isNowPlayingSheetOpen) {
                return base.OnInterceptTouchEvent(ev);
            }
            float slop = ViewConfiguration.Get(owner)?.ScaledTouchSlop ?? owner.Dp(8);
            switch (ev.ActionMasked) {
                case MotionEventActions.Down:
                    downRawX = ev.RawX;
                    downRawY = ev.RawY;
                    downLocalY = ev.GetY();
                    downTimeMs = ev.EventTime;
                    draggingDown = false;
                    downInExcludedWidget = IsTouchInsideExcludedWidget(this, ev.RawX, ev.RawY);
                    return false;
                case MotionEventActions.Move: {
                    if (downInExcludedWidget) {
                        return false;
                    }
                    float dy = ev.RawY - downRawY;
                    float dx = ev.RawX - downRawX;
                    bool inFullHeader = downLocalY <= GetHeaderZoneBottomPx();
                    if (dy > slop && dy > MathF.Abs(dx) * 1.15f && (inFullHeader || IsActiveScrollAtTop())) {
                        draggingDown = true;
                        owner.CancelNowPlayingMorphAnimator();
                        owner.SetBackgroundShellHiddenForNowPlaying(false);
                        Parent?.RequestDisallowInterceptTouchEvent(true);
                        return true;
                    }
                    return false;
                }
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    draggingDown = false;
                    downInExcludedWidget = false;
                    return false;
            }
            return base.OnInterceptTouchEvent(ev);
        }

        public override bool OnTouchEvent(MotionEvent ev) {
            if (ev == null || !owner.isNowPlayingSheetOpen) {
                return base.OnTouchEvent(ev);
            }
            float slop = ViewConfiguration.Get(owner)?.ScaledTouchSlop ?? owner.Dp(8);
            switch (ev.ActionMasked) {
                case MotionEventActions.Down:
                    downRawX = ev.RawX;
                    downRawY = ev.RawY;
                    downLocalY = ev.GetY();
                    downTimeMs = ev.EventTime;
                    draggingDown = false;
                    downInExcludedWidget = IsTouchInsideExcludedWidget(this, ev.RawX, ev.RawY);
                    return true;
                case MotionEventActions.Move: {
                    if (downInExcludedWidget) {
                        return false;
                    }
                    float dy = ev.RawY - downRawY;
                    float dx = ev.RawX - downRawX;
                    if (!draggingDown && dy > slop && dy > MathF.Abs(dx) * 1.15f) {
                        draggingDown = true;
                        owner.CancelNowPlayingMorphAnimator();
                        owner.SetBackgroundShellHiddenForNowPlaying(false);
                        Parent?.RequestDisallowInterceptTouchEvent(true);
                    }
                    if (draggingDown) {
                        float dragSpan = Math.Max(owner.Dp(340), Height * 0.62f);
                        float p = 1f - Math.Clamp(Math.Max(0f, dy) / dragSpan, 0f, 1f);
                        owner.ApplyNowPlayingMorphProgress(p);
                        return true;
                    }
                    return true;
                }
                case MotionEventActions.Up: {
                    float dy = ev.RawY - downRawY;
                    long dt = Math.Max(1L, ev.EventTime - downTimeMs);
                    float velDownPxPerSec = (dy * 1000f) / dt;
                    bool commitDismiss = draggingDown && (dy >= owner.Dp(88) || velDownPxPerSec >= owner.Dp(540));
                    bool wasDragging = draggingDown;
                    draggingDown = false;
                    downInExcludedWidget = false;
                    if (commitDismiss) {
                        owner.CloseNowPlayingSheet(owner.nowPlayingMorphProgress);
                    } else if (wasDragging) {
                        owner.AnimateNowPlayingMorphTo(1f, owner.nowPlayingMorphProgress, OneUiTheme.SecQsDetailOpenMs, hideSheetOnEnd: false);
                    }
                    return true;
                }
                case MotionEventActions.Cancel: {
                    bool wasDragging = draggingDown;
                    draggingDown = false;
                    downInExcludedWidget = false;
                    if (wasDragging) {
                        owner.AnimateNowPlayingMorphTo(1f, owner.nowPlayingMorphProgress, 200, hideSheetOnEnd: false);
                    }
                    return true;
                }
            }
            return base.OnTouchEvent(ev);
        }
    }

    /// <summary>
    /// Full-Screen Now Playing Sheet overlay unifying Cover (0) | Lyrics (1) | 3D Stage (2).
    /// </summary>
    LinearLayout BuildNowPlayingSheetOverlay(LinearLayout stage3dPage) {
        nowPlayingOutlineProvider = new SheetMorphOutlineProvider { CornerRadiusPx = 0f };
        nowPlayingSheetContainer = new NowPlayingSheetContainer(this) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            Clickable = true,
            Focusable = true,
            OutlineProvider = nowPlayingOutlineProvider,
            ClipToOutline = true
        };
        nowPlayingSheetHost = nowPlayingSheetContainer;
        // W63.4: Translucent atmospheric scrim (alpha <= 80) so dynamic album-art backdropView stays vivid behind Cover, Lyrics, & 3D Stage
        nowPlayingSheetHost.SetBackgroundColor(Color.Argb(68, ColBg.R, ColBg.G, ColBg.B));

        // Top One UI 9 swipe-down grabber handle (full-header physics dismiss handled by NowPlayingSheetContainer)
        FrameLayout grabberHost = new(this);
        grabberHost.SetPadding(0, Dp(6), 0, Dp(2));
        View grabberPill = new(this) {
            Background = OneUiTheme.CreateRoundedDrawable(this, Color.Argb(96, 255, 255, 255), 99f)
        };
        grabberHost.AddView(grabberPill, new FrameLayout.LayoutParams(Dp(40), Dp(4)) {
            Gravity = GravityFlags.CenterHorizontal
        });
        nowPlayingSheetHost.AddView(grabberHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Top Sheet Header: [Collapse Chevron]  [Cover | Lyrics | 3D Stage]  [Settings Gear]
        LinearLayout header = new(this) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(12), Dp(4), Dp(12), Dp(6));
        nowPlayingSheetHeaderView = header;

        FrameLayout collapseBtn = new(this) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["CloseBtn"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(this, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView collapseIcon = new(this, OneUiIconType.ChevronDown, ColText);
        collapseBtn.AddView(collapseIcon, new FrameLayout.LayoutParams(Dp(20), Dp(20)) { Gravity = GravityFlags.Center });
        OneUiTheme.AttachRecoil(collapseBtn, 0.90f);
        collapseBtn.Click += (_, _) => CloseNowPlayingSheet();
        header.AddView(collapseBtn, new LinearLayout.LayoutParams(Dp(38), Dp(38)) { RightMargin = Dp(8) });

        LinearLayout segWrap = new(this) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false,
            Background = OneUiTheme.CreateRoundedDrawable(this, Color.Argb(44, 255, 255, 255), 999f, Color.Argb(38, 255, 255, 255), 1f)
        };
        segWrap.SetPadding(Dp(3), Dp(3), Dp(3), Dp(3));
        string[] subLabels = [S["NowPlayingCoverTab"], S["NowPlayingLyricsTab"], S["NowPlaying3dStageTab"]];
        Typeface sfSemi = OneUiTheme.GetAppleFontSemibold(this);
        for (int i = 0; i < 3; i++) {
            int subIdx = i;
            TextView tv = new(this) {
                Text = subLabels[i],
                TextSize = 11.8f,
                Gravity = GravityFlags.Center
            };
            tv.SetTypeface(sfSemi, TypefaceStyle.Bold);
            tv.SetSingleLine(true);
            tv.Ellipsize = TextUtils.TruncateAt.End;
            tv.SetIncludeFontPadding(false);
            tv.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
            OneUiTheme.AttachRecoil(tv, 0.94f);
            tv.Click += (_, _) => SelectNowPlayingSubView(subIdx);
            nowPlayingSubBtns[i] = tv;
            segWrap.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }
        header.AddView(segWrap, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });

        FrameLayout sheetGearBtn = new(this) {
            Clickable = true,
            Focusable = true,
            ContentDescription = S["TabSettings"],
            Background = OneUiTheme.CreateRippleRoundedDrawable(this, Color.Argb(34, 255, 255, 255), 99f)
        };
        OneUiIconView sheetGearIcon = new(this, OneUiIconType.Gear, ColText);
        sheetGearBtn.AddView(sheetGearIcon, new FrameLayout.LayoutParams(Dp(18), Dp(18)) { Gravity = GravityFlags.Center });
        OneUiTheme.AttachRecoil(sheetGearBtn, 0.90f);
        sheetGearBtn.Click += (_, _) => ShowAppSettingsSheet();
        header.AddView(sheetGearBtn, new LinearLayout.LayoutParams(Dp(38), Dp(38)));

        nowPlayingSheetHost.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Sheet Content Stack: musicNowPlayingScrollView (Cover / Lyrics) + stage3dScrollView (3D Stage)
        nowPlayingSheetContentHost = new FrameLayout(this);
        if (musicNowPlayingScrollView != null) {
            if (musicNowPlayingScrollView.Parent is ViewGroup oldParent) {
                oldParent.RemoveView(musicNowPlayingScrollView);
            }
            musicNowPlayingScrollView.SetPadding(Dp(20), Dp(2), Dp(20), Dp(14));
            musicNowPlayingScrollView.Visibility = ViewStates.Visible;
            nowPlayingSheetContentHost.AddView(musicNowPlayingScrollView, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent));
        }

        stage3dScrollView = new ScrollView(this) {
            FillViewport = true,
            VerticalScrollBarEnabled = true,
            Visibility = ViewStates.Gone
        };
        stage3dScrollView.SetClipToPadding(false);
        stage3dScrollView.SetBackgroundColor(Color.Transparent);
        if (stage3dPage != null) {
            stage3dPage.SetPadding(Dp(14), Dp(4), Dp(14), Dp(24));
            stage3dScrollView.AddView(stage3dPage);
        }
        nowPlayingSheetContentHost.AddView(stage3dScrollView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        nowPlayingSheetContentHost.LayoutChange += (_, _) => {
            if (isNowPlayingSheetOpen && activeNowPlayingSubView != 2) {
                UpdatePlayTabSpacingForViewport();
            }
        };

        nowPlayingSheetHost.AddView(nowPlayingSheetContentHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        UpdateNowPlayingSubViewPillsUi();
        return nowPlayingSheetHost;
    }

    void SetBackgroundShellHiddenForNowPlaying(bool hidden) {
        // W63.4: Keep dynamic album-art backdropView ALWAYS Visible behind the translucent Now Playing sheet;
        // hide only rootLayoutHost so Library/Sound/Export cards do not overdraw underneath.
        if (backdropView != null && backdropView.Visibility != ViewStates.Visible) {
            backdropView.Visibility = ViewStates.Visible;
        }
        ViewStates shellVis = hidden ? ViewStates.Invisible : ViewStates.Visible;
        if (rootLayoutHost != null && rootLayoutHost.Visibility != shellVis) {
            rootLayoutHost.Visibility = shellVis;
        }
    }

    void CancelNowPlayingMorphAnimator() {
        try {
            nowPlayingMorphAnimator?.Cancel();
            nowPlayingMorphAnimator?.Dispose();
        } catch {
            // Best-effort animator cleanup
        }
        nowPlayingMorphAnimator = null;
    }

    void PrepareNowPlayingSheetForInteractiveDrag() {
        if (uiDestroyed || nowPlayingSheetHost == null) {
            return;
        }
        CancelNowPlayingMorphAnimator();
        nowPlayingSheetHost.Animate()?.Cancel();
        if (nowPlayingSheetHost.Visibility != ViewStates.Visible) {
            RefreshMusicPlayerUi();
            SelectNowPlayingSubView(0);
            nowPlayingSheetHost.Visibility = ViewStates.Visible;
        }
    }

    /// <summary>
    /// W63.5: Unified 120 Hz GPU-only modular morph (progress 0 = docked Mini-Player, 1 = full-screen Now Playing Sheet).
    /// Animates sheet bounds/translation/scale/alpha, dynamic ViewOutlineProvider corner radius (22dp -> 0dp),
    /// inverse mini-player transform, and shared hero artwork scale/translation with zero RequestLayout calls.
    /// </summary>
    long lastMorphRecordedMs;

    void ApplyNowPlayingMorphProgress(float progress) {
        if (uiDestroyed || nowPlayingSheetHost == null) {
            return;
        }
        float p = Math.Clamp(progress, 0f, 1f);
        nowPlayingMorphProgress = p;
        if (DiagnosticFlightRecorderService.IsRecording) {
            long nowMs = SystemClock.ElapsedRealtime();
            if (p <= 0.01f || p >= 0.99f || nowMs - lastMorphRecordedMs >= 250L) {
                lastMorphRecordedMs = nowMs;
                DiagnosticFlightRecorderService.RecordEvent(
                    "ui_morph",
                    "SHEET",
                    $"nowPlaying morph p={p:0.00} open={isNowPlayingSheetOpen} sub={activeNowPlayingSubView}");
            }
        }

        float sheetW = nowPlayingSheetHost.Width > 0
            ? nowPlayingSheetHost.Width
            : Math.Max(1f, Resources?.DisplayMetrics?.WidthPixels ?? Dp(360));
        float sheetH = nowPlayingSheetHost.Height > 0
            ? nowPlayingSheetHost.Height
            : Math.Max(1f, Resources?.DisplayMetrics?.HeightPixels ?? Dp(800));

        // 1. Sheet container GPU morph from bottom mini-player origin (scale 0.90 -> 1.0, radius 22dp -> 0dp)
        float sheetScale = 0.90f + 0.10f * p;
        nowPlayingSheetHost.PivotX = sheetW * 0.5f;
        nowPlayingSheetHost.PivotY = sheetH;
        nowPlayingSheetHost.ScaleX = sheetScale;
        nowPlayingSheetHost.ScaleY = sheetScale;
        nowPlayingSheetHost.TranslationY = (1f - p) * (sheetH * 0.24f);
        nowPlayingSheetHost.Alpha = Math.Clamp(p * 1.45f, 0f, 1f);

        if (nowPlayingOutlineProvider != null) {
            nowPlayingOutlineProvider.CornerRadiusPx = Dp(22) * (1f - p);
            nowPlayingSheetHost.InvalidateOutline();
        }

        // 2. Shared hero artwork GPU bloom (scale 0.72 -> 1.0, vertical lift)
        if (musicArtworkView != null && activeNowPlayingSubView == 0) {
            float artScale = 0.72f + 0.28f * p;
            musicArtworkView.PivotX = musicArtworkView.Width > 0 ? musicArtworkView.Width * 0.5f : Dp(120);
            musicArtworkView.PivotY = musicArtworkView.Height > 0 ? musicArtworkView.Height * 0.5f : Dp(120);
            musicArtworkView.ScaleX = artScale;
            musicArtworkView.ScaleY = artScale;
            musicArtworkView.TranslationY = (1f - p) * Dp(44);
        }

        // 3. Inverse mini-player capsule morph
        if (miniPlayerBarHost != null) {
            float invAlpha = Math.Clamp(1f - p * 1.9f, 0f, 1f);
            float miniScale = 1f + 0.04f * p;
            miniPlayerBarHost.Alpha = invAlpha;
            miniPlayerBarHost.TranslationY = -Dp(22) * p;
            miniPlayerBarHost.ScaleX = miniScale;
            miniPlayerBarHost.ScaleY = miniScale;
        }
    }

    void AnimateNowPlayingMorphTo(float targetProgress, float startProgress, long durationMs, bool hideSheetOnEnd) {
        if (uiDestroyed || nowPlayingSheetHost == null) {
            return;
        }
        int myGen = ++nowPlayingSheetAnimGen;
        CancelNowPlayingMorphAnimator();
        nowPlayingSheetHost.Animate()?.Cancel();
        OneUiMotionBlur.ClearHardwareLayer(nowPlayingSheetHost);

        float from = Math.Clamp(startProgress, 0f, 1f);
        float to = Math.Clamp(targetProgress, 0f, 1f);
        ApplyNowPlayingMorphProgress(from);

        ValueAnimator anim = ValueAnimator.OfFloat(from, to);
        anim.SetDuration(Math.Max(90L, durationMs));
        anim.SetInterpolator(to >= from
            ? new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f)
            : new Android.Views.Animations.PathInterpolator(0.32f, 0f, 0.67f, 1f));
        anim.Update += (_, e) => {
            if (uiDestroyed || myGen != nowPlayingSheetAnimGen) return;
            if (e.Animation?.AnimatedValue is Java.Lang.Float jf) {
                ApplyNowPlayingMorphProgress(jf.FloatValue());
            }
        };
        anim.AnimationEnd += (_, _) => {
            if (uiDestroyed || myGen != nowPlayingSheetAnimGen) return;
            nowPlayingMorphAnimator = null;
            OneUiMotionBlur.ClearMotionBlur(nowPlayingSheetHost);
            OneUiMotionBlur.ClearHardwareLayer(nowPlayingSheetHost);
            ApplyNowPlayingMorphProgress(to);
            if (hideSheetOnEnd && !isNowPlayingSheetOpen) {
                nowPlayingSheetHost.Visibility = ViewStates.Gone;
                nowPlayingSheetHost.TranslationY = 0f;
                nowPlayingSheetHost.ScaleX = 1f;
                nowPlayingSheetHost.ScaleY = 1f;
                nowPlayingSheetHost.Alpha = 1f;
                if (nowPlayingOutlineProvider != null) {
                    nowPlayingOutlineProvider.CornerRadiusPx = 0f;
                    nowPlayingSheetHost.InvalidateOutline();
                }
            } else if (isNowPlayingSheetOpen && to >= 0.99f) {
                SetBackgroundShellHiddenForNowPlaying(true);
                if (activeNowPlayingSubView != 2) {
                    UpdatePlayTabSpacingForViewport(force: true);
                }
            }
        };
        nowPlayingMorphAnimator = anim;
        anim.Start();
    }

    void OpenNowPlayingSheet(int subViewIndex = 0, float startProgress = 0f) {
        if (uiDestroyed || nowPlayingSheetHost == null) {
            return;
        }
        bool wasOpen = isNowPlayingSheetOpen;
        isNowPlayingSheetOpen = true;
        isLibrarySectionOpen = false;
        if (!wasOpen) {
            RefreshMusicPlayerUi();
        }
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_open",
                "SHEET",
                $"OpenNowPlayingSheet sub={subViewIndex} startP={startProgress:0.00} wasOpen={wasOpen}");
        }
        SelectNowPlayingSubView(Math.Clamp(subViewIndex, 0, 2));

        if (librarySearchInput != null) {
            try {
                librarySearchInput.ClearFocus();
                if (GetSystemService(InputMethodService) is Android.Views.InputMethods.InputMethodManager imm) {
                    imm.HideSoftInputFromWindow(librarySearchInput.WindowToken, Android.Views.InputMethods.HideSoftInputFlags.None);
                }
            } catch {
                // Best-effort keyboard dismissal
            }
        }

        if (!wasOpen) {
            nowPlayingSheetHost.Visibility = ViewStates.Visible;
            long dur = (long)Math.Max(140, OneUiTheme.SecQsDetailOpenMs * (1f - Math.Clamp(startProgress, 0f, 0.85f)));
            AnimateNowPlayingMorphTo(1f, startProgress, dur, hideSheetOnEnd: false);
        }
        SetBottomNavBarVisible(false, animate: !wasOpen);
        SyncPredictiveBackRegistration();
    }

    void CloseNowPlayingSheet() => CloseNowPlayingSheet(null);

    void CloseNowPlayingSheet(float? fromProgress) {
        if (uiDestroyed || nowPlayingSheetHost == null) {
            return;
        }
        SetBackgroundShellHiddenForNowPlaying(false);
        if (!isNowPlayingSheetOpen) {
            isLibrarySectionOpen = true;
            return;
        }
        isNowPlayingSheetOpen = false;
        isLibrarySectionOpen = true;
        musicVideoStage?.PauseVideoDecoderOnly();

        float startP = fromProgress ?? (nowPlayingMorphProgress > 0.01f ? nowPlayingMorphProgress : 1f);
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_close",
                "SHEET",
                $"CloseNowPlayingSheet fromP={startP:0.00}");
        }
        long dur = (long)Math.Max(130, 260f * Math.Clamp(startP, 0.25f, 1f));
        AnimateNowPlayingMorphTo(0f, startP, dur, hideSheetOnEnd: true);

        SetBottomNavBarVisible(true, animate: true);
        SyncPredictiveBackRegistration();
    }

    void SelectNowPlayingSubView(int subViewIndex) {
        int prevSub = activeNowPlayingSubView;
        activeNowPlayingSubView = Math.Clamp(subViewIndex, 0, 2);
        if (DiagnosticFlightRecorderService.IsRecording && prevSub != activeNowPlayingSubView) {
            DiagnosticFlightRecorderService.RecordEvent(
                "sheet_subview",
                "SHEET",
                $"subview {prevSub} -> {activeNowPlayingSubView}");
        }
        UpdateNowPlayingSubViewPillsUi();

        bool showStage3d = activeNowPlayingSubView == 2;
        if (musicNowPlayingScrollView != null) {
            musicNowPlayingScrollView.Visibility = showStage3d ? ViewStates.Gone : ViewStates.Visible;
        }
        if (stage3dScrollView != null) {
            stage3dScrollView.Visibility = showStage3d ? ViewStates.Visible : ViewStates.Gone;
        }

        if (showStage3d) {
            musicVideoStage?.PauseVideoDecoderOnly();
            Refresh3DStageProVisibility();
            if (playerEngine != null) {
                SyncPlaybackUi(playerEngine.IsPlaying, playerEngine.CurrentSeconds, playerEngine.TotalSeconds);
            } else {
                UpdateRoomCanvas();
            }
            RefreshSpatialChoreoClarifierUi();
        } else if (activeNowPlayingSubView == 1) {
            SetPlayerStageMode(PlayerStageMode.Lyrics, animate: false);
            RefreshLyricsSingDockUi();
            if (playerEngine != null) {
                SyncPlaybackUi(playerEngine.IsPlaying, playerEngine.CurrentSeconds, playerEngine.TotalSeconds);
            }
        } else {
            bool hasVideo = currentMediaMeta?.HasVideo == true;
            SetPlayerStageMode(hasVideo ? PlayerStageMode.Video : PlayerStageMode.Cover, animate: false);
            if (playerEngine != null) {
                SyncPlaybackUi(playerEngine.IsPlaying, playerEngine.CurrentSeconds, playerEngine.TotalSeconds);
            }
            nowPlayingSheetContentHost?.Post(() => UpdatePlayTabSpacingForViewport(force: true));
        }
        SyncPredictiveBackRegistration();
    }

    void UpdateNowPlayingSubViewPillsUi() {
        for (int i = 0; i < nowPlayingSubBtns.Length; i++) {
            TextView btn = nowPlayingSubBtns[i];
            if (btn == null) continue;
            bool sel = i == activeNowPlayingSubView;
            btn.Background = sel
                ? OneUiTheme.CreateRoundedDrawable(this, Color.Argb(228, 255, 255, 255), 999f)
                : null;
            btn.SetTextColor(sel ? Color.Argb(255, 18, 19, 24) : Color.Argb(215, 240, 242, 248));
        }
    }

    void RefreshMiniPlayerUi() {
        if (uiDestroyed || miniPlayerBarHost == null) {
            return;
        }
        string title = string.IsNullOrWhiteSpace(musicTitleText?.Text) ? S["PlayerNoTrackTitle"] : musicTitleText.Text;
        string sub = string.IsNullOrWhiteSpace(musicArtistText?.Text) ? S["MiniPlayerTapHint"] : musicArtistText.Text;
        if (miniPlayerTitleText != null) {
            miniPlayerTitleText.Text = title;
        }
        if (miniPlayerSubText != null) {
            miniPlayerSubText.Text = sub;
        }
        if (miniPlayerThumbView != null) {
            Color accent = currentMediaMeta?.PrimaryAccent ?? OneUiTheme.Primary;
            Bitmap activeArt = (LoadedFile != null && IsBitmapUsable(currentMediaMeta?.ArtworkBitmap))
                ? currentMediaMeta.ArtworkBitmap
                : defaultFallbackCover;
            miniPlayerThumbView.SetArtwork(activeArt, LoadedFile != null ? accent : OneUiTheme.Primary);
        }
        if (miniPlayerPlayIcon != null) {
            miniPlayerPlayIcon.IconType = playerEngine?.IsPlaying == true ? OneUiIconType.Pause : OneUiIconType.Play;
        }
    }

    float lastMiniPlayerScaleX = -1f;

    void RefreshMiniPlayerPlaybackUi(bool isPlaying, double curSeconds, double totSeconds) {
        if (uiDestroyed || miniPlayerBarHost == null) {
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
}
