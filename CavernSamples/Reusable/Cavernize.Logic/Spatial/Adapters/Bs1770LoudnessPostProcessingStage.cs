using Cavern;
using Cavern.Filters;
using Cavern.Spatial;

namespace Cavernize.Logic.Spatial.Adapters;

/// <summary>
/// Slot 6B post-processing stage (Priority 400): ITU-R BS.1770-5 / EBU R128 loudness meter &amp; normalization stage
/// with Dolby Dialnorm bitstream respect. Always meters Momentary (400 ms), Short-Term (3 s), Integrated (gated),
/// LRA, Crest Factor, and 4x True Peak with zero heap allocations; remains bit-transparent when mode is <see cref="LoudnessNormalizationMode.Off"/>.
/// </summary>
public sealed class Bs1770LoudnessPostProcessingStage : IPostProcessingStage, ITransientSeekResettable {
    const float MaxBoostDb = 18f;
    const float MaxCutDb = -18f;
    const float SilenceFreezeLufs = -55f;

    readonly LoudnessMeter meter = new(Listener.DefaultSampleRate, 2);

    LoudnessNormalizationMode mode = LoudnessNormalizationMode.Off;
    bool respectDolbyDialnorm = true;
    int sampleRate = Listener.DefaultSampleRate;
    float smoothedGainLinear = 1f;
    float appliedGainDb;
    float activeDialnormLufs = float.NaN;
    float primedTrackLufs = float.NaN;
    bool hasPrimedTrackLoudness;
    long analyzedFrames;

    /// <inheritdoc/>
    public string StageId => "bs1770-loudness-meter";

    /// <inheritdoc/>
    public string DisplayName => "ITU-R BS.1770-5 / EBU R128 Loudness";

    /// <inheritdoc/>
    public int Priority => 400;

    /// <inheritdoc/>
    /// <remarks>Always enabled so live BS.1770-5 metering stays active even when normalization gain is Off (bit-transparent).</remarks>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Active loudness normalization target mode.</summary>
    public LoudnessNormalizationMode NormalizationMode => mode;

    /// <summary>When true, uses bitstream Dolby Dialnorm as static reference anchor to preserve macro-dynamics.</summary>
    public bool RespectDolbyDialnorm => respectDolbyDialnorm;

    /// <summary>Latest BS.1770-5 analysis snapshot (M/S/I LUFS, LRA, 4x True Peak, RMS, Crest Factor).</summary>
    public LoudnessAnalysisSnapshot Snapshot => meter.Snapshot;

    /// <summary>Current smooth normalization gain applied in dB (0.0 dB when mode is Off).</summary>
    public float AppliedGainDb => appliedGainDb;

    /// <summary>Latest active bitstream Dolby Dialnorm in LUFS, or NaN if absent.</summary>
    public float ActiveDialnormLufs => activeDialnormLufs;

    /// <summary>True when an ahead-of-time track loudness measurement or ReplayGain/R128 tag primed sample-0 gain.</summary>
    public bool HasPrimedTrackLoudness => hasPrimedTrackLoudness;

    /// <summary>Primed track integrated loudness in LUFS, or NaN if unprimed.</summary>
    public float PrimedTrackLufs => primedTrackLufs;

    /// <summary>Total audio duration in seconds analyzed since the last configure/reset.</summary>
    public double AnalyzedSeconds => sampleRate > 0 ? analyzedFrames / (double)sampleRate : 0.0;

    /// <summary>
    /// Primes initial track gain BEFORE sample 0 using pre-scanned integrated loudness or ReplayGain/R128 tags,
    /// eliminating the loud startup volume spike on album track transitions before BS.1770 integrates.
    /// </summary>
    public void PrimeInitialTrackLoudnessLufs(float integratedLufs) {
        if (!float.IsFinite(integratedLufs) || integratedLufs < -60f || integratedLufs > 6f) {
            return;
        }
        primedTrackLufs = integratedLufs;
        hasPrimedTrackLoudness = true;
        if (mode == LoudnessNormalizationMode.Off) {
            smoothedGainLinear = 1f;
            appliedGainDb = 0f;
            return;
        }
        float targetLufs = ResolveTargetLufs(mode);
        if (float.IsNaN(targetLufs)) {
            return;
        }
        float initGainDb = Math.Clamp(targetLufs - integratedLufs, MaxCutDb, MaxBoostDb);
        smoothedGainLinear = MathF.Pow(10f, initGainDb * 0.05f);
        appliedGainDb = initGainDb;
    }

    /// <summary>Updates normalization mode and Dolby Dialnorm respect cleanly without resetting metering history.</summary>
    public void ApplyParameters(LoudnessNormalizationMode normalizationMode, bool respectDialnorm) {
        mode = Enum.IsDefined(normalizationMode) ? normalizationMode : LoudnessNormalizationMode.Off;
        respectDolbyDialnorm = respectDialnorm;
        if (mode == LoudnessNormalizationMode.Off) {
            smoothedGainLinear = 1f;
            appliedGainDb = 0f;
        } else if (hasPrimedTrackLoudness && float.IsNaN(meter.Snapshot.IntegratedLufs)) {
            PrimeInitialTrackLoudnessLufs(primedTrackLufs);
        }
    }

    /// <inheritdoc/>
    public void Configure(int sampleRate, int channels) {
        this.sampleRate = sampleRate >= 8000 ? sampleRate : Listener.DefaultSampleRate;
        meter.Configure(this.sampleRate, channels);
        analyzedFrames = 0;
        if (mode == LoudnessNormalizationMode.Off) {
            smoothedGainLinear = 1f;
            appliedGainDb = 0f;
        } else if (hasPrimedTrackLoudness) {
            PrimeInitialTrackLoudnessLufs(primedTrackLufs);
        }
    }

    /// <inheritdoc/>
    public void ProcessInterleaved(float[] buffer, int offset, int frameCount, int channels, SpatialSceneFrame context) {
        if (!IsEnabled || buffer == null || frameCount <= 0 || channels <= 0) {
            return;
        }
        int sliceLen = frameCount * channels;
        if (offset < 0 || offset + sliceLen > buffer.Length) {
            return;
        }

        int sr = context != null && context.SampleRate >= 8000 ? context.SampleRate : sampleRate;
        if (sr != meter.SampleRate) {
            sampleRate = sr;
            meter.Configure(sr, channels);
        }

        // 1. Always analyze raw pre-normalization loudness & True Peak via ITU-R BS.1770-5
        meter.AnalyzeInterleaved(buffer, offset, frameCount, channels);
        analyzedFrames += frameCount;
        LoudnessAnalysisSnapshot snap = meter.Snapshot;

        float dialnorm = context != null ? context.Metadata.DialnormLufs : float.NaN;
        bool hasValidDialnorm = !float.IsNaN(dialnorm) && dialnorm >= -31.5f && dialnorm <= -1.0f;
        activeDialnormLufs = hasValidDialnorm ? dialnorm : float.NaN;

        // 2. Compute smooth target normalization gain (exact 0.00 dB bit-transparent pass-through when Off)
        if (mode == LoudnessNormalizationMode.Off) {
            smoothedGainLinear = 1f;
            appliedGainDb = 0f;
        } else {
            bool fastDownwardGuard = false;
            float targetGainDb = ComputeTargetGainDb(snap, dialnorm, hasValidDialnorm, sr);

            // W51.6 / W62.6 Cold-start downward-only safety guard:
            // When an unprimed, untagged loud track (e.g. -7 LUFS FLAC under -18 LUFS target) starts before the
            // 400 ms BS.1770 momentary window fills, attenuate downward immediately on sample 0 — NEVER boost cold!
            if (float.IsNaN(targetGainDb) && !hasPrimedTrackLoudness && !hasValidDialnorm && float.IsNaN(snap.IntegratedLufs)) {
                float targetLufs = ResolveTargetLufs(mode);
                if (!float.IsNaN(targetLufs)) {
                    double sumSq = 0.0;
                    for (int i = offset, end = offset + sliceLen; i < end; i++) {
                        double s = buffer[i];
                        sumSq += s * s;
                    }
                    double meanSq = sumSq / Math.Max(1, frameCount);
                    if (meanSq > 1e-9) {
                        float approxLufs = (float)(-0.691 + 10.0 * Math.Log10(meanSq));
                        if (approxLufs > targetLufs + 0.5f) {
                            targetGainDb = Math.Clamp(targetLufs - approxLufs, MaxCutDb, 0f);
                            fastDownwardGuard = true;
                        }
                    }
                }
            }

            if (!float.IsNaN(targetGainDb)) {
                float targetLinear = MathF.Pow(10f, targetGainDb * 0.05f);
                // W62.6: On the very first cold unprimed loud block before Momentary fills, snap downward immediately
                // so uncached loud FLAC tracks never emit a 12 ms loud burst on track switch (never boosts).
                if (fastDownwardGuard && float.IsNaN(snap.MomentaryLufs) && targetLinear < smoothedGainLinear) {
                    smoothedGainLinear = targetLinear;
                }
                // Fast ~12 ms downward-only protection on cold start; gentle 1.8 s anti-pumping slew when primed or steady-state (>=6s), 400 ms unprimed convergence
                bool isCuttingCold = fastDownwardGuard || (float.IsNaN(snap.IntegratedLufs) && !hasPrimedTrackLoudness && targetLinear < smoothedGainLinear);
                bool useAntiPumpSlew = hasPrimedTrackLoudness || analyzedFrames >= (long)Math.Max(8000, sr) * 6;
                float tauSec = isCuttingCold ? 0.012f : (useAntiPumpSlew ? 1.8f : 0.40f);
                float alpha = 1f - MathF.Exp(-1f / (MathF.Max(8000, sr) * tauSec));
                float g = smoothedGainLinear;

                for (int f = 0; f < frameCount; f++) {
                    g += (targetLinear - g) * alpha;
                    int baseIdx = offset + f * channels;
                    for (int c = 0; c < channels; c++) {
                        buffer[baseIdx + c] *= g;
                    }
                }
                smoothedGainLinear = g;
                appliedGainDb = g > 1e-6f ? 20f * MathF.Log10(g) : -120f;
            } else if (MathF.Abs(smoothedGainLinear - 1f) > 1e-5f) {
                // Hold steady primed/previous gain during brief silence/pauses so fade-ins never jump
                float g = smoothedGainLinear;
                for (int i = offset, end = offset + sliceLen; i < end; i++) {
                    buffer[i] *= g;
                }
                appliedGainDb = g > 1e-6f ? 20f * MathF.Log10(g) : -120f;
            }
        }

        // 3. Publish live BS.1770-5 telemetry into the active scene frame
        if (context != null) {
            SoundfieldTelemetry tel = context.Telemetry;
            tel.MomentaryLufs = snap.MomentaryLufs;
            tel.ShortTermLufs = snap.ShortTermLufs;
            tel.IntegratedLufs = snap.IntegratedLufs;
            tel.LoudnessRangeLu = snap.LoudnessRangeLu;
            tel.TruePeakDbfs = snap.TruePeakDbtp + appliedGainDb;
            tel.CrestFactorDb = snap.CrestFactorDb;
            tel.AppliedLoudnessGainDb = appliedGainDb;
            tel.ActiveDialnormLufs = activeDialnormLufs;
            context.Telemetry = tel;
        }
    }

    /// <inheritdoc/>
    public void Reset() {
        meter.Reset();
        analyzedFrames = 0;
        primedTrackLufs = float.NaN;
        hasPrimedTrackLoudness = false;
        smoothedGainLinear = 1f;
        appliedGainDb = 0f;
    }

    /// <inheritdoc/>
    public void ResetTransientForSeek() {
        meter.Reset();
        analyzedFrames = 0;
        if (mode == LoudnessNormalizationMode.Off) {
            smoothedGainLinear = 1f;
            appliedGainDb = 0f;
        }
    }

    /// <inheritdoc/>
    public IPostProcessingStage CloneForOfflineExport() {
        Bs1770LoudnessPostProcessingStage clone = new() {
            IsEnabled = IsEnabled
        };
        clone.ApplyParameters(mode, respectDolbyDialnorm);
        return clone;
    }

    /// <inheritdoc/>
    public void Dispose() {
        meter.Reset();
    }

    static float ResolveTargetLufs(LoudnessNormalizationMode normMode) => normMode switch {
        LoudnessNormalizationMode.EbuR128Minus23 => -23.0f,
        LoudnessNormalizationMode.AtmosMusicMinus18 => -18.0f,
        LoudnessNormalizationMode.StreamingMinus14 => -14.0f,
        LoudnessNormalizationMode.DolbyDialnorm => -27.0f,
        _ => float.NaN
    };

    float ComputeTargetGainDb(in LoudnessAnalysisSnapshot snap, float dialnorm, bool hasValidDialnorm, int sr) {
        // ATSC A/52 Dolby Dialnorm mode:
        // On Dolby bitstreams, -31 dBFS is the zero-attenuation reference (e.g., dialnorm -27 => -4 dB, -31 => 0 dB).
        if (mode == LoudnessNormalizationMode.DolbyDialnorm && hasValidDialnorm) {
            return Math.Clamp(-31.0f - dialnorm, MaxCutDb, 0f);
        }

        float targetLufs = ResolveTargetLufs(mode);
        if (float.IsNaN(targetLufs)) {
            return 0f;
        }

        bool hasReliableIntegrated = !float.IsNaN(snap.IntegratedLufs) &&
            snap.IntegratedLufs > -38f &&
            analyzedFrames >= (long)Math.Max(8000, sr) * 3 / 2; // >= 1.5 s gated integration for unprimed convergence
        bool hasReliablePrimedRefinement = !float.IsNaN(snap.IntegratedLufs) &&
            snap.IntegratedLufs > -38f &&
            analyzedFrames >= (long)Math.Max(8000, sr) * 6; // W63.2: >= 6.0 s hold before refining a primed anchor avoids quiet-intro pumping

        // W62.6 / W63.2: In target-LUFS modes (-23 / -18 / -14), Dolby Atmos bitstreams frequently declare nominal dialnorm
        // (e.g., -18 or default -31) while binaural HRTF rendering outputs 4-7 dB quieter than stereo FLAC.
        // Anchor to real measured/primed LUFS whenever it diverges > 1.5 dB from nominal dialnorm so Atmos == FLAC!
        if (respectDolbyDialnorm && hasValidDialnorm) {
            if (hasPrimedTrackLoudness && float.IsFinite(primedTrackLufs)) {
                if (hasReliablePrimedRefinement && MathF.Abs(snap.IntegratedLufs - primedTrackLufs) > 1.5f) {
                    return Math.Clamp(targetLufs - snap.IntegratedLufs, MaxCutDb, MaxBoostDb);
                }
                if (MathF.Abs(primedTrackLufs - dialnorm) > 1.5f) {
                    return Math.Clamp(targetLufs - primedTrackLufs, MaxCutDb, MaxBoostDb);
                }
            } else if (hasReliableIntegrated && MathF.Abs(snap.IntegratedLufs - dialnorm) > 1.5f) {
                return Math.Clamp(targetLufs - snap.IntegratedLufs, MaxCutDb, MaxBoostDb);
            }
            return Math.Clamp(targetLufs - dialnorm, MaxCutDb, MaxBoostDb);
        }

        // Static pre-scanned / ReplayGain / R128 track loudness anchor:
        // Keeps the ENTIRE track dynamic range intact (zero intro-to-chorus pumping!) just like Dialnorm/ReplayGain.
        // If actual rendered binaural output diverges > 1.5 dB from an offline downmix pre-scan after >= 6 s, smoothly refine.
        if (hasPrimedTrackLoudness && float.IsFinite(primedTrackLufs)) {
            if (hasReliablePrimedRefinement && MathF.Abs(snap.IntegratedLufs - primedTrackLufs) > 1.5f) {
                float refinedGain = Math.Clamp(targetLufs - snap.IntegratedLufs, MaxCutDb, MaxBoostDb);
                float primedGain = Math.Clamp(targetLufs - primedTrackLufs, MaxCutDb, MaxBoostDb);
                // Allow immediate downward protection; cap upward refinement to +6 dB until 12 s have integrated
                float maxUp = analyzedFrames >= (long)Math.Max(8000, sr) * 12 ? MaxBoostDb : primedGain + 6f;
                return Math.Clamp(refinedGain, MaxCutDb, MathF.Min(MaxBoostDb, maxUp));
            }
            return Math.Clamp(targetLufs - primedTrackLufs, MaxCutDb, MaxBoostDb);
        }

        // Freeze gain adaptation during near-silence to prevent amplifying room noise or fade-ins
        if (float.IsNaN(snap.MomentaryLufs) || snap.MomentaryLufs < SilenceFreezeLufs) {
            return float.NaN;
        }

        // Prefer two-stage gated Integrated LUFS once valid; fall back to Short-Term during initial 400ms..3s ramp
        float measured = !float.IsNaN(snap.IntegratedLufs)
            ? snap.IntegratedLufs
            : (!float.IsNaN(snap.ShortTermLufs) ? snap.ShortTermLufs : snap.MomentaryLufs);

        if (float.IsNaN(measured)) {
            return float.NaN;
        }
        return Math.Clamp(targetLufs - measured, MaxCutDb, MaxBoostDb);
    }
}
