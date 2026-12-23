using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Music;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages safe flight-recorder touch/key event diagnostics, UI screen description,
/// view hit-testing, and system media volume broadcast/observer registration.
/// </summary>
public sealed class MainTouchAndSystemController {
    readonly MainUiContext ui;
    readonly int[] touchHitLocBuf = new int[2];
    float lastRecordedTouchDownX;
    float lastRecordedTouchDownY;
    SystemVolumeBroadcastReceiver systemVolumeReceiver;
    SystemVolumeContentObserver systemVolumeObserver;

    /// <summary>Initializes a new <see cref="MainTouchAndSystemController"/> bound to <paramref name="ui"/>.</summary>
    public MainTouchAndSystemController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;

    public void OnDispatchTouchEvent(MotionEvent ev) {
        if (ev != null && DiagnosticFlightRecorderService.IsRecording) {
            MotionEventActions act = ev.ActionMasked;
            if ((act == MotionEventActions.Down || act == MotionEventActions.Up) &&
                !(ui.ShellState.floatingRecorderOverlay?.IsEventInsideOverlay(ev) ?? false)) {
                RecordSafeUiTouchEvent(ev, act);
            }
        }
    }

    public bool TryHandleKeyEvent(KeyEvent e) {
        if (e == null) {
            return false;
        }
        MainActivity host = Host;
        if (e.KeyCode == Keycode.VolumeUp || e.KeyCode == Keycode.VolumeDown || e.KeyCode == Keycode.VolumeMute) {
            ui.RunOnUiThreadSafe(() => ui.Controllers.Get<MusicVolumeAndSubtitleController>()?.SyncUiFromSystemMediaVolume(updateEngine: true));
        }
        if (e.Action == KeyEventActions.Down && DiagnosticFlightRecorderService.IsRecording) {
            if (e.KeyCode is Keycode.VolumeUp or Keycode.VolumeDown or Keycode.VolumeMute or Keycode.Back
                or Keycode.MediaPlayPause or Keycode.MediaNext or Keycode.MediaPrevious or Keycode.Enter or Keycode.Search) {
                DiagnosticFlightRecorderService.RecordEvent(
                    "key",
                    "UI",
                    $"Key={e.KeyCode} screen={DescribeCurrentUiScreen()} handled=false");
            }
        }
        return false;
    }

    public string DescribeCurrentUiScreen() {
        MainActivity host = Host;
        if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
            string sub = ui.Music.NowPlayingSheet.ActiveNowPlayingSubView switch {
                1 => "Lyrics",
                2 => "Stage3D",
                _ => "Cover"
            };
            return $"NowPlaying/{sub}";
        }
        return ui.ShellState.activeTab switch {
            0 => $"Library(sub={ui.MusicRefs.libraryCategory},qLen={ui.MusicRefs.librarySearchQuery?.Length ?? 0})",
            1 => "Sound",
            2 => "Export",
            _ => $"Tab{ui.ShellState.activeTab}"
        };
    }

    public static bool IsPasswordEditText(View v) {
        if (v is not EditText et) {
            return false;
        }
        Android.Text.InputTypes inputClass = et.InputType & Android.Text.InputTypes.MaskClass;
        Android.Text.InputTypes variation = et.InputType & Android.Text.InputTypes.MaskVariation;
        bool isTextPwd = inputClass == Android.Text.InputTypes.ClassText && (
            variation == Android.Text.InputTypes.TextVariationPassword ||
            variation == Android.Text.InputTypes.TextVariationVisiblePassword ||
            variation == Android.Text.InputTypes.TextVariationWebPassword);
        bool isNumPwd = inputClass == Android.Text.InputTypes.ClassNumber &&
            variation == Android.Text.InputTypes.NumberVariationPassword;
        return isTextPwd || isNumPwd || et.TransformationMethod is Android.Text.Method.PasswordTransformationMethod;
    }

    public View FindDeepestHitView(View root, float rawX, float rawY, int depth) {
        if (root == null || root.Visibility != ViewStates.Visible || depth > 24) {
            return null;
        }
        if (ui.ShellState.floatingRecorderOverlay != null && ui.ShellState.floatingRecorderOverlay.IsOverlayView(root)) {
            return null;
        }
        root.GetLocationOnScreen(touchHitLocBuf);
        int left = touchHitLocBuf[0];
        int top = touchHitLocBuf[1];
        if (rawX < left || rawX > left + root.Width || rawY < top || rawY > top + root.Height) {
            return null;
        }
        if (root is ViewGroup vg) {
            for (int i = vg.ChildCount - 1; i >= 0; i--) {
                View hit = FindDeepestHitView(vg.GetChildAt(i), rawX, rawY, depth + 1);
                if (hit != null) {
                    return hit;
                }
            }
        }
        return root;
    }

    public void RecordSafeUiTouchEvent(MotionEvent ev, MotionEventActions act) {
        try {
            if (act == MotionEventActions.Down) {
                lastRecordedTouchDownX = ev.RawX;
                lastRecordedTouchDownY = ev.RawY;
                View hit = FindDeepestHitView(ui.ShellState.rootFrameHost, ev.RawX, ev.RawY, 0);
                string viewType = hit?.GetType().Name ?? "Root";
                string label;
                if (IsPasswordEditText(hit)) {
                    label = "[REDACTED_PASSWORD_INPUT]";
                } else {
                    string rawLabel = hit?.ContentDescription;
                    if (string.IsNullOrWhiteSpace(rawLabel) && hit is TextView tv && !IsPasswordEditText(tv)) {
                        rawLabel = tv.Text;
                    }
                    rawLabel = DiagnosticRecorderSecurity.SanitizeText(rawLabel ?? "").Replace('\n', ' ').Trim();
                    label = rawLabel.Length > 64 ? rawLabel[..64] : rawLabel;
                }
                DiagnosticFlightRecorderService.RecordEvent(
                    "touch",
                    "UI",
                    $"DOWN ({ev.RawX:0},{ev.RawY:0}) target={viewType} label='{label}' screen={DescribeCurrentUiScreen()}");
            } else if (act == MotionEventActions.Up) {
                float dx = ev.RawX - lastRecordedTouchDownX;
                float dy = ev.RawY - lastRecordedTouchDownY;
                if ((dx * dx + dy * dy) >= 576f) {
                    DiagnosticFlightRecorderService.RecordEvent(
                        "gesture",
                        "UI",
                        $"DRAG_END dx={dx:0} dy={dy:0} screen={DescribeCurrentUiScreen()}");
                }
            }
        } catch {
            // Never disrupt touch dispatch
        }
    }

    public void RegisterSystemVolumeListeners() {
        MainActivity host = Host;
        try {
            if (systemVolumeReceiver == null) {
                SystemVolumeBroadcastReceiver receiver = new(() =>
                    ui.RunOnUiThreadSafe(() => ui.Controllers.Get<MusicVolumeAndSubtitleController>()?.SyncUiFromSystemMediaVolume(updateEngine: true)));
                try {
                    using IntentFilter filter = new("android.media.VOLUME_CHANGED_ACTION");
                    if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
                        host.RegisterReceiver(receiver, filter, ReceiverFlags.Exported);
                    } else {
                        host.RegisterReceiver(receiver, filter);
                    }
                    systemVolumeReceiver = receiver;
                } catch {
                    receiver.Disable();
                    try { receiver.Dispose(); } catch { }
                    throw;
                }
            }
        } catch (Exception ex) {
            AppLogger.Warn($"RegisterSystemVolumeReceiver: {ex.Message}");
        }
        try {
            if (systemVolumeObserver == null && host.ContentResolver != null) {
                SystemVolumeContentObserver observer = new(ui.ShellState.uiHandler ?? new Handler(Looper.MainLooper), () =>
                    ui.RunOnUiThreadSafe(() => ui.Controllers.Get<MusicVolumeAndSubtitleController>()?.SyncUiFromSystemMediaVolume(updateEngine: true)));
                try {
                    host.ContentResolver.RegisterContentObserver(Android.Provider.Settings.System.ContentUri!, true, observer);
                    systemVolumeObserver = observer;
                } catch {
                    observer.Disable();
                    try { observer.Dispose(); } catch { }
                    throw;
                }
            }
        } catch (Exception ex) {
            AppLogger.Warn($"RegisterSystemVolumeObserver: {ex.Message}");
        }
    }

    public void UnregisterSystemVolumeListeners() {
        if (systemVolumeReceiver != null) {
            SystemVolumeBroadcastReceiver receiver = systemVolumeReceiver;
            systemVolumeReceiver = null;
            receiver.Disable();
            try { Host.UnregisterReceiver(receiver); } catch { }
        }
        if (systemVolumeObserver != null) {
            SystemVolumeContentObserver observer = systemVolumeObserver;
            systemVolumeObserver = null;
            observer.Disable();
            try { Host.ContentResolver?.UnregisterContentObserver(observer); } catch { }
        }
    }

    public sealed class SystemVolumeBroadcastReceiver : BroadcastReceiver {
        Action onVolumeChanged;

        public SystemVolumeBroadcastReceiver(Action onVolumeChanged) => this.onVolumeChanged = onVolumeChanged;
        public SystemVolumeBroadcastReceiver(IntPtr javaReference, Android.Runtime.JniHandleOwnership transfer) : base(javaReference, transfer) { }

        public void Disable() => Interlocked.Exchange(ref onVolumeChanged, null);

        public override void OnReceive(Context context, Intent intent) {
            Action cb = Volatile.Read(ref onVolumeChanged);
            if (cb == null || intent == null) {
                return;
            }
            int streamType = intent.GetIntExtra("android.media.EXTRA_VOLUME_STREAM_TYPE", -1);
            if (streamType == -1 || streamType == (int)Android.Media.Stream.Music) {
                cb();
            }
        }
    }

    public sealed class SystemVolumeContentObserver : Android.Database.ContentObserver {
        Action onVolumeChanged;

        public SystemVolumeContentObserver(Handler handler, Action onVolumeChanged) : base(handler) => this.onVolumeChanged = onVolumeChanged;
        public SystemVolumeContentObserver(IntPtr javaReference, Android.Runtime.JniHandleOwnership transfer) : base(javaReference, transfer) { }

        public void Disable() => Interlocked.Exchange(ref onVolumeChanged, null);

        public override void OnChange(bool selfChange) {
            base.OnChange(selfChange);
            Volatile.Read(ref onVolumeChanged)?.Invoke();
        }
    }
}
