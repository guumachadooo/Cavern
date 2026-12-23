using Android.Widget;

using Cavern.Format.Common;
using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Orchestrates active-track neural stem preparation, progress reporting,
/// cancellation, cache-first lookup, cloud/local fallback, and diagnostics sync.
/// </summary>
public sealed class NeuralPrepController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="NeuralPrepController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralPrepController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    NeuralTwinAndAlignmentController Twin => ui.Controllers.GetOrCreate(() => new NeuralTwinAndAlignmentController(ui));
    NeuralMvsepController Mvsep => ui.Controllers.GetOrCreate(() => new NeuralMvsepController(ui));
    NeuralVocalDnaController VocalDna => ui.Controllers.GetOrCreate(() => new NeuralVocalDnaController(ui));
    NeuralPlayAiController PlayAi => ui.Controllers.GetOrCreate(() => new NeuralPlayAiController(ui));

    /// <summary>Cancels any active neural preparation or auto-bind task and resets UI progress state.</summary>
    public void CancelNeuralTrackPrep(bool silent = false) {
        ui.ShellState.neuralPrepGeneration++;
        PlayAi.CancelPendingAutoBind();
        CancellationTokenSource prevPrepCts = Interlocked.Exchange(ref ui.ShellState.neuralPrepCts, null);
        try { prevPrepCts?.Cancel(); } catch { }
        ui.ShellState.isNeuralPrepRunning = false;
        ui.ShellState.activeNeuralPrepGoal = null;
        ui.ShellState.neuralPrepProgress = 0;
        ui.ShellState.neuralPrepStatusText = "";
        ui.Sound.Room3D.RefreshNeuralPrepUi();
        if (!silent) {
            Toast.MakeText(ui.Host, ui.S["CancelledStatus"], ToastLength.Short).Show();
        }
    }

    /// <summary>Binds separated neural stems to the requested engine stage off the UI thread.</summary>
    public static async Task BindSpatialStemsOffUiThreadAsync(
        RealtimePlayerEngine playerEngine,
        NeuralSeparatedTrack separatedTrack,
        NeuralPipelineGoal goal,
        CancellationToken ct) {
        if (playerEngine == null) {
            return;
        }
        if (goal == NeuralPipelineGoal.SpatialKaraoke) {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                playerEngine.BindKaraokeReferenceTrack(separatedTrack);
            }, ct).ConfigureAwait(false);
        } else if (goal == NeuralPipelineGoal.StemSeparation) {
            await playerEngine.BindSpatialUpmixTrackAsync(separatedTrack, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the cache-first neural stem separation and binding pipeline for the active track.</summary>
    public void PrepareActiveTrackNeuralStemsAsync(
        NeuralPipelineGoal goal,
        bool silentIfNotReady = false,
        bool forceReextract = false) {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        if (ui.ShellState.isNeuralPrepRunning) {
            CancelNeuralTrackPrep(silent: false);
            return;
        }
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        if (activeTrack == null || !activeTrack.Supported || activeTrack.Codec == Codec.TrueHD) {
            if (!silentIfNotReady) {
                Toast.MakeText(ui.Host, ui.S["NeuralPrepNoTrackToast"], ToastLength.Short).Show();
            }
            return;
        }
        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        NeuralExecutionPlan plan = ui.NeuralOrchestrator?.BuildPlan(goal, cfg);
        bool runtimeReady = ui.NeuralRuntime != null && ui.NeuralRuntime.IsAvailable;
        bool localReady = runtimeReady && plan != null && plan.IsRunnable;
        bool cloudRequested = Mvsep.CanUseMvsepCloud(cfg) && goal != NeuralPipelineGoal.VocalMixDna;
        if (!localReady && !cloudRequested) {
            if (!silentIfNotReady) {
                string msgKey = goal == NeuralPipelineGoal.VocalMixDna
                    ? "VocalDnaNeedModelsToast"
                    : "NeuralPrepNeedModelsToast";
                Toast.MakeText(ui.Host, ui.S[msgKey], ToastLength.Long).Show();
            }
            return;
        }

        string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        string decodePath = activePath;
        bool derivedFromTwin = false;
        UniversalLosslessTwinProvider activeTwin = ui.ShellState.activeLosslessTwin;
        if (cfg.UseLosslessTwinForKaraoke &&
            activeTwin != null &&
            activeTwin.HasSyncedLosslessTwin &&
            !string.IsNullOrEmpty(activeTwin.Metadata?.FilePath)) {
            decodePath = activeTwin.Metadata.FilePath;
            derivedFromTwin = true;
        }
        if (string.IsNullOrEmpty(decodePath)) {
            if (!silentIfNotReady) {
                Toast.MakeText(ui.Host, ui.S["NeuralPrepNoTrackToast"], ToastLength.Short).Show();
            }
            return;
        }

        PlayAi.CancelPendingAutoBind();
        CancellationTokenSource myPrepCts = new();
        CancellationTokenSource prevPrepCts = Interlocked.Exchange(ref ui.ShellState.neuralPrepCts, myPrepCts);
        try { prevPrepCts?.Cancel(); } catch { }
        CancellationToken ct = myPrepCts.Token;
        int myGen = ++ui.ShellState.neuralPrepGeneration;
        ui.ShellState.isNeuralPrepRunning = true;
        ui.ShellState.activeNeuralPrepGoal = goal;
        ui.ShellState.neuralPrepProgress = 0.02;
        ui.ShellState.neuralPrepStatusText = ui.S["NeuralPrepDecodingStatus"];
        ui.Sound.Room3D.RefreshNeuralPrepUi();

        string ffLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
        int prefSr = activeTrack.SampleRate >= 8000 ? activeTrack.SampleRate : 48000;
        string summaryTitle = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileNameWithoutExtension(activePath);
        string summaryArtist = (ui.ShellState.currentMediaMeta?.Artist ?? "").Trim();
        MvsepAlgorithmPreset cloudPreset = cloudRequested
            ? Mvsep.ResolveMvsepPresetForGoal(goal, cfg)
            : null;
        MvsepCloudOptions cloudOptions = cloudRequested
            ? ui.Store.BuildMvsepCloudOptions()
            : null;

        _ = Task.Run(async () => {
            try {
                ct.ThrowIfCancellationRequested();
                if (derivedFromTwin && !File.Exists(decodePath)) {
                    decodePath = activePath;
                    derivedFromTwin = false;
                }
                if (string.IsNullOrEmpty(decodePath) || !File.Exists(decodePath)) {
                    throw new FileNotFoundException("Audio track file not found for neural separation.", decodePath);
                }
                FileInfo keyInfo = new(activePath);

                // Fast path for VocalMixDna: if full separated stems for this track are already loaded in RAM or cached on disk,
                // extract Song Vocal DNA immediately (<0.3s) without re-running ONNX separation!
                if (goal == NeuralPipelineGoal.VocalMixDna &&
                    VocalDna.TryApplyFastPathVocalDna(activeTrack, activePath, keyInfo, prefSr, summaryTitle, cfg, myGen, ct)) {
                    return;
                }

                UniversalLosslessTwinProvider twinSnap = ui.ShellState.activeLosslessTwin;
                string twinCacheTag = (derivedFromTwin && twinSnap != null && twinSnap.HasSyncedLosslessTwin)
                    ? $"|twin:{Math.Round(twinSnap.SyncResult.BaseOffsetSamples, 1).ToString(System.Globalization.CultureInfo.InvariantCulture)}:{Math.Round(twinSnap.SyncResult.DriftPpm, 1).ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                    : "|native";
                string activePlanSig = cloudRequested
                    ? NeuralMvsepController.BuildMvsepPlanSignature(cloudPreset, cfg)
                    : (plan?.PlanSignature ?? "");
                string cacheKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                    activePath, keyInfo.Length, keyInfo.LastWriteTimeUtc.Ticks, prefSr, activePlanSig + twinCacheTag);
                string cloudPlainCacheKey = cloudRequested
                    ? NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        activePath, keyInfo.Length, keyInfo.LastWriteTimeUtc.Ticks, prefSr, activePlanSig)
                    : cacheKey;

                bool allowCache = ui.NeuralTrackCache != null && cfg.TrackCacheEnabled && ui.NeuralTrackCache.IsEnabled;
                // Instant Slot 7B cache-first hit before decoding PCM or uploading to MVSEP Cloud
                // (bypassed only when the user explicitly requests "Re-extract Stems" or cross-variant alignment rejects a mismatched master).
                if (allowCache && !forceReextract &&
                    (ui.NeuralTrackCache.TryLoad(cacheKey, out NeuralSeparatedTrack cachedTrack, ct) ||
                     (cloudRequested && ui.NeuralTrackCache.TryLoad(cloudPlainCacheKey, out cachedTrack, ct)) ||
                     ui.NeuralTrackCache.TryLoadBestForSourceTrack(activePath, summaryTitle, summaryArtist, goal, out cachedTrack, ct)) &&
                    (goal != NeuralPipelineGoal.SpatialKaraoke ||
                     Twin.EnsureCrossVariantAlignmentForCachedTrack(activeTrack, activePath, summaryTitle, prefSr, ffLoc, cachedTrack, ct))) {
                    VocalMixDnaProfile cachedDna = VocalMixMatchStageProcessor.ExtractSongVocalDna(cachedTrack, summaryTitle);
                    if (cachedDna != null && cachedDna.IsExtractedFromSong) {
                        VocalDna.SaveCachedSongVocalDna(activeTrack, cachedDna);
                    }
                    if (goal == NeuralPipelineGoal.StemSeparation || goal == NeuralPipelineGoal.SpatialKaraoke) {
                        await BindSpatialStemsOffUiThreadAsync(ui.PlayerEngine, cachedTrack, goal, ct).ConfigureAwait(false);
                    }
                    ui.Host.RunOnUiThread(() => {
                        if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration) {
                            return;
                        }
                        ui.ShellState.isNeuralPrepRunning = false;
                        ui.ShellState.activeNeuralPrepGoal = null;
                        ui.ShellState.neuralPrepProgress = 1.0;
                        ui.ShellState.neuralPrepStatusText = "";
                        Twin.SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                        VocalDna.ApplyExtractedSongDnaOnUiThread(cachedDna);
                        ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                        ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Upmix, immediate: true);
                        string msg = (goal == NeuralPipelineGoal.VocalMixDna && cachedDna != null && cachedDna.IsExtractedFromSong)
                            ? string.Format(ui.S["VocalDnaReadyToast"], cachedDna.TargetVocalLufs, cachedDna.ReverbRt60Sec, cachedDna.ActiveWindowCount)
                            : string.Format(ui.S["NeuralPrepCacheHitToast"], cachedTrack.Stems.Count);
                        Toast.MakeText(ui.Host, msg, ToastLength.Short).Show();
                    });
                    return;
                }

                ct.ThrowIfCancellationRequested();
                float[] mixL = null;
                float[] mixR = null;
                int decodedSr = prefSr;
                bool usedAlignedTwin = false;
                if (derivedFromTwin && twinSnap != null && twinSnap.HasSyncedLosslessTwin) {
                    int atmosLen = activeTrack.Length > 0 && activeTrack.Length <= int.MaxValue
                        ? (int)activeTrack.Length
                        : 0;
                    if (atmosLen > 0 && twinSnap.TryExtractFullAlignedStereo(atmosLen, out float[] alignedL, out float[] alignedR)) {
                        mixL = alignedL;
                        mixR = alignedR;
                        decodedSr = twinSnap.SampleRate >= 8000 ? twinSnap.SampleRate : prefSr;
                        usedAlignedTwin = true;
                        AppLogger.Info($"W47 Neural Karaoke using sub-sample aligned Lossless Twin ({atmosLen} samples @ {decodedSr} Hz, offset={twinSnap.SyncResult.BaseOffsetSamples:0.00} smp, drift={twinSnap.SyncResult.DriftPpm:0.0} ppm).");
                    }
                }
                if (!usedAlignedTwin) {
                    if (!LosslessTwinDiscoveryService.TryDecodeTrackToStereoFloat(
                        decodePath, prefSr, ffLoc, ct, out mixL, out mixR, out decodedSr)) {
                        throw new InvalidOperationException("Unable to decode track audio for neural separation.");
                    }
                    // W47: Compensate any FFmpeg vs Cavern AudioReader MDCT/elst priming offset on Pure Atmos tracks
                    double primingShift = LosslessTwinDiscoveryService.AlignDecodedStereoToCavernTimeline(
                        activePath, mixL, mixR, decodedSr, ct);
                    if (Math.Abs(primingShift) >= 0.5) {
                        AppLogger.Info($"W47 Pure Atmos neural priming aligned to Cavern AudioReader timeline (shift={primingShift:0.00} samples @ {decodedSr} Hz).");
                    }
                }

                ct.ThrowIfCancellationRequested();
                NeuralSeparatedTrack separated = null;
                float rtf = 0f;
                bool fromCache = false;

                Action<double, string> reportProgress = (p, msg) => ui.Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration) {
                        return;
                    }
                    ui.ShellState.neuralPrepProgress = Math.Clamp(p, 0.0, 1.0);
                    ui.ShellState.neuralPrepStatusText = msg ?? "";
                    ui.Sound.Room3D.RefreshNeuralPrepUi();
                });

                // W53.2 (Wave B): Incremental Stage-1 vocal reuse across both RAM & disk cache.
                // When Karaoke needs Stage-2 Lead/Backing split and this song already has separated vocals
                // (e.g., from Play 4/6-stem separation), skip Stage 1 completely in both MVSEP Cloud and Local ONNX.
                NeuralSeparatedTrack reusableStage1 = null;
                if (goal == NeuralPipelineGoal.SpatialKaraoke && !forceReextract) {
                    NeuralSeparatedTrack liveSpatial = ui.PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack;
                    if (liveSpatial != null &&
                        string.Equals(liveSpatial.SourceTrackKey, activePath, StringComparison.OrdinalIgnoreCase) &&
                        liveSpatial.FindStem("vocals") != null) {
                        reusableStage1 = liveSpatial;
                        AppLogger.Info("W53.2 Incremental Stage-1 vocal reuse: using live RAM SpatialUpmix stems.");
                    } else if (allowCache &&
                        ui.NeuralTrackCache.TryFindBestReusableVocalTrack(
                            activePath, summaryTitle, summaryArtist, decodedSr,
                            out NeuralSeparatedTrack diskReusable,
                            out NeuralTrackCacheEntryInfo reusableInfo,
                            ct)) {
                        reusableStage1 = diskReusable;
                        AppLogger.Info($"W53.2 Incremental Stage-1 vocal reuse: loaded cached vocals from '{reusableInfo?.OriginTag}' ({reusableInfo?.StemCount} stems).");
                    }
                }

                if (cloudRequested) {
                    (separated, rtf) = await Mvsep.SeparateWithCloudAsync(
                        activePath,
                        cloudPlainCacheKey,
                        mixL,
                        mixR,
                        decodedSr,
                        summaryTitle,
                        summaryArtist,
                        ffLoc,
                        cloudPreset,
                        cloudOptions,
                        cfg,
                        reusableStage1,
                        allowCache,
                        localReady,
                        reportProgress,
                        ct).ConfigureAwait(false);
                }

                if (separated == null) {
                    if (!localReady) {
                        throw new InvalidOperationException("No local ONNX models available for fallback.");
                    }
                    Action<NeuralSeparatedTrack> progressiveCallback =
                        goal != NeuralPipelineGoal.VocalMixDna
                            ? progressiveTrack => {
                                if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration || progressiveTrack == null) return;
                                if (goal == NeuralPipelineGoal.StemSeparation) ui.PlayerEngine.BindSpatialUpmixTrack(progressiveTrack);
                                else if (goal == NeuralPipelineGoal.SpatialKaraoke) ui.PlayerEngine.BindKaraokeReferenceTrack(progressiveTrack);
                                ui.Host.RunOnUiThread(() => { if (!ui.ShellState.uiDestroyed && myGen == ui.ShellState.neuralPrepGeneration) { ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Upmix, immediate: true); } });
                            }
                            : null;

                    try {
                        // BUG-TB1: Reclaim prior LOH stem buffers before local ONNX allocates native/WebGPU tensors
                        if (reusableStage1 == null && goal == NeuralPipelineGoal.StemSeparation) {
                            ui.Sound.Room3D.LastChoreoBuiltStemTrack = null;
                            ui.PlayerEngine?.BindSpatialUpmixTrack(null);
                        }
                        if (!RealtimePlayerEngine.HasActiveRealtimeStream) {
                            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                        }
                        (separated, rtf, fromCache) = ui.NeuralOrchestrator.ExecuteTrackPipeline(
                            sourceTrackKey: activePath,
                            fileSizeBytes: keyInfo.Length,
                            lastModifiedTicks: keyInfo.LastWriteTimeUtc.Ticks,
                            mixLeft: mixL,
                            mixRight: mixR,
                            sampleRate: decodedSr,
                            goal: goal,
                            config: cfg,
                            derivedFromLosslessTwin: usedAlignedTwin || derivedFromTwin,
                            onProgress: reportProgress,
                            token: ct,
                            onProgressiveTrackReady: progressiveCallback,
                            displayTitle: summaryTitle,
                            artistName: summaryArtist,
                            forceReextract: forceReextract,
                            preExtractedTrack: reusableStage1);
                    } catch (InsufficientMemoryException memEx) when (
                        cfg.StudioBundlePreset != NeuralEnsembleBundlePreset.FastSingle ||
                        cfg.OrchestrationMode == NeuralOrchestrationMode.Manual) {
                        AppLogger.Warn($"ONNX heavy bundle exceeded safe RAM budget ({memEx.Message}); automatically falling back to memory-safe FastSingle local plan.");
                        if (RealtimePlayerEngine.HasActiveRealtimeStream) {
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
                        } else {
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                            GC.WaitForPendingFinalizers();
                        }
                        NeuralAudioConfig liteCfg = cfg.WithMemorySafeFallback();
                        NeuralExecutionPlan litePlan = ui.NeuralOrchestrator.BuildPlan(goal, liteCfg);
                        if (litePlan != null && litePlan.IsRunnable && !string.Equals(litePlan.PlanSignature, plan?.PlanSignature, StringComparison.Ordinal)) {
                            reportProgress(0.06, ui.S["MvsepAutoFallbackStatus"]);
                            (separated, rtf, fromCache) = ui.NeuralOrchestrator.ExecuteTrackPipeline(
                                sourceTrackKey: activePath,
                                fileSizeBytes: keyInfo.Length,
                                lastModifiedTicks: keyInfo.LastWriteTimeUtc.Ticks,
                                mixLeft: mixL,
                                mixRight: mixR,
                                sampleRate: decodedSr,
                                goal: goal,
                                config: liteCfg,
                                derivedFromLosslessTwin: usedAlignedTwin || derivedFromTwin,
                                onProgress: reportProgress,
                                token: ct,
                                onProgressiveTrackReady: progressiveCallback,
                                displayTitle: summaryTitle,
                                artistName: summaryArtist,
                                forceReextract: forceReextract,
                                preExtractedTrack: reusableStage1);
                        } else {
                            throw;
                        }
                    }
                }

                VocalMixDnaProfile extractedDna = VocalMixMatchStageProcessor.ExtractSongVocalDna(separated, summaryTitle);
                if (extractedDna != null && extractedDna.IsExtractedFromSong) {
                    VocalDna.SaveCachedSongVocalDna(activeTrack, extractedDna);
                }

                if (goal == NeuralPipelineGoal.StemSeparation || goal == NeuralPipelineGoal.SpatialKaraoke) {
                    await BindSpatialStemsOffUiThreadAsync(ui.PlayerEngine, separated, goal, ct).ConfigureAwait(false);
                }
                ui.Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration) return;
                    ui.ShellState.isNeuralPrepRunning = false;
                    ui.ShellState.activeNeuralPrepGoal = null;
                    ui.ShellState.neuralPrepProgress = 1.0;
                    ui.ShellState.neuralPrepStatusText = "";
                    Twin.SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                    VocalDna.ApplyExtractedSongDnaOnUiThread(extractedDna);
                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Upmix, immediate: true);
                    string toastMsg;
                    ToastLength toastLen = ToastLength.Short;
                    if (separated.UsedMemorySafeFallback) {
                        string fallbackModel = string.IsNullOrWhiteSpace(separated.ModelSummary) ? "Mobile AI" : separated.ModelSummary;
                        AppLogger.Warn($"Low-RAM fallback completed via '{fallbackModel}': {separated.MemoryFallbackReason}");
                        toastMsg = string.Format(ui.S["NeuralLowRamFallbackToast"], fallbackModel);
                        toastLen = ToastLength.Long;
                    } else if (goal == NeuralPipelineGoal.VocalMixDna && extractedDna != null && extractedDna.IsExtractedFromSong) {
                        toastMsg = string.Format(ui.S["VocalDnaReadyToast"], extractedDna.TargetVocalLufs, extractedDna.ReverbRt60Sec, extractedDna.ActiveWindowCount);
                    } else {
                        toastMsg = fromCache
                            ? string.Format(ui.S["NeuralPrepCacheHitToast"], separated.Stems.Count)
                            : string.Format(ui.S["NeuralPrepDoneToast"], separated.Stems.Count, rtf);
                    }
                    Toast.MakeText(ui.Host, toastMsg, toastLen).Show();
                });
            } catch (System.OperationCanceledException) {
                ResetPrepStateOnCancelOrFailure(myGen, null, ToastLength.Short);
            } catch (ObjectDisposedException) when (ct.IsCancellationRequested || myGen != ui.ShellState.neuralPrepGeneration) {
                ResetPrepStateOnCancelOrFailure(myGen, null, ToastLength.Short);
            } catch (InsufficientMemoryException memEx) {
                string safeMsg = MvsepCloudClient.RedactSecrets(memEx.Message, ui.Store?.MvsepApiToken);
                AppLogger.Warn($"ONNX low-RAM guard (no lightweight fallback available): {safeMsg}");
                ResetPrepStateOnCancelOrFailure(myGen, string.Format(ui.S["NeuralLowRamNeedLightModelFmt"], safeMsg), ToastLength.Long);
            } catch (Exception ex) {
                string safeMsg = MvsepCloudClient.RedactSecrets(ex.Message, ui.Store?.MvsepApiToken);
                AppLogger.Warn($"W18/W19.b/T3 PrepareActiveTrackNeuralStemsAsync: {safeMsg}");
                ResetPrepStateOnCancelOrFailure(myGen, string.Format(ui.S["NeuralPrepFailedFmt"], safeMsg), ToastLength.Long);
            } finally {
                Interlocked.CompareExchange(ref ui.ShellState.neuralPrepCts, null, myPrepCts);
                try {
                    myPrepCts.Dispose();
                } catch (ObjectDisposedException) {
                } catch { }
            }
        });
    }

    void ResetPrepStateOnCancelOrFailure(int myGen, string toastMessage, ToastLength toastLength) {
        ui.Host.RunOnUiThread(() => {
            if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.neuralPrepGeneration) {
                return;
            }
            ui.ShellState.isNeuralPrepRunning = false;
            ui.ShellState.activeNeuralPrepGoal = null;
            ui.ShellState.neuralPrepProgress = 0;
            ui.ShellState.neuralPrepStatusText = "";
            ui.Sound.Room3D.RefreshNeuralPrepUi();
            if (!string.IsNullOrEmpty(toastMessage)) {
                Toast.MakeText(ui.Host, toastMessage, toastLength).Show();
            }
        });
    }
}
