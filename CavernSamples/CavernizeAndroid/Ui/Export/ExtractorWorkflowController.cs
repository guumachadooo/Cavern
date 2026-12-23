using Android.Content;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Orchestrates off-UI stem, spatial, raw bitstream, neural, and LGSR hybrid master extraction workflows
/// triggered by <see cref="ExtractorTabController"/>.
/// </summary>
public sealed class ExtractorWorkflowController {
    readonly MainUiContext ui;
    bool pendingAutoResumeExtractAfterTrueHD;
    CavernizeTrack pendingTrueHDExtractTrack;

    /// <summary>Initializes a new <see cref="ExtractorWorkflowController"/> bound to <paramref name="ui"/>.</summary>
    public ExtractorWorkflowController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ExtractorTabController Tab => ui.Controllers.GetOrCreate(() => new ExtractorTabController(ui));
    AndroidStrings S => ui.S;

    /// <summary>Auto-resumes a deferred extraction once TrueHD pre-decode completes for the matching track.</summary>
    public void TryResumePendingTrueHDExtraction() {
        MainActivity host = ui.Host;
        if (!ui.ShellState.isPreparingTrueHD && pendingAutoResumeExtractAfterTrueHD) {
            CavernizeTrack expected = pendingTrueHDExtractTrack;
            pendingAutoResumeExtractAfterTrueHD = false;
            pendingTrueHDExtractTrack = null;
            if (ui.ShellState.decodedTrueHDTrack != null && ui.ShellState.selectedTrack == expected && !ui.ShellState.isOperationRunning) {
                ui.UiHandler?.Post(StartExtraction);
            }
        }
    }

    /// <summary>Validates inputs, resolves neural/LGSR plans, and runs stem extraction on a background thread.</summary>
    public void StartExtraction() {
        MainActivity host = ui.Host;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            ui.Shell.Helpers.ShowError(S["OpRunning"]);
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(S["NoTrack"]);
            return;
        }
        int mode = Tab.SelectedExtractMode;
        if (active.Codec == Codec.TrueHD && mode != 3) {
            pendingTrueHDExtractTrack = ui.ShellState.selectedTrack;
            pendingAutoResumeExtractAfterTrueHD = true;
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }

        ui.Sound.Transport.StopPlayback();
        BitDepth bits = Tab.SelectedExtractBitDepth switch {
            0 => BitDepth.Int16,
            2 => BitDepth.Float32,
            _ => BitDepth.Int24
        };
        bool exportJson = Tab.ExtractJsonCheck != null && Tab.ExtractJsonCheck.Checked;
        bool exportResidual = Tab.ExtractResidualCheck != null && Tab.ExtractResidualCheck.Checked;
        List<int> selectedIndices = Tab.ExtractCheckboxes.Where(x => x.box.Checked).Select(x => x.index).ToList();

        if (mode <= 2 && selectedIndices.Count == 0) {
            ui.Shell.Helpers.ShowError(S["ExtractSelectAtLeastOne"]);
            return;
        }

        AppSettingsStore store = ui.Store;
        NeuralAudioConfig neuralCfg = store.BuildNeuralAudioConfig();
        LgsrConfig lgsrCfg = store.BuildLgsrConfig();
        bool neuralKaraokeAtmos = mode == 4 && neuralCfg.SpatialKaraokeEnabled && ui.TrackSourceItems.Count > 2;
        NeuralPipelineGoal neuralGoal = mode == 5
            ? NeuralPipelineGoal.LosslessResidualRestore
            : (neuralKaraokeAtmos
                ? NeuralPipelineGoal.SpatialKaraoke
                : NeuralPipelineGoal.StemSeparation);
        string neuralModelId = mode == 5
            ? neuralCfg.ActiveRestorerModelId
            : (neuralKaraokeAtmos ? neuralCfg.ActiveKaraokeModelId : neuralCfg.ActiveStemModelId);
        UniversalLosslessTwinProvider twinProvider =
            ui.ShellState.activeLosslessTwin ?? ui.PlayerEngine?.SceneHub?.ActiveLosslessReference as UniversalLosslessTwinProvider;
        if (mode == 6 && (twinProvider == null || !twinProvider.HasSyncedLosslessTwin)) {
            ui.Shell.Helpers.ShowError(S["LgsrMasterNeedsTwin"]);
            return;
        }

        string baseName = Path.GetFileNameWithoutExtension(host.LoadedFile?.Path ?? "track");
        string folderTag = $"{baseName}_{DateTime.Now:HHmmss}";
        string relSubfolder = Path.Combine("Stems", folderTag);
        Context appCtx = ui.AppContext;

        ui.ShellState.activeCts?.Dispose();
        ui.ShellState.activeCts = new CancellationTokenSource();
        CancellationToken token = ui.ShellState.activeCts.Token;

        ui.ShellState.isOperationRunning = true;
        ui.Export.Tab.SetRunningUiState(true);
        Tab.ExtractProgressBar.Indeterminate = false;
        Tab.ExtractProgressBar.Progress = 0;
        Tab.ExtractStatusText.Text = S["Starting"];
        Tab.ExtractedFilesContainer.RemoveAllViews();

        Task.Run(() => {
            AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS();
            try {
                OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot catalogSnap =
                    OnnxRuntimeInstallerService.BuildCatalogSnapshot(appCtx);
                NeuralExecutionPlan neuralPlan = ui.NeuralOrchestrator?.BuildPlan(neuralGoal, neuralCfg);
                string neuralModelPath = catalogSnap.ResolvePath(neuralModelId);
                if (string.IsNullOrEmpty(neuralModelPath)) {
                    neuralModelPath = OnnxRuntimeInstallerService.ResolveModelPath(appCtx, neuralModelId);
                }
                NeuralModelCatalogEntry neuralModelEntry =
                    catalogSnap.RegisteredModels
                        .FirstOrDefault(m => string.Equals(m.Id, neuralModelId, StringComparison.OrdinalIgnoreCase))
                    ?? NeuralModelCatalog.FindById(neuralModelId);
                string tier3ModelPath = catalogSnap.ResolvePath(neuralCfg.ActiveRestorerModelId);
                if (string.IsNullOrEmpty(tier3ModelPath)) {
                    tier3ModelPath = OnnxRuntimeInstallerService.ResolveModelPath(appCtx, neuralCfg.ActiveRestorerModelId);
                }
                NeuralModelCatalogEntry tier3ModelEntry =
                    catalogSnap.RegisteredModels
                        .FirstOrDefault(m => string.Equals(m.Id, neuralCfg.ActiveRestorerModelId, StringComparison.OrdinalIgnoreCase))
                    ?? NeuralModelCatalog.FindById(neuralCfg.ActiveRestorerModelId);

                if ((mode == 4 && !neuralKaraokeAtmos) || mode == 5 || mode == 6) {
                    if (!OnnxRuntimeInstallerService.IsRuntimeInstalled(appCtx)) {
                        ui.RunOnUiThreadSafe(() => {
                            Tab.ExtractStatusText.Text = "";
                            ui.Shell.Helpers.ShowError(S["NeuralRuntimeNeedInstall"]);
                        });
                        return;
                    }
                    if ((neuralPlan == null || !neuralPlan.IsRunnable) && string.IsNullOrEmpty(neuralModelPath)) {
                        ui.RunOnUiThreadSafe(() => {
                            Tab.ExtractStatusText.Text = "";
                            ui.Shell.Helpers.ShowError(S["NeuralModelNeedInstall"]);
                        });
                        return;
                    }
                }

                string outDir = AndroidFileHelper.GetWorkingOutputDir(ui.Activity, relSubfolder);
                AppLogger.Info($"Starting stem extraction: mode={mode}, count={selectedIndices.Count}, out='{outDir}'");
                store.ApplyGlobals();
                List<string> created = [];
                void ReportProg(double p, string msg) => ui.RunOnUiThreadSafe(() => {
                    Tab.ExtractProgressBar.Indeterminate = false;
                    Tab.ExtractProgressBar.Progress = Math.Clamp((int)Math.Round(p * 1000.0), 0, 1000);
                    Tab.ExtractStatusText.Text = msg;
                });

                if (mode == 0) {
                    StemExtractionResult res = StemExtractor.ExtractRawStems(
                        active, outDir, bits, selectedIndices, exportJson, ReportProg, token);
                    created.AddRange(res.CreatedFiles);
                    if (!string.IsNullOrEmpty(res.TrajectoryJsonPath)) {
                        created.Add(res.TrajectoryJsonPath);
                    }
                } else if (mode == 1 || mode == 2) {
                    bool combine = mode == 2;
                    StemExtractionResult res = StemExtractor.ExtractSpatialStems(
                        ui.Host, active, outDir, bits, selectedIndices, combine,
                        ui.PlayerEngine.ListenerPosition, ui.PlayerEngine.ListenerRotation,
                        ui.PlayerEngine.DistanceSimulation, ui.PlayerEngine.VolumeRolloff,
                        ReportProg, token);
                    created.AddRange(res.CreatedFiles);
                } else if (mode == 3) {
                    Codec rawCodec = active.SourceCodec != Codec.Unknown
                        ? active.SourceCodec
                        : active.Codec;
                    string rawExt = rawCodec switch {
                        Codec.EnhancedAC3 => ".eac3",
                        Codec.AC3 => ".ac3",
                        Codec.TrueHD => ".thd",
                        _ => ".bin"
                    };
                    string rawPath = Path.Combine(outDir, baseName + rawExt);
                    StemExtractor.ExtractRawBitstream(active, rawPath, ReportProg, token);
                    created.Add(rawPath);
                } else if (mode == 5) {
                    StemExtractionResult res = StemExtractor.ExtractNeuralStems(
                        active,
                        ui.NeuralRuntime,
                        neuralModelPath,
                        neuralModelEntry,
                        outDir,
                        bits,
                        neuralCfg,
                        exportSpatialKaraokeAtmos: false,
                        exportHybrid714: false,
                        onProgress: ReportProg,
                        token: token,
                        losslessTwin: twinProvider,
                        orchestrator: ui.NeuralOrchestrator,
                        onSeparatedTrackReady: null,
                        runStandaloneRestorer: true);
                    created.AddRange(res.CreatedFiles);
                } else if (mode == 6) {
                    StemExtractionResult res = StemExtractor.ExtractLosslessHybridSpatialMaster(
                        active,
                        twinProvider,
                        ui.NeuralRuntime,
                        neuralModelPath,
                        neuralModelEntry,
                        outDir,
                        bits,
                        neuralCfg,
                        lgsrCfg,
                        tier3ModelPath,
                        tier3ModelEntry,
                        exportResidualTrack: exportResidual,
                        onProgress: ReportProg,
                        token: token,
                        orchestrator: ui.NeuralOrchestrator,
                        onSeparatedTrackReady: separated => {
                            if (separated != null) {
                                ui.PlayerEngine?.BindSeparatedNeuralTrack(separated);
                                ui.RunOnUiThreadSafe(() => {
                                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                                    ui.Settings.NeuralCache.RefreshNeuralAudioUi();
                                });
                            }
                        });
                    created.AddRange(res.CreatedFiles);
                } else {
                    bool exportHybrid = neuralCfg.SpatialUpmixMode == NeuralSpatialUpmixMode.HybridNeuralDirAc;
                    StemExtractionResult res = StemExtractor.ExtractNeuralStems(
                        active,
                        ui.NeuralRuntime,
                        neuralModelPath,
                        neuralModelEntry,
                        outDir,
                        bits,
                        neuralCfg,
                        exportSpatialKaraokeAtmos: neuralKaraokeAtmos,
                        exportHybrid714: exportHybrid,
                        onProgress: ReportProg,
                        token: token,
                        losslessTwin: twinProvider,
                        orchestrator: ui.NeuralOrchestrator,
                        onSeparatedTrackReady: separated => {
                            if (separated != null) {
                                ui.PlayerEngine?.BindSeparatedNeuralTrack(separated);
                                ui.RunOnUiThreadSafe(() => {
                                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                                    ui.Settings.NeuralCache.RefreshNeuralAudioUi();
                                });
                            }
                        });
                    created.AddRange(res.CreatedFiles);
                }

                string publishRel = $"Stems/{folderTag}";
                foreach (string f in created) {
                    AndroidFileHelper.PublishToDownloads(ui.Activity, f, publishRel);
                }

                AppLogger.Info($"Stem extraction complete: {created.Count} files in '{outDir}'");
                ui.RunOnUiThreadSafe(() => {
                    Tab.ExtractProgressBar.Indeterminate = false;
                    Tab.ExtractProgressBar.Progress = 1000;
                    Tab.ExtractStatusText.Text = string.Format(S["ExtractDone"], created.Count, outDir);
                    Tab.PopulateExtractedFiles(created);
                });
            } catch (OperationCanceledException) {
                ui.RunOnUiThreadSafe(() => {
                    Tab.ExtractProgressBar.Indeterminate = false;
                    Tab.ExtractProgressBar.Progress = 0;
                    Tab.ExtractStatusText.Text = S["CancelledStatus"];
                    Tab.PopulateExtractedFiles(null);
                });
            } catch (Exception ex) {
                AppLogger.Error("StartExtraction", ex);
                ui.RunOnUiThreadSafe(() => {
                    Tab.ExtractProgressBar.Indeterminate = false;
                    Tab.ExtractProgressBar.Progress = 0;
                    Tab.ExtractStatusText.Text = ex.Message;
                    Tab.PopulateExtractedFiles(null);
                    ui.Shell.Helpers.ShowError(ex.Message);
                });
            } finally {
                ui.ShellState.isOperationRunning = false;
                ui.RunOnUiThreadSafe(() => ui.Export.Tab.SetRunningUiState(false));
            }
        });
    }
}
