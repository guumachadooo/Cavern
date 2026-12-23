using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Views;

/// <summary>
/// Builds and updates the One UI 9 floating flight-recorder pill view hierarchy,
/// handles <see cref="DragAndTapListener"/> gestures, inset clamping, edge snap animation,
/// and position persistence.
/// </summary>
internal sealed class FloatingRecorderPillViewBuilder {
    const float DragSlopDp = 8f;

    internal enum TapTarget {
        Container,
        RecStop,
        MicToggle,
        Bookmark
    }

    sealed class DragAndTapListener(FloatingRecorderPillViewBuilder owner, TapTarget target)
        : Java.Lang.Object, View.IOnTouchListener {
        public bool OnTouch(View v, MotionEvent e) => owner.HandleTouch(target, v, e);
    }

    readonly Activity activity;
    readonly FrameLayout rootHost;
    readonly AppSettingsStore store;
    readonly Func<bool> isDisposed, isActivityAlive, isEnabled, isStopping, getPulseBright, isWindowManagerHosted;
    readonly Func<float, float, bool> tryUpdateSubPanelLayout;
    readonly Action<TapTarget, View> onTap;
    readonly float dragSlopPx;

    LinearLayout pillContainer;
    View statusDot, recStopGlyph, dividerView;
    FrameLayout recStopBtn, micToggleBtn, bookmarkBtn;
    TextView timerText, micToggleText, bookmarkBadgeText;
    int lastVoiceVisualState = -1;
    int insetLeftPx, insetTopPx, insetRightPx, insetBottomPx;
    float currentX, currentY;
    bool positionInitialized, isDragging, dragMoved;
    float downRawX, downRawY, startDragX, startDragY;

    internal LinearLayout PillContainer => pillContainer;
    internal float CurrentX => currentX;
    internal float CurrentY => currentY;

    internal FloatingRecorderPillViewBuilder(
        Activity activity, FrameLayout rootHost, AppSettingsStore store,
        Func<bool> isDisposed, Func<bool> isActivityAlive, Func<bool> isEnabled,
        Func<bool> isStopping, Func<bool> getPulseBright, Func<bool> isWindowManagerHosted,
        Func<float, float, bool> tryUpdateSubPanelLayout, Action<TapTarget, View> onTap) {
        this.activity = activity;
        this.rootHost = rootHost;
        this.store = store;
        this.isDisposed = isDisposed;
        this.isActivityAlive = isActivityAlive;
        this.isEnabled = isEnabled;
        this.isStopping = isStopping;
        this.getPulseBright = getPulseBright;
        this.isWindowManagerHosted = isWindowManagerHosted;
        this.tryUpdateSubPanelLayout = tryUpdateSubPanelLayout;
        this.onTap = onTap;
        dragSlopPx = Math.Max(10f, OneUiTheme.Dp(activity, DragSlopDp));
    }

    int Dp(float dp) => OneUiTheme.Dp(activity, dp);

    static AndroidStrings S => AndroidStrings.Active;

    internal void BuildPillView() {
        pillContainer = new LinearLayout(activity) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false,
            Clickable = true,
            Focusable = false,
            Elevation = Dp(28),
            TranslationZ = Dp(28),
            ContentDescription = "CavernizeFlightRecorderPill"
        };
        pillContainer.SetGravity(GravityFlags.CenterVertical);
        pillContainer.SetPadding(Dp(8), Dp(6), Dp(10), Dp(6));
        pillContainer.SetMinimumHeight(Dp(42));

        // 1. Live recording status dot (grip indicator when idle, pulsing red dot when recording)
        statusDot = new View(activity);
        pillContainer.AddView(statusDot, new LinearLayout.LayoutParams(Dp(8), Dp(8)) { RightMargin = Dp(6) });

        // 2. Record / Stop primary circular trigger button
        recStopBtn = new FrameLayout(activity) { Clickable = true, Focusable = false, ContentDescription = "RecordOrStop" };
        recStopGlyph = new View(activity);
        recStopBtn.AddView(recStopGlyph, new FrameLayout.LayoutParams(Dp(12), Dp(12)) { Gravity = GravityFlags.Center });
        pillContainer.AddView(recStopBtn, new LinearLayout.LayoutParams(Dp(30), Dp(30)) { RightMargin = Dp(7) });

        // 3. Timer / REC label (1 Hz update while recording)
        timerText = CreatePillLabel(S["FlightRecPillRec"], 12f, Typeface.Monospace, OneUiTheme.TextPrimary);
        pillContainer.AddView(timerText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        // 3b. Compact 28dp phone-mic voice narration toggle / live badge
        micToggleBtn = new FrameLayout(activity) { Clickable = true, Focusable = false, ContentDescription = S["FlightRecVoicePillDesc"] };
        micToggleBtn.SetMinimumWidth(Dp(28));
        micToggleBtn.SetPadding(Dp(6), 0, Dp(6), 0);
        micToggleText = CreatePillLabel(S["FlightRecVoiceActiveBadge"], 10f, OneUiTheme.GetAppleFontBold(activity), OneUiTheme.TextPrimary);
        micToggleText.Gravity = GravityFlags.Center;
        micToggleBtn.AddView(micToggleText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.Center });
        pillContainer.AddView(micToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(28)) { LeftMargin = Dp(6) });
        lastVoiceVisualState = -1;

        // 4. Vertical divider + Bookmark button (visible only while actively recording)
        dividerView = new View(activity) { Visibility = ViewStates.Gone };
        dividerView.SetBackgroundColor(OneUiTheme.BorderSubtle);
        pillContainer.AddView(dividerView, new LinearLayout.LayoutParams(Dp(1), Dp(18)) { LeftMargin = Dp(8), RightMargin = Dp(6) });

        bookmarkBtn = new FrameLayout(activity) { Visibility = ViewStates.Gone, Clickable = true, Focusable = false, ContentDescription = S["FlightRecBookmarkDesc"] };
        bookmarkBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 64), 99f, OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 150), 1f);
        bookmarkBadgeText = CreatePillLabel("#", 11f, OneUiTheme.GetAppleFontBold(activity), OneUiTheme.TextPrimary);
        bookmarkBadgeText.Gravity = GravityFlags.Center;
        bookmarkBtn.AddView(bookmarkBadgeText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.Center });
        pillContainer.AddView(bookmarkBtn, new LinearLayout.LayoutParams(Dp(28), Dp(28)));

        // Unified drag-and-tap touch listener on container and child buttons so dragging works anywhere on the pill
        pillContainer.SetOnTouchListener(new DragAndTapListener(this, TapTarget.Container));
        recStopBtn.SetOnTouchListener(new DragAndTapListener(this, TapTarget.RecStop));
        micToggleBtn.SetOnTouchListener(new DragAndTapListener(this, TapTarget.MicToggle));
        bookmarkBtn.SetOnTouchListener(new DragAndTapListener(this, TapTarget.Bookmark));

        RefreshPillVisuals();
    }

    TextView CreatePillLabel(string text, float textSizeSp, Typeface font, Color color) {
        TextView tv = new(activity) { Text = text, TextSize = textSizeSp, Typeface = font };
        tv.SetSingleLine(true);
        tv.SetIncludeFontPadding(false);
        tv.SetTextColor(color);
        return tv;
    }

    internal void ClearTouchListeners() {
        try {
            pillContainer?.SetOnTouchListener(null);
            recStopBtn?.SetOnTouchListener(null);
            micToggleBtn?.SetOnTouchListener(null);
            bookmarkBtn?.SetOnTouchListener(null);
        } catch {
            // Best-effort touch listener cleanup
        }
    }

    internal void RebuildDetachedPill() {
        if (pillContainer == null) {
            return;
        }
        float savedTx = pillContainer.TranslationX;
        float savedTy = pillContainer.TranslationY;
        try {
            pillContainer.Animate()?.Cancel();
        } catch {
            // Best-effort cleanup on stale pill
        }
        ClearTouchListeners();
        BuildPillView();
        if (pillContainer != null) {
            pillContainer.TranslationX = savedTx;
            pillContainer.TranslationY = savedTy;
        }
    }

    internal void UpdateInsets(int leftPx, int topPx, int rightPx, int bottomPx) {
        insetLeftPx = Math.Max(0, leftPx);
        insetTopPx = Math.Max(0, topPx);
        insetRightPx = Math.Max(0, rightPx);
        insetBottomPx = Math.Max(0, bottomPx);
        if (isEnabled() && !isDisposed()) {
            ApplyClampedPosition(animateSnap: false);
        }
    }

    internal bool IsEventInsideOverlay(MotionEvent ev) {
        if (ev == null || !isEnabled() || pillContainer == null || pillContainer.Visibility != ViewStates.Visible || !pillContainer.IsAttachedToWindow) {
            return false;
        }
        int[] loc = new int[2];
        pillContainer.GetLocationOnScreen(loc);
        float rx = ev.RawX;
        float ry = ev.RawY;
        return rx >= loc[0] && rx <= loc[0] + pillContainer.Width && ry >= loc[1] && ry <= loc[1] + pillContainer.Height;
    }

    internal bool IsOverlayView(View v) {
        for (View cur = v; cur != null && pillContainer != null; cur = cur.Parent as View) {
            if (ReferenceEquals(cur, pillContainer)) {
                return true;
            }
        }
        return false;
    }

    internal void SetBookmarkCount(int count) {
        if (bookmarkBadgeText != null) {
            bookmarkBadgeText.Text = $"#{count}";
        }
    }

    internal void UpdateTimerTickVisuals(FlightRecorderLiveStatus live, bool pulseBright) {
        if (isDisposed() || pillContainer == null) {
            return;
        }
        int totalSec = Math.Max(0, (int)Math.Floor(live.ElapsedSeconds));
        timerText.Text = $"{totalSec / 60:00}:{totalSec % 60:00}";
        statusDot.Alpha = pulseBright ? 1f : 0.32f;
        bookmarkBadgeText.Text = live.BookmarkCount > 0 ? $"#{live.BookmarkCount}" : "#";
        RefreshVoiceToggleVisuals();
    }

    internal void RefreshPillVisuals() {
        if (isDisposed() || pillContainer == null) {
            return;
        }
        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        bool rec = state == FlightRecorderState.Recording;
        bool fin = state == FlightRecorderState.Finalizing || isStopping();

        Color borderCol = rec ? OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 225) : OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 115);
        Color bgCol = rec ? Color.Argb(238, 38, 16, 20) : Color.Argb(228, 22, 24, 32);
        pillContainer.Background = OneUiTheme.CreateRoundedDrawable(activity, bgCol, OneUiTheme.PillCornerDp, borderCol, rec ? 1.5f : 1f);

        Color dotCol = rec ? OneUiTheme.FunctionalRed : (fin ? OneUiTheme.FunctionalAmber : OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 155));
        statusDot.Background = OneUiTheme.CreateRoundedDrawable(activity, dotCol, 99f);
        statusDot.Alpha = rec ? (getPulseBright() ? 1f : 0.32f) : 0.9f;

        if (rec) {
            recStopBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.FunctionalRed, 99f);
            recStopGlyph.Background = OneUiTheme.CreateRoundedDrawable(activity, Color.White, 2.5f);
            SetStopGlyphSize(Dp(10));
            FlightRecorderLiveStatus live = DiagnosticFlightRecorderService.GetLiveStatus();
            int totalSec = Math.Max(0, (int)Math.Floor(live.ElapsedSeconds));
            timerText.Text = $"{totalSec / 60:00}:{totalSec % 60:00}";
            timerText.SetTextColor(Color.White);
            dividerView.Visibility = ViewStates.Visible;
            bookmarkBtn.Visibility = ViewStates.Visible;
            bookmarkBadgeText.Text = live.BookmarkCount > 0 ? $"#{live.BookmarkCount}" : "#";
        } else if (fin) {
            recStopBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalAmber, 210), 99f);
            recStopGlyph.Background = OneUiTheme.CreateRoundedDrawable(activity, Color.White, 99f);
            timerText.Text = S["FlightRecPillSaving"];
            timerText.SetTextColor(OneUiTheme.FunctionalAmber);
            dividerView.Visibility = ViewStates.Gone;
            bookmarkBtn.Visibility = ViewStates.Gone;
        } else {
            recStopBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 48), 99f, OneUiTheme.FunctionalRed, 1.4f);
            recStopGlyph.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.FunctionalRed, 99f);
            SetStopGlyphSize(Dp(12));
            timerText.Text = S["FlightRecPillRec"];
            timerText.SetTextColor(OneUiTheme.TextPrimary);
            dividerView.Visibility = ViewStates.Gone;
            bookmarkBtn.Visibility = ViewStates.Gone;
        }

        RefreshVoiceToggleVisuals();

        // Re-clamp once width changes (Idle <-> Recording)
        if (isEnabled() && pillContainer.IsAttachedToWindow) {
            pillContainer.Post(() => {
                if (isActivityAlive() && isEnabled()) {
                    ApplyClampedPosition(animateSnap: false);
                }
            });
        }
    }

    void SetStopGlyphSize(int px) {
        if (recStopGlyph.LayoutParameters is FrameLayout.LayoutParams glp && (glp.Width != px || glp.Height != px)) {
            glp.Width = px;
            glp.Height = px;
            recStopGlyph.LayoutParameters = glp;
        }
    }

    internal void RefreshVoiceToggleVisuals() {
        if (isDisposed() || micToggleBtn == null || micToggleText == null) {
            return;
        }
        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        if (state == FlightRecorderState.Finalizing || isStopping()) {
            micToggleBtn.Visibility = ViewStates.Gone;
            return;
        }
        micToggleBtn.Visibility = ViewStates.Visible;
        micToggleText.Text = S["FlightRecVoiceActiveBadge"];

        bool rec = state == FlightRecorderState.Recording;
        bool enabledOpt = store.FloatingRecorderIncludeVoiceNarration;
        int visualState;
        if (rec) {
            bool voiceLive = DiagnosticFlightRecorderService.GetLiveStatus().IsVoiceNarrationActive;
            visualState = voiceLive ? 3 : (enabledOpt ? 4 : 5);
        } else {
            bool hasPerm = activity.CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Android.Content.PM.Permission.Granted;
            visualState = enabledOpt ? (hasPerm ? 1 : 2) : 0;
        }
        if (visualState == lastVoiceVisualState) {
            return;
        }
        lastVoiceVisualState = visualState;

        (Color bg, Color border, float strokeDp, Color textCol, float alpha) = visualState switch {
            3 => (OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 62), OneUiTheme.FunctionalGreen, 1.1f, Color.White, 1f),
            4 or 2 => (OneUiTheme.WithAlpha(OneUiTheme.FunctionalAmber, 48), OneUiTheme.FunctionalAmber, 1.1f, OneUiTheme.FunctionalAmber, 0.92f),
            1 => (OneUiTheme.WithAlpha(OneUiTheme.Primary, 64), OneUiTheme.PrimaryHigh, 1.1f, OneUiTheme.TextPrimary, 1f),
            5 => (OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 140), OneUiTheme.BorderSubtle, 1f, OneUiTheme.TextMuted, 0.45f),
            _ => (OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 170), OneUiTheme.BorderSubtle, 1f, OneUiTheme.TextMuted, 0.65f)
        };
        micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, bg, 99f, border, strokeDp);
        micToggleText.SetTextColor(textCol);
        micToggleBtn.Alpha = alpha;
    }

    internal void ClampCurrentPosition() {
        EnsurePositionInitialized();
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        currentX = Math.Clamp(currentX, minX, maxX);
        currentY = Math.Clamp(currentY, minY, maxY);
    }

    internal void ApplyClampedPosition(bool animateSnap) {
        if (pillContainer == null) {
            return;
        }
        ClampCurrentPosition();
        if (animateSnap && !isWindowManagerHosted()) {
            pillContainer.Animate().TranslationX(currentX).TranslationY(currentY)
                .SetDuration(190)
                .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
                .Start();
        } else {
            ApplyPositionImmediate();
        }
    }

    internal void ApplyPositionImmediate() {
        if (pillContainer == null) {
            return;
        }
        if (isWindowManagerHosted() && tryUpdateSubPanelLayout(currentX, currentY)) {
            return;
        }
        pillContainer.TranslationX = currentX;
        pillContainer.TranslationY = currentY;
    }

    void EnsurePositionInitialized() {
        if (positionInitialized) {
            return;
        }
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        currentX = minX + Math.Clamp(store.FloatingRecorderPosXFrac, 0f, 1f) * Math.Max(0f, maxX - minX);
        currentY = minY + Math.Clamp(store.FloatingRecorderPosYFrac, 0f, 1f) * Math.Max(0f, maxY - minY);
        positionInitialized = true;
    }

    (float minX, float maxX, float minY, float maxY) GetSafeBounds() {
        int screenW = rootHost.Width > 0 ? rootHost.Width : (activity.Resources?.DisplayMetrics?.WidthPixels ?? 1080);
        int screenH = rootHost.Height > 0 ? rootHost.Height : (activity.Resources?.DisplayMetrics?.HeightPixels ?? 2340);
        int pillW = pillContainer.Width > 0 ? pillContainer.Width : Dp(124);
        int pillH = pillContainer.Height > 0 ? pillContainer.Height : Dp(44);
        int pad = Dp(8);
        float minX = insetLeftPx + pad;
        float maxX = Math.Max(minX, screenW - insetRightPx - pillW - pad);
        float minY = insetTopPx + pad;
        float maxY = Math.Max(minY, screenH - insetBottomPx - pillH - Dp(14));
        return (minX, maxX, minY, maxY);
    }

    bool HandleTouch(TapTarget target, View v, MotionEvent e) {
        if (e == null || isDisposed() || pillContainer == null) {
            return false;
        }
        switch (e.ActionMasked) {
            case MotionEventActions.Down:
                isDragging = true;
                dragMoved = false;
                downRawX = e.RawX;
                downRawY = e.RawY;
                startDragX = currentX;
                startDragY = currentY;
                pillContainer.Animate()?.Cancel();
                pillContainer.ScaleX = 0.96f;
                pillContainer.ScaleY = 0.96f;
                return true;

            case MotionEventActions.Move:
                if (!isDragging) {
                    return false;
                }
                float dx = e.RawX - downRawX;
                float dy = e.RawY - downRawY;
                if (!dragMoved && (dx * dx + dy * dy) >= (dragSlopPx * dragSlopPx)) {
                    dragMoved = true;
                }
                if (dragMoved) {
                    (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
                    currentX = Math.Clamp(startDragX + dx, minX, maxX);
                    currentY = Math.Clamp(startDragY + dy, minY, maxY);
                    ApplyPositionImmediate();
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                bool wasDrag = dragMoved;
                isDragging = false;
                dragMoved = false;
                pillContainer.ScaleX = 1f;
                pillContainer.ScaleY = 1f;
                if (wasDrag) {
                    SnapToNearestEdgeAndPersist();
                } else if (e.ActionMasked == MotionEventActions.Up) {
                    onTap(target, v);
                }
                return true;

            default:
                return false;
        }
    }

    void SnapToNearestEdgeAndPersist() {
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        currentX = currentX <= (minX + maxX) * 0.5f ? minX : maxX;
        currentY = Math.Clamp(currentY, minY, maxY);

        float spanX = Math.Max(1f, maxX - minX);
        float spanY = Math.Max(1f, maxY - minY);
        store.FloatingRecorderPosXFrac = Math.Clamp((currentX - minX) / spanX, 0f, 1f);
        store.FloatingRecorderPosYFrac = Math.Clamp((currentY - minY) / spanY, 0.06f, 0.88f);
        ApplyClampedPosition(animateSnap: true);
    }
}
