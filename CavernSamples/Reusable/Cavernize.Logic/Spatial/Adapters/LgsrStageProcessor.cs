using Cavern;
using Cavern.Restoration;
using Cavern.Spatial;
using Cavern.Utilities;
using Cavern.Virtualizer;

namespace Cavernize.Logic.Spatial.Adapters;

/// <summary>
/// Slot 2C stage processor (<c>Priority = 400</c>, <c>SupportsAtmosAware = true</c>) &amp; Pre-HRTF Virtual Speaker Bus
/// processor (<see cref="IPreHrtfBusProcessor"/>) for W09 Lossless-Guided Atmos Restoration (<c>LGSR</c>).
/// <para>
/// Consumes Slot 1's <see cref="ILosslessReferenceProvider"/> and live per-block E-AC-3 <c>CouplingStartHz</c>/<c>SpxStartHz</c>
/// metadata, applying phase-preserving coherence spectral fusion &amp; HF Soft-Ratio ISS directly on the Pre-HRTF Virtual
/// Speaker Bus (preserving JOC cancellation, Atmos dynamics via Envelope Lock, and FLAC Clipping Guard), with automatic
/// bypass on already-lossless streams (TrueHD/ADM/FLAC/WAV/LAF).
/// </para>
/// </summary>
public sealed class LgsrStageProcessor : ISpatialStageProcessor, IPreHrtfBusProcessor, ITransientSeekResettable {
    readonly object stateLock = new();
    LgsrSpectralFusionEngine fusionEngine = new(Listener.DefaultSampleRate, 16);
    LgsrConfig config = LgsrConfig.Default;
    ILosslessReferenceProvider losslessReference;
    SpatialProgramMetadata activeMetadata = SpatialProgramMetadata.CreateDefault();
    int sampleRate = Listener.DefaultSampleRate;
    int sourceTrackSampleRate = Listener.DefaultSampleRate;

    // W63.1: Pre-allocated 0-alloc Pre-HRTF / Direct-2.0 micro-lag lock (±2048 smp, fixing JOC-QMF + 6DoF delay)
    const int MicroLagMaxSamples = 2048;
    const int MicroLagWindowSamples = 4096;
    const int MicroLagCaptureSamples = MicroLagWindowSamples + 2 * MicroLagMaxSamples; // 8192 (~170 ms @ 48 kHz)
    const int MicroLagFftSize = 8192;
    const int MicroLagHalfFft = MicroLagFftSize >> 1;
    const float MicroLagMinCorrelation = 0.22f;
    const int MicroLagMaxRetries = 2;

    readonly float[] microLagBusBuf = new float[MicroLagCaptureSamples];
    readonly float[] microLagRefBuf = new float[MicroLagCaptureSamples];
    readonly Complex[] microLagFftBuf = new Complex[MicroLagFftSize];
    readonly Complex[] microLagSpecA = new Complex[MicroLagHalfFft + 1];
    readonly Complex[] microLagSpecB = new Complex[MicroLagHalfFft + 1];
    readonly double[] microLagRefSqPrefix = new double[MicroLagCaptureSamples + 1];
    readonly ThreadSafeFFTCache microLagFftCache = new(MicroLagFftSize);

    // Track position cursor synchronized on every SpatialSceneFrame.BeginBlock prior to Listener.Render()
    long activeBlockTrackSamplePos;
    double preHrtfSampleCursorExact;
    bool activeTrackAlreadyLossless;
    bool? explicitLosslessOverride;
    bool lastBlockActivePreHrtf;
    bool awaitingTwinDiscovery;
    bool lastBlockStandbyDelay;
    bool lastBlockDryWola;
    bool pendingStandbyPromote;
    bool lastProcessedDirectMode;
    bool hasLastProcessedMode;

    int microLagCapturePos;
    double microLagOffsetSamples;
    float microLagCorrelation;
    bool microLagCalibrated;
    bool microLagBypassed;
    int microLagRetryCount;

    // Pre-allocated zero-GC scratch arrays for Pre-HRTF Virtual Speaker Bus, rate-matched ref reads & Direct 2.0 stereo fallback
    const int InitialScratchCapacity = 8192;
    readonly bool[] lfeScratch = new bool[LgsrSpectralFusionEngine.MaxBusChannels];
    readonly float[] panRightScratch = new float[LgsrSpectralFusionEngine.MaxBusChannels];
    readonly float[][] stereoBusScratch = new float[2][];
    float[] refLeftScratch = new float[InitialScratchCapacity];
    float[] refRightScratch = new float[InitialScratchCapacity];
    float[] refResampleSrcL = new float[InitialScratchCapacity];
    float[] refResampleSrcR = new float[InitialScratchCapacity];

    /// <inheritdoc/>
    public string StageId => "lgsr-slot2c-lossless-fusion";

    /// <inheritdoc/>
    public string DisplayName => "Lossless-Guided Atmos Restoration (Slot 2C LGSR)";

    /// <inheritdoc/>
    public int Priority => 400;

    /// <inheritdoc/>
    public bool IsEnabled { get; set; } = true;

    /// <inheritdoc/>
    public bool SupportsAtmosAware => true;

    /// <summary>Active immutable Slot 2C LGSR configuration.</summary>
    public LgsrConfig Config {
        get {
            lock (stateLock) {
                return config;
            }
        }
    }

    /// <summary>Measured Pre-HRTF / Direct-2.0 micro-lag offset in bus samples (e.g. -1232 smp for JOC-QMF + 6DoF).</summary>
    public double MicroLagOffsetSamples {
        get {
            lock (stateLock) {
                return microLagOffsetSamples;
            }
        }
    }

    /// <summary>Peak normalized correlation achieved by the 1-shot Pre-HRTF micro-lag lock in <c>[0; 1]</c>.</summary>
    public float MicroLagCorrelation {
        get {
            lock (stateLock) {
                return microLagCorrelation;
            }
        }
    }

    /// <summary>True once 1-shot micro-lag lock succeeded with correlation &gt;= 0.22 (false while calibrating or bypassed).</summary>
    public bool IsMicroLagLocked {
        get {
            lock (stateLock) {
                return microLagCalibrated && !microLagBypassed;
            }
        }
    }

    /// <summary>True when LGSR is armed and actively restoring a lossy stream using a synced lossless twin.</summary>
    public bool IsActivelyRestoring {
        get {
            lock (stateLock) {
                return IsEnabled
                    && config.Enabled
                    && !(config.BypassOnAlreadyLossless && activeTrackAlreadyLossless)
                    && losslessReference != null
                    && losslessReference.HasSyncedLosslessTwin
                    && losslessReference.SyncConfidence >= config.MinSyncConfidence;
            }
        }
    }

    /// <summary>
    /// True while a lossy Atmos stream is awaiting background FLAC twin discovery and holds a bit-exact
    /// 512-sample zero-FFT COLA standby delay so mid-playback twin attachment has zero latency jump or glitch.
    /// </summary>
    public bool IsStandbyDelayActive {
        get {
            lock (stateLock) {
                return IsEnabled
                    && config.Enabled
                    && config.AutoDiscoverTwin
                    && !(config.BypassOnAlreadyLossless && activeTrackAlreadyLossless)
                    && awaitingTwinDiscovery
                    && (losslessReference == null ||
                        !losslessReference.HasSyncedLosslessTwin ||
                        losslessReference.SyncConfidence < config.MinSyncConfidence);
            }
        }
    }

    /// <summary>Exact WOLA latency in samples (<c>512</c>) when LGSR is armed or in COLA standby delay, else <c>0</c>.</summary>
    public int ActiveLatencySamples => (IsActivelyRestoring || IsStandbyDelayActive) ? LgsrSpectralFusionEngine.LatencySamples : 0;

    /// <summary>
    /// Exact WOLA latency in samples (<c>512</c>) actually applied on the most recently processed Pre-HRTF or
    /// Direct 2.0 block (immediately readable by downstream <see cref="NeuralStemStageProcessor"/> on the same block).
    /// </summary>
    public int LastAppliedLatencySamples {
        get {
            lock (stateLock) {
                return (lastBlockActivePreHrtf || lastBlockStandbyDelay || lastBlockDryWola)
                    ? LgsrSpectralFusionEngine.LatencySamples
                    : 0;
            }
        }
    }

    /// <summary>Creates the Slot 2C LGSR stage processor.</summary>
    public LgsrStageProcessor() {
        stereoBusScratch[0] = new float[InitialScratchCapacity];
        stereoBusScratch[1] = new float[InitialScratchCapacity];
        ApplyConfig(LgsrConfig.Default);
    }

    /// <summary>Applies a validated <see cref="LgsrConfig"/> cleanly without audio glitches.</summary>
    public void ApplyConfig(LgsrConfig newConfig) {
        LgsrConfig safe = (newConfig ?? LgsrConfig.Default).Sanitize();
        lock (stateLock) {
            config = safe;
            fusionEngine.IsEnabled = safe.Enabled;
            fusionEngine.FusionStrength = safe.FusionStrength;
            fusionEngine.DynamicEnvelopeLock = safe.DynamicEnvelopeLock;
            fusionEngine.ClippingGuardEnabled = safe.ClippingGuardEnabled;
            fusionEngine.UseBitstreamGuide = safe.UseBitstreamCouplingSpxGuide;
        }
    }

    /// <summary>Arms or disarms the zero-FFT 512-sample COLA standby delay while background twin discovery runs.</summary>
    public void SetAwaitingTwinDiscovery(bool awaiting) {
        lock (stateLock) {
            awaitingTwinDiscovery = awaiting;
            if (!awaiting && !lastBlockActivePreHrtf) {
                lastBlockStandbyDelay = false;
            }
        }
    }

    /// <summary>
    /// Re-arms the 1-shot Pre-HRTF micro-lag calibration (e.g., when 6DoF propagation delay or room size changes)
    /// while preserving the 512-sample COLA delay line continuously with zero audible glitch.
    /// </summary>
    public void RequestMicroLagRecalibration() {
        lock (stateLock) {
            ResetMicroLagStateLocked();
        }
    }

    /// <summary>Binds the Slot 1 <see cref="ILosslessReferenceProvider"/> (typically <see cref="UniversalLosslessTwinProvider"/>).</summary>
    public void BindLosslessReference(ILosslessReferenceProvider provider) {
        lock (stateLock) {
            bool canPreserveStandby = provider != null
                && provider.HasSyncedLosslessTwin
                && provider.SyncConfidence >= config.MinSyncConfidence
                && lastBlockStandbyDelay
                && fusionEngine.IsStandbyPrimed;
            losslessReference = provider;
            ResetMicroLagStateLocked();
            if (canPreserveStandby) {
                // Keep zero-FFT COLA standby primed during the ~170 ms micro-lag lock, then promote cleanly at inFill==0
                awaitingTwinDiscovery = false;
                pendingStandbyPromote = true;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
            } else {
                fusionEngine.Reset();
                if (provider != null) {
                    awaitingTwinDiscovery = false;
                }
                pendingStandbyPromote = false;
                lastBlockStandbyDelay = false;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
            }
        }
    }

    /// <summary>Updates whether the active track is natively lossless (TrueHD, DAMF/ADM, FLAC, WAV/PCM, LAF).</summary>
    public void SetActiveTrackLosslessStatus(bool isAlreadyLossless) {
        lock (stateLock) {
            explicitLosslessOverride = isAlreadyLossless;
            activeTrackAlreadyLossless = isAlreadyLossless;
            if (isAlreadyLossless) {
                awaitingTwinDiscovery = false;
                pendingStandbyPromote = false;
                lastBlockStandbyDelay = false;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
            }
        }
    }

    /// <summary>Clears any explicit lossless override so <see cref="Configure"/> derives status from decoder metadata.</summary>
    public void ClearExplicitLosslessStatus() {
        lock (stateLock) {
            explicitLosslessOverride = null;
        }
    }

    /// <summary>Sets the decoded source track sample rate so track cursors map accurately onto the lossless twin rate.</summary>
    public void SetSourceTrackSampleRate(int trackSampleRate) {
        int safeRate = trackSampleRate >= 8000 ? trackSampleRate : Listener.DefaultSampleRate;
        lock (stateLock) {
            sourceTrackSampleRate = safeRate;
        }
    }

    /// <inheritdoc/>
    public void Configure(int sampleRate, SpatialProgramMetadata metadata) {
        lock (stateLock) {
            int safeRate = sampleRate >= 8000
                ? sampleRate
                : (this.sampleRate >= 8000 ? this.sampleRate : Listener.DefaultSampleRate);
            activeMetadata = metadata;
            activeTrackAlreadyLossless = explicitLosslessOverride ?? !metadata.IsLossySpatialStream;
            EnsureFusionSampleRateLocked(safeRate);
            fusionEngine.BitstreamCouplingHz = metadata.CouplingStartHz;
            fusionEngine.BitstreamSpxHz = metadata.SpxStartHz;
        }
    }

    /// <inheritdoc/>
    public void Process(SpatialSceneFrame frame) {
        if (frame == null || !IsEnabled) {
            return;
        }
        lock (stateLock) {
            activeMetadata = frame.Metadata;
            activeBlockTrackSamplePos = frame.TrackSamplePosition;
            int providerSr = losslessReference != null && losslessReference.SampleRate >= 8000
                ? losslessReference.SampleRate
                : sourceTrackSampleRate;
            int srcSr = sourceTrackSampleRate >= 8000 ? sourceTrackSampleRate : providerSr;
            preHrtfSampleCursorExact = providerSr == srcSr
                ? frame.TrackSamplePosition
                : frame.TrackSamplePosition * (providerSr / (double)srcSr);
            fusionEngine.BitstreamCouplingHz = frame.Metadata.CouplingStartHz;
            fusionEngine.BitstreamSpxHz = frame.Metadata.SpxStartHz;

            // Mirror latest LGSR & bitstream telemetry into SpatialSceneFrame.Telemetry
            LgsrRuntimeTelemetry rt = fusionEngine.Telemetry;
            SoundfieldTelemetry tel = frame.Telemetry;
            bool activelyFusing = lastBlockActivePreHrtf && microLagCalibrated && !microLagBypassed;
            tel.LgsrCoherence = activelyFusing ? rt.AverageCoherence : 0f;
            tel.LgsrFusionRatio = activelyFusing ? rt.ActiveFusionRatio : 0f;
            tel.LgsrCouplingHz = frame.Metadata.CouplingStartHz;
            tel.LgsrSpxHz = frame.Metadata.SpxStartHz;
            if (losslessReference is UniversalLosslessTwinProvider twin && twin.HasSyncedLosslessTwin) {
                SubSampleSyncResult sr = twin.SyncResult;
                tel.LgsrSyncOffsetSamples = (float)sr.BaseOffsetSamples;
                tel.LgsrDriftPpm = (float)sr.DriftPpm;
            }
            frame.Telemetry = tel;
        }
    }

    /// <summary>
    /// Pre-HRTF Virtual Speaker Bus entry point called directly by <see cref="VirtualizerFilter.Process"/>
    /// right after de-interleaving virtual speaker feeds and BEFORE ISM reflections &amp; HRIR convolution.
    /// Zero heap allocations in steady-state playback.
    /// </summary>
    public void ProcessPreHrtfBus(
        float[][] virtualChannels,
        VirtualChannel[] channelLayout,
        int channelCount,
        int blockSize,
        int sampleRate) {
        if (virtualChannels == null || channelLayout == null || channelCount <= 0 || blockSize <= 0) {
            return;
        }

        lock (stateLock) {
            if (!IsEnabled || !config.Enabled || (config.BypassOnAlreadyLossless && activeTrackAlreadyLossless)) {
                lastBlockActivePreHrtf = false;
                lastBlockStandbyDelay = false;
                lastBlockDryWola = false;
                return;
            }
            if (hasLastProcessedMode && lastProcessedDirectMode) {
                ResetMicroLagStateLocked();
            }
            hasLastProcessedMode = true;
            lastProcessedDirectMode = false;

            int busSr = sampleRate >= 8000 ? sampleRate : this.sampleRate;
            int count = Math.Min(channelCount, LgsrSpectralFusionEngine.MaxBusChannels);
            ILosslessReferenceProvider provider = losslessReference;
            if (provider == null || !provider.HasSyncedLosslessTwin || provider.SyncConfidence < config.MinSyncConfidence) {
                if (awaitingTwinDiscovery && config.AutoDiscoverTwin) {
                    EnsureFusionSampleRateLocked(busSr);
                    for (int c = 0; c < count; c++) {
                        lfeScratch[c] = channelLayout[c].isLfe;
                    }
                    fusionEngine.ProcessStandbyDelayInPlace(virtualChannels, lfeScratch, count, blockSize);
                    lastBlockStandbyDelay = true;
                    lastBlockActivePreHrtf = false;
                    lastBlockDryWola = false;
                    return;
                }
                lastBlockActivePreHrtf = false;
                lastBlockStandbyDelay = false;
                lastBlockDryWola = false;
                return;
            }

            EnsureFusionSampleRateLocked(busSr);
            EnsureScratchCapacity(blockSize);

            int providerSr = provider.SampleRate >= 8000 ? provider.SampleRate : busSr;
            double cursor = preHrtfSampleCursorExact;
            preHrtfSampleCursorExact += blockSize * (providerSr / (double)busSr);

            for (int c = 0; c < count; c++) {
                VirtualChannel vc = channelLayout[c];
                lfeScratch[c] = vc.isLfe;
                float yawRad = vc.y * VectorExtensions.Deg2Rad;
                float pitchRad = vc.x * VectorExtensions.Deg2Rad;
                panRightScratch[c] = MathF.Sin(yawRad) * MathF.Cos(pitchRad);
            }

            // 1. 0-alloc Pre-HRTF micro-lag calibration while holding bit-exact 512-smp zero-FFT COLA delay
            if (!microLagCalibrated) {
                if (TryReadRateMatchedReferenceLocked(provider, cursor, blockSize, busSr)) {
                    AccumulateMicroLagBusSamplesLocked(virtualChannels, lfeScratch, count, blockSize);
                }
                fusionEngine.ProcessStandbyDelayInPlace(virtualChannels, lfeScratch, count, blockSize);
                lastBlockStandbyDelay = true;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
                if (microLagCalibrated && !microLagBypassed) {
                    pendingStandbyPromote = true;
                }
                return;
            }

            // 2. Clean bypass when micro-lag correlation < 0.22 (zero HF artifacts, exact 512-smp continuity)
            if (microLagBypassed) {
                fusionEngine.ProcessStandbyDelayInPlace(virtualChannels, lfeScratch, count, blockSize);
                lastBlockStandbyDelay = true;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
                return;
            }

            // 3. Wait for clean hop boundary (inFill == 0) before promoting standby -> active WOLA
            if (pendingStandbyPromote || lastBlockStandbyDelay) {
                if (fusionEngine.IsStandbyPrimed && fusionEngine.CurrentHopFill == 0) {
                    fusionEngine.TransitionFromStandbyToActive();
                    pendingStandbyPromote = false;
                    lastBlockStandbyDelay = false;
                } else {
                    fusionEngine.ProcessStandbyDelayInPlace(virtualChannels, lfeScratch, count, blockSize);
                    lastBlockStandbyDelay = true;
                    lastBlockActivePreHrtf = false;
                    lastBlockDryWola = false;
                    return;
                }
            }

            double alignedCursor = cursor + microLagOffsetSamples * (providerSr / (double)busSr);
            bool hasRef = TryReadRateMatchedReferenceLocked(provider, alignedCursor, blockSize, busSr);

            fusionEngine.ProcessPreHrtfBusInPlace(
                virtualChannels,
                lfeScratch,
                panRightScratch,
                count,
                blockSize,
                hasRef ? refLeftScratch : null,
                hasRef ? refRightScratch : null,
                hasRef ? provider.SyncConfidence : 0f);
            lastBlockStandbyDelay = false;
            lastBlockActivePreHrtf = hasRef;
            lastBlockDryWola = !hasRef;
        }
    }

    /// <summary>
    /// Direct 2.0 stereo fallback when Headphone Virtualizer is bypassed (ensures lossless-guided restoration still
    /// works cleanly in stereo speaker / USB DAC Direct 2.0 mode without double-processing in binaural mode).
    /// </summary>
    public void ProcessDirectStereoFallback(
        float[] interleavedStereo,
        int offset,
        int frameCount,
        long trackSamplePos,
        int outputSampleRate = 0) {
        if (interleavedStereo == null || frameCount <= 0) {
            return;
        }
        lock (stateLock) {
            if (!IsEnabled || !config.Enabled || (config.BypassOnAlreadyLossless && activeTrackAlreadyLossless)) {
                lastBlockActivePreHrtf = false;
                lastBlockStandbyDelay = false;
                lastBlockDryWola = false;
                return;
            }
            if (hasLastProcessedMode && !lastProcessedDirectMode) {
                ResetMicroLagStateLocked();
            }
            hasLastProcessedMode = true;
            lastProcessedDirectMode = true;

            int busSr = outputSampleRate >= 8000 ? outputSampleRate : sampleRate;
            ILosslessReferenceProvider provider = losslessReference;
            if (provider == null || !provider.HasSyncedLosslessTwin || provider.SyncConfidence < config.MinSyncConfidence) {
                if (awaitingTwinDiscovery && config.AutoDiscoverTwin) {
                    EnsureFusionSampleRateLocked(busSr);
                    EnsureScratchCapacity(frameCount);
                    float[] stL = stereoBusScratch[0];
                    float[] stR = stereoBusScratch[1];
                    for (int i = 0; i < frameCount; i++) {
                        int idx = offset + i * 2;
                        stL[i] = interleavedStereo[idx];
                        stR[i] = interleavedStereo[idx + 1];
                    }
                    lfeScratch[0] = false;
                    lfeScratch[1] = false;
                    fusionEngine.ProcessStandbyDelayInPlace(stereoBusScratch, lfeScratch, 2, frameCount);
                    for (int i = 0; i < frameCount; i++) {
                        int idx = offset + i * 2;
                        interleavedStereo[idx] = stL[i];
                        interleavedStereo[idx + 1] = stR[i];
                    }
                    lastBlockStandbyDelay = true;
                    lastBlockActivePreHrtf = false;
                    lastBlockDryWola = false;
                    return;
                }
                lastBlockActivePreHrtf = false;
                lastBlockStandbyDelay = false;
                lastBlockDryWola = false;
                return;
            }

            EnsureFusionSampleRateLocked(busSr);
            EnsureScratchCapacity(frameCount);

            int providerSr = provider.SampleRate >= 8000 ? provider.SampleRate : busSr;
            int srcSr = sourceTrackSampleRate >= 8000 ? sourceTrackSampleRate : providerSr;
            double startProviderPos = providerSr == srcSr
                ? trackSamplePos
                : trackSamplePos * (providerSr / (double)srcSr);

            float[] chL = stereoBusScratch[0];
            float[] chR = stereoBusScratch[1];
            for (int i = 0; i < frameCount; i++) {
                int idx = offset + i * 2;
                chL[i] = interleavedStereo[idx];
                chR[i] = interleavedStereo[idx + 1];
            }
            lfeScratch[0] = false;
            lfeScratch[1] = false;
            panRightScratch[0] = -1f;
            panRightScratch[1] = 1f;

            // 1. 0-alloc Direct-2.0 micro-lag lock (e.g., -1232 smp Listener/JOC delay vs AudioReader)
            if (!microLagCalibrated) {
                if (TryReadRateMatchedReferenceLocked(provider, startProviderPos, frameCount, busSr)) {
                    AccumulateMicroLagBusSamplesLocked(stereoBusScratch, lfeScratch, 2, frameCount);
                }
                fusionEngine.ProcessStandbyDelayInPlace(stereoBusScratch, lfeScratch, 2, frameCount);
                for (int i = 0; i < frameCount; i++) {
                    int idx = offset + i * 2;
                    interleavedStereo[idx] = chL[i];
                    interleavedStereo[idx + 1] = chR[i];
                }
                lastBlockStandbyDelay = true;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
                if (microLagCalibrated && !microLagBypassed) {
                    pendingStandbyPromote = true;
                }
                return;
            }

            if (microLagBypassed) {
                fusionEngine.ProcessStandbyDelayInPlace(stereoBusScratch, lfeScratch, 2, frameCount);
                for (int i = 0; i < frameCount; i++) {
                    int idx = offset + i * 2;
                    interleavedStereo[idx] = chL[i];
                    interleavedStereo[idx + 1] = chR[i];
                }
                lastBlockStandbyDelay = true;
                lastBlockActivePreHrtf = false;
                lastBlockDryWola = false;
                return;
            }

            if (pendingStandbyPromote || lastBlockStandbyDelay) {
                if (fusionEngine.IsStandbyPrimed && fusionEngine.CurrentHopFill == 0) {
                    fusionEngine.TransitionFromStandbyToActive();
                    pendingStandbyPromote = false;
                    lastBlockStandbyDelay = false;
                } else {
                    fusionEngine.ProcessStandbyDelayInPlace(stereoBusScratch, lfeScratch, 2, frameCount);
                    for (int i = 0; i < frameCount; i++) {
                        int idx = offset + i * 2;
                        interleavedStereo[idx] = chL[i];
                        interleavedStereo[idx + 1] = chR[i];
                    }
                    lastBlockStandbyDelay = true;
                    lastBlockActivePreHrtf = false;
                    lastBlockDryWola = false;
                    return;
                }
            }

            double alignedPos = startProviderPos + microLagOffsetSamples * (providerSr / (double)busSr);
            bool hasRef = TryReadRateMatchedReferenceLocked(provider, alignedPos, frameCount, busSr);

            fusionEngine.ProcessPreHrtfBusInPlace(
                stereoBusScratch,
                lfeScratch,
                panRightScratch,
                2,
                frameCount,
                hasRef ? refLeftScratch : null,
                hasRef ? refRightScratch : null,
                hasRef ? provider.SyncConfidence : 0f);

            for (int i = 0; i < frameCount; i++) {
                int idx = offset + i * 2;
                interleavedStereo[idx] = chL[i];
                interleavedStereo[idx + 1] = chR[i];
            }
            lastBlockStandbyDelay = false;
            lastBlockActivePreHrtf = hasRef;
            lastBlockDryWola = !hasRef;
        }
    }

    /// <summary>Builds a fresh diagnostic snapshot for <see cref="SpatialSceneHub.LgsrDiagnostics"/>.</summary>
    public LgsrDiagnostics BuildDiagnosticsSnapshot() {
        lock (stateLock) {
            LgsrRuntimeTelemetry rt = fusionEngine.Telemetry;
            LosslessTwinVerificationState state = LosslessTwinVerificationState.None;
            string twinName = string.Empty;
            string twinFmt = string.Empty;
            double offsetSamples = 0.0;
            float offsetMs = 0f;
            float driftPpm = 0f;
            float confidence = 0f;

            if (activeTrackAlreadyLossless && config.BypassOnAlreadyLossless) {
                state = LosslessTwinVerificationState.BypassedAlreadyLossless;
            } else if (losslessReference is UniversalLosslessTwinProvider twin) {
                state = twin.VerificationState;
                twinName = twin.Metadata?.FileName ?? string.Empty;
                twinFmt = twin.Metadata?.FormatSummary ?? string.Empty;
                SubSampleSyncResult sr = twin.SyncResult;
                offsetSamples = sr.BaseOffsetSamples;
                offsetMs = sampleRate > 0 ? (float)(sr.BaseOffsetSamples * 1000.0 / sampleRate) : 0f;
                driftPpm = (float)sr.DriftPpm;
                confidence = sr.Confidence;
            } else if (losslessReference != null && losslessReference.HasSyncedLosslessTwin) {
                state = LosslessTwinVerificationState.Synced;
                twinName = Path.GetFileName(losslessReference.TwinFilePath ?? string.Empty);
                confidence = losslessReference.SyncConfidence;
            }

            bool activelyFusing = lastBlockActivePreHrtf && microLagCalibrated && !microLagBypassed;
            return new LgsrDiagnostics {
                State = state,
                IsActivePreHrtf = activelyFusing && state == LosslessTwinVerificationState.Synced,
                TwinFileName = twinName,
                TwinFormatSummary = twinFmt,
                SyncOffsetSamples = offsetSamples,
                SyncOffsetMs = offsetMs,
                DriftPpm = driftPpm,
                SyncConfidence = confidence,
                CouplingStartHz = activeMetadata.CouplingStartHz > 0f ? activeMetadata.CouplingStartHz : rt.EffectiveCouplingHz,
                SpxStartHz = activeMetadata.SpxStartHz > 0f ? activeMetadata.SpxStartHz : rt.EffectiveSpxHz,
                AverageCoherence = activelyFusing ? rt.AverageCoherence : 0f,
                ActiveFusionRatio = activelyFusing ? rt.ActiveFusionRatio : 0f,
                DynamicEnvelopeLockDb = activelyFusing ? rt.DynamicEnvelopeLockDb : 0f,
                ClippingGuardActive = activelyFusing && rt.ClippingGuardActive,
                RestoredHfEnergyDb = activelyFusing ? rt.RestoredHfEnergyDb : 0f
            };
        }
    }

    /// <inheritdoc/>
    public void Reset() {
        lock (stateLock) {
            fusionEngine.Reset();
            activeBlockTrackSamplePos = 0L;
            preHrtfSampleCursorExact = 0.0;
            pendingStandbyPromote = false;
            lastBlockActivePreHrtf = false;
            lastBlockStandbyDelay = false;
            lastBlockDryWola = false;
            ResetMicroLagStateLocked();
        }
    }

    /// <inheritdoc/>
    public void ResetTransientForSeek() {
        lock (stateLock) {
            fusionEngine.ResetTransientForSeek();
            activeBlockTrackSamplePos = 0L;
            preHrtfSampleCursorExact = 0.0;
            pendingStandbyPromote = false;
            lastBlockActivePreHrtf = false;
            lastBlockStandbyDelay = false;
            lastBlockDryWola = false;
            if (!microLagCalibrated) {
                microLagCapturePos = 0;
                microLagRetryCount = 0;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose() {
        lock (stateLock) {
            fusionEngine.Dispose();
            microLagFftCache.Dispose();
            losslessReference = null;
            lastBlockActivePreHrtf = false;
            lastBlockStandbyDelay = false;
            lastBlockDryWola = false;
        }
    }

    void ResetMicroLagStateLocked() {
        microLagCapturePos = 0;
        microLagOffsetSamples = 0.0;
        microLagCorrelation = 0f;
        microLagCalibrated = false;
        microLagBypassed = false;
        microLagRetryCount = 0;
    }

    void AccumulateMicroLagBusSamplesLocked(float[][] busChannels, bool[] isLfe, int chCount, int sampleCount) {
        // Compute mono downmix of non-LFE bus & FLAC reference; skip pure digital silence before starting capture
        double blkEnergy = 0.0;
        int take = Math.Min(sampleCount, MicroLagCaptureSamples - microLagCapturePos);
        if (take <= 0) {
            SolveMicroLagLocked();
            return;
        }

        int pos = microLagCapturePos;
        for (int i = 0; i < take; i++) {
            float sum = 0f;
            for (int c = 0; c < chCount; c++) {
                if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                    continue;
                }
                sum += busChannels[c][i];
            }
            float refMono = 0.5f * (refLeftScratch[i] + refRightScratch[i]);
            microLagBusBuf[pos + i] = sum;
            microLagRefBuf[pos + i] = refMono;
            blkEnergy += sum * sum;
        }

        // Do not fill capture window with leading silence (wait for audible program energy >= -55 dBFS)
        if (pos == 0 && (blkEnergy / Math.Max(1, take)) < 3e-6) {
            return;
        }

        microLagCapturePos = pos + take;
        if (microLagCapturePos >= MicroLagCaptureSamples) {
            SolveMicroLagLocked();
        }
    }

    void SolveMicroLagLocked() {
        // Exact 0-alloc linear cross-correlation over lag in [-2048 .. +2048] using ONE packed forward 8192-pt FFT + ONE IFFT.
        // Convention: bus[2048 + n] ~= ref[2048 + n + lag] => read reference at (cursor + lag).
        double busMean = 0.0;
        double refMean = 0.0;
        for (int i = 0; i < MicroLagWindowSamples; i++) {
            busMean += microLagBusBuf[MicroLagMaxSamples + i];
        }
        busMean /= MicroLagWindowSamples;
        for (int i = 0; i < MicroLagCaptureSamples; i++) {
            refMean += microLagRefBuf[i];
        }
        refMean /= MicroLagCaptureSamples;

        double busEnergy = 0.0;
        microLagRefSqPrefix[0] = 0.0;
        for (int i = 0; i < MicroLagFftSize; i++) {
            float a = i < MicroLagWindowSamples ? (float)(microLagBusBuf[MicroLagMaxSamples + i] - busMean) : 0f;
            float b = (float)(microLagRefBuf[i] - refMean);
            busEnergy += a * (double)a;
            microLagRefSqPrefix[i + 1] = microLagRefSqPrefix[i] + b * (double)b;
            microLagFftBuf[i] = new Complex(a, b);
        }

        if (busEnergy < 1e-6 || microLagRefSqPrefix[MicroLagCaptureSamples] < 1e-6) {
            HandleMicroLagLowConfidenceLocked(0f);
            return;
        }

        microLagFftBuf.InPlaceFFT(microLagFftCache);

        // Unpack Hermitian spectra A[k] and B[k] from packed FFT
        microLagSpecA[0] = new Complex(microLagFftBuf[0].Real, 0f);
        microLagSpecB[0] = new Complex(microLagFftBuf[0].Imaginary, 0f);
        microLagSpecA[MicroLagHalfFft] = new Complex(microLagFftBuf[MicroLagHalfFft].Real, 0f);
        microLagSpecB[MicroLagHalfFft] = new Complex(microLagFftBuf[MicroLagHalfFft].Imaginary, 0f);
        for (int k = 1; k < MicroLagHalfFft; k++) {
            Complex z1 = microLagFftBuf[k];
            Complex z2 = microLagFftBuf[MicroLagFftSize - k];
            microLagSpecA[k] = new Complex(0.5f * (z1.Real + z2.Real), 0.5f * (z1.Imaginary - z2.Imaginary));
            microLagSpecB[k] = new Complex(0.5f * (z1.Imaginary + z2.Imaginary), 0.5f * (z2.Real - z1.Real));
        }

        // Cross-spectrum C[k] = conj(A[k]) * B[k] => c[m] = sum_n a[n] * b[(n + m) mod N]
        // At m = MicroLagMaxSamples + lag (m in [0 .. 4096]), c[m] = sum_{n=0}^{4095} bus[2048+n] * ref[2048+n+lag]
        microLagFftBuf[0] = new Complex(microLagSpecA[0].Real * microLagSpecB[0].Real, 0f);
        microLagFftBuf[MicroLagHalfFft] = new Complex(microLagSpecA[MicroLagHalfFft].Real * microLagSpecB[MicroLagHalfFft].Real, 0f);
        for (int k = 1; k < MicroLagHalfFft; k++) {
            Complex a = microLagSpecA[k];
            Complex b = microLagSpecB[k];
            float re = a.Real * b.Real + a.Imaginary * b.Imaginary;
            float im = a.Real * b.Imaginary - a.Imaginary * b.Real;
            microLagFftBuf[k] = new Complex(re, im);
            microLagFftBuf[MicroLagFftSize - k] = new Complex(re, -im);
        }
        microLagFftBuf.InPlaceIFFT(microLagFftCache);

        int bestLag = 0;
        double bestAbsCorr = 0.0;
        for (int lag = -MicroLagMaxSamples; lag <= MicroLagMaxSamples; lag++) {
            int startRef = MicroLagMaxSamples + lag;
            double refSliceEnergy = microLagRefSqPrefix[startRef + MicroLagWindowSamples] - microLagRefSqPrefix[startRef];
            if (refSliceEnergy < 1e-8) {
                continue;
            }
            double dot = microLagFftBuf[startRef].Real;
            double corr = Math.Abs(dot) / Math.Sqrt(busEnergy * refSliceEnergy);
            if (corr > bestAbsCorr) {
                bestAbsCorr = corr;
                bestLag = lag;
            }
        }

        float peakCorr = (float)Math.Clamp(bestAbsCorr, 0.0, 1.0);
        if (peakCorr >= MicroLagMinCorrelation) {
            microLagOffsetSamples = bestLag;
            microLagCorrelation = peakCorr;
            microLagCalibrated = true;
            microLagBypassed = false;
        } else {
            HandleMicroLagLowConfidenceLocked(peakCorr);
        }
    }

    void HandleMicroLagLowConfidenceLocked(float peakCorr) {
        microLagCorrelation = peakCorr;
        if (microLagRetryCount < MicroLagMaxRetries) {
            microLagRetryCount++;
            microLagCapturePos = 0;
            return;
        }
        microLagOffsetSamples = 0.0;
        microLagCalibrated = true;
        microLagBypassed = true;
    }

    void EnsureFusionSampleRateLocked(int targetRate) {
        int safeRate = targetRate >= 8000 ? targetRate : Listener.DefaultSampleRate;
        if (safeRate == sampleRate) {
            return;
        }
        sampleRate = safeRate;
        pendingStandbyPromote = false;
        lastBlockActivePreHrtf = false;
        lastBlockStandbyDelay = false;
        lastBlockDryWola = false;
        ResetMicroLagStateLocked();
        fusionEngine.Dispose();
        fusionEngine = new LgsrSpectralFusionEngine(safeRate, 16) {
            IsEnabled = config.Enabled,
            FusionStrength = config.FusionStrength,
            DynamicEnvelopeLock = config.DynamicEnvelopeLock,
            ClippingGuardEnabled = config.ClippingGuardEnabled,
            UseBitstreamGuide = config.UseBitstreamCouplingSpxGuide,
            BitstreamCouplingHz = activeMetadata.CouplingStartHz,
            BitstreamSpxHz = activeMetadata.SpxStartHz
        };
    }

    bool TryReadRateMatchedReferenceLocked(
        ILosslessReferenceProvider provider,
        double startProviderSample,
        int outFrames,
        int busSampleRate) {
        int providerSr = provider.SampleRate >= 8000 ? provider.SampleRate : busSampleRate;
        if (providerSr == busSampleRate) {
            long alignedPos = (long)Math.Round(startProviderSample);
            return provider.TryReadAlignedStereoBlock(alignedPos, refLeftScratch, refRightScratch, outFrames);
        }

        // Zero-GC 4-point Catmull-Rom cubic interpolation when bus sample rate differs from lossless twin rate
        // (e.g., 44.1 kHz lossy track on 48 kHz Virtualizer, or 48 kHz Atmos on 96/192 kHz USB DAC Direct 2.0)
        double step = providerSr / (double)busSampleRate;
        long baseIdx = (long)Math.Floor(startProviderSample) - 1L;
        int srcNeeded = (int)Math.Ceiling(outFrames * step) + 4;
        EnsureResampleScratchCapacity(srcNeeded);
        if (!provider.TryReadAlignedStereoBlock(baseIdx, refResampleSrcL, refResampleSrcR, srcNeeded)) {
            return false;
        }

        int maxIdx = srcNeeded - 1;
        double startLocal = startProviderSample - baseIdx;
        for (int i = 0; i < outFrames; i++) {
            double pos = startLocal + i * step;
            int idx = (int)Math.Floor(pos);
            float t = (float)(pos - idx);
            int i0 = Math.Clamp(idx - 1, 0, maxIdx);
            int i1 = Math.Clamp(idx, 0, maxIdx);
            int i2 = Math.Clamp(idx + 1, 0, maxIdx);
            int i3 = Math.Clamp(idx + 2, 0, maxIdx);
            refLeftScratch[i] = EvalCatmullRom(refResampleSrcL[i0], refResampleSrcL[i1], refResampleSrcL[i2], refResampleSrcL[i3], t);
            refRightScratch[i] = EvalCatmullRom(refResampleSrcR[i0], refResampleSrcR[i1], refResampleSrcR[i2], refResampleSrcR[i3], t);
        }
        return true;
    }

    static float EvalCatmullRom(float y0, float y1, float y2, float y3, float t) {
        float t2 = t * t;
        float t3 = t2 * t;
        return 0.5f * (
            (2f * y1) +
            (-y0 + y2) * t +
            (2f * y0 - 5f * y1 + 4f * y2 - y3) * t2 +
            (-y0 + 3f * y1 - 3f * y2 + y3) * t3);
    }

    void EnsureScratchCapacity(int count) {
        if (refLeftScratch.Length < count) {
            int alloc = Math.Max(InitialScratchCapacity, count);
            refLeftScratch = new float[alloc];
            refRightScratch = new float[alloc];
            stereoBusScratch[0] = new float[alloc];
            stereoBusScratch[1] = new float[alloc];
        }
    }

    void EnsureResampleScratchCapacity(int count) {
        if (refResampleSrcL.Length < count) {
            int alloc = Math.Max(InitialScratchCapacity, count);
            refResampleSrcL = new float[alloc];
            refResampleSrcR = new float[alloc];
        }
    }
}
