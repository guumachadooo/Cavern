using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Dynamic rounded-rectangle ViewOutlineProvider for the Now Playing Sheet morph animation.
/// </summary>
public sealed class SheetMorphOutlineProvider : ViewOutlineProvider {
    public float CornerRadiusPx { get; set; }

    public override void GetOutline(View view, Outline outline) {
        if (view == null || outline == null) {
            return;
        }
        outline.SetRoundRect(0, 0, view.Width, view.Height, Math.Max(0f, CornerRadiusPx));
    }
}

/// <summary>
/// W63.5: Full-header &amp; scroll-top swipe-down intercepting container for the Now Playing Sheet.
/// Captures downward vertical swipes across the grabber, full header (including over buttons/pills once touch slop is exceeded),
/// and top-of-scroll content while strictly excluding interactive sliders, horizontal scrollers, and the 3D RoomSimulatorView.
/// </summary>
public sealed class NowPlayingSheetContainer(MainUiContext ui, NowPlayingSheetController sheet) : LinearLayout(ui.Host) {
    readonly MainUiContext ui = ui ?? throw new ArgumentNullException(nameof(ui));
    readonly NowPlayingSheetController sheet = sheet ?? throw new ArgumentNullException(nameof(sheet));

    float downRawX;
    float downRawY;
    float downLocalY;
    long downTimeMs;
    bool draggingDown;
    bool downInExcludedWidget;
    readonly int[] locBuf = new int[2];

    MusicPlayerCoreController CoreCtrl => ui.Controllers.GetOrCreate(() => new MusicPlayerCoreController(ui));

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
        ScrollView activeScroll = sheet.ActiveNowPlayingSubView == 2
            ? sheet.Stage3dScrollView
            : CoreCtrl.MusicNowPlayingScrollView;
        return activeScroll == null || activeScroll.ScrollY <= 2;
    }

    int GetHeaderZoneBottomPx() {
        int hdrBottom = sheet.NowPlayingSheetHeaderView != null
            ? sheet.NowPlayingSheetHeaderView.Bottom + ui.Shell.Helpers.Dp(8)
            : 0;
        return Math.Max(hdrBottom, ui.Shell.Helpers.Dp(96));
    }

    public override bool OnInterceptTouchEvent(MotionEvent ev) {
        if (ev == null || !sheet.IsNowPlayingSheetOpen) {
            return base.OnInterceptTouchEvent(ev);
        }
        float slop = ViewConfiguration.Get(ui.Host)?.ScaledTouchSlop ?? ui.Shell.Helpers.Dp(8);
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
                    sheet.CancelNowPlayingMorphAnimator();
                    sheet.SetBackgroundShellHiddenForNowPlaying(false);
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
        if (ev == null || !sheet.IsNowPlayingSheetOpen) {
            return base.OnTouchEvent(ev);
        }
        float slop = ViewConfiguration.Get(ui.Host)?.ScaledTouchSlop ?? ui.Shell.Helpers.Dp(8);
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
                    sheet.CancelNowPlayingMorphAnimator();
                    sheet.SetBackgroundShellHiddenForNowPlaying(false);
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                }
                if (draggingDown) {
                    float dragSpan = Math.Max(ui.Shell.Helpers.Dp(340), Height * 0.62f);
                    float p = 1f - Math.Clamp(Math.Max(0f, dy) / dragSpan, 0f, 1f);
                    sheet.ApplyNowPlayingMorphProgress(p);
                    return true;
                }
                return true;
            }
            case MotionEventActions.Up: {
                float dy = ev.RawY - downRawY;
                long dt = Math.Max(1L, ev.EventTime - downTimeMs);
                float velDownPxPerSec = (dy * 1000f) / dt;
                bool commitDismiss = draggingDown && (dy >= ui.Shell.Helpers.Dp(88) || velDownPxPerSec >= ui.Shell.Helpers.Dp(540));
                bool wasDragging = draggingDown;
                draggingDown = false;
                downInExcludedWidget = false;
                if (commitDismiss) {
                    sheet.CloseNowPlayingSheet(sheet.NowPlayingMorphProgress);
                } else if (wasDragging) {
                    sheet.AnimateNowPlayingMorphTo(1f, sheet.NowPlayingMorphProgress, OneUiTheme.SecQsDetailOpenMs, hideSheetOnEnd: false);
                }
                return true;
            }
            case MotionEventActions.Cancel: {
                bool wasDragging = draggingDown;
                draggingDown = false;
                downInExcludedWidget = false;
                if (wasDragging) {
                    sheet.AnimateNowPlayingMorphTo(1f, sheet.NowPlayingMorphProgress, 200, hideSheetOnEnd: false);
                }
                return true;
            }
        }
        return base.OnTouchEvent(ev);
    }
}
