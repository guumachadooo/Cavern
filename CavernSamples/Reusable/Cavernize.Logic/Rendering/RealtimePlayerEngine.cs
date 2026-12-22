using System.Diagnostics;
using System.Numerics;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Channels;
using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Renderers;
using Cavern.Listeners;
using Cavern.Neural;
using Cavern.Spatial;
using Cavern.Utilities;
using Cavern.Virtualizer;
using Cavern.VocalChain;
using Cavern.Waveforms;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.Spatial.Adapters;

namespace Cavernize.Logic.Rendering;

/// <summary>
/// Real-time 3D spatial audio playback engine for <see cref="CavernizeTrack"/> with interactive room position,
/// listener head rotation, HRTF headphone virtualization, distance simulation, per-source solo/mute,
/// and the unified 6-slot spatial pipeline backbone (<see cref="SceneHub"/>).
/// </summary>
public sealed partial class RealtimePlayerEngine : IDisposable {
    const int updateRate = 256;
    const int framesPerChunk = 4; // 1024 samples per render block (~21.3 ms at 48 kHz)
    const int crossfadeFrames = 1536; // ~32 ms at 48 kHz for clickless equal-power transitions

    readonly object renderLock = new();

    // Unified 6-slot backbone & stage processors
    readonly SpatialSceneHub sceneHub = new();
    readonly PoseSeqlock poseSeqlock = new();
    readonly ManualHeadTrackerProvider manualHeadTracker = new();
    readonly ParametricUpmixerStageProcessor parametricUpmixerStage = new(new UpmixingSettings(true));
    readonly NeuralStemStageProcessor neuralStemStage = new();
    readonly LgsrStageProcessor lgsrStage = new();
    readonly VocalMixMatchStageProcessor vocalMixMatchStage = new();
    readonly CavernVirtualizerRendererAdapter virtualizerRenderer = new();
    readonly AutoEqPostProcessingStage autoEqPostStage = new();
    readonly HptfNotchPostProcessingStage hptfNotchPostStage = new();
    readonly FilterStudioPostProcessingStage filterStudioPostStage = new();
    readonly Iso226LoudnessPostProcessingStage iso226PostStage = new();
    readonly Bs1770LoudnessPostProcessingStage bs1770PostStage = new();
    readonly SpatialDialogPostProcessingStage spatialDialogPostStage = new();
    readonly TransauralXtcPostProcessingStage transauralXtcPostStage = new();
    readonly NormalizerPostProcessingAdapter limiterPostStage = new(true);
    readonly TruePeakLimiterPostProcessingStage truePeakLimiterPostStage = new();
    readonly LiveMicrophoneBridge liveMicBridge = new();
    readonly SpatialSceneFrame activeSceneFrame = new();

    // Zero-GC sub-block staging buffer enabling exact 64-frame / 128-frame Path B/A pro-audio bursts
    // over Cavern's 256-sample spatial update rate without stalls or allocations.
    readonly float[] subBlockStaging = new float[updateRate * 2];
    int subBlockReadOffset;
    volatile int subBlockAvailableFrames;

    volatile CavernizeTrack currentTrack;
    UpmixingSettings upmixingSettings = new(true);
    RenderingSettings renderingSettings = new();
    readonly ListenerContext listenerContext = new();
    Listener listener;

    /// <summary>
    /// Isolated <see cref="Cavern.ListenerContext"/> owned by this playback engine instance.
    /// </summary>
    public ListenerContext ListenerContext => listenerContext;
    bool virtualizerInitialized;
    int appliedProfileVersion = -1;

    // Clickless crossfade state (prevents pops/clicks on profile switch, toggle, seek, filter change, or variant hot-swap)
    readonly float[] lastOutputRing = new float[crossfadeFrames * 2];
    int lastOutputRingWrite;
    bool hasRenderedAudio;
    bool hasMeasuredLiveSourceRms;
    readonly float[] fadeOutSnapshot = new float[crossfadeFrames * 2];
    readonly float[] forwardTailScratch = new float[updateRate * 2];
    int crossfadeRemaining;
    int crossfadeTotal;
    int crossfadeHoldFrames;
    long lastSourceMaskHash;
    bool lastDynamicCeilingState;
    Source[] cachedActiveSources = Array.Empty<Source>();
    float[] cachedBaseSourceVolumes = Array.Empty<float>();
    float[] xrayLpLowStates = Array.Empty<float>();
    float[] xrayLpMidStates = Array.Empty<float>();
    readonly float[][] earCandyBufsScratch = new float[EarCandySpectralDetector.MaxSlots][];
    readonly Vector3[] earCandyPosScratch = new Vector3[EarCandySpectralDetector.MaxSlots];
    readonly bool[] earCandySkipScratch = new bool[EarCandySpectralDetector.MaxSlots];
    LyricSpatialResponseFx lastBlockLyricFx = LyricSpatialResponseFx.Neutral;
    TrackSourceItem[] matchedSourceItemsScratch = Array.Empty<TrackSourceItem>();
    bool[] usedSourceItemsScratch = Array.Empty<bool>();
    Source[] liveNeuralSources = Array.Empty<Source>();
    NeuralStemRole[] liveNeuralSourceRoles = Array.Empty<NeuralStemRole>();
    bool hasDiscreteLiveVocalSource;
    volatile bool isRenderingLiveNeuralSources;
    bool choreoPositionsApplied;
    NeuralSeparatedTrack cachedHybridTrack;
    float[][] cachedHybrid714Buses;
    float cachedHybridEffect = float.NaN;
    int hybrid714BuildCount;
    long pipelineConfigGen;
    int lohCompactPending;
    int seekReconfiguringCount;
    volatile bool isDisposed;
    ProgressiveNeuralStemUpdater progressiveNeuralUpdater;
    readonly CompositePreHrtfBusProcessor compositePreHrtfBus = new();
    int activeNativeSampleRateRequest;
    PhysicalExternalizationConfig externalizationConfig = PhysicalExternalizationConfig.Default;
    HrtfPersonalizationConfig personalizationConfig = HrtfPersonalizationConfig.Default;
    PsychoacousticLoudnessConfig loudnessConfig = PsychoacousticLoudnessConfig.Default;
    ProAudioDuplexConfig proAudioConfig = ProAudioDuplexConfig.Default;
    bool lastExternalizationBrirState;
    Vector3 lastExternalizationEnvSize;

    // Zero-GC Studio recorded performance take preview state
    readonly float[] previewVocalScratch = new float[updateRate * framesPerChunk * 2];
    volatile PerformanceRecordingTake previewPerformanceTake;
    volatile bool isPreviewingRecordedPerformance;

    sealed class StatefulLr4Crossover {
        readonly double a1, a2, lpB0, lpB1, lpB2, hpB0, hpB1, hpB2;
        double lp1x1, lp1x2, lp1y1, lp1y2;
        double lp2x1, lp2x2, lp2y1, lp2y2;
        double hp1x1, hp1x2, hp1y1, hp1y2;
        double hp2x1, hp2x2, hp2y1, hp2y2;

        public StatefulLr4Crossover(int sampleRate, float cutoffHz) {
            double safeSr = Math.Max(8000, sampleRate);
            double fc = Math.Clamp(cutoffHz, 40.0, Math.Min(250.0, safeSr * 0.25));
            double w0 = 2.0 * Math.PI * fc / safeSr;
            double cosW = Math.Cos(w0);
            double sinW = Math.Sin(w0);
            double alpha = sinW / (2.0 * 0.7071067811865476);
            double a0 = 1.0 + alpha;
            a1 = (-2.0 * cosW) / a0;
            a2 = (1.0 - alpha) / a0;
            lpB0 = ((1.0 - cosW) * 0.5) / a0;
            lpB1 = (1.0 - cosW) / a0;
            lpB2 = lpB0;
            hpB0 = ((1.0 + cosW) * 0.5) / a0;
            hpB1 = -(1.0 + cosW) / a0;
            hpB2 = hpB0;
        }

        public void ProcessRange(float[] src, int start, int end, float[] highPassDst, float[] lowPassDst) {
            for (int i = start; i < end; i++) {
                double x = src[i];
                if (!double.IsFinite(x)) x = 0.0;

                double l1 = lpB0 * x + lpB1 * lp1x1 + lpB2 * lp1x2 - a1 * lp1y1 - a2 * lp1y2;
                lp1x2 = lp1x1; lp1x1 = x; lp1y2 = lp1y1; lp1y1 = l1;
                double l2 = lpB0 * l1 + lpB1 * lp2x1 + lpB2 * lp2x2 - a1 * lp2y1 - a2 * lp2y2;
                lp2x2 = lp2x1; lp2x1 = l1; lp2y2 = lp2y1; lp2y1 = l2;
                lowPassDst[i] = (float)l2;

                double h1 = hpB0 * x + hpB1 * hp1x1 + hpB2 * hp1x2 - a1 * hp1y1 - a2 * hp1y2;
                hp1x2 = hp1x1; hp1x1 = x; hp1y2 = hp1y1; hp1y1 = h1;
                double h2 = hpB0 * h1 + hpB1 * hp2x1 + hpB2 * hp2x2 - a1 * hp2y1 - a2 * hp2y2;
                hp2x2 = hp2x1; hp2x1 = h1; hp2y2 = hp2y1; hp2y1 = h2;
                highPassDst[i] = (float)h2;
            }
        }
    }

    sealed class ProgressiveNeuralStemUpdater {
        const float InvSqrt2 = 0.70710678f;

        public NeuralSeparatedTrack Track { get; }
        public int WrittenSamples { get; private set; }
        readonly float[] sharedLfeDst;
        readonly List<(StereoStemBuffer Stem, float[] MonoDst, float[] TempMono, float[] TempLp, StatefulLr4Crossover BassLr4, float LfeWeight)> monoJobs = [];
        readonly List<(StereoStemBuffer Stem, float[] HpL, float[] HpR, float[] LpL, float[] LpR, StatefulLr4Crossover Lr4L, StatefulLr4Crossover Lr4R, float LfeWeight)> stereoLfeJobs = [];

        public ProgressiveNeuralStemUpdater(NeuralSeparatedTrack track, float[] sharedLfeBuffer = null) {
            Track = track;
            sharedLfeDst = sharedLfeBuffer;
        }

        public void AddMonoJob(StereoStemBuffer stem, float[] monoDst, StatefulLr4Crossover bassLr4 = null, float lfeWeight = 1f) {
            float[] tempMono = bassLr4 != null ? new float[stem.Length] : null;
            float[] tempLp = bassLr4 != null ? new float[stem.Length] : null;
            monoJobs.Add((stem, monoDst, tempMono, tempLp, bassLr4, lfeWeight));
        }

        public void AddStereoLfeJob(StereoStemBuffer stem, float[] hpL, float[] hpR, int sampleRate, float lfeWeight = 0.5f) {
            stereoLfeJobs.Add((
                stem,
                hpL,
                hpR,
                new float[stem.Length],
                new float[stem.Length],
                new StatefulLr4Crossover(sampleRate, 120f),
                new StatefulLr4Crossover(sampleRate, 120f),
                lfeWeight));
        }

        public void AdvanceTo(int targetSamples) {
            int limit = Math.Min(targetSamples, Track.TotalSampleCount);
            if (limit <= WrittenSamples) {
                return;
            }
            int start = WrittenSamples;
            if (sharedLfeDst != null) {
                int clearEnd = Math.Min(limit, sharedLfeDst.Length);
                if (clearEnd > start) {
                    Array.Clear(sharedLfeDst, start, clearEnd - start);
                }
            }

            for (int j = 0; j < monoJobs.Count; j++) {
                var job = monoJobs[j];
                int end = Math.Min(limit, job.Stem.Length);
                if (end <= start) continue;

                float[] srcL = job.Stem.Left;
                float[] srcR = job.Stem.Right;
                if (job.BassLr4 != null && sharedLfeDst != null && job.TempMono != null && job.TempLp != null) {
                    for (int n = start; n < end; n++) {
                        job.TempMono[n] = (srcL[n] + srcR[n]) * InvSqrt2;
                    }
                    job.BassLr4.ProcessRange(job.TempMono, start, end, job.MonoDst, job.TempLp);
                    int lfeEnd = Math.Min(end, sharedLfeDst.Length);
                    float w = job.LfeWeight;
                    for (int n = start; n < lfeEnd; n++) {
                        sharedLfeDst[n] += job.TempLp[n] * w;
                    }
                } else {
                    for (int n = start; n < end; n++) {
                        job.MonoDst[n] = (srcL[n] + srcR[n]) * InvSqrt2;
                    }
                }
            }

            for (int j = 0; j < stereoLfeJobs.Count; j++) {
                var job = stereoLfeJobs[j];
                int end = Math.Min(limit, job.Stem.Length);
                if (end <= start) continue;

                job.Lr4L.ProcessRange(job.Stem.Left, start, end, job.HpL, job.LpL);
                job.Lr4R.ProcessRange(job.Stem.Right, start, end, job.HpR, job.LpR);
                if (sharedLfeDst != null) {
                    int lfeEnd = Math.Min(end, sharedLfeDst.Length);
                    float w = job.LfeWeight;
                    for (int n = start; n < lfeEnd; n++) {
                        sharedLfeDst[n] += (job.LpL[n] + job.LpR[n]) * w;
                    }
                }
            }

            WrittenSamples = limit;
        }
    }

    sealed class CompositePreHrtfBusProcessor : IPreHrtfBusProcessor {
        public IPreHrtfBusProcessor First;
        public IPreHrtfBusProcessor Second;

        public void ProcessPreHrtfBus(
            float[][] virtualChannels,
            VirtualChannel[] channelLayout,
            int channelCount,
            int blockSize,
            int sampleRate) {
            First?.ProcessPreHrtfBus(virtualChannels, channelLayout, channelCount, blockSize, sampleRate);
            Second?.ProcessPreHrtfBus(virtualChannels, channelLayout, channelCount, blockSize, sampleRate);
        }
    }

    /// <summary>
    /// Creates a real-time spatial audio engine wired with Slot 1–6 processors.
    /// </summary>
    public RealtimePlayerEngine() {
        sceneHub.BindHeadTracker(manualHeadTracker);
        sceneHub.BindRenderer(virtualizerRenderer);
        sceneHub.BindLiveMicrophone(liveMicBridge);
        sceneHub.RegisterStageProcessor(parametricUpmixerStage);
        sceneHub.RegisterStageProcessor(neuralStemStage);
        sceneHub.RegisterStageProcessor(lgsrStage);
        sceneHub.RegisterStageProcessor(vocalMixMatchStage);
        sceneHub.RegisterPostProcessingStage(autoEqPostStage);
        sceneHub.RegisterPostProcessingStage(hptfNotchPostStage);
        sceneHub.RegisterPostProcessingStage(filterStudioPostStage);
        sceneHub.RegisterPostProcessingStage(iso226PostStage);
        sceneHub.RegisterPostProcessingStage(bs1770PostStage);
        sceneHub.RegisterPostProcessingStage(spatialDialogPostStage);
        sceneHub.RegisterPostProcessingStage(transauralXtcPostStage);
        sceneHub.RegisterPostProcessingStage(limiterPostStage);
        sceneHub.RegisterPostProcessingStage(truePeakLimiterPostStage);
        neuralStemStage.UpstreamLatencySamplesProvider = () => lgsrBypassed ? 0 : lgsrStage.LastAppliedLatencySamples;
        AcousticPropagationDelayLine.GlobalEnabled = true;
        sceneHub.PropagationDelay6DoFEnabled = true;
    }

    /// <summary>
    /// Slot 3 unified scene hub exposing active sources, 6DoF listener pose, programme metadata, telemetry,
    /// and extensible Slot 2 / Slot 4 / Slot 5 / Slot 6 pipeline registrations.
    /// </summary>
    public SpatialSceneHub SceneHub => sceneHub;

    /// <summary>
    /// Slot 1 zero-GC live microphone bridge (W10 Path B <c>libusb</c> UAC2 / Path A <c>AAudio/Oboe</c> Exclusive).
    /// </summary>
    public LiveMicrophoneBridge LiveMicBridge => liveMicBridge;

    /// <summary>
    /// Active Slot 1 / Slot 4 Pro-Audio full-duplex USB configuration.
    /// </summary>
    public ProAudioDuplexConfig ProAudioConfig => proAudioConfig;

    /// <summary>
    /// Live Slot 1 / Slot 4 Pro-Audio full-duplex USB &amp; Scarlett 2i2 telemetry snapshot.
    /// </summary>
    public ProAudioDuplexDiagnostics ProAudioDiagnostics => sceneHub.ProAudioDiagnostics;

    /// <summary>
    /// Wave F (W53.6 / B13) Slot 6 Physical Transaural XTC post-processing stage (Priority 820)
    /// for built-in phone stereo speakers and external stereo speakers with bit-exact headphone bypass.
    /// </summary>
    public TransauralXtcPostProcessingStage TransauralXtcStage => transauralXtcPostStage;

    /// <summary>
    /// Active Wave F physical transaural XTC configuration.
    /// </summary>
    public TransauralXtcConfig TransauralXtcConfig => transauralXtcPostStage.Config;

    /// <summary>
    /// Live Wave F physical transaural XTC diagnostics (active mode, cancellation dB, headphone bypass state).
    /// </summary>
    public TransauralXtcDiagnostics TransauralXtcDiagnostics => transauralXtcPostStage.GetDiagnostics();

    /// <summary>
    /// Applies updated Wave F physical transaural XTC speaker spatializer configuration safely in real time.
    /// </summary>
    public void ApplyTransauralXtcConfig(TransauralXtcConfig config) {
        TransauralXtcConfig safe = (config ?? TransauralXtcConfig.Default).Sanitize();
        TransauralXtcConfig cur = transauralXtcPostStage.Config;
        if (cur != null &&
            cur.Enabled == safe.Enabled &&
            cur.Preset == safe.Preset &&
            MathF.Abs(cur.Strength - safe.Strength) < 1e-4f &&
            cur.AutoBypassOnHeadphones == safe.AutoBypassOnHeadphones &&
            MathF.Abs(cur.CustomSpanMeters - safe.CustomSpanMeters) < 1e-4f &&
            MathF.Abs(cur.CustomDistanceMeters - safe.CustomDistanceMeters) < 1e-4f) {
            return;
        }
        lock (renderLock) {
            bool wasProcessing = transauralXtcPostStage.IsActivelyProcessing;
            transauralXtcPostStage.Configure(OutputSampleRate, 2);
            transauralXtcPostStage.ApplyConfig(safe);
            if (wasProcessing != transauralXtcPostStage.IsActivelyProcessing && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            SyncExternalizationLocked();
        }
    }

    /// <summary>
    /// Updates the physical output route for Wave F transaural XTC. Automatically engages bit-exact
    /// (0.0f error) bypass whenever <paramref name="isHeadphoneRoute"/> is true.
    /// </summary>
    public void UpdateOutputRouteForTransaural(bool isHeadphoneRoute, AudioDeviceTransport transport = AudioDeviceTransport.Unknown) {
        lock (renderLock) {
            bool wasProcessing = transauralXtcPostStage.IsActivelyProcessing;
            transauralXtcPostStage.Configure(OutputSampleRate, 2);
            transauralXtcPostStage.UpdateOutputRoute(isHeadphoneRoute, transport);
            if (wasProcessing != transauralXtcPostStage.IsActivelyProcessing && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            SyncExternalizationLocked();
        }
    }

    /// <summary>
    /// True when live microphone monitoring or MLS loopback RTT calibration requires the audio engine to remain active even while track playback is paused.
    /// </summary>
    public bool IsLiveMonitoringOrCalibrating =>
        (proAudioConfig.Enabled && proAudioConfig.LiveMicEnabled && proAudioConfig.MicRouting != LiveMicRoutingMode.Off) ||
        liveMicBridge.IsCalibratingLatency ||
        liveMicBridge.IsRecordingPerformance ||
        liveMicBridge.IsCapturingVoiceprint;

    /// <summary>
    /// Applies updated W10 Pro-Audio full-duplex &amp; live microphone parameters cleanly in real time.
    /// </summary>
    public void ApplyProAudioConfig(ProAudioDuplexConfig config) {
        ProAudioDuplexConfig safe = (config ?? ProAudioDuplexConfig.Default).Sanitize();
        lock (renderLock) {
            proAudioConfig = safe;
            liveMicBridge.ApplyConfig(safe, OutputSampleRate, EnvironmentSize);
            if (safe.Enabled && safe.LiveMicEnabled && safe.MicRouting != LiveMicRoutingMode.Off) {
                sceneHub.SetLiveMicrophoneDescriptor(liveMicBridge.BuildSceneDescriptor(EnvironmentSize, sceneHub.Sources.Count));
            } else {
                sceneHub.SetLiveMicrophoneDescriptor(null);
            }
        }
    }

    /// <summary>
    /// Arms a pure-physics MLS loopback round-trip latency calibration measurement on the active full-duplex stream.
    /// </summary>
    public void StartRoundTripLatencyCalibration(Action<Cavern.ProAudio.RoundTripLatencyResult> onCompleted) {
        liveMicBridge.StartRoundTripCalibration(OutputSampleRate, onCompleted);
    }

    /// <summary>
    /// Cancels any active MLS loopback round-trip latency calibration measurement.
    /// </summary>
    public void CancelRoundTripLatencyCalibration() {
        liveMicBridge.CancelRoundTripCalibration();
    }

    /// <summary>
    /// Slot 2B Neural Audio, MVSEP anti-artifact &amp; Spatial Karaoke stage processor (Priority 300).
    /// </summary>
    public NeuralStemStageProcessor NeuralStage => neuralStemStage;

    /// <summary>
    /// Active Slot 2B neural audio &amp; Spatial Karaoke configuration.
    /// </summary>
    public NeuralAudioConfig NeuralConfig => neuralStemStage.Config;

    /// <summary>
    /// Live Slot 2B neural audio, runtime EP, model cache, and Spatial Karaoke telemetry snapshot.
    /// </summary>
    public NeuralAudioDiagnostics NeuralDiagnostics => sceneHub.NeuralDiagnostics;

    /// <summary>
    /// Fired whenever <see cref="SourceItems"/> are rebuilt (for example when binding live 3D neural stems
    /// or switching <see cref="NeuralSpatialUpmixMode"/>).
    /// </summary>
    public event Action SourcesRebuilt;

    /// <summary>
    /// True when the active <see cref="Listener"/> is rendering live separated neural PCM stems as 3D objects
    /// or Hybrid Neural+DirAC 7.1.4 virtual feeds.
    /// </summary>
    public bool IsLiveNeuralStemPlaybackActive => isRenderingLiveNeuralSources;

    /// <summary>
    /// Total number of full-track 7.1.4 Hybrid Neural+DirAC bus syntheses performed by this engine instance.
    /// </summary>
    public int Hybrid714BuildCount => Volatile.Read(ref hybrid714BuildCount);

    /// <summary>
    /// Applies updated Slot 2A upmixing settings (<see cref="UpmixingSettings.ParametricStft"/>,
    /// <see cref="UpmixingSettings.AtmosAware"/>, Matrix, Cavernize) cleanly in real time with clickless crossfade.
    /// Avoids redundant full-track 7.1.4 Hybrid Neural+DirAC rebuilds when <see cref="UpmixingSettings.Effect"/> is unchanged.
    /// </summary>
    public void ApplyUpmixingSettings(UpmixingSettings settings) {
        UpmixingSettings safe = settings ?? new UpmixingSettings(true);
        bool rebuilt = false;
        lock (renderLock) {
            upmixingSettings = safe;
            parametricUpmixerStage.UpdateSettings(safe);
            if (currentTrack != null) {
                if (!isRenderingLiveNeuralSources) {
                    if (IsPlaying && hasRenderedAudio) {
                        ArmCrossfadeLocked();
                    }
                    currentTrack.Seek(currentTrackSample);
                    ConfigureListener(resetToStart: false);
                    rebuilt = true;
                } else if (neuralStemStage.Config.SpatialUpmixMode == NeuralSpatialUpmixMode.HybridNeuralDirAc) {
                    bool effectChanged = float.IsNaN(cachedHybridEffect) || MathF.Abs(cachedHybridEffect - safe.Effect) > 1e-4f;
                    if (effectChanged) {
                        if (IsPlaying && hasRenderedAudio) {
                            ArmCrossfadeLocked();
                        }
                        cachedHybridTrack = null;
                        cachedHybrid714Buses = null;
                        cachedHybridEffect = float.NaN;
                        ConfigureListener(resetToStart: false);
                        rebuilt = true;
                    }
                }
            }
        }
        if (rebuilt) {
            SourcesRebuilt?.Invoke();
        }
    }

    /// <summary>
    /// Non-blocking UI-safe variant of <see cref="ApplyUpmixingSettings"/>: pre-synthesizes any required
    /// 7.1.4 Hybrid Neural+DirAC buses off the UI thread and outside <see cref="renderLock"/> using a monotonic
    /// generation guard, then swaps the listener atomically in &lt;1 ms.
    /// </summary>
    public Task ApplyUpmixingSettingsAsync(UpmixingSettings settings) {
        UpmixingSettings safe = settings ?? new UpmixingSettings(true);
        long gen = Interlocked.Increment(ref pipelineConfigGen);
        return Task.Run(() => {
            if (Volatile.Read(ref pipelineConfigGen) != gen || isDisposed) {
                return;
            }
            NeuralSeparatedTrack prebuildTrack = null;
            StereoStemBuffer[] prebuildStems = null;
            int prebuildSr = 48000;
            float prebuildHeightExp = 0.35f;
            float prebuildEffect = safe.Effect;
            bool needHybridRebuild = false;

            lock (renderLock) {
                if (isDisposed || Volatile.Read(ref pipelineConfigGen) != gen) {
                    return;
                }
                if (currentTrack != null && isRenderingLiveNeuralSources &&
                    neuralStemStage.Config.SpatialUpmixMode == NeuralSpatialUpmixMode.HybridNeuralDirAc) {
                    NeuralSeparatedTrack sep = neuralStemStage.ActiveSpatialUpmixTrack;
                    bool effectChanged = float.IsNaN(cachedHybridEffect) || MathF.Abs(cachedHybridEffect - safe.Effect) > 1e-4f;
                    if (sep != null && !sep.IsProgressiveStreaming && sep.Stems != null && sep.Stems.Count > 0 &&
                        (!ReferenceEquals(cachedHybridTrack, sep) || cachedHybrid714Buses == null || cachedHybrid714Buses.Length != 12 || effectChanged)) {
                        needHybridRebuild = true;
                        prebuildTrack = sep;
                        prebuildStems = new StereoStemBuffer[sep.Stems.Count];
                        for (int i = 0; i < sep.Stems.Count; i++) {
                            prebuildStems[i] = sep.Stems[i];
                        }
                        int trackSr = currentTrack.SampleRate > 0 ? currentTrack.SampleRate : Listener.DefaultSampleRate;
                        prebuildSr = sep.SampleRate > 0 ? sep.SampleRate : trackSr;
                        prebuildHeightExp = Math.Clamp(safe.Effect * 0.5f, 0.10f, 0.65f);
                    }
                }
            }

            float[][] prebuiltBuses = null;
            if (needHybridRebuild && prebuildStems != null) {
                prebuiltBuses = NeuralStemSpatializer.BuildHybrid714WithDiscreteLfe(prebuildStems, prebuildSr, prebuildHeightExp, 120f);
                Interlocked.Increment(ref hybrid714BuildCount);
            }

            if (Volatile.Read(ref pipelineConfigGen) != gen || isDisposed) {
                return;
            }

            bool rebuilt = false;
            lock (renderLock) {
                if (isDisposed || Volatile.Read(ref pipelineConfigGen) != gen) {
                    return;
                }
                upmixingSettings = safe;
                parametricUpmixerStage.UpdateSettings(safe);
                if (prebuiltBuses != null && ReferenceEquals(neuralStemStage.ActiveSpatialUpmixTrack, prebuildTrack)) {
                    cachedHybrid714Buses = prebuiltBuses;
                    cachedHybridTrack = prebuildTrack;
                    cachedHybridEffect = prebuildEffect;
                }
                if (currentTrack != null) {
                    if (!isRenderingLiveNeuralSources) {
                        if (IsPlaying && hasRenderedAudio) {
                            ArmCrossfadeLocked();
                        }
                        currentTrack.Seek(currentTrackSample);
                        ConfigureListener(resetToStart: false);
                        rebuilt = true;
                    } else if (needHybridRebuild && prebuiltBuses != null &&
                               neuralStemStage.Config.SpatialUpmixMode == NeuralSpatialUpmixMode.HybridNeuralDirAc) {
                        if (IsPlaying && hasRenderedAudio) {
                            ArmCrossfadeLocked();
                        }
                        ConfigureListener(resetToStart: false);
                        rebuilt = true;
                    }
                }
            }
            if (rebuilt) {
                SourcesRebuilt?.Invoke();
            }
        });
    }

    /// <summary>
    /// Applies updated Slot 2B neural audio &amp; Spatial Karaoke parameters cleanly in real time.
    /// Switching <see cref="NeuralSpatialUpmixMode"/> when separated stems are bound seamlessly hot-swaps
    /// live 3D neural stem sources into <see cref="Listener"/> with a clickless crossfade.
    /// </summary>
    public void ApplyNeuralConfig(NeuralAudioConfig config) {
        bool rebuilt = false;
        lock (renderLock) {
            bool wasActive = neuralStemStage.IsKaraokeActivelyAttenuating;
            NeuralSpatialUpmixMode prevMode = neuralStemStage.Config.SpatialUpmixMode;
            neuralStemStage.ApplyConfig(config);
            bool nowActive = neuralStemStage.IsKaraokeActivelyAttenuating;
            NeuralSpatialUpmixMode nextMode = neuralStemStage.Config.SpatialUpmixMode;
            if (nextMode != NeuralSpatialUpmixMode.HybridNeuralDirAc) {
                cachedHybrid714Buses = null;
                cachedHybridTrack = null;
                cachedHybridEffect = float.NaN;
            }

            if (prevMode != nextMode && currentTrack != null &&
                (neuralStemStage.HasPlayableSpatialUpmixStems || isRenderingLiveNeuralSources)) {
                if (IsPlaying && hasRenderedAudio) {
                    ArmCrossfadeLocked();
                }
                ConfigureListener(resetToStart: false);
                rebuilt = true;
            } else if (wasActive != nowActive && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
        }
        if (rebuilt) {
            SourcesRebuilt?.Invoke();
        }
    }

    /// <summary>
    /// Non-blocking UI-safe variant of <see cref="ApplyNeuralConfig"/>: pre-computes 7.1.4 Hybrid Neural+DirAC
    /// buses off the UI thread and outside <see cref="renderLock"/> before performing an atomic listener swap,
    /// eliminating multi-second UI freezes when toggling IA 7.1 &lt;-&gt; UpMix / Cavernize.
    /// </summary>
    public Task ApplyNeuralConfigAsync(NeuralAudioConfig config) {
        long gen = Interlocked.Increment(ref pipelineConfigGen);
        return Task.Run(() => {
            if (Volatile.Read(ref pipelineConfigGen) != gen || isDisposed) {
                return;
            }
            NeuralSeparatedTrack prebuildTrack = null;
            StereoStemBuffer[] prebuildStems = null;
            int prebuildSr = 48000;
            float prebuildHeightExp = 0.35f;
            float prebuildEffect = 0.75f;

            lock (renderLock) {
                if (isDisposed || Volatile.Read(ref pipelineConfigGen) != gen) {
                    return;
                }
                NeuralSpatialUpmixMode targetMode = config != null ? config.SpatialUpmixMode : NeuralSpatialUpmixMode.Off;
                if (targetMode == NeuralSpatialUpmixMode.HybridNeuralDirAc && currentTrack != null) {
                    NeuralSeparatedTrack sep = neuralStemStage.ActiveSpatialUpmixTrack;
                    float curEffect = upmixingSettings != null ? upmixingSettings.Effect : 0.75f;
                    bool effectChanged = float.IsNaN(cachedHybridEffect) || MathF.Abs(cachedHybridEffect - curEffect) > 1e-4f;
                    if (sep != null && !sep.IsProgressiveStreaming && sep.Stems != null && sep.Stems.Count > 0 &&
                        (!ReferenceEquals(cachedHybridTrack, sep) || cachedHybrid714Buses == null || cachedHybrid714Buses.Length != 12 || effectChanged)) {
                        prebuildTrack = sep;
                        prebuildStems = new StereoStemBuffer[sep.Stems.Count];
                        for (int i = 0; i < sep.Stems.Count; i++) {
                            prebuildStems[i] = sep.Stems[i];
                        }
                        int trackSr = currentTrack.SampleRate > 0 ? currentTrack.SampleRate : Listener.DefaultSampleRate;
                        prebuildSr = sep.SampleRate > 0 ? sep.SampleRate : trackSr;
                        prebuildEffect = curEffect;
                        prebuildHeightExp = Math.Clamp(curEffect * 0.5f, 0.10f, 0.65f);
                    }
                }
            }

            float[][] prebuiltBuses = null;
            if (prebuildStems != null) {
                prebuiltBuses = NeuralStemSpatializer.BuildHybrid714WithDiscreteLfe(prebuildStems, prebuildSr, prebuildHeightExp, 120f);
                Interlocked.Increment(ref hybrid714BuildCount);
            }

            if (Volatile.Read(ref pipelineConfigGen) != gen || isDisposed) {
                return;
            }

            bool rebuilt = false;
            lock (renderLock) {
                if (isDisposed || Volatile.Read(ref pipelineConfigGen) != gen) {
                    return;
                }
                if (prebuiltBuses != null && ReferenceEquals(neuralStemStage.ActiveSpatialUpmixTrack, prebuildTrack)) {
                    cachedHybrid714Buses = prebuiltBuses;
                    cachedHybridTrack = prebuildTrack;
                    cachedHybridEffect = prebuildEffect;
                }
                bool wasActive = neuralStemStage.IsKaraokeActivelyAttenuating;
                NeuralSpatialUpmixMode prevMode = neuralStemStage.Config.SpatialUpmixMode;
                neuralStemStage.ApplyConfig(config);
                bool nowActive = neuralStemStage.IsKaraokeActivelyAttenuating;
                NeuralSpatialUpmixMode nextMode = neuralStemStage.Config.SpatialUpmixMode;
                if (nextMode != NeuralSpatialUpmixMode.HybridNeuralDirAc) {
                    cachedHybrid714Buses = null;
                    cachedHybridTrack = null;
                    cachedHybridEffect = float.NaN;
                }

                if (prevMode != nextMode && currentTrack != null &&
                    (neuralStemStage.HasPlayableSpatialUpmixStems || isRenderingLiveNeuralSources)) {
                    if (IsPlaying && hasRenderedAudio) {
                        ArmCrossfadeLocked();
                    }
                    ConfigureListener(resetToStart: false);
                    rebuilt = true;
                } else if (wasActive != nowActive && IsPlaying && hasRenderedAudio) {
                    ArmCrossfadeLocked();
                }
                sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
            }
            if (rebuilt) {
                SourcesRebuilt?.Invoke();
            }
        });
    }

    /// <summary>
    /// Smoothly updates live Spatial Karaoke vocal level in [0; 1] (0% = instrumental, 100% = bit-exact unity bypass).
    /// </summary>
    public void SetKaraokeVocalLevel(float level01) {
        lock (renderLock) {
            neuralStemStage.SetKaraokeVocalLevel(level01);
            sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
        }
    }

    /// <summary>
    /// Binds a full-mix separated stem bundle exclusively for AI Spatial Upmix (never overwritten by 2-stem Karaoke).
    /// When <see cref="NeuralAudioConfig.SpatialUpmixMode"/> is <see cref="NeuralSpatialUpmixMode.Stems3DObjects"/>
    /// or <see cref="NeuralSpatialUpmixMode.HybridNeuralDirAc"/> on a stereo track, attaches live 3D PCM
    /// <see cref="Source"/>s directly to <see cref="Listener"/> synced to the current playhead.
    /// </summary>
    public void BindSpatialUpmixTrack(NeuralSeparatedTrack separatedTrack) {
        BindSpatialUpmixTrack(separatedTrack, prebuiltHybridTrack: null, prebuiltHybridBuses: null, prebuiltEffect: float.NaN);
    }

    void BindSpatialUpmixTrack(
        NeuralSeparatedTrack separatedTrack,
        NeuralSeparatedTrack prebuiltHybridTrack,
        float[][] prebuiltHybridBuses,
        float prebuiltEffect) {
        bool rebuilt = false;
        lock (renderLock) {
            neuralStemStage.BindSpatialUpmixTrack(separatedTrack);
            if (separatedTrack != null && ReferenceEquals(prebuiltHybridTrack, separatedTrack) &&
                prebuiltHybridBuses != null && prebuiltHybridBuses.Length == 12 &&
                MathF.Abs(prebuiltEffect - upmixingSettings.Effect) < 0.005f) {
                cachedHybridTrack = prebuiltHybridTrack;
                cachedHybrid714Buses = prebuiltHybridBuses;
                cachedHybridEffect = prebuiltEffect;
            } else if (!ReferenceEquals(cachedHybridTrack, separatedTrack)) {
                cachedHybridTrack = null;
                cachedHybrid714Buses = null;
            }
            rebuilt = RefreshLiveNeuralPlaybackLocked();
            sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
        }
        if (rebuilt) {
            SourcesRebuilt?.Invoke();
        }
    }

    /// <summary>
    /// Updates distilled lyric mood cues for live room-response &amp; choreography FX (zero raw lyric text).
    /// </summary>
    public void SetLyricMoodDigests(IReadOnlyList<LyricMoodDigest> digests) {
        sceneHub.SetLyricMoodDigests(digests);
    }

    /// <summary>
    /// Asynchronously precomputes heavy neural upmix buses off-lock and off-UI-thread, then binds atomically.
    /// </summary>
    public async Task BindSpatialUpmixTrackAsync(NeuralSeparatedTrack separatedTrack, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        bool needHybridPrebuild = false;
        float capturedEffect = 0f;
        int capturedSr = Listener.DefaultSampleRate;
        lock (renderLock) {
            capturedEffect = upmixingSettings.Effect;
            capturedSr = currentTrack != null && currentTrack.SampleRate > 0 ? currentTrack.SampleRate : Listener.DefaultSampleRate;
            needHybridPrebuild = separatedTrack != null &&
                !separatedTrack.IsProgressiveStreaming &&
                separatedTrack.Stems != null &&
                separatedTrack.Stems.Count > 0 &&
                neuralStemStage.Config.SpatialUpmixMode == NeuralSpatialUpmixMode.HybridNeuralDirAc &&
                !ReferenceEquals(cachedHybridTrack, separatedTrack);
        }

        float[][] prebuiltBuses = null;
        if (needHybridPrebuild) {
            await Task.Run(() => {
                cancellationToken.ThrowIfCancellationRequested();
                StereoStemBuffer[] stemArr = new StereoStemBuffer[separatedTrack.Stems.Count];
                for (int i = 0; i < separatedTrack.Stems.Count; i++) {
                    stemArr[i] = separatedTrack.Stems[i];
                }
                int stemSr = separatedTrack.SampleRate > 0 ? separatedTrack.SampleRate : capturedSr;
                float heightExp = Math.Clamp(capturedEffect * 0.5f, 0.10f, 0.65f);
                prebuiltBuses = NeuralStemSpatializer.BuildHybrid714WithDiscreteLfe(stemArr, stemSr, heightExp, 120f);
            }, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(() => {
            cancellationToken.ThrowIfCancellationRequested();
            BindSpatialUpmixTrack(
                separatedTrack,
                prebuiltBuses != null ? separatedTrack : null,
                prebuiltBuses,
                capturedEffect);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously binds a separated neural track (full-mix 3D stems or 2-stem Karaoke) off the UI thread.
    /// </summary>
    public Task BindSeparatedNeuralTrackAsync(NeuralSeparatedTrack separatedTrack, CancellationToken cancellationToken = default) {
        if (separatedTrack != null && NeuralStemSpatializer.IsFullMixSpatialStemSet(separatedTrack.Stems)) {
            return BindSpatialUpmixTrackAsync(separatedTrack, cancellationToken);
        }
        return Task.Run(() => {
            cancellationToken.ThrowIfCancellationRequested();
            BindSeparatedNeuralTrack(separatedTrack);
        }, cancellationToken);
    }

    /// <summary>
    /// Loads a <see cref="CavernizeTrack"/> off the UI thread so decoder setup causes zero frame drops.
    /// </summary>
    public Task LoadAsync(
        CavernizeTrack track,
        UpmixingSettings upmixing = null,
        RenderingSettings rendering = null,
        CancellationToken cancellationToken = default) {
        return Task.Run(() => {
            cancellationToken.ThrowIfCancellationRequested();
            Load(track, upmixing, rendering);
        }, cancellationToken);
    }

    /// <summary>
    /// Seamlessly hot-swaps playback tracks off the UI thread without stalling UI frames.
    /// </summary>
    public Task HotSwapTrackSeamlessAsync(
        CavernizeTrack track,
        double startSeconds,
        UpmixingSettings upmixing = null,
        RenderingSettings rendering = null,
        bool preserveNeuralStems = false,
        double neuralReferenceOffset = double.NaN,
        double neuralReferenceDriftPpm = double.NaN,
        CancellationToken cancellationToken = default) {
        return Task.Run(() => {
            cancellationToken.ThrowIfCancellationRequested();
            HotSwapTrackSeamless(
                track,
                startSeconds,
                upmixing,
                rendering,
                preserveNeuralStems,
                neuralReferenceOffset,
                neuralReferenceDriftPpm);
        }, cancellationToken);
    }

    /// <summary>
    /// Binds a vocal/backing separated stem bundle exclusively for Spatial Karaoke without clobbering
    /// active AI Spatial Upmix stems or rebuilding the live spatial upmix scene.
    /// </summary>
    public void BindKaraokeReferenceTrack(NeuralSeparatedTrack separatedTrack) {
        lock (renderLock) {
            neuralStemStage.BindKaraokeReferenceTrack(separatedTrack);
            sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
        }
    }

    /// <summary>
    /// Role-aware neural stem binding: full-mix stem bundles route to <see cref="BindSpatialUpmixTrack"/>,
    /// vocal-only 2-stem bundles route exclusively to <see cref="BindKaraokeReferenceTrack"/> without overwriting
    /// spatial upmix stems, and <c>null</c> clears both slots cleanly.
    /// </summary>
    public void BindSeparatedNeuralTrack(NeuralSeparatedTrack separatedTrack) {
        if (separatedTrack == null) {
            bool rebuilt = false;
            lock (renderLock) {
                neuralStemStage.ClearAllSeparatedTracks();
                cachedHybridTrack = null;
                cachedHybrid714Buses = null;
                rebuilt = RefreshLiveNeuralPlaybackLocked();
                sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
            }
            if (rebuilt) {
                SourcesRebuilt?.Invoke();
            }
            return;
        }
        if (NeuralStemSpatializer.IsFullMixSpatialStemSet(separatedTrack.Stems)) {
            BindSpatialUpmixTrack(separatedTrack);
        } else {
            BindKaraokeReferenceTrack(separatedTrack);
        }
    }

    bool RefreshLiveNeuralPlaybackLocked() {
        if (currentTrack != null && ShouldRenderLiveNeuralSourcesLocked()) {
            if (IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            ConfigureListener(resetToStart: false);
            return true;
        }
        if (isRenderingLiveNeuralSources && currentTrack != null) {
            if (IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            ConfigureListener(resetToStart: false);
            return true;
        }
        SpatialSourceDescriptor[] descriptors = neuralStemStage.ActiveSpatialUpmixTrack != null
            ? neuralStemStage.BuildActiveStemDescriptors(EnvironmentSize, sceneHub.Sources.Count)
            : Array.Empty<SpatialSourceDescriptor>();
        sceneHub.RegisterNeuralStemDescriptors(descriptors);
        return false;
    }

    /// <summary>
    /// Binds an optional W09 lossless reference twin provider for Slot 2C LGSR Pre-HRTF restoration,
    /// sample-aligned Spatial Karaoke acceleration, Clean Stems, and telemetry.
    /// </summary>
    public void BindLosslessReference(ILosslessReferenceProvider provider) {
        lock (renderLock) {
            bool wasActive = lgsrStage.IsActivelyRestoring && !lgsrBypassed;
            bool wasStandby = lgsrStage.IsStandbyDelayActive && !lgsrBypassed;
            neuralStemStage.BindLosslessReference(provider);
            lgsrStage.BindLosslessReference(provider);
            sceneHub.BindLosslessReference(provider);
            bool nowActive = lgsrStage.IsActivelyRestoring && !lgsrBypassed;
            if (!wasActive && nowActive) {
                // W62.6: When promoting from COLA-primed standby delay, LgsrStageProcessor already executed
                // TransitionFromStandbyToActive() with <1e-5 continuity error; only crossfade cold 0->512-smp bind.
                if (!wasStandby && IsPlaying && hasRenderedAudio) {
                    ArmCrossfadeLocked();
                }
            } else if ((wasActive || wasStandby) && !nowActive && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            sceneHub.NeuralDiagnostics = neuralStemStage.BuildDiagnosticsSnapshot();
            sceneHub.LgsrDiagnostics = lgsrStage.BuildDiagnosticsSnapshot();
        }
    }

    /// <summary>
    /// Slot 2C Lossless-Guided Atmos Restoration (<c>LGSR</c>) Pre-HRTF stage processor (Priority 400).
    /// </summary>
    public LgsrStageProcessor LgsrStage => lgsrStage;

    /// <summary>
    /// Active Slot 2C LGSR configuration.
    /// </summary>
    public LgsrConfig LgsrConfig => lgsrStage.Config;

    /// <summary>
    /// Live Slot 2C LGSR telemetry snapshot (twin state, sub-sample offset, ppm drift, coherence, coupling/SPX Hz).
    /// </summary>
    public LgsrDiagnostics LgsrDiagnostics => sceneHub.LgsrDiagnostics;

    /// <summary>
    /// Slot 2D Auto-Vocal Mix-Match &amp; Live Mastering Chain stage processor (Priority 450).
    /// </summary>
    public VocalMixMatchStageProcessor VocalMixMatchStage => vocalMixMatchStage;

    /// <summary>
    /// Enables or disables pure-physics 6DoF acoustic time-of-flight propagation delay (343 m/s) across all non-LFE sources.
    /// </summary>
    public bool PropagationDelay6DoFEnabled {
        get => AcousticPropagationDelayLine.GlobalEnabled;
        set {
            lock (renderLock) {
                if (AcousticPropagationDelayLine.GlobalEnabled != value) {
                    AcousticPropagationDelayLine.GlobalEnabled = value;
                    sceneHub.PropagationDelay6DoFEnabled = value;
                    lgsrStage.RequestMicroLagRecalibration();
                    if (IsPlaying && hasRenderedAudio) {
                        ArmCrossfadeLocked();
                    }
                }
            }
        }
    }

    /// <summary>
    /// Instant A/B bypass for Slot 2C LGSR Lossless-Guided Atmos Restoration inside the W13 Spatial X-Ray HUD.
    /// </summary>
    public bool LgsrBypassed {
        get => lgsrBypassed;
        set {
            lock (renderLock) {
                if (lgsrBypassed != value) {
                    bool wasEngaged = (lgsrStage.IsActivelyRestoring || lgsrStage.IsStandbyDelayActive) && !lgsrBypassed;
                    lgsrBypassed = value;
                    sceneHub.LgsrBypassed = value;
                    bool nowEngaged = (lgsrStage.IsActivelyRestoring || lgsrStage.IsStandbyDelayActive) && !lgsrBypassed;
                    if (!value) {
                        lgsrStage.ResetTransientForSeek();
                    }
                    if (wasEngaged != nowEngaged && IsPlaying && hasRenderedAudio) {
                        ArmCrossfadeLocked();
                    }
                }
            }
        }
    }
    bool lgsrBypassed;

    /// <summary>
    /// Instant A/B bypass for Slot 2D Live Vocal Mastering Chain inside the W13 Spatial X-Ray HUD &amp; Sing dock.
    /// </summary>
    public bool VocalChainBypassed {
        get => vocalMixMatchStage.IsBypassed;
        set {
            lock (renderLock) {
                if (vocalMixMatchStage.IsBypassed != value) {
                    vocalMixMatchStage.IsBypassed = value;
                    sceneHub.VocalChainBypassed = value;
                    sceneHub.VocalChainDiagnostics = vocalMixMatchStage.Telemetry;
                }
            }
        }
    }

    /// <summary>
    /// Starts a guided 3-5 second live microphone voiceprint capture (lock-free on capture thread,
    /// analyzed off-thread via <see cref="VocalMixProfileExtractor.Analyze"/>).
    /// </summary>
    public void StartMicVoiceprintCalibration(float durationSeconds, Action<VoiceprintCaptureResult> onCompleted) {
        int sr = liveMicBridge.SampleRate >= 44100 ? liveMicBridge.SampleRate : OutputSampleRate;
        liveMicBridge.StartVoiceprintCapture(sr, durationSeconds, onCompleted);
    }

    /// <summary>Cancels any active guided microphone voiceprint capture.</summary>
    public void CancelMicVoiceprintCalibration() {
        liveMicBridge.CancelVoiceprintCapture();
    }

    /// <summary>
    /// Pins a draggable 3D object, neural stem, or live microphone to a custom normalized room position [-1; 1].
    /// </summary>
    public void SetSourceCustomPosition(TrackSourceItem item, Vector3 normalizedPosition) {
        if (item == null) {
            return;
        }
        Vector3 clamped = new(
            Math.Clamp(normalizedPosition.X, -1f, 1f),
            Math.Clamp(normalizedPosition.Y, -1f, 1f),
            Math.Clamp(normalizedPosition.Z, -1f, 1f));
        lock (renderLock) {
            TrackSourceItem target = ResolveEngineSourceItemLocked(item) ?? item;
            target.HasCustomPosition = true;
            target.CustomNormalizedPosition = clamped;
            target.NormalizedPosition = clamped;
            if (!ReferenceEquals(target, item)) {
                item.HasCustomPosition = true;
                item.CustomNormalizedPosition = clamped;
                item.NormalizedPosition = clamped;
            }
            if (target.Layer == SourceLayer.LiveMicrophone) {
                liveMicBridge.SetNormalizedPosition(clamped);
            } else if (target.Index >= 0 && target.Index < cachedActiveSources.Length && cachedActiveSources[target.Index] != null) {
                cachedActiveSources[target.Index].LockCustomPosition(clamped * listenerContext.EnvironmentSize);
            }
            sceneHub.SetSourceCustomPosition(target.Index, clamped);
            RefreshTelemetryAfterPositionResetLocked();
        }
    }

    /// <summary>
    /// Releases a single source's custom 3D pin so it returns to its native Atmos trajectory or stem default.
    /// </summary>
    public void ClearSourceCustomPosition(TrackSourceItem item) {
        if (item == null) {
            return;
        }
        lock (renderLock) {
            TrackSourceItem target = ResolveEngineSourceItemLocked(item) ?? item;
            target.ResetPosition();
            if (!ReferenceEquals(target, item)) {
                item.ResetPosition();
            }
            if (target.Layer == SourceLayer.LiveMicrophone) {
                liveMicBridge.SetNormalizedPosition(proAudioConfig.MicNormalizedPosition);
            } else {
                UnlockTrackedSourceLocked(target, target.Index);
            }
            sceneHub.ClearSourceCustomPosition(target.Index);
            RefreshTelemetryAfterPositionResetLocked();
            if (!ReferenceEquals(target, item)) {
                item.NormalizedPosition = target.NormalizedPosition;
            }
        }
    }

    /// <summary>
    /// Alias for <see cref="ClearSourceCustomPosition(TrackSourceItem)"/> resetting a single custom-pinned 3D source.
    /// </summary>
    public void ResetCustomPosition(TrackSourceItem item) => ClearSourceCustomPosition(item);

    /// <summary>
    /// Resets all manually dragged 3D object / stem / live mic pins back to their native trajectories or defaults.
    /// </summary>
    public void ResetAllCustomPositions() {
        lock (renderLock) {
            for (int i = 0; i < sourceItems.Count; i++) {
                TrackSourceItem item = sourceItems[i];
                item.ResetPosition();
                if (item.Layer != SourceLayer.LiveMicrophone) {
                    UnlockTrackedSourceLocked(item, i);
                }
            }
            liveMicBridge.SetNormalizedPosition(proAudioConfig.MicNormalizedPosition);
            sceneHub.ResetAllCustomPositions();
            RefreshTelemetryAfterPositionResetLocked();
        }
    }

    TrackSourceItem ResolveEngineSourceItemLocked(TrackSourceItem item) {
        if (item == null || sourceItems.Count == 0) {
            return null;
        }
        for (int i = 0; i < sourceItems.Count; i++) {
            if (ReferenceEquals(sourceItems[i], item)) {
                return sourceItems[i];
            }
        }
        if (!string.IsNullOrEmpty(item.StableKey)) {
            for (int i = 0; i < sourceItems.Count; i++) {
                if (string.Equals(sourceItems[i].StableKey, item.StableKey, StringComparison.Ordinal)) {
                    return sourceItems[i];
                }
            }
        }
        if (!string.IsNullOrEmpty(item.Name)) {
            for (int i = 0; i < sourceItems.Count; i++) {
                if (string.Equals(sourceItems[i].Name, item.Name, StringComparison.OrdinalIgnoreCase)) {
                    return sourceItems[i];
                }
            }
        }
        return item.Index >= 0 && item.Index < sourceItems.Count ? sourceItems[item.Index] : null;
    }

    void UnlockTrackedSourceLocked(TrackSourceItem item, int sourceIndex) {
        Vector3 envSize = listenerContext.EnvironmentSize;
        Vector3 restoreWorld = item.DefaultNormalizedPosition * envSize;
        bool isDynamic = item.HasDynamicTrajectory;
        if (sourceIndex >= 0 && sourceIndex < cachedActiveSources.Length && cachedActiveSources[sourceIndex] != null) {
            cachedActiveSources[sourceIndex].ReleaseCustomPositionLock(restoreWorld, isDynamic);
        }
        if (!isRenderingLiveNeuralSources && currentTrack?.Renderer?.Objects != null &&
            sourceIndex >= 0 && sourceIndex < currentTrack.Renderer.Objects.Count) {
            Source rawObj = currentTrack.Renderer.Objects[sourceIndex];
            if (rawObj != null) {
                rawObj.ReleaseCustomPositionLock(restoreWorld, isDynamic);
                if (isDynamic && sourceIndex < cachedActiveSources.Length && cachedActiveSources[sourceIndex] != null &&
                    !ReferenceEquals(rawObj, cachedActiveSources[sourceIndex])) {
                    cachedActiveSources[sourceIndex].Position = rawObj.Position;
                }
            }
        }
    }

    void RefreshTelemetryAfterPositionResetLocked() {
        ApplyLiveChoreographyPositionsLocked(GetCurrentTrackSecondsLocked());
        if (cachedActiveSources.Length > 0) {
            UpdateSourceTelemetry();
        } else if (sourceItems.Count > 0) {
            sceneHub.SyncTelemetryFromTrackItems(sourceItems, listenerContext.EnvironmentSize);
        }
    }

    /// <summary>
    /// Synchronizes live 3D neural stem <see cref="Source.Position"/> coordinates and room telemetry with the active
    /// <see cref="SpatialSceneHub.ActiveChoreoTrack"/> at the current playhead (or restores static anchors when Off).
    /// Safe to call from the UI thread while playing or paused without racing the audio thread.
    /// </summary>
    public void SyncChoreographyPositions() {
        lock (renderLock) {
            if (!isRenderingLiveNeuralSources) {
                return;
            }
            ApplyLiveChoreographyPositionsLocked(GetCurrentTrackSecondsLocked(), forceRestoreWhenOff: true);
            if (cachedActiveSources.Length > 0) {
                UpdateSourceTelemetry();
            } else if (sourceItems.Count > 0) {
                sceneHub.SyncTelemetryFromTrackItems(sourceItems, listenerContext.EnvironmentSize);
            }
        }
    }

    /// <summary>
    /// Applies updated Slot 2C LGSR parameters cleanly in real time with clickless crossfade on activation toggle.
    /// </summary>
    public void ApplyLgsrConfig(LgsrConfig config) {
        lock (renderLock) {
            bool wasEngaged = (lgsrStage.IsActivelyRestoring || lgsrStage.IsStandbyDelayActive) && !lgsrBypassed;
            lgsrStage.ApplyConfig(config);
            bool nowEngaged = (lgsrStage.IsActivelyRestoring || lgsrStage.IsStandbyDelayActive) && !lgsrBypassed;
            if (!wasEngaged && nowEngaged) {
                lgsrStage.ResetTransientForSeek();
            }
            if (wasEngaged != nowEngaged && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            sceneHub.LgsrDiagnostics = lgsrStage.BuildDiagnosticsSnapshot();
        }
    }

    /// <summary>
    /// Slot 6A neutral AutoEq parametric headphone compensation stage (Priority 100, before safety limiter).
    /// </summary>
    public AutoEqPostProcessingStage AutoEqStage => autoEqPostStage;

    /// <summary>
    /// Slot 6B/5B individual HpTF ear-canal resonance notch stage (Priority 110, 6–10 kHz Orfanidis notch).
    /// </summary>
    public HptfNotchPostProcessingStage HptfNotchStage => hptfNotchPostStage;

    /// <summary>FilterStudio interactive click-free Cytomic SVF parametric EQ stage (Priority 150).</summary>
    public FilterStudioPostProcessingStage FilterStudioStage => filterStudioPostStage;

    /// <summary>
    /// Active Slot 5A physical externalization configuration (ISM Room + Near-Field DVF + ISO 9613-1).
    /// </summary>
    public PhysicalExternalizationConfig ExternalizationConfig => externalizationConfig;

    /// <summary>
    /// Live Slot 5A physical externalization telemetry snapshot (RT60, BRIR guard, near-field active state).
    /// </summary>
    public PhysicalExternalizationDiagnostics ExternalizationDiagnostics => sceneHub.ExternalizationDiagnostics;

    /// <summary>
    /// Active Slot 5B HRTF personalization configuration (MagLS Ambisonics, Biometric ITD, HpTF notch).
    /// </summary>
    public HrtfPersonalizationConfig PersonalizationConfig => personalizationConfig;

    /// <summary>
    /// Live Slot 5B HRTF personalization telemetry snapshot.
    /// </summary>
    public HrtfPersonalizationDiagnostics PersonalizationDiagnostics => sceneHub.PersonalizationDiagnostics;

    /// <summary>
    /// Applies updated Slot 5A physical externalization parameters with clickless crossfade on structural toggles.
    /// </summary>
    public void ApplyExternalizationConfig(PhysicalExternalizationConfig config) {
        lock (renderLock) {
            bool speakerOrXtcBypass = !transauralXtcPostStage.IsHeadphoneRoute || transauralXtcPostStage.IsActivelyProcessing;
            bool bypassBrirAndIsm = sceneHub.IsMeasuredBrirActive || VirtualizerFilter.IsMeasuredBrirActive || speakerOrXtcBypass;
            Vector3 envNow = EnvironmentSize;
            if (externalizationConfig.Equals(config) &&
                lastExternalizationBrirState == bypassBrirAndIsm &&
                lastExternalizationEnvSize == envNow) {
                return;
            }
            bool structuralChange =
                externalizationConfig.IsmRoomEnabled != config.IsmRoomEnabled ||
                externalizationConfig.RoomPreset != config.RoomPreset ||
                externalizationConfig.WallMaterial != config.WallMaterial ||
                externalizationConfig.ReflectionOrder != config.ReflectionOrder;
            externalizationConfig = config;
            if (structuralChange && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            SyncExternalizationLocked();
        }
    }

    /// <summary>
    /// Slot 6B ISO 226:2023 Dynamic Equal-Loudness physiological compensation stage (Priority 300).
    /// </summary>
    public Iso226LoudnessPostProcessingStage Iso226Stage => iso226PostStage;

    /// <summary>
    /// Slot 6B ITU-R BS.1770-5 / EBU R128 loudness meter &amp; Dolby Dialnorm normalization stage (Priority 400).
    /// </summary>
    public Bs1770LoudnessPostProcessingStage LoudnessMeterStage => bs1770PostStage;

    /// <summary>
    /// Slot 6B Spatial Dialog Enhancement stage (Priority 500; Path A pre-virtualizer + Path B LR4 Mid/Side fallback).
    /// </summary>
    public SpatialDialogPostProcessingStage SpatialDialogStage => spatialDialogPostStage;

    /// <summary>
    /// Slot 6B transparent 4x-oversampled True-Peak Lookahead Brickwall Limiter (Priority 900).
    /// </summary>
    public TruePeakLimiterPostProcessingStage TruePeakLimiterStage => truePeakLimiterPostStage;

    /// <summary>
    /// Active Slot 6B psychoacoustics &amp; studio loudness standards configuration.
    /// </summary>
    public PsychoacousticLoudnessConfig LoudnessConfig => loudnessConfig;

    /// <summary>
    /// Live Slot 6B loudness, ISO 226:2023, Spatial Dialog, and True-Peak limiter telemetry snapshot.
    /// </summary>
    public LoudnessStandardsDiagnostics LoudnessDiagnostics => sceneHub.LoudnessDiagnostics;

    volatile float systemPlaybackVolume01 = 1f;

    /// <summary>
    /// Normalized hardware/system playback volume ratio [0..1] reported by Android AudioManager Stream.Music
    /// so ISO 226 equal-loudness tracks real system volume accurately without double-attenuating DSP gain.
    /// </summary>
    public float SystemPlaybackVolume01 {
        get => systemPlaybackVolume01;
        set {
            float clamped = Math.Clamp(float.IsFinite(value) ? value : 1f, 0f, 1f);
            systemPlaybackVolume01 = clamped;
            iso226PostStage.UpdatePlaybackVolume(Volume * clamped);
        }
    }

    /// <summary>
    /// Applies updated Slot 6B psychoacoustics &amp; studio loudness standards parameters cleanly in real time.
    /// </summary>
    public void ApplyLoudnessConfig(PsychoacousticLoudnessConfig config) {
        PsychoacousticLoudnessConfig safe = (config ?? PsychoacousticLoudnessConfig.Default).Sanitize();
        if (loudnessConfig != null && loudnessConfig.Equals(safe)) {
            return;
        }
        lock (renderLock) {
            if (loudnessConfig != null && loudnessConfig.Equals(safe)) {
                return;
            }
            PsychoacousticLoudnessConfig prev = loudnessConfig;
            loudnessConfig = safe;
            if (prev != null &&
                (prev.Iso226Enabled != safe.Iso226Enabled ||
                 prev.NormalizationMode != safe.NormalizationMode ||
                 prev.DialogEnhancementEnabled != safe.DialogEnhancementEnabled) &&
                IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
            iso226PostStage.ApplyParameters(
                safe.Iso226Enabled,
                safe.Iso226ReferenceSplPhon,
                safe.Iso226ListeningSplPhon,
                safe.Iso226TrackVolume);
            iso226PostStage.UpdatePlaybackVolume(Volume * systemPlaybackVolume01);
            bs1770PostStage.ApplyParameters(safe.NormalizationMode, safe.RespectDolbyDialnorm);
            spatialDialogPostStage.ApplyParameters(safe.DialogEnhancementEnabled, safe.DialogEnhancementDb);
            truePeakLimiterPostStage.ApplyParameters(
                safe.TruePeakLimiterEnabled,
                safe.TruePeakCeilingDbtp);
            PublishLoudnessDiagnosticsLocked();
        }
    }

    /// <summary>
    /// Primes the BS.1770 loudness stage with a known integrated LUFS value (from ReplayGain/R128 tag or pre-scan cache)
    /// BEFORE sample 0 plays, eliminating loud next-track startup volume spikes.
    /// </summary>
    public void PrimeTrackLoudnessLufs(float integratedLufs) {
        if (!float.IsFinite(integratedLufs)) {
            return;
        }
        lock (renderLock) {
            bs1770PostStage.PrimeInitialTrackLoudnessLufs(integratedLufs);
            PublishLoudnessDiagnosticsLocked();
        }
    }

    /// <summary>
    /// Resets the ITU-R BS.1770-5 Integrated LUFS / LRA / Max True-Peak accumulators without interrupting playback.
    /// </summary>
    public void ResetLoudnessMeter() {
        lock (renderLock) {
            bs1770PostStage.Reset();
            PublishLoudnessDiagnosticsLocked();
        }
    }

    /// <summary>
    /// Applies Slot 5B HpTF ear-canal notch parameters and synchronizes personalization state into <see cref="SceneHub"/>.
    /// </summary>
    public void ApplyPersonalizationConfig(HrtfPersonalizationConfig config) {
        lock (renderLock) {
            bool prevHptf = hptfNotchPostStage.IsEnabled;
            personalizationConfig = config;
            hptfNotchPostStage.ApplyParameters(
                config.HptfNotchEnabled,
                config.HptfNotchFreqHz,
                config.HptfNotchGainDb,
                config.HptfNotchQ);
            if (prevHptf != hptfNotchPostStage.IsEnabled && IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }

            HrtfPersonalizationDiagnostics prev = sceneHub.PersonalizationDiagnostics;
            sceneHub.PersonalizationDiagnostics = new HrtfPersonalizationDiagnostics {
                IsMagLsActive = prev.IsMagLsActive,
                MagLsOrder = prev.MagLsOrder,
                MagLsCutoffHz = prev.MagLsCutoffHz,
                MagLsHfErrorDb = prev.MagLsHfErrorDb,
                IsBiometricItdActive = prev.IsBiometricItdActive,
                IsBrirBypassed = prev.IsBrirBypassed,
                HeadWidthCm = config.HeadWidthCm,
                MaxLateralItdUs = (float)BiometricItdScaler.ComputeWoodworthItdUs(90.0, 0.0, config.HeadWidthCm),
                ItdDeltaAt90DegUs = (float)BiometricItdScaler.ComputeItdDeltaUs(90.0, 0.0, config.HeadWidthCm, config.ManualItdOffsetUs),
                IsHptfNotchActive = hptfNotchPostStage.IsEnabled,
                HptfNotchFreqHz = hptfNotchPostStage.FrequencyHz,
                HptfNotchGainDb = hptfNotchPostStage.GainDb,
                HptfNotchQ = hptfNotchPostStage.Q,
                ActiveHrirFormat = prev.ActiveHrirFormat,
                ActiveClusterId = config.PerceptualClusterId ?? string.Empty
            };
        }
    }

    /// <summary>
    /// Active Slot 4 head-tracking provider. Defaults to <see cref="ManualHeadTrackerProvider"/> synced with
    /// <see cref="ListenerPosition"/> and <see cref="ListenerRotation"/>.
    /// </summary>
    public IHeadTrackerProvider HeadTracker {
        get => sceneHub.ActiveHeadTracker ?? manualHeadTracker;
        set => sceneHub.BindHeadTracker(value ?? manualHeadTracker);
    }

    /// <summary>
    /// Fired when non-looping playback reaches the end of the track.
    /// </summary>
    public event Action PlaybackCompleted;

    /// <summary>
    /// Active list of channels (beds) and dynamic 3D objects in the loaded track.
    /// </summary>
    public IReadOnlyList<TrackSourceItem> SourceItems => sourceItems;
    List<TrackSourceItem> sourceItems = [];

    /// <summary>
    /// Active output sample rate in Hz (48000 Hz when headphone virtualization is enabled).
    /// </summary>
    public int OutputSampleRate { get; private set; } = Listener.DefaultSampleRate;

    /// <summary>
    /// Total length of the loaded track in seconds.
    /// </summary>
    public double TotalSeconds => currentTrack != null && currentTrack.SampleRate > 0
        ? currentTrack.Length / (double)currentTrack.SampleRate
        : 0;

    /// <summary>
    /// Current playback position in seconds (render cursor).
    /// </summary>
    public double CurrentSeconds {
        get {
            CavernizeTrack track = currentTrack;
            long sample = Volatile.Read(ref currentTrackSample);
            return track != null && track.SampleRate > 0
                ? sample / (double)track.SampleRate
                : 0;
        }
    }

    /// <summary>
    /// Live downstream hardware and ring-buffer output latency in seconds reported by the active audio output backend.
    /// </summary>
    public double OutputPipelineLatencySeconds {
        get => Volatile.Read(ref outputPipelineLatencySeconds);
        set => Volatile.Write(ref outputPipelineLatencySeconds, double.IsFinite(value) && value > 0.0 ? Math.Clamp(value, 0.0, 5.0) : 0.0);
    }

    /// <summary>
    /// Estimated playback position in seconds currently heard by the listener after subtracting internal staging and downstream output latency.
    /// </summary>
    public double HeardSeconds {
        get {
            CavernizeTrack track = currentTrack;
            if (track == null || track.SampleRate <= 0) {
                return 0.0;
            }
            int sr = track.SampleRate;
            double totalSec = track.Length / (double)sr;
            double curSec = Volatile.Read(ref currentTrackSample) / (double)sr;
            int outSr = OutputSampleRate > 0 ? OutputSampleRate : Listener.DefaultSampleRate;
            int stagedFrames = subBlockAvailableFrames;
            double stagedSec = stagedFrames > 0 ? stagedFrames / (double)outSr : 0.0;
            double heard = curSec - stagedSec - OutputPipelineLatencySeconds;
            return totalSec > 0.0 ? Math.Clamp(heard, 0.0, totalSec) : Math.Max(0.0, heard);
        }
    }

    /// <summary>
    /// Registers an audio output backend flush callback invoked when seeking or reloading playback.
    /// </summary>
    public void RegisterOutputFlushCallback(Action flushCallback) => outputFlushCallback = flushCallback;

    /// <summary>Current track sample position (in native track sample rate units).</summary>
    public long CurrentTrackSample => Volatile.Read(ref currentTrackSample);

    /// <summary>True when Studio recorded vocal performance take preview is actively mixed into playback.</summary>
    public bool IsPreviewingRecordedPerformance {
        get {
            if (!isPreviewingRecordedPerformance) {
                return false;
            }
            PerformanceRecordingTake take = previewPerformanceTake;
            return take != null && take.HasAudio;
        }
    }

    /// <summary>
    /// Arms or disarms sample-locked live preview of a Studio recorded vocal take through the W11 Vocal Chain.
    /// </summary>
    public void SetPerformancePreviewTake(PerformanceRecordingTake take, bool enabled) {
        lock (renderLock) {
            previewPerformanceTake = enabled && take != null && take.HasAudio ? take : null;
            isPreviewingRecordedPerformance = previewPerformanceTake != null;
            if (IsPlaying && hasRenderedAudio) {
                ArmCrossfadeLocked();
            }
        }
    }

    long currentTrackSample;
    double currentTrackSampleExact;
    double outputPipelineLatencySeconds;
    Action outputFlushCallback;

    static int activePlayingEngineCount;
    int isPlayingFlag;
    double lastRenderLockWaitMs;

    /// <summary>
    /// True whenever any <see cref="RealtimePlayerEngine"/> instance is actively streaming real-time audio.
    /// Background services MUST avoid blocking Gen2 <see cref="GC.Collect"/> pauses while true.
    /// </summary>
    public static bool HasActiveRealtimeStream => Volatile.Read(ref activePlayingEngineCount) > 0;

    /// <summary>
    /// True lock acquisition wait time in milliseconds measured on the most recent <see cref="RenderNextInterleavedBlock"/> call.
    /// </summary>
    public double LastRenderLockWaitMs => Volatile.Read(ref lastRenderLockWaitMs);

    /// <summary>
    /// True when playback is currently active.
    /// </summary>
    public bool IsPlaying {
        get => Volatile.Read(ref isPlayingFlag) != 0;
        set {
            int next = value ? 1 : 0;
            int prev = Interlocked.Exchange(ref isPlayingFlag, next);
            if (prev != next) {
                if (next != 0) {
                    Interlocked.Increment(ref activePlayingEngineCount);
                } else {
                    Interlocked.Decrement(ref activePlayingEngineCount);
                }
            }
        }
    }

    /// <summary>
    /// Restart playback automatically when reaching the end of the track.
    /// </summary>
    public bool Loop { get; set; }

    /// <summary>
    /// Enable Cavern's HRTF headphone spatial virtualizer for stereo output.
    /// </summary>
    public bool HeadphoneVirtualizer { get; set; } = true;

    /// <summary>
    /// Listener position inside the simulated room (in Cavern room coordinates, relative to <see cref="EnvironmentSize"/>).
    /// </summary>
    public Vector3 ListenerPosition {
        get => poseSeqlock.ReadListenerPosition();
        set => poseSeqlock.SetListenerPosition(value);
    }

    /// <summary>
    /// Listener head rotation in Euler angles (degrees: X=Pitch, Y=Yaw, Z=Roll).
    /// </summary>
    public Vector3 ListenerRotation {
        get => poseSeqlock.ReadListenerRotation();
        set => poseSeqlock.SetListenerRotation(value);
    }

    /// <summary>
    /// Physical half-dimensions of the simulated listening room.
    /// </summary>
    public Vector3 EnvironmentSize {
        get => poseSeqlock.ReadEnvironmentSize();
        set {
            if (poseSeqlock.SetEnvironmentSize(value)) {
                lgsrStage.RequestMicroLagRecalibration();
            }
        }
    }

    /// <summary>
    /// Room shape/rendering mode.
    /// </summary>
    public Environments EnvironmentType { get; set; } = Environments.Home;

    /// <summary>
    /// Quality mode for spatial resampling and rendering.
    /// </summary>
    public QualityModes AudioQuality { get; set; } = QualityModes.High;

    /// <summary>
    /// Apply Cavern's official HRTF ear-canal distance simulation (<see cref="Distancer"/>). Disabled by default for neutral playback.
    /// </summary>
    public bool DistanceSimulation { get; set; }

    /// <summary>
    /// Distance attenuation curve as listener moves relative to speakers/objects.
    /// </summary>
    public Rolloffs VolumeRolloff { get; set; } = Rolloffs.Disabled;

    /// <summary>
    /// Mute all fixed bed channels (render only dynamic 3D objects).
    /// </summary>
    public bool MuteBed { get; set; }

    /// <summary>
    /// Mute all ground-level sources (render only elevated height sources).
    /// </summary>
    public bool MuteGround { get; set; }

    /// <summary>
    /// Real-time dynamic ceiling filter: continuously follows each object's live Y elevation (&gt; 0.15) frame by frame.
    /// </summary>
    public bool DynamicCeilingOnly { get; set; }

    /// <summary>
    /// Mute all dynamic 3D objects (render only fixed bed channels).
    /// </summary>
    public bool OnlyBeds { get; set; }

    /// <summary>
    /// Master volume multiplier.
    /// </summary>
    public float Volume { get; set; } = 1f;

    /// <summary>
    /// LFE channel volume multiplier.
    /// </summary>
    public float LFEVolume { get; set; } = 1f;

    /// <summary>
    /// Enable Cavern's legacy dynamic normalizer/limiter (superseded by Slot 6B BS.1770-5 + 4x True-Peak Limiter).
    /// </summary>
    public bool NormalizerEnabled { get; set; }

    /// <summary>
    /// When normalizing, never boost volume above 100%.
    /// </summary>
    public bool LimiterOnly { get; set; } = true;

    /// <summary>
    /// Look-ahead prediction horizon (milliseconds) passed to the active Slot 4 <see cref="IHeadTrackerProvider"/>
    /// to compensate Bluetooth/USB/HAL audio buffer latency during head movement.
    /// </summary>
    public float HeadTrackingPredictionMs { get; set; } = 25f;

    /// <summary>
    /// Enables native high-resolution sample-rate pass-through (44.1..192 kHz) when outputting Direct 2.0 to a USB DAC.
    /// When headphone HRTF virtualization is active, output remains locked to <see cref="VirtualizerFilter.FilterSampleRate"/> (48 kHz)
    /// to preserve laboratory HRIR/BRIR measurement accuracy without resampling coloration.
    /// </summary>
    public bool UsbDacNativeSampleRateEnabled { get; set; } = true;

    /// <summary>
    /// Optional preferred hardware sample rate reported by an attached USB DAC (0 = automatic from track).
    /// </summary>
    public int PreferredHardwareSampleRate { get; set; }

    /// <summary>
    /// Updates the cached <see cref="PreferredHardwareSampleRate"/> negotiated with the hardware DAC without stopping playback.
    /// </summary>
    public void SetPreferredHardwareSampleRate(int sampleRate) {
        int clamped = sampleRate >= 44100 && sampleRate <= 192000 ? sampleRate : 0;
        PreferredHardwareSampleRate = clamped;
    }

    /// <summary>
    /// Requests a smooth clickless crossfade on the next rendered audio block.
    /// </summary>
    public void RequestSmoothTransition() {
        lock (renderLock) {
            ArmCrossfadeLocked();
        }
    }


    /// <inheritdoc/>
    public void Dispose() {
        isDisposed = true;
        lock (renderLock) {
            IsPlaying = false;
            if (ReferenceEquals(VirtualizerFilter.PreHrtfBusProcessor, compositePreHrtfBus) ||
                ReferenceEquals(VirtualizerFilter.PreHrtfBusProcessor, lgsrStage) ||
                ReferenceEquals(VirtualizerFilter.PreHrtfBusProcessor, neuralStemStage)) {
                VirtualizerFilter.PreHrtfBusProcessor = null;
            }
            liveNeuralSources = Array.Empty<Source>();
            liveNeuralSourceRoles = Array.Empty<NeuralStemRole>();
            hasDiscreteLiveVocalSource = false;
            isRenderingLiveNeuralSources = false;
            progressiveNeuralUpdater = null;
            cachedHybridTrack = null;
            cachedHybrid714Buses = null;
            listener?.DetachAllSources();
            listener = null;
            currentTrack = null;
            sceneHub.BindDecoder(null);
            virtualizerRenderer.Dispose();
            autoEqPostStage.Dispose();
            hptfNotchPostStage.Dispose();
            filterStudioPostStage.Dispose();
            iso226PostStage.Dispose();
            bs1770PostStage.Dispose();
            spatialDialogPostStage.Dispose();
            limiterPostStage.Dispose();
            truePeakLimiterPostStage.Dispose();
            parametricUpmixerStage.Dispose();
            neuralStemStage.Dispose();
            lgsrStage.Dispose();
            vocalMixMatchStage.Dispose();
            manualHeadTracker.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
