using Android.Content;
using Android.OS;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Media;
using CavernizeAndroid.Ui.Music;
using CavernizeAndroid.Ui.Neural;
using CavernizeAndroid.Ui.Settings;
using CavernizeAndroid.Ui.Sound;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages MainActivity playback service ownership, retained media state synchronization,
/// managed component event handler wiring/teardown, and service connection binding.
/// </summary>
public sealed class MainEventWiringController {
    static readonly Lazy<Handler> MainLooperHandoffHandler = new(() => new Handler(Looper.MainLooper!));
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MainEventWiringController"/> bound to <paramref name="ui"/>.</summary>
    public MainEventWiringController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;

    public bool IsActiveUiOwner() =>
        ui.IsUiAlive &&
        (ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken));

    public void SyncRetainedMediaStateToService(bool forceOverwrite = true) {
        MainActivity host = Host;
        if (ui.ShellState.playbackStateManager == null || !ui.ShellState.playbackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken)) {
            return;
        }
        if (!forceOverwrite && ui.ShellState.lastSyncedMediaEpoch < 0) {
            return;
        }
        long expectedEpoch = forceOverwrite ? -1L : ui.ShellState.lastSyncedMediaEpoch;
        if (ui.ShellState.playbackStateManager.SaveRetainedMediaState(new RetainedMediaSessionState(
            host.LoadedFile,
            ui.ShellState.selectedTrack,
            ui.ShellState.decodedTrueHDTrack,
            ui.ShellState.activeTrueHDSessionDir,
            ui.ShellState.activeFallbackSessionDir,
            ui.ShellState.activeLosslessTwin,
            ui.ShellState.currentMediaMeta,
            ui.ShellState.currentMediaUri), ui.ShellState.playbackOwnerToken, expectedEpoch, out long savedEpoch)) {
            ui.ShellState.lastSyncedMediaEpoch = savedEpoch;
        }
    }

    public void AttachManagedComponentEventHandlers() {
        MainActivity host = Host;
        DetachManagedComponentEventHandlers();

        ui.ShellState.playerPlaybackCompletedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.OnPlayerCompleted();
                });
            }
        };
        ui.ShellState.playerSourcesRebuiltHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner() || ui.ShellState.selectedTrack == null ||
                        (ui.ShellState.selectedTrack.Codec == Codec.TrueHD && ui.ShellState.decodedTrueHDTrack == null)) {
                        return;
                    }
                    ui.SetLiveTrackSourceItems();
                    ui.Controllers.Get<SpatialCoordinatorController>()?.NotifyUiDomainChanged(
                        UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.Neural | UiStateDomain.Playback,
                        immediate: true);
                });
            }
        };
        ui.ShellState.audioDiagnosticsUpdatedHandler = _ => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<SettingsHeadphonesController>()?.RefreshHeadTrackingUi();
                });
            }
        };
        ui.ShellState.proAudioDiagnosticsUpdatedHandler = _ => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<SettingsProAudioController>()?.RefreshProAudioUi();
                    ui.Controllers.Get<MusicVolumeAndSubtitleController>()?.SyncUiFromSystemMediaVolume(updateEngine: true);
                });
            }
        };
        ui.ShellState.usbDeviceStateChangedHandler = _ => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<SettingsProAudioController>()?.RefreshProAudioUi();
                });
            }
        };
        ui.ShellState.mediaPlayRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner() || ui.ShellState.playerEngine == null || ui.ShellState.playerEngine.IsPlaying) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.TogglePlayPause();
                });
            }
        };
        ui.ShellState.mediaPauseRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner() || ui.ShellState.playerEngine == null || !ui.ShellState.playerEngine.IsPlaying) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.TogglePlayPause();
                });
            }
        };
        ui.ShellState.mediaPlayPauseRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.TogglePlayPause();
                });
            }
        };
        ui.ShellState.mediaStopRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.StopPlayback();
                });
            }
        };
        ui.ShellState.mediaSkipPrevRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<MusicQueueNavigationController>()?.HandleMusicSkipPrevious();
                });
            }
        };
        ui.ShellState.mediaSkipNextRequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<MusicQueueNavigationController>()?.HandleMusicSkipNext();
                });
            }
        };
        ui.ShellState.mediaRewind10RequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.SeekRelative(-10);
                });
            }
        };
        ui.ShellState.mediaForward10RequestedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.SeekRelative(10);
                });
            }
        };
        ui.ShellState.mediaSeekRequestedHandler = ms => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.SeekAbsoluteSeconds(ms / 1000.0);
                });
            }
        };
        ui.ShellState.headTrackingStatusChangedHandler = () => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<SettingsHeadphonesController>()?.RefreshHeadTrackingUi();
                });
            }
        };
        ui.ShellState.audioDeviceRouteChangedHandler = (dev, binding, autoMatched) => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner()) {
                        return;
                    }
                    ui.Controllers.Get<SettingsHeadphonesController>()?.OnAudioDeviceRouteChanged(dev, binding, autoMatched);
                });
            }
        };
        ui.ShellState.externalPlaybackStateChangedHandler = isPlaying => {
            if (IsActiveUiOwner()) {
                ui.RunOnUiThreadSafe(() => {
                    if (!IsActiveUiOwner() || ui.ShellState.playerEngine == null) {
                        return;
                    }
                    double heardSec = ui.ShellState.playerEngine.HeardSeconds;
                    ui.Controllers.Get<RoomTransportAndTelemetryController>()?.SyncPlaybackUi(isPlaying, heardSec, ui.ShellState.playerEngine.TotalSeconds);
                    ui.Controllers.Get<MusicPlayerCoreController>()?.MusicVideoStage?.SyncPlaybackState(isPlaying, ui.ShellState.playerEngine.CurrentSeconds);
                });
            }
        };
        MediaTrackBindingController attachBinding = ui.Media.Binding;
        MediaTrueHdFallbackController attachTrueHd = ui.Media.TrueHd;
        NeuralTwinAndAlignmentController attachTwin = ui.Neural.Twin;
        void OffloadIfUnprotected(
            MediaTrueHdFallbackController trueHd, AudioFile f, ExternalDecodedTrack d, string tDir, string fDir,
            AudioFile sF1, ExternalDecodedTrack sD1, string sT1, string sFb1,
            AudioFile sF2 = null, ExternalDecodedTrack sD2 = null, string sT2 = null, string sFb2 = null,
            AudioFile sF3 = null, ExternalDecodedTrack sD3 = null, string sT3 = null, string sFb3 = null) {
            if (trueHd == null) return;
            AudioFile cleanFile = (f != null && !ReferenceEquals(f, sF1) && !ReferenceEquals(f, sF2) && !ReferenceEquals(f, sF3) &&
                ui.RenderQueue?.Jobs.Any(j => j.IsUsingFile(f)) != true) ? f : null;
            ExternalDecodedTrack cleanDecoded = (d != null && !ReferenceEquals(d, sD1) && !ReferenceEquals(d, sD2) && !ReferenceEquals(d, sD3) &&
                !trueHd.IsSessionProtectedByQueue(tDir)) ? d : null;
            string cleanTrueHd = (!string.IsNullOrEmpty(tDir) && !string.Equals(tDir, sT1, StringComparison.Ordinal) &&
                !string.Equals(tDir, sT2, StringComparison.Ordinal) && !string.Equals(tDir, sT3, StringComparison.Ordinal) &&
                !trueHd.IsSessionProtectedByQueue(tDir)) ? tDir : null;
            string cleanFallback = (!string.IsNullOrEmpty(fDir) && !string.Equals(fDir, sFb1, StringComparison.Ordinal) &&
                !string.Equals(fDir, sFb2, StringComparison.Ordinal) && !string.Equals(fDir, sFb3, StringComparison.Ordinal) &&
                !trueHd.IsSessionProtectedByQueue(fDir)) ? fDir : null;
            trueHd.OffloadBackgroundCleanup(oldFile: cleanFile, oldDecoded: cleanDecoded, oldDir1: cleanTrueHd, oldDir2: cleanFallback);
        }
        void DisposeBitmapIfUnprotected(MediaArtworkMetadata meta, Android.Graphics.Bitmap keepA, Android.Graphics.Bitmap keepB) {
            Android.Graphics.Bitmap bmp = meta?.ArtworkBitmap;
            if (bmp != null && !ReferenceEquals(bmp, keepA) && !ReferenceEquals(bmp, keepB)) {
                try {
                    if (bmp.Handle != IntPtr.Zero && !bmp.IsRecycled) bmp.Dispose();
                } catch { }
                meta.ArtworkBitmap = null;
            }
        }
        void DisposeTwinIfUnprotected(
            NeuralTwinAndAlignmentController twinCtrl, UniversalLosslessTwinProvider twin,
            UniversalLosslessTwinProvider keepA, UniversalLosslessTwinProvider keepB, bool engineLiveNow) {
            if (twin != null && !ReferenceEquals(twin, keepA) && !ReferenceEquals(twin, keepB) &&
                !(engineLiveNow && ReferenceEquals(twin, ui.PlayerEngine?.SceneHub?.ActiveLosslessReference)) &&
                twinCtrl?.IsTwinRetainedOrPinned(twin) != true) {
                try { twin.Dispose(); } catch { }
            }
        }
        ui.ShellState.retainedMediaSwappedHandler = (nextState, previousState, committedEpoch) => {
            if (!IsActiveUiOwner() || nextState == null) {
                return false;
            }
            MediaTrackBindingController bindingSnap = ui.Media.Binding ?? attachBinding;
            MediaTrueHdFallbackController trueHdSnap = ui.Media.TrueHd ?? attachTrueHd;
            NeuralTwinAndAlignmentController twinSnap = ui.Neural.Twin ?? attachTwin;
            void ApplySwappedStateOnUi() {
                bool activeOwner = IsActiveUiOwner();
                PlaybackStateManager mgr = ui.PlaybackStateManager;
                bool engineAlive = mgr != null && ReferenceEquals(mgr.Engine, ui.PlayerEngine);
                bool engineTearingDown = mgr != null && !engineAlive && mgr.HasPendingEngineTeardown;
                bool engineLiveNow = engineAlive || engineTearingDown;
                bool epochCurrent = engineAlive && mgr.EngineMediaEpoch == committedEpoch;
                MediaTrackBindingController binding = bindingSnap ?? ui.Media.Binding;
                MediaTrueHdFallbackController trueHd = trueHdSnap ?? ui.Media.TrueHd;
                NeuralTwinAndAlignmentController twinCtrl = twinSnap ?? ui.Neural.Twin;
                if (!epochCurrent) {
                    RetainedMediaSessionState liveRetained = null;
                    mgr?.TryGetRetainedMediaState(out liveRetained);
                    AudioFile liveF = liveRetained?.LoadedFile ?? host.LoadedFile;
                    ExternalDecodedTrack liveD = liveRetained?.DecodedTrueHDTrack ?? ui.ShellState.decodedTrueHDTrack;
                    string liveT = liveRetained?.ActiveTrueHDSessionDir ?? ui.ShellState.activeTrueHDSessionDir;
                    string liveFb = liveRetained?.ActiveFallbackSessionDir ?? ui.ShellState.activeFallbackSessionDir;
                    Android.Graphics.Bitmap keepArtA = liveRetained?.CurrentMediaMeta?.ArtworkBitmap;
                    Android.Graphics.Bitmap keepArtB = ui.ShellState.currentMediaMeta?.ArtworkBitmap;
                    UniversalLosslessTwinProvider keepTwinA = liveRetained?.ActiveLosslessTwin;
                    UniversalLosslessTwinProvider keepTwinB = ui.ShellState.activeLosslessTwin;
                    DisposeBitmapIfUnprotected(nextState.CurrentMediaMeta, keepArtA, keepArtB);
                    if (engineTearingDown) {
                        AudioFile defFile = (nextState.LoadedFile != null && !ReferenceEquals(nextState.LoadedFile, liveF) &&
                            !ReferenceEquals(nextState.LoadedFile, host.LoadedFile) &&
                            ui.RenderQueue?.Jobs.Any(j => j.IsUsingFile(nextState.LoadedFile)) != true) ? nextState.LoadedFile : null;
                        ExternalDecodedTrack defDecoded = (nextState.DecodedTrueHDTrack != null && !ReferenceEquals(nextState.DecodedTrueHDTrack, liveD) &&
                            !ReferenceEquals(nextState.DecodedTrueHDTrack, ui.ShellState.decodedTrueHDTrack) &&
                            trueHd?.IsSessionProtectedByQueue(nextState.ActiveTrueHDSessionDir) != true) ? nextState.DecodedTrueHDTrack : null;
                        string defTrueHd = (!string.IsNullOrEmpty(nextState.ActiveTrueHDSessionDir) &&
                            !string.Equals(nextState.ActiveTrueHDSessionDir, liveT, StringComparison.Ordinal) &&
                            !string.Equals(nextState.ActiveTrueHDSessionDir, ui.ShellState.activeTrueHDSessionDir, StringComparison.Ordinal) &&
                            trueHd?.IsSessionProtectedByQueue(nextState.ActiveTrueHDSessionDir) != true) ? nextState.ActiveTrueHDSessionDir : null;
                        string defFallback = (!string.IsNullOrEmpty(nextState.ActiveFallbackSessionDir) &&
                            !string.Equals(nextState.ActiveFallbackSessionDir, liveFb, StringComparison.Ordinal) &&
                            !string.Equals(nextState.ActiveFallbackSessionDir, ui.ShellState.activeFallbackSessionDir, StringComparison.Ordinal) &&
                            trueHd?.IsSessionProtectedByQueue(nextState.ActiveFallbackSessionDir) != true) ? nextState.ActiveFallbackSessionDir : null;
                        UniversalLosslessTwinProvider nextTwin = nextState.ActiveLosslessTwin;
                        Action postNextTwin = nextTwin != null
                            ? () => DisposeTwinIfUnprotected(twinCtrl, nextTwin, keepTwinA, keepTwinB, engineLiveNow: false)
                            : null;
                        RetainedMediaSessionState deferredNext = new(
                            defFile, nextState.SelectedTrack, defDecoded, defTrueHd, defFallback,
                            ActiveLosslessTwin: null,
                            CurrentMediaMeta: null,
                            CurrentMediaUri: nextState.CurrentMediaUri);
                        mgr.EnqueueDeferredMediaCleanup(ui.PlayerEngine, deferredNext, postNextTwin);
                    } else {
                        OffloadIfUnprotected(trueHd, nextState.LoadedFile, nextState.DecodedTrueHDTrack, nextState.ActiveTrueHDSessionDir, nextState.ActiveFallbackSessionDir,
                            liveF, liveD, liveT, liveFb, host.LoadedFile, ui.ShellState.decodedTrueHDTrack, ui.ShellState.activeTrueHDSessionDir, ui.ShellState.activeFallbackSessionDir);
                        DisposeTwinIfUnprotected(twinCtrl, nextState.ActiveLosslessTwin, keepTwinA, keepTwinB, engineLiveNow);
                    }
                    if (previousState != null && !ReferenceEquals(previousState, nextState)) {
                        DisposeBitmapIfUnprotected(previousState.CurrentMediaMeta, keepArtA, keepArtB);
                        OffloadIfUnprotected(trueHd, previousState.LoadedFile, previousState.DecodedTrueHDTrack, previousState.ActiveTrueHDSessionDir, previousState.ActiveFallbackSessionDir,
                            liveF, liveD, liveT, liveFb, host.LoadedFile, ui.ShellState.decodedTrueHDTrack, ui.ShellState.activeTrueHDSessionDir, ui.ShellState.activeFallbackSessionDir,
                            nextState.LoadedFile, nextState.DecodedTrueHDTrack, nextState.ActiveTrueHDSessionDir, nextState.ActiveFallbackSessionDir);
                        DisposeTwinIfUnprotected(twinCtrl, previousState.ActiveLosslessTwin, keepTwinA, keepTwinB, engineLiveNow);
                    }
                    return;
                }
                twinCtrl?.CancelPendingLosslessTwinDiscovery();
                AudioFile prevFile = host.LoadedFile;
                ExternalDecodedTrack prevDecoded = ui.ShellState.decodedTrueHDTrack;
                string prevTrueHdDir = ui.ShellState.activeTrueHDSessionDir;
                string prevFallbackDir = ui.ShellState.activeFallbackSessionDir;
                UniversalLosslessTwinProvider prevTwin = ui.ShellState.activeLosslessTwin;
                MediaArtworkMetadata prevMeta = ui.ShellState.currentMediaMeta;
                ui.ShellState.lastSyncedMediaEpoch = committedEpoch;
                ui.SetLoadedFile(nextState.LoadedFile);
                ui.ShellState.selectedTrack = nextState.SelectedTrack;
                ui.ShellState.decodedTrueHDTrack = nextState.DecodedTrueHDTrack;
                ui.ShellState.activeTrueHDSessionDir = nextState.ActiveTrueHDSessionDir;
                ui.ShellState.activeFallbackSessionDir = nextState.ActiveFallbackSessionDir;
                ui.ShellState.activeLosslessTwin = nextState.ActiveLosslessTwin;
                ui.ShellState.currentMediaMeta = nextState.CurrentMediaMeta;
                ui.ShellState.currentMediaUri = nextState.CurrentMediaUri;
                Android.Graphics.Bitmap nextArt = nextState.CurrentMediaMeta?.ArtworkBitmap;
                if (!ReferenceEquals(prevMeta, nextState.CurrentMediaMeta)) {
                    DisposeBitmapIfUnprotected(prevMeta, nextArt, null);
                }
                if (previousState != null && !ReferenceEquals(previousState.CurrentMediaMeta, nextState.CurrentMediaMeta)) {
                    DisposeBitmapIfUnprotected(previousState.CurrentMediaMeta, nextArt, prevMeta?.ArtworkBitmap);
                }
                var prevOwned = binding?.SwapEngineOwnedResources(
                    nextState.LoadedFile,
                    nextState.DecodedTrueHDTrack,
                    nextState.ActiveFallbackSessionDir,
                    nextState.ActiveTrueHDSessionDir);
                OffloadIfUnprotected(trueHd, prevFile, prevDecoded, prevTrueHdDir, prevFallbackDir,
                    nextState.LoadedFile, nextState.DecodedTrueHDTrack, nextState.ActiveTrueHDSessionDir, nextState.ActiveFallbackSessionDir);
                if (prevOwned.HasValue) {
                    var owned = prevOwned.Value;
                    OffloadIfUnprotected(trueHd, owned.oldFile, owned.oldDecoded, owned.oldTrueHdSession, owned.oldFallbackDir,
                        prevFile, prevDecoded, prevTrueHdDir, prevFallbackDir,
                        nextState.LoadedFile, nextState.DecodedTrueHDTrack, nextState.ActiveTrueHDSessionDir, nextState.ActiveFallbackSessionDir);
                }
                if (previousState != null && !ReferenceEquals(previousState, nextState)) {
                    OffloadIfUnprotected(trueHd, previousState.LoadedFile, previousState.DecodedTrueHDTrack, previousState.ActiveTrueHDSessionDir, previousState.ActiveFallbackSessionDir,
                        prevFile, prevDecoded, prevTrueHdDir, prevFallbackDir,
                        nextState.LoadedFile, nextState.DecodedTrueHDTrack, nextState.ActiveTrueHDSessionDir, nextState.ActiveFallbackSessionDir,
                        prevOwned?.oldFile, prevOwned?.oldDecoded, prevOwned?.oldTrueHdSession, prevOwned?.oldFallbackDir);
                }
                DisposeTwinIfUnprotected(twinCtrl, prevTwin, nextState.ActiveLosslessTwin, null, engineLiveNow: true);
                if (previousState != null && !ReferenceEquals(previousState, nextState)) {
                    DisposeTwinIfUnprotected(twinCtrl, previousState.ActiveLosslessTwin, nextState.ActiveLosslessTwin, prevTwin, engineLiveNow: true);
                }
                if (!activeOwner) {
                    return;
                }
                string headerText = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
                    ? ui.ShellState.currentMediaMeta.Title
                    : (nextState.LoadedFile != null ? System.IO.Path.GetFileName(nextState.LoadedFile.Path) : ui.S["SelectFilePill"]);
                ui.Controllers.Get<MainRootLayoutController>()?.SetWorkspaceHeaderText(headerText);
                ui.Controllers.Get<FileExplorerLauncherController>()?.RebuildInlineTrackList();
                ui.Controllers.Get<MusicNowPlayingController>()?.RefreshMusicPlayerUi();
                ui.Controllers.Get<MiniPlayerBarController>()?.RefreshMiniPlayerUi();
                ui.Controllers.Get<SpatialCoordinatorController>()?.NotifyUiDomainChanged(
                    UiStateDomain.Playback | UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.Neural);
            }
            if (Looper.MyLooper() == Looper.MainLooper) {
                ApplySwappedStateOnUi();
                return true;
            }
            try {
                // Post onto dedicated MainLooper handler so OnDestroy's uiHandler.RemoveCallbacksAndMessages(null) cannot drop superseded handle cleanup
                return MainLooperHandoffHandler.Value.Post(ApplySwappedStateOnUi);
            } catch {
                return false;
            }
        };

        if (ui.ShellState.playerEngine != null) {
            ui.ShellState.playerEngine.PlaybackCompleted += ui.ShellState.playerPlaybackCompletedHandler;
            ui.ShellState.playerEngine.SourcesRebuilt += ui.ShellState.playerSourcesRebuiltHandler;
        }
        if (ui.ShellState.audioOutput != null) {
            ui.ShellState.audioOutput.DiagnosticsUpdated += ui.ShellState.audioDiagnosticsUpdatedHandler;
            ui.ShellState.audioOutput.ProAudioDiagnosticsUpdated += ui.ShellState.proAudioDiagnosticsUpdatedHandler;
        }
        if (ui.ShellState.usbProAudioManager != null) {
            ui.ShellState.usbProAudioManager.DeviceStateChanged += ui.ShellState.usbDeviceStateChangedHandler;
        }
        if (ui.ShellState.mediaNotification != null) {
            ui.ShellState.mediaNotification.PlayRequested += ui.ShellState.mediaPlayRequestedHandler;
            ui.ShellState.mediaNotification.PauseRequested += ui.ShellState.mediaPauseRequestedHandler;
            ui.ShellState.mediaNotification.PlayPauseRequested += ui.ShellState.mediaPlayPauseRequestedHandler;
            ui.ShellState.mediaNotification.StopRequested += ui.ShellState.mediaStopRequestedHandler;
            ui.ShellState.mediaNotification.SkipPreviousRequested += ui.ShellState.mediaSkipPrevRequestedHandler;
            ui.ShellState.mediaNotification.SkipNextRequested += ui.ShellState.mediaSkipNextRequestedHandler;
            ui.ShellState.mediaNotification.Rewind10Requested += ui.ShellState.mediaRewind10RequestedHandler;
            ui.ShellState.mediaNotification.Forward10Requested += ui.ShellState.mediaForward10RequestedHandler;
            ui.ShellState.mediaNotification.SeekRequestedMs += ui.ShellState.mediaSeekRequestedHandler;
        }
        if (ui.ShellState.audioDeviceProfileManager != null) {
            ui.ShellState.audioDeviceProfileManager.ActiveDeviceChanged += ui.ShellState.audioDeviceRouteChangedHandler;
        }
        if (ui.ShellState.headTrackingManager != null) {
            ui.ShellState.headTrackingManager.StatusChanged += ui.ShellState.headTrackingStatusChangedHandler;
        }
        if (ui.ShellState.playbackStateManager != null) {
            ui.ShellState.playbackStateManager.ExternalPlaybackStateChanged += ui.ShellState.externalPlaybackStateChangedHandler;
            ui.ShellState.playbackStateManager.RetainedMediaSwapped += ui.ShellState.retainedMediaSwappedHandler;
        }
        ui.ShellState.managedEventsAttached = true;
    }

    public void DetachManagedComponentEventHandlers() {
        MainActivity host = Host;
        if (!ui.ShellState.managedEventsAttached) {
            return;
        }
        ui.ShellState.managedEventsAttached = false;

        if (ui.ShellState.playerEngine != null) {
            if (ui.ShellState.playerPlaybackCompletedHandler != null) ui.ShellState.playerEngine.PlaybackCompleted -= ui.ShellState.playerPlaybackCompletedHandler;
            if (ui.ShellState.playerSourcesRebuiltHandler != null) ui.ShellState.playerEngine.SourcesRebuilt -= ui.ShellState.playerSourcesRebuiltHandler;
        }
        if (ui.ShellState.audioOutput != null) {
            if (ui.ShellState.audioDiagnosticsUpdatedHandler != null) ui.ShellState.audioOutput.DiagnosticsUpdated -= ui.ShellState.audioDiagnosticsUpdatedHandler;
            if (ui.ShellState.proAudioDiagnosticsUpdatedHandler != null) ui.ShellState.audioOutput.ProAudioDiagnosticsUpdated -= ui.ShellState.proAudioDiagnosticsUpdatedHandler;
        }
        if (ui.ShellState.usbProAudioManager != null && ui.ShellState.usbDeviceStateChangedHandler != null) {
            ui.ShellState.usbProAudioManager.DeviceStateChanged -= ui.ShellState.usbDeviceStateChangedHandler;
        }
        if (ui.ShellState.mediaNotification != null) {
            if (ui.ShellState.mediaPlayRequestedHandler != null) ui.ShellState.mediaNotification.PlayRequested -= ui.ShellState.mediaPlayRequestedHandler;
            if (ui.ShellState.mediaPauseRequestedHandler != null) ui.ShellState.mediaNotification.PauseRequested -= ui.ShellState.mediaPauseRequestedHandler;
            if (ui.ShellState.mediaPlayPauseRequestedHandler != null) ui.ShellState.mediaNotification.PlayPauseRequested -= ui.ShellState.mediaPlayPauseRequestedHandler;
            if (ui.ShellState.mediaStopRequestedHandler != null) ui.ShellState.mediaNotification.StopRequested -= ui.ShellState.mediaStopRequestedHandler;
            if (ui.ShellState.mediaSkipPrevRequestedHandler != null) ui.ShellState.mediaNotification.SkipPreviousRequested -= ui.ShellState.mediaSkipPrevRequestedHandler;
            if (ui.ShellState.mediaSkipNextRequestedHandler != null) ui.ShellState.mediaNotification.SkipNextRequested -= ui.ShellState.mediaSkipNextRequestedHandler;
            if (ui.ShellState.mediaRewind10RequestedHandler != null) ui.ShellState.mediaNotification.Rewind10Requested -= ui.ShellState.mediaRewind10RequestedHandler;
            if (ui.ShellState.mediaForward10RequestedHandler != null) ui.ShellState.mediaNotification.Forward10Requested -= ui.ShellState.mediaForward10RequestedHandler;
            if (ui.ShellState.mediaSeekRequestedHandler != null) ui.ShellState.mediaNotification.SeekRequestedMs -= ui.ShellState.mediaSeekRequestedHandler;
        }
        if (ui.ShellState.audioDeviceProfileManager != null && ui.ShellState.audioDeviceRouteChangedHandler != null) {
            ui.ShellState.audioDeviceProfileManager.ActiveDeviceChanged -= ui.ShellState.audioDeviceRouteChangedHandler;
        }
        if (ui.ShellState.headTrackingManager != null && ui.ShellState.headTrackingStatusChangedHandler != null) {
            ui.ShellState.headTrackingManager.StatusChanged -= ui.ShellState.headTrackingStatusChangedHandler;
        }
        if (ui.ShellState.playbackStateManager != null) {
            if (ui.ShellState.externalPlaybackStateChangedHandler != null) ui.ShellState.playbackStateManager.ExternalPlaybackStateChanged -= ui.ShellState.externalPlaybackStateChangedHandler;
            if (ui.ShellState.retainedMediaSwappedHandler != null) ui.ShellState.playbackStateManager.RetainedMediaSwapped -= ui.ShellState.retainedMediaSwappedHandler;
        }
    }

    public sealed class PlaybackServiceConnection(MainActivity activity) : Java.Lang.Object, IServiceConnection {
        readonly WeakReference<MainActivity> activityRef = new(activity);

        public void OnServiceConnected(ComponentName name, IBinder service) {
            if (activityRef.TryGetTarget(out MainActivity target) && target.Ui != null && !target.Ui.ShellState.uiDestroyed) {
                target.Ui.ShellState.playbackServiceBound = service is CavernizePlaybackService.CavernizePlaybackBinder;
            }
        }

        public void OnServiceDisconnected(ComponentName name) {
            if (activityRef.TryGetTarget(out MainActivity target) && target.Ui != null) {
                target.Ui.ShellState.playbackServiceBound = false;
            }
        }
    }
}
