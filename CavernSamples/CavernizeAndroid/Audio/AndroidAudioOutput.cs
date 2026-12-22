using System.Diagnostics;

using Android.Content;
using Android.Media;
using Android.OS;

using Cavern.ProAudio;
using Cavern.Utilities;

using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using AudioEncoding = Android.Media.Encoding;

namespace CavernizeAndroid.Audio;

/// <summary>Lifecycle states for the single-coordinator <see cref="AudioRouteFsm"/>.</summary>
public enum AudioRouteFsmState {
    Idle = 0,
    Debouncing = 1,
    Starting = 2,
    Streaming = 3,
    Draining = 4,
    HalClosing = 5,
    Fallback = 6
}

/// <summary>
/// Single-coordinator finite state machine with monotonic <c>long routeEpoch</c> CAS
/// cancelling stale 300 ms route-debounce timers and guarding idempotent startup/detach transitions.
/// </summary>
public sealed class AudioRouteFsm : IDisposable {
    long routeEpoch;
    int stateInt = (int)AudioRouteFsmState.Idle;
    CancellationTokenSource debounceCts;
    readonly object timerLock = new();

    /// <summary>Monotonically increasing route epoch incremented on every route/USB/config mutation.</summary>
    public long RouteEpoch => Interlocked.Read(ref routeEpoch);

    /// <summary>Current FSM state.</summary>
    public AudioRouteFsmState State => (AudioRouteFsmState)Volatile.Read(ref stateInt);

    /// <summary>Advances <c>routeEpoch</c>, cancels any pending debounce timer, and moves atomically to <paramref name="nextState"/>.</summary>
    public long AdvanceEpoch(AudioRouteFsmState nextState) {
        CancelDebounceTimer();
        long epoch = Interlocked.Increment(ref routeEpoch);
        Interlocked.Exchange(ref stateInt, (int)nextState);
        return epoch;
    }

    /// <summary>Performs a lock-free CAS transition only when <c>routeEpoch</c> matches <paramref name="expectedEpoch"/>.</summary>
    public bool TryTransition(long expectedEpoch, AudioRouteFsmState expectedState, AudioRouteFsmState nextState) {
        if (Interlocked.Read(ref routeEpoch) != expectedEpoch) {
            return false;
        }
        return Interlocked.CompareExchange(ref stateInt, (int)nextState, (int)expectedState) == (int)expectedState &&
               Interlocked.Read(ref routeEpoch) == expectedEpoch;
    }

    /// <summary>Idempotent startup guard preventing concurrent duplicate stream starts on the same epoch.</summary>
    public bool TryBeginStartup(out long epoch) {
        epoch = Interlocked.Read(ref routeEpoch);
        int cur = Volatile.Read(ref stateInt);
        if (cur == (int)AudioRouteFsmState.Starting || cur == (int)AudioRouteFsmState.Streaming) {
            return false;
        }
        return Interlocked.CompareExchange(ref stateInt, (int)AudioRouteFsmState.Starting, cur) == cur;
    }

    /// <summary>Cancels any stale 300 ms debounce timer and schedules <paramref name="onCommit"/> for the new epoch.</summary>
    public long ScheduleDebouncedRoute(int delayMs, Action<long> onCommit) {
        CancellationTokenSource nextCts = new();
        CancellationTokenSource prev;
        lock (timerLock) {
            prev = debounceCts;
            debounceCts = nextCts;
        }
        try {
            prev?.Cancel();
            prev?.Dispose();
        } catch {
            // Ignore
        }

        long epoch = Interlocked.Increment(ref routeEpoch);
        Interlocked.Exchange(ref stateInt, (int)AudioRouteFsmState.Debouncing);
        int clampedDelay = Math.Clamp(delayMs, 0, 2000);
        CancellationToken token = nextCts.Token;
        _ = Task.Run(async () => {
            try {
                if (clampedDelay > 0) {
                    await Task.Delay(clampedDelay, token).ConfigureAwait(false);
                }
                if (!token.IsCancellationRequested && Interlocked.Read(ref routeEpoch) == epoch) {
                    onCommit?.Invoke(epoch);
                }
            } catch (System.OperationCanceledException) {
                // Cancelled by newer route epoch
            }
        });
        return epoch;
    }

    /// <summary>Advances epoch immediately on USB detach so stale route timers and pending opens abort.</summary>
    public long NotifyUsbDetached() => AdvanceEpoch(AudioRouteFsmState.Draining);

    void CancelDebounceTimer() {
        CancellationTokenSource prev;
        lock (timerLock) {
            prev = debounceCts;
            debounceCts = null;
        }
        try {
            prev?.Cancel();
            prev?.Dispose();
        } catch {
            // Ignore
        }
    }

    public void Dispose() {
        CancelDebounceTimer();
    }
}

/// <summary>
/// Unified Slot 1 / Slot 4 zero-GC low-latency real-time audio backend streaming <see cref="RealtimePlayerEngine"/>
/// with a three-tier hardware cascade:
/// <list type="number">
/// <item><b>Path B (<c>libusb-1.0</c> Direct USB UAC2)</b>: Unrooted <c>UsbManager</c> FD full-duplex isochronous driver bypassing Android AudioFlinger (64/128/256f, 24/32-bit, async 16.16/10.14 feedback).</item>
/// <item><b>Path A (<c>AAudio / Oboe</c> Exclusive Full-Duplex)</b>: Native Android NDK <c>LOW_LATENCY</c> + <c>EXCLUSIVE</c> MMAP output-driven callback with live microphone capture.</item>
/// <item><b>Legacy <c>AudioTrack</c></b>: Zero-GC 32-bit Float / PCM16 low-latency fallback for universal compatibility.</item>
/// </list>
/// </summary>
public sealed partial class AndroidAudioOutput : IDisposable {
    const int BalancedFramesPerWrite = 1024;    // 21.3 ms at 48 kHz (4 x 256)
    const int LowLatencyFramesPerWrite = 256;   //  5.3 ms at 48 kHz (1 x 256)
    const int MaxPreallocatedFrames = 1024;
    const int MaxResampledFrames = 8192;

    static readonly int[] StandardHighResRates = [44100, 48000, 88200, 96000, 176400, 192000];

    readonly RealtimePlayerEngine engine;
    readonly object lifecycleLock = new();
    readonly object sinkIoLock = new();
    readonly object diagLock = new();
    readonly AudioRouteFsm routeFsm = new();
    readonly SpscAudioRingHandoff spscRingHandoff = new();

    // Pre-allocated zero-GC audio thread buffers (never reallocated inside AudioLoop)
    readonly float[] floatRenderBuffer = new float[MaxPreallocatedFrames * 2];
    readonly float[] spscPlaybackBuffer = new float[MaxPreallocatedFrames * 2];
    readonly float[] captureInterleavedBuffer = new float[MaxPreallocatedFrames * 2];
    readonly short[] pcm16FallbackBuffer = new short[MaxPreallocatedFrames * 2];
    readonly PolyphaseSincResampler outputResamplerL = new();
    readonly PolyphaseSincResampler outputResamplerR = new();
    readonly float[] outputResampleInL = new float[MaxPreallocatedFrames];
    readonly float[] outputResampleInR = new float[MaxPreallocatedFrames];
    readonly float[] outputResampleOutL = new float[MaxResampledFrames];
    readonly float[] outputResampleOutR = new float[MaxResampledFrames];
    readonly float[] resampledOutputBuffer = new float[MaxResampledFrames * 2];
    readonly float[] legacyCarryBuffer = new float[MaxResampledFrames * 2];
    readonly AudioTimestamp audioTimestamp = new();

    AudioManager audioDeviceCallbackManager;
    AudioDeviceCallback audioDeviceCallback;
    Handler audioCallbackHandler;

    volatile UsbProAudioDeviceManager usbManager;
    ProAudioDuplexConfig proAudioConfig = ProAudioDuplexConfig.Default;

    Thread renderThread;
    volatile bool running;
    volatile bool renderThreadActive;
    int activeRenderThreadId;
    long lifecycleGeneration;
    volatile bool disposed;
    AudioBackendSnapshot backendSnapshot = AudioBackendSnapshot.Default;
    volatile bool lowLatencyMode = true;
    volatile bool usbDacNativeSampleRate = true;
    volatile bool trackRebuildRequested;
    volatile bool nativeFallbackLatched;
    volatile bool nativeRetryRequested;
    volatile bool nativePauseRequested;
    long routeDebounceUntilMs;

    volatile AudioTrack audioTrack;
    AudioDeviceRouteInfo lastRouteInfo;
    AudioDeviceInfo preferredDevice;
    AudioDeviceTransport activeTransport = AudioDeviceTransport.Unknown;
    string preferredDeviceName = string.Empty;
    int preferredOutputDeviceId;
    int preferredInputDeviceId;

    volatile ActiveProAudioBackendKind activeBackend = ActiveProAudioBackendKind.LegacyAudioTrack;
    string lastProAudioStatusNote = string.Empty;
    volatile string resolvedInputSourceName = string.Empty;
    int activeSampleRate;
    int hwSampleRate;
    int dspSampleRate;
    int activeRequestedSampleRate;
    bool activeIsFloat32 = true;
    bool activeIsLowLatency;
    bool allowStoppedPrefill;
    int activeFramesPerWrite = LowLatencyFramesPerWrite;
    int activeLegacyBufferFrames;
    int activeHalBurstFrames = 128;
    int adaptiveWatermarkBoostFrames;
    int lastObservedNativeXRuns;
    long lastDiagPublishMs;
    long idleSinceMs;
    long lastNativeStartTickMs;
    int nativeStallTicks;
    int consecutiveRapidNativeDisconnects;
    volatile bool suppressAAudioDuplexOnce;
    double liveOutputLatencySeconds;
    double cachedNativeHardwareLatencySec;
    double cachedHalPeriodSec;
    long audioTrackFramesWritten;
    int flushReqEpoch;
    int usbDetachEpoch;
    int legacyCarrySamples;
    double outputResampleInputBalance;
    int outputResamplePendingIn;
    int lastResamplerSrcRate;
    int lastResamplerDstRate;
    bool lastHeadphoneVirtualizer;
    bool hasPublishedDiag;
    AudioOutputDiagnostics lastPublishedDiag;
    ProAudioDuplexDiagnostics lastPublishedProAudioDiag;
    AudioDeviceRouteInfo cachedHeadphoneLabelRoute;
    string cachedHeadphoneLabelText = string.Empty;
    string cachedUsbLabelSource = string.Empty;
    string cachedUsbMicLabelText = string.Empty;
    string cachedUsbOutLabelText = string.Empty;

    // W48: Zero-GC fallback AudioRecord capture for Studio vocal recording when Path A/B duplex is inactive
    readonly short[] fallbackMicPcm16 = new short[1024];
    readonly float[] fallbackMicFloat = new float[1024];
    readonly PolyphaseSincResampler fallbackMicResampler = new();
    readonly float[] fallbackMicResampled = new float[MaxResampledFrames];
    double fallbackMicInputBalance;
    int fallbackMicPendingIn;
    int fallbackMicLastSrcRate;
    int fallbackMicLastDstRate;
    int activeFallbackMicSampleRate;
    AudioRecord fallbackMicRecord;
    Thread fallbackMicThread;
    volatile bool fallbackMicRunning;
    bool fallbackMicOwnsStreamingFlag;

    /// <summary>
    /// Enables <see cref="AudioTrackPerformanceMode.LowLatency"/> and 256-frame bursts (~5.3 ms @ 48 kHz).
    /// </summary>
    public bool LowLatencyMode {
        get => lowLatencyMode;
        set {
            lock (lifecycleLock) {
                if (disposed || lowLatencyMode == value) {
                    return;
                }
                lowLatencyMode = value;
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
        }
    }

    /// <summary>
    /// Enables USB DAC preferred routing and native high-resolution sample-rate negotiation (44.1..192 kHz).
    /// </summary>
    public bool UsbDacNativeSampleRate {
        get => usbDacNativeSampleRate;
        set {
            lock (lifecycleLock) {
                if (disposed || usbDacNativeSampleRate == value) {
                    return;
                }
                usbDacNativeSampleRate = value;
                engine.UsbDacNativeSampleRateEnabled = value;
                int nextRate = ComputePreferredHardwareSampleRateLocked(proAudioConfig, lastRouteInfo);
                engine.SetPreferredHardwareSampleRate(nextRate);
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
        }
    }

    /// <summary>
    /// Active Slot 1 / Slot 4 Pro-Audio Full-Duplex configuration.
    /// </summary>
    public ProAudioDuplexConfig ProAudioConfig {
        get {
            lock (lifecycleLock) {
                return proAudioConfig;
            }
        }
    }

    /// <summary>
    /// Latest live output diagnostics snapshot (sample rate, Float32, LowLatency, USB DAC, estimated latency, underruns).
    /// </summary>
    public AudioOutputDiagnostics Diagnostics { get; private set; } = AudioOutputDiagnostics.Default;

    /// <summary>
    /// Latest live Slot 1 / Slot 4 Pro-Audio Full-Duplex diagnostics snapshot (Path B / Path A / Legacy).
    /// </summary>
    public ProAudioDuplexDiagnostics ProAudioDiagnostics { get; private set; } = ProAudioDuplexDiagnostics.Default;

    /// <summary>
    /// Raised whenever output track format, sample rate, or latency mode changes (background thread safe).
    /// </summary>
    public event Action<AudioOutputDiagnostics> DiagnosticsUpdated;

    /// <summary>
    /// Raised whenever Pro-Audio Full-Duplex backend diagnostics update (background thread safe).
    /// </summary>
    public event Action<ProAudioDuplexDiagnostics> ProAudioDiagnosticsUpdated;

    /// <summary>
    /// Live estimated downstream output pipeline latency in seconds (ring buffer + hardware/HAL/Bluetooth delay).
    /// </summary>
    public double LiveOutputLatencySeconds => Volatile.Read(ref liveOutputLatencySeconds);

    /// <summary>Single-coordinator route FSM with monotonic <c>routeEpoch</c> CAS.</summary>
    public AudioRouteFsm RouteFsm => routeFsm;

    public AndroidAudioOutput(RealtimePlayerEngine engine) {
        this.engine = engine;
        if (this.engine != null) {
            lastHeadphoneVirtualizer = this.engine.HeadphoneVirtualizer;
            this.engine.RegisterOutputFlushCallback(FlushOutputBuffer);
        }
    }

    /// <summary>
    /// Flushes queued output buffers immediately (SPSC-safe for native Path A/B and thread-safe for AudioTrack)
    /// and clears stale output latency state across seeks and track changes.
    /// </summary>
    public void FlushOutputBuffer() {
        Interlocked.Increment(ref flushReqEpoch);
        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        bool isRunning = running;
        if (snap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) {
            lock (sinkIoLock) {
                if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                    NativeProAudioBridge.FlushPlayback();
                }
            }
        }
        if (!isRunning && !renderThreadActive) {
            lock (lifecycleLock) {
                if (!running && !renderThreadActive) {
                    spscRingHandoff.Reset();
                    ResetOutputResamplerState();
                    legacyCarrySamples = 0;
                    if (activeBackend == ActiveProAudioBackendKind.LegacyAudioTrack) {
                        ExecuteLegacyTrackFlush();
                    }
                }
            }
        }
        UpdateLiveOutputLatencySeconds(0.0);
    }

    bool ProcessPendingFlushInAudioLoop(ref int lastHandledFlushEpoch) {
        int req = Volatile.Read(ref flushReqEpoch);
        if (req == lastHandledFlushEpoch) {
            return false;
        }
        spscRingHandoff.Reset();
        ResetOutputResamplerState();
        legacyCarrySamples = 0;
        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        if (snap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) {
            lock (sinkIoLock) {
                if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                    NativeProAudioBridge.FlushPlayback();
                }
            }
        } else {
            ExecuteLegacyTrackFlush();
        }
        lastHandledFlushEpoch = req;
        return true;
    }

    void OnHardwareAudioDevicesRemoved(AudioDeviceInfo[] removedDevices) {
        if (disposed || removedDevices == null || removedDevices.Length == 0) {
            return;
        }
        bool clearedEndpoint = false;
        int outIdAfter = 0;
        int inIdAfter = 0;
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            for (int i = 0; i < removedDevices.Length; i++) {
                AudioDeviceInfo dev = removedDevices[i];
                if (dev == null) {
                    continue;
                }
                bool isUsb = dev.Type == AudioDeviceType.UsbDevice || dev.Type == AudioDeviceType.UsbHeadset;
                if (preferredInputDeviceId != 0 &&
                    (dev.Id == preferredInputDeviceId || (isUsb && proAudioConfig.MicSource != ProAudioMicSource.PhoneMic))) {
                    preferredInputDeviceId = 0;
                    clearedEndpoint = true;
                }
                if (preferredOutputDeviceId != 0 &&
                    (dev.Id == preferredOutputDeviceId || (isUsb && activeTransport == AudioDeviceTransport.UsbDac))) {
                    preferredOutputDeviceId = 0;
                    preferredDevice = null;
                    clearedEndpoint = true;
                }
                if (lastRouteInfo != null && (lastRouteInfo.InputDeviceId == dev.Id || lastRouteInfo.OutputDeviceId == dev.Id)) {
                    lastRouteInfo = null;
                    clearedEndpoint = true;
                }
            }
            outIdAfter = preferredOutputDeviceId;
            inIdAfter = preferredInputDeviceId;
            if (clearedEndpoint) {
                Volatile.Write(ref routeDebounceUntilMs, System.Environment.TickCount64 + 140);
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
        }
        if (clearedEndpoint) {
            AppLogger.Info($"AndroidAudioOutput: Cleared removed audio device endpoint IDs (OutId={outIdAfter}, InId={inIdAfter}) on OnAudioDevicesRemoved (140 ms debounce).");
            PublishProAudioDiagnostics();
        }
    }

    void OnBeforeUsbConnectionClosing() {
        // Must stop Path B libusb synchronously BEFORE Android closes the UsbDeviceConnection FD
        // to prevent fdsan SIGABRT / libusb UAF when unplugging USB DACs (e.g., Focusrite Scarlett).
        // Break lifecycleLock <-> syncLock AB-BA deadlock: NEVER call usbManager while holding lifecycleLock,
        // and always stop the native backend safely even if the stream is transitioning or winding down.
        if (disposed) {
            return;
        }
        Interlocked.Increment(ref usbDetachEpoch);
        routeFsm.NotifyUsbDetached();
        bool wasPathB = false;
        UsbProAudioDeviceManager mgr = null;
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            AppLogger.Info("AndroidAudioOutput: USB interface detaching — stopping native backend before FD close.");
            if (proAudioConfig.MicSource != ProAudioMicSource.PhoneMic &&
                lastRouteInfo?.NativeInputDevice?.Type != AudioDeviceType.BuiltinMic) {
                preferredInputDeviceId = 0;
            }
            if (activeTransport == AudioDeviceTransport.UsbDac) {
                preferredOutputDeviceId = 0;
                preferredDevice = null;
            }
            Volatile.Write(ref routeDebounceUntilMs, System.Environment.TickCount64 + 140);
            wasPathB = StopNativeBackendLocked(forceStopNative: true);
            mgr = usbManager;
            RequestRebuild(retryNative: true);
        }
        if (wasPathB) {
            mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
        }
    }

    void OnUsbDeviceStateChanged(UsbProAudioDeviceSnapshot snap) {
        if (disposed) {
            return;
        }
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            if (snap == null || !snap.IsAttached) {
                if (proAudioConfig.MicSource != ProAudioMicSource.PhoneMic &&
                    lastRouteInfo?.NativeInputDevice?.Type != AudioDeviceType.BuiltinMic) {
                    preferredInputDeviceId = 0;
                }
                if (activeTransport == AudioDeviceTransport.UsbDac) {
                    preferredOutputDeviceId = 0;
                    preferredDevice = null;
                }
                Volatile.Write(ref routeDebounceUntilMs, System.Environment.TickCount64 + 140);
                routeFsm.NotifyUsbDetached();
                RequestRebuild(retryNative: true);
            } else if (proAudioConfig.Enabled) {
                Volatile.Write(ref routeDebounceUntilMs, System.Environment.TickCount64 + 140);
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
        }
        PushEffectivePreAmpSnapshot();
        PublishProAudioDiagnostics(usbSnapOverride: snap);
    }

    /// <summary>
    /// Starts the real-time audio output thread if not already running (idempotent startup guard).
    /// </summary>
    public void Start() {
        if (disposed) {
            return;
        }
        EnsureAudioDeviceCallbackRegistered();
        lock (lifecycleLock) {
            if (disposed || renderThreadActive || (running && renderThread != null && renderThread.IsAlive)) {
                return;
            }
            routeFsm.TryBeginStartup(out _);
            nativeFallbackLatched = false;
            nativeRetryRequested = true;
            nativePauseRequested = false;
            nativeStallTicks = 0;
            lock (diagLock) {
                Diagnostics = Diagnostics with { UnderrunCount = 0 };
            }
            lifecycleGeneration++;
            running = true;
            renderThreadActive = true;
            renderThread = new Thread(AudioLoop) {
                Name = "CavernizeAudioOut",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.Highest
            };
            Volatile.Write(ref activeRenderThreadId, renderThread.ManagedThreadId);
            PublishBackendSnapshotLocked();
            try {
                renderThread.Start();
            } catch {
                running = false;
                renderThreadActive = false;
                renderThread = null;
                Volatile.Write(ref activeRenderThreadId, 0);
                PublishBackendSnapshotLocked();
                throw;
            }
        }
    }

    /// <summary>
    /// Pauses playback hardware cleanly (unless standalone live mic monitoring or MLS RTT calibration is active).
    /// </summary>
    public void Pause() {
        if (disposed) {
            return;
        }
        UsbProAudioDeviceManager mgr = null;
        bool wasPathB = false;
        bool pauseLegacyTrack = false;
        lock (lifecycleLock) {
            if (disposed || engine.IsLiveMonitoringOrCalibrating) {
                return;
            }
            if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                nativePauseRequested = true;
                wasPathB = StopNativeBackendLocked();
                mgr = usbManager;
            } else {
                pauseLegacyTrack = true;
            }
        }
        if (pauseLegacyTrack) {
            lock (sinkIoLock) {
                try {
                    audioTrack?.Pause();
                } catch {
                    // Ignore if uninitialized
                }
            }
            return;
        }
        if (wasPathB) {
            mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
        }
    }

    /// <summary>
    /// Stops and tears down the audio output thread, native Path B/A streams, and <see cref="AudioTrack"/>.
    /// </summary>
    public void Stop() {
        StopFallbackMicCapture();
        Thread threadToJoin;
        bool wasPathB;
        UsbProAudioDeviceManager mgr;
        long stopGen;
        lock (lifecycleLock) {
            stopGen = ++lifecycleGeneration;
            routeFsm.AdvanceEpoch(AudioRouteFsmState.Draining);
            running = false;
            threadToJoin = renderThread;
            renderThread = null;
            wasPathB = StopNativeBackendLocked();
            mgr = usbManager;
            PublishBackendSnapshotLocked();
        }
        if (wasPathB) {
            mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
        }

        if (threadToJoin != null && threadToJoin.IsAlive && threadToJoin != Thread.CurrentThread) {
            threadToJoin.Join(1000);
        }

        bool wasPathBAfterJoin = false;
        UsbProAudioDeviceManager mgrAfterJoin = null;
        lock (lifecycleLock) {
            if (lifecycleGeneration != stopGen || running) {
                return;
            }
            wasPathBAfterJoin = StopNativeBackendLocked();
            mgrAfterJoin = usbManager;
            ReleaseTrack();
            if (!renderThreadActive) {
                spscRingHandoff.Reset();
                ResetOutputResamplerState();
                legacyCarrySamples = 0;
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Idle);
            }
            PublishBackendSnapshotLocked();
            lock (diagLock) {
                Diagnostics = Diagnostics with { UnderrunCount = 0 };
            }
        }
        if (wasPathBAfterJoin) {
            mgrAfterJoin?.NotifyPathBFileDescriptorState(ownedByPathB: false);
        }
    }

    void PublishBackendSnapshotLocked() {
        long epoch = routeFsm.RouteEpoch;
        int curDspSr = Volatile.Read(ref dspSampleRate);
        int curHalBurst = Volatile.Read(ref activeHalBurstFrames);
        AudioBackendSnapshot cur = Volatile.Read(ref backendSnapshot);
        if (cur.Matches(
            activeBackend,
            hwSampleRate,
            activeSampleRate,
            curDspSr,
            activeFramesPerWrite,
            curHalBurst,
            activeLegacyBufferFrames,
            activeIsFloat32,
            activeIsLowLatency,
            epoch)) {
            return;
        }
        Volatile.Write(ref backendSnapshot, new AudioBackendSnapshot(
            activeBackend,
            hwSampleRate,
            activeSampleRate,
            curDspSr,
            activeFramesPerWrite,
            curHalBurst,
            activeLegacyBufferFrames,
            activeIsFloat32,
            activeIsLowLatency,
            epoch));
    }

    void AudioLoop() {
        renderThreadActive = true;
        try {
            try {
                Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.UrgentAudio);
            } catch {
                // Best-effort real-time priority elevation
            }

            int lastHandledFlushEpoch = Volatile.Read(ref flushReqEpoch);
            while (running && !disposed) {
                AudioBackendSnapshot loopSnap = Volatile.Read(ref backendSnapshot);
                bool needAudioActive = engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating;
                if (!needAudioActive) {
                    ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch);
                    long nowMs = System.Environment.TickCount64;
                    if (idleSinceMs == 0) {
                        idleSinceMs = nowMs;
                    }
                    if (loopSnap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                        // Grace period prevents tearing down/reopening AAudio across brief seek/track-switch pauses
                        if (nowMs - idleSinceMs >= 1500) {
                            bool wasPathB = false;
                            UsbProAudioDeviceManager mgr = null;
                            bool stoppedNative = false;
                            lock (lifecycleLock) {
                                if (running && !disposed &&
                                    !engine.IsPlaying && !engine.IsLiveMonitoringOrCalibrating &&
                                    activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                                    wasPathB = StopNativeBackendLocked();
                                    mgr = usbManager;
                                    stoppedNative = true;
                                }
                            }
                            if (wasPathB) {
                                mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
                            }
                            if (stoppedNative) {
                                PublishProAudioDiagnostics();
                            }
                        }
                    } else {
                        lock (sinkIoLock) {
                            if (audioTrack != null && audioTrack.PlayState == PlayState.Playing) {
                                try {
                                    audioTrack.Pause();
                                } catch {
                                    // Ignore
                                }
                            }
                        }
                    }
                    Thread.Sleep(12);
                    continue;
                }
                idleSinceMs = 0;
                nativePauseRequested = false;

                bool curVirt = engine.HeadphoneVirtualizer;
                if (curVirt != lastHeadphoneVirtualizer) {
                    lastHeadphoneVirtualizer = curVirt;
                    SyncPreferredHardwareRateForCurrentMode();
                }

                int targetRate = ResolveTargetSampleRate();
                bool shouldUseNative = ShouldAttemptNativeProAudio();
                bool legacyTrackMissing;
                lock (sinkIoLock) {
                    legacyTrackMissing = loopSnap.Backend == ActiveProAudioBackendKind.LegacyAudioTrack && audioTrack == null;
                }
                if (!trackRebuildRequested &&
                    activeRequestedSampleRate != targetRate &&
                    loopSnap.HwSampleRate == targetRate &&
                    !legacyTrackMissing) {
                    activeRequestedSampleRate = targetRate;
                    Volatile.Write(ref dspSampleRate, ResolveCurrentDspSampleRate());
                }

                if (trackRebuildRequested ||
                    activeRequestedSampleRate != targetRate ||
                    (shouldUseNative && loopSnap.Backend == ActiveProAudioBackendKind.LegacyAudioTrack) ||
                    (!shouldUseNative && loopSnap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) ||
                    legacyTrackMissing) {
                    long debounceUntil = Volatile.Read(ref routeDebounceUntilMs);
                    if (debounceUntil > 0 && System.Environment.TickCount64 < debounceUntil) {
                        Thread.Sleep(12);
                        continue;
                    }
                    Volatile.Write(ref routeDebounceUntilMs, 0);
                    trackRebuildRequested = false;
                    if (nativeRetryRequested) {
                        nativeRetryRequested = false;
                        nativeFallbackLatched = false;
                    }
                    ReconfigureBackend(targetRate);
                    lastHandledFlushEpoch = Volatile.Read(ref flushReqEpoch);
                    loopSnap = Volatile.Read(ref backendSnapshot);
                }

                if (loopSnap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                    ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch);
                    PumpNativeFullDuplexIteration(ref lastHandledFlushEpoch);
                    continue;
                }

                // Legacy AudioTrack path (zero-GC, output-only) with startup pre-fill to prevent initial underrun burst
                ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch);
                bool hasTrack;
                bool needStartPlay;
                lock (sinkIoLock) {
                    hasTrack = audioTrack != null;
                    needStartPlay = hasTrack && audioTrack.PlayState != PlayState.Playing;
                }
                if (!hasTrack) {
                    Thread.Sleep(8);
                    continue;
                }

                int epochBeforeWrite = Volatile.Read(ref flushReqEpoch);
                int framesToRequest = loopSnap.FramesPerWrite;
                if (needStartPlay) {
                    // W62.5: Pre-fill ~36 ms (capped at 75% of track buffer) before Play() so cold Atmos JOC/JIT/UI bursts never starve LowLatency HAL
                    int safeHwSr = loopSnap.HwSampleRate >= 44100 ? loopSnap.HwSampleRate : Math.Max(44100, loopSnap.ActiveSampleRate);
                    int targetPreFillFrames = (int)(safeHwSr * 0.036);
                    int safeCapFrames = loopSnap.LegacyBufferFrames > 0
                        ? Math.Max(framesToRequest * 2, (loopSnap.LegacyBufferFrames * 3) / 4)
                        : framesToRequest * 6;
                    int preFillBlocks = Math.Clamp(
                        (Math.Min(targetPreFillFrames, safeCapFrames) + framesToRequest - 1) / Math.Max(1, framesToRequest),
                        2,
                        8);
                    allowStoppedPrefill = true;
                    try {
                        for (int pre = 0; pre < preFillBlocks && running && !disposed && (engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating); pre++) {
                            if (ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch)) {
                                break;
                            }
                            if (legacyCarrySamples > 0) {
                                int carryPre = WriteBlockZeroGc(0);
                                if (carryPre > 0) {
                                    audioTrackFramesWritten += carryPre / 2;
                                }
                                if (carryPre < 0 || legacyCarrySamples > 0) {
                                    break;
                                }
                            }
                            int preFrames = RenderBlockInstrumented(framesToRequest, siteIndex: 0);
                            if (preFrames <= 0 ||
                                !running ||
                                disposed ||
                                !(engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating) ||
                                Volatile.Read(ref flushReqEpoch) != epochBeforeWrite) {
                                break;
                            }
                            Volatile.Write(ref dspSampleRate, ResolveCurrentDspSampleRate());
                            int preWritten = WriteBlockZeroGc(preFrames);
                            if (preWritten > 0) {
                                audioTrackFramesWritten += preWritten / 2;
                            }
                            if (preWritten < 0 || legacyCarrySamples > 0) {
                                break;
                            }
                        }
                    } finally {
                        allowStoppedPrefill = false;
                    }
                    if (Volatile.Read(ref flushReqEpoch) == epochBeforeWrite &&
                        running &&
                        !disposed &&
                        (engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
                        bool playFailed = false;
                        lock (sinkIoLock) {
                            try {
                                audioTrack?.Play();
                            } catch {
                                playFailed = true;
                            }
                        }
                        if (playFailed) {
                            Thread.Sleep(15);
                        }
                    }
                    continue;
                }

                if (legacyCarrySamples > 0) {
                    if (!(engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
                        continue;
                    }
                    int carryWritten = WriteBlockZeroGc(0);
                    if (carryWritten < 0) {
                        TryRecoverLegacyTrackAfterWriteFailure(targetRate, 0, ref lastHandledFlushEpoch);
                        continue;
                    }
                    if (carryWritten > 0) {
                        audioTrackFramesWritten += carryWritten / 2;
                        UpdateLegacyTrackLiveLatency(audioTrack);
                    }
                    if (legacyCarrySamples > 0) {
                        Thread.Sleep(2);
                        continue;
                    }
                }

                int frames = RenderBlockInstrumented(framesToRequest, siteIndex: 1);
                if (frames > 0 && running && !disposed && (engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
                    if (Volatile.Read(ref flushReqEpoch) != epochBeforeWrite) {
                        continue;
                    }
                    Volatile.Write(ref dspSampleRate, ResolveCurrentDspSampleRate());
                    int written = WriteBlockZeroGc(frames);
                    if (written < 0) {
                        // Recover cleanly when Android invalidates AudioTrack (e.g. Bluetooth/USB route change)
                        TryRecoverLegacyTrackAfterWriteFailure(targetRate, frames, ref lastHandledFlushEpoch);
                    } else {
                        audioTrackFramesWritten += written / 2;
                        UpdateLegacyTrackLiveLatency(audioTrack);
                        long nowMs = System.Environment.TickCount64;
                        if (nowMs - lastDiagPublishMs >= 350) {
                            lastDiagPublishMs = nowMs;
                            PublishDiagnostics(forceEmit: false);
                        }
                    }
                } else {
                    Thread.Sleep(8);
                }
            }
        } finally {
            if (Interlocked.CompareExchange(ref activeRenderThreadId, 0, Thread.CurrentThread.ManagedThreadId) == Thread.CurrentThread.ManagedThreadId) {
                renderThreadActive = false;
            }
        }
    }

    bool TryRecoverLegacyTrackAfterWriteFailure(int targetRate, int frames, ref int lastHandledFlushEpoch) {
        ReconfigureBackend(targetRate);
        lastHandledFlushEpoch = Volatile.Read(ref flushReqEpoch);
        if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
            return false;
        }
        bool playOk = false;
        bool stillLegacy;
        lock (sinkIoLock) {
            stillLegacy = activeBackend == ActiveProAudioBackendKind.LegacyAudioTrack;
            AudioTrack track = audioTrack;
            if (stillLegacy && track != null) {
                try {
                    track.Play();
                    playOk = true;
                } catch {
                    playOk = false;
                }
            }
        }
        if (!playOk) {
            if (stillLegacy) {
                Thread.Sleep(20);
            }
            return false;
        }
        int retryWritten = WriteBlockZeroGc(frames, applyDuckGain: false);
        if (retryWritten > 0) {
            audioTrackFramesWritten += retryWritten / 2;
            UpdateLegacyTrackLiveLatency(audioTrack);
        }
        return true;
    }

    int ResolveTargetSampleRate() {
        // When headphone HRTF virtualization is active, VirtualizerFilter renders strictly at FilterSampleRate (48 kHz).
        // Never clock the hardware stream at a mismatched LockedSampleRateHz (prevents 2x pitch / chipmunk distortion).
        if (engine.HeadphoneVirtualizer) {
            return Math.Clamp(engine.OutputSampleRate, 44100, 192000);
        }
        int locked = proAudioConfig.LockedSampleRateHz;
        if (locked >= 44100 && locked <= 192000) {
            return locked;
        }
        return Math.Clamp(engine.OutputSampleRate, 44100, 192000);
    }

    int ResolveCurrentDspSampleRate() => Math.Clamp(engine.OutputSampleRate, 44100, 192000);

    void ResetOutputResamplerState() {
        outputResamplerL.Reset();
        outputResamplerR.Reset();
        outputResampleInputBalance = 0.0;
        outputResamplePendingIn = 0;
        lastResamplerSrcRate = 0;
        lastResamplerDstRate = 0;
    }

    int ConvertDspToHardwareRate(float[] srcInterleaved, int dspFrames, int srcRate, int dstRate, out float[] outInterleaved) {
        if (srcInterleaved == null || dspFrames <= 0) {
            outInterleaved = srcInterleaved;
            return 0;
        }
        if (srcRate <= 0 || dstRate <= 0 || srcRate == dstRate) {
            if (lastResamplerSrcRate != 0 || lastResamplerDstRate != 0 || outputResamplePendingIn != 0) {
                ResetOutputResamplerState();
            }
            outInterleaved = srcInterleaved;
            return dspFrames;
        }

        if (lastResamplerSrcRate != srcRate || lastResamplerDstRate != dstRate) {
            ResetOutputResamplerState();
            lastResamplerSrcRate = srcRate;
            lastResamplerDstRate = dstRate;
        }

        int inOffset = 0;
        int totalOutFrames = 0;
        double stepRatio = srcRate / (double)dstRate;
        while (inOffset < dspFrames) {
            int maxAppend = Math.Max(0, outputResampleInL.Length - outputResamplePendingIn);
            int chunkIn = maxAppend > 0 ? Math.Min(dspFrames - inOffset, maxAppend) : 0;
            for (int i = 0; i < chunkIn; i++) {
                int srcIdx = (inOffset + i) * 2;
                outputResampleInL[outputResamplePendingIn + i] = srcInterleaved[srcIdx];
                outputResampleInR[outputResamplePendingIn + i] = srcInterleaved[srcIdx + 1];
            }

            inOffset += chunkIn;
            int totalIn = outputResamplePendingIn + chunkIn;
            outputResampleInputBalance += chunkIn;
            int outAvail = MaxResampledFrames - totalOutFrames;
            if (outAvail <= 0) {
                outputResamplePendingIn = totalIn;
                break;
            }
            int outFrames = Math.Clamp((int)Math.Floor(outputResampleInputBalance / stepRatio + 1e-9), 0, outAvail);
            if (outFrames <= 0) {
                outputResamplePendingIn = totalIn;
                if (chunkIn == 0) {
                    break;
                }
                continue;
            }

            outputResamplerL.Process(outputResampleInL, totalIn, outputResampleOutL, outFrames, stepRatio);
            outputResamplerR.Process(outputResampleInR, totalIn, outputResampleOutR, outFrames, stepRatio);
            outputResamplePendingIn = 0;
            outputResampleInputBalance = Math.Max(0.0, outputResampleInputBalance - outFrames * stepRatio);

            for (int i = 0; i < outFrames; i++) {
                int dstIdx = (totalOutFrames + i) * 2;
                resampledOutputBuffer[dstIdx] = outputResampleOutL[i];
                resampledOutputBuffer[dstIdx + 1] = outputResampleOutR[i];
            }
            totalOutFrames += outFrames;
        }
        outInterleaved = resampledOutputBuffer;
        return totalOutFrames;
    }

    bool ShouldAttemptNativeProAudio() {
        ProAudioDuplexConfig cfg = proAudioConfig;
        return cfg.Enabled &&
               cfg.PreferredPath != ProAudioEnginePath.LegacyAudioTrack &&
               NativeProAudioBridge.IsAvailable &&
               !nativeFallbackLatched;
    }

    void PumpNativeFullDuplexIteration(ref int lastHandledFlushEpoch) {
        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        // 1. Drain captured live microphone frames from native lock-free IN ring -> Slot 1 LiveMicrophoneBridge
        int sr = Math.Max(44100, snap.HwSampleRate >= 44100 ? snap.HwSampleRate : snap.ActiveSampleRate);
        int captured = NativeProAudioBridge.ReadCapture(captureInterleavedBuffer, MaxPreallocatedFrames);
        if (captured > 0) {
            engine.LiveMicBridge.PushCapturedInterleaved(captureInterleavedBuffer, 0, captured, 2);
            DiagnosticFlightRecorderService.TapInputBlock(captureInterleavedBuffer, 0, captured, snap.HwSampleRate >= 8000 ? snap.HwSampleRate : (snap.ActiveSampleRate >= 8000 ? snap.ActiveSampleRate : 48000));
        }

        // 2. SR-scaled & HAL-burst-aware dual watermark:
        //    - Live Mic Duplex: tight bounded 8..22 ms (tracks HAL burst + SR cleanly)
        //    - Music Playback: generous 36..68 ms headroom so 96/192 kHz Atmos (384f HAL burst) NEVER starves under thermal load
        int burst = Math.Clamp(snap.FramesPerWrite, 64, MaxPreallocatedFrames);
        int curHalBurst = Volatile.Read(ref activeHalBurstFrames);
        int halBurst = Math.Clamp(curHalBurst > 0 ? curHalBurst : snap.HalBurstFrames, 64, MaxPreallocatedFrames);
        bool duplexOrLiveMic = (proAudioConfig.Enabled &&
                                proAudioConfig.LiveMicEnabled &&
                                proAudioConfig.MicRouting != LiveMicRoutingMode.Off) ||
                               engine.LiveMicBridge.IsActive ||
                               engine.LiveMicBridge.IsCalibratingLatency ||
                               engine.LiveMicBridge.IsRecordingPerformance;

        int maxBuffered;
        int writeChunk;
        int boostFrames;
        lock (diagLock) {
            boostFrames = adaptiveWatermarkBoostFrames;
        }
        if (duplexOrLiveMic) {
            int baseDuplex = Math.Max(Math.Max(burst, halBurst) * 2, (int)(sr * 0.008));
            int capDuplex = Math.Max(baseDuplex, (int)(sr * 0.022));
            maxBuffered = Math.Clamp(baseDuplex + boostFrames, 128, capDuplex);
            writeChunk = burst;
            if (engine.LiveMicBridge.BufferedFrames > maxBuffered) {
                engine.LiveMicBridge.TrimLatencyBacklog(maxBuffered);
            }
        } else {
            bool lgsrActive = engine.LgsrStage.IsActivelyRestoring || engine.LgsrStage.IsStandbyDelayActive;
            int baseMusic = Math.Max(Math.Max(burst, halBurst) * 4, (int)(sr * (lgsrActive ? 0.044 : 0.036)));
            // W51.5 / W63.1: Keep generous >= 52..56 ms ring floor during first 3.5 s of cold playback start to absorb decoder/JIT/UI bursts
            bool inStartupWarmup = (System.Environment.TickCount64 - lastNativeStartTickMs) < 3500;
            if (inStartupWarmup) {
                baseMusic = Math.Max(baseMusic, (int)(sr * (lgsrActive ? 0.056 : 0.052)));
            }
            int capMusic = Math.Min(16384, Math.Max(baseMusic, (int)(sr * (lgsrActive ? 0.088 : 0.072))));
            maxBuffered = Math.Clamp(baseMusic + boostFrames, 512, capMusic);
            // Align playback rendering to full Cavern DSP blocks (256..512f) to avoid sub-block lock/copy thrash
            writeChunk = Math.Clamp(Math.Max(256, Math.Min(512, halBurst)), 256, MaxPreallocatedFrames);
        }

        int bufferedFrames = NativeProAudioBridge.GetPlaybackBufferedFrames();
        int freeFrames = NativeProAudioBridge.GetPlaybackFreeFrames();
        bool wroteAny = false;
        int maxChunksPerIter = duplexOrLiveMic ? 2 : 8;

        // 3. Multi-chunk drain-to-watermark loop (refills ring smoothly without sleeping between bursts!)
        for (int chunkIdx = 0; chunkIdx < maxChunksPerIter && running && !disposed; chunkIdx++) {
            if (ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch)) {
                return;
            }
            if (bufferedFrames >= maxBuffered || freeFrames < writeChunk) {
                break;
            }
            int epochBefore = Volatile.Read(ref flushReqEpoch);
            if (spscRingHandoff.AvailableReadFrames < writeChunk) {
                int curDspSr = ResolveCurrentDspSampleRate();
                int dspChunk = sr == curDspSr
                    ? writeChunk
                    : Math.Clamp((int)Math.Ceiling(writeChunk * (curDspSr / (double)sr)), 64, MaxPreallocatedFrames);
                int maxProduced = sr == curDspSr
                    ? dspChunk
                    : (int)Math.Ceiling(dspChunk * (sr / (double)curDspSr)) + 4;
                if (spscRingHandoff.AvailableWriteFrames >= maxProduced) {
                    int rendered = RenderBlockInstrumented(dspChunk, siteIndex: 2);
                    if (rendered > 0) {
                        if (Volatile.Read(ref flushReqEpoch) != epochBefore) {
                            ProcessPendingFlushInAudioLoop(ref lastHandledFlushEpoch);
                            return;
                        }
                        int actualDspSr = ResolveCurrentDspSampleRate();
                        Volatile.Write(ref dspSampleRate, actualDspSr);
                        int hwFrames = ConvertDspToHardwareRate(floatRenderBuffer, rendered, actualDspSr, sr, out float[] hwBuf);
                        if (hwFrames > 0) {
                            ApplyDuckGainRamp(hwBuf, hwFrames, sr);
                            spscRingHandoff.Write(hwBuf, 0, hwFrames);
                        }
                    } else if (spscRingHandoff.AvailableReadFrames == 0) {
                        spscRingHandoff.MarkAsyncGap();
                    }
                }
            }

            int framesToWrite = spscRingHandoff.Peek(spscPlaybackBuffer, Math.Min(writeChunk, freeFrames));
            if (framesToWrite <= 0) {
                if (spscRingHandoff.AvailableReadFrames == 0) {
                    spscRingHandoff.MarkAsyncGap();
                }
                break;
            }
            int written;
            lock (sinkIoLock) {
                if (disposed || !running || activeBackend == ActiveProAudioBackendKind.LegacyAudioTrack) {
                    return;
                }
                written = NativeProAudioBridge.WritePlayback(spscPlaybackBuffer, framesToWrite);
            }
            if (written < 0) {
                // Intentional stop, pause, or track rebuild already in progress -> never emit bogus disconnect warning/double-rebuild
                if (disposed) {
                    return;
                }
                if (trackRebuildRequested || !running || nativePauseRequested || (!engine.IsPlaying && !engine.IsLiveMonitoringOrCalibrating)) {
                    return;
                }
                // Explicit native backend disconnect/stop (< 0) -> trigger recovery
                nativeStallTicks = 0;
                HandleNativeStreamDisconnect($"WritePlayback={written}");
                return;
            }
            if (written == 0) {
                // Transient EAGAIN / ring full (never treat 0 as immediate disconnect; check stall ticks)
                nativeStallTicks++;
                if (nativeStallTicks >= 24 && NativeProAudioBridge.TryGetStatus(out NativeProAudioStatus st) &&
                    st.ActiveBackend == NativeProAudioBridge.BackendNone) {
                    nativeStallTicks = 0;
                    HandleNativeStreamDisconnect("ActiveBackend=0 on WritePlayback=0");
                    return;
                }
                Thread.Sleep(1);
                return;
            }
            int committed = spscRingHandoff.CommitRead(written);
            spscRingHandoff.ConsumeFadeInOnCommit(committed);
            wroteAny = true;
            DiagnosticFlightRecorderService.TapOutputBlock(spscPlaybackBuffer, 0, written, sr);
            bufferedFrames = NativeProAudioBridge.GetPlaybackBufferedFrames();
            freeFrames = NativeProAudioBridge.GetPlaybackFreeFrames();
        }

        if (wroteAny) {
            if (!duplexOrLiveMic && bufferedFrames < halBurst) {
                // Near-starvation detected proactively -> bump adaptive headroom immediately
                int step = Math.Max(halBurst * 2, sr / 75);
                lock (diagLock) {
                    adaptiveWatermarkBoostFrames = Math.Min(adaptiveWatermarkBoostFrames + step, (int)(sr * 0.048));
                }
            }
            UpdateLiveOutputLatencySeconds((bufferedFrames / (double)sr) + Volatile.Read(ref cachedNativeHardwareLatencySec));
            nativeStallTicks = 0;
            long nowMs = System.Environment.TickCount64;
            if (consecutiveRapidNativeDisconnects > 0 && nowMs - lastNativeStartTickMs >= 2000) {
                consecutiveRapidNativeDisconnects = 0;
            }
            if (nowMs - lastDiagPublishMs >= 350) {
                lastDiagPublishMs = nowMs;
                PublishDiagnostics(forceEmit: false);
            }
            if (bufferedFrames >= maxBuffered) {
                Thread.Sleep(1);
            }
        } else if (bufferedFrames < maxBuffered) {
            // Engine paused/buffering or no frames available yet
            Thread.Sleep(2);
        } else {
            UpdateLiveOutputLatencySeconds((bufferedFrames / (double)sr) + Volatile.Read(ref cachedNativeHardwareLatencySec));
            // Detect AAudio AAUDIO_ERROR_DISCONNECTED / libusb halt (ActiveBackend == 0) while OUT ring stops draining
            nativeStallTicks++;
            if (nativeStallTicks >= 12) {
                nativeStallTicks = 0;
                if (NativeProAudioBridge.TryGetStatus(out NativeProAudioStatus st)) {
                    if (st.ActiveBackend == NativeProAudioBridge.BackendNone) {
                        HandleNativeStreamDisconnect("ActiveBackend=0");
                        return;
                    }
                    if (st.BufferFrames >= 64) {
                        Volatile.Write(ref activeHalBurstFrames, st.BufferFrames);
                    }
                    Volatile.Write(ref cachedNativeHardwareLatencySec, ComputeNativeHardwareLatencySeconds(st, st.SampleRate >= 44100 ? st.SampleRate : sr));
                }
            }
            // Sub-millisecond yield while native callback drains OUT ring / respects watermark
            Thread.Sleep(1);
        }
    }

    void ReconfigureBackend(int sampleRate) {
        if (disposed || !running) {
            return;
        }
        // Phase 1: Stop active stream and snapshot state under lifecycleLock (ZERO calls to usbManager inside lock!)
        bool prevWasPathB;
        UsbProAudioDeviceManager mgr;
        ProAudioDuplexConfig cfg;
        AudioDeviceRouteInfo routeSnap;
        int curOutId;
        int curInId;
        bool suppressDuplex;
        bool fallbackLatched;
        long entryEpoch = routeFsm.AdvanceEpoch(AudioRouteFsmState.Starting);
        spscRingHandoff.Reset();
        ResetOutputResamplerState();
        legacyCarrySamples = 0;

        lock (lifecycleLock) {
            if (disposed || !running) {
                return;
            }
            prevWasPathB = StopNativeBackendLocked();
            ReleaseTrack();
            mgr = usbManager;
            cfg = proAudioConfig;
            routeSnap = lastRouteInfo;
            curOutId = preferredOutputDeviceId;
            curInId = preferredInputDeviceId;
            suppressDuplex = suppressAAudioDuplexOnce;
            fallbackLatched = nativeFallbackLatched;
            activeRequestedSampleRate = sampleRate;
            nativeStallTicks = 0;
        }

        // Phase 2: Snapshot USB state & acquire Path B FD outside lifecycleLock (prevents AB-BA deadlock!)
        if (prevWasPathB) {
            mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
        }

        int detachEpoch = Volatile.Read(ref usbDetachEpoch);
        UsbProAudioDeviceSnapshot usbSnap = mgr?.CurrentSnapshot;
        int burst = Math.Clamp((int)cfg.BufferFrames, 64, 256);
        bool needInput = (cfg.LiveMicEnabled && cfg.MicRouting != LiveMicRoutingMode.Off) ||
                         engine.LiveMicBridge.IsCalibratingLatency ||
                         engine.LiveMicBridge.IsRecordingPerformance;
        bool micBlocksPathB = needInput && cfg.MicSource == ProAudioMicSource.PhoneMic;
        bool usbAttachedAndPermitted = usbSnap != null && usbSnap.IsAttached && usbSnap.HasPermission && usbSnap.IsUac2;
        bool usbSupportsDuplex = usbSnap != null && usbSnap.SupportsFullDuplex;

        (int effectiveOutId, int effectiveInId, string resolvedInputLabel) = ResolveNativeEndpointIdsOutsideLock(
            cfg,
            routeSnap,
            curOutId,
            curInId,
            needInput,
            usbSnap != null && usbSnap.IsAttached);

        bool canAttemptNative = cfg.Enabled &&
                                cfg.PreferredPath != ProAudioEnginePath.LegacyAudioTrack &&
                                !fallbackLatched &&
                                NativeProAudioBridge.IsAvailable;
        bool pathBCapable = canAttemptNative &&
                            NativeProAudioBridge.SupportsPathBLibUsb &&
                            !micBlocksPathB &&
                            (!needInput || usbSupportsDuplex);
        bool wantPathB = pathBCapable &&
                         (cfg.PreferredPath == ProAudioEnginePath.Auto ||
                          cfg.PreferredPath == ProAudioEnginePath.PathBDirectUsbUac2);

        int[] routeRates = routeSnap?.SupportedSampleRates;
        int[] usbRates = (usbSnap != null && usbSnap.IsAttached) ? usbSnap.SupportedSampleRates : null;
        bool isUsbRoute = routeSnap == null || routeSnap.Transport == AudioDeviceTransport.UsbDac;
        int resolvedRate = ResolveClosestSupportedRate(
            sampleRate,
            wantPathB ? usbRates : routeRates,
            wantPathB ? routeRates : (isUsbRoute ? usbRates : null));
        int pathARate = ResolveClosestSupportedRate(
            sampleRate,
            routeRates,
            isUsbRoute ? usbRates : null);

        int acquiredUsbFd = -1;
        if (pathBCapable && usbAttachedAndPermitted && mgr != null) {
            acquiredUsbFd = mgr.AcquireOpenFileDescriptor();
        }

        // Abort stale route if a newer routeEpoch / USB detach arrived during Phase 2
        if (disposed || !running) {
            return;
        }
        if (routeFsm.RouteEpoch != entryEpoch || Volatile.Read(ref usbDetachEpoch) != detachEpoch) {
            trackRebuildRequested = true;
            return;
        }

        // Phase 3: Start chosen backend under lifecycleLock (never calling usbManager inside lock!)
        bool startedPathB = false;
        bool startedNative = false;
        string statusNote = string.Empty;

        if (engine.HeadphoneVirtualizer && cfg.LockedSampleRateHz > 0 && cfg.LockedSampleRateHz != resolvedRate) {
            statusNote = $"HRIR virtualization locks output to {resolvedRate} Hz (ignoring {cfg.LockedSampleRateHz} Hz lock).";
        } else if (micBlocksPathB && usbSnap != null && usbSnap.IsAttached && cfg.PreferredPath == ProAudioEnginePath.PathBDirectUsbUac2) {
            statusNote = "Phone Mic active — routing asymmetric duplex via Path A AAudio (Out=USB, In=Phone Mic).";
        }

        lock (lifecycleLock) {
            if (!running || disposed) {
                return;
            }
            if (routeFsm.RouteEpoch != entryEpoch || Volatile.Read(ref usbDetachEpoch) != detachEpoch) {
                trackRebuildRequested = true;
                return;
            }
            lastProAudioStatusNote = statusNote;
            if (!string.IsNullOrEmpty(resolvedInputLabel)) {
                resolvedInputSourceName = resolvedInputLabel;
            }
            if (effectiveOutId != 0) {
                preferredOutputDeviceId = effectiveOutId;
            }
            if (needInput) {
                preferredInputDeviceId = effectiveInId;
            } else if (cfg.MicSource == ProAudioMicSource.PhoneMic) {
                preferredInputDeviceId = 0;
            }

            if (cfg.Enabled && cfg.PreferredPath != ProAudioEnginePath.LegacyAudioTrack && !fallbackLatched) {
                if (!NativeProAudioBridge.IsAvailable) {
                    lastProAudioStatusNote = "Native libcavernize_proaudio.so not bundled; using AudioTrack fallback.";
                    nativeFallbackLatched = true;
                } else {
                    // Cascade Step 1: Path B (Unrooted libusb-1.0 UAC2 Direct Full-Duplex)
                    if (wantPathB && acquiredUsbFd >= 0 && Volatile.Read(ref usbDetachEpoch) == detachEpoch) {
                        int rc;
                        lock (sinkIoLock) {
                            rc = NativeProAudioBridge.StartLibUsb(acquiredUsbFd, resolvedRate, burst, needInput);
                        }
                        if (rc == 0) {
                            ApplyNativeBackendSuccessLocked(
                                ActiveProAudioBackendKind.LibUsbUac2Direct,
                                resolvedRate,
                                burst,
                                needInput,
                                entryEpoch);
                            startedPathB = true;
                            startedNative = true;
                            AppLogger.Info($"Pro-Audio Path B (libusb UAC2) active: {hwSampleRate} Hz (dsp={dspSampleRate} Hz), {burst}f (HAL={activeHalBurstFrames}f), Duplex={needInput}, Device='{usbSnap?.DisplayName}'");
                        } else {
                            lastProAudioStatusNote = $"Path B libusb start returned {rc}; falling back to Path A AAudio.";
                            AppLogger.Warn(lastProAudioStatusNote);
                        }
                    } else if (cfg.PreferredPath == ProAudioEnginePath.PathBDirectUsbUac2 && !micBlocksPathB) {
                        if (usbSnap != null && usbSnap.IsAttached && !usbSnap.HasPermission) {
                            lastProAudioStatusNote = "USB audio interface attached; awaiting Android USB permission for Path B.";
                        } else if (usbSnap == null || !usbSnap.IsAttached) {
                            lastProAudioStatusNote = "No UAC2 USB audio interface attached; falling back.";
                        } else if (needInput && !usbSupportsDuplex) {
                            lastProAudioStatusNote = "USB DAC has no capture interface; routing asymmetric duplex via Path A AAudio.";
                        }
                    }

                    // Cascade Step 2: Path A (Native Android AAudio LOW_LATENCY + EXCLUSIVE Full-Duplex)
                    bool wantPathA = !startedNative &&
                                     (cfg.PreferredPath == ProAudioEnginePath.Auto ||
                                      cfg.PreferredPath == ProAudioEnginePath.PathAAudioExclusive ||
                                      cfg.PreferredPath == ProAudioEnginePath.PathBDirectUsbUac2);
                    if (wantPathA && NativeProAudioBridge.SupportsPathAAudio) {
                        bool aaudioDuplex = needInput && !suppressDuplex;
                        int rc;
                        lock (sinkIoLock) {
                            rc = NativeProAudioBridge.StartAAudio(
                                pathARate,
                                burst,
                                aaudioDuplex,
                                effectiveOutId,
                                effectiveInId);
                        }
                        if (rc == 0) {
                            ApplyNativeBackendSuccessLocked(
                                ActiveProAudioBackendKind.AAudioOboeFullDuplex,
                                pathARate,
                                burst,
                                aaudioDuplex,
                                entryEpoch);
                            startedNative = true;
                            AppLogger.Info($"Pro-Audio Path A (AAudio Exclusive) active: {hwSampleRate} Hz (req={pathARate} Hz, dsp={dspSampleRate} Hz), {burst}f (HAL={activeHalBurstFrames}f), Duplex={aaudioDuplex}, OutId={effectiveOutId}, InId={effectiveInId}, MicSource={cfg.MicSource}");
                        } else if (rc == -11 && !wantPathB && pathBCapable && acquiredUsbFd >= 0 && Volatile.Read(ref usbDetachEpoch) == detachEpoch) {
                            // Clean Path A (-11 / requestStart failure) -> Path B Direct USB fallback with full SR sync
                            int fbRc;
                            lock (sinkIoLock) {
                                fbRc = NativeProAudioBridge.StartLibUsb(acquiredUsbFd, resolvedRate, burst, needInput);
                            }
                            if (fbRc == 0) {
                                ApplyNativeBackendSuccessLocked(
                                    ActiveProAudioBackendKind.LibUsbUac2Direct,
                                    resolvedRate,
                                    burst,
                                    needInput,
                                    entryEpoch);
                                startedPathB = true;
                                startedNative = true;
                                lastProAudioStatusNote = $"Path A AAudio returned -11; switched cleanly to Path B Direct USB UAC2 ({hwSampleRate} Hz).";
                                AppLogger.Info(lastProAudioStatusNote);
                            } else {
                                lastProAudioStatusNote = $"Path A AAudio start returned {rc} and Path B fallback returned {fbRc}; falling back to AudioTrack.";
                                AppLogger.Warn(lastProAudioStatusNote);
                            }
                        } else {
                            lastProAudioStatusNote = $"Path A AAudio start returned {rc}; falling back to AudioTrack.";
                            AppLogger.Warn(lastProAudioStatusNote);
                        }
                    }
                }
            }

            if (!startedNative) {
                if (canAttemptNative) {
                    // Latch fallback until config/device/USB state changes to prevent infinite ReconfigureBackend thrash loop
                    nativeFallbackLatched = true;
                }
                routeFsm.TryTransition(entryEpoch, AudioRouteFsmState.Starting, AudioRouteFsmState.Fallback);
                activeBackend = ActiveProAudioBackendKind.LegacyAudioTrack;
                engine.LiveMicBridge.SetStreamingActive(false, pathARate);
                BuildLegacyAudioTrackLocked(pathARate);
            }
            PublishBackendSnapshotLocked();
        }

        // Phase 4: Pre-prime native playback ring immediately (before UI diagnostic events) to prevent cold-start stutter!
        AudioBackendSnapshot phase4Snap = Volatile.Read(ref backendSnapshot);
        if (startedNative && engine.IsPlaying && !needInput && running && !disposed) {
            PreFillNativePlaybackRing(phase4Snap.HwSampleRate > 0 ? phase4Snap.HwSampleRate : phase4Snap.ActiveSampleRate);
        }

        // Phase 5: Notify Path B FD ownership & publish diagnostics OUTSIDE lifecycleLock!
        if (startedPathB) {
            if (Volatile.Read(ref usbDetachEpoch) == detachEpoch && !disposed) {
                mgr?.NotifyPathBFileDescriptorState(ownedByPathB: true);
            } else {
                bool wasPathB;
                lock (lifecycleLock) {
                    wasPathB = StopNativeBackendLocked(forceStopNative: true);
                }
                if (wasPathB) {
                    mgr?.NotifyPathBFileDescriptorState(ownedByPathB: false);
                }
                if (!disposed) {
                    RequestRebuild(retryNative: true);
                }
            }
        }
        PushEffectivePreAmpSnapshot(mgr?.CurrentPreAmpSnapshot);
        PublishDiagnostics(usbSnap);
    }

    void ApplyNativeBackendSuccessLocked(
        ActiveProAudioBackendKind backend,
        int requestedRate,
        int burst,
        bool isDuplex,
        long entryEpoch) {
        activeBackend = backend;
        int actualHwRate = requestedRate;
        activeIsFloat32 = true;
        activeIsLowLatency = true;
        activeFramesPerWrite = burst;
        Volatile.Write(ref activeHalBurstFrames, burst);
        lock (diagLock) {
            adaptiveWatermarkBoostFrames = 0;
            lastObservedNativeXRuns = 0;
        }

        NativeProAudioStatus st = default;
        if (NativeProAudioBridge.TryGetStatus(out st)) {
            if (st.SampleRate >= 44100 && st.SampleRate <= 192000) {
                actualHwRate = st.SampleRate;
            }
            if (st.BufferFrames >= 64) {
                Volatile.Write(ref activeHalBurstFrames, st.BufferFrames);
            }
        }

        hwSampleRate = actualHwRate;
        activeSampleRate = actualHwRate;
        Volatile.Write(ref dspSampleRate, ResolveCurrentDspSampleRate());
        if (actualHwRate != requestedRate) {
            engine.SetPreferredHardwareSampleRate(actualHwRate);
        }
        ResetOutputResamplerState();

        Volatile.Write(ref cachedNativeHardwareLatencySec, ComputeNativeHardwareLatencySeconds(st, actualHwRate));
        UpdateLiveOutputLatencySeconds(Volatile.Read(ref cachedNativeHardwareLatencySec));
        engine.LiveMicBridge.SetStreamingActive(isDuplex, actualHwRate);
        lastNativeStartTickMs = System.Environment.TickCount64;
        routeFsm.TryTransition(entryEpoch, AudioRouteFsmState.Starting, AudioRouteFsmState.Streaming);
    }

    /// <summary>
    /// Pre-fills 3..4 DSP blocks (~24..40 ms) directly into the native AAudio/libusb playback ring right after stream open
    /// so the HAL real-time callback never wakes up on a 0-frame ring during the first seconds of playback.
    /// </summary>
    void PreFillNativePlaybackRing(int sr) {
        try {
            int safeHwSr = Math.Max(44100, sr);
            int targetFrames = Math.Clamp((int)(safeHwSr * 0.036), 1024, 4096);
            int chunk = 512;
            int epochBefore = Volatile.Read(ref flushReqEpoch);
            for (int i = 0; i < 6 && running && !disposed; i++) {
                int buffered = NativeProAudioBridge.GetPlaybackBufferedFrames();
                int free = NativeProAudioBridge.GetPlaybackFreeFrames();
                if (buffered >= targetFrames || free < chunk) {
                    break;
                }
                int curDspSr = ResolveCurrentDspSampleRate();
                int hwGoal = Math.Min(chunk, free);
                int dspReq = safeHwSr == curDspSr
                    ? hwGoal
                    : Math.Clamp((int)Math.Floor(hwGoal * (curDspSr / (double)safeHwSr)), 64, MaxPreallocatedFrames);
                int rendered = RenderBlockInstrumented(dspReq, siteIndex: 3);
                if (rendered <= 0 || Volatile.Read(ref flushReqEpoch) != epochBefore) {
                    break;
                }
                int actualDspSr = ResolveCurrentDspSampleRate();
                Volatile.Write(ref dspSampleRate, actualDspSr);
                int hwFrames = ConvertDspToHardwareRate(floatRenderBuffer, rendered, actualDspSr, safeHwSr, out float[] hwBuf);
                if (hwFrames <= 0) {
                    continue;
                }
                ApplyDuckGainRamp(hwBuf, hwFrames, safeHwSr);
                int written;
                lock (sinkIoLock) {
                    if (disposed || !running || activeBackend == ActiveProAudioBackendKind.LegacyAudioTrack) {
                        break;
                    }
                    written = NativeProAudioBridge.WritePlayback(hwBuf, hwFrames);
                }
                if (written > 0) {
                    DiagnosticFlightRecorderService.TapOutputBlock(hwBuf, 0, written, safeHwSr);
                }
                int accepted = Math.Max(0, written);
                int tail = hwFrames - accepted;
                if (tail > 0) {
                    if (written >= 0 && spscRingHandoff.AvailableWriteFrames >= tail) {
                        spscRingHandoff.Write(hwBuf, accepted, tail);
                    }
                    break;
                }
                if (written <= 0) {
                    break;
                }
            }
        } catch {
            // Best-effort startup pre-prime
        }
    }

    bool StopNativeBackendLocked(bool forceStopNative = false) {
        bool wasPathB = activeBackend == ActiveProAudioBackendKind.LibUsbUac2Direct;
        if (forceStopNative || activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
            lock (sinkIoLock) {
                NativeProAudioBridge.Stop();
                activeBackend = ActiveProAudioBackendKind.LegacyAudioTrack;
                PublishBackendSnapshotLocked();
            }
            int safeRate = Math.Max(44100, hwSampleRate >= 44100 ? hwSampleRate : activeSampleRate);
            engine.LiveMicBridge.SetStreamingActive(false, safeRate);
            UpdateLiveOutputLatencySeconds(0.0);
        }
        return wasPathB;
    }

    int WriteBlockZeroGc(int frames, bool applyDuckGain = true) {
        if (!running || disposed || !(engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
            return 0;
        }
        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        float[] srcBuf;
        int totalSamples;
        bool fromCarry;
        if (frames <= 0) {
            if (legacyCarrySamples <= 0) {
                return 0;
            }
            srcBuf = legacyCarryBuffer;
            totalSamples = legacyCarrySamples;
            fromCarry = true;
        } else {
            int safeHwSr = snap.HwSampleRate >= 44100 ? snap.HwSampleRate : Math.Max(44100, snap.ActiveSampleRate);
            int curDspSr = Volatile.Read(ref dspSampleRate);
            int actualDspSr = curDspSr >= 44100 ? curDspSr : ResolveCurrentDspSampleRate();
            int hwFrames = ConvertDspToHardwareRate(floatRenderBuffer, frames, actualDspSr, safeHwSr, out float[] hwBuf);
            if (hwFrames <= 0) {
                return 0;
            }
            if (applyDuckGain || !ReferenceEquals(hwBuf, floatRenderBuffer)) {
                ApplyDuckGainRamp(hwBuf, hwFrames, safeHwSr);
            }
            srcBuf = hwBuf;
            totalSamples = hwFrames * 2;
            fromCarry = false;
        }

        int offset = 0;
        int totalWritten = 0;
        int maxChunkSamples = pcm16FallbackBuffer.Length;
        int errorCode = 0;

        while (offset < totalSamples) {
            if (!running || disposed || !(engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
                break;
            }
            int chunkSamples = Math.Min(totalSamples - offset, maxChunkSamples);
            int w = 0;
            bool skipInactive = false;
            lock (sinkIoLock) {
                if (!running || disposed || !(engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating)) {
                    skipInactive = true;
                } else {
                    AudioTrack track = audioTrack;
                    if (track == null) {
                        errorCode = -1;
                        skipInactive = true;
                    } else if (!allowStoppedPrefill && track.PlayState != PlayState.Playing) {
                        skipInactive = true;
                    } else if (snap.IsFloat32) {
                        w = track.Write(srcBuf, offset, chunkSamples, WriteMode.NonBlocking);
                    } else {
                        // Zero-GC float -> PCM16 fallback using pre-allocated buffer
                        for (int i = 0; i < chunkSamples; i++) {
                            float clamped = Math.Clamp(srcBuf[offset + i], -1f, 1f);
                            pcm16FallbackBuffer[i] = (short)MathF.Round(clamped * 32767f);
                        }
                        w = track.Write(pcm16FallbackBuffer, 0, chunkSamples, WriteMode.NonBlocking);
                    }
                }
            }
            if (skipInactive) {
                break;
            }
            if (w < 0) {
                errorCode = w;
                break;
            }
            if (w == 0) {
                break;
            }
            offset += w;
            totalWritten += w;
            if (w < chunkSamples) {
                break;
            }
        }

        int tapSr = snap.HwSampleRate >= 44100 ? snap.HwSampleRate : (snap.ActiveSampleRate >= 8000 ? snap.ActiveSampleRate : 48000);
        if (totalWritten > 0) {
            DiagnosticFlightRecorderService.TapOutputBlock(srcBuf, 0, totalWritten / 2, tapSr);
        }
        if (errorCode < 0 && totalWritten == 0) {
            return errorCode;
        }

        int remaining = totalSamples - totalWritten;
        if (remaining > 0) {
            if (!fromCarry || totalWritten > 0) {
                int safeCarry = Math.Min(remaining, legacyCarryBuffer.Length);
                Buffer.BlockCopy(srcBuf, totalWritten * sizeof(float), legacyCarryBuffer, 0, safeCarry * sizeof(float));
                legacyCarrySamples = safeCarry;
            }
        } else if (fromCarry) {
            legacyCarrySamples = 0;
        }
        return totalWritten;
    }

    void BuildLegacyAudioTrackLocked(int sampleRate) {
        int resolvedHw = ResolveClosestSupportedRate(sampleRate, lastRouteInfo?.SupportedSampleRates);
        hwSampleRate = resolvedHw;
        activeSampleRate = resolvedHw;
        // On USB DAC / Bluetooth Legacy AudioTrack fallback, AudioTrackPerformanceMode.LowLatency forces a fragile
        // ~10 ms FastTrack pipe that causes severe underruns (73/sec observed on S25U+Scarlett); use Balanced mode!
        bool transportAllowsLowLatTrack = activeTransport != AudioDeviceTransport.UsbDac &&
                                          activeTransport != AudioDeviceTransport.BluetoothA2dp &&
                                          activeTransport != AudioDeviceTransport.BleAudio;
        bool wantLowLatency = lowLatencyMode && transportAllowsLowLatTrack;

        // Attempt 1: Float32 + LowLatency (when enabled & safe for transport)
        if (TryBuildTrack(resolvedHw, useFloat32: true, useLowLatency: wantLowLatency)) {
            FinalizeTrackSetup();
            return;
        }

        // Attempt 2: Float32 + Balanced (some USB/BT HAL drivers reject LowLatency on Float32 or high SR)
        if (wantLowLatency && TryBuildTrack(resolvedHw, useFloat32: true, useLowLatency: false)) {
            FinalizeTrackSetup();
            return;
        }

        // Attempt 3: PCM16 + LowLatency (legacy HAL fallback)
        if (TryBuildTrack(resolvedHw, useFloat32: false, useLowLatency: wantLowLatency)) {
            FinalizeTrackSetup();
            return;
        }

        // Attempt 4: Guaranteed safe PCM16 48 kHz Balanced fallback
        hwSampleRate = 48000;
        activeSampleRate = 48000;
        TryBuildTrack(48000, useFloat32: false, useLowLatency: false);
        FinalizeTrackSetup();
    }

    int ResolveClosestSupportedRate(int requestedRate, int[] primarySupported = null, int[] secondarySupported = null) {
        int clamped = Math.Clamp(requestedRate, 44100, 192000);
        int snapped = SnapToSupportedRateList(clamped, primarySupported);
        if (snapped > 0) {
            return snapped;
        }
        snapped = SnapToSupportedRateList(clamped, secondarySupported);
        if (snapped > 0) {
            return snapped;
        }
        int std = SnapToSupportedRateList(clamped, StandardHighResRates);
        return std > 0 ? std : clamped;
    }

    static int SnapToSupportedRateList(int target, int[] supportedRates) {
        if (supportedRates == null || supportedRates.Length == 0) {
            return 0;
        }
        int bestRate = 0;
        int bestScore = int.MaxValue;
        for (int i = 0; i < supportedRates.Length; i++) {
            int candidate = supportedRates[i];
            if (candidate < 44100 || candidate > 192000) {
                continue;
            }
            if (candidate == target) {
                return candidate;
            }
            int delta = Math.Abs(candidate - target);
            int score = (candidate % target == 0 || target % candidate == 0) ? delta / 2 : delta;
            if (score < bestScore || (score == bestScore && candidate > bestRate)) {
                bestScore = score;
                bestRate = candidate;
            }
        }
        return bestRate;
    }

    bool TryBuildTrack(int sampleRate, bool useFloat32, bool useLowLatency) {
        try {
            AudioEncoding encoding = useFloat32 ? AudioEncoding.PcmFloat : AudioEncoding.Pcm16bit;
            int bytesPerFrame = 2 * (useFloat32 ? sizeof(float) : sizeof(short));
            int burstFrames = useLowLatency ? LowLatencyFramesPerWrite : BalancedFramesPerWrite;

            AudioAttributes attrs = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)
                .SetContentType(AudioContentType.Music)
                .Build();

            AudioFormat format = new AudioFormat.Builder()
                .SetEncoding(encoding)
                .SetChannelMask(ChannelOut.Stereo)
                .SetSampleRate(sampleRate)
                .Build();

            int minBytes = AudioTrack.GetMinBufferSize(sampleRate, ChannelOut.Stereo, encoding);
            if (minBytes <= 0) {
                return false;
            }

            // Guarantee >= 55 ms on USB DAC / Balanced fallback (>= 48 ms on LowLatency music playback) & >= 2x HAL minimum
            int minDurationFrames = (useLowLatency && activeTransport != AudioDeviceTransport.UsbDac)
                ? (int)(sampleRate * 0.048)
                : (int)(sampleRate * 0.055);
            int desiredFrames = Math.Max(burstFrames * (useLowLatency ? 6 : 6), minDurationFrames);
            int desiredBytes = desiredFrames * bytesPerFrame;
            int bufBytes = Math.Max(minBytes * 2, desiredBytes);

            AudioTrack.Builder builder = new AudioTrack.Builder()
                .SetAudioAttributes(attrs)
                .SetAudioFormat(format)
                .SetTransferMode(AudioTrackMode.Stream)
                .SetBufferSizeInBytes(bufBytes);

            if (OperatingSystem.IsAndroidVersionAtLeast(26)) {
                builder.SetPerformanceMode(useLowLatency
                    ? AudioTrackPerformanceMode.LowLatency
                    : AudioTrackPerformanceMode.None);
            }

            AudioTrack built = builder.Build();
            if (built.State != AudioTrackState.Initialized) {
                built.Release();
                built.Dispose();
                return false;
            }

            lock (sinkIoLock) {
                audioTrack = built;
            }
            activeIsFloat32 = useFloat32;
            activeIsLowLatency = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? built.PerformanceMode == AudioTrackPerformanceMode.LowLatency
                : false;
            activeFramesPerWrite = activeIsLowLatency ? LowLatencyFramesPerWrite : BalancedFramesPerWrite;
            activeLegacyBufferFrames = bufBytes / Math.Max(1, bytesPerFrame);
            return true;
        } catch (Exception ex) {
            AppLogger.Warn($"AudioTrack build fallback (SR={sampleRate}, Float32={useFloat32}, LowLat={useLowLatency}): {ex.Message}");
            return false;
        }
    }

    void FinalizeTrackSetup() {
        lock (sinkIoLock) {
            AudioTrack track = audioTrack;
            if (track == null) {
                return;
            }
            try {
                int actualTrackRate = track.SampleRate;
                if (actualTrackRate >= 44100 && actualTrackRate <= 192000) {
                    hwSampleRate = actualTrackRate;
                    activeSampleRate = actualTrackRate;
                }
                Volatile.Write(ref dspSampleRate, ResolveCurrentDspSampleRate());
                if (hwSampleRate != activeRequestedSampleRate) {
                    engine.SetPreferredHardwareSampleRate(hwSampleRate);
                }
                ResetOutputResamplerState();
                audioTrackFramesWritten = 0;
                legacyCarrySamples = 0;
                Volatile.Write(ref cachedHalPeriodSec, QueryAudioManagerHalPeriodSeconds());

                if (usbDacNativeSampleRate && preferredDevice != null && activeTransport == AudioDeviceTransport.UsbDac) {
                    track.SetPreferredDevice(preferredDevice);
                } else {
                    track.SetPreferredDevice(null);
                }
            } catch (Exception ex) {
                AppLogger.Warn($"AudioTrack.SetPreferredDevice skipped: {ex.Message}");
            }
        }

        AppLogger.Info(
            $"AudioTrack ready: {hwSampleRate} Hz (dsp={dspSampleRate} Hz), {(activeIsFloat32 ? "Float32" : "PCM16")}, " +
            $"{(activeIsLowLatency ? "LowLatency" : "Balanced")} ({activeFramesPerWrite}f), " +
            $"Route='{preferredDeviceName}'");
    }

    public void Dispose() {
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            disposed = true;
        }
        engine?.RegisterOutputFlushCallback(null);
        Stop();
        routeFsm.Dispose();
        AudioManager amToUnreg;
        AudioDeviceCallback cbToUnreg;
        lock (lifecycleLock) {
            amToUnreg = audioDeviceCallbackManager;
            cbToUnreg = audioDeviceCallback;
            audioDeviceCallbackManager = null;
            audioDeviceCallback = null;
            audioCallbackHandler = null;
            if (usbManager != null) {
                usbManager.DeviceStateChanged -= OnUsbDeviceStateChanged;
                usbManager.BeforeUsbConnectionClosing -= OnBeforeUsbConnectionClosing;
                usbManager.PreAmpSnapshotChanged -= OnUsbPreAmpSnapshotChanged;
                usbManager = null;
            }
        }
        if (amToUnreg != null && cbToUnreg != null) {
            try {
                amToUnreg.UnregisterAudioDeviceCallback(cbToUnreg);
            } catch {
                // Ignore
            }
        }
        GC.SuppressFinalize(this);
    }
}
