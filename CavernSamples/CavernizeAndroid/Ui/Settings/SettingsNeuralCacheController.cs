using System.Globalization;

using Android.Content;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages neural disk/runtime diagnostics snapshots, track cache sizing and browser modal,
/// Settings Neural UI synchronization, and LGSR telemetry refresh.
/// </summary>
public sealed class SettingsNeuralCacheController {
    static int preUiDiagSyncGen;

    readonly MainUiContext ui;

    internal bool hasCachedNeuralDiskSnapshot;
    internal bool cachedNeuralRuntimeInstalled;
    internal int cachedNeuralModelCount;
    internal long cachedNeuralModelsAndRuntimeBytes;
    internal NeuralTrackCacheStats cachedNeuralTrackStats;
    internal int neuralDiagSyncGen;
    internal int neuralUiRefreshGen;
    internal int lastLgsrUiHash;
    internal bool hasLgsrUiHash;

    /// <summary>Initializes a new <see cref="SettingsNeuralCacheController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsNeuralCacheController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    AndroidStrings S => ui.S;

    SettingsNeuralController NeuralCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsNeuralController(ui));

    public bool HasCachedNeuralDiskSnapshot => hasCachedNeuralDiskSnapshot;
    public int CachedNeuralModelCount => cachedNeuralModelCount;
    public long CachedNeuralModelsAndRuntimeBytes => cachedNeuralModelsAndRuntimeBytes;
    public NeuralTrackCacheStats CachedNeuralTrackStats => cachedNeuralTrackStats;

    public bool IsNeuralUiAlive() => ui.IsUiAlive;

    public static bool IsHostNeuralUiAlive(MainActivity host) =>
        host?.Ui != null && host.Ui.IsUiAlive;

    public static int ResolveNeuralTrackCachePresetIndex(int maxMb) {
        int bestIdx = 1;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb.Length; i++) {
            int diff = Math.Abs(maxMb - CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb[i]);
            if (diff < bestDiff) {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public static void SyncSelector(OneUiInlineSelector sel, int raw, int max) {
        if (sel == null) return;
        int idx = Math.Clamp(raw, 0, max);
        if (sel.SelectedIndex != idx) sel.SetSelection(idx, notify: false);
    }

    public static void SyncSwitch(Switch sw, bool value) {
        if (sw != null && sw.Checked != value) sw.Checked = value;
    }

    public void ApplyNeuralTrackCacheMaxMb(int mb, Action onCompleted = null) {
        int clamped = Math.Clamp(mb, 256, 4096);
        store.NeuralTrackCacheMaxMb = clamped;
        long maxBytes = (long)clamped * 1024L * 1024L;
        _ = Task.Run(() => {
            ui.NeuralTrackCache?.EvictToLimit(maxBytes);
            if (!IsNeuralUiAlive()) return;
            ui.RunOnUiThreadSafe(() => {
                if (!IsNeuralUiAlive()) return;
                SyncNeuralRuntimeDiagnostics();
                RefreshNeuralAudioUi();
                ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
                onCompleted?.Invoke();
            });
        });
    }

    public void SyncNeuralRuntimeDiagnostics() => SyncNeuralRuntimeDiagnostics(Host, ui);

    internal static void SyncNeuralRuntimeDiagnostics(MainActivity host, MainUiContext uiCtx) {
        if (host == null) return;
        SettingsNeuralCacheController ctrl = uiCtx?.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(uiCtx));
        int seq = ctrl != null ? Interlocked.Increment(ref ctrl.neuralDiagSyncGen) : Interlocked.Increment(ref preUiDiagSyncGen);
        Context appCtx = uiCtx?.AppContext ?? host.ApplicationContext ?? host;
        AppSettingsStore hostStore = uiCtx?.Store ?? host.Ui.ShellState.store;
        var cfg = hostStore?.BuildNeuralAudioConfig();
        string installedRtVer = hostStore?.InstalledOnnxRuntimeVersion ?? "";
        int providerIdx = hostStore?.NeuralProviderIndex ?? 0;
        NativeOnnxRuntimeBridge runtime = uiCtx?.NeuralRuntime ?? host.Ui.ShellState.neuralRuntime;
        NeuralTrackCacheService trackCache = uiCtx?.NeuralTrackCache ?? host.Ui.ShellState.neuralTrackCache;
        NeuralPipelineOrchestrator orchestrator = uiCtx?.NeuralOrchestrator ?? host.Ui.ShellState.neuralOrchestrator;
        _ = Task.Run(() => {
            bool installed = OnnxRuntimeInstallerService.IsRuntimeInstalled(appCtx);
            bool qnn = OnnxRuntimeInstallerService.IsQnnAvailableOnDisk(appCtx) &&
                       OnnxRuntimeInstallerService.IsQualcommSnapdragonDevice();
            int modelCount = OnnxRuntimeInstallerService.GetInstalledModelIds(appCtx).Count;
            long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
            var cacheStats = trackCache?.GetStats() ?? default;
            string planSummary = orchestrator != null && cfg != null
                ? orchestrator.BuildPlan(NeuralPipelineGoal.StemSeparation, cfg).Summary
                : string.Empty;
            var prefEp = (NeuralExecutionProvider)Math.Clamp(providerIdx, 0, 4);
            string epName = !installed
                ? "Not Installed"
                : (runtime != null ? runtime.DescribeEffectiveProvider(prefEp) : "CPU (ARM64 KleidiAI)");
            bool qnnActive = qnn && (runtime == null || runtime.SupportsQnnHtp);
            bool stale = ctrl != null
                ? Volatile.Read(ref ctrl.neuralDiagSyncGen) != seq
                : Volatile.Read(ref preUiDiagSyncGen) != seq;
            if (!IsHostNeuralUiAlive(host) || stale) return;
            host.RunOnUiThread(() => {
                if (!IsHostNeuralUiAlive(host)) return;
                SettingsNeuralCacheController targetCtrl = ctrl ?? host.Ui?.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(host.Ui));
                bool uiStale = ctrl != null
                    ? Volatile.Read(ref ctrl.neuralDiagSyncGen) != seq
                    : Volatile.Read(ref preUiDiagSyncGen) != seq || (targetCtrl != null && Volatile.Read(ref targetCtrl.neuralDiagSyncGen) != 0);
                if (uiStale) return;
                if (targetCtrl != null) {
                    targetCtrl.ApplyDiagnosticsSnapshot(installed, installedRtVer, epName, qnnActive, modelCount, totalBytes, cacheStats, planSummary);
                } else {
                    host.Ui.ShellState.playerEngine?.NeuralStage.UpdateRuntimeDiagnostics(
                        installed, installedRtVer, epName, qnnActive, modelCount, totalBytes,
                        trackCacheEntryCount: cacheStats.EntryCount,
                        trackCacheSizeBytes: cacheStats.TotalBytes,
                        orchestrationSummary: planSummary);
                    if (host.Ui.ShellState.playerEngine != null) {
                        host.Ui.ShellState.playerEngine.SceneHub.NeuralDiagnostics = host.Ui.ShellState.playerEngine.NeuralStage.BuildDiagnosticsSnapshot();
                    }
                }
            });
        });
    }

    internal void ApplyDiagnosticsSnapshot(
        bool installed,
        string installedRtVer,
        string epName,
        bool qnnActive,
        int modelCount,
        long totalBytes,
        NeuralTrackCacheStats cacheStats,
        string planSummary) {
        cachedNeuralRuntimeInstalled = installed;
        cachedNeuralModelCount = modelCount;
        cachedNeuralModelsAndRuntimeBytes = totalBytes;
        cachedNeuralTrackStats = cacheStats;
        hasCachedNeuralDiskSnapshot = true;
        ui.PlayerEngine?.NeuralStage.UpdateRuntimeDiagnostics(
            installed, installedRtVer, epName, qnnActive, modelCount, totalBytes,
            trackCacheEntryCount: cacheStats.EntryCount,
            trackCacheSizeBytes: cacheStats.TotalBytes,
            orchestrationSummary: planSummary);
        if (ui.PlayerEngine != null) {
            ui.PlayerEngine.SceneHub.NeuralDiagnostics = ui.PlayerEngine.NeuralStage.BuildDiagnosticsSnapshot();
        }
        UpdateNeuralDiskViews(installed, modelCount, totalBytes, cacheStats);
    }

    public void ApplyAndRefreshNeuralAudio() {
        _ = ui.PlayerEngine?.ApplyNeuralConfigAsync(store.BuildNeuralAudioConfig());
        SyncNeuralRuntimeDiagnostics();
        RefreshNeuralAudioUi();
    }

    public void UpdateNeuralDiskViews(bool installed, int modelCount, long totalBytes, NeuralTrackCacheStats cacheStats) {
        if (!IsNeuralUiAlive()) return;
        double cacheMb = totalBytes / (1024.0 * 1024.0);
        string epName = ui.PlayerEngine?.NeuralDiagnostics.ActiveProviderName ?? (installed ? "CPU (ARM64 KleidiAI)" : "Not Installed");
        if (ui.SettingsRefs.neuralModelsBtn != null) ui.SettingsRefs.neuralModelsBtn.Text = string.Format(S["NeuralModelsBtn"], modelCount);
        if (ui.SettingsRefs.neuralRuntimeStatusText != null && store != null) {
            if (!installed) {
                ui.SettingsRefs.neuralRuntimeStatusText.Text = S["NeuralRuntimeNotInstalled"];
                ui.SettingsRefs.neuralRuntimeStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                string ver = string.IsNullOrEmpty(store.InstalledOnnxRuntimeVersion) ? "local" : "v" + store.InstalledOnnxRuntimeVersion;
                ui.SettingsRefs.neuralRuntimeStatusText.Text = string.Format(S["NeuralRuntimeInstalled"], ver, epName, modelCount, cacheMb);
                ui.SettingsRefs.neuralRuntimeStatusText.SetTextColor(OneUiTheme.IconSystemInfo);
            }
        }
        if (ui.SettingsRefs.neuralPlanSummaryText != null) {
            string summary = ui.PlayerEngine?.NeuralDiagnostics.OrchestrationSummary ?? "";
            double trackCacheMb = cacheStats.TotalBytes / (1024.0 * 1024.0);
            string planLine = !string.IsNullOrEmpty(summary) ? string.Format(S["NeuralPlanPreviewFmt"], summary) : "";
            string cacheSuffix = cacheStats.EntryCount > 0 ? $" · {cacheStats.EntryCount} ({trackCacheMb:0.0} MB)" : "";
            ui.SettingsRefs.neuralPlanSummaryText.Text = planLine + cacheSuffix;
            ui.SettingsRefs.neuralPlanSummaryText.Visibility = string.IsNullOrEmpty(ui.SettingsRefs.neuralPlanSummaryText.Text) ? ViewStates.Gone : ViewStates.Visible;
        }
        if (ui.SettingsRefs.neuralTrackCacheSavingsText != null && store != null) {
            double diskMb = cacheStats.TotalBytes / (1024.0 * 1024.0);
            double rawMb = cacheStats.TotalUncompressedBytes / (1024.0 * 1024.0);
            double savedPct = cacheStats.TotalUncompressedBytes > cacheStats.TotalBytes && cacheStats.TotalUncompressedBytes > 0
                ? Math.Clamp((1.0 - (cacheStats.TotalBytes / (double)cacheStats.TotalUncompressedBytes)) * 100.0, 0.0, 99.0)
                : 0.0;
            ui.SettingsRefs.neuralTrackCacheSavingsText.Text = cacheStats.EntryCount > 0
                ? string.Format(S["NeuralTrackCacheSavingsFmt"], cacheStats.EntryCount, diskMb, savedPct, rawMb)
                : S["NeuralTrackCacheEmptySummary"];
            ui.SettingsRefs.neuralTrackCacheSavingsText.SetTextColor(cacheStats.EntryCount > 0 ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
        }
    }

    public void RefreshNeuralDiskUiSnapshotAsync() {
        if (!IsNeuralUiAlive()) return;
        int seq = Interlocked.Increment(ref neuralUiRefreshGen);
        Context appCtx = ui.AppContext;
        TextView socStatusView = NeuralCtrl?.neuralSocCacheStatusText;
        bool needQnnStatus = socStatusView != null;
        _ = Task.Run(() => {
            bool installed = OnnxRuntimeInstallerService.IsRuntimeInstalled(appCtx);
            int modelCount = OnnxRuntimeInstallerService.BuildCatalogSnapshot(appCtx).InstalledModelCount;
            long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
            var cacheStats = ui.NeuralTrackCache?.GetStats() ?? default;
            string socLine = null;
            if (needQnnStatus) {
                QnnHardwareCapabilitySnapshot cap = OnnxQnnContextCacheManager.ProbeDeviceQnnCapabilities(appCtx);
                (int files, long bytes) = OnnxQnnContextCacheManager.GetCacheStats(appCtx);
                socLine = string.Format(CultureInfo.InvariantCulture, S["NeuralQnnCacheStatusFmt"], cap.Summary, files, bytes / (1024.0 * 1024.0));
            }
            if (!IsNeuralUiAlive() || Volatile.Read(ref neuralUiRefreshGen) != seq) return;
            ui.RunOnUiThreadSafe(() => {
                if (!IsNeuralUiAlive() || Volatile.Read(ref neuralUiRefreshGen) != seq) return;
                cachedNeuralRuntimeInstalled = installed;
                cachedNeuralModelCount = modelCount;
                cachedNeuralModelsAndRuntimeBytes = totalBytes;
                cachedNeuralTrackStats = cacheStats;
                hasCachedNeuralDiskSnapshot = true;
                UpdateNeuralDiskViews(installed, modelCount, totalBytes, cacheStats);
                string aiSummary = ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText();
                if (ui.SettingsRefs.neuralModelPickerBtn != null) {
                    ui.SettingsRefs.neuralModelPickerBtn.Text = aiSummary;
                }
                if (ui.Export.Studio.AiModelPickerBtn != null) {
                    ui.Export.Studio.AiModelPickerBtn.Text = aiSummary;
                }
                if (!ui.Shell.SpatialCoord.IsCoordinatorUpdating) {
                    ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
                    ui.Sound.Hub.RefreshSoundHubCardsUi();
                    if (ui.Settings.HubNav.ActiveSettingsCategory == 2) ui.Settings.HubNav.RefreshSettingsHubVisibility();
                    ui.Sound.Room3D.RefreshNeuralPrepUi();
                    ui.Export.ConverterTab.RefreshStudioReadinessUi();
                }
                if (socLine != null && NeuralCtrl?.neuralSocCacheStatusText != null) NeuralCtrl.neuralSocCacheStatusText.Text = socLine;
            });
        });
    }

    public void RefreshNeuralAudioUi() {
        if (!IsNeuralUiAlive()) return;
        SettingsNeuralController neural = NeuralCtrl;
        if (neural?.neuralCacheDetailsSection != null && store != null) {
            neural.neuralCacheDetailsSection.Visibility = store.NeuralTrackCacheEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (neural?.karaokeDetailsSection != null && store != null) {
            neural.karaokeDetailsSection.Visibility = store.SpatialKaraokeEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.SettingsRefs.mvsepConfigBtn != null && store != null) {
            bool showMvsep = store.NeuralExecutionBackendIndex != 1;
            ui.SettingsRefs.mvsepConfigBtn.Visibility = showMvsep ? ViewStates.Visible : ViewStates.Gone;
            if (ui.SettingsRefs.mvsepStatusText != null) ui.SettingsRefs.mvsepStatusText.Visibility = showMvsep ? ViewStates.Visible : ViewStates.Gone;
        }
        var snapDiag = ui.PlayerEngine?.NeuralDiagnostics ?? default;
        bool installedFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralRuntimeInstalled : snapDiag.IsRuntimeInstalled;
        int modelCountFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralModelCount : snapDiag.InstalledModelCount;
        long bytesFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralModelsAndRuntimeBytes : snapDiag.CacheSizeBytes;
        UpdateNeuralDiskViews(installedFallback, modelCountFallback, bytesFallback, cachedNeuralTrackStats);
        RefreshNeuralDiskUiSnapshotAsync();

        if (ui.SettingsRefs.mvsepStatusText != null && store != null) {
            bool hasToken = !string.IsNullOrWhiteSpace(store.MvsepApiToken);
            var preset = MvsepAlgorithmPreset.FindOrDefault(store.MvsepPresetId);
            ui.SettingsRefs.mvsepStatusText.Text = hasToken
                ? string.Format(S["MvsepStatusConfiguredFmt"], MvsepCloudClient.MaskToken(store.MvsepApiToken), preset.DisplayName)
                : S["MvsepStatusUnconfigured"];
            ui.SettingsRefs.mvsepStatusText.SetTextColor(hasToken ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
        }
        if (store != null) {
            SyncSelector(ui.SettingsRefs.neuralTrackCacheCapSelector, ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb), 4);
            SyncSelector(ui.SettingsRefs.neuralProviderSelector, store.NeuralProviderIndex, 4);
            SyncSelector(neural?.neuralQuantModeSelector, store.NeuralQuantizationModeIndex, 3);
            SyncSwitch(neural?.neuralQnnCtxCacheSwitch, store.NeuralQnnContextCacheEnabled);
            SyncSelector(ui.SettingsRefs.neuralExecBackendSelector, store.NeuralExecutionBackendIndex, 2);
            SyncSelector(ui.SettingsRefs.neuralComputeBudgetSelector, store.AiComputeBudgetTier, 2);
            SyncSelector(ui.SettingsRefs.neuralOrchestrationSelector, store.NeuralOrchestrationModeIndex, 1);
            SyncSelector(ui.SettingsRefs.neuralStudioBundleSelector, store.NeuralStudioBundleIndex, 4);
            SyncSwitch(ui.SettingsRefs.neuralTrackCacheEnabledSwitch, store.NeuralTrackCacheEnabled);
            SyncSelector(ui.SettingsRefs.neuralTrackCacheCompSelector, store.NeuralTrackCacheCompressionIndex, 2);
            CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.neuralOverlapBar, store.NeuralOverlapFactor, 2, 8, "x");
            SyncSwitch(ui.SettingsRefs.neuralTtaSwitch, store.NeuralTtaEnabled);
            SyncSelector(ui.SettingsRefs.neuralEnsembleSelector, store.NeuralEnsembleModeIndex, 2);
            SyncSwitch(ui.SettingsRefs.neuralPhaseFixSwitch, store.NeuralPhaseFixEnabled);
            SyncSwitch(ui.SettingsRefs.neuralConservationSwitch, store.NeuralEnergyConservation);
            SyncSwitch(ui.SettingsRefs.spatialKaraokeSwitch, store.SpatialKaraokeEnabled);
            CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.karaokeVocalLevelBar, (int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100, "%");
            SyncSwitch(ui.SettingsRefs.karaokePreserveBackingSwitch, store.KaraokePreserveBackingVocals);
            SyncSwitch(ui.SettingsRefs.karaokeLosslessTwinSwitch, store.UseLosslessTwinForKaraoke);
            SyncSelector(ui.SettingsRefs.neuralUpmixModeSelector, store.NeuralSpatialUpmixModeIndex, 2);
        }
        if (ui.SettingsRefs.neuralModelPickerBtn != null) ui.SettingsRefs.neuralModelPickerBtn.Text = ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText();
        if (!ui.Shell.SpatialCoord.IsCoordinatorUpdating) {
            ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
            if (ui.Settings.HubNav.ActiveSettingsCategory == 2) ui.Settings.HubNav.RefreshSettingsHubVisibility();
        }
    }

    // Slot 2C: Lossless-Guided Atmos Restoration (LGSR, W09) Helpers
    public void ApplyAndRefreshLgsr(bool rescanTwin) {
        ui.PlayerEngine?.ApplyLgsrConfig(store.BuildLgsrConfig());
        if (rescanTwin) {
            CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
            if (active != null) {
                ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(active, forceRescan: true);
                return;
            }
        }
        RefreshLgsrUi();
    }

    public void RefreshLgsrUi() {
        if (!IsNeuralUiAlive()) return;
        LinearLayout lgsrDetailsSection = NeuralCtrl?.lgsrDetailsSection;
        if (lgsrDetailsSection != null && store != null) {
            ViewStates wantVis = store.LgsrEnabled ? ViewStates.Visible : ViewStates.Gone;
            if (lgsrDetailsSection.Visibility != wantVis) {
                lgsrDetailsSection.Visibility = wantVis;
            }
        }
        if (ui.SettingsRefs.lgsrStatusText == null) {
            return;
        }
        LgsrDiagnostics diag = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool byp = ui.PlayerEngine?.LgsrBypassed ?? false;
        int curHash = HashCode.Combine(
            store != null ? HashCode.Combine(
                store.LgsrEnabled, store.LgsrAutoDiscoverTwin, (int)Math.Round(store.LgsrFusionStrength * 100f),
                store.LgsrDynamicEnvelopeLock, store.LgsrClippingGuard, store.LgsrBitstreamGuide,
                store.LgsrRejectFakeLossless, store.LgsrTier3ResidualCleanup) : 0,
            diag.State,
            byp,
            diag.TwinFileName ?? "",
            diag.TwinFormatSummary ?? "",
            (int)Math.Round(diag.SyncOffsetMs * 10.0),
            (int)Math.Round(diag.AverageCoherence * 100f),
            HashCode.Combine((int)Math.Round(diag.DriftPpm * 10.0), (int)diag.CouplingStartHz, (int)diag.SpxStartHz));
        if (hasLgsrUiHash && curHash == lastLgsrUiHash) {
            return;
        }
        hasLgsrUiHash = true;
        lastLgsrUiHash = curHash;
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "lgsr",
                "LGSR",
                $"state={diag.State} bypassed={byp} offsetMs={diag.SyncOffsetMs:0.00} coh={diag.AverageCoherence:0.00} driftPpm={diag.DriftPpm:0.0} cplHz={diag.CouplingStartHz:0} spxHz={diag.SpxStartHz:0}");
        }

        if (store != null) {
            if (ui.SettingsRefs.lgsrEnabledSwitch != null && ui.SettingsRefs.lgsrEnabledSwitch.Checked != store.LgsrEnabled) {
                ui.SettingsRefs.lgsrEnabledSwitch.Checked = store.LgsrEnabled;
            }
            if (ui.SettingsRefs.lgsrAutoDiscoverSwitch != null && ui.SettingsRefs.lgsrAutoDiscoverSwitch.Checked != store.LgsrAutoDiscoverTwin) {
                ui.SettingsRefs.lgsrAutoDiscoverSwitch.Checked = store.LgsrAutoDiscoverTwin;
            }
            CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.lgsrFusionBar, (int)Math.Round(store.LgsrFusionStrength * 100f), 0, 100, "%");
            if (ui.SettingsRefs.lgsrEnvelopeLockSwitch != null && ui.SettingsRefs.lgsrEnvelopeLockSwitch.Checked != store.LgsrDynamicEnvelopeLock) {
                ui.SettingsRefs.lgsrEnvelopeLockSwitch.Checked = store.LgsrDynamicEnvelopeLock;
            }
            if (ui.SettingsRefs.lgsrClippingGuardSwitch != null && ui.SettingsRefs.lgsrClippingGuardSwitch.Checked != store.LgsrClippingGuard) {
                ui.SettingsRefs.lgsrClippingGuardSwitch.Checked = store.LgsrClippingGuard;
            }
            if (ui.SettingsRefs.lgsrBitstreamGuideSwitch != null && ui.SettingsRefs.lgsrBitstreamGuideSwitch.Checked != store.LgsrBitstreamGuide) {
                ui.SettingsRefs.lgsrBitstreamGuideSwitch.Checked = store.LgsrBitstreamGuide;
            }
            if (ui.SettingsRefs.lgsrRejectFakeSwitch != null && ui.SettingsRefs.lgsrRejectFakeSwitch.Checked != store.LgsrRejectFakeLossless) {
                ui.SettingsRefs.lgsrRejectFakeSwitch.Checked = store.LgsrRejectFakeLossless;
            }
            if (ui.SettingsRefs.lgsrTier3CleanupSwitch != null && ui.SettingsRefs.lgsrTier3CleanupSwitch.Checked != store.LgsrTier3ResidualCleanup) {
                ui.SettingsRefs.lgsrTier3CleanupSwitch.Checked = store.LgsrTier3ResidualCleanup;
            }
        }
        switch (diag.State) {
            case LosslessTwinVerificationState.Synced: {
                string fmt = string.IsNullOrEmpty(diag.TwinFormatSummary) ? "FLAC" : diag.TwinFormatSummary;
                string twin = string.IsNullOrEmpty(diag.TwinFileName) ? "Lossless Twin" : diag.TwinFileName;
                ui.SettingsRefs.lgsrStatusText.Text = string.Format(
                    S["LgsrStatusSynced"],
                    fmt,
                    twin,
                    diag.SyncOffsetMs,
                    diag.DriftPpm,
                    diag.AverageCoherence * 100f,
                    diag.CouplingStartHz / 1000f,
                    diag.SpxStartHz / 1000f);
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.IconSystemInfo);
                break;
            }
            case LosslessTwinVerificationState.Searching:
                ui.SettingsRefs.lgsrStatusText.Text = S["LgsrStatusSearching"];
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.Primary);
                break;
            case LosslessTwinVerificationState.BypassedAlreadyLossless:
                ui.SettingsRefs.lgsrStatusText.Text = S["LgsrStatusBypassedLossless"];
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
            case LosslessTwinVerificationState.BypassedFakeLossless:
                ui.SettingsRefs.lgsrStatusText.Text = S["LgsrStatusBypassedFake"];
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.PeachText);
                break;
            case LosslessTwinVerificationState.BypassedLowConfidence:
                ui.SettingsRefs.lgsrStatusText.Text = S["LgsrStatusBypassedLowConf"];
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
            default:
                ui.SettingsRefs.lgsrStatusText.Text = S["LgsrStatusNone"];
                ui.SettingsRefs.lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
        }
        if (ui.SettingsRefs.lgsrAbBypassBtn != null) {
            bool synced = diag.State == LosslessTwinVerificationState.Synced;
            ui.SettingsRefs.lgsrAbBypassBtn.Text = $"{S["LgsrAbToggleBtn"]}: {(byp ? "OFF" : "ON")}";
            ui.SettingsRefs.lgsrAbBypassBtn.Background = synced
                ? (byp
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 68), 14f, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 165), 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 68), 14f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 165), 1f))
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        }
        ui.Music.NowPlaying.UpdateSpatialBadgePillVisuals();
        ui.Export.ConverterTab.RefreshStudioW12ContextUi();
    }

    public string FormatTrackCacheSummary(NeuralTrackCacheStats stats) {
        double diskMb = stats.TotalBytes / (1024.0 * 1024.0);
        double rawMb = stats.TotalUncompressedBytes / (1024.0 * 1024.0);
        double savedPct = stats.TotalUncompressedBytes > stats.TotalBytes && stats.TotalUncompressedBytes > 0
            ? Math.Clamp((1.0 - (stats.TotalBytes / (double)stats.TotalUncompressedBytes)) * 100.0, 0.0, 99.0)
            : 0.0;
        return stats.EntryCount > 0
            ? string.Format(S["NeuralCacheBrowserSummaryFmt"], stats.EntryCount, diskMb, store.NeuralTrackCacheMaxMb, savedPct, rawMb)
            : S["NeuralTrackCacheEmptySummary"];
    }

    public void RunNeuralDiskMutation(Action diskWork, Action onBeforeRefresh = null, Action onAfterRefresh = null) {
        _ = Task.Run(() => {
            diskWork();
            if (!IsNeuralUiAlive()) return;
            ui.RunOnUiThreadSafe(() => {
                if (!IsNeuralUiAlive()) return;
                onBeforeRefresh?.Invoke();
                SyncNeuralRuntimeDiagnostics();
                RefreshNeuralAudioUi();
                onAfterRefresh?.Invoke();
            });
        });
    }
}
