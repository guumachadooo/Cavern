using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Builds the Neural Audio Runtime (ONNX/QNN/MVSEP/Karaoke/Track Cache/Pro Lab)
/// and Lossless-Guided Atmos Restoration (LGSR) cards in Settings.
/// </summary>
public sealed class SettingsNeuralController {
    readonly MainUiContext ui;

    internal OneUiInlineSelector neuralQuantModeSelector;
    internal LinearLayout neuralProSection, neuralCacheDetailsSection, karaokeDetailsSection, lgsrDetailsSection;
    internal OneUiIconView neuralProChevron;
    internal bool isNeuralProExpanded;
    internal Switch neuralQnnCtxCacheSwitch;
    internal TextView neuralSocCacheStatusText;
    internal Button neuralClearQnnCacheBtn;

    /// <summary>Initializes a new <see cref="SettingsNeuralController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsNeuralController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsNeuralCacheController CacheCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(ui));

    SettingsNeuralModalsController ModalsCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsNeuralModalsController(ui));

    SettingsOnnxImportController ImportCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsOnnxImportController(ui));

    public LinearLayout NeuralProSection {
        get => neuralProSection;
        set => neuralProSection = value;
    }

    public OneUiIconView NeuralProChevron {
        get => neuralProChevron;
        set => neuralProChevron = value;
    }

    public bool IsNeuralProExpanded {
        get => isNeuralProExpanded;
        set => isNeuralProExpanded = value;
    }

    /// <summary>Builds Slot 2B (Neural Runtime &amp; Spatial Karaoke) and Slot 2C (LGSR) cards.</summary>
    public void BuildSettingsNeuralCards() {
        BuildSlot2BNeuralCard();
        BuildSlot2CLgsrCard();
    }

    void BuildSlot2BNeuralCard() {
        // On-Device Neural Audio Runtime (ONNX), MVSEP Anti-Artifact & Spatial Karaoke
        LinearLayout slot2bCard = ui.Shell.Helpers.Card();
        LinearLayout slot2bHeader = ui.Shell.Helpers.HRow();
        slot2bHeader.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        slot2bHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix));
        TextView slot2bTitleTv = ui.Shell.Helpers.SectionTitle(S["Slot2BCardTitle"]);
        slot2bTitleTv.SetPadding(ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(8), 0);
        slot2bHeader.AddView(slot2bTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        slot2bHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["Slot2BCardTitle"], S["TipNeuralRuntime"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ui.Shell.Helpers.Dp(26)));
        slot2bCard.AddView(slot2bHeader);

        ui.SettingsRefs.neuralRuntimeStatusText = ui.Shell.Helpers.Label(S["NeuralRuntimeNotInstalled"], 12f, OneUiTheme.TextSub);
        ui.SettingsRefs.neuralRuntimeStatusText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        slot2bCard.AddView(ui.SettingsRefs.neuralRuntimeStatusText);

        ui.SettingsRefs.neuralModelPickerBtn = ui.Shell.Helpers.PillButton(ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText(), () => ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog());
        ui.SettingsRefs.neuralModelPickerBtn.TextSize = 11.4f;
        ui.SettingsRefs.neuralModelPickerBtn.SetSingleLine(true);
        ui.SettingsRefs.neuralModelPickerBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        slot2bCard.AddView(ui.SettingsRefs.neuralModelPickerBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        ui.SettingsRefs.neuralPlanSummaryText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        ui.SettingsRefs.neuralPlanSummaryText.SetSingleLine(true);
        ui.SettingsRefs.neuralPlanSummaryText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        ui.SettingsRefs.neuralPlanSummaryText.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
        slot2bCard.AddView(ui.SettingsRefs.neuralPlanSummaryText);

        ui.Shell.Helpers.AddDivider(slot2bCard);

        ui.SettingsRefs.neuralExecBackendSelector = new OneUiInlineSelector(ui.Activity, S["NeuralExecBackendTitle"]);
        string[] backendLabels = [
            S["NeuralExecBackendOnDevice"],
            S["NeuralExecBackendMvsep"],
            S["NeuralExecBackendAutoHybrid"]
        ];
        ui.SettingsRefs.neuralExecBackendSelector.SetItems(backendLabels, Math.Clamp(store.NeuralExecutionBackendIndex, 0, backendLabels.Length - 1));
        ui.SettingsRefs.neuralExecBackendSelector.SelectionChanged += pos => {
            store.NeuralExecutionBackendIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
            if (pos != 0 && string.IsNullOrWhiteSpace(store.MvsepApiToken)) {
                ModalsCtrl.ShowMvsepCloudConfigModal();
            }
        };
        slot2bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralExecBackendSelector, S["NeuralExecBackendTitle"], S["TipNeuralExecBackend"], bottomMarginDp: 4));

        ui.SettingsRefs.mvsepStatusText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        ui.SettingsRefs.mvsepStatusText.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
        slot2bCard.AddView(ui.SettingsRefs.mvsepStatusText);

        ui.SettingsRefs.mvsepConfigBtn = ui.Shell.Helpers.PillButton(S["MvsepConfigBtn"], ModalsCtrl.ShowMvsepCloudConfigModal);
        slot2bCard.AddView(ui.SettingsRefs.mvsepConfigBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Shell.Helpers.AddDivider(slot2bCard);

        ui.SettingsRefs.neuralUpmixModeSelector = new OneUiInlineSelector(ui.Activity, S["NeuralUpmixModeTitle"]);
        string[] upmixModeLabels = [
            S["NeuralUpmixParametric"],
            S["NeuralUpmixStems3D"],
            S["NeuralUpmixHybrid714"]
        ];
        ui.SettingsRefs.neuralUpmixModeSelector.SetItems(upmixModeLabels, Math.Clamp(store.NeuralSpatialUpmixModeIndex, 0, upmixModeLabels.Length - 1));
        ui.SettingsRefs.neuralUpmixModeSelector.SelectionChanged += pos => {
            store.NeuralSpatialUpmixModeIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
            ui.Sound.Room3D.RefreshNeuralPrepUi();
            if (pos is 1 or 2 &&
                ui.PlayerEngine?.NeuralStage?.HasPlayableSeparatedStems != true &&
                !ui.ShellState.isNeuralPrepRunning &&
                ui.Media.Binding.GetActiveTrack() != null) {
                ui.Neural.Prep.PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.StemSeparation, silentIfNotReady: true);
            }
        };
        slot2bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralUpmixModeSelector, S["NeuralUpmixModeTitle"], S["TipNeuralUpmix"], bottomMarginDp: 2));

        ui.Shell.Helpers.AddDivider(slot2bCard);
        ui.SettingsRefs.spatialKaraokeSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot2bCard, S["SpatialKaraokeTitle"], store.SpatialKaraokeEnabled, v => {
            store.SpatialKaraokeEnabled = v;
            if (!v && store.KaraokeVocalLevel < 0.99f) {
                // Keep vocal slider coherent when explicitly disabling Karaoke
                store.KaraokeVocalLevel = 1.0f;
                if (ui.SettingsRefs.karaokeVocalLevelBar != null && ui.SettingsRefs.karaokeVocalLevelBar.Progress != 100) {
                    ui.SettingsRefs.karaokeVocalLevelBar.Progress = 100;
                    ui.SettingsRefs.karaokeVocalLevelBar.Invalidate();
                }
            } else if (v && store.KaraokeVocalLevel >= 0.99f) {
                // Turning Karaoke ON from 100% defaults to 0% vocal so user immediately hears attenuation
                store.KaraokeVocalLevel = 0.0f;
                if (ui.SettingsRefs.karaokeVocalLevelBar != null && ui.SettingsRefs.karaokeVocalLevelBar.Progress != 0) {
                    ui.SettingsRefs.karaokeVocalLevelBar.Progress = 0;
                    ui.SettingsRefs.karaokeVocalLevelBar.Invalidate();
                }
            }
            CacheCtrl.ApplyAndRefreshNeuralAudio();
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        }, helpBody: S["TipSpatialKaraoke"]);

        karaokeDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.SpatialKaraokeEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        (ui.SettingsRefs.karaokeVocalLevelBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            karaokeDetailsSection,
            S["KaraokeVocalLevelTitle"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100),
            v => {
                ui.Music.LyricsSing.ApplyLyricsSingVocalLevel(v);
            },
            "%",
            defaultValue: 100);

        ui.SettingsRefs.karaokePreserveBackingSwitch = ui.Sound.PlayerTab.AddSwitchRow(karaokeDetailsSection, S["KaraokePreserveBackingTitle"], store.KaraokePreserveBackingVocals, v => {
            store.KaraokePreserveBackingVocals = v;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        }, helpBody: S["TipKaraokePureInstrumental"]);
        ui.Shell.Helpers.AddDivider(karaokeDetailsSection);

        ui.SettingsRefs.karaokeLosslessTwinSwitch = ui.Sound.PlayerTab.AddSwitchRow(karaokeDetailsSection, S["KaraokeLosslessTwinTitle"], store.UseLosslessTwinForKaraoke, v => {
            store.UseLosslessTwinForKaraoke = v;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipKaraokeLosslessTwin"]);

        slot2bCard.AddView(karaokeDetailsSection);
        ui.Shell.Helpers.AddDivider(slot2bCard);
        ui.SettingsRefs.neuralTrackCacheEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot2bCard, S["NeuralTrackCacheAutoTitle"], store.NeuralTrackCacheEnabled, v => {
            store.NeuralTrackCacheEnabled = v;
            if (ui.NeuralTrackCache != null) {
                ui.NeuralTrackCache.IsEnabled = v;
            }
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipNeuralTrackCache"]);

        neuralCacheDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.NeuralTrackCacheEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        ui.SettingsRefs.neuralTrackCacheCompSelector = new OneUiInlineSelector(ui.Activity, S["NeuralTrackCacheCompTitle"]);
        string[] cacheCompLabels = [
            S["NeuralTrackCacheComp16"],
            S["NeuralTrackCacheComp24"],
            S["NeuralTrackCacheCompRaw"]
        ];
        ui.SettingsRefs.neuralTrackCacheCompSelector.SetItems(cacheCompLabels, Math.Clamp(store.NeuralTrackCacheCompressionIndex, 0, cacheCompLabels.Length - 1));
        ui.SettingsRefs.neuralTrackCacheCompSelector.SelectionChanged += pos => {
            store.NeuralTrackCacheCompressionIndex = pos;
            if (ui.NeuralTrackCache != null) {
                ui.NeuralTrackCache.CompressionMode = (NeuralTrackCacheCompressionMode)pos;
            }
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        };
        neuralCacheDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralTrackCacheCompSelector, S["NeuralTrackCacheCompTitle"].TrimEnd(':'), S["TipNeuralTrackCacheComp"], bottomMarginDp: 6));

        ui.SettingsRefs.neuralTrackCacheCapSelector = new OneUiInlineSelector(ui.Activity, S["NeuralTrackCacheCapTitle"]);
        string[] cacheCapLabels = ["256 MB", "512 MB", "1024 MB", "2048 MB", "4096 MB"];
        ui.SettingsRefs.neuralTrackCacheCapSelector.SetItems(cacheCapLabels, SettingsNeuralCacheController.ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb));
        ui.SettingsRefs.neuralTrackCacheCapSelector.SelectionChanged += pos => {
            int mb = CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb[Math.Clamp(pos, 0, CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb.Length - 1)];
            CacheCtrl.ApplyNeuralTrackCacheMaxMb(mb);
        };
        neuralCacheDetailsSection.AddView(ui.SettingsRefs.neuralTrackCacheCapSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        ui.SettingsRefs.neuralTrackCacheSavingsText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.IconSystemInfo);
        ui.SettingsRefs.neuralTrackCacheSavingsText.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
        neuralCacheDetailsSection.AddView(ui.SettingsRefs.neuralTrackCacheSavingsText);

        ui.SettingsRefs.neuralBrowseTrackCacheBtn = ui.Shell.Helpers.PillButton(S["NeuralCacheBrowserBtn"], ModalsCtrl.ShowNeuralTrackCacheBrowserModal);
        neuralCacheDetailsSection.AddView(ui.SettingsRefs.neuralBrowseTrackCacheBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        slot2bCard.AddView(neuralCacheDetailsSection);

        ui.Shell.Helpers.AddDivider(slot2bCard);
        LinearLayout neuralProHeader = ui.Shell.Helpers.HRow();
        neuralProHeader.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        OneUiTheme.AttachRecoil(neuralProHeader, 0.98f);
        neuralProHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Wrench, OneUiTheme.IconSystemInfo, 26));
        TextView neuralProTitleTv = ui.Shell.Helpers.Label(S["NeuralProLabSectionTitle"], 12.6f, ColText);
        neuralProTitleTv.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        neuralProTitleTv.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
        neuralProHeader.AddView(neuralProTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        neuralProChevron = new OneUiIconView(ui.Activity, (isNeuralProExpanded || ui.Settings.SearchPro.IsSettingsProMode) ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown, OneUiTheme.PeachText);
        neuralProHeader.AddView(neuralProChevron, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
        slot2bCard.AddView(neuralProHeader);

        neuralProSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = (isNeuralProExpanded || ui.Settings.SearchPro.IsSettingsProMode) ? ViewStates.Visible : ViewStates.Gone
        };
        neuralProSection.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
        neuralProHeader.Click += (_, _) => {
            isNeuralProExpanded = !isNeuralProExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(neuralProSection, isNeuralProExpanded);
            if (neuralProChevron != null) {
                neuralProChevron.IconType = isNeuralProExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
            }
        };
        ui.SettingsRefs.neuralRuntimeCheckBtn = ui.Shell.Helpers.PillButton(S["NeuralRuntimeCheckBtn"], () => _ = ImportCtrl.CheckOnnxRuntimeUpdateAsync(silent: false));
        neuralProSection.AddView(ui.SettingsRefs.neuralRuntimeCheckBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        ui.SettingsRefs.neuralModelsBtn = ui.Shell.Helpers.PillButton(string.Format(S["NeuralModelsBtn"], 0), ModalsCtrl.ShowNeuralModelsModal);
        neuralProSection.AddView(ui.SettingsRefs.neuralModelsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8),
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        ui.Shell.Helpers.AddDivider(neuralProSection);

        ui.SettingsRefs.neuralProviderSelector = new OneUiInlineSelector(ui.Activity, S["NeuralProviderTitle"]);
        string[] providerLabels = [
            S["NeuralProviderAuto"],
            S["NeuralProviderQnn"],
            S["NeuralProviderXnnpack"],
            S["NeuralProviderCpu"],
            S["NeuralProviderWebGpu"]
        ];
        ui.SettingsRefs.neuralProviderSelector.SetItems(providerLabels, Math.Clamp(store.NeuralProviderIndex, 0, providerLabels.Length - 1));
        ui.SettingsRefs.neuralProviderSelector.SelectionChanged += pos => {
            store.NeuralProviderIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralProviderSelector, S["NeuralProviderTitle"].TrimEnd(':'), S["TipNeuralProvider"], bottomMarginDp: 6));

        // Wave E (W53.5 / B12): Mobile ONNX Precision (Auto / FP32 / FP16 / W8A16) & SoC-Keyed QNN Context Binary Cache
        neuralQuantModeSelector = new OneUiInlineSelector(ui.Activity, S["NeuralQuantModeTitle"]);
        string[] quantLabels = [
            S["NeuralQuantAuto"],
            S["NeuralQuantFp32"],
            S["NeuralQuantFp16"],
            S["NeuralQuantW8A16"]
        ];
        neuralQuantModeSelector.SetItems(quantLabels, Math.Clamp(store.NeuralQuantizationModeIndex, 0, quantLabels.Length - 1));
        neuralQuantModeSelector.SelectionChanged += pos => {
            store.NeuralQuantizationModeIndex = pos;
            if (ui.NeuralRuntime != null) {
                ui.NeuralRuntime.PreferredQuantizationMode = (NeuralQuantizationMode)Math.Clamp(pos, 0, 3);
            }
            CacheCtrl.RefreshNeuralAudioUi();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(neuralQuantModeSelector, S["NeuralQuantModeTitle"].TrimEnd(':'), S["TipNeuralQuantMode"], bottomMarginDp: 4));

        neuralQnnCtxCacheSwitch = ui.Sound.PlayerTab.AddSwitchRow(neuralProSection, S["NeuralQnnCacheTitle"], store.NeuralQnnContextCacheEnabled, v => {
            store.NeuralQnnContextCacheEnabled = v;
            if (ui.NeuralRuntime != null) {
                ui.NeuralRuntime.QnnContextCacheEnabled = v;
            }
            CacheCtrl.RefreshNeuralAudioUi();
        }, helpBody: S["TipNeuralQnnCache"]);

        neuralSocCacheStatusText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        neuralSocCacheStatusText.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
        neuralProSection.AddView(neuralSocCacheStatusText);

        neuralClearQnnCacheBtn = ui.Shell.Helpers.PillButton(S["NeuralQnnCacheClearBtn"], () => {
            ui.Shell.Helpers.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearQnnCacheMsg"],
                () => {
                    Context appCtx = ui.AppContext;
                    _ = Task.Run(() => {
                        int removed = OnnxQnnContextCacheManager.ClearAllCaches(appCtx);
                        if (CacheCtrl.IsNeuralUiAlive()) {
                            Host.RunOnUiThread(() => {
                                if (!CacheCtrl.IsNeuralUiAlive()) return;
                                ui.Shell.Explorer.ShowToast(string.Format(S["NeuralQnnCacheClearedToast"], removed));
                                CacheCtrl.RefreshNeuralAudioUi();
                            });
                        }
                    });
                });
        });
        neuralProSection.AddView(neuralClearQnnCacheBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.SettingsRefs.neuralComputeBudgetSelector = new OneUiInlineSelector(ui.Activity, S["NeuralComputeBudgetTitle"]);
        string[] computeBudgetLabels = [
            S["NeuralComputeBudgetEco"],
            S["NeuralComputeBudgetBalanced"],
            S["NeuralComputeBudgetFast"]
        ];
        ui.SettingsRefs.neuralComputeBudgetSelector.SetItems(computeBudgetLabels, Math.Clamp(store.AiComputeBudgetTier, 0, computeBudgetLabels.Length - 1));
        ui.SettingsRefs.neuralComputeBudgetSelector.SelectionChanged += pos => {
            store.AiComputeBudgetTier = pos;
            CacheCtrl.RefreshNeuralAudioUi();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralComputeBudgetSelector, S["NeuralComputeBudgetTitle"], S["TipNeuralComputeBudget"], bottomMarginDp: 8));

        ui.Shell.Helpers.AddDivider(neuralProSection);

        ui.SettingsRefs.neuralOrchestrationSelector = new OneUiInlineSelector(ui.Activity, S["NeuralOrchestrationTitle"]);
        string[] orchLabels = [
            S["NeuralOrchestrationAuto"],
            S["NeuralOrchestrationManual"]
        ];
        ui.SettingsRefs.neuralOrchestrationSelector.SetItems(orchLabels, Math.Clamp(store.NeuralOrchestrationModeIndex, 0, orchLabels.Length - 1));
        ui.SettingsRefs.neuralOrchestrationSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.NeuralOrchestrationModeIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralOrchestrationSelector, S["NeuralOrchestrationTitle"], S["TipNeuralOrchestration"], bottomMarginDp: 4));

        ui.SettingsRefs.neuralStudioBundleSelector = new OneUiInlineSelector(ui.Activity, S["NeuralStudioBundleTitle"]);
        string[] bundleLabels = [
            S["StudioBundleFastSingle"],
            S["StudioBundleVocalEnsemble"],
            S["StudioBundlePureInstrumental"],
            S["StudioBundleFullBand6Stem"],
            S["StudioBundleKaraoke2Stage"]
        ];
        ui.SettingsRefs.neuralStudioBundleSelector.SetItems(bundleLabels, Math.Clamp(store.NeuralStudioBundleIndex, 0, bundleLabels.Length - 1));
        ui.SettingsRefs.neuralStudioBundleSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.NeuralStudioBundleIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralStudioBundleSelector, S["NeuralStudioBundleTitle"], S["TipNeuralStudioBundle"], bottomMarginDp: 4));

        ui.Shell.Helpers.AddDivider(neuralProSection);

        (ui.SettingsRefs.neuralOverlapBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            neuralProSection,
            S["NeuralOverlapTitle"],
            2,
            8,
            Math.Clamp(store.NeuralOverlapFactor, 2, 8),
            v => {
                store.NeuralOverlapFactor = v;
                if (ui.SettingsRefs.neuralOverlapBar != null) {
                    ui.SettingsRefs.neuralOverlapBar.ValueText = $"{v}x";
                    ui.SettingsRefs.neuralOverlapBar.Invalidate();
                }
                CacheCtrl.ApplyAndRefreshNeuralAudio();
            },
            "x",
            defaultValue: 2,
            helpBody: S["TipMvsepOverlap"]);
        if (ui.SettingsRefs.neuralOverlapBar != null) {
            ui.SettingsRefs.neuralOverlapBar.ValueText = $"{store.NeuralOverlapFactor}x";
        }

        ui.SettingsRefs.neuralTtaSwitch = ui.Sound.PlayerTab.AddSwitchRow(neuralProSection, S["NeuralTtaTitle"], store.NeuralTtaEnabled, v => {
            store.NeuralTtaEnabled = v;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipMvsepTta"]);
        ui.Shell.Helpers.AddDivider(neuralProSection);

        ui.SettingsRefs.neuralEnsembleSelector = new OneUiInlineSelector(ui.Activity, S["NeuralEnsembleTitle"]);
        string[] ensembleLabels = [
            S["NeuralEnsembleAvgWave"],
            S["NeuralEnsembleMinFft"],
            S["NeuralEnsembleAvgFft"]
        ];
        ui.SettingsRefs.neuralEnsembleSelector.SetItems(ensembleLabels, Math.Clamp(store.NeuralEnsembleModeIndex, 0, ensembleLabels.Length - 1));
        ui.SettingsRefs.neuralEnsembleSelector.SelectionChanged += pos => {
            store.NeuralEnsembleModeIndex = pos;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.neuralEnsembleSelector, S["NeuralEnsembleTitle"].TrimEnd(':'), S["TipNeuralEnsemble"], bottomMarginDp: 6));

        ui.SettingsRefs.neuralPhaseFixSwitch = ui.Sound.PlayerTab.AddSwitchRow(neuralProSection, S["NeuralPhaseFixTitle"], store.NeuralPhaseFixEnabled, v => {
            store.NeuralPhaseFixEnabled = v;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipMvsepPhaseFix"]);
        ui.Shell.Helpers.AddDivider(neuralProSection);

        ui.SettingsRefs.neuralConservationSwitch = ui.Sound.PlayerTab.AddSwitchRow(neuralProSection, S["NeuralConservationTitle"], store.NeuralEnergyConservation, v => {
            store.NeuralEnergyConservation = v;
            CacheCtrl.ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipNeuralConservation"]);
        ui.Shell.Helpers.AddDivider(neuralProSection);

        slot2bCard.AddView(neuralProSection);
        ui.Settings.HubNav.RegisterSettingsCard(slot2bCard, categoryIndex: 2, isProOnly: false, "ai neural onnx runtime models orchestrator cache mb mvsep cloud api token bundle ensemble roformer instrumental stems karaoke qnn xnnpack webgpu compute headroom budget eco balanced fast thermal cpu");
    }

    void BuildSlot2CLgsrCard() {
        // Universal Lossless Twin & Lossless-Guided Atmos Restoration (LGSR)
        LinearLayout slot2cCard = ui.Shell.Helpers.Card();
        LinearLayout slot2cHeader = ui.Shell.Helpers.HRow();
        slot2cHeader.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        slot2cHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Sliders, OneUiTheme.IconSystemInfo));
        TextView slot2cTitleTv = ui.Shell.Helpers.SectionTitle(S["Slot2CCardTitle"]);
        slot2cTitleTv.SetPadding(ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(8), 0);
        slot2cHeader.AddView(slot2cTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        slot2cHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["Slot2CCardTitle"], S["TipSlot2CLgsr"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ui.Shell.Helpers.Dp(26)));
        slot2cCard.AddView(slot2cHeader);

        ui.SettingsRefs.lgsrStatusText = ui.Shell.Helpers.Label(S["LgsrStatusNone"], 12f, OneUiTheme.TextSub);
        ui.SettingsRefs.lgsrStatusText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        slot2cCard.AddView(ui.SettingsRefs.lgsrStatusText);

        ui.SettingsRefs.lgsrEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot2cCard, S["LgsrEnabledTitle"], store.LgsrEnabled, v => {
            store.LgsrEnabled = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: v);
        });
        lgsrDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.LgsrEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        ui.SettingsRefs.lgsrAutoDiscoverSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrAutoDiscoverTitle"], store.LgsrAutoDiscoverTwin, v => {
            store.LgsrAutoDiscoverTwin = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: v);
        });
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        (ui.SettingsRefs.lgsrFusionBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            lgsrDetailsSection,
            S["LgsrFusionStrengthTitle"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.LgsrFusionStrength * 100f), 0, 100),
            v => {
                store.LgsrFusionStrength = v * 0.01f;
                CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: false);
            },
            "%",
            defaultValue: 85);

        ui.SettingsRefs.lgsrEnvelopeLockSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrEnvelopeLockTitle"], store.LgsrDynamicEnvelopeLock, v => {
            store.LgsrDynamicEnvelopeLock = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrEnvelopeLock"]);
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        ui.SettingsRefs.lgsrClippingGuardSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrClippingGuardTitle"], store.LgsrClippingGuard, v => {
            store.LgsrClippingGuard = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrClippingGuard"]);
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        ui.SettingsRefs.lgsrBitstreamGuideSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrBitstreamGuideTitle"], store.LgsrBitstreamGuide, v => {
            store.LgsrBitstreamGuide = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrBitstreamGuide"]);
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        ui.SettingsRefs.lgsrRejectFakeSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrRejectFakeTitle"], store.LgsrRejectFakeLossless, v => {
            store.LgsrRejectFakeLossless = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: true);
        }, helpBody: S["TipLgsrRejectFake"]);
        ui.Shell.Helpers.AddDivider(lgsrDetailsSection);

        ui.SettingsRefs.lgsrTier3CleanupSwitch = ui.Sound.PlayerTab.AddSwitchRow(lgsrDetailsSection, S["LgsrTier3CleanupTitle"], store.LgsrTier3ResidualCleanup, v => {
            store.LgsrTier3ResidualCleanup = v;
            CacheCtrl.ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrTier3Cleanup"]);

        LinearLayout lgsrBtns = ui.Shell.Helpers.HRow();
        ui.SettingsRefs.lgsrAbBypassBtn = ui.Shell.Helpers.PillButton(S["LgsrAbToggleBtn"], () => {
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.LgsrBypassed = !ui.PlayerEngine.LgsrBypassed;
                CacheCtrl.RefreshLgsrUi();
                ui.Sound.XRay.RefreshSpatialXRayHud();
            }
        });
        ui.SettingsRefs.lgsrAbBypassBtn.TextSize = 11.2f;
        ui.SettingsRefs.lgsrAbBypassBtn.SetSingleLine(false);
        ui.SettingsRefs.lgsrAbBypassBtn.SetMaxLines(2);
        ui.SettingsRefs.lgsrAbBypassBtn.Ellipsize = null;
        Button lgsrRescanBtn = ui.Shell.Helpers.PillButton(S["LgsrRescanTwinBtn"], () => {
            CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
            if (active != null) {
                ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(active, forceRescan: true);
            } else {
                CacheCtrl.RefreshLgsrUi();
            }
        });
        lgsrRescanBtn.SetSingleLine(false);
        lgsrRescanBtn.SetMaxLines(2);
        lgsrRescanBtn.Ellipsize = null;
        Button lgsrLicBtn = ui.Shell.Helpers.PillButton(S["LgsrLicensesBtn"], ModalsCtrl.ShowLgsrLicensesModal);
        lgsrLicBtn.SetSingleLine(false);
        lgsrLicBtn.SetMaxLines(2);
        lgsrLicBtn.Ellipsize = null;
        lgsrBtns.AddView(ui.SettingsRefs.lgsrAbBypassBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.05f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        lgsrBtns.AddView(lgsrRescanBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.05f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        lgsrBtns.AddView(lgsrLicBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.90f));
        lgsrDetailsSection.AddView(lgsrBtns, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(10)
        });

        slot2cCard.AddView(lgsrDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(slot2cCard, categoryIndex: 2, isProOnly: true, "lgsr lossless twin restoration atmos eac3 flac fusion envelope lock tier3");
    }
}
