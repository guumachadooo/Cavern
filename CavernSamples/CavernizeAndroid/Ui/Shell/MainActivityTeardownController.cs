using Android.Content;
using Android.OS;

using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Ui.Media;
using CavernizeAndroid.Ui.Music;
using CavernizeAndroid.Ui.Settings;
using CavernizeAndroid.Ui.Sound;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages <see cref="MainActivity"/> lifecycle callbacks (memory trim, configuration changes,
/// instance state save, resume/pause/stop/new-intent) and full teardown preserving active FGS audio.
/// </summary>
public sealed class MainActivityTeardownController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MainActivityTeardownController"/> bound to <paramref name="ui"/>.</summary>
    public MainActivityTeardownController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;

    /// <summary>Releases caches and triggers optimized GC under Android memory pressure.</summary>
    public void OnTrimMemory(TrimMemory level) {
        if (level >= TrimMemory.RunningLow || level == TrimMemory.UiHidden) {
            MediaLibraryService.InvalidateThumbCache();
        }
        if (level >= TrimMemory.RunningLow) {
            ui.Neural.ClearSessionLosslessTwinCacheSafe(disposeActive: false);
            GC.Collect(1, GCCollectionMode.Optimized);
        }
        if ((int)level >= 10) {
            AppLogger.LogMemorySnapshot(Host, $"OnTrimMemory({level})");
        }
    }

    /// <summary>Releases thumbnail and lossless twin caches when the system signals critically low memory.</summary>
    public void OnLowMemory() {
        MediaLibraryService.InvalidateThumbCache();
        ui.Neural.ClearSessionLosslessTwinCacheSafe(disposeActive: false);
    }

    /// <summary>Refreshes One UI 9 dynamic palette, window insets, and tab pill positioning on configuration changes.</summary>
    public void OnConfigurationChanged(Android.Content.Res.Configuration newConfig) {
        OneUiTheme.Initialize(Host);
        ui.Shell.InsetsBack.ApplyCurrentWindowInsetsPadding();
        ui.Shell.Navigation.PositionTabIndicator(animate: false);
    }

    /// <summary>Saves active tab, details expansion, and bounded track path into <paramref name="outState"/>.</summary>
    public void OnSaveInstanceState(Bundle outState) {
        if (outState == null) {
            return;
        }
        MainActivity host = Host;
        outState.PutInt("cavern_active_tab", ui.ShellState.activeTab);
        outState.PutBoolean("cavern_file_details_expanded", ui.ShellState.fileDetailsExpanded);
        string lastPath = host.LoadedFile?.Path ?? "";
        if (lastPath.Length > 512) {
            lastPath = lastPath[..512];
        }
        outState.PutString("cavern_last_track_path", lastPath);
    }

    /// <summary>Resumes telemetry, bridge, volume sync, playback UI, and deferred APK installation.</summary>
    public void OnResume() {
        MainActivity host = Host;
        ui.ShellState.isActivityResumed = true;
        ui.Sound.Transport.ResumeTelemetryTimer();
        ui.ShellState.floatingRecorderOverlay?.OnActivityResumed();
        LiveDiagnosticBridgeService.StartDirectAgentBridge(host, ui.ShellState.store);
        ui.Music.VolumeSub.SyncUiFromSystemMediaVolume(updateEngine: true);
        if (ui.Shell.Events.IsActiveUiOwner() && ui.ShellState.playerEngine != null) {
            double heardSec = ui.ShellState.playerEngine.HeardSeconds;
            ui.Sound.Transport.SyncPlaybackUi(ui.ShellState.playerEngine.IsPlaying, heardSec, ui.ShellState.playerEngine.TotalSeconds);
            ui.Music.Core.MusicVideoStage?.SyncPlaybackState(ui.ShellState.playerEngine.IsPlaying, ui.ShellState.playerEngine.CurrentSeconds);
        }
        if (!string.IsNullOrEmpty(ui.ShellState.pendingInstallApkPath) &&
            File.Exists(ui.ShellState.pendingInstallApkPath) &&
            AppUpdateService.CanInstallPackages(host)) {
            string path = ui.ShellState.pendingInstallApkPath;
            ui.ShellState.pendingInstallApkPath = null;
            AppUpdateService.LaunchInstaller(host, path);
        }
    }

    /// <summary>Pauses telemetry and floating recorder overlay updates when the activity leaves foreground.</summary>
    public void OnPause() {
        MainActivity host = Host;
        ui.ShellState.isActivityResumed = false;
        ui.Sound.Transport.PauseTelemetryTimer();
        ui.ShellState.floatingRecorderOverlay?.OnActivityPaused();
    }

    /// <summary>Persists retained media state to the foreground playback service on activity stop.</summary>
    public void OnStop() {
        ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
    }

    /// <summary>Forwards incoming single-task intents to media/URI intent handling.</summary>
    public void OnNewIntent(Intent intent) {
        if (intent != null) {
            ui.Shell.Permissions.HandleIncomingIntent(intent);
        }
    }

    /// <summary>Executes the full activity teardown sequence while preserving foreground-service playback when active.</summary>
    public void OnDestroy() {
        MainActivity host = Host;
        bool preserveAudio = ui.ShellState.playbackStateManager != null && ui.ShellState.playbackStateManager.ShouldPreserveEngineOnActivityDestroy;
        bool ownsSharedSession = ui.ShellState.playbackStateManager == null || ui.ShellState.playbackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken);
        ui.ShellState.uiDestroyed = true;
        ui.State.UiDestroyed = true;
        try { ui.ShellState.uiTeardownCts?.Cancel(); } catch { }
        ui.Controllers?.Get<MainEventWiringController>()?.DetachManagedComponentEventHandlers();
        ui.Controllers?.Get<RoomTransportAndTelemetryController>()?.PauseTelemetryTimer();
        ui.ShellState.floatingRecorderOverlay?.DetachSync();
        ui.ShellState.floatingRecorderOverlay?.Dispose();
        ui.ShellState.floatingRecorderOverlay = null;
        OneUiModalDialog.DismissAllActiveDialogs(host);
        ui.Modals?.DismissAllSync();
        ui.Modals?.Dispose();
        MainActivityBootstrapController bootstrap = ui.Controllers?.Get<MainActivityBootstrapController>();
        ui.Controllers?.Get<MediaLoaderController>()?.RecordActiveTrackMeasuredLoudnessIfValid();
        ui.Controllers?.Get<MainTouchAndSystemController>()?.UnregisterSystemVolumeListeners();
        try { ui.ShellState.nextTrackLoudnessCts?.Cancel(); } catch { }
        try { ui.ShellState.nextTrackLoudnessCts?.Dispose(); } catch { }
        ui.ShellState.nextTrackLoudnessCts = null;
        AndroidRuntimeTelemetry.DetachFrameMetrics(host);
        if (bootstrap != null) {
            AppLogger.CriticalEventLogged -= bootstrap.OnCriticalLogEvent;
            LiveDiagnosticBridgeService.StateChanged -= bootstrap.OnLiveBridgeStateChanged;
        }
        ui.Controllers?.Get<SettingsHubNavigationController>()?.DetachOnnxModelCacheWarmedHook();
        if (ownsSharedSession) {
            Cavernize.Logic.External.Truehdd.FallbackTrackExtractor = null;
        }
        LiveDiagnosticBridgeService.UnregisterAppHost(host);
        if (ui.ShellState.playbackServiceConnection != null) {
            CavernizePlaybackService.UnbindSafe(host.ApplicationContext ?? host, ui.ShellState.playbackServiceConnection);
            ui.ShellState.playbackServiceBound = false;
            ui.ShellState.playbackServiceConnection.Dispose();
            ui.ShellState.playbackServiceConnection = null;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && ui.ShellState.isPredictiveBackRegistered && ui.ShellState.predictiveBackCallback != null) {
            try {
                host.OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(ui.ShellState.predictiveBackCallback);
            } catch {
                // Ignore
            }
            ui.ShellState.isPredictiveBackRegistered = false;
        }
        if (!preserveAudio && ownsSharedSession) {
            StopNonPreservedActivityTasks();
        }
        ui.Sound.CancelV42BackgroundTasksSafe();
        try { ui.ShellState.activeCts?.Cancel(); } catch { }
        try { ui.ShellState.activeCts?.Dispose(); } catch { }
        ui.ShellState.activeCts = null;
        CancellationTokenSource oldTruehdCts = Interlocked.Exchange(ref ui.ShellState.truehdPrepareCts, null);
        try { oldTruehdCts?.Cancel(); } catch { }
        try { oldTruehdCts?.Dispose(); } catch { }
        try { ui.ShellState.losslessTwinCts?.Cancel(); } catch { }
        ui.ShellState.losslessTwinCts = null;
        CancellationTokenSource oldPrepCts = Interlocked.Exchange(ref ui.ShellState.neuralPrepCts, null);
        try { oldPrepCts?.Cancel(); } catch { }
        ui.Music.CancelLibraryRenderPumpSafe();
        ui.Neural.ClearSessionLosslessTwinCacheSafe(disposeActive: !preserveAudio && ownsSharedSession);
        if (!preserveAudio && ownsSharedSession) {
            ui.ShellState.activeLosslessTwin = null;
        }
        ui.ShellState.tabIndicatorPill?.Animate()?.Cancel();
        NavigationShellController navCtrl = ui.Controllers?.Get<NavigationShellController>();
        if (navCtrl != null) {
            navCtrl.CancelActiveSwipeSnap();
            Android.Animation.ValueAnimator stripAnim = navCtrl.TabStripAnimator;
            navCtrl.TabStripAnimator = null;
            if (stripAnim != null) {
                try { stripAnim.Cancel(); } catch { }
                try { stripAnim.Dispose(); } catch { }
            }
        } else if (ui.ShellState.tabContainers != null && ui.ShellState.tabContainers.Length > 0) {
            NavigationShellSwipeHost.CancelActiveSnapFor(ui.ShellState.tabContainers[0]);
        }
        ui.MusicRefs.formatPillAnimator?.Cancel();
        ui.MusicRefs.formatPillAnimator?.Dispose();
        ui.Music.ExitVideoFullscreenIfNeededSafe();
        ui.Controllers?.Get<MusicPlayerCoreController>()?.MusicVideoStage?.ReleasePlayer();
        if (!preserveAudio && ownsSharedSession) {
            ui.ShellState.currentMediaMeta?.ArtworkBitmap?.Dispose();
        }
        ui.ShellState.defaultFallbackCover?.Dispose();
        ui.ShellState.neuralRuntime?.Dispose();
        TeardownPlaybackAndBridgeOnDestroy(preserveAudio);
        ui.UiState?.Dispose();
        OnnxRuntimeInstallerService.CleanupTempCache(host);
        ui.ShellState.uiHandler?.RemoveCallbacksAndMessages(null);
        ui?.Controllers?.Dispose();
    }

    /// <summary>Preserves retained engine/service ownership for background FGS playback or disposes audio components.</summary>
    public void TeardownPlaybackAndBridgeOnDestroy(bool preserveAudio) {
        MainActivity host = Host;
        if (preserveAudio) {
            if (ui.ShellState.playbackStateManager != null && ui.ShellState.playbackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken)) {
                ui.Controllers?.Get<MainEventWiringController>()?.SyncRetainedMediaStateToService(forceOverwrite: false);
                ui.ShellState.playbackStateManager.OnActivityDetachedForBackground(ui.ShellState.playbackOwnerToken);
            }
            return;
        }
        ui.Controllers?.Get<MediaVariantSwitchController>()?.CancelPendingVariantSwaps();
        if (ui.ShellState.playbackStateManager != null && !ui.ShellState.playbackStateManager.ReleaseRetainedComponents(ui.ShellState.playbackOwnerToken, ui.ShellState.variantSwapLock)) {
            return;
        }
        ui.ShellState.mediaNotification?.Dispose();
        ui.ShellState.headTrackingManager?.Dispose();
        ui.ShellState.audioDeviceProfileManager?.Dispose();
        ui.ShellState.audioOutput?.Dispose();
        ui.ShellState.usbProAudioManager?.Dispose();
        ui.Media.DrainAndDisposeMediaOnDestroySafe();
    }

    /// <summary>Stops foreground-only bridge, calibration tone, and active operation tasks when audio is not preserved.</summary>
    public void StopNonPreservedActivityTasks() {
        MainActivity host = Host;
        LiveDiagnosticBridgeService.StopDirectAgentBridge();
        if (ui.ShellState.store == null || !ui.ShellState.store.LiveBridgeStandbyEnabled) {
            _ = LiveDiagnosticBridgeService.StopSessionAsync();
        }
        ui.Settings.StopCalibrationTonePlaybackSafe();
    }
}
