using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>
/// Zero-permission One UI 9 floating draggable diagnostic flight-recorder pill controller.
/// Coordinates <see cref="FloatingRecorderPillViewBuilder"/> (pill hierarchy, gestures, edge snap)
/// and <see cref="FloatingRecorderHostAttachment"/> (root host vs <c>ApplicationSubPanel</c> promotion
/// and post-stop naming modal) alongside timer tick, recorder callbacks, and tap routing.
/// </summary>
public sealed class FloatingRecorderController : IDisposable {
    const int TimerTickMs = 1000;

    readonly Activity activity;
    readonly AppSettingsStore store;
    readonly Handler uiHandler;
    readonly Func<FlightRecorderStartOptions> buildStartOptions;
    readonly Action onRecordingsChanged;
    readonly Func<bool> ensureVoiceMicPermission;
    readonly FloatingRecorderPillViewBuilder pillBuilder;
    readonly FloatingRecorderHostAttachment hostAttachment;
    readonly Java.Lang.Runnable timerRunnable;

    bool isEnabled;
    bool isActivityResumed = true;
    bool isDisposed;
    bool isTimerRunning;
    bool pulseBright = true;
    bool isStopping;

    bool IsActivityAlive => !isDisposed && activity != null && !activity.IsFinishing && !activity.IsDestroyed;

    public bool IsEnabled => isEnabled;

    public FloatingRecorderController(
        Activity activity,
        FrameLayout rootHost,
        AppSettingsStore store,
        Handler uiHandler,
        Func<FlightRecorderStartOptions> buildStartOptions,
        Action<string, string, Action, string> confirmDestructiveAction,
        Action onRecordingsChanged,
        Func<bool> ensureVoiceMicPermission = null) {
        this.activity = activity ?? throw new ArgumentNullException(nameof(activity));
        if (rootHost == null) {
            throw new ArgumentNullException(nameof(rootHost));
        }
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.uiHandler = Looper.MainLooper != null ? new Handler(Looper.MainLooper) : uiHandler;
        this.buildStartOptions = buildStartOptions;
        this.onRecordingsChanged = onRecordingsChanged;
        this.ensureVoiceMicPermission = ensureVoiceMicPermission;
        timerRunnable = new Java.Lang.Runnable(OnTimerTick);

        FloatingRecorderHostAttachment attachment = null;
        pillBuilder = new FloatingRecorderPillViewBuilder(
            this.activity,
            rootHost,
            this.store,
            () => isDisposed,
            () => IsActivityAlive,
            () => isEnabled,
            () => isStopping,
            () => pulseBright,
            () => attachment?.IsWindowManagerHosted ?? false,
            (x, y) => attachment?.TryUpdateSubPanelLayout(x, y) ?? false,
            OnPillTap);
        attachment = new FloatingRecorderHostAttachment(
            this.activity,
            rootHost,
            this.uiHandler,
            pillBuilder,
            confirmDestructiveAction,
            this.onRecordingsChanged,
            () => isDisposed,
            () => isEnabled,
            () => isActivityResumed,
            () => IsActivityAlive);
        hostAttachment = attachment;

        pillBuilder.BuildPillView();

        OneUiModalDialog.DialogShown += hostAttachment.OnOneUiDialogShown;
        OneUiModalDialog.DialogDismissed += hostAttachment.OnOneUiDialogDismissed;
        DiagnosticFlightRecorderService.StateChanged += OnRecorderStateChanged;
        DiagnosticFlightRecorderService.RecordingAutoStopped += OnRecordingAutoStopped;
    }

    static AndroidStrings S => AndroidStrings.Active;

    public void UpdateInsets(int leftPx, int topPx, int rightPx, int bottomPx) {
        pillBuilder.UpdateInsets(leftPx, topPx, rightPx, bottomPx);
    }

    public void SetEnabled(bool enabled) {
        if (isDisposed) {
            return;
        }
        if (isEnabled == enabled) {
            if (enabled) {
                pillBuilder.RefreshPillVisuals();
            }
            return;
        }
        isEnabled = enabled;
        if (enabled) {
            hostAttachment.AttachToBestHost();
            pillBuilder.RefreshPillVisuals();
            if (DiagnosticFlightRecorderService.IsRecording) {
                StartTimerTick();
            }
        } else {
            StopTimerTick();
            hostAttachment.DetachFromCurrentHost();
        }
    }

    public void OnActivityResumed() {
        isActivityResumed = true;
        if (isEnabled && !isDisposed) {
            hostAttachment.AttachToBestHost();
            pillBuilder.RefreshPillVisuals();
            if (DiagnosticFlightRecorderService.IsRecording) {
                StartTimerTick();
            }
        }
    }

    public void OnActivityPaused() {
        isActivityResumed = false;
        StopTimerTick();
        // Always detach sub-panel before Activity pauses so no window token leaks
        if (hostAttachment.HasSubPanelState) {
            hostAttachment.DetachSubPanelOnly();
        }
    }

    /// <summary>Returns true if the touch event lands on the floating recorder pill so touch telemetry excludes self-taps.</summary>
    public bool IsEventInsideOverlay(MotionEvent ev) => pillBuilder.IsEventInsideOverlay(ev);

    /// <summary>Returns true if the given view is part of the floating recorder pill hierarchy.</summary>
    public bool IsOverlayView(View v) => pillBuilder.IsOverlayView(v);

    public void RefreshVoiceToggleVisuals() => pillBuilder.RefreshVoiceToggleVisuals();

    public void DetachSync() => hostAttachment.DetachFromCurrentHost();

    void OnPillTap(FloatingRecorderPillViewBuilder.TapTarget target, View v) {
        if (isDisposed || isStopping) {
            return;
        }
        try {
            v?.PerformHapticFeedback(FeedbackConstants.ClockTick);
        } catch {
            // Best-effort haptic
        }

        FlightRecorderState state = DiagnosticFlightRecorderService.State;
        if (target == FloatingRecorderPillViewBuilder.TapTarget.MicToggle) {
            if (state == FlightRecorderState.Idle) {
                bool next = !store.FloatingRecorderIncludeVoiceNarration;
                store.FloatingRecorderIncludeVoiceNarration = next;
                pillBuilder.RefreshVoiceToggleVisuals();
                onRecordingsChanged?.Invoke();
                if (next) {
                    ensureVoiceMicPermission?.Invoke();
                }
            }
            return;
        }
        if (target == FloatingRecorderPillViewBuilder.TapTarget.Bookmark && state == FlightRecorderState.Recording) {
            int count = DiagnosticFlightRecorderService.AddBookmark();
            if (count > 0) {
                pillBuilder.SetBookmarkCount(count);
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
                pillBuilder.RefreshPillVisuals();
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
        pillBuilder.RefreshPillVisuals();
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
                pillBuilder.RefreshPillVisuals();
                if (manifest != null) {
                    onRecordingsChanged?.Invoke();
                    hostAttachment.ShowPostStopNamingModal(manifest);
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn("RECORDER", $"StopAndPromptNamingAsync: {ex.Message}");
            uiHandler.Post(() => {
                isStopping = false;
                if (!IsActivityAlive) {
                    return;
                }
                pillBuilder.RefreshPillVisuals();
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
            pillBuilder.RefreshPillVisuals();
            onRecordingsChanged?.Invoke();
            hostAttachment.ShowPostStopNamingModal(manifest);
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
            pillBuilder.RefreshPillVisuals();
            if (state == FlightRecorderState.Recording && isEnabled && isActivityResumed) {
                StartTimerTick();
            } else if (state != FlightRecorderState.Recording) {
                StopTimerTick();
            }
        });
    }

    void StartTimerTick() {
        if (isTimerRunning || !IsActivityAlive) {
            return;
        }
        isTimerRunning = true;
        uiHandler.PostDelayed(timerRunnable, TimerTickMs);
    }

    void StopTimerTick() {
        isTimerRunning = false;
        uiHandler?.RemoveCallbacks(timerRunnable);
    }

    void OnTimerTick() {
        if (!isTimerRunning || !IsActivityAlive || !isEnabled || !isActivityResumed) {
            isTimerRunning = false;
            return;
        }
        if (!DiagnosticFlightRecorderService.IsRecording) {
            isTimerRunning = false;
            pillBuilder.RefreshPillVisuals();
            return;
        }
        pulseBright = !pulseBright;
        FlightRecorderLiveStatus live = DiagnosticFlightRecorderService.GetLiveStatus();
        pillBuilder.UpdateTimerTickVisuals(live, pulseBright);
        uiHandler.PostDelayed(timerRunnable, TimerTickMs);
    }

    public void Dispose() {
        if (isDisposed) {
            return;
        }
        isDisposed = true;
        StopTimerTick();
        uiHandler?.RemoveCallbacksAndMessages(null);
        OneUiModalDialog.DialogShown -= hostAttachment.OnOneUiDialogShown;
        OneUiModalDialog.DialogDismissed -= hostAttachment.OnOneUiDialogDismissed;
        DiagnosticFlightRecorderService.StateChanged -= OnRecorderStateChanged;
        DiagnosticFlightRecorderService.RecordingAutoStopped -= OnRecordingAutoStopped;
        pillBuilder.ClearTouchListeners();
        hostAttachment.DetachFromCurrentHost();
    }
}
