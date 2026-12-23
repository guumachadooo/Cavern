using System.Text.Json;

using Android.Widget;

using Cavern.Format.Common;
using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Manages song Vocal Mix DNA extraction, persistent JSON caching,
/// instant reuse from loaded/cached neural stems, and UI/stage application.
/// </summary>
public sealed class NeuralVocalDnaController {
    readonly MainUiContext ui;

    sealed class CachedVocalDnaRecord {
        public float[] BandEnergyDb { get; set; }
        public float SpectralTiltDbPerOct { get; set; }
        public float SibilanceIndexDb { get; set; }
        public float TargetVocalLufs { get; set; }
        public float CrestFactorDb { get; set; }
        public float HarmonicWarmth { get; set; }
        public float ReverbRt60Sec { get; set; }
        public float ReverbPreDelayMs { get; set; }
        public float ReverbWetMix { get; set; }
        public float ReverbDampingHz { get; set; }
        public float DelayTimeMs { get; set; }
        public float DelayWetMix { get; set; }
        public float StereoWidth { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
        public bool HasMeasuredDereverb { get; set; }
        public float? MeasuredDrrDb { get; set; }
        public float ActiveSpeechRmsDbfs { get; set; }
        public int ActiveWindowCount { get; set; }
        public string SourceTrackSummary { get; set; }
    }

    /// <summary>Initializes a new <see cref="NeuralVocalDnaController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralVocalDnaController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    /// <summary>Resolves the content-hashed disk cache file path for <paramref name="track"/>'s Vocal Mix DNA.</summary>
    public string ResolveVocalDnaCacheFilePath(CavernizeTrack track) {
        string sourceKey = track?.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? track?.Path ?? "";
        if (string.IsNullOrEmpty(sourceKey) || !File.Exists(sourceKey)) {
            return null;
        }
        try {
            FileInfo fi = new(sourceKey);
            string raw = $"{sourceKey}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|dna_v2";
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
            string hex = Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
            string dir = Path.Combine(ui.Host.CacheDir?.AbsolutePath ?? ui.Host.FilesDir.AbsolutePath, "vocal_dna");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{hex}.json");
        } catch {
            return null;
        }
    }

    /// <summary>Persists an extracted song <see cref="VocalMixDnaProfile"/> to the local Vocal DNA cache.</summary>
    public void SaveCachedSongVocalDna(CavernizeTrack track, VocalMixDnaProfile dna) {
        if (track == null || dna == null || !dna.IsExtractedFromSong) {
            return;
        }
        string cachePath = ResolveVocalDnaCacheFilePath(track);
        if (string.IsNullOrEmpty(cachePath)) {
            return;
        }
        try {
            CachedVocalDnaRecord rec = new() {
                BandEnergyDb = dna.BandEnergyDb,
                SpectralTiltDbPerOct = dna.SpectralTiltDbPerOct,
                SibilanceIndexDb = dna.SibilanceIndexDb,
                TargetVocalLufs = dna.TargetVocalLufs,
                CrestFactorDb = dna.CrestFactorDb,
                HarmonicWarmth = dna.HarmonicWarmth,
                ReverbRt60Sec = dna.ReverbRt60Sec,
                ReverbPreDelayMs = dna.ReverbPreDelayMs,
                ReverbWetMix = dna.ReverbWetMix,
                ReverbDampingHz = dna.ReverbDampingHz,
                DelayTimeMs = dna.DelayTimeMs,
                DelayWetMix = dna.DelayWetMix,
                StereoWidth = dna.StereoWidth,
                PosX = dna.VocalAtmosPosition.X,
                PosY = dna.VocalAtmosPosition.Y,
                PosZ = dna.VocalAtmosPosition.Z,
                HasMeasuredDereverb = dna.HasMeasuredDereverb,
                MeasuredDrrDb = float.IsFinite(dna.MeasuredDrrDb) ? dna.MeasuredDrrDb : null,
                ActiveSpeechRmsDbfs = dna.ActiveSpeechRmsDbfs,
                ActiveWindowCount = dna.ActiveWindowCount,
                SourceTrackSummary = dna.SourceTrackSummary ?? ""
            };
            string json = JsonSerializer.Serialize(rec);
            File.WriteAllText(cachePath, json);
        } catch (Exception ex) {
            AppLogger.Warn($"W19.b SaveCachedSongVocalDna: {ex.Message}");
        }
    }

    /// <summary>Asynchronously loads cached Vocal Mix DNA for <paramref name="activeTrack"/> and applies it on the UI thread.</summary>
    public void TryLoadCachedSongVocalDnaAsync(CavernizeTrack activeTrack, int startupDelayMs = 0) {
        if (ui.ShellState.uiDestroyed || activeTrack == null || ui.PlayerEngine == null) {
            return;
        }
        int gen = ++ui.ShellState.vocalDnaLoadGeneration;
        string cachePath = ResolveVocalDnaCacheFilePath(activeTrack);
        if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath)) {
            return;
        }
        _ = Task.Run(async () => {
            try {
                if (startupDelayMs > 0) {
                    await Task.Delay(startupDelayMs).ConfigureAwait(false);
                }
                if (ui.ShellState.uiDestroyed || gen != ui.ShellState.vocalDnaLoadGeneration) {
                    return;
                }
                try {
                    Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background);
                } catch {
                    // Best-effort QoS
                }
                string json = File.ReadAllText(cachePath);
                CachedVocalDnaRecord rec = JsonSerializer.Deserialize<CachedVocalDnaRecord>(json);
                if (rec == null || rec.BandEnergyDb == null || rec.BandEnergyDb.Length != VocalMixDnaProfile.AnalysisBandHz.Length) {
                    return;
                }
                VocalMixDnaProfile dna = new() {
                    BandEnergyDb = rec.BandEnergyDb,
                    SpectralTiltDbPerOct = rec.SpectralTiltDbPerOct,
                    SibilanceIndexDb = rec.SibilanceIndexDb,
                    TargetVocalLufs = rec.TargetVocalLufs,
                    CrestFactorDb = rec.CrestFactorDb,
                    HarmonicWarmth = rec.HarmonicWarmth,
                    ReverbRt60Sec = rec.ReverbRt60Sec,
                    ReverbPreDelayMs = rec.ReverbPreDelayMs,
                    ReverbWetMix = rec.ReverbWetMix,
                    ReverbDampingHz = rec.ReverbDampingHz,
                    DelayTimeMs = rec.DelayTimeMs,
                    DelayWetMix = rec.DelayWetMix,
                    StereoWidth = rec.StereoWidth,
                    VocalAtmosPosition = new System.Numerics.Vector3(rec.PosX, rec.PosY, rec.PosZ),
                    IsExtractedFromSong = true,
                    HasMeasuredDereverb = rec.HasMeasuredDereverb,
                    MeasuredDrrDb = rec.MeasuredDrrDb ?? float.NaN,
                    ActiveSpeechRmsDbfs = rec.ActiveSpeechRmsDbfs,
                    ActiveWindowCount = rec.ActiveWindowCount,
                    SourceTrackSummary = rec.SourceTrackSummary ?? ""
                };
                ui.Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed || gen != ui.ShellState.vocalDnaLoadGeneration || ui.Media.Binding.GetActiveTrack() != activeTrack) {
                        return;
                    }
                    ApplyExtractedSongDnaOnUiThread(dna);
                });
            } catch (Exception ex) {
                AppLogger.Warn($"W19.b TryLoadCachedSongVocalDnaAsync: {ex.Message}");
            }
        });
    }

    /// <summary>Applies extracted <paramref name="dna"/> to the active VocalMixMatch stage and refreshes Sing Dock/X-Ray HUD.</summary>
    public void ApplyExtractedSongDnaOnUiThread(VocalMixDnaProfile dna) {
        if (dna == null || !dna.IsExtractedFromSong || ui.PlayerEngine?.VocalMixMatchStage == null) {
            return;
        }
        VocalMixDnaProfile current = ui.PlayerEngine.VocalMixMatchStage.ActiveDna;
        if (current.IsExtractedFromSong && current.HasMeasuredDereverb && !dna.HasMeasuredDereverb) {
            return;
        }
        ui.PlayerEngine.VocalMixMatchStage.ApplySongDna(dna);
        ui.Music.LyricsSing.RefreshLyricsSingDockUi();
        ui.Sound.XRay.RefreshSpatialXRayHud();
    }

    /// <summary>Checks preconditions for Vocal Mix DNA extraction and kicks off the neural prep pipeline.</summary>
    public void PrepareSongVocalDnaAsync() {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        if (activeTrack == null || !activeTrack.Supported || activeTrack.Codec == Codec.TrueHD) {
            ui.Shell.Explorer.ShowToast(ui.S["NeuralPrepNoTrackToast"]);
            return;
        }
        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        NeuralExecutionPlan plan = ui.NeuralOrchestrator?.BuildPlan(NeuralPipelineGoal.VocalMixDna, cfg);
        bool runtimeReady = ui.NeuralRuntime != null && ui.NeuralRuntime.IsAvailable;
        if (!runtimeReady || plan == null || !plan.IsRunnable) {
            ui.Shell.Explorer.ShowToast(ui.S["VocalDnaNeedModelsToast"]);
            return;
        }
        ui.Controllers.GetOrCreate(() => new NeuralPrepController(ui))
            .PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.VocalMixDna);
    }

    /// <summary>
    /// Fast path for <see cref="NeuralPipelineGoal.VocalMixDna"/>: reuses stems already in RAM or cached on disk
    /// to extract Song Vocal DNA in under 0.3s without re-running ONNX separation.
    /// </summary>
    public bool TryApplyFastPathVocalDna(
        CavernizeTrack activeTrack,
        string activePath,
        FileInfo keyInfo,
        int prefSr,
        string summaryTitle,
        NeuralAudioConfig cfg,
        int myGen,
        CancellationToken ct) {
        NeuralSeparatedTrack existingForDna = ui.PlayerEngine?.NeuralStage?.ActiveSeparatedTrack;
        if (existingForDna == null ||
            existingForDna.Stems == null ||
            existingForDna.Stems.Count == 0 ||
            !string.Equals(existingForDna.SourceTrackKey, activePath, StringComparison.OrdinalIgnoreCase)) {
            existingForDna = null;
            if (ui.NeuralTrackCache != null) {
                NeuralPipelineGoal[] reuseGoals = [
                    NeuralPipelineGoal.StemSeparation,
                    NeuralPipelineGoal.SpatialKaraoke
                ];
                for (int g = 0; g < reuseGoals.Length; g++) {
                    NeuralExecutionPlan rp = ui.NeuralOrchestrator.BuildPlan(reuseGoals[g], cfg);
                    if (!rp.IsRunnable) {
                        continue;
                    }
                    string rk = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        activePath, keyInfo.Length, keyInfo.LastWriteTimeUtc.Ticks, prefSr, rp.PlanSignature);
                    if (ui.NeuralTrackCache.TryLoad(rk, out NeuralSeparatedTrack reusable, ct)) {
                        existingForDna = reusable;
                        break;
                    }
                }
            }
        }

        if (existingForDna == null) {
            return false;
        }
        VocalMixDnaProfile instantDna = VocalMixMatchStageProcessor.ExtractSongVocalDna(existingForDna, summaryTitle);
        if (instantDna == null || !instantDna.IsExtractedFromSong) {
            return false;
        }

        SaveCachedSongVocalDna(activeTrack, instantDna);
        ui.Host.RunOnUiThread(() => {
            if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration) {
                return;
            }
            ui.ShellState.isNeuralPrepRunning = false;
            ui.ShellState.activeNeuralPrepGoal = null;
            ui.ShellState.neuralPrepProgress = 1.0;
            ui.ShellState.neuralPrepStatusText = "";
            if (!(ui.PlayerEngine.NeuralStage?.HasPlayableSeparatedStems ?? false)) {
                ui.PlayerEngine.BindSeparatedNeuralTrack(existingForDna);
            }
            ApplyExtractedSongDnaOnUiThread(instantDna);
            ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural, immediate: true);
            Toast.MakeText(ui.Host, string.Format(ui.S["VocalDnaReadyToast"], instantDna.TargetVocalLufs, instantDna.ReverbRt60Sec, instantDna.ActiveWindowCount), ToastLength.Short).Show();
        });
        return true;
    }
}
