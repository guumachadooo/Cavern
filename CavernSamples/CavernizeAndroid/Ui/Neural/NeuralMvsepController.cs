using Android.Content;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Manages MVSEP cloud separation eligibility, preset/signature resolution,
/// fail-closed lease/QA guards, FFmpeg stem decoding, and orphaned temp file cleanup.
/// </summary>
public sealed class NeuralMvsepController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="NeuralMvsepController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralMvsepController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    /// <summary>Returns whether MVSEP cloud separation is permitted by user config and active QA lease guards.</summary>
    public bool CanUseMvsepCloud(NeuralAudioConfig cfg) {
        if (ui.Store == null || cfg == null) {
            return false;
        }
        if (ui.Store.IsQaMvsepBlockActive || MvsepCloudClient.IsQaCloudBlockActive) {
            return false;
        }
        return (cfg.ExecutionBackend == NeuralExecutionBackend.MvsepCloud ||
                cfg.ExecutionBackend == NeuralExecutionBackend.AutoHybrid) &&
               !string.IsNullOrWhiteSpace(ui.Store.MvsepApiToken);
    }

    /// <summary>Resolves the MVSEP cloud algorithm preset for <paramref name="goal"/> and <paramref name="cfg"/>.</summary>
    public MvsepAlgorithmPreset ResolveMvsepPresetForGoal(NeuralPipelineGoal goal, NeuralAudioConfig cfg) {
        if (!string.IsNullOrWhiteSpace(ui.Store?.MvsepPresetId)) {
            return MvsepAlgorithmPreset.ResolveForGoal(
                goal,
                cfg?.KaraokePreserveBackingVocals ?? true,
                ui.Store.MvsepPresetId);
        }
        if (cfg != null && cfg.StudioBundlePreset == NeuralEnsembleBundlePreset.StudioFullBand6Stem) {
            return MvsepAlgorithmPreset.FindOrDefault("mvsep_bs_roformer_6stem");
        }
        return MvsepAlgorithmPreset.ResolveForGoal(
            goal,
            cfg?.KaraokePreserveBackingVocals ?? true,
            ui.Store?.MvsepPresetId);
    }

    /// <summary>Builds the canonical plan signature for an MVSEP cloud separation run.</summary>
    public static string BuildMvsepPlanSignature(
        MvsepAlgorithmPreset preset,
        NeuralAudioConfig cfg,
        NeuralPipelineGoal goal = NeuralPipelineGoal.StemSeparation) =>
        NeuralCacheConfigDiff.BuildMvsepPlanSignature(preset, cfg, goal);

    /// <summary>Deletes orphaned temporary MVSEP stem downloads using the bound host context.</summary>
    public void CleanupOrphanedMvsepTempFiles() => CleanupOrphanedMvsepTempFiles(ui.Host);

    /// <summary>Deletes orphaned temporary MVSEP stem downloads from cache and files directories.</summary>
    public static void CleanupOrphanedMvsepTempFiles(Context context) {
        if (context == null) {
            return;
        }
        string cachePath = context.CacheDir?.AbsolutePath;
        string filesPath = context.FilesDir?.AbsolutePath;
        string[] dirs = string.Equals(cachePath, filesPath, StringComparison.Ordinal)
            ? [cachePath]
            : [cachePath, filesPath];
        for (int d = 0; d < dirs.Length; d++) {
            string dir = dirs[d];
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
                continue;
            }
            try {
                foreach (string file in Directory.EnumerateFiles(dir, "mvsep_dl_*")) {
                    try { File.Delete(file); } catch { }
                }
            } catch { }
        }
    }

    /// <summary>Decodes downloaded MVSEP stem bytes to stereo float buffers via FFmpeg and cleans up the temp file.</summary>
    public (float[] Left, float[] Right, int SampleRate) DecodeTempStemBytesWithFfmpeg(
        byte[] rawBytes,
        string fileName,
        int preferredSampleRate,
        string ffmpegLoc,
        CancellationToken ct) {
        string ext = Path.GetExtension(fileName ?? "");
        if (string.IsNullOrWhiteSpace(ext)) {
            ext = ".flac";
        }
        string baseDir = ui.Host.CacheDir?.AbsolutePath ?? ui.Host.FilesDir.AbsolutePath;
        string tempPath = Path.Combine(baseDir, $"mvsep_dl_{Guid.NewGuid():N}{ext}");
        try {
            File.WriteAllBytes(tempPath, rawBytes);
            if (!LosslessTwinDiscoveryService.TryDecodeTrackToStereoFloat(
                tempPath, preferredSampleRate, ffmpegLoc, ct, out float[] l, out float[] r, out int sr)) {
                throw new InvalidOperationException($"Unable to decode MVSEP stem '{fileName}'.");
            }
            return (l, r, sr);
        } finally {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    /// <summary>
    /// Executes MVSEP cloud separation (single-stage or 2-stage cascade with cancel-safe job resume),
    /// saves results to cache when enabled, and falls back gracefully under <see cref="NeuralExecutionBackend.AutoHybrid"/>.
    /// </summary>
    public async Task<(NeuralSeparatedTrack Track, float Rtf)> SeparateWithCloudAsync(
        string activePath,
        string cloudPlainCacheKey,
        float[] mixL,
        float[] mixR,
        int decodedSr,
        string summaryTitle,
        string summaryArtist,
        string ffLoc,
        MvsepAlgorithmPreset cloudPreset,
        MvsepCloudOptions cloudOptions,
        NeuralAudioConfig cfg,
        NeuralSeparatedTrack reusableStage1,
        bool allowCache,
        bool localReady,
        Action<double, string> reportProgress,
        CancellationToken ct) {
        NeuralSeparatedTrack separated = null;
        float rtf = 0f;
        try {
            CleanupOrphanedMvsepTempFiles();
            System.Diagnostics.Stopwatch cloudSw = System.Diagnostics.Stopwatch.StartNew();
            using MvsepCloudClient mvsepClient = new();
            if (cloudPreset.IsTwoStageCascade) {
                string s1Key = $"{cloudPreset.Id}:s1";
                string s2Key = $"{cloudPreset.Id}:s2";
                string pendingS1Hash = null;
                string pendingS2Hash = null;
                if (ui.Store.TryGetPendingMvsepJobHash(cloudPlainCacheKey, s1Key, out string savedS1)) {
                    pendingS1Hash = savedS1;
                    AppLogger.Info($"MVSEP 2-Stage: Resuming Stage-1 job hash={savedS1} ({cloudPreset.Id}).");
                }
                if (ui.Store.TryGetPendingMvsepJobHash(cloudPlainCacheKey, s2Key, out string savedS2)) {
                    pendingS2Hash = savedS2;
                    AppLogger.Info($"MVSEP 2-Stage: Resuming Stage-2 vocals-only job hash={savedS2} ({cloudPreset.Id}).");
                }
                separated = await mvsepClient.SeparateTwoStageCascadeAsync(
                    sourceTrackKey: activePath,
                    mixLeft: mixL,
                    mixRight: mixR,
                    sampleRate: decodedSr,
                    stage1Preset: cloudPreset,
                    options: cloudOptions,
                    preExtractedStage1Track: reusableStage1,
                    displayTitle: summaryTitle,
                    artistName: summaryArtist,
                    externalDecoder: (rawBytes, fileName) => DecodeTempStemBytesWithFfmpeg(rawBytes, fileName, decodedSr, ffLoc, ct),
                    onProgress: reportProgress,
                    token: ct,
                    existingStage1JobHash: pendingS1Hash,
                    onStage1JobCreated: h => ui.Store.SavePendingMvsepJobHash(cloudPlainCacheKey, s1Key, h),
                    onStage1JobTerminal: _ => ui.Store.ClearPendingMvsepJobHash(cloudPlainCacheKey, s1Key),
                    existingStage2JobHash: pendingS2Hash,
                    onStage2JobCreated: h => ui.Store.SavePendingMvsepJobHash(cloudPlainCacheKey, s2Key, h),
                    onStage2JobTerminal: _ => ui.Store.ClearPendingMvsepJobHash(cloudPlainCacheKey, s2Key)).ConfigureAwait(false);
            } else {
                string pendingJobHash = null;
                if (ui.Store.TryGetPendingMvsepJobHash(cloudPlainCacheKey, cloudPreset.Id, out string savedHash)) {
                    pendingJobHash = savedHash;
                    AppLogger.Info($"MVSEP Cloud: Resuming previously submitted job hash={savedHash} (preset={cloudPreset.Id}) to preserve API credits.");
                }
                separated = await mvsepClient.SeparateTrackAsync(
                    sourceTrackKey: activePath,
                    mixLeft: mixL,
                    mixRight: mixR,
                    sampleRate: decodedSr,
                    preset: cloudPreset,
                    options: cloudOptions,
                    displayTitle: summaryTitle,
                    artistName: summaryArtist,
                    externalDecoder: (rawBytes, fileName) => DecodeTempStemBytesWithFfmpeg(rawBytes, fileName, decodedSr, ffLoc, ct),
                    onProgress: reportProgress,
                    token: ct,
                    existingJobHash: pendingJobHash,
                    onJobCreated: createdHash => {
                        ui.Store.SavePendingMvsepJobHash(cloudPlainCacheKey, cloudPreset.Id, createdHash);
                        AppLogger.Info($"MVSEP Cloud: Saved active job hash={createdHash} for cancel-safe resume.");
                    },
                    onJobTerminal: _ => ui.Store.ClearPendingMvsepJobHash(cloudPlainCacheKey, cloudPreset.Id)).ConfigureAwait(false);
            }
            cloudSw.Stop();
            double audioSec = decodedSr > 0 ? mixL.Length / (double)decodedSr : 1.0;
            rtf = audioSec > 0.01 ? (float)(cloudSw.Elapsed.TotalSeconds / audioSec) : 0f;
            if (separated != null && allowCache) {
                ui.NeuralTrackCache.CompressionMode = cfg.TrackCacheCompressionMode;
                ui.NeuralTrackCache.Save(cloudPlainCacheKey, separated, ct);
                ui.NeuralTrackCache.EvictToLimit((long)cfg.TrackCacheMaxSizeMb * 1024L * 1024L);
            }
        } catch (System.OperationCanceledException) {
            throw;
        } catch (Exception cloudEx) when (cfg.ExecutionBackend == NeuralExecutionBackend.AutoHybrid && localReady) {
            AppLogger.Warn($"T3 MVSEP Cloud AutoHybrid fallback to On-Device ONNX: {MvsepCloudClient.RedactSecrets(cloudEx.Message, cloudOptions?.ApiToken)}");
            reportProgress(0.05, ui.S["MvsepAutoFallbackStatus"]);
            separated = null;
        }
        return (separated, rtf);
    }
}
