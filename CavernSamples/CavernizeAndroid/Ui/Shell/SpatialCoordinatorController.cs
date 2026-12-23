using System.Globalization;

using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern.Virtualizer;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Centralizes <see cref="UiStateCoordinator"/> domain wiring, speaker-vs-headphone BRIR/externalization
/// arbitration, and the unified On-Device/Cloud AI model picker modal.
/// </summary>
public sealed class SpatialCoordinatorController {
    readonly MainUiContext ui;

    bool uiCoordinatorInitialized;
    internal bool RuntimeBrirBypassedForSpeaker;
    int speakerBrirBypassGen;

    /// <summary>Initializes a new <see cref="SpatialCoordinatorController"/> bound to <paramref name="ui"/>.</summary>
    public SpatialCoordinatorController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;
    UiStateCoordinator Coordinator => ui.UiState;
    UiHelpersController Helpers => ui.Controllers.GetOrCreate(() => new UiHelpersController(ui));

    public bool IsCoordinatorUpdating => Coordinator.IsUpdatingFromCoordinator;

    public void InitializeUiCoordinator() {
        MainActivity host = Host;
        Coordinator.SetDispatcher(action => {
            if (ui.ShellState.uiDestroyed) {
                return false;
            }
            Handler handler = ui.ShellState.uiHandler ?? (Looper.MainLooper != null ? new Handler(Looper.MainLooper) : null);
            return handler != null && handler.Post(action);
        }, () => Looper.MainLooper == null || Looper.MyLooper() == Looper.MainLooper);
        Coordinator.ClearSubscriptions();

        Coordinator.Subscribe(UiStateDomain.Volume, () => ui.Music.VolumeSub.SyncUiFromSystemMediaVolume(updateEngine: false), order: 10);
        Coordinator.Subscribe(UiStateDomain.SpatialOutput, () => {
            ui.Settings.Binaural.RefreshBinauralProfileUi();
            ui.Settings.AutoEq.RefreshAutoEqUi();
            ui.Settings.Headphones.RefreshHeadTrackingUi();
            ui.Settings.Externalization.RefreshExternalizationUi();
            ui.Settings.Externalization.RefreshTransauralXtcUi();
            ui.Settings.Spatial.RefreshPersonalizationUi();
            ui.Settings.ProAudio.RefreshProAudioUi();
            ui.Sound.PlayerTab.RefreshBentoTilesUi?.Invoke();
        }, order: 20);
        Coordinator.Subscribe(UiStateDomain.Upmix, () => {
            ui.Settings.Audio.SyncUpmixModeUi();
            ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi();
        }, order: 30);
        Coordinator.Subscribe(UiStateDomain.Neural, () => {
            ui.Settings.NeuralCache.RefreshNeuralAudioUi();
            ui.Sound.Room3D.RefreshNeuralPrepUi();
            ui.Settings.NeuralCache.RefreshLgsrUi();
            ui.Export.ExtractorTab.RefreshExtractAiChainPreviewUi();
        }, order: 40);
        Coordinator.Subscribe(UiStateDomain.Room3D, () => {
            ui.Sound.Transport.RefreshRoomTransportButtons();
            ui.Sound.PlayerTab.RefreshSignalChainBarUi();
            ui.Sound.MixerRows.RefreshFilterButtonsUi();
            ui.Settings.Audio.SyncRoomInvertOrbitUi();
            ui.Sound.MixerRows.RefreshPlayerSourcesList();
            ui.Sound.Room3D.UpdateRoomCanvas();
        }, order: 50);
        Coordinator.Subscribe(UiStateDomain.Playback, () => {
            ui.Music.NowPlaying.RefreshMusicPlayerUi();
            ui.Music.Modals.RefreshMusicPlayerControlsUi();
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
            ui.Music.NowPlaying.RefreshBottomActionBarVisuals();
        }, order: 60);
        Coordinator.Subscribe(UiStateDomain.StudioExport, () => {
            ui.Export.ConverterTab.RefreshConverterTabState();
            ui.Export.ExtractorTab.RefreshExtractorChecklist();
        }, order: 70);
        Coordinator.Subscribe(UiStateDomain.Settings, () => {
            ui.Settings.Loudness.RefreshLoudnessUi();
            ui.Settings.Audio.RefreshSettingsTabButtons();
            ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
            ui.Settings.HubNav.RefreshSettingsHubVisibility();
            Helpers.RefreshSettingsDot();
            ui.Settings.Core.RefreshFFmpegCardUi();
            ui.Settings.Core.RefreshTruehddCardUi();
            ui.Settings.Core.RefreshSettingsUpdateUi();
            ui.Settings.Diagnostics.RefreshLogSummaryLabel();
        }, order: 80);

        uiCoordinatorInitialized = true;
    }

    public void NotifyUiDomainChanged(UiStateDomain domains, bool immediate = false) {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        if (!uiCoordinatorInitialized) {
            InitializeUiCoordinator();
        }
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "state_diff",
                "COORD",
                $"domains={domains} immediate={immediate}");
        }
        Coordinator.NotifyChanged(domains, immediate);
    }

    public bool IsActiveOutputSpeakerRoute() {
        AudioDeviceRouteInfo route = ui.ShellState.audioDeviceProfileManager?.CurrentDevice;
        return route != null && !route.IsHeadphoneRoute;
    }

    public bool IsSpeakerXtcOutputActive() {
        MainActivity host = Host;
        return IsActiveOutputSpeakerRoute() &&
            ((ui.ShellState.store?.TransauralXtcEnabled == true) || (ui.ShellState.playerEngine?.TransauralXtcDiagnostics.IsActive == true));
    }

    public bool ShouldAutoBypassRoomAmbienceForSpeakers() =>
        IsActiveOutputSpeakerRoute() || (ui.ShellState.playerEngine?.TransauralXtcDiagnostics.IsActive == true);

    public PhysicalExternalizationConfig BuildArbitratedExternalizationConfig() {
        AppSettingsStore store = ui.ShellState.store;
        PhysicalExternalizationConfig cfg = store != null
            ? store.BuildExternalizationConfig()
            : PhysicalExternalizationConfig.Default;
        if (ShouldAutoBypassRoomAmbienceForSpeakers() && cfg.IsmRoomEnabled) {
            return new PhysicalExternalizationConfig {
                IsmRoomEnabled = false,
                RoomPreset = cfg.RoomPreset,
                WallMaterial = cfg.WallMaterial,
                ReflectionOrder = cfg.ReflectionOrder,
                ReflectionLevel = cfg.ReflectionLevel,
                NearFieldEnabled = false,
                AirAbsorptionEnabled = cfg.AirAbsorptionEnabled,
                AirTemperatureCelsius = cfg.AirTemperatureCelsius,
                AirRelativeHumidityPct = cfg.AirRelativeHumidityPct
            };
        }
        return cfg;
    }

    void ApplyArbitratedExternalizationConfigOnly() {
        MainActivity host = Host;
        if (ui.ShellState.store == null || ui.ShellState.playerEngine == null) {
            return;
        }
        ui.ShellState.playerEngine.ApplyExternalizationConfig(BuildArbitratedExternalizationConfig());
    }

    public void ApplyArbitratedExternalizationAndBrirBypass() {
        MainActivity host = Host;
        if (ui.ShellState.store == null || ui.ShellState.playerEngine == null) {
            return;
        }
        bool bypassForSpeakers = ShouldAutoBypassRoomAmbienceForSpeakers();
        ApplyArbitratedExternalizationConfigOnly();

        bool brirSelected = BinauralProfileService.IsActiveProfileBrir(ui.ShellState.store);
        if (bypassForSpeakers && brirSelected && !RuntimeBrirBypassedForSpeaker) {
            RuntimeBrirBypassedForSpeaker = true;
            ui.ShellState.playerEngine.SceneHub.IsMeasuredBrirActive = false;
            int myGen = Interlocked.Increment(ref speakerBrirBypassGen);
            _ = Task.Run(() => {
                try {
                    (VirtualChannel[] ch, int sr, float refDist, _, _, _) =
                        BinauralProfileService.LoadBundledProfileForProbe(
                            host,
                            BinauralProfileService.DefaultProfileId,
                            ui.ShellState.store.MinimumPhaseHrir,
                            ui.ShellState.store.BuildPersonalizationConfig());
                    if (ch != null && myGen == Volatile.Read(ref speakerBrirBypassGen) && !ui.ShellState.uiDestroyed) {
                        VirtualizerFilter.Override(ch, sr, refDist);
                        host.RunOnUiThread(() => {
                            if (ui.ShellState.uiDestroyed || !RuntimeBrirBypassedForSpeaker || ui.ShellState.playerEngine == null) {
                                return;
                            }
                            ui.ShellState.playerEngine.SceneHub.IsMeasuredBrirActive = false;
                            ApplyArbitratedExternalizationConfigOnly();
                            NotifyUiDomainChanged(UiStateDomain.SpatialOutput | UiStateDomain.Room3D);
                        });
                    }
                } catch (Exception ex) {
                    AppLogger.Warn($"Speaker BRIR bypass fallback: {ex.Message}");
                }
            });
        } else if (!bypassForSpeakers && RuntimeBrirBypassedForSpeaker) {
            RuntimeBrirBypassedForSpeaker = false;
            int myGen = Interlocked.Increment(ref speakerBrirBypassGen);
            _ = Task.Run(() => {
                try {
                    BinauralProfileService.ApplySavedProfile(host, ui.ShellState.store);
                    if (myGen == Volatile.Read(ref speakerBrirBypassGen) && !ui.ShellState.uiDestroyed) {
                        host.RunOnUiThread(() => {
                            if (ui.ShellState.uiDestroyed || RuntimeBrirBypassedForSpeaker || ui.ShellState.playerEngine == null) {
                                return;
                            }
                            BinauralProfileService.SyncToSceneHub(ui.ShellState.playerEngine.SceneHub, ui.ShellState.store, S);
                            ApplyArbitratedExternalizationConfigOnly();
                            NotifyUiDomainChanged(UiStateDomain.SpatialOutput | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings);
                        });
                    }
                } catch (Exception ex) {
                    AppLogger.Warn($"Headphone BRIR restore: {ex.Message}");
                }
            });
        }
    }

    public void SetHeadphoneVirtualizerState(bool enabled) {
        MainActivity host = Host;
        if (ui.ShellState.store == null || IsCoordinatorUpdating) {
            return;
        }
        ui.ShellState.store.HeadphoneVirtualizer = enabled;
        if (ui.ShellState.playerEngine != null) {
            ui.ShellState.playerEngine.HeadphoneVirtualizer = enabled;
            BinauralProfileService.SyncToSceneHub(ui.ShellState.playerEngine.SceneHub, ui.ShellState.store, S);
        }
        AutoEqService.SyncBinauralModeToEngine(ui.ShellState.store, ui.ShellState.playerEngine);
        ApplyArbitratedExternalizationAndBrirBypass();
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "state_diff",
                "SPATIAL",
                $"headphoneVirtualizer={enabled} speakerRoute={IsActiveOutputSpeakerRoute()}");
        }
        NotifyUiDomainChanged(
            UiStateDomain.SpatialOutput | UiStateDomain.Upmix | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
            immediate: true);
    }

    static string[] GetMvsepPresetStemMap(MvsepAlgorithmPreset preset) {
        if (preset == null) {
            return ["vocals", "instrumental"];
        }
        return preset.Id switch {
            "mvsep_cascade_6stem_karaoke" or "mvsep_ensemble_all_in" =>
                ["lead_vocal", "backing_vocals", "drums", "bass", "guitar", "piano", "other"],
            "mvsep_cascade_roformer124_karaoke" =>
                ["lead_vocal", "backing_vocals", "instrumental"],
            "mvsep_karaoke_lead_back" or "mvsep_karaoke_vocals_only_stage2" =>
                ["lead_vocal", "backing_vocals"],
            "mvsep_bs_roformer_6stem" or "mvsep_demucs4_6stem" =>
                ["drums", "bass", "guitar", "piano", "other", "vocals"],
            "mvsep_ensemble_5stem" =>
                ["drums", "bass", "piano", "other", "vocals"],
            _ => ["vocals", "instrumental"]
        };
    }

    static string TruncateAiPickerLabel(string text) {
        if (string.IsNullOrEmpty(text)) {
            return string.Empty;
        }
        return text.Length <= 28 ? text : text[..27] + "…";
    }

    public string BuildActiveAiPickerSummaryText() {
        MainActivity host = Host;
        AppSettingsStore store = ui.ShellState.store;
        if (store == null) {
            return string.Empty;
        }
        NeuralAudioConfig cfg = store.BuildNeuralAudioConfig();
        if (cfg.ExecutionBackend == NeuralExecutionBackend.MvsepCloud) {
            MvsepAlgorithmPreset preset = MvsepAlgorithmPreset.FindOrDefault(store.MvsepPresetId);
            return TruncateAiPickerLabel($"{S["AiPickerCloudIsolatedTag"]}: {preset.DisplayName}");
        }
        if (cfg.OrchestrationMode == NeuralOrchestrationMode.Manual) {
            NeuralModelCatalogEntry entry =
                OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(host).RegisteredModels
                    .FirstOrDefault(m => string.Equals(m.Id, cfg.ActiveStemModelId, StringComparison.OrdinalIgnoreCase)) ??
                NeuralModelCatalog.FindById(cfg.ActiveStemModelId);
            if (entry != null) {
                return TruncateAiPickerLabel($"{S["AiPickerManualIsolatedTag"]}: {entry.DisplayName}");
            }
        }
        string bundleTag = Math.Clamp(store.NeuralStudioBundleIndex, 0, 4) switch {
            1 => S["StudioBundleVocalEnsemble"],
            2 => S["StudioBundlePureInstrumental"],
            3 => S["StudioBundleFullBand6Stem"],
            4 => S["StudioBundleKaraoke2Stage"],
            _ => S["StudioBundleFastSingle"]
        };
        return TruncateAiPickerLabel($"{S["AiPickerAutoBundleTag"]}: {bundleTag}");
    }

    public void ShowUnifiedAiModelPickerDialog(Action onApplied = null) {
        MainActivity host = Host;
        UiHelpersController helpers = Helpers;
        AppSettingsStore store = ui.ShellState.store;
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        Dialog dialog = null;
        LinearLayout content = new(host) { Orientation = Orientation.Vertical };

        TextView subTv = helpers.Label(S["AiPickerSubtitle"], 11.8f, OneUiTheme.TextSecondary);
        subTv.SetPadding(0, 0, 0, helpers.Dp(8));
        content.AddView(subTv);

        NeuralAudioConfig curCfg = store.BuildNeuralAudioConfig();
        bool isCloudMode = curCfg.ExecutionBackend == NeuralExecutionBackend.MvsepCloud;
        bool isManualMode = curCfg.OrchestrationMode == NeuralOrchestrationMode.Manual;

        TextView modeBadgeTv = helpers.Label(BuildActiveAiPickerSummaryText(), 11.4f, OneUiTheme.PrimaryHigh);
        modeBadgeTv.SetTypeface(null, TypefaceStyle.Bold);
        modeBadgeTv.SetPadding(helpers.Dp(10), helpers.Dp(7), helpers.Dp(10), helpers.Dp(7));
        modeBadgeTv.Background = OneUiTheme.CreateRoundedDrawable(
            host, OneUiTheme.WithAlpha(OneUiTheme.Primary, 36), 12f, OneUiTheme.WithAlpha(OneUiTheme.Primary, 120), 1f);
        content.AddView(modeBadgeTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = helpers.Dp(8)
        });

        if (isCloudMode || isManualMode) {
            Button autoBtn = helpers.PillButton(S["AiPickerReturnAutoBtn"], () => {
                store.NeuralOrchestrationModeIndex = (int)NeuralOrchestrationMode.Auto;
                store.NeuralExecutionBackendIndex = (int)NeuralExecutionBackend.OnDevice;
                ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
                NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.StudioExport | UiStateDomain.Playback | UiStateDomain.Room3D, immediate: true);
                ui.Shell.Explorer.ShowToast(S["AiPickerReturnAutoToast"]);
                dialog?.Dismiss();
                onApplied?.Invoke();
            });
            content.AddView(autoBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = helpers.Dp(8)
            });
        }

        // Section 1: On-Device ONNX Models (1-tap selects Manual isolation so StudioBundlePreset never overrides)
        TextView localHdr = helpers.Label(S["AiPickerSectionLocal"], 12.2f, OneUiTheme.PeachText);
        localHdr.SetTypeface(null, TypefaceStyle.Bold);
        localHdr.SetPadding(helpers.Dp(2), helpers.Dp(4), helpers.Dp(2), helpers.Dp(6));
        content.AddView(localHdr);

        OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot initialSnap =
            OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(host);
        LinearLayout localModelsContainer = new(host) { Orientation = Orientation.Vertical };
        content.AddView(localModelsContainer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        void RenderLocalModels(OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot snap) {
            localModelsContainer.RemoveAllViews();
            IReadOnlyList<NeuralModelCatalogEntry> localModels = snap.RegisteredModels;
            for (int i = 0; i < localModels.Count; i++) {
                NeuralModelCatalogEntry entry = localModels[i];
                if (entry.Task is not (NeuralModelTask.StemSeparation4 or NeuralModelTask.StemSeparation6
                    or NeuralModelTask.VocalSeparation or NeuralModelTask.KaraokeLeadBacking)) {
                    continue;
                }
                bool installed = snap.IsInstalled(entry.Id);
                bool isSelected = !isCloudMode && isManualMode &&
                                  curCfg.GetModelsForTask(entry.Task).Any(id => string.Equals(id, entry.Id, StringComparison.OrdinalIgnoreCase));
                IReadOnlyList<string> stemNames = entry.OutputStemNames != null && entry.OutputStemNames.Length > 0
                    ? entry.OutputStemNames
                    : NeuralModelCatalog.GetDefaultOutputStemNames(entry.Task);
                string stemLine = string.Format(S["AiPickerStemMapFmt"], string.Join(" · ", stemNames));
                string statusTag = installed ? S["NeuralModelInstalledTag"] : S["NeuralModelDownloadBtn"];

                LinearLayout tile = BuildAiPickerOptionTile(
                    string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.0} MB)", entry.DisplayName, entry.ApproxSizeMb),
                    $"{stemLine} · {statusTag}",
                    isSelected,
                    installed,
                    () => {
                        if (!installed) {
                            ui.Shell.Explorer.ShowToast(string.Format(S["AiPickerNeedDownloadToast"], entry.DisplayName));
                            dialog?.Dismiss();
                            ui.Settings.NeuralModals.ShowNeuralModelsModal();
                            return;
                        }
                        store.NeuralExecutionBackendIndex = (int)NeuralExecutionBackend.OnDevice;
                        store.NeuralOrchestrationModeIndex = (int)NeuralOrchestrationMode.Manual;
                        ui.Settings.OnnxImport.AssignActiveModelSlot(entry, toggleEnsemble: false);
                        ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
                        NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.StudioExport | UiStateDomain.Playback | UiStateDomain.Room3D, immediate: true);
                        ui.Shell.Explorer.ShowToast(string.Format(S["AiPickerAppliedToastFmt"], entry.DisplayName, string.Join(", ", stemNames)));
                        dialog?.Dismiss();
                        onApplied?.Invoke();
                    });
                localModelsContainer.AddView(tile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = helpers.Dp(6)
                });
            }
        }
        RenderLocalModels(initialSnap);

        // Section 2: MVSEP Cloud Recipes (1-tap selects Cloud isolation from StudioBundlePreset)
        TextView cloudHdr = helpers.Label(S["AiPickerSectionCloud"], 12.2f, OneUiTheme.IconSystemInfo);
        cloudHdr.SetTypeface(null, TypefaceStyle.Bold);
        cloudHdr.SetPadding(helpers.Dp(2), helpers.Dp(8), helpers.Dp(2), helpers.Dp(6));
        content.AddView(cloudHdr);

        bool hasMvsepToken = !string.IsNullOrWhiteSpace(store.MvsepApiToken);
        IReadOnlyList<MvsepAlgorithmPreset> cloudPresets = MvsepAlgorithmPreset.Presets;
        for (int i = 0; i < cloudPresets.Count; i++) {
            MvsepAlgorithmPreset preset = cloudPresets[i];
            bool isSelected = isCloudMode && string.Equals(store.MvsepPresetId, preset.Id, StringComparison.OrdinalIgnoreCase);
            string[] stemNames = GetMvsepPresetStemMap(preset);
            string stemLine = string.Format(S["AiPickerStemMapFmt"], string.Join(" · ", stemNames));

            LinearLayout tile = BuildAiPickerOptionTile(
                preset.DisplayName,
                stemLine,
                isSelected,
                hasMvsepToken,
                () => {
                    store.MvsepPresetId = preset.Id;
                    store.NeuralExecutionBackendIndex = (int)NeuralExecutionBackend.MvsepCloud;
                    ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
                    NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.StudioExport | UiStateDomain.Playback | UiStateDomain.Room3D, immediate: true);
                    dialog?.Dismiss();
                    if (string.IsNullOrWhiteSpace(store.MvsepApiToken)) {
                        ui.Settings.NeuralModals.ShowMvsepCloudConfigModal();
                    } else {
                        ui.Shell.Explorer.ShowToast(string.Format(S["AiPickerAppliedToastFmt"], preset.DisplayName, string.Join(", ", stemNames)));
                        onApplied?.Invoke();
                    }
                });
            content.AddView(tile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = helpers.Dp(6)
            });
        }

        LinearLayout footer = helpers.HRow();
        footer.SetPadding(0, helpers.Dp(6), 0, 0);
        int cachedCount = ui.Settings.NeuralCache.HasCachedNeuralDiskSnapshot
            ? Math.Max(ui.Settings.NeuralCache.CachedNeuralModelCount, initialSnap.InstalledModelCount)
            : initialSnap.InstalledModelCount;
        Button onnxMgrBtn = helpers.PillButton(string.Format(S["NeuralModelsBtn"], cachedCount), () => {
            dialog?.Dismiss();
            ui.Settings.NeuralModals.ShowNeuralModelsModal();
        });
        Button mvsepBtn = helpers.PillButton(S["MvsepConfigBtn"], () => {
            dialog?.Dismiss();
            ui.Settings.NeuralModals.ShowMvsepCloudConfigModal();
        });
        onnxMgrBtn.TextSize = 11.2f;
        mvsepBtn.TextSize = 11.2f;
        onnxMgrBtn.SetSingleLine(true);
        mvsepBtn.SetSingleLine(true);
        onnxMgrBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        mvsepBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        footer.AddView(onnxMgrBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = helpers.Dp(6) });
        footer.AddView(mvsepBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        content.AddView(footer);

        bool pickerClosed = false;
        dialog = OneUiModalDialog.Show(
            host,
            S["AiPickerTitle"],
            customContent: content,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["CloseBtn"]);
        if (dialog != null) {
            dialog.DismissEvent += (_, _) => pickerClosed = true;
        } else {
            pickerClosed = true;
        }
        if (!pickerClosed) {
            Context appCtx = host.ApplicationContext ?? host;
            _ = Task.Run(() => {
                OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot freshSnap =
                    OnnxRuntimeInstallerService.BuildCatalogSnapshot(appCtx);
                if (!ui.Settings.IsNeuralUiAliveSafe() || pickerClosed) {
                    return;
                }
                host.RunOnUiThread(() => {
                    if (!ui.Settings.IsNeuralUiAliveSafe() || pickerClosed) {
                        return;
                    }
                    RenderLocalModels(freshSnap);
                    onnxMgrBtn.Text = string.Format(S["NeuralModelsBtn"], freshSnap.InstalledModelCount);
                });
            });
        }
    }

    LinearLayout BuildAiPickerOptionTile(string title, string subtitle, bool selected, bool ready, Action onTap) {
        MainActivity host = Host;
        UiHelpersController helpers = Helpers;
        LinearLayout row = helpers.HRow();
        row.SetPadding(helpers.Dp(12), helpers.Dp(9), helpers.Dp(12), helpers.Dp(9));
        row.Background = selected
            ? OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.WithAlpha(ColAccent, 78), 16f, OneUiTheme.PrimaryHigh, 1f)
            : OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
        OneUiTheme.AttachRecoil(row, 0.985f);

        LinearLayout col = new(host) { Orientation = Orientation.Vertical };
        TextView titleTv = helpers.Label(title, 12.6f, selected ? ColText : OneUiTheme.TextPrimary);
        titleTv.SetTypeface(null, selected ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        titleTv.SetSingleLine(true);
        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;

        TextView subTv = helpers.Label(subtitle, 11f, selected ? OneUiTheme.TextSecondary : (ready ? OneUiTheme.IconSystemInfo : OneUiTheme.PeachText));
        subTv.SetMaxLines(2);
        subTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        col.AddView(titleTv);
        col.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = helpers.Dp(2) });

        row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = helpers.Dp(8) });
        if (selected) {
            row.AddView(new OneUiIconView(host, OneUiIconType.Check, OneUiTheme.PrimaryHigh), new LinearLayout.LayoutParams(helpers.Dp(16), helpers.Dp(16)));
        }
        row.Click += (_, _) => onTap?.Invoke();
        return row;
    }
}
