using System.Diagnostics;

using Android.Content;
using Android.Media;
using Android.OS;

using Cavern.ProAudio;

using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using AudioEncoding = Android.Media.Encoding;

namespace CavernizeAndroid.Audio;

/// <summary>
/// Zero-lock, zero-GC Single-Producer Single-Consumer stereo float32 ring/handoff guard
/// with ARM64 acquire/release (<see cref="Volatile"/>) semantics, non-destructive Peek/CommitRead,
/// and PDC fade-in recovery for async ONNX/post-proc gaps.
/// </summary>
public sealed class SpscAudioRingHandoff {
    const int PowerOfTwoFrames = 8192;
    const int FrameMask = PowerOfTwoFrames - 1;
    const int FadeInRampFrames = 32;
    readonly float[] ring = new float[PowerOfTwoFrames * 2];
    long writeFrame;
    long readFrame;
    int fadeInPending;
    int fadeInAppliedFrames;

    public int CapacityFrames => PowerOfTwoFrames - 1;

    public int AvailableReadFrames {
        get {
            long w = Volatile.Read(ref writeFrame);
            long r = Volatile.Read(ref readFrame);
            return (int)Math.Clamp(w - r, 0, CapacityFrames);
        }
    }

    public int AvailableWriteFrames => CapacityFrames - AvailableReadFrames;

    public void Reset() {
        Volatile.Write(ref readFrame, 0);
        Volatile.Write(ref writeFrame, 0);
        fadeInAppliedFrames = 0;
        Volatile.Write(ref fadeInPending, 0);
    }

    public void MarkAsyncGap() {
        if (Volatile.Read(ref fadeInPending) == 0) {
            fadeInAppliedFrames = 0;
            Volatile.Write(ref fadeInPending, 1);
        }
    }

    public int Write(float[] src, int srcFrameOffset, int frameCount) {
        if (src == null || frameCount <= 0) {
            return 0;
        }
        long r = Volatile.Read(ref readFrame);
        long w = Volatile.Read(ref writeFrame);
        int free = (int)Math.Clamp(CapacityFrames - (w - r), 0, CapacityFrames);
        int take = Math.Min(frameCount, free);
        if (take <= 0) {
            return 0;
        }
        for (int i = 0; i < take; i++) {
            int dstIdx = ((int)((w + i) & FrameMask)) * 2;
            int srcIdx = (srcFrameOffset + i) * 2;
            float l = src[srcIdx];
            float rCh = src[srcIdx + 1];
            ring[dstIdx] = float.IsFinite(l) ? l : 0f;
            ring[dstIdx + 1] = float.IsFinite(rCh) ? rCh : 0f;
        }
        Volatile.Write(ref writeFrame, w + take);
        return take;
    }

    /// <summary>
    /// Copies up to <paramref name="maxFrames"/> unread stereo frames into <paramref name="dst"/>
    /// without advancing <c>readFrame</c> or clearing pending async-gap fade-in state.
    /// </summary>
    public int Peek(float[] dst, int maxFrames) {
        if (dst == null || maxFrames <= 0) {
            return 0;
        }
        long w = Volatile.Read(ref writeFrame);
        long r = Volatile.Read(ref readFrame);
        int avail = (int)Math.Clamp(w - r, 0, CapacityFrames);
        int cap = Math.Min(maxFrames, dst.Length / 2);
        int take = Math.Min(cap, avail);
        if (take <= 0) {
            return 0;
        }
        for (int i = 0; i < take; i++) {
            int srcIdx = ((int)((r + i) & FrameMask)) * 2;
            int dstIdx = i * 2;
            dst[dstIdx] = ring[srcIdx];
            dst[dstIdx + 1] = ring[srcIdx + 1];
        }
        if (Volatile.Read(ref fadeInPending) != 0) {
            int startPos = fadeInAppliedFrames;
            int remain = FadeInRampFrames - startPos;
            if (remain > 0) {
                int ramp = Math.Min(remain, take);
                for (int i = 0; i < ramp; i++) {
                    float gain = (startPos + i + 1) / (float)FadeInRampFrames;
                    dst[i * 2] *= gain;
                    dst[i * 2 + 1] *= gain;
                }
            }
        }
        return take;
    }

    /// <summary>Advances the consumer read cursor after hardware accepted <paramref name="committedFrames"/>.</summary>
    public int CommitRead(int committedFrames) {
        if (committedFrames <= 0) {
            return 0;
        }
        long w = Volatile.Read(ref writeFrame);
        long r = Volatile.Read(ref readFrame);
        int avail = (int)Math.Clamp(w - r, 0, CapacityFrames);
        int commit = Math.Min(committedFrames, avail);
        if (commit > 0) {
            Volatile.Write(ref readFrame, r + commit);
        }
        return commit;
    }

    /// <summary>Advances and retires the async-gap fade-in ramp only for frames actually committed to hardware.</summary>
    public void ConsumeFadeInOnCommit(int committedFrames) {
        if (committedFrames <= 0 || Volatile.Read(ref fadeInPending) == 0) {
            return;
        }
        int next = fadeInAppliedFrames + committedFrames;
        if (next >= FadeInRampFrames) {
            fadeInAppliedFrames = 0;
            Volatile.Write(ref fadeInPending, 0);
        } else {
            fadeInAppliedFrames = next;
        }
    }

    public int Read(float[] dst, int maxFrames) {
        int take = Peek(dst, maxFrames);
        if (take > 0) {
            CommitRead(take);
            ConsumeFadeInOnCommit(take);
        }
        return take;
    }
}

/// <summary>
/// Transport configuration, USB/AudioDevice callbacks, fallback studio mic capture, and live diagnostics/telemetry.
/// </summary>
public sealed partial class AndroidAudioOutput {
    /// <summary>
    /// Binds <see cref="UsbProAudioDeviceManager"/> so Path B (<c>libusb-1.0</c> UAC2) can acquire the live
    /// unrooted Android <c>UsbDeviceConnection.FileDescriptor</c> and react to USB hot-plug / permission events.
    /// </summary>
    public void AttachUsbManager(UsbProAudioDeviceManager manager) {
        if (disposed) {
            return;
        }
        UsbProAudioDeviceManager prevMgr;
        bool isHeadphone;
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            prevMgr = usbManager;
            if (prevMgr != null) {
                prevMgr.DeviceStateChanged -= OnUsbDeviceStateChanged;
                prevMgr.BeforeUsbConnectionClosing -= OnBeforeUsbConnectionClosing;
                prevMgr.PreAmpSnapshotChanged -= OnUsbPreAmpSnapshotChanged;
            }
            usbManager = manager;
            if (manager != null) {
                manager.DeviceStateChanged += OnUsbDeviceStateChanged;
                manager.BeforeUsbConnectionClosing += OnBeforeUsbConnectionClosing;
                manager.PreAmpSnapshotChanged += OnUsbPreAmpSnapshotChanged;
            }
            isHeadphone = ComputeIsHeadphoneMonitoringLocked();
            routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
            RequestRebuild(retryNative: true);
        }
        EnsureAudioDeviceCallbackRegistered();
        if (manager != null && !disposed) {
            manager.UpdateHeadphoneMonitoring(isHeadphone);
            manager.UpdateMicSource(ProAudioConfig.MicSource);
        }
        PushEffectivePreAmpSnapshot(manager?.CurrentPreAmpSnapshot);
    }

    void EnsureAudioDeviceCallbackRegistered() {
        try {
            if (disposed || audioDeviceCallback != null) {
                return;
            }
            Context ctx = Android.App.Application.Context;
            if (ctx?.GetSystemService(Context.AudioService) is AudioManager am) {
                Handler h = new(Looper.MainLooper);
                AudioOutputDeviceCallback cb = new(this);
                am.RegisterAudioDeviceCallback(cb, h);
                bool undo = false;
                lock (lifecycleLock) {
                    if (disposed || audioDeviceCallback != null) {
                        undo = true;
                    } else {
                        audioDeviceCallbackManager = am;
                        audioCallbackHandler = h;
                        audioDeviceCallback = cb;
                    }
                }
                if (undo) {
                    try {
                        am.UnregisterAudioDeviceCallback(cb);
                    } catch {
                        // Ignore
                    }
                }
            }
        } catch {
            // Best effort outside Android AudioManager runtime
        }
    }

    sealed class AudioOutputDeviceCallback(AndroidAudioOutput owner) : AudioDeviceCallback {
        public override void OnAudioDevicesRemoved(AudioDeviceInfo[] removedDevices) {
            base.OnAudioDevicesRemoved(removedDevices);
            owner.OnHardwareAudioDevicesRemoved(removedDevices);
        }
    }

    /// <summary>
    /// Applies updated Slot 1 / Slot 4 Pro-Audio Full-Duplex USB settings (Path B / Path A / buffer size / live mic)
    /// and schedules a seamless backend reconfigure if needed.
    /// </summary>
    public void ApplyProAudioConfig(ProAudioDuplexConfig config) {
        if (disposed) {
            return;
        }
        ProAudioDuplexConfig clean = (config ?? ProAudioDuplexConfig.Default).Sanitize();
        UsbProAudioDeviceManager mgr;
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            bool needRestart =
                proAudioConfig.Enabled != clean.Enabled ||
                proAudioConfig.PreferredPath != clean.PreferredPath ||
                proAudioConfig.BufferFrames != clean.BufferFrames ||
                proAudioConfig.LockedSampleRateHz != clean.LockedSampleRateHz ||
                proAudioConfig.LiveMicEnabled != clean.LiveMicEnabled ||
                proAudioConfig.MicSource != clean.MicSource ||
                (proAudioConfig.MicRouting == LiveMicRoutingMode.Off) != (clean.MicRouting == LiveMicRoutingMode.Off);

            proAudioConfig = clean;
            if (clean.MicSource == ProAudioMicSource.PhoneMic) {
                // Eliminate sticky USB InId (e.g. InId=705) whenever PhoneMic is selected
                AudioDeviceType curInType = lastRouteInfo?.NativeInputDevice?.Type ?? AudioDeviceType.Unknown;
                if (curInType != AudioDeviceType.BuiltinMic) {
                    preferredInputDeviceId = 0;
                }
            }
            engine.ApplyProAudioConfig(clean);

            // Sync hardware sample rate cleanly, clearing any stale lock when returning to Auto (0)
            int nextPreferredRate = ComputePreferredHardwareSampleRateLocked(clean, lastRouteInfo);
            engine.SetPreferredHardwareSampleRate(nextPreferredRate);

            if (needRestart) {
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
            mgr = usbManager;
        }
        mgr?.UpdateMicSource(clean.MicSource);
        PushEffectivePreAmpSnapshot(mgr?.CurrentPreAmpSnapshot);
        PublishProAudioDiagnostics();
    }

    /// <summary>
    /// Updates the active Android output &amp; input device metadata (from <see cref="AudioDeviceProfileManager"/>)
    /// to negotiate USB DAC native sample rates, <see cref="AudioTrack.SetPreferredDevice"/>, and Path A AAudio device IDs.
    /// </summary>
    public void UpdateOutputRoute(AudioDeviceRouteInfo routeInfo) {
        if (disposed || routeInfo == null) {
            return;
        }
        UsbProAudioDeviceManager mgr;
        bool isHeadphone;
        bool changed;
        lock (lifecycleLock) {
            if (disposed) {
                return;
            }
            AudioDeviceInfo nextPreferred = routeInfo.Transport == AudioDeviceTransport.UsbDac ? routeInfo.NativeDevice : null;
            bool forcePhoneMic = routeInfo.MicSource == ProAudioMicSource.PhoneMic ||
                                 proAudioConfig.MicSource == ProAudioMicSource.PhoneMic;
            int nextInId;
            if (forcePhoneMic) {
                bool isBuiltinIn = routeInfo.NativeInputDevice != null &&
                                   routeInfo.NativeInputDevice.Type == AudioDeviceType.BuiltinMic;
                nextInId = isBuiltinIn ? routeInfo.InputDeviceId : 0;
            } else {
                nextInId = routeInfo.InputDeviceId;
            }
            bool deviceChanged = !string.Equals(preferredDeviceName, routeInfo.DisplayName, StringComparison.Ordinal) ||
                                 activeTransport != routeInfo.Transport ||
                                 preferredOutputDeviceId != routeInfo.OutputDeviceId ||
                                 preferredInputDeviceId != nextInId ||
                                 lastRouteInfo?.MicSource != routeInfo.MicSource ||
                                 !ReferenceEquals(preferredDevice, nextPreferred);
            lastRouteInfo = routeInfo;
            preferredDevice = nextPreferred;
            activeTransport = routeInfo.Transport;
            preferredDeviceName = routeInfo.DisplayName ?? string.Empty;
            preferredOutputDeviceId = routeInfo.OutputDeviceId;
            preferredInputDeviceId = nextInId;

            int negotiatedRate = ComputePreferredHardwareSampleRateLocked(proAudioConfig, routeInfo);
            engine.SetPreferredHardwareSampleRate(negotiatedRate);

            if (deviceChanged) {
                routeFsm.AdvanceEpoch(AudioRouteFsmState.Debouncing);
                RequestRebuild(retryNative: true);
            }
            changed = deviceChanged;
            isHeadphone = ComputeIsHeadphoneMonitoringLocked();
            mgr = usbManager;
        }
        mgr?.UpdateHeadphoneMonitoring(isHeadphone);
        PushEffectivePreAmpSnapshot(mgr?.CurrentPreAmpSnapshot);
        if (changed) {
            PublishProAudioDiagnostics();
        }
    }

    void OnUsbPreAmpSnapshotChanged(HardwarePreAmpStateSnapshot snapshot) {
        PushEffectivePreAmpSnapshot(snapshot);
    }

    void RequestRebuild(bool retryNative) {
        if (retryNative) {
            nativeFallbackLatched = false;
            nativeRetryRequested = true;
            consecutiveRapidNativeDisconnects = 0;
            suppressAAudioDuplexOnce = false;
        }
        trackRebuildRequested = true;
    }

    /// <summary>
    /// Negotiates the closest supported USB DAC sample rate (44.1..192 kHz) for the current track when USB DAC mode is active.
    /// </summary>
    int NegotiatePreferredUsbSampleRate(AudioDeviceRouteInfo routeInfo) {
        if (routeInfo.Transport != AudioDeviceTransport.UsbDac) {
            // Non-USB routes (Speaker, Wired 3.5mm, Bluetooth) share Android HAL 48 kHz clock to avoid 44.1<->48k AAudio teardowns
            return 48000;
        }
        if (!usbDacNativeSampleRate) {
            return 48000;
        }
        int[] supported = routeInfo.SupportedSampleRates;
        if (supported == null || supported.Length == 0) {
            return 0; // HAL accepts arbitrary stream rate directly
        }

        int desired = engine.HeadphoneVirtualizer
            ? (Cavern.Virtualizer.VirtualizerFilter.FilterSampleRate > 0 ? Cavern.Virtualizer.VirtualizerFilter.FilterSampleRate : 48000)
            : Math.Clamp(engine.OutputSampleRate, 44100, 192000);
        int bestRate = 0;
        int bestDelta = int.MaxValue;
        for (int i = 0; i < supported.Length; i++) {
            int rate = supported[i];
            if (rate < 44100 || rate > 192000) {
                continue;
            }
            if (rate == desired) {
                return rate;
            }
            int delta = Math.Abs(rate - desired);
            // Prefer exact integer multiples (e.g. 48 -> 96 kHz, 44.1 -> 88.2 kHz)
            if (desired > 0 && (rate % desired == 0 || desired % rate == 0)) {
                delta /= 2;
            }
            if (delta < bestDelta) {
                bestDelta = delta;
                bestRate = rate;
            }
        }
        return bestRate;
    }

    /// <summary>
    /// Current hardware/capture sample rate used by active Pro-Audio or fallback mic capture streams.
    /// </summary>
    public int ActiveCaptureSampleRate {
        get {
            lock (lifecycleLock) {
                if (fallbackMicOwnsStreamingFlag && activeFallbackMicSampleRate >= 44100) {
                    return activeFallbackMicSampleRate;
                }
                int rate = hwSampleRate >= 44100 ? hwSampleRate : activeSampleRate;
                return rate >= 44100 ? rate : 48000;
            }
        }
    }

    /// <summary>
    /// Ensures live microphone PCM is actively captured into <see cref="RealtimePlayerEngine.LiveMicBridge"/>
    /// during Studio vocal performance recording, using Path A/B duplex when active or a zero-GC managed
    /// <see cref="AudioRecord"/> fallback when running on <see cref="ActiveProAudioBackendKind.LegacyAudioTrack"/>.
    /// </summary>
    public bool EnsureStudioRecordingCapture(bool active, int? requestedSampleRate = null) {
        if (!active) {
            StopFallbackMicCapture();
            return true;
        }
        if (engine.LiveMicBridge.IsActive) {
            return true;
        }
        return StartFallbackMicCapture(requestedSampleRate);
    }

    bool StartFallbackMicCapture(int? requestedSampleRate = null) {
        ProAudioMicSource micSource;
        AudioDeviceRouteInfo routeSnap;
        int targetSr;
        int bridgeDefaultSr;
        lock (lifecycleLock) {
            if (fallbackMicRunning ||
                (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack && engine.LiveMicBridge.IsActive)) {
                return true;
            }
            micSource = proAudioConfig.MicSource;
            routeSnap = lastRouteInfo;
            int curDspSr = Volatile.Read(ref dspSampleRate);
            bridgeDefaultSr = curDspSr >= 44100
                ? curDspSr
                : (hwSampleRate >= 44100 ? hwSampleRate : (activeSampleRate >= 44100 ? activeSampleRate : 48000));
            targetSr = (requestedSampleRate.HasValue && requestedSampleRate.Value >= 44100 && requestedSampleRate.Value <= 192000)
                ? requestedSampleRate.Value
                : bridgeDefaultSr;
        }

        // Resolve preferred Android input outside lifecycleLock so PhoneMic never hijacks USB capture
        AudioDeviceInfo preferredInput = routeSnap != null && routeSnap.MicSource == micSource
            ? routeSnap.NativeInputDevice
            : null;
        if (preferredInput == null) {
            try {
                if (Android.App.Application.Context?.GetSystemService(Android.Content.Context.AudioService) is AudioManager am) {
                    AudioDeviceInfo[] inputs = am.GetDevices(GetDevicesTargets.Inputs);
                    preferredInput = AudioDeviceProfileManager.SelectBestInputDevice(
                        inputs,
                        routeSnap?.Transport ?? AudioDeviceTransport.Unknown,
                        routeSnap?.DisplayName ?? string.Empty,
                        micSource);
                }
            } catch {
                // Ignore outside Android context
            }
        }

        lock (lifecycleLock) {
            if (fallbackMicRunning ||
                (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack && engine.LiveMicBridge.IsActive)) {
                return true;
            }
            int[] candidateRates = targetSr == 48000
                ? [48000, 44100]
                : (targetSr == 44100 ? [44100, 48000] : [targetSr, 48000, 44100]);

            Exception lastEx = null;
            for (int rIdx = 0; rIdx < candidateRates.Length; rIdx++) {
                int sr = candidateRates[rIdx];
                AudioRecord rec = null;
                try {
                    int minBytes = AudioRecord.GetMinBufferSize(sr, ChannelIn.Mono, AudioEncoding.Pcm16bit);
                    if (minBytes <= 0) {
                        continue;
                    }
                    int bufBytes = Math.Max(minBytes * 2, fallbackMicPcm16.Length * sizeof(short) * 2);
                    rec = new AudioRecord(AudioSource.Mic, sr, ChannelIn.Mono, AudioEncoding.Pcm16bit, bufBytes);
                    if (rec.State != State.Initialized) {
                        DisposeAudioRecordSafely(rec);
                        rec = null;
                        continue;
                    }
                    if (preferredInput != null) {
                        rec.SetPreferredDevice(preferredInput);
                    }
                    rec.StartRecording();
                    if (rec.RecordingState != RecordState.Recording) {
                        DisposeAudioRecordSafely(rec);
                        rec = null;
                        continue;
                    }

                    int bridgeRate = requestedSampleRate.HasValue ? targetSr : bridgeDefaultSr;
                    if (bridgeRate < 44100 || bridgeRate > 192000) {
                        bridgeRate = sr;
                    }
                    fallbackMicResampler.Reset();
                    fallbackMicInputBalance = 0.0;
                    fallbackMicPendingIn = 0;
                    fallbackMicLastSrcRate = sr;
                    fallbackMicLastDstRate = bridgeRate;

                    fallbackMicRecord = rec;
                    activeFallbackMicSampleRate = sr;
                    fallbackMicRunning = true;
                    fallbackMicOwnsStreamingFlag = true;
                    engine.LiveMicBridge.SetStreamingActive(true, bridgeRate);
                    Thread recThread = new(() => FallbackMicCaptureLoop(rec, sr, bridgeRate)) {
                        Name = "CavernizeStudioMicRec",
                        IsBackground = true,
                        Priority = System.Threading.ThreadPriority.AboveNormal
                    };
                    fallbackMicThread = recThread;
                    recThread.Start();
                    AppLogger.Info($"W48 Studio fallback AudioRecord started @ {fallbackMicLastSrcRate} Hz mono (bridge={fallbackMicLastDstRate} Hz, MicSource={micSource}).");
                    return true;
                } catch (Exception ex) {
                    lastEx = ex;
                    DisposeAudioRecordSafely(rec);
                    fallbackMicThread = null;
                    fallbackMicRecord = null;
                    fallbackMicRunning = false;
                    if (fallbackMicOwnsStreamingFlag) {
                        fallbackMicOwnsStreamingFlag = false;
                        engine.LiveMicBridge.SetStreamingActive(false, Math.Max(44100, hwSampleRate > 0 ? hwSampleRate : activeSampleRate));
                    }
                    activeFallbackMicSampleRate = 0;
                }
            }
            if (lastEx != null) {
                AppLogger.Warn($"W48 StartFallbackMicCapture failed: {lastEx.Message}");
            }
            return false;
        }
    }

    static void DisposeAudioRecordSafely(AudioRecord rec) {
        if (rec == null) {
            return;
        }
        try { rec.Stop(); } catch { }
        try { rec.Release(); } catch { }
        try { rec.Dispose(); } catch { }
    }

    void FallbackMicCaptureLoop(AudioRecord rec, int srcRate, int bridgeRate) {
        const float InvShort = 1f / 32768f;
        int consecutiveErrors = 0;
        double stepRatio = srcRate > 0 && bridgeRate > 0 ? srcRate / (double)bridgeRate : 1.0;
        bool needResample = srcRate > 0 && bridgeRate > 0 && srcRate != bridgeRate;
        try {
            while (fallbackMicRunning) {
                int maxCapture = Math.Max(1, fallbackMicFloat.Length - fallbackMicPendingIn);
                int read = rec.Read(fallbackMicPcm16, 0, maxCapture);
                if (read > 0) {
                    consecutiveErrors = 0;
                    if (!fallbackMicRunning) {
                        break;
                    }
                    for (int i = 0; i < read; i++) {
                        fallbackMicFloat[fallbackMicPendingIn + i] = fallbackMicPcm16[i] * InvShort;
                    }
                    if (!needResample) {
                        int totalMono = fallbackMicPendingIn + read;
                        fallbackMicPendingIn = 0;
                        engine.LiveMicBridge.PushCapturedInterleaved(fallbackMicFloat, 0, totalMono, 1);
                    } else {
                        int totalIn = fallbackMicPendingIn + read;
                        fallbackMicInputBalance += read;
                        int outSamples = Math.Clamp((int)Math.Floor(fallbackMicInputBalance / stepRatio + 1e-9), 0, fallbackMicResampled.Length);
                        if (outSamples > 0) {
                            fallbackMicResampler.Process(fallbackMicFloat, totalIn, fallbackMicResampled, outSamples, stepRatio);
                            fallbackMicPendingIn = 0;
                            fallbackMicInputBalance = Math.Max(0.0, fallbackMicInputBalance - outSamples * stepRatio);
                            engine.LiveMicBridge.PushCapturedInterleaved(fallbackMicResampled, 0, outSamples, 1);
                        } else {
                            fallbackMicPendingIn = totalIn;
                        }
                    }
                } else if (read == (int)TrackStatus.ErrorDeadObject || read == (int)TrackStatus.ErrorInvalidOperation) {
                    break;
                } else if (read < 0) {
                    if (++consecutiveErrors > 16) {
                        break;
                    }
                    Thread.Sleep(8);
                } else {
                    Thread.Sleep(4);
                }
            }
        } catch {
            // Exit cleanly on stop/dispose
        } finally {
            DisposeAudioRecordSafely(rec);
        }
    }

    void StopFallbackMicCapture() {
        Thread toJoin;
        AudioRecord recToStop;
        lock (lifecycleLock) {
            fallbackMicRunning = false;
            toJoin = fallbackMicThread;
            fallbackMicThread = null;
            recToStop = fallbackMicRecord;
            fallbackMicRecord = null;
        }
        if (recToStop != null) {
            try { recToStop.Stop(); } catch { }
        }
        if (toJoin != null && toJoin.IsAlive && toJoin != Thread.CurrentThread) {
            toJoin.Join(1000);
        } else if (recToStop != null && toJoin == null) {
            DisposeAudioRecordSafely(recToStop);
        }
        lock (lifecycleLock) {
            StopFallbackMicCaptureLocked();
        }
    }

    void StopFallbackMicCaptureLocked() {
        fallbackMicRunning = false;
        activeFallbackMicSampleRate = 0;
        fallbackMicRecord = null;
        if (fallbackMicOwnsStreamingFlag) {
            fallbackMicOwnsStreamingFlag = false;
            int rate = hwSampleRate >= 44100 ? hwSampleRate : (activeSampleRate >= 44100 ? activeSampleRate : 48000);
            engine.LiveMicBridge.SetStreamingActive(false, rate);
        }
    }

    void HandleNativeStreamDisconnect(string reason) {
        long uptimeMs = System.Environment.TickCount64 - lastNativeStartTickMs;
        bool wasPathA = activeBackend == ActiveProAudioBackendKind.AAudioOboeFullDuplex;
        bool wasPathB = activeBackend == ActiveProAudioBackendKind.LibUsbUac2Direct;
        if (uptimeMs < 1500) {
            consecutiveRapidNativeDisconnects++;
        } else {
            consecutiveRapidNativeDisconnects = 1;
        }

        if (consecutiveRapidNativeDisconnects >= 3) {
            if (wasPathA && !suppressAAudioDuplexOnce && proAudioConfig.LiveMicEnabled && proAudioConfig.MicRouting != LiveMicRoutingMode.Off) {
                // Built-in/HAL full-duplex AAudio rejected stream repeatedly; retry AAudio output-only once before AudioTrack
                suppressAAudioDuplexOnce = true;
                AppLogger.Warn($"Pro-Audio Path A disconnected rapidly ({reason}, streak={consecutiveRapidNativeDisconnects}); retrying AAudio output-only.");
                trackRebuildRequested = true;
                Thread.Sleep(180);
                return;
            }
            AppLogger.Warn($"Pro-Audio native backend disconnected repeatedly ({reason}, streak={consecutiveRapidNativeDisconnects}); falling back to AudioTrack until route/config changes.");
            nativeFallbackLatched = true;
            trackRebuildRequested = true;
            if (!wasPathB) {
                Thread.Sleep(120);
            }
            return;
        }

        AppLogger.Warn($"Pro-Audio native backend reported disconnect ({reason}, streak={consecutiveRapidNativeDisconnects}); triggering auto-recovery.");
        trackRebuildRequested = true;
        if (wasPathB && (!NativeProAudioBridge.TryGetStatus(out NativeProAudioStatus st) || st.ActiveBackend == NativeProAudioBridge.BackendNone)) {
            return;
        }
        Thread.Sleep(consecutiveRapidNativeDisconnects == 1 ? 150 : 320);
    }

    static (int outId, int inId, string inputLabel) ResolveNativeEndpointIdsOutsideLock(
        ProAudioDuplexConfig cfg,
        AudioDeviceRouteInfo routeSnap,
        int curOutId,
        int curInId,
        bool needInput,
        bool usbAttached) {
        int outId = curOutId;
        int inId = cfg.MicSource == ProAudioMicSource.PhoneMic
            ? (routeSnap?.NativeInputDevice?.Type == AudioDeviceType.BuiltinMic ? routeSnap.NativeInputDevice.Id : 0)
            : curInId;
        string inLabel = routeSnap?.InputDisplayName ?? string.Empty;
        try {
            if (Android.App.Application.Context?.GetSystemService(Android.Content.Context.AudioService) is AudioManager am) {
                bool staleRouteInput = routeSnap == null || routeSnap.MicSource != cfg.MicSource || inId == 0;
                if (needInput && (staleRouteInput ||
                    (cfg.MicSource == ProAudioMicSource.PhoneMic &&
                     routeSnap?.NativeInputDevice != null &&
                     (routeSnap.NativeInputDevice.Type == AudioDeviceType.UsbDevice ||
                      routeSnap.NativeInputDevice.Type == AudioDeviceType.UsbHeadset)))) {
                    AudioDeviceInfo[] inputs = am.GetDevices(GetDevicesTargets.Inputs);
                    AudioDeviceInfo bestIn = AudioDeviceProfileManager.SelectBestInputDevice(
                        inputs,
                        routeSnap?.Transport ?? AudioDeviceTransport.Unknown,
                        routeSnap?.DisplayName ?? string.Empty,
                        cfg.MicSource);
                    if (bestIn != null) {
                        inId = bestIn.Id;
                        string rawName = bestIn.ProductName?.ToString()?.Trim() ?? string.Empty;
                        inLabel = bestIn.Type == AudioDeviceType.BuiltinMic &&
                                  (string.IsNullOrEmpty(rawName) || rawName.Equals("Android", StringComparison.OrdinalIgnoreCase))
                            ? "Phone Mic"
                            : rawName;
                    } else if (cfg.MicSource == ProAudioMicSource.PhoneMic) {
                        inId = 0;
                        inLabel = "Phone Mic";
                    }
                }
                if (outId == 0 && (routeSnap?.Transport == AudioDeviceTransport.UsbDac || usbAttached)) {
                    AudioDeviceInfo[] outputs = am.GetDevices(GetDevicesTargets.Outputs);
                    for (int i = 0; i < outputs.Length; i++) {
                        AudioDeviceInfo dev = outputs[i];
                        if (dev != null && dev.IsSink &&
                            (dev.Type == AudioDeviceType.UsbDevice || dev.Type == AudioDeviceType.UsbHeadset)) {
                            outId = dev.Id;
                            break;
                        }
                    }
                }
            }
        } catch {
            // Ignore outside Android audio manager context
        }
        return (outId, inId, inLabel);
    }

    bool ComputeIsHeadphoneMonitoringLocked() {
        if (activeBackend == ActiveProAudioBackendKind.LibUsbUac2Direct) {
            return true;
        }
        if (lastRouteInfo != null && lastRouteInfo.IsHeadphoneRoute) {
            return true;
        }
        return activeTransport == AudioDeviceTransport.UsbDac ||
               activeTransport == AudioDeviceTransport.WiredJack ||
               activeTransport == AudioDeviceTransport.BluetoothA2dp ||
               activeTransport == AudioDeviceTransport.BleAudio;
    }

    void PushEffectivePreAmpSnapshot(HardwarePreAmpStateSnapshot sourceSnap = null) {
        HardwarePreAmpStateSnapshot baseSnap = sourceSnap;
        if (baseSnap == null) {
            UsbProAudioDeviceManager mgr;
            lock (lifecycleLock) {
                mgr = usbManager;
            }
            baseSnap = mgr?.CurrentPreAmpSnapshot ?? HardwarePreAmpStateSnapshot.Empty;
        }
        bool isHeadphone;
        ProAudioMicSource micSource;
        lock (lifecycleLock) {
            isHeadphone = ComputeIsHeadphoneMonitoringLocked();
            micSource = proAudioConfig.MicSource;
        }
        HardwarePreAmpStateSnapshot merged = baseSnap.With(
            isHeadphoneMonitoring: isHeadphone,
            micSource: (int)micSource);
        engine.LiveMicBridge.UpdateHardwarePreAmpSnapshot(merged);
    }

    void PublishDiagnostics(UsbProAudioDeviceSnapshot usbSnapOverride = null, bool forceEmit = true) {
        if (disposed) {
            return;
        }
        ActiveProAudioBackendKind backendSnap;
        AudioDeviceTransport transportSnap;
        string prefDevName;
        bool usbNativeSrSnap;
        AudioDeviceInfo prefDevRef;
        int framesPerWriteSnap;
        int fallbackSrSnap;
        bool activeFloatSnap;
        bool activeLowLatSnap;
        UsbProAudioDeviceManager mgrSnap;
        lock (lifecycleLock) {
            backendSnap = activeBackend;
            transportSnap = activeTransport;
            prefDevName = preferredDeviceName;
            usbNativeSrSnap = usbDacNativeSampleRate;
            prefDevRef = preferredDevice;
            framesPerWriteSnap = activeFramesPerWrite;
            fallbackSrSnap = hwSampleRate >= 44100 ? hwSampleRate : Math.Max(44100, activeSampleRate);
            activeFloatSnap = activeIsFloat32;
            activeLowLatSnap = activeIsLowLatency;
            mgrSnap = usbManager;
        }

        if (backendSnap != ActiveProAudioBackendKind.LegacyAudioTrack &&
            NativeProAudioBridge.TryGetStatus(out NativeProAudioStatus nativeStatus)) {
            int sr = nativeStatus.SampleRate >= 44100 ? nativeStatus.SampleRate : fallbackSrSnap;
            if (nativeStatus.BufferFrames >= 64) {
                Volatile.Write(ref activeHalBurstFrames, nativeStatus.BufferFrames);
            }
            double hwLatSec = ComputeNativeHardwareLatencySeconds(nativeStatus, sr);
            Volatile.Write(ref cachedNativeHardwareLatencySec, hwLatSec);
            int curBuffered = NativeProAudioBridge.GetPlaybackBufferedFrames();
            double totalLatSec = (curBuffered / (double)sr) + hwLatSec;
            UpdateLiveOutputLatencySeconds(totalLatSec);
            float latencyMs = (float)(totalLatSec * 1000.0);
            UsbProAudioDeviceSnapshot usbSnap = usbSnapOverride ?? mgrSnap?.CurrentSnapshot;
            string devName = (backendSnap == ActiveProAudioBackendKind.LibUsbUac2Direct && usbSnap != null && !string.IsNullOrEmpty(usbSnap.DisplayName))
                ? usbSnap.DisplayName
                : prefDevName;

            AudioOutputDiagnostics diag = new() {
                SampleRate = sr,
                IsFloat32 = nativeStatus.BitDepth >= 24,
                IsLowLatency = true,
                IsUsbDacPreferred = backendSnap == ActiveProAudioBackendKind.LibUsbUac2Direct ||
                                    (usbNativeSrSnap && transportSnap == AudioDeviceTransport.UsbDac),
                DeviceName = devName,
                FramesPerBurst = nativeStatus.BufferFrames > 0 ? nativeStatus.BufferFrames : framesPerWriteSnap,
                EstimatedLatencyMs = latencyMs,
                UnderrunCount = nativeStatus.OutputXRuns
            };

            bool emitDiag = false;
            lock (diagLock) {
                if (nativeStatus.OutputXRuns > lastObservedNativeXRuns) {
                    int xrunDelta = Math.Clamp(nativeStatus.OutputXRuns - lastObservedNativeXRuns, 1, 4);
                    lastObservedNativeXRuns = nativeStatus.OutputXRuns;
                    int curBurst = Volatile.Read(ref activeHalBurstFrames);
                    int step = Math.Max(curBurst * 2, sr / 60) * xrunDelta;
                    adaptiveWatermarkBoostFrames = Math.Min(adaptiveWatermarkBoostFrames + step, (int)(sr * 0.048));
                }
                Diagnostics = diag;
                engine.SceneHub.AudioDiagnostics = diag;
                if (forceEmit || !hasPublishedDiag || HasAudioDiagChanged(lastPublishedDiag, diag)) {
                    hasPublishedDiag = true;
                    lastPublishedDiag = diag;
                    emitDiag = true;
                }
            }
            if (emitDiag) {
                DiagnosticsUpdated?.Invoke(diag);
            }
            PublishProAudioDiagnostics(nativeStatus, usbSnap, forceEmit: forceEmit);
            return;
        }

        bool trackAlive = false;
        int bufFrames = 0;
        int underruns = 0;
        lock (sinkIoLock) {
            AudioTrack track = audioTrack;
            if (track != null) {
                trackAlive = true;
                try {
                    bufFrames = track.BufferSizeInFrames;
                    underruns = track.UnderrunCount;
                    _ = track.GetTimestamp(audioTimestamp);
                } catch {
                    bufFrames = 0;
                }
            }
        }

        if (trackAlive) {
            int sr = fallbackSrSnap;
            float bufferMs = bufFrames > 0
                ? bufFrames * 1000f / sr
                : framesPerWriteSnap * 2000f / sr;
            float transportBaseMs = GetTransportBaseLatencyMs();

            float estimatedLatencyMs = Math.Clamp(bufferMs * 0.65f + transportBaseMs, 8f, 120f);
            double liveLatMs = LiveOutputLatencySeconds * 1000.0;
            if (liveLatMs > 0.5) {
                estimatedLatencyMs = (float)liveLatMs;
            }
            AudioOutputDiagnostics diag = new() {
                SampleRate = sr,
                IsFloat32 = activeFloatSnap,
                IsLowLatency = activeLowLatSnap,
                IsUsbDacPreferred = usbNativeSrSnap && prefDevRef != null && transportSnap == AudioDeviceTransport.UsbDac,
                DeviceName = prefDevName,
                FramesPerBurst = framesPerWriteSnap,
                EstimatedLatencyMs = estimatedLatencyMs,
                UnderrunCount = underruns
            };

            bool emitDiag = false;
            lock (diagLock) {
                Diagnostics = diag;
                engine.SceneHub.AudioDiagnostics = diag;
                if (forceEmit || !hasPublishedDiag || HasAudioDiagChanged(lastPublishedDiag, diag)) {
                    hasPublishedDiag = true;
                    lastPublishedDiag = diag;
                    emitDiag = true;
                }
            }
            if (emitDiag) {
                DiagnosticsUpdated?.Invoke(diag);
            }
        }

        PublishProAudioDiagnostics(usbSnapOverride: usbSnapOverride, forceEmit: forceEmit);
    }

    static bool HasAudioDiagChanged(AudioOutputDiagnostics a, AudioOutputDiagnostics b) =>
        a.SampleRate != b.SampleRate ||
        a.IsFloat32 != b.IsFloat32 ||
        a.IsLowLatency != b.IsLowLatency ||
        a.IsUsbDacPreferred != b.IsUsbDacPreferred ||
        a.FramesPerBurst != b.FramesPerBurst ||
        a.UnderrunCount != b.UnderrunCount ||
        !string.Equals(a.DeviceName, b.DeviceName, StringComparison.Ordinal) ||
        MathF.Abs(a.EstimatedLatencyMs - b.EstimatedLatencyMs) >= 2.0f;

    /// <summary>
    /// Live legacy <see cref="AudioTrack.UnderrunCount"/> (API &gt;= 24); returns 0 when native Path A/B is active
    /// so native AAudio/UAC2 XRuns are never double-counted as AudioTrack underruns.
    /// </summary>
    public int LastAudioTrackUnderrunCount {
        get {
            AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
            if (snap.Backend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                return 0;
            }
            if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack) {
                return 0;
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(24)) {
                if (Monitor.TryEnter(sinkIoLock, 2)) {
                    try {
                        AudioTrack track = audioTrack;
                        if (track != null) {
                            return track.UnderrunCount;
                        }
                    } catch {
                        // Fall through to cached diagnostics
                    } finally {
                        Monitor.Exit(sinkIoLock);
                    }
                }
            }
            if (!running || (!engine.IsPlaying && !engine.IsLiveMonitoringOrCalibrating)) {
                return 0;
            }
            lock (diagLock) {
                return Diagnostics.UnderrunCount;
            }
        }
    }

    void PublishProAudioDiagnostics(
        NativeProAudioStatus? nativeStatus = null,
        UsbProAudioDeviceSnapshot usbSnapOverride = null,
        bool forceEmit = true) {
        if (disposed) {
            return;
        }
        ActiveProAudioBackendKind backendSnap;
        ProAudioDuplexConfig cfgSnap;
        AudioDeviceRouteInfo routeSnap;
        AudioDeviceTransport transportSnap;
        string prefDevName;
        string resolvedInSnap;
        string statusNoteSnap;
        int srSnap;
        bool floatSnap;
        int framesPerWriteSnap;
        UsbProAudioDeviceManager mgrSnap;
        lock (lifecycleLock) {
            backendSnap = activeBackend;
            cfgSnap = proAudioConfig;
            routeSnap = lastRouteInfo;
            transportSnap = activeTransport;
            prefDevName = preferredDeviceName;
            resolvedInSnap = resolvedInputSourceName;
            statusNoteSnap = lastProAudioStatusNote;
            srSnap = hwSampleRate >= 44100 ? hwSampleRate : Math.Max(44100, activeSampleRate);
            floatSnap = activeIsFloat32;
            framesPerWriteSnap = activeFramesPerWrite;
            mgrSnap = usbManager;
        }

        UsbProAudioDeviceSnapshot usbSnap = usbSnapOverride ?? mgrSnap?.CurrentSnapshot;
        bool hasNative = nativeStatus.HasValue;
        NativeProAudioStatus st = nativeStatus ?? default;

        string syncModeText = st.SyncMode switch {
            1 => "Async Explicit Feedback (16.16)",
            2 => "Async Implicit Feedback",
            3 => "Adaptive USB Clock",
            _ => backendSnap == ActiveProAudioBackendKind.AAudioOboeFullDuplex
                ? (st.IsExclusive != 0 ? "AAudio EXCLUSIVE MMAP" : "AAudio Shared Low-Latency")
                : "AudioTrack Stream"
        };

        float calibratedMs = cfgSnap.CalibratedRoundTripMs;
        bool isCalibrated = calibratedMs > 0.1f;
        bool isFullDuplex = hasNative ? st.IsFullDuplex != 0 : engine.LiveMicBridge.IsActive;
        ProAudioMicSource micSource = cfgSnap.MicSource;
        string usbDisp = usbSnap?.DisplayName ?? string.Empty;

        bool nativeLibLoaded = NativeProAudioBridge.IsAvailable;
        bool usbDetected = usbSnap?.IsAttached ?? false;
        bool usbPerm = usbSnap?.HasPermission ?? false;
        bool isExclusive = hasNative && st.IsExclusive != 0;
        string devName = !string.IsNullOrEmpty(usbDisp) ? usbDisp : prefDevName;
        int vendorId = usbSnap?.VendorId ?? 0;
        int productId = usbSnap?.ProductId ?? 0;
        ScarlettGeneration scarlettGen = usbSnap?.ScarlettGeneration ?? ScarlettGeneration.None;
        int outSr = hasNative && st.SampleRate >= 44100 ? st.SampleRate : srSnap;
        int bitDepth = hasNative && st.BitDepth > 0 ? st.BitDepth : (floatSnap ? 32 : 16);
        int bufFrames = hasNative && st.BufferFrames > 0 ? st.BufferFrames : framesPerWriteSnap;
        float driftPpm = hasNative ? st.AsyncDriftPpm : 0f;
        int inXRuns = hasNative ? st.InputXRuns : 0;
        float micRms = isFullDuplex ? engine.LiveMicBridge.RmsDbfs : -96f;
        float micPeak = isFullDuplex ? engine.LiveMicBridge.PeakDbfs : -96f;

        ProAudioDuplexDiagnostics paDiag;
        lock (diagLock) {
            float rttMs = isCalibrated
                ? calibratedMs
                : (hasNative && st.EstimatedRttMs > 0.1f ? st.EstimatedRttMs : Diagnostics.EstimatedLatencyMs * 2f);
            int outXRuns = hasNative ? st.OutputXRuns : Diagnostics.UnderrunCount;

            if (!string.Equals(cachedUsbLabelSource, usbDisp, StringComparison.Ordinal)) {
                cachedUsbLabelSource = usbDisp;
                cachedUsbMicLabelText = !string.IsNullOrEmpty(usbDisp) ? $"{usbDisp} (USB UAC2)" : "USB Interface Mic (UAC2)";
                cachedUsbOutLabelText = !string.IsNullOrEmpty(usbDisp) ? $"{usbDisp} (USB UAC2)" : "USB DAC Headphones (UAC2)";
            }

            string activeInputLabel;
            if (backendSnap == ActiveProAudioBackendKind.LibUsbUac2Direct && isFullDuplex) {
                activeInputLabel = cachedUsbMicLabelText;
            } else if (!string.IsNullOrEmpty(resolvedInSnap)) {
                activeInputLabel = resolvedInSnap;
            } else if (!string.IsNullOrEmpty(routeSnap?.InputDisplayName)) {
                activeInputLabel = routeSnap.InputDisplayName;
            } else {
                activeInputLabel = micSource == ProAudioMicSource.UsbInterfaceMic
                    ? "USB Interface Mic"
                    : (micSource == ProAudioMicSource.Auto ? "Auto Mic" : "Phone Mic");
            }

            string headphoneOutputLabel;
            if (backendSnap == ActiveProAudioBackendKind.LibUsbUac2Direct) {
                headphoneOutputLabel = cachedUsbOutLabelText;
            } else if (routeSnap != null && routeSnap.IsHeadphoneRoute) {
                if (!ReferenceEquals(cachedHeadphoneLabelRoute, routeSnap)) {
                    cachedHeadphoneLabelRoute = routeSnap;
                    cachedHeadphoneLabelText = $"{routeSnap.DisplayName} ({routeSnap.Transport})";
                }
                headphoneOutputLabel = cachedHeadphoneLabelText;
            } else if (transportSnap == AudioDeviceTransport.BuiltinSpeaker) {
                headphoneOutputLabel = "Built-in Speaker";
            } else {
                headphoneOutputLabel = !string.IsNullOrEmpty(prefDevName) ? prefDevName : "Default Output";
            }

            ProAudioDuplexDiagnostics prev = lastPublishedProAudioDiag;
            if (!forceEmit && prev != null &&
                prev.ActiveBackend == backendSnap &&
                prev.NativeLibraryLoaded == nativeLibLoaded &&
                prev.UsbInterfaceDetected == usbDetected &&
                prev.UsbPermissionGranted == usbPerm &&
                prev.IsFullDuplexActive == isFullDuplex &&
                prev.IsExclusiveHardwareBypass == isExclusive &&
                prev.VendorId == vendorId &&
                prev.ProductId == productId &&
                prev.ScarlettGeneration == scarlettGen &&
                prev.SampleRate == outSr &&
                prev.BitDepth == bitDepth &&
                prev.BufferFrames == bufFrames &&
                prev.IsLatencyCalibrated == isCalibrated &&
                prev.OutputXRuns == outXRuns &&
                prev.InputXRuns == inXRuns &&
                prev.MicSource == micSource &&
                MathF.Abs(prev.RoundTripLatencyMs - rttMs) < 2.0f &&
                MathF.Abs(prev.AsyncClockDriftPpm - driftPpm) < 1.0f &&
                (!isFullDuplex || (MathF.Abs(prev.MicRmsDbfs - micRms) < 0.5f && MathF.Abs(prev.MicPeakDbfs - micPeak) < 0.5f)) &&
                string.Equals(prev.DeviceName, devName, StringComparison.Ordinal) &&
                string.Equals(prev.ClockSyncMode, syncModeText, StringComparison.Ordinal) &&
                string.Equals(prev.ActiveInputSource, activeInputLabel, StringComparison.Ordinal) &&
                string.Equals(prev.HeadphoneOutputMode, headphoneOutputLabel, StringComparison.Ordinal) &&
                string.Equals(prev.StatusNote, statusNoteSnap, StringComparison.Ordinal)) {
                return;
            }

            paDiag = new() {
                ActiveBackend = backendSnap,
                NativeLibraryLoaded = nativeLibLoaded,
                UsbInterfaceDetected = usbDetected,
                UsbPermissionGranted = usbPerm,
                IsFullDuplexActive = isFullDuplex,
                IsExclusiveHardwareBypass = isExclusive,
                DeviceName = devName,
                VendorId = vendorId,
                ProductId = productId,
                ScarlettGeneration = scarlettGen,
                SampleRate = outSr,
                BitDepth = bitDepth,
                BufferFrames = bufFrames,
                ClockSyncMode = syncModeText,
                AsyncClockDriftPpm = driftPpm,
                RoundTripLatencyMs = rttMs,
                IsLatencyCalibrated = isCalibrated,
                OutputXRuns = outXRuns,
                InputXRuns = inXRuns,
                MicRmsDbfs = micRms,
                MicPeakDbfs = micPeak,
                MicSource = micSource,
                ActiveInputSource = activeInputLabel,
                HeadphoneOutputMode = headphoneOutputLabel,
                StatusNote = statusNoteSnap
            };

            lastPublishedProAudioDiag = paDiag;
            ProAudioDiagnostics = paDiag;
            engine.SceneHub.ProAudioDiagnostics = paDiag;
        }
        ProAudioDiagnosticsUpdated?.Invoke(paDiag);
    }

    int ComputePreferredHardwareSampleRateLocked(ProAudioDuplexConfig cfg, AudioDeviceRouteInfo routeInfo) {
        if (engine.HeadphoneVirtualizer) {
            return routeInfo != null ? NegotiatePreferredUsbSampleRate(routeInfo) : 48000;
        }
        return cfg.LockedSampleRateHz > 0
            ? cfg.LockedSampleRateHz
            : (routeInfo != null ? NegotiatePreferredUsbSampleRate(routeInfo) : 0);
    }

    void SyncPreferredHardwareRateForCurrentMode() {
        lock (lifecycleLock) {
            int nextRate = ComputePreferredHardwareSampleRateLocked(proAudioConfig, lastRouteInfo);
            engine.SetPreferredHardwareSampleRate(nextRate);
            RequestRebuild(retryNative: false);
        }
    }

    void UpdateLiveOutputLatencySeconds(double seconds) {
        double clamped = double.IsFinite(seconds) && seconds > 0.0 ? Math.Clamp(seconds, 0.0, 2.0) : 0.0;
        Volatile.Write(ref liveOutputLatencySeconds, clamped);
        engine.OutputPipelineLatencySeconds = clamped;
    }

    double ComputeNativeHardwareLatencySeconds(NativeProAudioStatus st, int sr) {
        int safeSr = Math.Max(44100, sr);
        float calibratedMs = proAudioConfig.CalibratedRoundTripMs;
        if (st.IsFullDuplex != 0 && calibratedMs > 0.1f) {
            return calibratedMs * 0.0005;
        }
        double hwMs;
        if (st.EstimatedRttMs > 0.1f) {
            hwMs = st.IsFullDuplex != 0 ? st.EstimatedRttMs * 0.5 : st.EstimatedRttMs;
        } else {
            int burst = st.BufferFrames > 0 ? st.BufferFrames : activeFramesPerWrite;
            hwMs = Math.Clamp(burst * 2000.0 / safeSr, 2.5, 40.0);
        }
        if (activeBackend == ActiveProAudioBackendKind.AAudioOboeFullDuplex && st.IsExclusive == 0) {
            if (activeTransport == AudioDeviceTransport.BluetoothA2dp) {
                hwMs = Math.Max(hwMs, 65.0);
            } else if (activeTransport == AudioDeviceTransport.BleAudio) {
                hwMs = Math.Max(hwMs, 32.0);
            }
        }
        return hwMs * 0.001;
    }

    float GetTransportBaseLatencyMs() => activeTransport switch {
        AudioDeviceTransport.UsbDac => activeIsLowLatency ? 6f : 14f,
        AudioDeviceTransport.WiredJack => activeIsLowLatency ? 8f : 16f,
        AudioDeviceTransport.BleAudio => 32f,
        AudioDeviceTransport.BluetoothA2dp => 65f,
        AudioDeviceTransport.HdmiOrLineOut => 24f,
        _ => activeIsLowLatency ? 12f : 22f
    };

    double QueryAudioManagerHalPeriodSeconds() {
        try {
            if (Android.App.Application.Context?.GetSystemService(Android.Content.Context.AudioService) is AudioManager am) {
                string srStr = am.GetProperty(AudioManager.PropertyOutputSampleRate);
                string fpbStr = am.GetProperty(AudioManager.PropertyOutputFramesPerBuffer);
                if (int.TryParse(srStr, out int amSr) && amSr >= 44100 &&
                    int.TryParse(fpbStr, out int amFpb) && amFpb > 0) {
                    return amFpb / (double)amSr;
                }
            }
        } catch {
            // Ignore outside Android audio manager context
        }
        return 0.0;
    }

    void ExecuteLegacyTrackFlush() {
        lock (sinkIoLock) {
            AudioTrack track = audioTrack;
            if (track == null) {
                audioTrackFramesWritten = 0;
                legacyCarrySamples = 0;
                return;
            }
            try {
                if (track.PlayState == PlayState.Playing) {
                    track.Pause();
                }
                track.Flush();
            } catch {
                // Ignore transient AudioTrack flush exceptions
            }
            audioTrackFramesWritten = 0;
            legacyCarrySamples = 0;
        }
    }

    void UpdateLegacyTrackLiveLatency(AudioTrack track) {
        if (track == null) {
            return;
        }
        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        int sr = Math.Max(44100, snap.HwSampleRate >= 44100 ? snap.HwSampleRate : snap.ActiveSampleRate);
        long maxTrackBufFrames = snap.FramesPerWrite * 4L;
        double trackBufSec = 0.0;
        bool gotTimestamp = false;
        long tsFramePosition = 0;
        long tsNanoTime = 0;
        long framesWrittenSnap;

        lock (sinkIoLock) {
            if (!ReferenceEquals(track, audioTrack)) {
                return;
            }
            framesWrittenSnap = audioTrackFramesWritten;
            try {
                int bufFrames = track.BufferSizeInFrames;
                if (bufFrames > 0) {
                    maxTrackBufFrames = bufFrames;
                }
                long headPos = (uint)track.PlaybackHeadPosition;
                if (framesWrittenSnap >= headPos) {
                    long queued = Math.Clamp(framesWrittenSnap - headPos, 0L, maxTrackBufFrames);
                    trackBufSec = queued / (double)sr;
                }
            } catch {
                trackBufSec = snap.FramesPerWrite / (double)sr;
            }

            try {
                if (track.GetTimestamp(audioTimestamp) && audioTimestamp.FramePosition > 0) {
                    gotTimestamp = true;
                    tsFramePosition = audioTimestamp.FramePosition;
                    tsNanoTime = audioTimestamp.NanoTime;
                }
            } catch {
                // Fall back to PlaybackHeadPosition + AudioManager/transport estimate
            }
        }

        double halPeriodSec = Volatile.Read(ref cachedHalPeriodSec);
        double transportFloorSec = GetTransportBaseLatencyMs() * 0.001;
        double fallbackSec = trackBufSec + Math.Max(halPeriodSec, transportFloorSec);
        double measuredSec = fallbackSec;

        if (gotTimestamp) {
            double ageSec = (Java.Lang.JavaSystem.NanoTime() - tsNanoTime) * 1e-9;
            if (ageSec >= 0.0 && ageSec <= 0.5) {
                double tsLatencySec = (framesWrittenSnap - tsFramePosition) / (double)sr - ageSec;
                if (tsLatencySec >= 0.0 && tsLatencySec <= 0.75) {
                    double btFloor = (activeTransport == AudioDeviceTransport.BluetoothA2dp ||
                                      activeTransport == AudioDeviceTransport.BleAudio)
                        ? transportFloorSec * 0.5
                        : 0.0;
                    measuredSec = Math.Max(tsLatencySec, Math.Max(trackBufSec, btFloor));
                }
            }
        }

        UpdateLiveOutputLatencySeconds(measuredSec);
    }

    void ReleaseTrack() {
        AudioTrack toDispose = Interlocked.Exchange(ref audioTrack, null);
        if (toDispose != null) {
            try {
                // Stop outside sinkIoLock first so any native AudioTrack I/O unblocks before sinkIoLock barrier & Dispose
                toDispose.Stop();
            } catch {
                // Ignore
            }
        }
        lock (sinkIoLock) {
            audioTrackFramesWritten = 0;
            legacyCarrySamples = 0;
        }
        if (toDispose != null) {
            try {
                toDispose.Release();
                toDispose.Dispose();
            } catch {
                // Ignore
            }
        }
        UpdateLiveOutputLatencySeconds(0.0);
    }

    // ==================== W60.1 ZERO-ALLOC 4-SITE RT AUDIO HEADROOM TELEMETRY ====================
    const int RtHeadroomRingCapacity = 256;
    readonly object rtMetricsLock = new();
    readonly double[] rtBlockMsRing = new double[RtHeadroomRingCapacity];
    readonly double[] rtCpuPctRing = new double[RtHeadroomRingCapacity];
    readonly long[] rtSiteBlockCounts = new long[4]; // 0=LegacyPreFill, 1=LegacySteady, 2=NativeDuplexPump, 3=NativePreFill
    readonly double[] rtSiteMaxCpuPct = new double[4];
    int rtRingWriteIdx;
    int rtRingCount;
    long rtTotalRenderedBlocks;
    long rtTotalRenderedFrames;
    long rtZeroFrameStarveCount;
    long rtGcGen0DuringRender;
    long rtGcGen1DuringRender;
    long rtGcGen2DuringRender;
    double rtMaxBlockMs;
    double rtMaxCpuPct;
    double rtRenderLockContentionMaxMs;
    double rtRenderLockContentionTotalMs;

    /// <summary>
    /// Zero-allocation RT block timing wrapper across all 4 <see cref="RealtimePlayerEngine.RenderNextInterleavedBlock"/> sites.
    /// Computes exact per-block CPU load from <c>renderedFrames / sampleRate</c> (never dividing by <c>BufferFrames</c>)
    /// and counts decoder starvation (<c>zeroFrameStarveCount</c>), contention stalls, and RT GC pauses.
    /// </summary>
    int RenderBlockInstrumented(int requestedFrames, int siteIndex) {
        int gc0Before = GC.CollectionCount(0);
        int gc1Before = GC.CollectionCount(1);
        int gc2Before = GC.CollectionCount(2);
        long t0 = Stopwatch.GetTimestamp();
        int rendered = engine.RenderNextInterleavedBlock(floatRenderBuffer, requestedFrames);
        long t1 = Stopwatch.GetTimestamp();
        double elapsedMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        if (!double.IsFinite(elapsedMs) || elapsedMs < 0.0) {
            elapsedMs = 0.0;
        }
        int dGc0 = Math.Max(0, GC.CollectionCount(0) - gc0Before);
        int dGc1 = Math.Max(0, GC.CollectionCount(1) - gc1Before);
        int dGc2 = Math.Max(0, GC.CollectionCount(2) - gc2Before);

        bool activeStream = engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating;
        double trueLockWaitMs = engine.LastRenderLockWaitMs;
        if (!double.IsFinite(trueLockWaitMs) || trueLockWaitMs < 0.0) {
            trueLockWaitMs = 0.0;
        }
        if (rendered <= 0) {
            if (activeStream) {
                lock (rtMetricsLock) {
                    rtZeroFrameStarveCount++;
                    if (trueLockWaitMs > 0.0) {
                        rtRenderLockContentionTotalMs += trueLockWaitMs;
                        if (trueLockWaitMs > rtRenderLockContentionMaxMs) {
                            rtRenderLockContentionMaxMs = trueLockWaitMs;
                        }
                    }
                    rtGcGen0DuringRender += dGc0;
                    rtGcGen1DuringRender += dGc1;
                    rtGcGen2DuringRender += dGc2;
                }
            }
            return rendered;
        }

        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        int curDspSr = Volatile.Read(ref dspSampleRate);
        int sr = Math.Max(44100, engine.OutputSampleRate >= 44100 ? engine.OutputSampleRate : (curDspSr >= 44100 ? curDspSr : snap.ActiveSampleRate));
        double blockBudgetMs = (rendered * 1000.0) / sr;
        double cpuPct = blockBudgetMs > 0.001 ? Math.Min(1000.0, (elapsedMs / blockBudgetMs) * 100.0) : 0.0;
        double contentionMs = trueLockWaitMs;
        int safeSite = Math.Clamp(siteIndex, 0, 3);

        lock (rtMetricsLock) {
            rtBlockMsRing[rtRingWriteIdx] = elapsedMs;
            rtCpuPctRing[rtRingWriteIdx] = cpuPct;
            rtRingWriteIdx = (rtRingWriteIdx + 1) & (RtHeadroomRingCapacity - 1);
            if (rtRingCount < RtHeadroomRingCapacity) {
                rtRingCount++;
            }
            rtTotalRenderedBlocks++;
            rtTotalRenderedFrames += rendered;
            rtSiteBlockCounts[safeSite]++;
            if (cpuPct > rtSiteMaxCpuPct[safeSite]) {
                rtSiteMaxCpuPct[safeSite] = cpuPct;
            }
            if (elapsedMs > rtMaxBlockMs) {
                rtMaxBlockMs = elapsedMs;
            }
            if (cpuPct > rtMaxCpuPct) {
                rtMaxCpuPct = cpuPct;
            }
            if (contentionMs > 0.0) {
                rtRenderLockContentionTotalMs += contentionMs;
                if (contentionMs > rtRenderLockContentionMaxMs) {
                    rtRenderLockContentionMaxMs = contentionMs;
                }
            }
            rtGcGen0DuringRender += dGc0;
            rtGcGen1DuringRender += dGc1;
            rtGcGen2DuringRender += dGc2;
        }
        return rendered;
    }

    /// <summary>Resets the rolling 4-site RT audio headroom measurement window.</summary>
    public void ResetRtAudioHeadroomWindow() {
        lock (rtMetricsLock) {
            Array.Clear(rtBlockMsRing, 0, rtBlockMsRing.Length);
            Array.Clear(rtCpuPctRing, 0, rtCpuPctRing.Length);
            Array.Clear(rtSiteBlockCounts, 0, rtSiteBlockCounts.Length);
            Array.Clear(rtSiteMaxCpuPct, 0, rtSiteMaxCpuPct.Length);
            rtRingWriteIdx = 0;
            rtRingCount = 0;
            rtTotalRenderedBlocks = 0;
            rtTotalRenderedFrames = 0;
            rtZeroFrameStarveCount = 0;
            rtGcGen0DuringRender = 0;
            rtGcGen1DuringRender = 0;
            rtGcGen2DuringRender = 0;
            rtMaxBlockMs = 0.0;
            rtMaxCpuPct = 0.0;
            rtRenderLockContentionMaxMs = 0.0;
            rtRenderLockContentionTotalMs = 0.0;
        }
    }

    /// <summary>Builds a point-in-time snapshot of true per-block RT audio CPU%, starvation, contention, and RT GC counts.</summary>
    public object BuildRtAudioHeadroomSnapshot() {
        double[] blockCopy;
        double[] cpuCopy;
        long[] siteCounts = new long[4];
        double[] siteMaxCpu = new double[4];
        long totalBlocks;
        long totalFrames;
        long starveCount;
        long gc0;
        long gc1;
        long gc2;
        double maxBlockMs;
        double maxCpuPct;
        double contentionMaxMs;
        double contentionTotalMs;

        lock (rtMetricsLock) {
            blockCopy = new double[rtRingCount];
            cpuCopy = new double[rtRingCount];
            Array.Copy(rtBlockMsRing, blockCopy, rtRingCount);
            Array.Copy(rtCpuPctRing, cpuCopy, rtRingCount);
            Array.Copy(rtSiteBlockCounts, siteCounts, 4);
            Array.Copy(rtSiteMaxCpuPct, siteMaxCpu, 4);
            totalBlocks = rtTotalRenderedBlocks;
            totalFrames = rtTotalRenderedFrames;
            starveCount = rtZeroFrameStarveCount;
            gc0 = rtGcGen0DuringRender;
            gc1 = rtGcGen1DuringRender;
            gc2 = rtGcGen2DuringRender;
            maxBlockMs = rtMaxBlockMs;
            maxCpuPct = rtMaxCpuPct;
            contentionMaxMs = rtRenderLockContentionMaxMs;
            contentionTotalMs = rtRenderLockContentionTotalMs;
        }

        Array.Sort(blockCopy);
        Array.Sort(cpuCopy);
        static double Pct(double[] arr, double q) {
            if (arr.Length == 0) {
                return 0.0;
            }
            int idx = (int)Math.Floor((arr.Length - 1) * Math.Clamp(q, 0.0, 1.0));
            return arr[Math.Clamp(idx, 0, arr.Length - 1)];
        }

        double blockP50 = Pct(blockCopy, 0.50);
        double blockP95 = Pct(blockCopy, 0.95);
        double cpuP50 = Pct(cpuCopy, 0.50);
        double cpuP95 = Pct(cpuCopy, 0.95);
        long rtGcTotal = gc0 + gc1 + gc2;

        AudioBackendSnapshot snap = Volatile.Read(ref backendSnapshot);
        return new {
            sampleRate = Math.Max(44100, snap.HwSampleRate >= 44100 ? snap.HwSampleRate : snap.ActiveSampleRate),
            isPlaying = engine.IsPlaying,
            ringCount = blockCopy.Length,
            ringCapacity = RtHeadroomRingCapacity,
            totalRenderedBlocks = totalBlocks,
            totalRenderedFrames = totalFrames,
            blockP50Ms = Math.Round(blockP50, 3),
            blockP95Ms = Math.Round(blockP95, 3),
            blockMaxMs = Math.Round(maxBlockMs, 3),
            cpuP50Pct = Math.Round(cpuP50, 2),
            cpuP95Pct = Math.Round(cpuP95, 2),
            cpuMaxPct = Math.Round(maxCpuPct, 2),
            zeroFrameStarveCount = starveCount,
            renderLockContentionMs = Math.Round(contentionMaxMs, 3),
            renderLockContentionTotalMs = Math.Round(contentionTotalMs, 3),
            rtGcCount = rtGcTotal,
            rtGcGen0 = gc0,
            rtGcGen1 = gc1,
            rtGcGen2 = gc2,
            sites = new {
                legacyPreFill = new { blocks = siteCounts[0], maxCpuPct = Math.Round(siteMaxCpu[0], 2) },
                legacySteady = new { blocks = siteCounts[1], maxCpuPct = Math.Round(siteMaxCpu[1], 2) },
                nativeDuplexPump = new { blocks = siteCounts[2], maxCpuPct = Math.Round(siteMaxCpu[2], 2) },
                nativePreFill = new { blocks = siteCounts[3], maxCpuPct = Math.Round(siteMaxCpu[3], 2) }
            }
        };
    }
}
