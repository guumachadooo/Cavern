using System.Runtime.CompilerServices;

using Android.Animation;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Tab container touch-swipe handler supporting horizontal swipe navigation between tabs when outside the Play tab
/// (allows swiping from 3D Room into Play, while disabling swipe away from Play), with strict touch
/// disambiguation so 3D Room orbit, sliders, and scrollable chips are never intercepted.
/// </summary>
public sealed class NavigationShellSwipeHost {
    static readonly ConditionalWeakTable<View, NavigationShellSwipeHost> HostsByView = new();

    readonly FrameLayout hostView;
    readonly Func<int> getActiveTab;
    readonly Func<int> getTabCount;
    readonly Func<int, View> getContainerAt;
    readonly Action<int, float> switchTabFromDrag;
    readonly Func<bool> canSwipeTabs;
    readonly float touchSlop;
    readonly float commitDistPx;
    readonly float flingVelPxPerSec;
    readonly float density;

    float downRawX;
    float downRawY;
    float lastMoveRawX;
    long lastMoveTimeMs;
    long downTimeMs;
    float liveVelPxPerSec;
    bool ignoreGesture;
    bool isSwiping;
    int peekingNeighborTab = -1;
    ValueAnimator activeSnapAnimator;
    int snapAnimGen;

    /// <summary>Initializes a new <see cref="NavigationShellSwipeHost"/> bound to <paramref name="hostView"/>.</summary>
    public NavigationShellSwipeHost(
        FrameLayout hostView,
        Func<int> getActiveTab,
        Func<int> getTabCount,
        Func<int, View> getContainerAt,
        Action<int, float> switchTabFromDrag,
        Func<bool> canSwipeTabs = null) {
        this.hostView = hostView ?? throw new ArgumentNullException(nameof(hostView));
        this.getActiveTab = getActiveTab;
        this.getTabCount = getTabCount;
        this.getContainerAt = getContainerAt;
        this.switchTabFromDrag = switchTabFromDrag;
        this.canSwipeTabs = canSwipeTabs;
        Context ctx = hostView.Context ?? throw new ArgumentNullException(nameof(hostView));
        density = ctx.Resources?.DisplayMetrics?.Density ?? 3f;
        touchSlop = ViewConfiguration.Get(ctx)?.ScaledTouchSlop ?? (int)(8f * density);
        commitDistPx = 64f * density;
        flingVelPxPerSec = 360f * density;
        HostsByView.AddOrUpdate(hostView, this);
        hostView.ViewDetachedFromWindow += (_, _) => CancelActiveSnap();
    }

    /// <summary>Cancels and disposes any in-flight swipe snap-back animation for this host.</summary>
    public void CancelActiveSnap() {
        ValueAnimator anim = activeSnapAnimator;
        activeSnapAnimator = null;
        snapAnimGen++;
        if (anim != null) {
            try { anim.Cancel(); } catch { }
            try { anim.Dispose(); } catch { }
        }
    }

    /// <summary>Cancels any active snap-back animation bound to <paramref name="hostOrChild"/> or its parent swipe host.</summary>
    public static void CancelActiveSnapFor(View hostOrChild) {
        if (hostOrChild == null) {
            return;
        }
        if (HostsByView.TryGetValue(hostOrChild, out NavigationShellSwipeHost directHost)) {
            directHost.CancelActiveSnap();
            return;
        }
        if (hostOrChild.Parent is View parentView && HostsByView.TryGetValue(parentView, out NavigationShellSwipeHost parentHost)) {
            parentHost.CancelActiveSnap();
        }
    }

    public bool OnInterceptTouchEvent(MotionEvent ev) {
        if (ev == null) {
            return false;
        }
        int curTab = getActiveTab();
        if (canSwipeTabs != null && !canSwipeTabs()) {
            isSwiping = false;
            ignoreGesture = true;
            return false;
        }

        switch (ev.ActionMasked) {
            case MotionEventActions.Down:
                CancelActiveSnap();
                downRawX = ev.RawX;
                downRawY = ev.RawY;
                lastMoveRawX = downRawX;
                downTimeMs = SystemClock.UptimeMillis();
                lastMoveTimeMs = downTimeMs;
                liveVelPxPerSec = 0f;
                isSwiping = false;
                peekingNeighborTab = -1;
                ignoreGesture = IsTouchInsideHorizontalControl(getContainerAt(curTab), downRawX, downRawY);
                return false;

            case MotionEventActions.Move:
                if (ignoreGesture) {
                    return false;
                }
                float dx = ev.RawX - downRawX;
                float dy = ev.RawY - downRawY;
                if (MathF.Abs(dy) > touchSlop * 1.25f && MathF.Abs(dy) > MathF.Abs(dx)) {
                    ignoreGesture = true;
                    return false;
                }
                if (MathF.Abs(dx) > touchSlop * 1.45f && MathF.Abs(dx) > MathF.Abs(dy) * 1.65f) {
                    int count = getTabCount();
                    bool canGoLeft = dx > 0 && curTab > 0;
                    bool canGoRight = dx < 0 && curTab < count - 1;
                    if (canGoLeft || canGoRight) {
                        isSwiping = true;
                        lastMoveRawX = ev.RawX;
                        lastMoveTimeMs = SystemClock.UptimeMillis();
                        return true;
                    }
                }
                return false;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                isSwiping = false;
                ignoreGesture = false;
                return false;
        }
        return false;
    }

    public bool OnTouchEvent(MotionEvent ev, Func<MotionEvent, bool> baseOnTouchEvent) {
        if (ev == null || !isSwiping) {
            return baseOnTouchEvent?.Invoke(ev) ?? false;
        }
        int curTab = getActiveTab();
        int count = getTabCount();
        View activeView = getContainerAt(curTab);
        float viewportW = Math.Max(1f, hostView.Width);
        float dx = ev.RawX - downRawX;

        switch (ev.ActionMasked) {
            case MotionEventActions.Move: {
                long nowMs = SystemClock.UptimeMillis();
                float dtSec = Math.Max(0.004f, (nowMs - lastMoveTimeMs) * 0.001f);
                float instVel = MathF.Abs(ev.RawX - lastMoveRawX) / dtSec;
                liveVelPxPerSec = liveVelPxPerSec * 0.45f + instVel * 0.55f;
                lastMoveRawX = ev.RawX;
                lastMoveTimeMs = nowMs;

                bool allowedLeft = dx > 0 && curTab > 0;
                bool allowedRight = dx < 0 && curTab < count - 1;
                float offsetX = (allowedLeft || allowedRight)
                    ? Math.Clamp(dx, -viewportW, viewportW)
                    : dx * 0.14f;

                int desiredNeighbor = allowedLeft ? curTab - 1 : (allowedRight ? curTab + 1 : -1);
                if (peekingNeighborTab >= 0 && peekingNeighborTab != desiredNeighbor) {
                    View oldN = getContainerAt(peekingNeighborTab);
                    if (oldN != null) {
                        OneUiMotionBlur.ClearMotionBlur(oldN);
                        oldN.TranslationX = 0f;
                        oldN.Visibility = ViewStates.Gone;
                    }
                }
                peekingNeighborTab = desiredNeighbor;

                float dragFrac = Math.Clamp(MathF.Abs(offsetX) / Math.Max(1f, viewportW), 0f, 1f);
                float dragScale = 1f - 0.014f * dragFrac;
                if (activeView != null) {
                    activeView.TranslationX = offsetX;
                    activeView.ScaleX = dragScale;
                    activeView.ScaleY = dragScale;
                    activeView.Alpha = 1f;
                }
                if (desiredNeighbor >= 0) {
                    View neighbor = getContainerAt(desiredNeighbor);
                    if (neighbor != null) {
                        neighbor.Visibility = ViewStates.Visible;
                        neighbor.Alpha = 1f;
                        neighbor.ScaleX = 0.988f + 0.012f * dragFrac;
                        neighbor.ScaleY = neighbor.ScaleX;
                        neighbor.TranslationX = offsetX + (desiredNeighbor - curTab) * viewportW;
                    }
                }
                return true;
            }

            case MotionEventActions.Up:
            case MotionEventActions.Cancel: {
                isSwiping = false;
                long dt = Math.Max(16, SystemClock.UptimeMillis() - downTimeMs);
                float avgVel = MathF.Abs(dx) * 1000f / dt;
                float effectiveVel = Math.Max(avgVel, liveVelPxPerSec);
                bool commit = ev.ActionMasked == MotionEventActions.Up &&
                              (MathF.Abs(dx) >= commitDistPx || (MathF.Abs(dx) >= touchSlop * 2f && effectiveVel >= flingVelPxPerSec));
                int target = curTab;
                if (commit) {
                    if (dx > 0 && curTab > 0) {
                        target = curTab - 1;
                    } else if (dx < 0 && curTab < count - 1) {
                        target = curTab + 1;
                    }
                }
                int neighborIdx = peekingNeighborTab;
                peekingNeighborTab = -1;
                float currentOffset = activeView?.TranslationX ?? 0f;
                if (target != curTab) {
                    CancelActiveSnap();
                    switchTabFromDrag(target, currentOffset);
                } else {
                    CancelActiveSnap();
                    int mySnapGen = ++snapAnimGen;
                    View neighbor = neighborIdx >= 0 ? getContainerAt(neighborIdx) : null;
                    ValueAnimator snap = ValueAnimator.OfFloat(currentOffset, 0f);
                    activeSnapAnimator = snap;
                    snap.SetDuration(200);
                    snap.SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f));
                    snap.Update += (_, e) => {
                        if (mySnapGen != snapAnimGen || hostView.Handle == IntPtr.Zero || !hostView.IsAttachedToWindow) {
                            return;
                        }
                        float cur = (float)(e.Animation?.AnimatedValue ?? 0f);
                        float frac = Math.Clamp(MathF.Abs(cur) / Math.Max(1f, viewportW), 0f, 1f);
                        float snapSc = 1f - 0.012f * frac;
                        if (activeView != null && activeView.Handle != IntPtr.Zero) {
                            activeView.TranslationX = cur;
                            activeView.ScaleX = snapSc;
                            activeView.ScaleY = snapSc;
                        }
                        if (neighbor != null && neighbor.Handle != IntPtr.Zero) {
                            neighbor.TranslationX = cur + (neighborIdx - curTab) * viewportW;
                            neighbor.ScaleX = snapSc;
                            neighbor.ScaleY = snapSc;
                        }
                    };
                    bool cleaned = false;
                    void CleanSnap() {
                        if (cleaned) {
                            return;
                        }
                        cleaned = true;
                        if (ReferenceEquals(activeSnapAnimator, snap)) {
                            activeSnapAnimator = null;
                            hostView.Post(() => { try { snap.Dispose(); } catch { } });
                        }
                        if (hostView.Handle == IntPtr.Zero || !hostView.IsAttachedToWindow) {
                            return;
                        }
                        int currentActiveTab = getActiveTab();
                        if (activeView != null && activeView.Handle != IntPtr.Zero) {
                            OneUiMotionBlur.ClearMotionBlur(activeView);
                            OneUiMotionBlur.ClearHardwareLayer(activeView);
                            activeView.TranslationX = 0f;
                            activeView.ScaleX = 1f;
                            activeView.ScaleY = 1f;
                            activeView.Alpha = 1f;
                        }
                        if (neighbor != null && neighbor.Handle != IntPtr.Zero) {
                            OneUiMotionBlur.ClearMotionBlur(neighbor);
                            OneUiMotionBlur.ClearHardwareLayer(neighbor);
                            neighbor.TranslationX = 0f;
                            neighbor.ScaleX = 1f;
                            neighbor.ScaleY = 1f;
                            neighbor.Alpha = 1f;
                            if (neighborIdx != currentActiveTab) {
                                neighbor.Visibility = ViewStates.Gone;
                            }
                        }
                    }
                    snap.AnimationEnd += (_, _) => CleanSnap();
                    snap.AnimationCancel += (_, _) => CleanSnap();
                    snap.Start();
                }
                return true;
            }
        }
        return true;
    }

    static bool IsTouchInsideHorizontalControl(View root, float rawX, float rawY) {
        if (root == null || root.Visibility != ViewStates.Visible) {
            return false;
        }
        int[] loc = new int[2];
        root.GetLocationOnScreen(loc);
        if (rawX < loc[0] || rawX > loc[0] + root.Width || rawY < loc[1] || rawY > loc[1] + root.Height) {
            return false;
        }
        if (root is RoomSimulatorView or OneUiSeekBar or OneUiWaveMediaSeekBar or EditText) {
            return true;
        }
        if (root is HorizontalScrollView hsv && (hsv.CanScrollHorizontally(-1) || hsv.CanScrollHorizontally(1))) {
            return true;
        }
        if (root is ViewGroup vg) {
            for (int i = vg.ChildCount - 1; i >= 0; i--) {
                if (IsTouchInsideHorizontalControl(vg.GetChildAt(i), rawX, rawY)) {
                    return true;
                }
            }
        }
        return false;
    }
}
