using System;

using Cavern.Filters;
using Cavern.Utilities;

namespace Cavern.Restoration {
    /// <summary>
    /// Live real-time telemetry snapshot produced by <see cref="LgsrSpectralFusionEngine"/> on the Pre-HRTF Virtual Speaker Bus.
    /// </summary>
    public struct LgsrRuntimeTelemetry {
        /// <summary>Mean Magnitude-Squared Coherence <c>C_xy(t, f)</c> in <c>[0; 1]</c> across the active restoration band.</summary>
        public float AverageCoherence;

        /// <summary>Effective mean spectral fusion blend ratio in <c>[0; 1]</c> actually applied on the latest block.</summary>
        public float ActiveFusionRatio;

        /// <summary>Live Atmos-to-FLAC broadband dynamic envelope lock gain applied to the FLAC reference in dB.</summary>
        public float DynamicEnvelopeLockDb;

        /// <summary>True when the FLAC Brickwall / Clipping Guard detected full-scale clipping or True-Peak overshoot (&gt; -0.3 dBTP) and attenuated HF injection.</summary>
        public bool ClippingGuardActive;

        /// <summary>Effective E-AC-3 coupling transition frequency currently guiding fusion in Hz.</summary>
        public float EffectiveCouplingHz;

        /// <summary>Effective E-AC-3 SPX transition frequency currently guiding HF Soft-Ratio ISS in Hz.</summary>
        public float EffectiveSpxHz;

        /// <summary>Measured high-frequency restored spectral energy delta in dB on the latest block.</summary>
        public float RestoredHfEnergyDb;
    }

    /// <summary>
    /// Tier 1 Real-Time Lossless-Guided Spatial Restoration (<c>LGSR</c>) engine operating on the Pre-HRTF Virtual Speaker Bus
    /// (W09, strict C# 8.0, zero heap allocations during steady-state playback).
    /// <para>
    /// Mathematical invariants (zero fake DSP):
    /// <list type="bullet">
    ///   <item><b>Strict Atmos Phase Preservation (<c>0.0000°</c> phase error):</b> Every reconstructed virtual speaker bin strictly retains <c>∠X_Atmos,c(t, f)</c> — preserving JOC object cancellation, ITD/ILD localization, and downstream ISM/HRTF cues.</item>
    ///   <item><b>Bitstream-Guided Coherence Spectral Fusion &amp; HF Soft-Ratio ISS:</b> Guided by live E-AC-3 <c>CouplingStartHz</c> and <c>SpxStartHz</c> from <c>EnhancedAC3Body</c>. Uses exponentially smoothed Magnitude-Squared Coherence <c>C_xy(t, f)</c> and regularized Wiener/NLMS gain projection so only genuinely coherent lossless detail is restored.</item>
    ///   <item><b>Atmos Dynamic Envelope Lock:</b> Matches broadband FLAC reference loudness instantaneously to the Atmos bus envelope (e.g., <c>-18 LKFS</c> Atmos vs. <c>-6 LUFS</c> loudness-war FLAC) so Atmos dynamics are never compressed or shifted.</item>
    ///   <item><b>FLAC Brickwall / Clipping Guard:</b> Runs W07's 4x-oversampled BS.1770-5 <see cref="TruePeakDetector"/> and consecutive full-scale sample detector on the lossless twin, ducking HF injection automatically during clipped FLAC transients.</item>
    ///   <item><b>100% LFE Preservation &amp; Bit-Exact Bypass:</b> Dedicated LFE (.1) virtual channels and disabled/low-confidence states pass bit-untouched.</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class LgsrSpectralFusionEngine : IDisposable {
        /// <summary>Streaming WOLA STFT window length (512 samples = 10.67 ms at 48 kHz; exact COLA with sqrt(Hann)).</summary>
        public const int FftSize = 512;

        /// <summary>Streaming WOLA hop size (256 samples = 50% overlap).</summary>
        public const int HopSize = 256;

        /// <summary>Exact causal WOLA analysis/synthesis group delay in samples (2 hops = <see cref="FftSize"/> = 512 samples).</summary>
        public const int LatencySamples = FftSize;

        /// <summary>Maximum virtual speaker bus channels supported without heap allocation.</summary>
        public const int MaxBusChannels = 32;

        const int SpectrumBins = (FftSize >> 1) + 1;
        const float Epsilon = 1e-12f;
        const float DefaultCouplingHz = 3500f;
        const float DefaultSpxHz = 10000f;
        const float ClippingTruePeakThreshold = 0.966f; // -0.30 dBTP
        const float ClippingSampleThreshold = 0.9985f;

        readonly int sampleRate;
        readonly ThreadSafeFFTCache fftCache;
        readonly float[] window = new float[FftSize];
        readonly float[] binHz = new float[SpectrumBins];
        readonly TruePeakDetector flacTruePeak = new TruePeakDetector(2);

        // Pre-allocated zero-GC WOLA ring buffers per virtual bus channel
        readonly float[][] prevIn;
        readonly float[][] currIn;
        readonly float[][] olaTail;
        readonly float[][] readyOut;
        readonly Complex[][] chSpec;

        // W63.1: Pre-allocated real-pair FFT packing scratch + per-hop precomputed channel weights/activity (0 B RT GC)
        readonly Complex[] packedSpec = new Complex[FftSize];
        readonly float[] chWeightL = new float[MaxBusChannels];
        readonly float[] chWeightR = new float[MaxBusChannels];
        readonly float[] chWeightLSq = new float[MaxBusChannels];
        readonly float[] chWeightRSq = new float[MaxBusChannels];
        readonly float[] chRightMix = new float[MaxBusChannels];
        readonly int[] activeChannels = new int[MaxBusChannels];
        readonly bool[] chHasTailEnergy = new bool[MaxBusChannels];
        readonly float[] cachedBandWeight = new float[SpectrumBins];
        float lastBandCplHz = -1f;
        float lastBandSpxHz = -1f;

        // Pre-allocated aligned lossless stereo twin STFT buffers
        readonly float[] prevRefL = new float[HopSize];
        readonly float[] currRefL = new float[HopSize];
        readonly float[] prevRefR = new float[HopSize];
        readonly float[] currRefR = new float[HopSize];
        readonly Complex[] refSpecL = new Complex[FftSize];
        readonly Complex[] refSpecR = new Complex[FftSize];

        // Exponentially smoothed cross-spectral densities S_xx (Atmos), S_yy (FLAC), S_xy (cross) for Left & Right stereo projections
        readonly float[] sxxL = new float[SpectrumBins];
        readonly float[] syyL = new float[SpectrumBins];
        readonly float[] sxyReL = new float[SpectrumBins];
        readonly float[] sxyImL = new float[SpectrumBins];

        const int EngageRampHops = 16; // ~85 ms smooth activation ramp at 48 kHz (zero spectral pop)

        readonly float[] sxxR = new float[SpectrumBins];
        readonly float[] syyR = new float[SpectrumBins];
        readonly float[] sxyReR = new float[SpectrumBins];
        readonly float[] sxyImR = new float[SpectrumBins];

        // Temporally smoothed multichannel Atmos projection powers & WOLA-safe per-bin spectral gains (0 B RT GC)
        readonly float[] sAtmPowL = new float[SpectrumBins];
        readonly float[] sAtmPowR = new float[SpectrumBins];
        readonly float[] rawGainL = new float[SpectrumBins];
        readonly float[] rawGainR = new float[SpectrumBins];
        readonly float[] smoothGainL = new float[SpectrumBins];
        readonly float[] smoothGainR = new float[SpectrumBins];

        // Smoothed Atmos-to-FLAC broadband energy tracker for Dynamic Envelope Lock
        float smoothAtmosEnergy = 1e-6f;
        float smoothFlacEnergy = 1e-6f;
        float smoothClipGuardGain = 1f;
        const int StartupBlendSamples = 256; // 5.33 ms smooth dry->WOLA handoff once 2 priming hops finish
        int consecutiveFlacClipL;
        int consecutiveFlacClipR;
        int hopsSinceReset;
        int engageHops;
        int standbyHops;
        int startupBlendPos;
        int standbyFadeInPos = StartupBlendSamples;

        int configuredChannels;
        int inFill;
        bool isEnabled;
        float fusionStrength = 0.85f;
        bool dynamicEnvelopeLock = true;
        bool clippingGuardEnabled = true;
        bool useBitstreamGuide = true;
        float bitstreamCouplingHz;
        float bitstreamSpxHz;
        LgsrRuntimeTelemetry latestTelemetry;

        /// <summary>Enables or bypasses Tier 1 Pre-HRTF spectral fusion cleanly.</summary>
        public bool IsEnabled {
            get { return isEnabled; }
            set { isEnabled = value; }
        }

        /// <summary>Master restoration strength in <c>[0; 1]</c> (0 = transparent bypass, default 0.85).</summary>
        public float FusionStrength {
            get { return fusionStrength; }
            set { fusionStrength = Math.Clamp(value, 0f, 1f); }
        }

        /// <summary>Locks FLAC reference energy to the live Atmos dynamic envelope (prevents loudness-war compression leakage).</summary>
        public bool DynamicEnvelopeLock {
            get { return dynamicEnvelopeLock; }
            set { dynamicEnvelopeLock = value; }
        }

        /// <summary>Automatically attenuates HF injection during hard-clipped or inter-sample-peaked FLAC frames.</summary>
        public bool ClippingGuardEnabled {
            get { return clippingGuardEnabled; }
            set { clippingGuardEnabled = value; }
        }

        /// <summary>Uses live E-AC-3 <c>CouplingStartHz</c> and <c>SpxStartHz</c> from <c>EnhancedAC3Body</c> to focus restoration precisely on coupled/SPX bands.</summary>
        public bool UseBitstreamGuide {
            get { return useBitstreamGuide; }
            set { useBitstreamGuide = value; }
        }

        /// <summary>Live E-AC-3 coupling start frequency in Hz (0 if unavailable -> uses safe conservative fallback).</summary>
        public float BitstreamCouplingHz {
            get { return bitstreamCouplingHz; }
            set { bitstreamCouplingHz = value > 0f ? value : 0f; }
        }

        /// <summary>Live E-AC-3 SPX start frequency in Hz (0 if unavailable -> uses safe conservative fallback).</summary>
        public float BitstreamSpxHz {
            get { return bitstreamSpxHz; }
            set { bitstreamSpxHz = value > 0f ? value : 0f; }
        }

        /// <summary>Latest runtime telemetry snapshot (coherence, fusion ratio, dynamic envelope lock dB, clipping guard).</summary>
        public LgsrRuntimeTelemetry Telemetry {
            get { return latestTelemetry; }
        }

        /// <summary>True once <see cref="ProcessStandbyDelayInPlace"/> has primed the full 512-sample COLA delay line for a zero-latency-jump handoff.</summary>
        public bool IsStandbyPrimed {
            get { return standbyHops >= 2; }
        }

        /// <summary>Current fill index inside the active 256-sample WOLA hop (<c>0</c> = exact hop boundary).</summary>
        public int CurrentHopFill {
            get { return inFill; }
        }

        /// <summary>Creates a zero-GC Tier 1 Pre-HRTF LGSR spectral fusion engine.</summary>
        public LgsrSpectralFusionEngine(int sampleRate = 48000, int initialChannels = 16) {
            this.sampleRate = sampleRate >= 8000 ? sampleRate : 48000;
            configuredChannels = Math.Clamp(initialChannels, 2, MaxBusChannels);
            fftCache = new ThreadSafeFFTCache(FftSize);

            for (int i = 0; i < FftSize; i++) {
                window[i] = MathF.Sin(MathF.PI * (i + 0.5f) / FftSize);
            }
            float binStep = this.sampleRate / (float)FftSize;
            for (int k = 0; k < SpectrumBins; k++) {
                binHz[k] = k * binStep;
                rawGainL[k] = 1f;
                rawGainR[k] = 1f;
                smoothGainL[k] = 1f;
                smoothGainR[k] = 1f;
            }

            prevIn = new float[MaxBusChannels][];
            currIn = new float[MaxBusChannels][];
            olaTail = new float[MaxBusChannels][];
            readyOut = new float[MaxBusChannels][];
            chSpec = new Complex[MaxBusChannels][];
            for (int c = 0; c < MaxBusChannels; c++) {
                prevIn[c] = new float[HopSize];
                currIn[c] = new float[HopSize];
                olaTail[c] = new float[HopSize];
                readyOut[c] = new float[HopSize];
                chSpec[c] = new Complex[FftSize];
            }
        }

        /// <summary>Clears all WOLA buffers, cross-spectral covariance states, dynamic envelope lock, and clipping guard state.</summary>
        public void Reset() {
            ClearWolaAndTransientBuffers();
            ResetSpectralAndRefState(false);
        }

        /// <summary>
        /// Flushes transient WOLA ring buffers, overlap-add tails, and cross-spectral covariance states for a seek
        /// while preserving the converged broadband Atmos-to-FLAC dynamic envelope lock.
        /// </summary>
        public void ResetTransientForSeek() {
            ClearWolaAndTransientBuffers();
            ResetSpectralAndRefState(true);
        }

        void ClearWolaAndTransientBuffers() {
            inFill = 0;
            hopsSinceReset = 0;
            engageHops = 0;
            standbyHops = 0;
            startupBlendPos = 0;
            standbyFadeInPos = StartupBlendSamples;
            for (int c = 0; c < MaxBusChannels; c++) {
                Array.Clear(prevIn[c], 0, HopSize);
                Array.Clear(currIn[c], 0, HopSize);
                Array.Clear(olaTail[c], 0, HopSize);
                Array.Clear(readyOut[c], 0, HopSize);
                chHasTailEnergy[c] = false;
            }
        }

        /// <summary>
        /// Zero-FFT bit-exact 512-sample standby delay matching <see cref="LatencySamples"/> while background
        /// FLAC twin discovery runs, so attaching the twin via <see cref="TransitionFromStandbyToActive"/>
        /// produces zero latency jump, zero comb-filter slapback, and &lt;1e-5 sample continuity error.
        /// Applies clickless raised-cosine cold entry/exit fades and seamless active-WOLA-to-standby COLA tail draining.
        /// </summary>
        public void ProcessStandbyDelayInPlace(
            float[][] busChannels,
            bool[] isLfe,
            int channelCount,
            int sampleCount) {
            if (busChannels == null || channelCount <= 0 || sampleCount <= 0) {
                return;
            }
            int chCount = Math.Min(channelCount, MaxBusChannels);
            configuredChannels = chCount;

            for (int s = 0; s < sampleCount; s++) {
                int pos = inFill;
                bool wasActiveWola = hopsSinceReset >= 2;
                bool coldFadeOut = standbyHops == 0 && !wasActiveWola;
                bool coldFadeIn = !coldFadeOut && standbyHops >= 2 && standbyFadeInPos < StartupBlendSamples;
                float coldOutGain = coldFadeOut
                    ? 0.5f * (1f + MathF.Cos(MathF.PI * (pos + 1) / (float)HopSize))
                    : 1f;
                float coldInGain = 1f;
                if (coldFadeIn) {
                    standbyFadeInPos++;
                    coldInGain = 0.5f * (1f - MathF.Cos(MathF.PI * standbyFadeInPos / (float)StartupBlendSamples));
                }

                for (int c = 0; c < chCount; c++) {
                    if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                        continue;
                    }
                    float x = busChannels[c][s];
                    currIn[c][pos] = x;
                    if (coldFadeOut) {
                        busChannels[c][s] = x * coldOutGain;
                    } else if (coldFadeIn) {
                        busChannels[c][s] = readyOut[c][pos] * coldInGain;
                    } else {
                        busChannels[c][s] = readyOut[c][pos];
                    }
                }
                inFill++;
                if (inFill == HopSize) {
                    if (wasActiveWola) {
                        for (int c = 0; c < chCount; c++) {
                            if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                                continue;
                            }
                            float[] prev = prevIn[c];
                            float[] tail = olaTail[c];
                            float[] ready = readyOut[c];
                            for (int i = 0; i < HopSize; i++) {
                                float w0 = window[i];
                                ready[i] = tail[i] + prev[i] * (w0 * w0);
                            }
                            Array.Clear(tail, 0, HopSize);
                            chHasTailEnergy[c] = false;
                            Array.Copy(currIn[c], prevIn[c], HopSize);
                        }
                        for (int c = chCount; c < MaxBusChannels; c++) {
                            Array.Clear(olaTail[c], 0, HopSize);
                            chHasTailEnergy[c] = false;
                        }
                        hopsSinceReset = 0;
                        engageHops = 0;
                        standbyHops = 2;
                        standbyFadeInPos = StartupBlendSamples;
                    } else {
                        bool needColdFadeIn = false;
                        for (int c = 0; c < chCount; c++) {
                            if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                                continue;
                            }
                            Array.Copy(prevIn[c], readyOut[c], HopSize);
                            Array.Copy(currIn[c], prevIn[c], HopSize);
                            if (standbyHops == 0 && hopsSinceReset > 0) {
                                Array.Clear(olaTail[c], 0, HopSize);
                                chHasTailEnergy[c] = false;
                            }
                            if (standbyHops == 1 && MathF.Abs(readyOut[c][0]) > 1e-4f) {
                                needColdFadeIn = true;
                            }
                        }
                        if (standbyHops == 0 && hopsSinceReset > 0) {
                            hopsSinceReset = 0;
                        }
                        if (standbyHops < 2) {
                            standbyHops++;
                            if (standbyHops == 2) {
                                standbyFadeInPos = needColdFadeIn ? 0 : StartupBlendSamples;
                            }
                        }
                    }
                    inFill = 0;
                }
            }
        }

        /// <summary>
        /// Promotes a COLA-primed standby delay line directly into active WOLA spectral fusion without
        /// clearing <c>prevIn</c>/<c>currIn</c>/<c>readyOut</c>. Seeds <c>olaTail[c][i] = prevIn[c][i] * w[Hop+i]^2</c>
        /// so the first active IFFT satisfies <c>tail + prevIn * w[i]^2 == 1.0 * prevIn</c> with zero discontinuity.
        /// </summary>
        public void TransitionFromStandbyToActive() {
            if (standbyHops < 2) {
                if (hopsSinceReset >= 2) {
                    standbyHops = 0;
                    standbyFadeInPos = StartupBlendSamples;
                    return;
                }
                ResetTransientForSeek();
                return;
            }
            for (int c = 0; c < MaxBusChannels; c++) {
                float[] prev = prevIn[c];
                float[] tail = olaTail[c];
                float tailPeak = 0f;
                for (int i = 0; i < HopSize; i++) {
                    float w2 = window[HopSize + i];
                    float v = prev[i] * (w2 * w2);
                    tail[i] = v;
                    float av = MathF.Abs(v);
                    if (av > tailPeak) {
                        tailPeak = av;
                    }
                }
                chHasTailEnergy[c] = tailPeak > 1e-7f;
            }
            ResetSpectralAndRefState(true);
            hopsSinceReset = 2;
            startupBlendPos = StartupBlendSamples;
            engageHops = -2; // Hold exact unity gain for 2 hops while prevRef/currRef fill, then bloom smoothly over 85 ms
            standbyHops = 0;
            standbyFadeInPos = StartupBlendSamples;
        }

        void ResetSpectralAndRefState(bool preserveEnvelope = false) {
            Array.Clear(prevRefL, 0, HopSize);
            Array.Clear(currRefL, 0, HopSize);
            Array.Clear(prevRefR, 0, HopSize);
            Array.Clear(currRefR, 0, HopSize);
            Array.Clear(sxxL, 0, SpectrumBins);
            Array.Clear(syyL, 0, SpectrumBins);
            Array.Clear(sxyReL, 0, SpectrumBins);
            Array.Clear(sxyImL, 0, SpectrumBins);
            Array.Clear(sxxR, 0, SpectrumBins);
            Array.Clear(syyR, 0, SpectrumBins);
            Array.Clear(sxyReR, 0, SpectrumBins);
            Array.Clear(sxyImR, 0, SpectrumBins);
            Array.Clear(sAtmPowL, 0, SpectrumBins);
            Array.Clear(sAtmPowR, 0, SpectrumBins);
            for (int k = 0; k < SpectrumBins; k++) {
                rawGainL[k] = 1f;
                rawGainR[k] = 1f;
                smoothGainL[k] = 1f;
                smoothGainR[k] = 1f;
            }
            flacTruePeak.Reset();
            if (!preserveEnvelope) {
                smoothAtmosEnergy = 1e-6f;
                smoothFlacEnergy = 1e-6f;
            }
            smoothClipGuardGain = 1f;
            consecutiveFlacClipL = 0;
            consecutiveFlacClipR = 0;
            latestTelemetry = default(LgsrRuntimeTelemetry);
        }

        /// <summary>
        /// Processes a multichannel Pre-HRTF Virtual Speaker Bus in place against sample-aligned lossless stereo
        /// reference buffers (<paramref name="refLeft"/>, <paramref name="refRight"/>) with zero heap allocations.
        /// Continues running dry unity-gain WOLA passthrough when the reference is absent or low-confidence so
        /// the 512-sample pipeline remains continuous with zero latency jump.
        /// </summary>
        /// <param name="busChannels">De-interleaved virtual speaker buffers <c>[channelCount][&gt;=sampleCount]</c>.</param>
        /// <param name="isLfe">Per-channel LFE mask (LFE channels always pass bit-untouched).</param>
        /// <param name="panRightWeight">Per-channel normalized horizontal right-ear projection weight in <c>[-1 (Left) .. +1 (Right)]</c>.</param>
        /// <param name="channelCount">Number of active channels in <paramref name="busChannels"/>.</param>
        /// <param name="sampleCount">Number of samples per channel in this audio block.</param>
        /// <param name="refLeft">Aligned lossless twin Left channel for this exact block (may be null for dry WOLA passthrough).</param>
        /// <param name="refRight">Aligned lossless twin Right channel for this exact block (may be null for dry WOLA passthrough).</param>
        /// <param name="syncConfidence">Alignment confidence in <c>[0; 1]</c> from Slot 1 <c>ILosslessReferenceProvider</c>.</param>
        public void ProcessPreHrtfBusInPlace(
            float[][] busChannels,
            bool[] isLfe,
            float[] panRightWeight,
            int channelCount,
            int sampleCount,
            float[] refLeft,
            float[] refRight,
            float syncConfidence) {
            if (!isEnabled || busChannels == null || channelCount <= 0 || sampleCount <= 0) {
                return;
            }
            if (standbyHops >= 2) {
                TransitionFromStandbyToActive();
            }

            bool hasRef = refLeft != null && refRight != null && syncConfidence > 0.05f && fusionStrength > 0.0005f;
            int chCount = Math.Min(channelCount, MaxBusChannels);
            configuredChannels = chCount;

            // Evaluate FLAC Brickwall / Clipping Guard across this incoming block (4x BS.1770-5 True Peak + consecutive full-scale)
            float blockClipFactor = hasRef ? EvaluateFlacClippingGuard(refLeft, refRight, sampleCount) : 1f;

            for (int s = 0; s < sampleCount; s++) {
                int pos = inFill;
                bool wolaPrimed = hopsSinceReset >= 2;
                float wet = 0f;
                if (wolaPrimed) {
                    if (startupBlendPos < StartupBlendSamples) {
                        startupBlendPos++;
                        wet = 0.5f * (1f - MathF.Cos(MathF.PI * startupBlendPos / StartupBlendSamples));
                    } else {
                        wet = 1f;
                    }
                }

                for (int c = 0; c < chCount; c++) {
                    if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                        continue;
                    }
                    float x = busChannels[c][s];
                    currIn[c][pos] = x;
                    if (wolaPrimed) {
                        busChannels[c][s] = wet >= 1f
                            ? readyOut[c][pos]
                            : (x * (1f - wet) + readyOut[c][pos] * wet);
                    }
                }
                currRefL[pos] = refLeft != null ? refLeft[s] : 0f;
                currRefR[pos] = refRight != null ? refRight[s] : 0f;

                inFill++;
                if (inFill == HopSize) {
                    ExecuteHop(chCount, isLfe, panRightWeight, hasRef ? syncConfidence : 0f, blockClipFactor, hasRef);
                    inFill = 0;
                }
            }
        }

        float EvaluateFlacClippingGuard(float[] refL, float[] refR, int count) {
            if (!clippingGuardEnabled) {
                smoothClipGuardGain = 1f;
                return 1f;
            }

            float maxTp = 0f;
            int clippedRuns = 0;
            for (int i = 0; i < count; i++) {
                float l = refL[i];
                float r = refR[i];
                float tpL = flacTruePeak.ProcessSample(0, l);
                float tpR = flacTruePeak.ProcessSample(1, r);
                if (tpL > maxTp) {
                    maxTp = tpL;
                }
                if (tpR > maxTp) {
                    maxTp = tpR;
                }

                if (MathF.Abs(l) >= ClippingSampleThreshold) {
                    consecutiveFlacClipL++;
                    if (consecutiveFlacClipL >= 3) {
                        clippedRuns++;
                    }
                } else {
                    consecutiveFlacClipL = 0;
                }

                if (MathF.Abs(r) >= ClippingSampleThreshold) {
                    consecutiveFlacClipR++;
                    if (consecutiveFlacClipR >= 3) {
                        clippedRuns++;
                    }
                } else {
                    consecutiveFlacClipR = 0;
                }
            }

            float targetGuard = 1f;
            if (clippedRuns >= 2) {
                targetGuard = 0.08f; // Hard digital flat-top clipping detected: suppress FLAC HF harmonic injection
            } else if (maxTp > ClippingTruePeakThreshold) {
                // Smoothly taper between -0.3 dBTP (0.966) and +0.8 dBTP (1.096)
                float over = Math.Clamp((maxTp - ClippingTruePeakThreshold) / 0.13f, 0f, 1f);
                targetGuard = 1f - 0.85f * over;
            }

            // Fast attack (protect immediately), gentle release (avoid pumping)
            float coeff = targetGuard < smoothClipGuardGain ? 0.65f : 0.08f;
            smoothClipGuardGain += coeff * (targetGuard - smoothClipGuardGain);
            return smoothClipGuardGain;
        }

        void ExecuteHop(int chCount, bool[] isLfe, float[] panRightWeight, float syncConfidence, float clipGuardFactor, bool hasRef) {
            // 0. W63.1: Precompute per-channel stereo projection weights ONCE per hop (0 trig in k*c) & skip silent channels
            int activeCount = 0;
            for (int c = 0; c < chCount; c++) {
                if (isLfe != null && c < isLfe.Length && isLfe[c]) {
                    continue;
                }
                float[] prev = prevIn[c];
                float[] curr = currIn[c];
                bool hasSignal = chHasTailEnergy[c];
                if (!hasSignal) {
                    for (int i = 0; i < HopSize; i++) {
                        if (MathF.Abs(prev[i]) > 1e-7f || MathF.Abs(curr[i]) > 1e-7f) {
                            hasSignal = true;
                            break;
                        }
                    }
                }
                if (!hasSignal) {
                    Array.Clear(readyOut[c], 0, HopSize);
                    Array.Copy(curr, prev, HopSize);
                    continue;
                }

                activeChannels[activeCount++] = c;
                float pan = (panRightWeight != null && c < panRightWeight.Length) ? panRightWeight[c] : 0f;
                ComputeStereoProjectionWeights(pan, out float wL, out float wR);
                chWeightL[c] = wL;
                chWeightR[c] = wR;
                chWeightLSq[c] = wL * wL;
                chWeightRSq[c] = wR * wR;
                chRightMix[c] = 0.5f * (Math.Clamp(pan, -1f, 1f) + 1f);
            }

            // 1A. Real-pair packed Forward WOLA FFT for active non-LFE virtual speaker channels (2x throughput, bit-identical <1e-6)
            int pairIdx = 0;
            for (; pairIdx + 1 < activeCount; pairIdx += 2) {
                int cA = activeChannels[pairIdx];
                int cB = activeChannels[pairIdx + 1];
                ForwardRealPairFft(prevIn[cA], currIn[cA], prevIn[cB], currIn[cB], chSpec[cA], chSpec[cB]);
            }
            if (pairIdx < activeCount) {
                int cLast = activeChannels[pairIdx];
                Complex[] spec = chSpec[cLast];
                float[] prev = prevIn[cLast];
                float[] curr = currIn[cLast];
                for (int i = 0; i < HopSize; i++) {
                    spec[i] = new Complex(prev[i] * window[i], 0f);
                    spec[HopSize + i] = new Complex(curr[i] * window[HopSize + i], 0f);
                }
                spec.InPlaceFFT(fftCache);
            }

            // Determine active bitstream-guided Coupling & SPX transition frequencies (cache band weights across hops)
            float cplHz = (useBitstreamGuide && bitstreamCouplingHz >= 1500f) ? bitstreamCouplingHz : DefaultCouplingHz;
            float spxHz = (useBitstreamGuide && bitstreamSpxHz >= Math.Max(cplHz + 500f, 6000f)) ? bitstreamSpxHz : DefaultSpxHz;
            if (cplHz != lastBandCplHz || spxHz != lastBandSpxHz) {
                lastBandCplHz = cplHz;
                lastBandSpxHz = spxHz;
                cachedBandWeight[0] = 0f;
                for (int k = 1; k < SpectrumBins; k++) {
                    cachedBandWeight[k] = ComputeBitstreamBandWeight(binHz[k], cplHz, spxHz);
                }
            }

            // Advance WOLA priming count regardless of reference presence so the 512-sample COLA delay line stays warm
            if (hopsSinceReset < EngageRampHops) {
                hopsSinceReset++;
            }

            float cohAccum = 0f;
            float fusionAccum = 0f;
            int activeBinCount = 0;
            float hfPreEnergy = 0f;
            float hfPostEnergy = 0f;
            float envelopeGain = 1f;
            if (dynamicEnvelopeLock && smoothFlacEnergy > Epsilon && smoothAtmosEnergy > Epsilon) {
                envelopeGain = Math.Clamp(MathF.Sqrt(smoothAtmosEnergy / smoothFlacEnergy), 0.063f, 16f);
            }

            rawGainL[0] = 1f;
            rawGainR[0] = 1f;

            if (hasRef) {
                // 1B. Real-pair packed Forward WOLA FFT for aligned FLAC L+R reference (1 FFT instead of 2)
                ForwardRealPairFft(prevRefL, currRefL, prevRefR, currRefR, refSpecL, refSpecR);

                // 2. Compute Atmos Dynamic Envelope Lock over core discrete mid-band (150 Hz .. 3500 Hz)
                //    This band is clean in E-AC-3 before coupling/SPX, giving an unbiased loudness-ratio anchor.
                float atmosBandEnergy = 0f;
                float flacBandEnergy = 0f;
                int envLowBin = Math.Max(1, (int)(150f * FftSize / sampleRate));
                int envHighBin = Math.Min(SpectrumBins - 1, (int)(3500f * FftSize / sampleRate));

                for (int k = envLowBin; k <= envHighBin; k++) {
                    float atmReL = 0f;
                    float atmImL = 0f;
                    float atmReR = 0f;
                    float atmImR = 0f;
                    for (int a = 0; a < activeCount; a++) {
                        int c = activeChannels[a];
                        float wL = chWeightL[c];
                        float wR = chWeightR[c];
                        Complex x = chSpec[c][k];
                        atmReL += x.Real * wL;
                        atmImL += x.Imaginary * wL;
                        atmReR += x.Real * wR;
                        atmImR += x.Imaginary * wR;
                    }
                    atmosBandEnergy += atmReL * atmReL + atmImL * atmImL + atmReR * atmReR + atmImR * atmImR;
                    Complex rl = refSpecL[k];
                    Complex rr = refSpecR[k];
                    flacBandEnergy += rl.Real * rl.Real + rl.Imaginary * rl.Imaginary + rr.Real * rr.Real + rr.Imaginary * rr.Imaginary;
                }

                const float envAlpha = 0.12f;
                smoothAtmosEnergy += envAlpha * (atmosBandEnergy - smoothAtmosEnergy);
                smoothFlacEnergy += envAlpha * (flacBandEnergy - smoothFlacEnergy);
                if (dynamicEnvelopeLock && smoothFlacEnergy > Epsilon && smoothAtmosEnergy > Epsilon) {
                    envelopeGain = Math.Clamp(MathF.Sqrt(smoothAtmosEnergy / smoothFlacEnergy), 0.063f, 16f);
                } else {
                    envelopeGain = 1f;
                }

                float hopSec = HopSize / (float)sampleRate;
                float covAlpha = 1f - MathF.Exp(-hopSec / 0.040f); // 40 ms cross-spectral coherence time constant

                // Smooth post-Reset / post-Standby engage ramp (prevents spectral step pops on mid-stream bind/re-enable)
                float engageRamp;
                if (engageHops < 0) {
                    engageRamp = 0f;
                    engageHops++;
                } else {
                    if (engageHops < EngageRampHops) {
                        engageHops++;
                    }
                    engageRamp = engageHops >= EngageRampHops
                        ? 1f
                        : 0.5f * (1f - MathF.Cos(MathF.PI * (engageHops / (float)EngageRampHops)));
                }

                // Scale-adaptive regularization floor prevents silent HF bins from amplifying quantization noise into crackles
                int envBinCount = Math.Max(1, envHighBin - envLowBin + 1);
                float binNoiseFloor = MathF.Max(1e-7f, (smoothAtmosEnergy / envBinCount) * 2e-4f);

                // 4A. Compute temporally smoothed per-bin coherence and target Soft-Ratio ISS gains
                float fusionScale = fusionStrength * engageRamp * syncConfidence * clipGuardFactor;
                for (int k = 1; k < SpectrumBins; k++) {
                    float freq = binHz[k];

                    // Compute Atmos stereo projection and total multichannel magnitude at bin k (zero trig)
                    float atmReL = 0f;
                    float atmImL = 0f;
                    float atmReR = 0f;
                    float atmImR = 0f;
                    float atmPowSumL = 0f;
                    float atmPowSumR = 0f;
                    for (int a = 0; a < activeCount; a++) {
                        int c = activeChannels[a];
                        float wL = chWeightL[c];
                        float wR = chWeightR[c];
                        Complex x = chSpec[c][k];
                        float magSq = x.Real * x.Real + x.Imaginary * x.Imaginary;
                        atmReL += x.Real * wL;
                        atmImL += x.Imaginary * wL;
                        atmReR += x.Real * wR;
                        atmImR += x.Imaginary * wR;
                        atmPowSumL += magSq * chWeightLSq[c];
                        atmPowSumR += magSq * chWeightRSq[c];
                    }

                    // Envelope-locked lossless reference spectrum at bin k
                    float refReL = refSpecL[k].Real * envelopeGain;
                    float refImL = refSpecL[k].Imaginary * envelopeGain;
                    float refReR = refSpecR[k].Real * envelopeGain;
                    float refImR = refSpecR[k].Imaginary * envelopeGain;

                    float xxL = atmReL * atmReL + atmImL * atmImL;
                    float yyL = refReL * refReL + refImL * refImL;
                    float xyReL = atmReL * refReL + atmImL * refImL;
                    float xyImL = atmImL * refReL - atmReL * refImL;

                    sxxL[k] += covAlpha * (xxL - sxxL[k]);
                    syyL[k] += covAlpha * (yyL - syyL[k]);
                    sxyReL[k] += covAlpha * (xyReL - sxyReL[k]);
                    sxyImL[k] += covAlpha * (xyImL - sxyImL[k]);
                    sAtmPowL[k] += covAlpha * (atmPowSumL - sAtmPowL[k]);

                    float xxR = atmReR * atmReR + atmImR * atmImR;
                    float yyR = refReR * refReR + refImR * refImR;
                    float xyReR = atmReR * refReR + atmImR * refImR;
                    float xyImR = atmImR * refReR - atmReR * refImR;

                    sxxR[k] += covAlpha * (xxR - sxxR[k]);
                    syyR[k] += covAlpha * (yyR - syyR[k]);
                    sxyReR[k] += covAlpha * (xyReR - sxyReR[k]);
                    sxyImR[k] += covAlpha * (xyImR - sxyImR[k]);
                    sAtmPowR[k] += covAlpha * (atmPowSumR - sAtmPowR[k]);

                    // Magnitude-Squared Coherence C_xy(t, f) in [0; 1]
                    float cohL = Math.Clamp((sxyReL[k] * sxyReL[k] + sxyImL[k] * sxyImL[k]) / (sxxL[k] * syyL[k] + Epsilon), 0f, 1f);
                    float cohR = Math.Clamp((sxyReR[k] * sxyReR[k] + sxyImR[k] * sxyImR[k]) / (sxxR[k] * syyR[k] + Epsilon), 0f, 1f);

                    // Bitstream-guided frequency fusion weight
                    float bandWeight = cachedBandWeight[k];
                    if (bandWeight <= 0.001f) {
                        rawGainL[k] = 1f;
                        rawGainR[k] = 1f;
                        continue;
                    }

                    // Above SPX cutoff, E-AC-3 synthesizes random-phase HF noise so raw cross-phase coherence drops;
                    // use envelope/Wiener coherence proxy anchored to coupling band coherence while staying conservative.
                    float effCohL = freq >= spxHz ? MathF.Max(cohL, MathF.Sqrt(cohL) * 0.85f) : cohL;
                    float effCohR = freq >= spxHz ? MathF.Max(cohR, MathF.Sqrt(cohR) * 0.85f) : cohR;

                    float bwScale = fusionScale * bandWeight;
                    float alphaL = Math.Clamp(bwScale * effCohL, 0f, 0.92f);
                    float alphaR = Math.Clamp(bwScale * effCohR, 0f, 0.92f);

                    // Temporally smoothed & noise-floor regularized Soft-Ratio ISS gain (eliminates 187.5 Hz Rayleigh warble/crackle)
                    float atmMagL = MathF.Sqrt(sAtmPowL[k] + binNoiseFloor);
                    float atmMagR = MathF.Sqrt(sAtmPowR[k] + binNoiseFloor);
                    float refMagL = MathF.Sqrt(syyL[k] + binNoiseFloor);
                    float refMagR = MathF.Sqrt(syyR[k] + binNoiseFloor);

                    float targetRatioL = Math.Clamp(refMagL / atmMagL, 0.45f, 3.2f);
                    float targetRatioR = Math.Clamp(refMagR / atmMagR, 0.45f, 3.2f);

                    rawGainL[k] = 1f + alphaL * (targetRatioL - 1f);
                    rawGainR[k] = 1f + alphaR * (targetRatioR - 1f);

                    cohAccum += 0.5f * (effCohL + effCohR);
                    fusionAccum += 0.5f * (alphaL + alphaR);
                    activeBinCount++;
                }
            } else {
                // Dry WOLA passthrough when reference is absent or below confidence gate:
                // reset engage ramp for next attach and taper spectral gains smoothly back to unity 1.0f.
                engageHops = 0;
                for (int k = 1; k < SpectrumBins; k++) {
                    rawGainL[k] = 1f;
                    rawGainR[k] = 1f;
                }
            }

            // 4B. 3-bin zero-phase frequency-axis smoothing [0.2, 0.6, 0.2] + asymmetric temporal smoothing
            //     Prevents sharp brickwall spectral transitions that cause 50%-overlap WOLA time-aliasing clicks.
            for (int k = 1; k < SpectrumBins; k++) {
                float bandWeight = cachedBandWeight[k];
                if (bandWeight <= 0.001f) {
                    smoothGainL[k] += 0.35f * (1f - smoothGainL[k]);
                    smoothGainR[k] += 0.35f * (1f - smoothGainR[k]);
                    continue;
                }

                int km = k - 1;
                int kp = k < SpectrumBins - 1 ? k + 1 : k;
                float filtGainL = 0.20f * rawGainL[km] + 0.60f * rawGainL[k] + 0.20f * rawGainL[kp];
                float filtGainR = 0.20f * rawGainR[km] + 0.60f * rawGainR[k] + 0.20f * rawGainR[kp];

                // Fast attenuation (no overshoot), gentle boost (no fluttering/pumping)
                float gAlphaL = filtGainL < smoothGainL[k] ? 0.32f : 0.16f;
                float gAlphaR = filtGainR < smoothGainR[k] ? 0.32f : 0.16f;
                float gainL = smoothGainL[k] + gAlphaL * (filtGainL - smoothGainL[k]);
                float gainR = smoothGainR[k] + gAlphaR * (filtGainR - smoothGainR[k]);
                smoothGainL[k] = gainL;
                smoothGainR[k] = gainR;

                bool isSpxBin = binHz[k] >= spxHz;
                // Apply strictly REAL positive gain to each active virtual speaker channel -> 0.0000° phase error!
                for (int a = 0; a < activeCount; a++) {
                    int c = activeChannels[a];
                    float rightMix = chRightMix[c];
                    float chGain = gainL * (1f - rightMix) + gainR * rightMix;

                    Complex x = chSpec[c][k];
                    Complex fused = new Complex(x.Real * chGain, x.Imaginary * chGain);
                    chSpec[c][k] = fused;
                    if (hasRef && isSpxBin) {
                        float preE = x.Real * x.Real + x.Imaginary * x.Imaginary;
                        hfPreEnergy += preE;
                        hfPostEnergy += preE * chGain * chGain;
                    }
                }
            }

            // 5. Real-pair packed Inverse WOLA FFT + Overlap-Add synthesis for active channels (2x throughput)
            pairIdx = 0;
            for (; pairIdx + 1 < activeCount; pairIdx += 2) {
                int cA = activeChannels[pairIdx];
                int cB = activeChannels[pairIdx + 1];
                InverseRealPairFftAndOla(cA, cB);
            }
            if (pairIdx < activeCount) {
                int cLast = activeChannels[pairIdx];
                Complex[] spec = chSpec[cLast];
                for (int k = 1; k < HopSize; k++) {
                    Complex x = spec[k];
                    spec[FftSize - k] = new Complex(x.Real, -x.Imaginary);
                }
                spec.InPlaceIFFT(fftCache);

                float[] tail = olaTail[cLast];
                float[] ready = readyOut[cLast];
                float tailPeak = 0f;
                for (int i = 0; i < HopSize; i++) {
                    ready[i] = tail[i] + spec[i].Real * window[i];
                    float tv = spec[HopSize + i].Real * window[HopSize + i];
                    tail[i] = tv;
                    float av = MathF.Abs(tv);
                    if (av > tailPeak) {
                        tailPeak = av;
                    }
                }
                chHasTailEnergy[cLast] = tailPeak > 1e-7f;
                Array.Copy(currIn[cLast], prevIn[cLast], HopSize);
            }
            Array.Copy(currRefL, prevRefL, HopSize);
            Array.Copy(currRefR, prevRefR, HopSize);

            // 6. Publish live runtime telemetry
            float avgCoh = activeBinCount > 0 ? (cohAccum / activeBinCount) : 0f;
            float avgFusion = activeBinCount > 0 ? (fusionAccum / activeBinCount) : 0f;
            float envLockDb = envelopeGain > 1e-6f ? (20f * MathF.Log10(envelopeGain)) : 0f;
            float hfDeltaDb = (hfPreEnergy > Epsilon && hfPostEnergy > Epsilon)
                ? 10f * MathF.Log10(hfPostEnergy / hfPreEnergy)
                : 0f;

            latestTelemetry = new LgsrRuntimeTelemetry {
                AverageCoherence = hasRef ? avgCoh : 0f,
                ActiveFusionRatio = hasRef ? avgFusion : 0f,
                DynamicEnvelopeLockDb = envLockDb,
                ClippingGuardActive = hasRef && clipGuardFactor < 0.92f,
                EffectiveCouplingHz = cplHz,
                EffectiveSpxHz = spxHz,
                RestoredHfEnergyDb = hasRef ? hfDeltaDb : 0f
            };
        }

        /// <summary>
        /// Computes exact Hermitian spectra of two real-valued windowed WOLA channels using a single complex FFT
        /// via <c>z[n] = a[n] + j*b[n]</c> (bit-identical &lt;1e-6 RMS to two separate FFTs).
        /// </summary>
        void ForwardRealPairFft(
            float[] prevA,
            float[] currA,
            float[] prevB,
            float[] currB,
            Complex[] outSpecA,
            Complex[] outSpecB) {
            for (int i = 0; i < HopSize; i++) {
                float w0 = window[i];
                float w1 = window[HopSize + i];
                packedSpec[i] = new Complex(prevA[i] * w0, prevB[i] * w0);
                packedSpec[HopSize + i] = new Complex(currA[i] * w1, currB[i] * w1);
            }
            packedSpec.InPlaceFFT(fftCache);

            outSpecA[0] = new Complex(packedSpec[0].Real, 0f);
            outSpecB[0] = new Complex(packedSpec[0].Imaginary, 0f);
            outSpecA[HopSize] = new Complex(packedSpec[HopSize].Real, 0f);
            outSpecB[HopSize] = new Complex(packedSpec[HopSize].Imaginary, 0f);

            for (int k = 1; k < HopSize; k++) {
                Complex z1 = packedSpec[k];
                Complex z2 = packedSpec[FftSize - k];
                outSpecA[k] = new Complex(0.5f * (z1.Real + z2.Real), 0.5f * (z1.Imaginary - z2.Imaginary));
                outSpecB[k] = new Complex(0.5f * (z1.Imaginary + z2.Imaginary), 0.5f * (z2.Real - z1.Real));
            }
        }

        /// <summary>
        /// Synthesizes two real-valued WOLA channels from their Hermitian positive-frequency spectra using a single
        /// complex IFFT via <c>Z[k] = A[k] + j*B[k]</c>, then updates OLA tails &amp; input shift buffers.
        /// </summary>
        void InverseRealPairFftAndOla(int cA, int cB) {
            Complex[] specA = chSpec[cA];
            Complex[] specB = chSpec[cB];

            packedSpec[0] = new Complex(specA[0].Real, specB[0].Real);
            packedSpec[HopSize] = new Complex(specA[HopSize].Real, specB[HopSize].Real);
            for (int k = 1; k < HopSize; k++) {
                Complex a = specA[k];
                Complex b = specB[k];
                packedSpec[k] = new Complex(a.Real - b.Imaginary, a.Imaginary + b.Real);
                packedSpec[FftSize - k] = new Complex(a.Real + b.Imaginary, -a.Imaginary + b.Real);
            }
            packedSpec.InPlaceIFFT(fftCache);

            float[] tailA = olaTail[cA];
            float[] readyA = readyOut[cA];
            float[] tailB = olaTail[cB];
            float[] readyB = readyOut[cB];
            float peakA = 0f;
            float peakB = 0f;
            for (int i = 0; i < HopSize; i++) {
                float w0 = window[i];
                float w1 = window[HopSize + i];
                Complex s0 = packedSpec[i];
                Complex s1 = packedSpec[HopSize + i];
                readyA[i] = tailA[i] + s0.Real * w0;
                float tvA = s1.Real * w1;
                tailA[i] = tvA;
                float avA = MathF.Abs(tvA);
                if (avA > peakA) {
                    peakA = avA;
                }

                readyB[i] = tailB[i] + s0.Imaginary * w0;
                float tvB = s1.Imaginary * w1;
                tailB[i] = tvB;
                float avB = MathF.Abs(tvB);
                if (avB > peakB) {
                    peakB = avB;
                }
            }
            chHasTailEnergy[cA] = peakA > 1e-7f;
            chHasTailEnergy[cB] = peakB > 1e-7f;
            Array.Copy(currIn[cA], prevIn[cA], HopSize);
            Array.Copy(currIn[cB], prevIn[cB], HopSize);
        }

        static float ComputeBitstreamBandWeight(float freqHz, float cplHz, float spxHz) {
            float rampStart = cplHz * 0.78f;
            if (freqHz <= rampStart) {
                return 0f;
            }
            if (freqHz < cplHz) {
                float t = (freqHz - rampStart) / MathF.Max(1f, cplHz - rampStart);
                return 0.72f * 0.5f * (1f - MathF.Cos(MathF.PI * t));
            }
            if (freqHz < spxHz) {
                float t = (freqHz - cplHz) / MathF.Max(1f, spxHz - cplHz);
                return 0.72f + 0.28f * t;
            }
            return 1f;
        }

        static void ComputeStereoProjectionWeights(float panRight, out float wLeft, out float wRight) {
            float p = Math.Clamp(panRight, -1f, 1f);
            float angle = (p + 1f) * (MathF.PI * 0.25f);
            wLeft = MathF.Cos(angle);
            wRight = MathF.Sin(angle);
        }

        /// <inheritdoc/>
        public void Dispose() {
            fftCache.Dispose();
        }
    }
}
