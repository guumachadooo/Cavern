using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Android.Content;
using Android.Media;

using Cavern.Channels;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Restoration;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace CavernizeAndroid.Services;

/// <summary>
/// Android Slot 1 Universal Lossless Twin discovery &amp; alignment service (W09).
/// Auto-discovers verified lossless <c>FLAC</c>/<c>WAV</c>/<c>ALAC</c> twins in the media library (or same directory),
/// auto-bypasses natively lossless streams (<c>TrueHD</c>/<c>DAMF</c>/<c>ADM</c>/<c>FLAC</c>/<c>WAV</c>/<c>LAF</c>)
/// and fake/upsampled lossless files via <see cref="AudioQualityAnalyzer"/>, decodes unified <c>float32 [-1, +1]</c>
/// PCM, and runs 3-stage sub-sample alignment via <see cref="UniversalLosslessTwinProvider"/> without disturbing live playback.
/// </summary>
public static partial class LosslessTwinDiscoveryService {
    [GeneratedRegex(@"(?<![a-z0-9])(?:dolby[\s._-]*atmos|atmos|lossless|hi[\s._-]*res|flac|e[\s._-]*ac[\s._-]*3|eac3|24[\s._-]*bit|16[\s._-]*bit|96[\s._-]*khz|48[\s._-]*khz|44\.?1[\s._-]*khz|192[\s._-]*khz)(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizeStripTokenRegex();

    const double AtmosProbeSeconds = 20.0;
    const double ExtendedAtmosProbeSeconds = 58.0;
    const int MaxDecodedTwinFrames = 48000 * 60 * 18; // Cap at ~18 min stereo (~414 MB float32 upper guard; typical song ~50 MB)
    const float Bs775InvSqrt2 = 0.70710678f;
    internal const string FfmpegBs775StereoPanFilter =
        "pan=stereo|FL=FL+0.70710678*FC+0.70710678*SL+0.70710678*BL+0.70710678*TFL+0.70710678*TSL+0.70710678*TBL+0.70710678*WL+0.70710678*FLC+0.5*BC+0.5*TFC+0.5*TBC|FR=FR+0.70710678*FC+0.70710678*SR+0.70710678*BR+0.70710678*TFR+0.70710678*TSR+0.70710678*TBR+0.70710678*WR+0.70710678*FRC+0.5*BC+0.5*TFC+0.5*TBC";
    const string FfmpegBs775MonoPanFilter =
        "pan=mono|c0=0.5*FL+0.5*FR+0.70710678*FC+0.35355339*SL+0.35355339*SR+0.35355339*BL+0.35355339*BR+0.35355339*TFL+0.35355339*TFR+0.35355339*TSL+0.35355339*TSR+0.35355339*TBL+0.35355339*TBR+0.35355339*WL+0.35355339*WR+0.5*FLC+0.5*FRC+0.5*BC+0.5*TFC+0.5*TBC";

    /// <summary>
    /// Returns true when the active <see cref="CavernizeTrack"/> or file path is natively lossless and should auto-bypass LGSR.
    /// Guards against Android MediaCodec / FFmpeg fallback WAV caches decoded from lossy MP3/AAC/M4A/OGG/Opus sources.
    /// </summary>
    public static bool IsTrackAlreadyLossless(CavernizeTrack track, string mediaPath) {
        if (track != null && track.IsLossySource) {
            return false;
        }
        string probePath = !string.IsNullOrEmpty(mediaPath) ? mediaPath : (track?.OriginalSourcePath ?? track?.Path ?? "");
        string ext = GetPathOrUriExtension(Android.App.Application.Context, probePath);
        if (ext is ".mp3" or ".aac" or ".ogg" or ".opus" or ".wma" or ".ac3" or ".ec3" or ".eac3") {
            return false;
        }
        if (track != null) {
            Codec c = track.SourceCodec != Codec.Unknown ? track.SourceCodec : track.Codec;
            if (c is Codec.TrueHD or Codec.DAMF or Codec.ADM_BWF or Codec.ADM_BWF_Atmos or
                Codec.LimitlessAudio or Codec.FLAC or Codec.DTS_HD) {
                return true;
            }
            if (c is Codec.PCM_LE or Codec.PCM_Float) {
                // Only treat PCM as natively lossless if the original source file is actually PCM/WAV/AIFF/CAF,
                // not a decoded fallback WAV from a lossy M4A/MP4/MKV container.
                if (ext is ".wav" or ".aif" or ".aiff" or ".caf" or ".flac" or ".laf" or "") {
                    string trackPath = track.Path ?? "";
                    bool isFallbackCacheWav = trackPath.Contains("decoded_fallback", StringComparison.OrdinalIgnoreCase) ||
                        trackPath.EndsWith("decoded.wav", StringComparison.OrdinalIgnoreCase);
                    if (!isFallbackCacheWav) {
                        return true;
                    }
                }
            }
        }
        return ext is ".flac" or ".wav" or ".laf" or ".atmos" or ".thd" or ".mlp";
    }

    /// <summary>
    /// Decodes an audio/video file (lossless or lossy) into unified stereo <c>float32 [-1, +1]</c> PCM arrays
    /// for background Slot 2B neural stem separation without disturbing live playback.
    /// </summary>
    public static bool TryDecodeTrackToStereoFloat(
        string filePath,
        int preferredSampleRate,
        string ffmpegPath,
        CancellationToken ct,
        out float[] left,
        out float[] right,
        out int sampleRate) {
        left = null;
        right = null;
        sampleRate = preferredSampleRate >= 8000 ? preferredSampleRate : 48000;
        Context effectiveCtx = Android.App.Application.Context;
        string readablePath = ResolveReadableMediaPath(effectiveCtx, TryParseUri(filePath), filePath);
        if (string.IsNullOrEmpty(readablePath)) {
            return false;
        }
        string safeFfmpeg = ResolveSafeFfmpegPath(effectiveCtx, ffmpegPath);
        AudioQualityReport syntheticReport = new() {
            SampleRateHz = sampleRate,
            DeclaredBitDepth = 24
        };
        return TryDecodeLosslessStereo(readablePath, syntheticReport, safeFfmpeg, ct, out left, out right, out sampleRate);
    }

    /// <summary>
    /// Asynchronously discovers, verifies, decodes, rate-matches, and sub-sample-syncs a lossless stereo twin
    /// for <paramref name="activeTrack"/>. Always returns a valid <see cref="UniversalLosslessTwinProvider"/> reflecting
    /// the resolved verification state (<c>Synced</c>, <c>BypassedAlreadyLossless</c>, <c>BypassedFakeLossless</c>, etc.).
    /// </summary>
    public static async Task<UniversalLosslessTwinProvider> DiscoverAndSyncAsync(
        Context ctx,
        MediaLibrarySnapshot snapshot,
        CavernizeTrack activeTrack,
        string activeMediaPath,
        string title,
        string artist,
        string album,
        LgsrConfig config,
        string ffmpegPath,
        CancellationToken ct) {
        UniversalLosslessTwinProvider provider = new();
        LgsrConfig safeCfg = (config ?? LgsrConfig.Default).Sanitize();

        if (!safeCfg.Enabled || !safeCfg.AutoDiscoverTwin) {
            provider.SetState(LosslessTwinVerificationState.None);
            return provider;
        }

        if (safeCfg.BypassOnAlreadyLossless && IsTrackAlreadyLossless(activeTrack, activeMediaPath)) {
            provider.SetState(LosslessTwinVerificationState.BypassedAlreadyLossless);
            return provider;
        }

        provider.SetState(LosslessTwinVerificationState.Searching);
        Context effectiveCtx = ctx ?? Android.App.Application.Context;
        string safeFfmpeg = ResolveSafeFfmpegPath(effectiveCtx, ffmpegPath);
        return await Task.Run(() => {
            ct.ThrowIfCancellationRequested();

            List<LibraryTrackItem> candidates = FindLosslessCandidates(
                effectiveCtx, snapshot, activeMediaPath, title, artist, album, safeCfg, out bool rejectedFake);
            if (candidates.Count == 0) {
                provider.SetState(rejectedFake
                    ? LosslessTwinVerificationState.BypassedFakeLossless
                    : LosslessTwinVerificationState.None);
                return provider;
            }

            int targetSr = activeTrack != null && activeTrack.SampleRate >= 8000 ? activeTrack.SampleRate : 48000;

            // Decode a lightweight 20 s mono probe first; if repetitive intro prevents high-consensus lock
            // (e.g. 1-bar loop intros like Lavender Haze / Maroon), expand lazily to 58 s without weakening thresholds.
            float[] atmosProbe = DecodeActiveTrackMonoProbe(effectiveCtx, activeTrack, activeMediaPath, targetSr, AtmosProbeSeconds, safeFfmpeg, ct);
            if (atmosProbe == null || atmosProbe.Length < SubSampleSyncEngine.GccFftSize) {
                AppLogger.Warn($"W09 LGSR: unable to extract mono sync probe for '{IOPath.GetFileName(activeMediaPath ?? "")}'.");
                provider.SetState(LosslessTwinVerificationState.BypassedLowConfidence);
                return provider;
            }
            float[] extendedAtmosProbe = null;
            bool triedExtendedProbe = false;

            for (int i = 0; i < candidates.Count; i++) {
                ct.ThrowIfCancellationRequested();
                LibraryTrackItem item = candidates[i];
                AudioQualityReport report = AudioQualityAnalyzer.EvaluateFast(item, effectiveCtx);
                string candDisplayName = GetTrackFileName(effectiveCtx, item, item.FilePath);

                if (safeCfg.RejectFakeLosslessTwins && report.IsFakeLossless) {
                    AppLogger.Info($"W09 LGSR: rejected fake lossless candidate '{candDisplayName}' (cutoff {report.SpectralCutoffHz} Hz).");
                    rejectedFake = true;
                    continue;
                }

                string candPath = ResolveReadableTrackPath(effectiveCtx, item);
                if (string.IsNullOrEmpty(candPath) ||
                    !TryDecodeLosslessStereo(candPath, report, safeFfmpeg, ct, out float[] twinL, out float[] twinR, out int twinSr)) {
                    AppLogger.Warn($"W09 LGSR: failed to decode lossless twin '{candDisplayName}'.");
                    continue;
                }

                LosslessTwinMetadata meta = new() {
                    FilePath = candPath,
                    FileName = candDisplayName,
                    CodecFamily = string.IsNullOrEmpty(report.CodecFamily) ? "FLAC" : report.CodecFamily,
                    NativeSampleRate = twinSr,
                    EffectiveBitDepth = report.EffectiveBitDepth > 0 ? report.EffectiveBitDepth : Math.Max(16, report.DeclaredBitDepth),
                    IsUpsampledHiRes = report.IsUpsampledHiRes,
                    SpectralCutoffHz = report.SpectralCutoffHz,
                    DynamicRangeDb = report.DynamicRangeDb
                };

                bool synced = provider.InitializeAndSync(
                    meta,
                    atmosProbe,
                    atmosProbeStartSample: 0L,
                    atmosSampleRate: targetSr,
                    losslessLeft: twinL,
                    losslessRight: twinR,
                    losslessSampleRate: twinSr,
                    minConfidenceGate: safeCfg.MinSyncConfidence);

                // W62.5: Adaptive two-pass probe expansion when intro periodicity yields low consensus or suspicious >2s shift
                bool needsExtendedPass = !synced ||
                    provider.SyncResult.ValidWindowCount < 4 ||
                    provider.SyncResult.Confidence < MathF.Max(safeCfg.MinSyncConfidence + 0.15f, 0.55f) ||
                    Math.Abs(provider.SyncResult.BaseOffsetSamples) > targetSr * 2.0;
                if (needsExtendedPass && twinL.Length > (int)(twinSr * (AtmosProbeSeconds + 4.0))) {
                    if (!triedExtendedProbe) {
                        triedExtendedProbe = true;
                        ct.ThrowIfCancellationRequested();
                        extendedAtmosProbe = DecodeActiveTrackMonoProbe(
                            effectiveCtx, activeTrack, activeMediaPath, targetSr, ExtendedAtmosProbeSeconds, safeFfmpeg, ct);
                    }
                    if (extendedAtmosProbe != null && extendedAtmosProbe.Length > atmosProbe.Length + targetSr * 4) {
                        UniversalLosslessTwinProvider extProvider = new();
                        bool extSynced = extProvider.InitializeAndSync(
                            meta,
                            extendedAtmosProbe,
                            atmosProbeStartSample: 0L,
                            atmosSampleRate: targetSr,
                            losslessLeft: twinL,
                            losslessRight: twinR,
                            losslessSampleRate: twinSr,
                            minConfidenceGate: safeCfg.MinSyncConfidence);
                        if (extSynced &&
                            (!synced ||
                             extProvider.SyncResult.ValidWindowCount > provider.SyncResult.ValidWindowCount ||
                             extProvider.SyncResult.Confidence > provider.SyncResult.Confidence + 0.03f ||
                             Math.Abs(provider.SyncResult.BaseOffsetSamples) > targetSr * 2.0)) {
                            provider.Dispose();
                            provider = extProvider;
                            synced = true;
                        } else {
                            extProvider.Dispose();
                        }
                    }
                }

                if (synced &&
                    Math.Abs(provider.SyncResult.BaseOffsetSamples) > targetSr * 2.5 &&
                    (provider.SyncResult.ValidWindowCount < 5 || provider.SyncResult.Confidence < 0.65f)) {
                    AppLogger.Warn(
                        $"W62.5 LGSR rejected implausible multi-second twin '{meta.FileName}': " +
                        $"offset={provider.SyncResult.BaseOffsetSamples * 1000.0 / targetSr:0.0} ms, " +
                        $"conf={provider.SyncResult.Confidence:0.00}, win={provider.SyncResult.ValidWindowCount}/{provider.SyncResult.TotalWindowCount}.");
                    synced = false;
                }

                if (synced) {
                    SubSampleSyncResult sr = provider.SyncResult;
                    AppLogger.Info(
                        $"W09 LGSR synced '{meta.FileName}' ({meta.FormatSummary}): " +
                        $"offset={sr.BaseOffsetSamples:0.00} samp ({sr.BaseOffsetSamples * 1000.0 / targetSr:0.00} ms), " +
                        $"drift={sr.DriftPpm:+0.00;-0.00;0.00} ppm, conf={sr.Confidence:0.00}, win={sr.ValidWindowCount}/{sr.TotalWindowCount}.");
                    return provider;
                }
            }

            provider.SetState(rejectedFake
                ? LosslessTwinVerificationState.BypassedFakeLossless
                : LosslessTwinVerificationState.BypassedLowConfidence);
            return provider;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Computes a bounded (&lt;=16 s) GCC-PHAT sub-sample offset &amp; ppm drift alignment between an Atmos/multichannel
    /// variant and a Stereo/Lossless variant of the same song in the canonical <see cref="SubSampleSyncEngine"/>
    /// convention (<c>losslessSample = BaseOffsetSamples + atmosSample * (1 + DriftPpm * 1e-6)</c> at <paramref name="syncSampleRate"/>).
    /// Used during live FLAC ↔ Atmos variant hot-swaps when LGSR has not yet cached an alignment.
    /// </summary>
    public static bool TryComputeCrossVariantSync(
        Context ctx,
        CavernizeTrack atmosTrack,
        string atmosMediaPath,
        CavernizeTrack losslessTrack,
        string losslessMediaPath,
        string ffmpegPath,
        CancellationToken ct,
        out SubSampleSyncResult syncResult,
        out int syncSampleRate) {
        syncResult = default;
        syncSampleRate = atmosTrack != null && atmosTrack.SampleRate >= 8000
            ? atmosTrack.SampleRate
            : (losslessTrack != null && losslessTrack.SampleRate >= 8000 ? losslessTrack.SampleRate : 48000);
        try {
            ct.ThrowIfCancellationRequested();
            Context effectiveCtx = ctx ?? Android.App.Application.Context;
            string safeFfmpeg = ResolveSafeFfmpegPath(effectiveCtx, ffmpegPath);
            const double SwapProbeSeconds = 20.0;
            const double ExtendedSwapProbeSeconds = 56.0;

            float[] atmosProbe = DecodeActiveTrackMonoProbe(
                effectiveCtx, atmosTrack, atmosMediaPath, syncSampleRate, SwapProbeSeconds, safeFfmpeg, ct);
            if (atmosProbe == null || atmosProbe.Length < SubSampleSyncEngine.GccFftSize) {
                return false;
            }

            ct.ThrowIfCancellationRequested();
            float[] losslessProbe = DecodeActiveTrackMonoProbe(
                effectiveCtx, losslessTrack, losslessMediaPath, syncSampleRate, SwapProbeSeconds, safeFfmpeg, ct);
            if (losslessProbe == null || losslessProbe.Length < SubSampleSyncEngine.GccFftSize) {
                return false;
            }

            SubSampleSyncResult res = SubSampleSyncEngine.Align(
                atmosProbe,
                losslessProbe,
                syncSampleRate,
                SubSampleSyncEngine.DefaultMaxMacroSearchSeconds,
                minConfidenceGate: 0.35f);

            // W62.5: If intro periodicity yields low consensus or suspicious >2s shift, expand to 56s before accepting
            bool needExtended = !res.IsSynced ||
                res.ValidWindowCount < 4 ||
                res.Confidence < 0.55f ||
                Math.Abs(res.BaseOffsetSamples) > syncSampleRate * 2.0;
            if (needExtended) {
                ct.ThrowIfCancellationRequested();
                float[] extAtmos = DecodeActiveTrackMonoProbe(
                    effectiveCtx, atmosTrack, atmosMediaPath, syncSampleRate, ExtendedSwapProbeSeconds, safeFfmpeg, ct);
                ct.ThrowIfCancellationRequested();
                float[] extLossless = DecodeActiveTrackMonoProbe(
                    effectiveCtx, losslessTrack, losslessMediaPath, syncSampleRate, ExtendedSwapProbeSeconds, safeFfmpeg, ct);
                if (extAtmos != null && extLossless != null &&
                    extAtmos.Length > atmosProbe.Length + syncSampleRate * 4 &&
                    extLossless.Length > losslessProbe.Length + syncSampleRate * 4) {
                    SubSampleSyncResult extRes = SubSampleSyncEngine.Align(
                        extAtmos,
                        extLossless,
                        syncSampleRate,
                        SubSampleSyncEngine.DefaultMaxMacroSearchSeconds,
                        minConfidenceGate: 0.35f);
                    if (extRes.IsSynced &&
                        (!res.IsSynced ||
                         extRes.ValidWindowCount > res.ValidWindowCount ||
                         extRes.Confidence > res.Confidence + 0.03f ||
                         Math.Abs(res.BaseOffsetSamples) > syncSampleRate * 2.0)) {
                        res = extRes;
                    }
                }
            }

            int minWindows = res.TotalWindowCount >= 5 ? 3 : (res.TotalWindowCount >= 3 ? 2 : 1);
            if (!res.IsSynced || res.ValidWindowCount < minWindows) {
                return false;
            }
            if (Math.Abs(res.BaseOffsetSamples) > syncSampleRate * 2.5 &&
                (res.ValidWindowCount < 5 || res.Confidence < 0.65f)) {
                AppLogger.Warn(
                    $"W62.5 TryComputeCrossVariantSync rejected implausible multi-second offset " +
                    $"{res.BaseOffsetSamples * 1000.0 / syncSampleRate:0.0} ms (conf={res.Confidence:0.00}, win={res.ValidWindowCount}/{res.TotalWindowCount}).");
                return false;
            }
            syncResult = res;
            return true;
        } catch (OperationCanceledException) {
            throw;
        } catch (Exception ex) {
            AppLogger.Warn($"W62 TryComputeCrossVariantSync: {ex.Message}");
            return false;
        }
    }

    static float[] DecodeActiveTrackMonoProbe(
        Context ctx,
        CavernizeTrack activeTrack,
        string fallbackMediaPath,
        int targetSampleRate,
        double seconds,
        string safeFfmpeg,
        CancellationToken ct) {
        // 1. Prefer the exact decoded/extracted local bitstream path backing CavernizeTrack for 0.000-sample MDCT parity
        string trackPath = activeTrack?.Path;
        if (!string.IsNullOrEmpty(trackPath) && CanOpenFileForRead(trackPath)) {
            float[] nativeMono = TryDecodeCavernNativeMonoProbe(trackPath, targetSampleRate, seconds, ct);
            if (nativeMono != null && nativeMono.Length >= SubSampleSyncEngine.GccFftSize) {
                return nativeMono;
            }
        }
        string rawPath = activeTrack?.RawBitstreamPath;
        if (!string.IsNullOrEmpty(rawPath) &&
            !string.Equals(rawPath, trackPath, StringComparison.OrdinalIgnoreCase) &&
            CanOpenFileForRead(rawPath)) {
            float[] rawMono = TryDecodeCavernNativeMonoProbe(rawPath, targetSampleRate, seconds, ct);
            if (rawMono != null && rawMono.Length >= SubSampleSyncEngine.GccFftSize) {
                return rawMono;
            }
        }
        // 2. Fallback to full DecodeMonoProbe chain (Cavern native on media path -> FFmpeg -> MediaCodec)
        if (!string.IsNullOrEmpty(fallbackMediaPath)) {
            float[] probe = DecodeMonoProbe(ctx, fallbackMediaPath, targetSampleRate, seconds, safeFfmpeg, ct);
            if (probe != null && probe.Length >= SubSampleSyncEngine.GccFftSize) {
                return probe;
            }
        }
        if (!string.IsNullOrEmpty(trackPath) &&
            !string.Equals(trackPath, fallbackMediaPath, StringComparison.OrdinalIgnoreCase)) {
            return DecodeMonoProbe(ctx, trackPath, targetSampleRate, seconds, safeFfmpeg, ct);
        }
        return null;
    }

    static List<LibraryTrackItem> FindLosslessCandidates(
        Context ctx,
        MediaLibrarySnapshot snapshot,
        string activeMediaPath,
        string title,
        string artist,
        string album,
        LgsrConfig cfg,
        out bool rejectedFake) {
        rejectedFake = false;
        List<LibraryTrackItem> pool = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(activeMediaPath)) {
            seen.Add(activeMediaPath);
        }

        if (snapshot != null && !string.IsNullOrEmpty(activeMediaPath)) {
            List<LibraryTrackItem> variants = MediaLibraryService.FindVariantsForTrack(
                snapshot, activeMediaPath, title, artist, album);
            for (int i = 0; i < variants.Count; i++) {
                LibraryTrackItem v = variants[i];
                if (v == null || (v.ContentUri == null && !IsUriString(v.FilePath) && !CanOpenFileForRead(v.FilePath))) {
                    continue;
                }
                if (seen.Add(v.CacheKey)) {
                    pool.Add(v);
                }
            }
        }

        // Also inspect sibling files in the same directory for standalone opened files outside MediaStore
        if (!string.IsNullOrEmpty(activeMediaPath)) {
            try {
                Android.Net.Uri activeUri = TryParseUri(activeMediaPath);
                string dir = AndroidFileHelper.TryGetOriginalDirectory(ctx, activeUri, activeMediaPath);
                string stemSource = !IsUriString(activeMediaPath)
                    ? IOPath.GetFileNameWithoutExtension(activeMediaPath)
                    : (activeUri != null && ctx != null ? IOPath.GetFileNameWithoutExtension(AndroidFileHelper.GetDisplayName(ctx, activeUri) ?? "") : "");
                string baseStem = NormalizeBaseName(stemSource);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && !string.IsNullOrEmpty(baseStem)) {
                    foreach (string file in Directory.EnumerateFiles(dir)) {
                        string ext = IOPath.GetExtension(file).ToLowerInvariant();
                        if (ext is not (".flac" or ".wav" or ".m4a")) {
                            continue;
                        }
                        if (!CanOpenFileForRead(file) || !seen.Add(file)) {
                            continue;
                        }
                        string candBase = NormalizeBaseName(IOPath.GetFileNameWithoutExtension(file));
                        if (!string.Equals(candBase, baseStem, StringComparison.OrdinalIgnoreCase)) {
                            continue;
                        }
                        FileInfo fi = new(file);
                        pool.Add(new LibraryTrackItem {
                            FilePath = file,
                            Title = IOPath.GetFileNameWithoutExtension(file),
                            FormatBadge = ext.TrimStart('.').ToUpperInvariant(),
                            ChannelCount = 2,
                            FileSizeBytes = fi.Length,
                            LastModifiedTicks = fi.LastWriteTimeUtc.Ticks
                        });
                    }
                }
            } catch {
                // Directory read may be restricted by scoped storage; MediaLibrary snapshot remains primary
            }
        }

        List<(LibraryTrackItem item, AudioQualityReport report)> valid = [];
        for (int i = 0; i < pool.Count; i++) {
            LibraryTrackItem item = pool[i];
            AudioQualityReport rep = AudioQualityAnalyzer.EvaluateFast(item, ctx);
            if (!rep.IsLossless) {
                continue;
            }
            if (rep.Channels > 2 && rep.Category != AudioTierCategory.Stereo) {
                continue;
            }
            if (cfg.RejectFakeLosslessTwins && rep.IsFakeLossless) {
                rejectedFake = true;
                continue;
            }
            valid.Add((item, rep));
        }

        valid.Sort((a, b) => {
            int fakeCmp = a.report.IsUpsampledHiRes.CompareTo(b.report.IsUpsampledHiRes);
            if (fakeCmp != 0) return fakeCmp;
            int scoreCmp = b.report.Score.CompareTo(a.report.Score);
            if (scoreCmp != 0) return scoreCmp;
            return b.report.EffectiveBitDepth.CompareTo(a.report.EffectiveBitDepth);
        });

        List<LibraryTrackItem> result = new(valid.Count);
        for (int i = 0; i < valid.Count; i++) {
            result.Add(valid[i].item);
        }
        return result;
    }

    static bool TryDecodeLosslessStereo(
        string filePath,
        AudioQualityReport report,
        string ffmpegPath,
        CancellationToken ct,
        out float[] left,
        out float[] right,
        out int sampleRate) {
        left = null;
        right = null;
        sampleRate = report?.SampleRateHz > 0 ? report.SampleRateHz : 48000;

        string ext = IOPath.GetExtension(filePath ?? "").ToLowerInvariant();
        if (ext == ".wav" && TryDecodeWavStereo(filePath, ct, out left, out right, out sampleRate)) {
            return true;
        }

        // Prefer libffmpeg.so float32 decode for all non-WAV lossless containers (16/24-bit FLAC, ALAC/M4A):
        // ~75x faster than Android MediaCodec (~0.13s vs ~10s) and opens 0 MediaCodec Binder/Ashmem FDs.
        bool preferFfmpeg = !string.IsNullOrEmpty(ffmpegPath) && IOFile.Exists(ffmpegPath) && ext != ".wav";
        if (preferFfmpeg && TryDecodeFfmpegStereoFloat(filePath, ffmpegPath, sampleRate, ct, out left, out right)) {
            return true;
        }

        if (TryDecodeMediaCodecStereoFloat(filePath, ct, out left, out right, out sampleRate)) {
            return true;
        }

        if (!preferFfmpeg && !string.IsNullOrEmpty(ffmpegPath) && IOFile.Exists(ffmpegPath) &&
            TryDecodeFfmpegStereoFloat(filePath, ffmpegPath, sampleRate, ct, out left, out right)) {
            return true;
        }

        return false;
    }

    static readonly byte[] WaveExtensibleGuidTail = [
        0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    ];

    static bool ReadExactWavBytes(System.IO.Stream fs, Span<byte> dst) {
        int total = 0;
        while (total < dst.Length) {
            int n = fs.Read(dst.Slice(total));
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    static bool TryDecodeWavStereo(
        string path,
        CancellationToken ct,
        out float[] left,
        out float[] right,
        out int sampleRate) {
        left = null;
        right = null;
        sampleRate = 48000;
        try {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 44) return false;

            Span<byte> riffHdr = stackalloc byte[12];
            if (!ReadExactWavBytes(fs, riffHdr)) return false;
            bool isRiff = riffHdr[0] == 'R' && riffHdr[1] == 'I' && riffHdr[2] == 'F' && riffHdr[3] == 'F';
            bool isRf64 = riffHdr[0] == 'R' && riffHdr[1] == 'F' && riffHdr[2] == '6' && riffHdr[3] == '4';
            if ((!isRiff && !isRf64) || riffHdr[8] != 'W' || riffHdr[9] != 'A' || riffHdr[10] != 'V' || riffHdr[11] != 'E') {
                return false;
            }

            int channels = 2;
            int audioFmt = 1;
            int bits = 16;
            bool isFloat = false;
            bool fmtValid = false;
            long dataOffset = -1;
            long dataLen = 0;
            long rf64DataSize = -1;
            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> fmtBuf = stackalloc byte[40];
            Span<byte> ds64Buf = stackalloc byte[24];
            int maxChunks = 512;

            while (maxChunks-- > 0 && fs.Position + 8 <= fs.Length) {
                ct.ThrowIfCancellationRequested();
                if (!ReadExactWavBytes(fs, chunkHdr)) break;
                uint szU32 = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr[4..8]);
                long chunkDataStart = fs.Position;

                bool isDs64 = chunkHdr[0] == 'd' && chunkHdr[1] == 's' && chunkHdr[2] == '6' && chunkHdr[3] == '4';
                bool isFmt = chunkHdr[0] == 'f' && chunkHdr[1] == 'm' && chunkHdr[2] == 't' && chunkHdr[3] == ' ';
                bool isData = chunkHdr[0] == 'd' && chunkHdr[1] == 'a' && chunkHdr[2] == 't' && chunkHdr[3] == 'a';

                if (isDs64 && szU32 >= 24 && chunkDataStart + 24 <= fs.Length) {
                    if (ReadExactWavBytes(fs, ds64Buf)) {
                        rf64DataSize = BinaryPrimitives.ReadInt64LittleEndian(ds64Buf.Slice(8, 8));
                    }
                } else if (isFmt && szU32 >= 16 && chunkDataStart + 16 <= fs.Length) {
                    int toRead = (int)Math.Min(40, Math.Min(szU32, (ulong)(fs.Length - chunkDataStart)));
                    if (ReadExactWavBytes(fs, fmtBuf[..toRead])) {
                        audioFmt = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf[..2]);
                        channels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(2, 2));
                        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmtBuf.Slice(4, 4));
                        bits = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(14, 2));
                        if (audioFmt == 1) {
                            isFloat = false;
                            fmtValid = true;
                        } else if (audioFmt == 3) {
                            isFloat = bits == 32;
                            fmtValid = bits == 32;
                        } else if (audioFmt == 0xFFFE && toRead >= 40) {
                            uint subFormatData1 = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf.Slice(24, 4));
                            bool tailMatches = fmtBuf.Slice(28, 12).SequenceEqual(WaveExtensibleGuidTail);
                            if (tailMatches && subFormatData1 == 3u && bits == 32) {
                                isFloat = true;
                                fmtValid = true;
                            } else if (tailMatches && subFormatData1 == 1u) {
                                isFloat = false;
                                fmtValid = true;
                            }
                        }
                    }
                } else if (isData) {
                    dataOffset = chunkDataStart;
                    long avail = fs.Length - dataOffset;
                    if (szU32 == 0xFFFFFFFF && rf64DataSize > 0) {
                        dataLen = Math.Min(rf64DataSize, avail);
                    } else if (szU32 > 0) {
                        dataLen = Math.Min(szU32, avail);
                    } else {
                        dataLen = avail;
                    }
                    if (fmtValid) break;
                }

                long chunkLen = (szU32 == 0xFFFFFFFF && isData && rf64DataSize > 0) ? rf64DataSize : szU32;
                long paddedLen = chunkLen + (chunkLen & 1L);
                long nextPos = chunkDataStart + paddedLen;
                if (nextPos < chunkDataStart || nextPos > fs.Length) break;
                fs.Position = nextPos;
            }

            if (!fmtValid || dataOffset < 0 || channels <= 0 || bits < 16 || sampleRate < 8000) {
                return false;
            }
            int bytesPerSample = bits / 8;
            int frameBytes = bytesPerSample * channels;
            long totalFrames = Math.Min(dataLen / frameBytes, MaxDecodedTwinFrames);
            if (totalFrames < SubSampleSyncEngine.GccFftSize) {
                return false;
            }

            ct.ThrowIfCancellationRequested();
            BuildBs775DownmixWeights(channels, out float[] wL, out float[] wR);
            fs.Seek(dataOffset, SeekOrigin.Begin);
            int targetFrames = (int)totalFrames;
            left = new float[targetFrames];
            right = new float[targetFrames];

            const int chunkFrames = 16384;
            byte[] chunk = new byte[chunkFrames * frameBytes];
            int framesDone = 0;
            int carry = 0;

            while (framesDone < targetFrames) {
                ct.ThrowIfCancellationRequested();
                int remainBytes = (targetFrames - framesDone) * frameBytes;
                int toRead = Math.Min(chunk.Length - carry, remainBytes);
                if (toRead <= 0) break;
                int got = fs.Read(chunk, carry, toRead);
                if (got <= 0) break;

                int totalBytes = carry + got;
                int readyFrames = Math.Min(totalBytes / frameBytes, targetFrames - framesDone);
                for (int f = 0; f < readyFrames; f++) {
                    int baseOff = f * frameBytes;
                    DownmixBs775PcmStereo(chunk, baseOff, channels, bytesPerSample, bits, isFloat, wL, wR, out float l, out float r);
                    left[framesDone + f] = l;
                    right[framesDone + f] = r;
                }
                framesDone += readyFrames;

                int consumed = readyFrames * frameBytes;
                carry = totalBytes - consumed;
                if (carry > 0) {
                    Buffer.BlockCopy(chunk, consumed, chunk, 0, carry);
                }
            }

            if (framesDone < SubSampleSyncEngine.GccFftSize) {
                left = null;
                right = null;
                return false;
            }
            if (framesDone < targetFrames) {
                Array.Resize(ref left, framesDone);
                Array.Resize(ref right, framesDone);
            }
            return true;
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return false;
        }
    }

    static float ReadWavSampleNormalized(byte[] buf, int off, int bits, bool isFloat) {
        if (isFloat && bits == 32) {
            return BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4));
        }
        if (bits == 16) {
            return BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(off, 2)) * (1f / 32768f);
        }
        if (bits == 24) {
            int v = buf[off] | (buf[off + 1] << 8) | ((sbyte)buf[off + 2] << 16);
            return v * (1f / 8388608f);
        }
        if (bits == 32) {
            return (float)(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4)) * (1.0 / 2147483648.0));
        }
        return 0f;
    }

    static float SanitizeFloat(float v) {
        if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
        if (v > 2f) return 2f;
        if (v < -2f) return -2f;
        return v;
    }

    static void BuildBs775DownmixWeights(int channels, out float[] weightL, out float[] weightR) =>
        BuildBs775DownmixWeights(channels, 1f, out weightL, out weightR);

    internal static void BuildBs775DownmixWeights(int channels, float monoChannelWeight, out float[] weightL, out float[] weightR) {
        int ch = Math.Max(1, channels);
        weightL = new float[ch];
        weightR = new float[ch];
        if (ch == 1) {
            weightL[0] = monoChannelWeight;
            weightR[0] = monoChannelWeight;
            return;
        }
        if (ch == 2) {
            weightL[0] = 1f;
            weightR[1] = 1f;
            return;
        }
        ReferenceChannel[] matrix = ChannelPrototype.GetStandardMatrix(ch);
        for (int c = 0; c < ch; c++) {
            ReferenceChannel rc = c < matrix.Length ? matrix[c] : ReferenceChannel.Unknown;
            ChannelPrototype proto = ChannelPrototype.Mapping[(int)rc];
            if (proto.LFE || proto.Muted) {
                continue;
            }
            switch (rc) {
                case ReferenceChannel.FrontLeft:
                    weightL[c] = 1f;
                    break;
                case ReferenceChannel.FrontRight:
                    weightR[c] = 1f;
                    break;
                case ReferenceChannel.FrontCenter:
                    weightL[c] = Bs775InvSqrt2;
                    weightR[c] = Bs775InvSqrt2;
                    break;
                case ReferenceChannel.FrontLeftCenter:
                    weightL[c] = 0.8535534f;
                    weightR[c] = 0.3535534f;
                    break;
                case ReferenceChannel.FrontRightCenter:
                    weightL[c] = 0.3535534f;
                    weightR[c] = 0.8535534f;
                    break;
                case ReferenceChannel.SideLeft:
                case ReferenceChannel.RearLeft:
                case ReferenceChannel.TopFrontLeft:
                case ReferenceChannel.TopSideLeft:
                case ReferenceChannel.TopRearLeft:
                case ReferenceChannel.WideLeft:
                    weightL[c] = Bs775InvSqrt2;
                    break;
                case ReferenceChannel.SideRight:
                case ReferenceChannel.RearRight:
                case ReferenceChannel.TopFrontRight:
                case ReferenceChannel.TopSideRight:
                case ReferenceChannel.TopRearRight:
                case ReferenceChannel.WideRight:
                    weightR[c] = Bs775InvSqrt2;
                    break;
                case ReferenceChannel.RearCenter:
                case ReferenceChannel.TopFrontCenter:
                case ReferenceChannel.TopRearCenter:
                case ReferenceChannel.GodsVoice:
                case ReferenceChannel.BottomSurround:
                    weightL[c] = 0.5f;
                    weightR[c] = 0.5f;
                    break;
                default:
                    if ((c & 1) == 0) {
                        weightL[c] = Bs775InvSqrt2;
                    } else {
                        weightR[c] = Bs775InvSqrt2;
                    }
                    break;
            }
        }
    }

    static void DownmixBs775PcmStereo(
        byte[] buf,
        int baseOff,
        int channels,
        int bytesPerSample,
        int bits,
        bool isFloat,
        float[] weightL,
        float[] weightR,
        out float l,
        out float r) {
        if (channels <= 1) {
            float m = SanitizeFloat(ReadWavSampleNormalized(buf, baseOff, bits, isFloat));
            l = m;
            r = m;
            return;
        }
        if (channels == 2) {
            l = SanitizeFloat(ReadWavSampleNormalized(buf, baseOff, bits, isFloat));
            r = SanitizeFloat(ReadWavSampleNormalized(buf, baseOff + bytesPerSample, bits, isFloat));
            return;
        }
        float sumL = 0f;
        float sumR = 0f;
        for (int c = 0; c < channels; c++) {
            float wl = weightL[c];
            float wr = weightR[c];
            if (wl == 0f && wr == 0f) continue;
            float s = SanitizeFloat(ReadWavSampleNormalized(buf, baseOff + c * bytesPerSample, bits, isFloat));
            sumL += s * wl;
            sumR += s * wr;
        }
        l = SanitizeFloat(sumL);
        r = SanitizeFloat(sumR);
    }

    static float DownmixBs775InterleavedMono(
        float[] interleaved,
        int baseOff,
        int channels,
        float[] weightL,
        float[] weightR) {
        if (channels <= 1) {
            return SanitizeFloat(interleaved[baseOff]);
        }
        float sumL = 0f;
        float sumR = 0f;
        for (int c = 0; c < channels; c++) {
            float wl = weightL[c];
            float wr = weightR[c];
            if (wl == 0f && wr == 0f) continue;
            float s = SanitizeFloat(interleaved[baseOff + c]);
            sumL += s * wl;
            sumR += s * wr;
        }
        return 0.5f * (SanitizeFloat(sumL) + SanitizeFloat(sumR));
    }

    static bool IsPotentiallyDolbyDrcContainer(string path) {
        if (string.IsNullOrEmpty(path)) return false;
        string ext = IOPath.GetExtension(path).ToLowerInvariant();
        return ext is ".ec3" or ".eac3" or ".ac3" or ".m4a" or ".mp4" or ".m4v" or ".mov" or ".mkv" or ".mka" or ".ts" or ".m2ts";
    }

    static bool TryDecodeFfmpegStereoFloat(
        string path,
        string ffmpegPath,
        int sampleRate,
        CancellationToken ct,
        out float[] left,
        out float[] right) {
        // W47: Disable Dolby E-AC-3/AC-3 dynamic range compression (-drc_scale 0) when decoding Atmos/Dolby streams
        // and apply explicit ITU-R BS.775 stereo pan (!LFE) with clean fallbacks if container/layout differs.
        bool tryDrc = IsPotentiallyDolbyDrcContainer(path);
        if (tryDrc &&
            TryRunFfmpegStereoFloat(path, ffmpegPath, sampleRate, disableDolbyDrc: true, useBs775Pan: true, ct, out left, out right)) {
            return true;
        }
        if (TryRunFfmpegStereoFloat(path, ffmpegPath, sampleRate, disableDolbyDrc: false, useBs775Pan: true, ct, out left, out right)) {
            return true;
        }
        return TryRunFfmpegStereoFloat(path, ffmpegPath, sampleRate, disableDolbyDrc: false, useBs775Pan: false, ct, out left, out right);
    }

    static bool TryRunFfmpegStereoFloat(
        string path,
        string ffmpegPath,
        int sampleRate,
        bool disableDolbyDrc,
        bool useBs775Pan,
        CancellationToken ct,
        out float[] left,
        out float[] right) {
        left = null;
        right = null;
        try {
            ct.ThrowIfCancellationRequested();
            ProcessStartInfo psi = new() {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            if (disableDolbyDrc) {
                psi.ArgumentList.Add("-drc_scale");
                psi.ArgumentList.Add("0");
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("-vn");
            if (useBs775Pan) {
                psi.ArgumentList.Add("-af");
                psi.ArgumentList.Add(FfmpegBs775StereoPanFilter);
            }
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add(sampleRate.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("f32le");
            psi.ArgumentList.Add("-");
            FFmpegInstallerService.ConfigureProcessStartInfo(psi, ffmpegPath);

            using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return false;

            using CancellationTokenRegistration ctr = ct.Register(() => {
                try {
                    if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                } catch { }
            });

            // Drain stderr asynchronously so FFmpeg never deadlocks on a full 64 KB pipe buffer
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

            // W62.6: 16384 floats = 64 KB (<85 KB LOH threshold) rented from ArrayPool so 3s FLAC decode
            // during live Atmos playback generates zero LOH allocations and zero blocking Gen2 GC audio glitches.
            const int blockFrames = 16384;
            List<(float[] L, float[] R, int Count)> blocks = [];
            float[] curL = ArrayPool<float>.Shared.Rent(blockFrames);
            float[] curR = ArrayPool<float>.Shared.Rent(blockFrames);
            int curCount = 0;
            int totalFrames = 0;

            byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
            int carry = 0;
            try {
                try {
                    while (totalFrames < MaxDecodedTwinFrames) {
                        ct.ThrowIfCancellationRequested();
                        int read = proc.StandardOutput.BaseStream.Read(buf, carry, 65536 - carry);
                        if (read <= 0) break;

                        int totalBytes = carry + read;
                        int readyFrames = Math.Min(totalBytes / 8, MaxDecodedTwinFrames - totalFrames);
                        for (int f = 0; f < readyFrames; f++) {
                            int off = f * 8;
                            curL[curCount] = SanitizeFloat(BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off, 4)));
                            curR[curCount] = SanitizeFloat(BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off + 4, 4)));
                            curCount++;
                            totalFrames++;
                            if (curCount == blockFrames) {
                                blocks.Add((curL, curR, curCount));
                                curL = ArrayPool<float>.Shared.Rent(blockFrames);
                                curR = ArrayPool<float>.Shared.Rent(blockFrames);
                                curCount = 0;
                                if ((blocks.Count & 15) == 0) {
                                    Thread.Yield();
                                }
                            }
                        }

                        int consumed = readyFrames * 8;
                        carry = totalBytes - consumed;
                        if (carry > 0) {
                            Buffer.BlockCopy(buf, consumed, buf, 0, carry);
                        }
                        if (totalFrames >= MaxDecodedTwinFrames) {
                            try { proc.Kill(entireProcessTree: true); } catch { }
                            break;
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                } catch (OperationCanceledException) {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    throw;
                } catch when (ct.IsCancellationRequested) {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    ct.ThrowIfCancellationRequested();
                } finally {
                    try { proc.WaitForExit(2000); } catch { }
                    try { stderrTask.Wait(400); } catch { }
                }

                if (curCount > 0) {
                    blocks.Add((curL, curR, curCount));
                    curL = null;
                    curR = null;
                }
                if (totalFrames < SubSampleSyncEngine.GccFftSize) {
                    return false;
                }

                left = new float[totalFrames];
                right = new float[totalFrames];
                int dst = 0;
                for (int b = 0; b < blocks.Count; b++) {
                    var (bL, bR, cnt) = blocks[b];
                    Array.Copy(bL, 0, left, dst, cnt);
                    Array.Copy(bR, 0, right, dst, cnt);
                    dst += cnt;
                    ArrayPool<float>.Shared.Return(bL);
                    ArrayPool<float>.Shared.Return(bR);
                    blocks[b] = default;
                }
                return true;
            } finally {
                ArrayPool<byte>.Shared.Return(buf);
                if (curL != null) ArrayPool<float>.Shared.Return(curL);
                if (curR != null) ArrayPool<float>.Shared.Return(curR);
                for (int b = 0; b < blocks.Count; b++) {
                    var (bL, bR, _) = blocks[b];
                    if (bL != null) ArrayPool<float>.Shared.Return(bL);
                    if (bR != null) ArrayPool<float>.Shared.Return(bR);
                    blocks[b] = default;
                }
            }
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return false;
        }
    }

    static bool TryDecodeMediaCodecStereoFloat(
        string path,
        CancellationToken ct,
        out float[] left,
        out float[] right,
        out int sampleRate) {
        left = null;
        right = null;
        sampleRate = 48000;
        MediaExtractor extractor = null;
        MediaCodec codec = null;
        try {
            extractor = new MediaExtractor();
            extractor.SetDataSource(path);
            int audioIdx = -1;
            MediaFormat format = null;
            for (int i = 0; i < extractor.TrackCount; i++) {
                MediaFormat f = extractor.GetTrackFormat(i);
                string mime = f.GetString(MediaFormat.KeyMime) ?? "";
                if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) {
                    audioIdx = i;
                    format = f;
                    break;
                }
            }
            if (audioIdx < 0 || format == null) return false;

            extractor.SelectTrack(audioIdx);
            if (format.ContainsKey(MediaFormat.KeySampleRate)) {
                sampleRate = Math.Max(8000, format.GetInteger(MediaFormat.KeySampleRate));
            }
            int outChannels = format.ContainsKey(MediaFormat.KeyChannelCount) ? Math.Max(1, format.GetInteger(MediaFormat.KeyChannelCount)) : 2;
            string trackMime = format.GetString(MediaFormat.KeyMime);
            if (string.IsNullOrWhiteSpace(trackMime) ||
                string.Equals(trackMime, "audio/unknown", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }

            bool codecStarted = false;
            bool codecFaulted = false;
            try {
                codec = MediaCodec.CreateDecoderByType(trackMime);
                codec.Configure(format, null, null, MediaCodecConfigFlags.None);
                codec.Start();
                codecStarted = true;

                const int blockFrames = 65536;
                List<(float[] L, float[] R, int Count)> blocks = [];
                float[] curL = new float[blockFrames];
                float[] curR = new float[blockFrames];
                int curCount = 0;
                int totalFrames = 0;
                using MediaCodec.BufferInfo info = new();
                byte[] chunk = Array.Empty<byte>();
                bool inputDone = false;
                int pcmEncoding = (int)Android.Media.Encoding.Pcm16bit;
                int drainRetries = 0;
                BuildBs775DownmixWeights(outChannels, out float[] wL, out float[] wR);

                while (totalFrames < MaxDecodedTwinFrames) {
                    ct.ThrowIfCancellationRequested();
                    if (!inputDone) {
                        int inIdx = codec.DequeueInputBuffer(10000);
                        if (inIdx >= 0) {
                            Java.Nio.ByteBuffer inBuf = codec.GetInputBuffer(inIdx);
                            if (inBuf == null) {
                                codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                                inputDone = true;
                            } else {
                                int read = extractor.ReadSampleData(inBuf, 0);
                                if (read < 0) {
                                    codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                                    inputDone = true;
                                } else {
                                    codec.QueueInputBuffer(inIdx, 0, read, extractor.SampleTime, MediaCodecBufferFlags.None);
                                    extractor.Advance();
                                }
                            }
                        }
                    }

                    int outIdx = codec.DequeueOutputBuffer(info, 10000);
                    if (outIdx == (int)MediaCodecInfoState.OutputFormatChanged) {
                        drainRetries = 0;
                        MediaFormat outFmt = codec.OutputFormat;
                        if (outFmt.ContainsKey(MediaFormat.KeySampleRate)) sampleRate = Math.Max(8000, outFmt.GetInteger(MediaFormat.KeySampleRate));
                        if (outFmt.ContainsKey(MediaFormat.KeyChannelCount)) {
                            int nextChannels = Math.Max(1, outFmt.GetInteger(MediaFormat.KeyChannelCount));
                            if (nextChannels != outChannels) {
                                outChannels = nextChannels;
                                BuildBs775DownmixWeights(outChannels, out wL, out wR);
                            }
                        }
                        if (outFmt.ContainsKey(MediaFormat.KeyPcmEncoding)) pcmEncoding = outFmt.GetInteger(MediaFormat.KeyPcmEncoding);
                    } else if (outIdx >= 0) {
                        drainRetries = 0;
                        if (info.Size > 0) {
                            Java.Nio.ByteBuffer outBuf = codec.GetOutputBuffer(outIdx);
                            if (outBuf != null) {
                                outBuf.Position(info.Offset);
                                if (chunk.Length < info.Size) {
                                    chunk = new byte[info.Size];
                                }
                                outBuf.Get(chunk, 0, info.Size);

                                ResolveMediaCodecPcmFormat(pcmEncoding, out int bits, out bool isFloat);
                                int bytesPerSample = bits / 8;
                                int frameBytes = bytesPerSample * outChannels;
                                int frames = frameBytes > 0 ? info.Size / frameBytes : 0;
                                if (frames > 0) {
                                    int take = Math.Min(frames, MaxDecodedTwinFrames - totalFrames);
                                    for (int s = 0; s < take; s++) {
                                        int baseOff = s * frameBytes;
                                        DownmixBs775PcmStereo(chunk, baseOff, outChannels, bytesPerSample, bits, isFloat, wL, wR, out float l, out float r);
                                        curL[curCount] = l;
                                        curR[curCount] = r;
                                        curCount++;
                                        totalFrames++;
                                        if (curCount == blockFrames) {
                                            blocks.Add((curL, curR, curCount));
                                            curL = new float[blockFrames];
                                            curR = new float[blockFrames];
                                            curCount = 0;
                                        }
                                    }
                                }
                            }
                        }
                        codec.ReleaseOutputBuffer(outIdx, false);
                        if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) {
                            break;
                        }
                    } else if (inputDone && outIdx == (int)MediaCodecInfoState.TryAgainLater) {
                        if (++drainRetries >= 40) {
                            break;
                        }
                    }
                }

                if (curCount > 0) {
                    blocks.Add((curL, curR, curCount));
                }
                if (totalFrames < SubSampleSyncEngine.GccFftSize) {
                    return false;
                }
                left = new float[totalFrames];
                right = new float[totalFrames];
                int dst = 0;
                for (int b = 0; b < blocks.Count; b++) {
                    var (bL, bR, cnt) = blocks[b];
                    Array.Copy(bL, 0, left, dst, cnt);
                    Array.Copy(bR, 0, right, dst, cnt);
                    dst += cnt;
                    blocks[b] = default;
                }
                return true;
            } catch (OperationCanceledException) {
                throw;
            } catch {
                codecFaulted = true;
                return false;
            } finally {
                if (codec != null) {
                    if (codecStarted && !codecFaulted) {
                        try { codec.Stop(); } catch { }
                    }
                    try { codec.Release(); } catch { }
                    try { codec.Dispose(); } catch { }
                    codec = null;
                }
            }
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return false;
        } finally {
            try { codec?.Release(); } catch { }
            try { codec?.Dispose(); } catch { }
            try { extractor?.Release(); } catch { }
            try { extractor?.Dispose(); } catch { }
        }
    }

    static float[] DecodeMonoProbe(
        Context ctx,
        string mediaPath,
        int targetSampleRate,
        double seconds,
        string ffmpegPath,
        CancellationToken ct) {
        Android.Net.Uri mediaUri = TryParseUri(mediaPath);
        string localMediaPath = CanOpenFileForRead(mediaPath) ? mediaPath : null;
        if (localMediaPath == null && mediaUri == null) {
            return null;
        }

        // W47: Prefer Cavern's own non-disruptive read-only AudioReader FIRST for local files supported by Cavern
        // (E-AC-3 JOC, AC-3, MP4, MKV, WAV, DAMF, LAF). Guarantees 0.000-sample MDCT/elst priming parity and zero
        // Dolby DRC mismatch against live CavernizeTrack playback!
        if (!string.IsNullOrEmpty(localMediaPath)) {
            float[] cavernMono = TryDecodeCavernNativeMonoProbe(localMediaPath, targetSampleRate, seconds, ct);
            if (cavernMono != null && cavernMono.Length >= SubSampleSyncEngine.GccFftSize) {
                return cavernMono;
            }
        }

        // Fast, non-disruptive FFmpeg mono probe (supports E-AC-3 JOC, AC-3, DTS, Opus, MKV, MP4 without touching live track)
        string ffInputPath = !string.IsNullOrEmpty(ffmpegPath) && IOFile.Exists(ffmpegPath)
            ? (localMediaPath ?? ResolveReadableMediaPath(ctx, mediaUri, mediaPath))
            : null;
        if (!string.IsNullOrEmpty(ffInputPath)) {
            bool tryDrcZero = IsPotentiallyDolbyDrcContainer(ffInputPath);
            (bool useDrcZero, bool useBs775Pan)[] attempts = tryDrcZero
                ? [(true, true), (false, true), (false, false)]
                : [(false, true), (false, false)];
            for (int attempt = 0; attempt < attempts.Length; attempt++) {
                (bool useDrcZero, bool useBs775Pan) = attempts[attempt];
                try {
                    ct.ThrowIfCancellationRequested();
                    string durStr = seconds.ToString("0.0", CultureInfo.InvariantCulture);
                    ProcessStartInfo psi = new() {
                        FileName = ffmpegPath,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("-nostdin");
                    psi.ArgumentList.Add("-v");
                    psi.ArgumentList.Add("error");
                    if (useDrcZero) {
                        psi.ArgumentList.Add("-drc_scale");
                        psi.ArgumentList.Add("0");
                    }
                    psi.ArgumentList.Add("-t");
                    psi.ArgumentList.Add(durStr);
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(ffInputPath);
                    psi.ArgumentList.Add("-vn");
                    if (useBs775Pan) {
                        psi.ArgumentList.Add("-af");
                        psi.ArgumentList.Add(FfmpegBs775MonoPanFilter);
                    }
                    psi.ArgumentList.Add("-ac");
                    psi.ArgumentList.Add("1");
                    psi.ArgumentList.Add("-ar");
                    psi.ArgumentList.Add(targetSampleRate.ToString(CultureInfo.InvariantCulture));
                    psi.ArgumentList.Add("-f");
                    psi.ArgumentList.Add("f32le");
                    psi.ArgumentList.Add("-");
                    FFmpegInstallerService.ConfigureProcessStartInfo(psi, ffmpegPath);

                    using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi);
                    if (proc != null) {
                        using CancellationTokenRegistration ctr = ct.Register(() => {
                            try {
                                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                            } catch { }
                        });

                        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
                        int expectedSamples = Math.Max(SubSampleSyncEngine.GccFftSize, (int)Math.Ceiling(seconds * targetSampleRate) + 1024);
                        List<float> monoList = new(expectedSamples);
                        byte[] buf = new byte[32768];
                        int carry = 0;
                        try {
                            int read;
                            while ((read = proc.StandardOutput.BaseStream.Read(buf, carry, buf.Length - carry)) > 0) {
                                ct.ThrowIfCancellationRequested();
                                int totalBytes = carry + read;
                                int ready = totalBytes / 4;
                                for (int i = 0; i < ready; i++) {
                                    monoList.Add(SanitizeFloat(BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(i * 4, 4))));
                                }
                                int consumed = ready * 4;
                                carry = totalBytes - consumed;
                                if (carry > 0) {
                                    Buffer.BlockCopy(buf, consumed, buf, 0, carry);
                                }
                            }
                            ct.ThrowIfCancellationRequested();
                        } catch (OperationCanceledException) {
                            try { proc.Kill(entireProcessTree: true); } catch { }
                            throw;
                        } catch when (ct.IsCancellationRequested) {
                            try { proc.Kill(entireProcessTree: true); } catch { }
                            ct.ThrowIfCancellationRequested();
                        } finally {
                            try { proc.WaitForExit(1500); } catch { }
                            try { stderrTask.Wait(400); } catch { }
                        }
                        if (monoList.Count >= SubSampleSyncEngine.GccFftSize) {
                            return monoList.ToArray();
                        }
                    }
                } catch (OperationCanceledException) {
                    throw;
                } catch {
                    // Retry without -drc_scale 0 / -af pan or fall through to Android MediaCodec probe
                }
            }
        }

        // Fallback: Android native MediaExtractor + MediaCodec probe (works for MP4/M4A/EAC3/AAC/Opus when FFmpeg isn't installed)
        MediaExtractor extractor = null;
        MediaCodec codec = null;
        try {
            extractor = new MediaExtractor();
            if (localMediaPath != null) {
                extractor.SetDataSource(localMediaPath);
            } else if (mediaUri != null && ctx != null) {
                extractor.SetDataSource(ctx, mediaUri, null);
            } else {
                return null;
            }
            int audioIdx = -1;
            MediaFormat format = null;
            for (int i = 0; i < extractor.TrackCount; i++) {
                MediaFormat f = extractor.GetTrackFormat(i);
                string mime = f.GetString(MediaFormat.KeyMime) ?? "";
                if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) {
                    audioIdx = i;
                    format = f;
                    break;
                }
            }
            if (audioIdx < 0 || format == null) return null;

            extractor.SelectTrack(audioIdx);
            int srcSr = format.ContainsKey(MediaFormat.KeySampleRate) ? Math.Max(8000, format.GetInteger(MediaFormat.KeySampleRate)) : targetSampleRate;
            int outChannels = format.ContainsKey(MediaFormat.KeyChannelCount) ? Math.Max(1, format.GetInteger(MediaFormat.KeyChannelCount)) : 2;
            string trackMime = format.GetString(MediaFormat.KeyMime);
            if (string.IsNullOrWhiteSpace(trackMime) ||
                string.Equals(trackMime, "audio/unknown", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }

            bool codecStarted = false;
            bool codecFaulted = false;
            try {
                codec = MediaCodec.CreateDecoderByType(trackMime);
                codec.Configure(format, null, null, MediaCodecConfigFlags.None);
                codec.Start();
                codecStarted = true;

                int wantSamples = Math.Max(SubSampleSyncEngine.GccFftSize, (int)Math.Ceiling(srcSr * seconds));
                float[] mono = new float[wantSamples];
                int monoCount = 0;
                using MediaCodec.BufferInfo info = new();
                byte[] chunk = Array.Empty<byte>();
                bool inputDone = false;
                int pcmEncoding = (int)Android.Media.Encoding.Pcm16bit;
                int guard = 0;
                int drainRetries = 0;
                BuildBs775DownmixWeights(outChannels, out float[] wL, out float[] wR);

                while (monoCount < wantSamples && guard++ < 4000) {
                    ct.ThrowIfCancellationRequested();
                    if (!inputDone) {
                        int inIdx = codec.DequeueInputBuffer(8000);
                        if (inIdx >= 0) {
                            Java.Nio.ByteBuffer inBuf = codec.GetInputBuffer(inIdx);
                            if (inBuf == null) {
                                codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                                inputDone = true;
                            } else {
                                int read = extractor.ReadSampleData(inBuf, 0);
                                if (read < 0) {
                                    codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                                    inputDone = true;
                                } else {
                                    codec.QueueInputBuffer(inIdx, 0, read, extractor.SampleTime, MediaCodecBufferFlags.None);
                                    extractor.Advance();
                                }
                            }
                        }
                    }

                    int outIdx = codec.DequeueOutputBuffer(info, 8000);
                    if (outIdx == (int)MediaCodecInfoState.OutputFormatChanged) {
                        drainRetries = 0;
                        MediaFormat outFmt = codec.OutputFormat;
                        if (outFmt.ContainsKey(MediaFormat.KeySampleRate)) {
                            int nextSr = Math.Max(8000, outFmt.GetInteger(MediaFormat.KeySampleRate));
                            if (nextSr != srcSr) {
                                srcSr = nextSr;
                                int updatedWant = Math.Max(SubSampleSyncEngine.GccFftSize, (int)Math.Ceiling(srcSr * seconds));
                                if (updatedWant > mono.Length) {
                                    Array.Resize(ref mono, updatedWant);
                                    wantSamples = updatedWant;
                                } else {
                                    wantSamples = Math.Max(monoCount, updatedWant);
                                }
                            }
                        }
                        if (outFmt.ContainsKey(MediaFormat.KeyChannelCount)) {
                            int nextChannels = Math.Max(1, outFmt.GetInteger(MediaFormat.KeyChannelCount));
                            if (nextChannels != outChannels) {
                                outChannels = nextChannels;
                                BuildBs775DownmixWeights(outChannels, out wL, out wR);
                            }
                        }
                        if (outFmt.ContainsKey(MediaFormat.KeyPcmEncoding)) pcmEncoding = outFmt.GetInteger(MediaFormat.KeyPcmEncoding);
                    } else if (outIdx >= 0) {
                        drainRetries = 0;
                        if (info.Size > 0) {
                            Java.Nio.ByteBuffer outBuf = codec.GetOutputBuffer(outIdx);
                            if (outBuf != null) {
                                outBuf.Position(info.Offset);
                                if (chunk.Length < info.Size) {
                                    chunk = new byte[info.Size];
                                }
                                outBuf.Get(chunk, 0, info.Size);

                                ResolveMediaCodecPcmFormat(pcmEncoding, out int bits, out bool isFloat);
                                int bytesPerSample = bits / 8;
                                int frameBytes = bytesPerSample * outChannels;
                                int frames = frameBytes > 0 ? info.Size / frameBytes : 0;
                                if (frames > 0) {
                                    int take = Math.Min(frames, wantSamples - monoCount);
                                    for (int f = 0; f < take; f++) {
                                        int baseOff = f * frameBytes;
                                        DownmixBs775PcmStereo(chunk, baseOff, outChannels, bytesPerSample, bits, isFloat, wL, wR, out float l, out float r);
                                        mono[monoCount++] = 0.5f * (l + r);
                                    }
                                }
                            }
                        }
                        codec.ReleaseOutputBuffer(outIdx, false);
                        if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) break;
                    } else if (inputDone && outIdx == (int)MediaCodecInfoState.TryAgainLater) {
                        if (++drainRetries >= 40) break;
                    }
                }

                if (monoCount < SubSampleSyncEngine.GccFftSize) {
                    return null;
                }
                if (monoCount < mono.Length) {
                    Array.Resize(ref mono, monoCount);
                }
                return srcSr != targetSampleRate
                    ? new KaiserSincResampler(srcSr, targetSampleRate).ResampleMono(mono)
                    : mono;
            } catch (OperationCanceledException) {
                throw;
            } catch {
                codecFaulted = true;
                return null;
            } finally {
                if (codec != null) {
                    if (codecStarted && !codecFaulted) {
                        try { codec.Stop(); } catch { }
                    }
                    try { codec.Release(); } catch { }
                    try { codec.Dispose(); } catch { }
                    codec = null;
                }
            }
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return null;
        } finally {
            try { codec?.Release(); } catch { }
            try { codec?.Dispose(); } catch { }
            try { extractor?.Release(); } catch { }
            try { extractor?.Dispose(); } catch { }
        }
    }

    static void ResolveMediaCodecPcmFormat(int pcmEncoding, out int bits, out bool isFloat) {
        if (pcmEncoding == (int)Android.Media.Encoding.PcmFloat) {
            bits = 32;
            isFloat = true;
            return;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) {
            if (pcmEncoding == (int)Android.Media.Encoding.Pcm24bitPacked) {
                bits = 24;
                isFloat = false;
                return;
            }
            if (pcmEncoding == (int)Android.Media.Encoding.Pcm32bit) {
                bits = 32;
                isFloat = false;
                return;
            }
        }
        bits = 16;
        isFloat = false;
    }

    static string NormalizeBaseName(string raw) {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        StringBuilder sb = new(raw.Length);
        string cleaned = NormalizeStripTokenRegex().Replace(raw, " ");
        for (int i = 0; i < cleaned.Length; i++) {
            char c = cleaned[i];
            if (char.IsLetterOrDigit(c)) {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    static string ResolveSafeFfmpegPath(Context ctx, string ffmpegPath) {
        string resolved = FFmpegInstallerService.ResolveExistingFFmpegPath(ctx, null);
        if (!string.IsNullOrEmpty(resolved) && IOFile.Exists(resolved)) {
            return resolved;
        }
        if (!string.IsNullOrEmpty(ffmpegPath) && !IsWritableAppDataPath(ctx, ffmpegPath) && IOFile.Exists(ffmpegPath)) {
            return ffmpegPath;
        }
        return "";
    }

    static bool IsWritableAppDataPath(Context ctx, string path) {
        if (string.IsNullOrEmpty(path)) return false;
        try {
            string full = IOPath.GetFullPath(path);
            string files = ctx?.FilesDir?.AbsolutePath;
            string cache = ctx?.CacheDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(files) && full.StartsWith(IOPath.GetFullPath(files), StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
            if (!string.IsNullOrEmpty(cache) && full.StartsWith(IOPath.GetFullPath(cache), StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
            return full.Replace('\\', '/').Contains("/files/bin/", StringComparison.OrdinalIgnoreCase);
        } catch {
            return false;
        }
    }

    static bool IsUriString(string value) =>
        !string.IsNullOrEmpty(value) &&
        (value.StartsWith("content://", StringComparison.OrdinalIgnoreCase) ||
         value.StartsWith("file://", StringComparison.OrdinalIgnoreCase));

    static Android.Net.Uri TryParseUri(string pathOrUri) {
        if (IsUriString(pathOrUri)) {
            try {
                return Android.Net.Uri.Parse(pathOrUri);
            } catch {
                return null;
            }
        }
        return null;
    }

    static bool CanOpenFileForRead(string path) {
        if (string.IsNullOrEmpty(path) || IsUriString(path)) return false;
        try {
            if (!IOFile.Exists(path)) return false;
            using FileStream fs = IOFile.OpenRead(path);
            return fs.CanRead;
        } catch {
            return false;
        }
    }

    static string ResolveReadableMediaPath(Context ctx, Android.Net.Uri uri, string path) {
        if (CanOpenFileForRead(path)) {
            return path;
        }
        if (uri != null && ctx != null) {
            try {
                string resolved = AndroidFileHelper.ResolveReadablePath(ctx, uri);
                if (CanOpenFileForRead(resolved)) {
                    return resolved;
                }
            } catch {
                // Unreadable scoped storage URI
            }
        }
        return "";
    }

    static string ResolveReadableTrackPath(Context ctx, LibraryTrackItem item) {
        if (item == null) return "";
        if (CanOpenFileForRead(item.FilePath)) {
            return item.FilePath;
        }
        Android.Net.Uri uri = item.ContentUri ?? TryParseUri(item.FilePath);
        return ResolveReadableMediaPath(ctx, uri, item.FilePath);
    }

    static string GetPathOrUriExtension(Context ctx, string pathOrUri) {
        if (string.IsNullOrEmpty(pathOrUri)) return "";
        if (!IsUriString(pathOrUri)) {
            return IOPath.GetExtension(pathOrUri).ToLowerInvariant();
        }
        Android.Net.Uri uri = TryParseUri(pathOrUri);
        if (uri != null && ctx != null) {
            string disp = AndroidFileHelper.GetDisplayName(ctx, uri);
            if (!string.IsNullOrEmpty(disp)) {
                return IOPath.GetExtension(disp).ToLowerInvariant();
            }
        }
        return "";
    }

    static string GetTrackFileName(Context ctx, LibraryTrackItem item, string fallbackPath) {
        if (item != null && !string.IsNullOrEmpty(item.FilePath) && !IsUriString(item.FilePath)) {
            return IOPath.GetFileName(item.FilePath);
        }
        Android.Net.Uri uri = item?.ContentUri ?? TryParseUri(fallbackPath);
        if (uri != null && ctx != null) {
            string disp = AndroidFileHelper.GetDisplayName(ctx, uri);
            if (!string.IsNullOrEmpty(disp)) return disp;
        }
        return !string.IsNullOrEmpty(item?.Title) ? item.Title : IOPath.GetFileName(fallbackPath ?? "");
    }

    /// <summary>
    /// Decodes a read-only non-disruptive mono timeline probe directly through Cavern's own <see cref="AudioReader"/>
    /// so E-AC-3 JOC, AC-3, MP4, MKV, WAV, DAMF, and LAF alignment matches live <see cref="CavernizeTrack"/> playback
    /// with 0.000-sample priming offset and zero Dolby DRC.
    /// </summary>
    static float[] TryDecodeCavernNativeMonoProbe(string localMediaPath, int targetSampleRate, double seconds, CancellationToken ct) {
        if (string.IsNullOrEmpty(localMediaPath) || !IOFile.Exists(localMediaPath)) {
            return null;
        }
        try {
            ct.ThrowIfCancellationRequested();
            using AudioReader reader = AudioReader.Open(localMediaPath);
            if (reader == null) {
                return null;
            }
            reader.ReadHeader();
            int channels = reader.ChannelCount;
            int srcSr = reader.SampleRate;
            if (channels <= 0 || srcSr < 8000) {
                return null;
            }

            long trackLen = reader.Length > 0 ? reader.Length : (long)Math.Ceiling(seconds * srcSr);
            int wantSrcFrames = (int)Math.Min(trackLen, (long)Math.Ceiling(seconds * srcSr) + 512L);
            if (wantSrcFrames < SubSampleSyncEngine.GccFftSize) {
                return null;
            }

            const int blockFrames = 4096;
            float[] interleaved = new float[blockFrames * channels];
            float[] mono = new float[wantSrcFrames];
            BuildBs775DownmixWeights(channels, out float[] wL, out float[] wR);

            int written = 0;
            while (written < wantSrcFrames) {
                ct.ThrowIfCancellationRequested();
                int take = Math.Min(blockFrames, wantSrcFrames - written);
                long sampleSpan = (long)take * channels;
                Array.Clear(interleaved, 0, (int)sampleSpan);
                reader.ReadBlock(interleaved, 0, sampleSpan);

                for (int f = 0; f < take; f++) {
                    int baseOff = f * channels;
                    mono[written + f] = DownmixBs775InterleavedMono(interleaved, baseOff, channels, wL, wR);
                }
                written += take;
            }

            // Guard against silent/unsupported readers returning all zeros
            double energy = 0.0;
            for (int i = 0; i < written; i++) {
                energy += mono[i] * mono[i];
            }
            if (energy < 1e-8) {
                return null;
            }

            if (srcSr != targetSampleRate) {
                KaiserSincResampler resampler = new(srcSr, targetSampleRate);
                return resampler.ResampleMono(mono);
            }
            return mono;
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return null;
        }
    }

    /// <summary>
    /// Measures and removes any FFmpeg-vs-Cavern <see cref="AudioReader"/> MDCT/edit-list priming offset on
    /// FFmpeg-decoded stereo PCM (Pure Dolby Atmos / E-AC-3 / MP4 / MKV) in place before neural vocal separation,
    /// ensuring 0.0-sample phase lock with live Cavern playback. Returns the applied shift in samples (0 if skipped).
    /// </summary>
    public static double AlignDecodedStereoToCavernTimeline(
        string mediaPath,
        float[] left,
        float[] right,
        int sampleRate,
        CancellationToken ct) {
        if (string.IsNullOrEmpty(mediaPath) || left == null || right == null || sampleRate < 8000) {
            return 0.0;
        }
        int totalLen = Math.Min(left.Length, right.Length);
        if (totalLen < SubSampleSyncEngine.GccFftSize * 2) {
            return 0.0;
        }
        string localPath = CanOpenFileForRead(mediaPath) ? mediaPath : null;
        if (string.IsNullOrEmpty(localPath)) {
            return 0.0;
        }

        try {
            double probeSec = Math.Min(8.0, totalLen / (double)sampleRate);
            float[] cavernProbe = TryDecodeCavernNativeMonoProbe(localPath, sampleRate, probeSec, ct);
            if (cavernProbe == null || cavernProbe.Length < SubSampleSyncEngine.GccFftSize) {
                return 0.0;
            }

            int cmpLen = Math.Min(cavernProbe.Length, totalLen);
            float[] decodedMono = new float[cmpLen];
            for (int i = 0; i < cmpLen; i++) {
                decodedMono[i] = 0.5f * (left[i] + right[i]);
            }

            SubSampleSyncResult sync = SubSampleSyncEngine.Align(
                cavernProbe,
                decodedMono,
                sampleRate,
                maxMacroSearchSeconds: 1.5f);

            double offset = sync.BaseOffsetSamples;
            if (!sync.IsSynced || sync.Confidence < 0.45f ||
                Math.Abs(offset) < 0.75 || Math.Abs(offset) > 8192.0) {
                return 0.0;
            }

            // Shift decoded stereo buffers in place so index t matches Cavern AudioReader sample t:
            // decoded[t + offset] ~= cavern[t]
            float[] shiftedL = new float[totalLen];
            float[] shiftedR = new float[totalLen];
            for (int t = 0; t < totalLen; t++) {
                double srcPos = t + offset;
                shiftedL[t] = SampleCatmullRom(left, totalLen, srcPos);
                shiftedR[t] = SampleCatmullRom(right, totalLen, srcPos);
            }
            Array.Copy(shiftedL, left, totalLen);
            Array.Copy(shiftedR, right, totalLen);
            return offset;
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return 0.0;
        }
    }

    static float SampleCatmullRom(float[] src, int len, double pos) {
        if (pos < 0.0 || pos >= len - 1) {
            int nearest = (int)Math.Round(pos);
            return (nearest >= 0 && nearest < len) ? src[nearest] : 0f;
        }
        int idx = (int)Math.Floor(pos);
        float t = (float)(pos - idx);
        float p0 = src[idx > 0 ? idx - 1 : 0];
        float p1 = src[idx];
        float p2 = src[idx + 1 < len ? idx + 1 : len - 1];
        float p3 = src[idx + 2 < len ? idx + 2 : len - 1];
        float t2 = t * t;
        float t3 = t2 * t;
        return 0.5f * (
            (2f * p1) +
            (-p0 + p2) * t +
            (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
            (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }
}
