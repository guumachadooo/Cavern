#nullable enable

using System;
using System.Numerics;
using Cavernize.Logic.Spatial;

namespace Cavernize.Logic.Media;

/// <summary>
/// Pure float PCM signal quality analyzer evaluating peak/RMS levels, crest factor dynamic range,
/// effective quantization bit depth, and ultrasonic Nyquist extension for hi-res streams.
/// </summary>
public static class PcmQualityAnalyzer {
    const double FloorAmplitude = 1e-7; // -140 dBFS floor
    const int PreferredFftSize = 4096;
    const int MinFftSize = 512;
    const int HiResThresholdHz = 88200;
    const double UpsampledRatioThreshold = 0.005;

    /// <summary>Analyzes an interleaved float32 PCM buffer and returns a <see cref="PcmQualityReport"/>.</summary>
    /// <param name="interleavedPcm">Interleaved float32 PCM samples normalized to [-1, +1].</param>
    /// <param name="sampleRate">Sample rate in Hz.</param>
    /// <param name="channels">Number of interleaved channels.</param>
    /// <param name="declaredBitDepth">Declared container bit depth (default 24).</param>
    public static PcmQualityReport Analyze(
        ReadOnlySpan<float> interleavedPcm,
        int sampleRate,
        int channels,
        int declaredBitDepth = 24) {
        if (interleavedPcm.IsEmpty || sampleRate <= 0 || channels <= 0) {
            return new PcmQualityReport {
                SampleRate = Math.Max(0, sampleRate),
                Channels = Math.Max(0, channels),
                DeclaredBitDepth = Math.Max(0, declaredBitDepth),
                EffectiveBitDepth = 0,
                PeakDbFs = -140.0,
                RmsDbFs = -140.0,
                TrueDynamicRangeDb = 0.0,
                NyquistExtensionRatio = 0.0,
                IsUpsampledSuspect = false,
                Verdict = "InsufficientAudio"
            };
        }

        int frameCount = interleavedPcm.Length / channels;
        if (frameCount <= 0) {
            return new PcmQualityReport {
                SampleRate = sampleRate,
                Channels = channels,
                DeclaredBitDepth = Math.Max(0, declaredBitDepth),
                EffectiveBitDepth = 0,
                PeakDbFs = -140.0,
                RmsDbFs = -140.0,
                TrueDynamicRangeDb = 0.0,
                NyquistExtensionRatio = 0.0,
                IsUpsampledSuspect = false,
                Verdict = "InsufficientAudio"
            };
        }

        int sampleCount = frameCount * channels;
        double peakAbs = 0.0;
        double sumSq = 0.0;
        uint orMask24 = 0;
        double maxErr16Signed32767 = 0.0;
        int nonSilentSamples = 0;

        for (int i = 0; i < sampleCount; i++) {
            float raw = interleavedPcm[i];
            if (!float.IsFinite(raw)) {
                continue;
            }

            double val = raw;
            double abs = Math.Abs(val);
            if (abs > peakAbs) {
                peakAbs = abs;
            }
            sumSq += val * val;

            if (abs >= FloorAmplitude) {
                double clamped = Math.Clamp(val, -1.0, 1.0);
                long q24 = (long)Math.Round(clamped * 8388608.0);
                orMask24 |= (uint)(q24 & 0xFFFFFFL);

                double scaled16 = clamped * 32767.0;
                double err16 = Math.Abs(scaled16 - Math.Round(scaled16));
                if (err16 > maxErr16Signed32767) {
                    maxErr16Signed32767 = err16;
                }
                nonSilentSamples++;
            }
        }

        double rms = Math.Sqrt(sumSq / sampleCount);
        double peakDbFs = 20.0 * Math.Log10(Math.Max(peakAbs, FloorAmplitude));
        double rmsDbFs = 20.0 * Math.Log10(Math.Max(rms, FloorAmplitude));
        double dynamicRangeDb = Math.Max(0.0, peakDbFs - rmsDbFs);

        int effectiveBits = ComputeEffectiveBitDepth(orMask24, nonSilentSamples, maxErr16Signed32767, declaredBitDepth);

        double nyquistRatio = 0.0;
        bool isUpsampledSuspect = false;
        if (sampleRate >= HiResThresholdHz && frameCount >= MinFftSize) {
            AnalyzeUltrasonicExtension(
                interleavedPcm,
                frameCount,
                sampleRate,
                channels,
                out nyquistRatio,
                out isUpsampledSuspect);
        }

        string verdict = BuildVerdict(sampleRate, declaredBitDepth, effectiveBits, peakDbFs, isUpsampledSuspect, nonSilentSamples);

        return new PcmQualityReport {
            SampleRate = sampleRate,
            Channels = channels,
            DeclaredBitDepth = Math.Max(0, declaredBitDepth),
            EffectiveBitDepth = effectiveBits,
            PeakDbFs = Math.Round(peakDbFs, 2),
            RmsDbFs = Math.Round(rmsDbFs, 2),
            TrueDynamicRangeDb = Math.Round(dynamicRangeDb, 2),
            NyquistExtensionRatio = Math.Round(nyquistRatio, 6),
            IsUpsampledSuspect = isUpsampledSuspect,
            Verdict = verdict
        };
    }

    static int ComputeEffectiveBitDepth(
        uint orMask24,
        int nonSilentSamples,
        double maxErr16Signed32767,
        int declaredBitDepth) {
        if (nonSilentSamples == 0) {
            return 0;
        }

        uint masked = orMask24 & 0xFFFFFFu;
        int trailingZeros = masked == 0 ? 24 : BitOperations.TrailingZeroCount(masked);
        int gridBits = trailingZeros >= 24 ? 1 : Math.Max(1, 24 - trailingZeros);

        if (gridBits > 16 && nonSilentSamples >= 16 && maxErr16Signed32767 < 1e-3) {
            gridBits = 16;
        }

        if (declaredBitDepth > 0) {
            return Math.Min(declaredBitDepth, gridBits);
        }
        return gridBits;
    }

    static void AnalyzeUltrasonicExtension(
        ReadOnlySpan<float> interleavedPcm,
        int frameCount,
        int sampleRate,
        int channels,
        out double nyquistExtensionRatio,
        out bool isUpsampledSuspect) {
        int nFft = PreferredFftSize;
        while (nFft > frameCount && nFft > MinFftSize) {
            nFft >>= 1;
        }
        if (frameCount < nFft) {
            nyquistExtensionRatio = 0.0;
            isUpsampledSuspect = false;
            return;
        }

        double[] re = new double[nFft];
        double[] im = new double[nFft];
        double[] hann = new double[nFft];
        double twoPiOverN = 2.0 * Math.PI / nFft;
        for (int i = 0; i < nFft; i++) {
            hann[i] = 0.5 * (1.0 - Math.Cos(twoPiOverN * i));
        }

        int maxWindows = Math.Min(8, Math.Max(1, frameCount / nFft));
        int hop = maxWindows > 1 ? Math.Max(nFft, (frameCount - nFft) / (maxWindows - 1)) : nFft;
        double invChannels = 1.0 / channels;
        double binHz = sampleRate / (double)nFft;
        int maxBin = nFft / 2;

        double midBandEnergy = 0.0;  // 10 kHz .. 20 kHz
        double highBandEnergy = 0.0; // > 20 kHz .. 0.49 * sampleRate

        for (int w = 0; w < maxWindows; w++) {
            int startFrame = Math.Min(w * hop, frameCount - nFft);
            for (int i = 0; i < nFft; i++) {
                int baseIdx = (startFrame + i) * channels;
                double mono = 0.0;
                for (int c = 0; c < channels; c++) {
                    float s = interleavedPcm[baseIdx + c];
                    if (float.IsFinite(s)) {
                        mono += s;
                    }
                }
                re[i] = mono * invChannels * hann[i];
                im[i] = 0.0;
            }

            MixedRadixFft.Transform(re, im, nFft, inverse: false);

            for (int bin = 1; bin < maxBin; bin++) {
                double freq = bin * binHz;
                if (freq < 10000.0 || freq > sampleRate * 0.49) {
                    continue;
                }

                double magSq = re[bin] * re[bin] + im[bin] * im[bin];
                if (freq <= 20000.0) {
                    midBandEnergy += magSq;
                } else {
                    highBandEnergy += magSq;
                }
            }
        }

        if (midBandEnergy > 1e-15) {
            nyquistExtensionRatio = Math.Min(10.0, highBandEnergy / midBandEnergy);
            isUpsampledSuspect = nyquistExtensionRatio < UpsampledRatioThreshold;
        } else if (highBandEnergy > 1e-15) {
            nyquistExtensionRatio = 1.0;
            isUpsampledSuspect = false;
        } else {
            nyquistExtensionRatio = 0.0;
            isUpsampledSuspect = false;
        }
    }

    static string BuildVerdict(
        int sampleRate,
        int declaredBitDepth,
        int effectiveBits,
        double peakDbFs,
        bool isUpsampledSuspect,
        int nonSilentSamples) {
        if (nonSilentSamples == 0) {
            return "DigitalSilence";
        }

        bool isPadded = declaredBitDepth >= 24 && effectiveBits > 0 && effectiveBits < declaredBitDepth;
        if (isUpsampledSuspect && isPadded) {
            return $"Suspect Upsampled Hi-Res & Padded {declaredBitDepth}-bit ({effectiveBits}-bit effective)";
        }
        if (isUpsampledSuspect) {
            return "Suspect Upsampled Hi-Res";
        }
        if (isPadded) {
            return $"Padded Bit Depth ({effectiveBits}-bit effective in {declaredBitDepth}-bit container)";
        }
        if (peakDbFs >= -0.05) {
            return "Valid (Peak Near 0 dBFS)";
        }
        if (sampleRate >= HiResThresholdHz && effectiveBits >= 24) {
            return "Verified Hi-Res";
        }
        return "Verified";
    }
}
