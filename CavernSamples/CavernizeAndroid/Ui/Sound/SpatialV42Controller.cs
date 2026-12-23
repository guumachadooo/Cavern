using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages v4.2 off-UI scene/ONNX warmup, async track binding and reattachment,
/// and delegates choreography/lyrics/ear-candy updates to <see cref="SpatialChoreoHelper"/>.
/// </summary>
public sealed class SpatialV42Controller : IDisposable {
    readonly MainUiContext ui;
    readonly SpatialChoreoHelper choreo;

    CancellationTokenSource startupWarmupCts;
    CancellationTokenSource trackBindCts;
    int trackBindGeneration;

    /// <summary>Initializes a new <see cref="SpatialV42Controller"/> bound to <paramref name="ui"/>.</summary>
    public SpatialV42Controller(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
        choreo = new SpatialChoreoHelper(ui);
    }

    public LinearLayout SpatialChoreoContainer {
        get => choreo.SpatialChoreoContainer;
        set => choreo.SpatialChoreoContainer = value;
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    AndroidStrings S => ui.S;

    public void RefreshSpatialChoreoClarifierV42() => choreo.RefreshSpatialChoreoClarifierV42();
    public void SyncSpatialChoreoTrackIfNeededV42(bool forceRebuild = false) => choreo.SyncSpatialChoreoTrackIfNeededV42(forceRebuild);
    public void SyncTrackLyricsMoodToEngine(bool forceRebuildChoreo = false) => choreo.SyncTrackLyricsMoodToEngine(forceRebuildChoreo);
    public void NotifyLyricsMetadataUpdated() => choreo.NotifyLyricsMetadataUpdated();
    public void SyncEarCandyToRoomCanvas() => choreo.SyncEarCandyToRoomCanvas();

    public void StartOffUiSceneAndOnnxWarmupAsync() {
        startupWarmupCts?.Cancel();
        startupWarmupCts?.Dispose();
        startupWarmupCts = new CancellationTokenSource();
        CancellationToken ct = startupWarmupCts.Token;

        _ = Task.Run(async () => {
            try {
                ct.ThrowIfCancellationRequested();
                BinauralProfileService.ApplySavedProfile(ui.Activity, Store);
                ct.ThrowIfCancellationRequested();
                AutoEqService.EnsureLoaded(ui.Activity);
                ct.ThrowIfCancellationRequested();
                OnnxQnnContextCacheManager.ProbeDeviceQnnCapabilities(ui.AppContext);
                ct.ThrowIfCancellationRequested();
                if (ui.NeuralRuntime != null) {
                    await ui.NeuralRuntime.ProbeCapabilitiesAsync().ConfigureAwait(false);
                }
                ui.RunOnUiThreadSafe(() => {
                    if (ui.ShellState.uiDestroyed || ct.IsCancellationRequested || PlayerEngine == null) {
                        return;
                    }
                    BinauralProfileService.SyncToSceneHub(PlayerEngine.SceneHub, Store, S);
                    AutoEqService.ApplySavedToEngine(ui.Activity, Store, PlayerEngine);
                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                        UiStateDomain.SpatialOutput | UiStateDomain.Neural | UiStateDomain.Upmix,
                        immediate: true);
                });
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                AppLogger.Warn($"StartOffUiSceneAndOnnxWarmupAsync: {ex.Message}");
            }
        }, ct);
    }

    public void BindActiveTrackToUiAndPlayerOffUi(CavernizeTrack activeTrack, bool autoPlayAfter) {
        if (activeTrack == null) {
            return;
        }
        ui.Media.Variant.CancelPendingVariantSwaps();
        string activeSourcePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        if (!string.Equals(activeSourcePath, ui.Export.StudioPerf.LastRecordedTrackSourcePath, StringComparison.OrdinalIgnoreCase)) {
            ui.Export.StudioPerf.StopStudioPerformanceRecording(autoSelectInExport: false);
            PlayerEngine?.SetPerformancePreviewTake(null, enabled: false);
            PlayerEngine?.LiveMicBridge?.ClearRecordedPerformance();
            if (Store != null && Store.StudioOptPerformance) {
                Store.StudioOptPerformance = false;
                if (ui.Export.Studio.OptPerformanceSwitchView != null && ui.Export.Studio.OptPerformanceSwitchView.Checked) {
                    ui.Export.Studio.OptPerformanceSwitchView.Checked = false;
                }
            }
            ui.Export.StudioPerf.LastRecordedTrackSourcePath = activeSourcePath;
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        }

        AppLogger.Info($"Active track ready: {activeTrack.FormatHeader}");
        string details = string.Join(" | ", activeTrack.Details.Select(d => $"{d.property}: {d.value}"));
        ui.Shell.RootLayout.SetWorkspaceSummaryText($"{activeTrack.FormatHeader}\n{details}");
        ui.Shell.Explorer.RebuildInlineTrackList();
        choreo.SyncTrackLyricsMoodToEngine();

        double pendingSeek = ui.ShellState.pendingSeekAfterLoadSeconds;
        ui.ShellState.pendingSeekAfterLoadSeconds = -1;

        trackBindCts?.Cancel();
        trackBindCts?.Dispose();
        trackBindCts = null;
        int myGen = Interlocked.Increment(ref trackBindGeneration);

        if (!(activeTrack.Supported && activeTrack.Codec != Codec.TrueHD)) {
            ui.SetFallbackTrackSourceItems(TrackSourceItem.BuildFromTrack(activeTrack));
            FinalizeTrackUiPostEngineLoad(activeTrack, activeSourcePath, initialSeekSec: 0, autoPlayAfter: false);
            return;
        }

        trackBindCts = new CancellationTokenSource();
        CancellationToken ct = trackBindCts.Token;

        ui.Media.RecordActiveTrackMeasuredLoudnessIfValidSafe();
        _ = BindTrackOffUiAsync(activeTrack, activeSourcePath, pendingSeek, autoPlayAfter, myGen, ct);
    }

    async Task BindTrackOffUiAsync(
        CavernizeTrack activeTrack,
        string activeSourcePath,
        double pendingSeek,
        bool autoPlayAfter,
        int myGen,
        CancellationToken ct) {
        try {
            bool swapLockAcquired = false;
            try {
                await ui.ShellState.variantSwapLock.WaitAsync(ct).ConfigureAwait(false);
                swapLockAcquired = true;
                if (ct.IsCancellationRequested || ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref trackBindGeneration)) {
                    return;
                }
                await PlayerEngine.LoadAsync(activeTrack, ui.UpmixingSettings, ui.RenderingSettings, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested && !ui.ShellState.uiDestroyed &&
                    myGen == Volatile.Read(ref trackBindGeneration) &&
                    ui.Media.Binding.GetActiveTrack() == activeTrack) {
                    var prevOwned = ui.Media.Binding.SwapEngineOwnedResources(
                        Host.LoadedFile,
                        ui.ShellState.decodedTrueHDTrack,
                        ui.ShellState.activeFallbackSessionDir,
                        ui.ShellState.activeTrueHDSessionDir);
                    AudioFile staleFile = (prevOwned.oldFile != null &&
                        !ReferenceEquals(prevOwned.oldFile, Host.LoadedFile) &&
                        ui.RenderQueue?.Jobs.FirstOrDefault(x => x.IsUsingFile(prevOwned.oldFile)) == null)
                        ? prevOwned.oldFile
                        : null;
                    ExternalDecodedTrack staleDecoded = (prevOwned.oldDecoded != null &&
                        !ReferenceEquals(prevOwned.oldDecoded, ui.ShellState.decodedTrueHDTrack) &&
                        !ui.Media.TrueHd.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
                        ? prevOwned.oldDecoded
                        : null;
                    string staleTrueHd = (!string.IsNullOrEmpty(prevOwned.oldTrueHdSession) &&
                        !string.Equals(prevOwned.oldTrueHdSession, ui.ShellState.activeTrueHDSessionDir, StringComparison.Ordinal) &&
                        !ui.Media.TrueHd.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
                        ? prevOwned.oldTrueHdSession
                        : null;
                    string staleFallback = (!string.IsNullOrEmpty(prevOwned.oldFallbackDir) &&
                        !string.Equals(prevOwned.oldFallbackDir, ui.ShellState.activeFallbackSessionDir, StringComparison.Ordinal) &&
                        !ui.Media.TrueHd.IsSessionProtectedByQueue(prevOwned.oldFallbackDir))
                        ? prevOwned.oldFallbackDir
                        : null;
                    if (staleFile != null || staleDecoded != null || staleTrueHd != null || staleFallback != null) {
                        ui.Media.TrueHd.OffloadBackgroundCleanup(oldFile: staleFile, oldDecoded: staleDecoded, oldDir1: staleTrueHd, oldDir2: staleFallback);
                    }
                }
            } finally {
                if (swapLockAcquired) {
                    try { ui.ShellState.variantSwapLock.Release(); } catch { }
                }
            }
            if (ct.IsCancellationRequested || ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref trackBindGeneration)) {
                return;
            }
            ui.Media.Loader.PrimeEngineLoudnessForPath(activeSourcePath, ui.ShellState.currentMediaMeta);
            double initialSeekSec = 0;
            if (pendingSeek >= 0 && PlayerEngine.TotalSeconds > 0) {
                initialSeekSec = Math.Clamp(pendingSeek, 0, Math.Max(0, PlayerEngine.TotalSeconds - 0.1));
                PlayerEngine.Seek(initialSeekSec);
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.Shell.Events.IsActiveUiOwner() || ct.IsCancellationRequested || myGen != Volatile.Read(ref trackBindGeneration) ||
                    ui.Media.Binding.GetActiveTrack() != activeTrack) {
                    return;
                }
                ui.SetLiveTrackSourceItems();
                if (initialSeekSec > 0) {
                    ui.Music.Core.MusicVideoStage?.SeekTo(initialSeekSec);
                }
                FinalizeTrackUiPostEngineLoad(activeTrack, activeSourcePath, initialSeekSec, autoPlayAfter);
            });
        } catch (OperationCanceledException) {
        } catch (Exception ex) {
            AppLogger.Error("PlayerEngine.LoadAsync", ex);
            ui.RunOnUiThreadSafe(() => {
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref trackBindGeneration)) {
                    return;
                }
                ui.SetFallbackTrackSourceItems(TrackSourceItem.BuildFromTrack(activeTrack));
                ui.Shell.Helpers.ShowError(ex.Message);
                FinalizeTrackUiPostEngineLoad(activeTrack, activeSourcePath, initialSeekSec: 0, autoPlayAfter: false);
            });
        }
    }

    void FinalizeTrackUiPostEngineLoad(CavernizeTrack activeTrack, string activeSourcePath, double initialSeekSec, bool autoPlayAfter) {
        string metaTitle = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : (Host.LoadedFile != null ? Path.GetFileNameWithoutExtension(Host.LoadedFile.Path) : "Cavernize 3D");
        string metaArtist = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Artist)
            ? ui.ShellState.currentMediaMeta.Artist
            : $"Cavernize 3D • {activeTrack.FormatHeader}";
        string metaAlbum = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Album)
            ? ui.ShellState.currentMediaMeta.Album
            : activeTrack.FormatHeader;

        ui.MediaNotification?.UpdateMetadata(
            metaTitle,
            metaArtist,
            metaAlbum,
            PlayerEngine?.TotalSeconds ?? 0,
            ui.ShellState.currentMediaMeta?.ArtworkBitmap);

        ui.Export.ConverterTrackInfo.RefreshConverterTrackInfo();
        ui.Export.ConverterTrackInfo.RefreshContainerOptions();
        ui.Sound.Transport.SyncPlaybackUi(false, initialSeekSec, PlayerEngine?.TotalSeconds ?? 0);
        PlayerEngine?.VocalMixMatchStage?.ApplySongDna(Cavern.VocalChain.VocalMixDnaProfile.CreateStudioDefault());
        ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(activeTrack, startupDelayMs: 4500);
        ui.Neural.VocalDna.TryLoadCachedSongVocalDnaAsync(activeTrack, startupDelayMs: 1500);
        ui.Neural.PlayAi.TryAutoBindCachedNeuralStemsAsync(activeTrack, startupDelayMs: 1800);
        ui.Media.Loader.ScheduleNextTrackLoudnessPreScan(activeSourcePath);
        ui.Shell.Events.SyncRetainedMediaStateToService();
        ui.Shell.SpatialCoord.NotifyUiDomainChanged(
            UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.StudioExport | UiStateDomain.Neural | UiStateDomain.Upmix,
            immediate: true);
        if (autoPlayAfter && activeTrack.Supported && !(PlayerEngine?.IsPlaying ?? false)) {
            ui.Sound.Transport.TogglePlayPause();
        }
    }

    public async Task BindSpatialStemsOffUiThreadAsync(
        NeuralSeparatedTrack separatedTrack,
        NeuralPipelineGoal goal,
        CancellationToken ct) {
        if (PlayerEngine == null) {
            return;
        }
        if (goal == NeuralPipelineGoal.SpatialKaraoke) {
            await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                PlayerEngine.BindKaraokeReferenceTrack(separatedTrack);
            }, ct).ConfigureAwait(false);
        } else if (goal == NeuralPipelineGoal.StemSeparation) {
            await PlayerEngine.BindSpatialUpmixTrackAsync(separatedTrack, ct).ConfigureAwait(false);
        }
    }

    public void ReattachPlayerTrackV42() {
        if (PlayerEngine == null) {
            return;
        }
        ui.Media.Variant.CancelPendingVariantSwaps();
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported || active.Codec == Codec.TrueHD) {
            return;
        }
        bool wasPlaying = PlayerEngine.IsPlaying;
        double sec = PlayerEngine.CurrentSeconds;
        trackBindCts?.Cancel();
        trackBindCts?.Dispose();
        trackBindCts = new CancellationTokenSource();
        CancellationToken ct = trackBindCts.Token;
        int myGen = Interlocked.Increment(ref trackBindGeneration);

        _ = Task.Run(async () => {
            try {
                bool swapLockAcquired = false;
                try {
                    await ui.ShellState.variantSwapLock.WaitAsync(ct).ConfigureAwait(false);
                    swapLockAcquired = true;
                    if (ct.IsCancellationRequested || ui.ShellState.uiDestroyed ||
                        myGen != Volatile.Read(ref trackBindGeneration) || ui.Media.Binding.GetActiveTrack() != active) {
                        return;
                    }
                    await PlayerEngine.LoadAsync(active, ui.UpmixingSettings, ui.RenderingSettings, ct).ConfigureAwait(false);
                } finally {
                    if (swapLockAcquired) {
                        try { ui.ShellState.variantSwapLock.Release(); } catch { }
                    }
                }
                if (ct.IsCancellationRequested || ui.ShellState.uiDestroyed ||
                    myGen != Volatile.Read(ref trackBindGeneration) || ui.Media.Binding.GetActiveTrack() != active) {
                    return;
                }
                if (sec > 0) {
                    PlayerEngine.Seek(sec);
                }
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.Shell.Events.IsActiveUiOwner() || ct.IsCancellationRequested ||
                        myGen != Volatile.Read(ref trackBindGeneration) || ui.Media.Binding.GetActiveTrack() != active) {
                        return;
                    }
                    ui.SetLiveTrackSourceItems();
                    if (wasPlaying) {
                        bool focusOk = ui.PlaybackStateManager == null || ui.PlaybackStateManager.PrepareForPlaybackStart(
                            PlayerEngine.CurrentSeconds,
                            PlayerEngine.TotalSeconds,
                            ui.ShellState.currentMediaUri?.ToString() ?? Host.LoadedFile?.Path,
                            ui.ShellState.currentMediaMeta?.Title,
                            ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                            ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
                        if (focusOk) {
                            PlayerEngine.IsPlaying = true;
                            ui.AudioOutput?.Start();
                            ui.MediaNotification?.UpdatePlaybackState(true, PlayerEngine.CurrentSeconds, showNotification: true);
                        } else {
                            AppLogger.Warn("AUDIO", "ReattachPlayerTrackV42: audio focus denied by system.");
                            ui.MediaNotification?.UpdatePlaybackState(false, PlayerEngine.CurrentSeconds, showNotification: true);
                        }
                    } else {
                        ui.PlaybackStateManager?.NotifyPlaybackStateChanged(
                            false,
                            PlayerEngine.CurrentSeconds,
                            PlayerEngine.TotalSeconds,
                            ui.ShellState.currentMediaUri?.ToString() ?? Host.LoadedFile?.Path,
                            ui.ShellState.currentMediaMeta?.Title,
                            ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                            ui.AudioOutput?.Diagnostics.SampleRate ?? 48000,
                            hasSession: true);
                    }
                    ui.Shell.Events.SyncRetainedMediaStateToService();
                    ui.Sound.Transport.SyncPlaybackUi(PlayerEngine.IsPlaying, PlayerEngine.HeardSeconds, PlayerEngine.TotalSeconds);
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                        UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.Upmix,
                        immediate: true);
                });
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                AppLogger.Warn($"ReattachPlayerTrackV42: {ex.Message}");
            }
        }, ct);
    }

    public void CancelBackgroundTasks() {
        try { startupWarmupCts?.Cancel(); } catch { }
        startupWarmupCts?.Dispose();
        startupWarmupCts = null;
        try { trackBindCts?.Cancel(); } catch { }
        trackBindCts?.Dispose();
        trackBindCts = null;
        choreo.CancelChoreoBuild();
    }

    /// <inheritdoc />
    public void Dispose() => CancelBackgroundTasks();
}
