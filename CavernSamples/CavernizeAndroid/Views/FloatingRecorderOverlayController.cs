using System.Globalization;

using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Views;

/// <summary>
/// Zero-permission One UI 9 floating draggable diagnostic flight-recorder pill (W64.2).
/// Anchors to <c>MainActivity.rootFrameHost</c> (GPU-only <c>TranslationX/Y</c> drag + edge snap, zero
/// <c>RenderEffect</c> blur) and promotes dynamically onto active <see cref="OneUiModalDialog"/> windows
/// via <see cref="WindowManagerTypes.ApplicationSubPanel"/> bound strictly to the dialog's attached
/// <c>DecorView.WindowToken</c> (zero <c>SYSTEM_ALERT_WINDOW</c> permission, zero <c>BadTokenException</c>).
/// </summary>
public sealed class FloatingRecorderOverlayController : IDisposable {
    const int TimerTickMs = 1000;
    const float DragSlopDp = 8f;

    readonly Activity activity;
    readonly FrameLayout rootHost;
    readonly AppSettingsStore store;
    readonly Handler uiHandler;
    readonly Func<FlightRecorderStartOptions> buildStartOptions;
    readonly Action<string, string, Action, string> confirmDestructiveAction;
    readonly Action onRecordingsChanged;
    readonly Func<bool> ensureVoiceMicPermission;

    LinearLayout pillContainer;
    View statusDot;
    FrameLayout recStopBtn;
    View recStopGlyph;
    TextView timerText;
    FrameLayout micToggleBtn;
    TextView micToggleText;
    FrameLayout bookmarkBtn;
    TextView bookmarkBadgeText;
    View dividerView;
    int lastVoiceVisualState = -1;

    bool isEnabled;
    bool isActivityResumed = true;
    bool isDisposed;
    bool isTimerRunning;
    bool pulseBright = true;

    // Anchor state: either inside rootHost (attachedDialog == null) or promoted as TYPE_APPLICATION_SUB_PANEL
    bool isAttachedToWindowManager;
    Dialog attachedDialog;
    WindowManagerLayoutParams subPanelParams;
    Dialog suppressedNamingDialog;

    // Safe screen insets in px
    int insetLeftPx;
    int insetTopPx;
    int insetRightPx;
    int insetBottomPx;

    // Current clamped pill screen position in px (top-left of pill)
    float currentX;
    float currentY;
    bool positionInitialized;

    // Drag tracking
    bool isDragging;
    bool dragMoved;
    float downRawX;
    float downRawY;
    float startDragX;
    float startDragY;
    float dragSlopPx;

    // Post-stop naming guard
    bool isStopping;
    bool isOpeningNamingDialog;

    bool IsActivityAlive => !isDisposed && activity != null && !activity.IsFinishing && !activity.IsDestroyed;

    public bool IsEnabled => isEnabled;

    public FloatingRecorderOverlayController(
        Activity activity,
        FrameLayout rootHost,
        AppSettingsStore store,
        Handler uiHandler,
        Func<FlightRecorderStartOptions> buildStartOptions,
        Action<string, string, Action, string> confirmDestructiveAction,
        Action onRecordingsChanged,
        Func<bool> ensureVoiceMicPermission = null) {
        this.activity = activity ?? throw new ArgumentNullException(nameof(activity));
        this.rootHost = rootHost ?? throw new ArgumentNullException(nameof(rootHost));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.uiHandler = uiHandler ?? new Handler(Looper.MainLooper);
        this.buildStartOptions = buildStartOptions;
        this.confirmDestructiveAction = confirmDestructiveAction;
        this.onRecordingsChanged = onRecordingsChanged;
        this.ensureVoiceMicPermission = ensureVoiceMicPermission;
        dragSlopPx = Math.Max(10f, OneUiTheme.Dp(activity, DragSlopDp));

        BuildPillView();

        OneUiModalDialog.DialogShown += OnOneUiDialogShown;
        OneUiModalDialog.DialogDismissed += OnOneUiDialogDismissed;
        DiagnosticFlightRecorderService.StateChanged += OnRecorderStateChanged;
        DiagnosticFlightRecorderService.RecordingAutoStopped += OnRecordingAutoStopped;
    }

    int Dp(float dp) => OneUiTheme.Dp(activity, dp);

    AndroidStrings S => AndroidStrings.Active;

    public void UpdateInsets(int leftPx, int topPx, int rightPx, int bottomPx) {
        insetLeftPx = Math.Max(0, leftPx);
        insetTopPx = Math.Max(0, topPx);
        insetRightPx = Math.Max(0, rightPx);
        insetBottomPx = Math.Max(0, bottomPx);
        if (isEnabled && !isDisposed) {
            ApplyClampedPosition(animateSnap: false);
        }
    }

    public void SetEnabled(bool enabled) {
        if (isDisposed) {
            return;
        }
        if (isEnabled == enabled) {
            if (enabled) {
                RefreshPillVisuals();
            }
            return;
        }
        isEnabled = enabled;
        if (enabled) {
            AttachToBestHost();
            RefreshPillVisuals();
            if (DiagnosticFlightRecorderService.IsRecording) {
                StartTimerTick();
            }
        } else {
            StopTimerTick();
            DetachFromCurrentHost();
        }
    }

    public void OnActivityResumed() {
        isActivityResumed = true;
        if (isEnabled && !isDisposed) {
            AttachToBestHost();
            RefreshPillVisuals();
            if (DiagnosticFlightRecorderService.IsRecording) {
                StartTimerTick();
            }
        }
    }

    public void OnActivityPaused() {
        isActivityResumed = false;
        StopTimerTick();
        // Always detach sub-panel before Activity pauses so no window token leaks
        if (isAttachedToWindowManager || attachedDialog != null) {
            DetachSubPanelOnly();
        }
    }

    /// <summary>Returns true if the touch event lands on the floating recorder pill so touch telemetry excludes self-taps.</summary>
    public bool IsEventInsideOverlay(MotionEvent ev) {
        if (ev == null || !isEnabled || pillContainer == null || pillContainer.Visibility != ViewStates.Visible || !pillContainer.IsAttachedToWindow) {
            return false;
        }
        int[] loc = new int[2];
        pillContainer.GetLocationOnScreen(loc);
        float rx = ev.RawX;
        float ry = ev.RawY;
        return rx >= loc[0] && rx <= loc[0] + pillContainer.Width &&
               ry >= loc[1] && ry <= loc[1] + pillContainer.Height;
    }

    /// <summary>Returns true if the given view is part of the floating recorder pill hierarchy.</summary>
    public bool IsOverlayView(View v) {
        if (v == null || pillContainer == null) {
            return false;
        }
        View cur = v;
        while (cur != null) {
            if (ReferenceEquals(cur, pillContainer)) {
                return true;
            }
            cur = cur.Parent as View;
        }
        return false;
    }

    void BuildPillView() {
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
        pillContainer.AddView(statusDot, new LinearLayout.LayoutParams(Dp(8), Dp(8)) {
            RightMargin = Dp(6)
        });

        // 2. Record / Stop primary circular trigger button
        recStopBtn = new FrameLayout(activity) {
            Clickable = true,
            Focusable = false,
            ContentDescription = "RecordOrStop"
        };
        recStopGlyph = new View(activity);
        recStopBtn.AddView(recStopGlyph, new FrameLayout.LayoutParams(Dp(12), Dp(12)) {
            Gravity = GravityFlags.Center
        });
        pillContainer.AddView(recStopBtn, new LinearLayout.LayoutParams(Dp(30), Dp(30)) {
            RightMargin = Dp(7)
        });

        // 3. Timer / REC label (1 Hz update while recording)
        timerText = new TextView(activity) {
            Text = S["FlightRecPillRec"],
            TextSize = 12f
        };
        timerText.SetSingleLine(true);
        timerText.SetIncludeFontPadding(false);
        timerText.Typeface = Typeface.Monospace;
        timerText.SetTextColor(OneUiTheme.TextPrimary);
        pillContainer.AddView(timerText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        // 3b. Compact 28dp phone-mic voice narration toggle / live badge
        micToggleBtn = new FrameLayout(activity) {
            Clickable = true,
            Focusable = false,
            ContentDescription = S["FlightRecVoicePillDesc"]
        };
        micToggleBtn.SetMinimumWidth(Dp(28));
        micToggleBtn.SetPadding(Dp(6), 0, Dp(6), 0);
        micToggleText = new TextView(activity) {
            Text = S["FlightRecVoiceActiveBadge"],
            TextSize = 10f,
            Gravity = GravityFlags.Center
        };
        micToggleText.SetSingleLine(true);
        micToggleText.SetIncludeFontPadding(false);
        micToggleText.Typeface = OneUiTheme.GetAppleFontBold(activity);
        micToggleBtn.AddView(micToggleText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            Gravity = GravityFlags.Center
        });
        pillContainer.AddView(micToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(28)) {
            LeftMargin = Dp(6)
        });
        lastVoiceVisualState = -1;

        // 4. Vertical divider + Bookmark button (visible only while actively recording)
        dividerView = new View(activity) {
            Visibility = ViewStates.Gone
        };
        dividerView.SetBackgroundColor(OneUiTheme.BorderSubtle);
        pillContainer.AddView(dividerView, new LinearLayout.LayoutParams(Dp(1), Dp(18)) {
            LeftMargin = Dp(8),
            RightMargin = Dp(6)
        });

        bookmarkBtn = new FrameLayout(activity) {
            Visibility = ViewStates.Gone,
            Clickable = true,
            Focusable = false,
            ContentDescription = S["FlightRecBookmarkDesc"]
        };
        bookmarkBtn.Background = OneUiTheme.CreateRoundedDrawable(
            activity,
            OneUiTheme.WithAlpha(OneUiTheme.Primary, 64),
            99f,
            OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 150),
            1f);
        bookmarkBadgeText = new TextView(activity) {
            Text = "#",
            TextSize = 11f,
            Gravity = GravityFlags.Center
        };
        bookmarkBadgeText.SetIncludeFontPadding(false);
        bookmarkBadgeText.SetSingleLine(true);
        bookmarkBadgeText.SetTextColor(OneUiTheme.TextPrimary);
        bookmarkBadgeText.Typeface = OneUiTheme.GetAppleFontBold(activity);
        bookmarkBtn.AddView(bookmarkBadgeText, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            Gravity = GravityFlags.Center
        });
        pillContainer.AddView(bookmarkBtn, new LinearLayout.LayoutParams(Dp(28), Dp(28)));

        // Unified drag-and-tap touch listener on container and child buttons so dragging works anywhere on the pill
        DragAndTapListener containerTouch = new(this, TapTarget.Container);
        DragAndTapListener recTouch = new(this, TapTarget.RecStop);
        DragAndTapListener micTouch = new(this, TapTarget.MicToggle);
        DragAndTapListener bmTouch = new(this, TapTarget.Bookmark);
        pillContainer.SetOnTouchListener(containerTouch);
        recStopBtn.SetOnTouchListener(recTouch);
        micToggleBtn.SetOnTouchListener(micTouch);
        bookmarkBtn.SetOnTouchListener(bmTouch);

        RefreshPillVisuals();
    }

    enum TapTarget {
        Container,
        RecStop,
        MicToggle,
        Bookmark
    }

    sealed class DragAndTapListener(FloatingRecorderOverlayController owner, TapTarget target)
        : Java.Lang.Object, View.IOnTouchListener {
        public bool OnTouch(View v, MotionEvent e) => owner.HandleTouch(target, v, e);
    }

    bool HandleTouch(TapTarget target, View v, MotionEvent e) {
        if (e == null || isDisposed || pillContainer == null) {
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
                if (e.ActionMasked == MotionEventActions.Up) {
                    if (wasDrag) {
                        SnapToNearestEdgeAndPersist();
                    } else {
                        OnPillTap(target, v);
                    }
                } else if (wasDrag) {
                    SnapToNearestEdgeAndPersist();
                }
                return true;

            default:
                return false;
        }
    }

    void OnPillTap(TapTarget target, View v) {
        if (isDisposed || isStopping) {
            return;
        }
        try {
            v?.PerformHapticFeedback(FeedbackConstants.ClockTick);
        } catch {
            // Best-effort haptic
        }

        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        if (target == TapTarget.MicToggle) {
            if (state == FlightRecorderState.Idle) {
                bool next = !store.FloatingRecorderIncludeVoiceNarration;
                store.FloatingRecorderIncludeVoiceNarration = next;
                RefreshVoiceToggleVisuals();
                onRecordingsChanged?.Invoke();
                if (next) {
                    ensureVoiceMicPermission?.Invoke();
                }
            }
            return;
        }
        if (target == TapTarget.Bookmark && state == FlightRecorderState.Recording) {
            int count = DiagnosticFlightRecorderService.AddBookmark();
            if (count > 0) {
                bookmarkBadgeText.Text = $"#{count}";
                Toast.MakeText(activity, string.Format(S["FlightRecBookmarkToastFmt"], count), ToastLength.Short).Show();
            }
            return;
        }

        if (state == FlightRecorderState.Idle) {
            FlightRecorderStartOptions opts = buildStartOptions?.Invoke() ?? new FlightRecorderStartOptions {
                IncludeDuplexInput = store.FloatingRecorderIncludeDuplexInput,
                IncludeVoiceNarration = store.FloatingRecorderIncludeVoiceNarration,
                SettingsStore = store
            };
            (bool ok, _, string err) = DiagnosticFlightRecorderService.StartRecording(activity, opts);
            if (ok) {
                RefreshPillVisuals();
                StartTimerTick();
                Toast.MakeText(activity, S["FlightRecStartToast"], ToastLength.Short).Show();
            } else {
                Toast.MakeText(activity, string.Format(S["FlightRecStartErrFmt"], err), ToastLength.Long).Show();
            }
        } else if (state == FlightRecorderState.Recording) {
            _ = StopAndPromptNamingAsync();
        }
    }

    async Task StopAndPromptNamingAsync() {
        if (isStopping || !IsActivityAlive) {
            return;
        }
        isStopping = true;
        StopTimerTick();
        RefreshPillVisuals();
        try {
            FlightRecordingManifest manifest = await DiagnosticFlightRecorderService.StopRecordingAsync();
            if (!IsActivityAlive) {
                isStopping = false;
                return;
            }
            uiHandler.Post(() => {
                isStopping = false;
                if (!IsActivityAlive) {
                    return;
                }
                RefreshPillVisuals();
                if (manifest != null) {
                    onRecordingsChanged?.Invoke();
                    ShowPostStopNamingModal(manifest);
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn("RECORDER", $"StopAndPromptNamingAsync: {ex.Message}");
            uiHandler.Post(() => {
                isStopping = false;
                if (!IsActivityAlive) {
                    return;
                }
                RefreshPillVisuals();
            });
        }
    }

    void OnRecordingAutoStopped(FlightRecordingManifest manifest) {
        if (isDisposed || manifest == null) {
            return;
        }
        uiHandler.Post(() => {
            if (!IsActivityAlive) {
                return;
            }
            StopTimerTick();
            RefreshPillVisuals();
            onRecordingsChanged?.Invoke();
            ShowPostStopNamingModal(manifest);
        });
    }

    void OnRecorderStateChanged(FlightRecorderState state, string _) {
        if (isDisposed) {
            return;
        }
        uiHandler.Post(() => {
            if (!IsActivityAlive) {
                return;
            }
            RefreshPillVisuals();
            if (state == FlightRecorderState.Recording && isEnabled && isActivityResumed) {
                StartTimerTick();
            } else if (state != FlightRecorderState.Recording) {
                StopTimerTick();
            }
        });
    }

    void RefreshPillVisuals() {
        if (isDisposed || pillContainer == null) {
            return;
        }
        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        bool rec = state == FlightRecorderState.Recording;
        bool fin = state == FlightRecorderState.Finalizing || isStopping;

        Color borderCol = rec
            ? OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 225)
            : OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 115);
        Color bgCol = rec
            ? Color.Argb(238, 38, 16, 20)
            : Color.Argb(228, 22, 24, 32);
        pillContainer.Background = OneUiTheme.CreateRoundedDrawable(activity, bgCol, OneUiTheme.PillCornerDp, borderCol, rec ? 1.5f : 1f);

        Color dotCol = rec
            ? OneUiTheme.FunctionalRed
            : (fin ? OneUiTheme.FunctionalAmber : OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 155));
        statusDot.Background = OneUiTheme.CreateRoundedDrawable(activity, dotCol, 99f);
        statusDot.Alpha = rec ? (pulseBright ? 1f : 0.32f) : 0.9f;

        if (rec) {
            recStopBtn.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.FunctionalRed, 99f);
            recStopGlyph.Background = OneUiTheme.CreateRoundedDrawable(activity, Color.White, 2.5f);
            if (recStopGlyph.LayoutParameters is FrameLayout.LayoutParams glp) {
                int sq = Dp(10);
                if (glp.Width != sq || glp.Height != sq) {
                    glp.Width = sq;
                    glp.Height = sq;
                    recStopGlyph.LayoutParameters = glp;
                }
            }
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
            if (recStopGlyph.LayoutParameters is FrameLayout.LayoutParams glp) {
                int dot = Dp(12);
                if (glp.Width != dot || glp.Height != dot) {
                    glp.Width = dot;
                    glp.Height = dot;
                    recStopGlyph.LayoutParameters = glp;
                }
            }
            timerText.Text = S["FlightRecPillRec"];
            timerText.SetTextColor(OneUiTheme.TextPrimary);
            dividerView.Visibility = ViewStates.Gone;
            bookmarkBtn.Visibility = ViewStates.Gone;
        }

        RefreshVoiceToggleVisuals();

        // Re-clamp once width changes (Idle <-> Recording)
        if (isEnabled && pillContainer.IsAttachedToWindow) {
            pillContainer.Post(() => {
                if (!IsActivityAlive) {
                    return;
                }
                if (isEnabled) {
                    ApplyClampedPosition(animateSnap: false);
                }
            });
        }
    }

    public void RefreshVoiceToggleVisuals() {
        if (isDisposed || micToggleBtn == null || micToggleText == null) {
            return;
        }
        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        bool fin = state == FlightRecorderState.Finalizing || isStopping;
        if (fin) {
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

        switch (visualState) {
            case 3: // Recording + live phone mic active
                micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    activity,
                    OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 62),
                    99f,
                    OneUiTheme.FunctionalGreen,
                    1.1f);
                micToggleText.SetTextColor(Color.White);
                micToggleBtn.Alpha = 1f;
                break;
            case 4: // Recording + requested but mic busy / denied
            case 2: // Idle + enabled but mic permission pending/denied
                micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    activity,
                    OneUiTheme.WithAlpha(OneUiTheme.FunctionalAmber, 48),
                    99f,
                    OneUiTheme.FunctionalAmber,
                    1.1f);
                micToggleText.SetTextColor(OneUiTheme.FunctionalAmber);
                micToggleBtn.Alpha = 0.92f;
                break;
            case 1: // Idle + enabled + permission granted
                micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    activity,
                    OneUiTheme.WithAlpha(OneUiTheme.Primary, 64),
                    99f,
                    OneUiTheme.PrimaryHigh,
                    1.1f);
                micToggleText.SetTextColor(OneUiTheme.TextPrimary);
                micToggleBtn.Alpha = 1f;
                break;
            case 5: // Recording + voice narration off
                micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    activity,
                    OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 140),
                    99f,
                    OneUiTheme.BorderSubtle,
                    1f);
                micToggleText.SetTextColor(OneUiTheme.TextMuted);
                micToggleBtn.Alpha = 0.45f;
                break;
            default: // Idle + voice narration off
                micToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    activity,
                    OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 170),
                    99f,
                    OneUiTheme.BorderSubtle,
                    1f);
                micToggleText.SetTextColor(OneUiTheme.TextMuted);
                micToggleBtn.Alpha = 0.65f;
                break;
        }
    }

    void StartTimerTick() {
        if (isTimerRunning || !IsActivityAlive) {
            return;
        }
        isTimerRunning = true;
        uiHandler.PostDelayed(OnTimerTick, TimerTickMs);
    }

    void StopTimerTick() {
        isTimerRunning = false;
        uiHandler.RemoveCallbacks(OnTimerTick);
    }

    void OnTimerTick() {
        if (!isTimerRunning || !IsActivityAlive || !isEnabled || !isActivityResumed) {
            isTimerRunning = false;
            return;
        }
        if (!DiagnosticFlightRecorderService.IsRecording) {
            isTimerRunning = false;
            RefreshPillVisuals();
            return;
        }
        pulseBright = !pulseBright;
        FlightRecorderLiveStatus live = DiagnosticFlightRecorderService.GetLiveStatus();
        int totalSec = Math.Max(0, (int)Math.Floor(live.ElapsedSeconds));
        timerText.Text = $"{totalSec / 60:00}:{totalSec % 60:00}";
        statusDot.Alpha = pulseBright ? 1f : 0.32f;
        bookmarkBadgeText.Text = live.BookmarkCount > 0 ? $"#{live.BookmarkCount}" : "#";
        RefreshVoiceToggleVisuals();
        uiHandler.PostDelayed(OnTimerTick, TimerTickMs);
    }

    void OnOneUiDialogShown(Dialog dialog) {
        if (!IsActivityAlive || !isEnabled || !isActivityResumed || dialog == null || isOpeningNamingDialog) {
            return;
        }
        if (ReferenceEquals(dialog, suppressedNamingDialog)) {
            return;
        }
        uiHandler.Post(() => {
            if (!IsActivityAlive || !isEnabled || !isActivityResumed || !dialog.IsShowing || isOpeningNamingDialog) {
                return;
            }
            if (ReferenceEquals(dialog, suppressedNamingDialog)) {
                return;
            }
            TryPromoteToDialogSubPanel(dialog);
        });
    }

    void OnOneUiDialogDismissed(Dialog dialog) {
        if (isDisposed) {
            return;
        }
        bool wasSuppressedNaming = ReferenceEquals(dialog, suppressedNamingDialog);
        if (wasSuppressedNaming) {
            suppressedNamingDialog = null;
        }
        bool wasAttached = ReferenceEquals(attachedDialog, dialog);
        if (wasAttached && Looper.MainLooper == Looper.MyLooper()) {
            // Detach synchronously before Android tears down the dialog's parent window token (zero WindowLeaked)
            DetachSubPanelOnly();
        }
        if (wasAttached || wasSuppressedNaming) {
            uiHandler.Post(() => {
                if (!IsActivityAlive) {
                    return;
                }
                if (ReferenceEquals(attachedDialog, dialog)) {
                    DetachSubPanelOnly();
                }
                if (isEnabled && isActivityResumed) {
                    AttachToBestHost();
                }
            });
        }
    }

    void AttachToBestHost() {
        if (isDisposed || !isEnabled || pillContainer == null) {
            return;
        }
        Dialog topDlg = OneUiModalDialog.GetTopActiveDialog();
        if (topDlg != null && !ReferenceEquals(topDlg, suppressedNamingDialog) && TryPromoteToDialogSubPanel(topDlg)) {
            return;
        }
        AttachToRootHost();
    }

    void AttachToRootHost() {
        if (isDisposed || pillContainer == null || activity.IsFinishing || activity.IsDestroyed) {
            return;
        }
        if (!isAttachedToWindowManager && attachedDialog == null && ReferenceEquals(pillContainer.Parent, rootHost)) {
            pillContainer.Visibility = ViewStates.Visible;
            pillContainer.BringToFront();
            ApplyClampedPosition(animateSnap: false);
            return;
        }
        EnsureDetachedForReattach();
        try {
            FrameLayout.LayoutParams lp = new(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                Gravity = GravityFlags.Top | GravityFlags.Start
            };
            rootHost.AddView(pillContainer, lp);
            pillContainer.Visibility = ViewStates.Visible;
            pillContainer.BringToFront();
            pillContainer.Post(() => {
                if (!IsActivityAlive) {
                    return;
                }
                if (isEnabled) {
                    ApplyClampedPosition(animateSnap: false);
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn("RECORDER", $"AttachToRootHost failed cleanly: {ex.Message}");
        }
    }

    bool TryPromoteToDialogSubPanel(Dialog dialog) {
        if (isDisposed || activity.IsFinishing || activity.IsDestroyed || dialog == null || !dialog.IsShowing) {
            return false;
        }
        if (isAttachedToWindowManager && ReferenceEquals(attachedDialog, dialog) && pillContainer.IsAttachedToWindow) {
            return true;
        }
        View decor = dialog.Window?.DecorView;
        IBinder token = decor?.WindowToken;
        if (decor == null || !decor.IsAttachedToWindow || token == null) {
            return false;
        }
        IWindowManager wm = activity.WindowManager;
        if (wm == null) {
            return false;
        }

        EnsureDetachedForReattach();
        EnsurePositionInitialized();
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        currentX = Math.Clamp(currentX, minX, maxX);
        currentY = Math.Clamp(currentY, minY, maxY);

        WindowManagerLayoutParams lp = new(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent,
            WindowManagerTypes.ApplicationSubPanel,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen | WindowManagerFlags.HardwareAccelerated,
            Format.Translucent) {
            Gravity = GravityFlags.Top | GravityFlags.Start,
            Token = token,
            X = (int)Math.Round(currentX),
            Y = (int)Math.Round(currentY)
        };

        try {
            pillContainer.TranslationX = 0f;
            pillContainer.TranslationY = 0f;
            pillContainer.Visibility = ViewStates.Visible;
            wm.AddView(pillContainer, lp);
            isAttachedToWindowManager = true;
            attachedDialog = dialog;
            subPanelParams = lp;
            return true;
        } catch (Exception ex) {
            // KILL W64-WIN-03: Never crash on BadTokenException; fall back cleanly to MainActivity rootFrameHost
            AppLogger.Warn("RECORDER", $"SubPanel attach fallback to rootHost: {ex.Message}");
            isAttachedToWindowManager = false;
            attachedDialog = null;
            subPanelParams = null;
            EnsureDetachedForReattach();
            AttachToRootHost();
            return false;
        }
    }

    void EnsureDetachedForReattach() {
        pillContainer?.Animate()?.Cancel();
        DetachFromCurrentHost();
        if (pillContainer != null && pillContainer.Parent != null) {
            // Defensive safety net: if Android left a stale ViewRootImpl/parent on a dying dialog window,
            // rebuild a fresh detached pill so ViewGroup.AddView / WindowManager.AddView can NEVER throw IllegalStateException.
            AppLogger.Warn("RECORDER", $"Pill retained parent ({pillContainer.Parent.GetType().Name}) after detach; rebuilding clean pill.");
            float savedTx = pillContainer.TranslationX;
            float savedTy = pillContainer.TranslationY;
            try {
                pillContainer.Animate()?.Cancel();
                pillContainer.SetOnTouchListener(null);
                recStopBtn?.SetOnTouchListener(null);
                micToggleBtn?.SetOnTouchListener(null);
                bookmarkBtn?.SetOnTouchListener(null);
            } catch {
                // Best-effort cleanup on stale pill
            }
            BuildPillView();
            if (pillContainer != null) {
                pillContainer.TranslationX = savedTx;
                pillContainer.TranslationY = savedTy;
            }
        }
    }

    void DetachFromCurrentHost() {
        DetachSubPanelOnly();
        RemoveFromViewParentIfAny();
    }

    void DetachSubPanelOnly() {
        // WindowManager-attached root views have android.view.ViewRootImpl as Parent (non-null, non-ViewGroup).
        bool hasNonViewGroupParent = pillContainer?.Parent != null && pillContainer.Parent is not ViewGroup;
        if (!isAttachedToWindowManager && attachedDialog == null && subPanelParams == null && !hasNonViewGroupParent) {
            return;
        }
        isAttachedToWindowManager = false;
        attachedDialog = null;
        subPanelParams = null;
        if (pillContainer != null) {
            try {
                // RemoveViewImmediate synchronously clears ViewRootImpl parent before returning (unlike async RemoveView)
                activity.WindowManager?.RemoveViewImmediate(pillContainer);
            } catch {
                // Window already torn down or not registered in WindowManager
            }
        }
    }

    void RemoveFromViewParentIfAny() {
        if (pillContainer?.Parent is ViewGroup vg) {
            try {
                vg.RemoveView(pillContainer);
            } catch {
                // Best-effort detach
            }
        }
    }

    void EnsurePositionInitialized() {
        if (positionInitialized) {
            return;
        }
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        float xFrac = store.FloatingRecorderPosXFrac;
        float yFrac = store.FloatingRecorderPosYFrac;
        currentX = minX + Math.Clamp(xFrac, 0f, 1f) * Math.Max(0f, maxX - minX);
        currentY = minY + Math.Clamp(yFrac, 0f, 1f) * Math.Max(0f, maxY - minY);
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

    void ApplyClampedPosition(bool animateSnap) {
        if (pillContainer == null) {
            return;
        }
        EnsurePositionInitialized();
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        currentX = Math.Clamp(currentX, minX, maxX);
        currentY = Math.Clamp(currentY, minY, maxY);
        if (animateSnap && !isAttachedToWindowManager && attachedDialog == null) {
            pillContainer.Animate()
                .TranslationX(currentX)
                .TranslationY(currentY)
                .SetDuration(190)
                .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
                .Start();
        } else {
            ApplyPositionImmediate();
        }
    }

    void ApplyPositionImmediate() {
        if (pillContainer == null) {
            return;
        }
        if (isAttachedToWindowManager && attachedDialog != null && subPanelParams != null && pillContainer.IsAttachedToWindow) {
            subPanelParams.X = (int)Math.Round(currentX);
            subPanelParams.Y = (int)Math.Round(currentY);
            try {
                activity.WindowManager?.UpdateViewLayout(pillContainer, subPanelParams);
            } catch {
                // Ignore transient layout update errors while dialog is closing
            }
        } else {
            pillContainer.TranslationX = currentX;
            pillContainer.TranslationY = currentY;
        }
    }

    void SnapToNearestEdgeAndPersist() {
        (float minX, float maxX, float minY, float maxY) = GetSafeBounds();
        float midX = (minX + maxX) * 0.5f;
        currentX = currentX <= midX ? minX : maxX;
        currentY = Math.Clamp(currentY, minY, maxY);

        float spanX = Math.Max(1f, maxX - minX);
        float spanY = Math.Max(1f, maxY - minY);
        store.FloatingRecorderPosXFrac = Math.Clamp((currentX - minX) / spanX, 0f, 1f);
        store.FloatingRecorderPosYFrac = Math.Clamp((currentY - minY) / spanY, 0.06f, 0.88f);
        ApplyClampedPosition(animateSnap: true);
    }

    void ShowPostStopNamingModal(FlightRecordingManifest manifest) {
        if (isDisposed || manifest == null || activity.IsFinishing || activity.IsDestroyed) {
            return;
        }
        // Drop pill cleanly behind the naming modal while the user types bug title & notes
        if (isEnabled && isAttachedToWindowManager) {
            AttachToRootHost();
        }

        LinearLayout body = new(activity) { Orientation = Orientation.Vertical };
        body.SetPadding(0, Dp(2), 0, Dp(4));

        string audioTag = !string.IsNullOrEmpty(manifest.AudioOutputFile)
            ? $"{manifest.AudioSampleRate / 1000.0:0.#}kHz {(manifest.FlacCompressed ? "FLAC" : "WAV")}"
            : S["FlightRecAudioNone"];
        string summaryLine = string.Format(
            CultureInfo.InvariantCulture,
            S["FlightRecNameSummaryFmt"],
            manifest.DurationSeconds,
            audioTag,
            Math.Max(1L, manifest.TotalBytes / 1024L),
            manifest.JankCount,
            manifest.GlitchWindows,
            manifest.ErrorCount);
        TextView summaryTv = new(activity) {
            Text = summaryLine,
            TextSize = 11.5f
        };
        summaryTv.SetTextColor(OneUiTheme.PrimaryHigh);
        summaryTv.Typeface = OneUiTheme.GetAppleFontBold(activity);
        summaryTv.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
        summaryTv.Background = OneUiTheme.CreateRoundedDrawable(
            activity,
            OneUiTheme.WithAlpha(OneUiTheme.Primary, 36),
            12f,
            OneUiTheme.WithAlpha(OneUiTheme.Primary, 115),
            1f);
        body.AddView(summaryTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        if (manifest.StoppedByCap && !string.IsNullOrEmpty(manifest.CapReason)) {
            TextView capTv = new(activity) {
                Text = string.Format(S["FlightRecAutoStopCapFmt"], manifest.CapReason),
                TextSize = 11.2f
            };
            capTv.SetTextColor(OneUiTheme.FunctionalAmber);
            capTv.SetPadding(0, 0, 0, Dp(8));
            body.AddView(capTv);
        }

        TextView nameLbl = new(activity) {
            Text = S["FlightRecNameInputLabel"],
            TextSize = 12f
        };
        nameLbl.SetTextColor(OneUiTheme.TextSub);
        nameLbl.SetPadding(0, Dp(2), 0, Dp(4));
        body.AddView(nameLbl);

        EditText nameInput = new(activity) {
            Text = "",
            Hint = S["FlightRecNameInputHint"],
            TextSize = 13.5f,
            InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences
        };
        nameInput.SetSingleLine(true);
        nameInput.SetTextColor(OneUiTheme.TextPrimary);
        nameInput.SetHintTextColor(OneUiTheme.TextMuted);
        nameInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        nameInput.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        body.AddView(nameInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        TextView notesLbl = new(activity) {
            Text = S["FlightRecNotesInputLabel"],
            TextSize = 12f
        };
        notesLbl.SetTextColor(OneUiTheme.TextSub);
        notesLbl.SetPadding(0, Dp(2), 0, Dp(4));
        body.AddView(notesLbl);

        EditText notesInput = new(activity) {
            Text = "",
            Hint = S["FlightRecNotesInputHint"],
            TextSize = 12.5f,
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences
        };
        notesInput.SetMinLines(2);
        notesInput.SetMaxLines(4);
        notesInput.SetTextColor(OneUiTheme.TextPrimary);
        notesInput.SetHintTextColor(OneUiTheme.TextMuted);
        notesInput.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        notesInput.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        body.AddView(notesInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        Dialog dlg;
        isOpeningNamingDialog = true;
        try {
            dlg = OneUiModalDialog.Show(
                activity,
                S["FlightRecNameModalTitle"],
                customContent: body,
                icon: OneUiIconType.Logs,
                iconBadgeColor: OneUiTheme.FunctionalRed,
                positiveText: S["FlightRecSaveBtn"],
                onPositive: () => {
                    string rawTitle = nameInput.Text?.Trim() ?? "";
                    string rawNotes = notesInput.Text?.Trim() ?? "";
                    string finalTitle = string.IsNullOrWhiteSpace(rawTitle) ? manifest.Name : rawTitle;
                    _ = Task.Run(() => {
                        (bool ok, FlightRecordingManifest updated, _) =
                            DiagnosticFlightRecorderService.RenameRecording(manifest.Id, finalTitle, rawNotes);
                        uiHandler.Post(() => {
                            if (!IsActivityAlive) {
                                return;
                            }
                            onRecordingsChanged?.Invoke();
                            Toast.MakeText(
                                activity,
                                string.Format(S["FlightRecSavedToastFmt"], ok && updated != null ? updated.Name : finalTitle),
                                ToastLength.Short).Show();
                        });
                    });
                },
                negativeText: S["FlightRecDiscardBtn"],
                onNegative: () => {
                    // Rule #15: Mandatory 2-step confirmation before destructive discard
                    confirmDestructiveAction?.Invoke(
                        S["FlightRecDiscardConfirmTitle"],
                        S["FlightRecDiscardConfirmMsg"],
                        () => {
                            _ = Task.Run(() => {
                                DiagnosticFlightRecorderService.DeleteRecording(manifest.Id);
                                uiHandler.Post(() => {
                                    if (!IsActivityAlive) {
                                        return;
                                    }
                                    onRecordingsChanged?.Invoke();
                                    Toast.MakeText(activity, S["FlightRecDiscardedToast"], ToastLength.Short).Show();
                                });
                            });
                        },
                        S["FlightRecDiscardBtn"]);
                },
                cancelable: false);
            suppressedNamingDialog = dlg;
        } finally {
            isOpeningNamingDialog = false;
        }
    }

    public void Dispose() {
        if (isDisposed) {
            return;
        }
        isDisposed = true;
        StopTimerTick();
        uiHandler?.RemoveCallbacksAndMessages(null);
        OneUiModalDialog.DialogShown -= OnOneUiDialogShown;
        OneUiModalDialog.DialogDismissed -= OnOneUiDialogDismissed;
        DiagnosticFlightRecorderService.StateChanged -= OnRecorderStateChanged;
        DiagnosticFlightRecorderService.RecordingAutoStopped -= OnRecordingAutoStopped;
        try {
            pillContainer?.SetOnTouchListener(null);
            recStopBtn?.SetOnTouchListener(null);
            micToggleBtn?.SetOnTouchListener(null);
            bookmarkBtn?.SetOnTouchListener(null);
        } catch {
            // Best-effort touch listener cleanup
        }
        DetachFromCurrentHost();
    }
}
