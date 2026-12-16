using System.Collections.Specialized;
using System.Globalization;
using System.Numerics;

using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern;
using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.ProAudio;
using Cavern.Utilities;
using Cavern.Virtualizer;
using Cavern.Waveforms;

using Cavernize.Logic.Language;
using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Cavernize.Logic.Platform;
using VoidX.WPF.Language;

using Path = System.IO.Path;

namespace CavernizeAndroid;

public partial class MainActivity {
    OneUiInlineSelector neuralQuantModeSelector;
    LinearLayout neuralProSection, neuralCacheDetailsSection, karaokeDetailsSection, lgsrDetailsSection;
    OneUiIconView neuralProChevron;
    bool isNeuralProExpanded;
    Switch neuralQnnCtxCacheSwitch;
    TextView neuralSocCacheStatusText;
    Button neuralClearQnnCacheBtn;
    bool hasCachedNeuralDiskSnapshot;
    bool cachedNeuralRuntimeInstalled;
    int cachedNeuralModelCount;
    long cachedNeuralModelsAndRuntimeBytes;
    Cavernize.Logic.Spatial.NeuralTrackCacheStats cachedNeuralTrackStats;
    int neuralDiagSyncGen;
    int neuralUiRefreshGen;

    bool IsNeuralUiAlive() => !uiDestroyed && !IsFinishing && !IsDestroyed;

    void BuildSettingsNeuralCards() {
        // On-Device Neural Audio Runtime (ONNX), MVSEP Anti-Artifact & Spatial Karaoke
        LinearLayout slot2bCard = Card();
        LinearLayout slot2bHeader = HRow();
        slot2bHeader.SetPadding(0, 0, 0, Dp(10));
        slot2bHeader.AddView(OneUiTheme.CreateVectorIconBadge(this, OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix));
        TextView slot2bTitleTv = SectionTitle(S["Slot2BCardTitle"]);
        slot2bTitleTv.SetPadding(Dp(10), 0, Dp(8), 0);
        slot2bHeader.AddView(slot2bTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        slot2bHeader.AddView(CreateInlineHelpBtn(S["Slot2BCardTitle"], S["TipNeuralRuntime"]), new LinearLayout.LayoutParams(Dp(26), Dp(26)));
        slot2bCard.AddView(slot2bHeader);

        neuralRuntimeStatusText = Label(S["NeuralRuntimeNotInstalled"], 12f, OneUiTheme.TextSub);
        neuralRuntimeStatusText.SetPadding(0, 0, 0, Dp(8));
        slot2bCard.AddView(neuralRuntimeStatusText);

        neuralModelPickerBtn = PillButton(BuildActiveAiPickerSummaryText(), () => ShowUnifiedAiModelPickerDialog());
        neuralModelPickerBtn.TextSize = 11.4f;
        neuralModelPickerBtn.SetSingleLine(true);
        neuralModelPickerBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        slot2bCard.AddView(neuralModelPickerBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(6) });

        neuralPlanSummaryText = Label("", 11.5f, OneUiTheme.TextSub);
        neuralPlanSummaryText.SetSingleLine(true);
        neuralPlanSummaryText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        neuralPlanSummaryText.SetPadding(Dp(2), 0, Dp(2), Dp(6));
        slot2bCard.AddView(neuralPlanSummaryText);

        AddDivider(slot2bCard);

        neuralExecBackendSelector = new OneUiInlineSelector(this, S["NeuralExecBackendTitle"]);
        string[] backendLabels = [
            S["NeuralExecBackendOnDevice"],
            S["NeuralExecBackendMvsep"],
            S["NeuralExecBackendAutoHybrid"]
        ];
        neuralExecBackendSelector.SetItems(backendLabels, Math.Clamp(store.NeuralExecutionBackendIndex, 0, backendLabels.Length - 1));
        neuralExecBackendSelector.SelectionChanged += pos => {
            store.NeuralExecutionBackendIndex = pos;
            ApplyAndRefreshNeuralAudio();
            if (pos != 0 && string.IsNullOrWhiteSpace(store.MvsepApiToken)) {
                ShowMvsepCloudConfigModal();
            }
        };
        slot2bCard.AddView(WrapControlWithHelp(neuralExecBackendSelector, S["NeuralExecBackendTitle"], S["TipNeuralExecBackend"], bottomMarginDp: 4));

        mvsepStatusText = Label("", 11.4f, OneUiTheme.TextSub);
        mvsepStatusText.SetPadding(Dp(2), 0, Dp(2), Dp(6));
        slot2bCard.AddView(mvsepStatusText);

        mvsepConfigBtn = PillButton(S["MvsepConfigBtn"], ShowMvsepCloudConfigModal);
        slot2bCard.AddView(mvsepConfigBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

AddDivider(slot2bCard);

        neuralUpmixModeSelector = new OneUiInlineSelector(this, S["NeuralUpmixModeTitle"]);
        string[] upmixModeLabels = [
            S["NeuralUpmixParametric"],
            S["NeuralUpmixStems3D"],
            S["NeuralUpmixHybrid714"]
        ];
        neuralUpmixModeSelector.SetItems(upmixModeLabels, Math.Clamp(store.NeuralSpatialUpmixModeIndex, 0, upmixModeLabels.Length - 1));
        neuralUpmixModeSelector.SelectionChanged += pos => {
            store.NeuralSpatialUpmixModeIndex = pos;
            ApplyAndRefreshNeuralAudio();
            RefreshNeuralPrepUi();
            if (pos is 1 or 2 &&
                playerEngine?.NeuralStage?.HasPlayableSeparatedStems != true &&
                !isNeuralPrepRunning &&
                GetActiveTrack() != null) {
                PrepareActiveTrackNeuralStemsAsync(Cavernize.Logic.Spatial.NeuralPipelineGoal.StemSeparation, silentIfNotReady: true);
            }
        };
        slot2bCard.AddView(WrapControlWithHelp(neuralUpmixModeSelector, S["NeuralUpmixModeTitle"], S["TipNeuralUpmix"], bottomMarginDp: 2));


        AddDivider(slot2bCard);
        spatialKaraokeSwitch = AddSwitchRow(slot2bCard, S["SpatialKaraokeTitle"], store.SpatialKaraokeEnabled, v => {
            store.SpatialKaraokeEnabled = v;
            if (!v && store.KaraokeVocalLevel < 0.99f) {
                // Keep vocal slider coherent when explicitly disabling Karaoke
                store.KaraokeVocalLevel = 1.0f;
                if (karaokeVocalLevelBar != null && karaokeVocalLevelBar.Progress != 100) {
                    karaokeVocalLevelBar.Progress = 100;
                    karaokeVocalLevelBar.Invalidate();
                }
            } else if (v && store.KaraokeVocalLevel >= 0.99f) {
                // Turning Karaoke ON from 100% defaults to 0% vocal so user immediately hears attenuation
                store.KaraokeVocalLevel = 0.0f;
                if (karaokeVocalLevelBar != null && karaokeVocalLevelBar.Progress != 0) {
                    karaokeVocalLevelBar.Progress = 0;
                    karaokeVocalLevelBar.Invalidate();
                }
            }
            ApplyAndRefreshNeuralAudio();
            RefreshLyricsSingDockUi();
            RefreshStudioW12ContextUi();
        }, helpBody: S["TipSpatialKaraoke"]);

        karaokeDetailsSection = new LinearLayout(this) {
            Orientation = Orientation.Vertical,
            Visibility = store.SpatialKaraokeEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        (karaokeVocalLevelBar, _) = AddSliderRow(
            karaokeDetailsSection,
            S["KaraokeVocalLevelTitle"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100),
            v => {
                ApplyLyricsSingVocalLevel(v);
            },
            "%",
            defaultValue: 100);

        karaokePreserveBackingSwitch = AddSwitchRow(karaokeDetailsSection, S["KaraokePreserveBackingTitle"], store.KaraokePreserveBackingVocals, v => {
            store.KaraokePreserveBackingVocals = v;
            ApplyAndRefreshNeuralAudio();
            RefreshLyricsSingDockUi();
            RefreshStudioW12ContextUi();
        }, helpBody: S["TipKaraokePureInstrumental"]);
        AddDivider(karaokeDetailsSection);

        karaokeLosslessTwinSwitch = AddSwitchRow(karaokeDetailsSection, S["KaraokeLosslessTwinTitle"], store.UseLosslessTwinForKaraoke, v => {
            store.UseLosslessTwinForKaraoke = v;
            ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipKaraokeLosslessTwin"]);
        
        slot2bCard.AddView(karaokeDetailsSection);
        AddDivider(slot2bCard);
        neuralTrackCacheEnabledSwitch = AddSwitchRow(slot2bCard, S["NeuralTrackCacheAutoTitle"], store.NeuralTrackCacheEnabled, v => {
            store.NeuralTrackCacheEnabled = v;
            if (neuralTrackCache != null) {
                neuralTrackCache.IsEnabled = v;
            }
            ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipNeuralTrackCache"]);


        neuralCacheDetailsSection = new LinearLayout(this) {
            Orientation = Orientation.Vertical,
            Visibility = store.NeuralTrackCacheEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        neuralTrackCacheCompSelector = new OneUiInlineSelector(this, S["NeuralTrackCacheCompTitle"]);
        string[] cacheCompLabels = [
            S["NeuralTrackCacheComp16"],
            S["NeuralTrackCacheComp24"],
            S["NeuralTrackCacheCompRaw"]
        ];
        neuralTrackCacheCompSelector.SetItems(cacheCompLabels, Math.Clamp(store.NeuralTrackCacheCompressionIndex, 0, cacheCompLabels.Length - 1));
        neuralTrackCacheCompSelector.SelectionChanged += pos => {
            store.NeuralTrackCacheCompressionIndex = pos;
            if (neuralTrackCache != null) {
                neuralTrackCache.CompressionMode = (Cavernize.Logic.Spatial.NeuralTrackCacheCompressionMode)pos;
            }
            ApplyAndRefreshNeuralAudio();
        };
        neuralCacheDetailsSection.AddView(WrapControlWithHelp(neuralTrackCacheCompSelector, S["NeuralTrackCacheCompTitle"].TrimEnd(':'), S["TipNeuralTrackCacheComp"], bottomMarginDp: 6));

        neuralTrackCacheCapSelector = new OneUiInlineSelector(this, S["NeuralTrackCacheCapTitle"]);
        string[] cacheCapLabels = ["256 MB", "512 MB", "1024 MB", "2048 MB", "4096 MB"];
        neuralTrackCacheCapSelector.SetItems(cacheCapLabels, ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb));
        neuralTrackCacheCapSelector.SelectionChanged += pos => {
            int mb = NeuralTrackCachePresetsMb[Math.Clamp(pos, 0, NeuralTrackCachePresetsMb.Length - 1)];
            ApplyNeuralTrackCacheMaxMb(mb);
        };
        neuralCacheDetailsSection.AddView(neuralTrackCacheCapSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(4)
        });

        neuralTrackCacheSavingsText = Label("", 11.4f, OneUiTheme.IconSystemInfo);
        neuralTrackCacheSavingsText.SetPadding(Dp(2), 0, Dp(2), Dp(6));
        neuralCacheDetailsSection.AddView(neuralTrackCacheSavingsText);

        neuralBrowseTrackCacheBtn = PillButton(S["NeuralCacheBrowserBtn"], ShowNeuralTrackCacheBrowserModal);
        neuralCacheDetailsSection.AddView(neuralBrowseTrackCacheBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        
        slot2bCard.AddView(neuralCacheDetailsSection);

        AddDivider(slot2bCard);
        LinearLayout neuralProHeader = HRow();
        neuralProHeader.SetPadding(0, Dp(6), 0, Dp(6));
        OneUiTheme.AttachRecoil(neuralProHeader, 0.98f);
        neuralProHeader.AddView(OneUiTheme.CreateVectorIconBadge(this, OneUiIconType.Wrench, OneUiTheme.IconSystemInfo, 26));
        TextView neuralProTitleTv = Label(S["NeuralProLabSectionTitle"], 12.6f, ColText);
        neuralProTitleTv.Typeface = OneUiTheme.GetAppleFontBold(this);
        neuralProTitleTv.SetPadding(Dp(8), 0, Dp(8), 0);
        neuralProHeader.AddView(neuralProTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        neuralProChevron = new OneUiIconView(this, (isNeuralProExpanded || isSettingsProMode) ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown, OneUiTheme.PeachText);
        neuralProHeader.AddView(neuralProChevron, new LinearLayout.LayoutParams(Dp(16), Dp(16)));
        slot2bCard.AddView(neuralProHeader);

        neuralProSection = new LinearLayout(this) {
            Orientation = Orientation.Vertical,
            Visibility = (isNeuralProExpanded || isSettingsProMode) ? ViewStates.Visible : ViewStates.Gone
        };
        neuralProSection.SetPadding(0, Dp(6), 0, 0);
        neuralProHeader.Click += (_, _) => {
            isNeuralProExpanded = !isNeuralProExpanded;
            SetExpandedWithAnimation(neuralProSection, isNeuralProExpanded);
            if (neuralProChevron != null) {
                neuralProChevron.IconType = isNeuralProExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
            }
        };
        neuralRuntimeCheckBtn = PillButton(S["NeuralRuntimeCheckBtn"], () => _ = CheckOnnxRuntimeUpdateAsync(silent: false));
        neuralProSection.AddView(neuralRuntimeCheckBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        neuralModelsBtn = PillButton(string.Format(S["NeuralModelsBtn"], 0), ShowNeuralModelsModal);
        neuralProSection.AddView(neuralModelsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = Dp(8),
            BottomMargin = Dp(6)
        });

        AddDivider(neuralProSection);

        neuralProviderSelector = new OneUiInlineSelector(this, S["NeuralProviderTitle"]);
        string[] providerLabels = [
            S["NeuralProviderAuto"],
            S["NeuralProviderQnn"],
            S["NeuralProviderXnnpack"],
            S["NeuralProviderCpu"],
            S["NeuralProviderWebGpu"]
        ];
        neuralProviderSelector.SetItems(providerLabels, Math.Clamp(store.NeuralProviderIndex, 0, providerLabels.Length - 1));
        neuralProviderSelector.SelectionChanged += pos => {
            store.NeuralProviderIndex = pos;
            ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralProviderSelector, S["NeuralProviderTitle"].TrimEnd(':'), S["TipNeuralProvider"], bottomMarginDp: 6));

        // Wave E (W53.5 / B12): Mobile ONNX Precision (Auto / FP32 / FP16 / W8A16) & SoC-Keyed QNN Context Binary Cache
        neuralQuantModeSelector = new OneUiInlineSelector(this, S["NeuralQuantModeTitle"]);
        string[] quantLabels = [
            S["NeuralQuantAuto"],
            S["NeuralQuantFp32"],
            S["NeuralQuantFp16"],
            S["NeuralQuantW8A16"]
        ];
        neuralQuantModeSelector.SetItems(quantLabels, Math.Clamp(store.NeuralQuantizationModeIndex, 0, quantLabels.Length - 1));
        neuralQuantModeSelector.SelectionChanged += pos => {
            store.NeuralQuantizationModeIndex = pos;
            if (neuralRuntime != null) {
                neuralRuntime.PreferredQuantizationMode = (Cavernize.Logic.Spatial.NeuralQuantizationMode)Math.Clamp(pos, 0, 3);
            }
            RefreshNeuralAudioUi();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralQuantModeSelector, S["NeuralQuantModeTitle"].TrimEnd(':'), S["TipNeuralQuantMode"], bottomMarginDp: 4));

        neuralQnnCtxCacheSwitch = AddSwitchRow(neuralProSection, S["NeuralQnnCacheTitle"], store.NeuralQnnContextCacheEnabled, v => {
            store.NeuralQnnContextCacheEnabled = v;
            if (neuralRuntime != null) {
                neuralRuntime.QnnContextCacheEnabled = v;
            }
            RefreshNeuralAudioUi();
        }, helpBody: S["TipNeuralQnnCache"]);

        neuralSocCacheStatusText = Label("", 11.2f, OneUiTheme.TextSub);
        neuralSocCacheStatusText.SetPadding(Dp(2), 0, Dp(2), Dp(4));
        neuralProSection.AddView(neuralSocCacheStatusText);

        neuralClearQnnCacheBtn = PillButton(S["NeuralQnnCacheClearBtn"], () => {
            ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearQnnCacheMsg"],
                () => {
                    Context appCtx = ApplicationContext ?? this;
                    _ = Task.Run(() => {
                        int removed = OnnxQnnContextCacheManager.ClearAllCaches(appCtx);
                        if (IsNeuralUiAlive()) {
                            RunOnUiThread(() => {
                                if (!IsNeuralUiAlive()) return;
                                ShowToast(string.Format(S["NeuralQnnCacheClearedToast"], removed));
                                RefreshNeuralAudioUi();
                            });
                        }
                    });
                });
        });
        neuralProSection.AddView(neuralClearQnnCacheBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        neuralComputeBudgetSelector = new OneUiInlineSelector(this, S["NeuralComputeBudgetTitle"]);
        string[] computeBudgetLabels = [
            S["NeuralComputeBudgetEco"],
            S["NeuralComputeBudgetBalanced"],
            S["NeuralComputeBudgetFast"]
        ];
        neuralComputeBudgetSelector.SetItems(computeBudgetLabels, Math.Clamp(store.AiComputeBudgetTier, 0, computeBudgetLabels.Length - 1));
        neuralComputeBudgetSelector.SelectionChanged += pos => {
            store.AiComputeBudgetTier = pos;
            RefreshNeuralAudioUi();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralComputeBudgetSelector, S["NeuralComputeBudgetTitle"], S["TipNeuralComputeBudget"], bottomMarginDp: 8));

        AddDivider(neuralProSection);

        neuralOrchestrationSelector = new OneUiInlineSelector(this, S["NeuralOrchestrationTitle"]);
        string[] orchLabels = [
            S["NeuralOrchestrationAuto"],
            S["NeuralOrchestrationManual"]
        ];
        neuralOrchestrationSelector.SetItems(orchLabels, Math.Clamp(store.NeuralOrchestrationModeIndex, 0, orchLabels.Length - 1));
        neuralOrchestrationSelector.SelectionChanged += pos => {
            if (IsCoordinatorUpdating) return;
            store.NeuralOrchestrationModeIndex = pos;
            ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralOrchestrationSelector, S["NeuralOrchestrationTitle"], S["TipNeuralOrchestration"], bottomMarginDp: 4));

        neuralStudioBundleSelector = new OneUiInlineSelector(this, S["NeuralStudioBundleTitle"]);
        string[] bundleLabels = [
            S["StudioBundleFastSingle"],
            S["StudioBundleVocalEnsemble"],
            S["StudioBundlePureInstrumental"],
            S["StudioBundleFullBand6Stem"],
            S["StudioBundleKaraoke2Stage"]
        ];
        neuralStudioBundleSelector.SetItems(bundleLabels, Math.Clamp(store.NeuralStudioBundleIndex, 0, bundleLabels.Length - 1));
        neuralStudioBundleSelector.SelectionChanged += pos => {
            if (IsCoordinatorUpdating) return;
            store.NeuralStudioBundleIndex = pos;
            ApplyAndRefreshNeuralAudio();
            RefreshStudioW12ContextUi();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralStudioBundleSelector, S["NeuralStudioBundleTitle"], S["TipNeuralStudioBundle"], bottomMarginDp: 4));

        AddDivider(neuralProSection);

        (neuralOverlapBar, _) = AddSliderRow(
            neuralProSection,
            S["NeuralOverlapTitle"],
            2,
            8,
            Math.Clamp(store.NeuralOverlapFactor, 2, 8),
            v => {
                store.NeuralOverlapFactor = v;
                if (neuralOverlapBar != null) {
                    neuralOverlapBar.ValueText = $"{v}x";
                    neuralOverlapBar.Invalidate();
                }
                ApplyAndRefreshNeuralAudio();
            },
            "x",
            defaultValue: 2,
            helpBody: S["TipMvsepOverlap"]);
        if (neuralOverlapBar != null) {
            neuralOverlapBar.ValueText = $"{store.NeuralOverlapFactor}x";
        }

        neuralTtaSwitch = AddSwitchRow(neuralProSection, S["NeuralTtaTitle"], store.NeuralTtaEnabled, v => {
            store.NeuralTtaEnabled = v;
            ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipMvsepTta"]);
        AddDivider(neuralProSection);

        neuralEnsembleSelector = new OneUiInlineSelector(this, S["NeuralEnsembleTitle"]);
        string[] ensembleLabels = [
            S["NeuralEnsembleAvgWave"],
            S["NeuralEnsembleMinFft"],
            S["NeuralEnsembleAvgFft"]
        ];
        neuralEnsembleSelector.SetItems(ensembleLabels, Math.Clamp(store.NeuralEnsembleModeIndex, 0, ensembleLabels.Length - 1));
        neuralEnsembleSelector.SelectionChanged += pos => {
            store.NeuralEnsembleModeIndex = pos;
            ApplyAndRefreshNeuralAudio();
        };
        neuralProSection.AddView(WrapControlWithHelp(neuralEnsembleSelector, S["NeuralEnsembleTitle"].TrimEnd(':'), S["TipNeuralEnsemble"], bottomMarginDp: 6));

        neuralPhaseFixSwitch = AddSwitchRow(neuralProSection, S["NeuralPhaseFixTitle"], store.NeuralPhaseFixEnabled, v => {
            store.NeuralPhaseFixEnabled = v;
            ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipMvsepPhaseFix"]);
        AddDivider(neuralProSection);

        neuralConservationSwitch = AddSwitchRow(neuralProSection, S["NeuralConservationTitle"], store.NeuralEnergyConservation, v => {
            store.NeuralEnergyConservation = v;
            ApplyAndRefreshNeuralAudio();
        }, helpBody: S["TipNeuralConservation"]);
        AddDivider(neuralProSection);


        slot2bCard.AddView(neuralProSection);
        RegisterSettingsCard(slot2bCard, categoryIndex: 2, isProOnly: false, "ai neural onnx runtime models orchestrator cache mb mvsep cloud api token bundle ensemble roformer instrumental stems karaoke qnn xnnpack webgpu compute headroom budget eco balanced fast thermal cpu");

        // Universal Lossless Twin & Lossless-Guided Atmos Restoration (LGSR)
        LinearLayout slot2cCard = Card();
        LinearLayout slot2cHeader = HRow();
        slot2cHeader.SetPadding(0, 0, 0, Dp(10));
        slot2cHeader.AddView(OneUiTheme.CreateVectorIconBadge(this, OneUiIconType.Sliders, OneUiTheme.IconSystemInfo));
        TextView slot2cTitleTv = SectionTitle(S["Slot2CCardTitle"]);
        slot2cTitleTv.SetPadding(Dp(10), 0, Dp(8), 0);
        slot2cHeader.AddView(slot2cTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        slot2cHeader.AddView(CreateInlineHelpBtn(S["Slot2CCardTitle"], S["TipSlot2CLgsr"]), new LinearLayout.LayoutParams(Dp(26), Dp(26)));
        slot2cCard.AddView(slot2cHeader);

        lgsrStatusText = Label(S["LgsrStatusNone"], 12f, OneUiTheme.TextSub);
        lgsrStatusText.SetPadding(0, 0, 0, Dp(8));
        slot2cCard.AddView(lgsrStatusText);

        lgsrEnabledSwitch = AddSwitchRow(slot2cCard, S["LgsrEnabledTitle"], store.LgsrEnabled, v => {
            store.LgsrEnabled = v;
            ApplyAndRefreshLgsr(rescanTwin: v);
        });
        lgsrDetailsSection = new LinearLayout(this) {
            Orientation = Orientation.Vertical,
            Visibility = store.LgsrEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        AddDivider(lgsrDetailsSection);

        lgsrAutoDiscoverSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrAutoDiscoverTitle"], store.LgsrAutoDiscoverTwin, v => {
            store.LgsrAutoDiscoverTwin = v;
            ApplyAndRefreshLgsr(rescanTwin: v);
        });
        AddDivider(lgsrDetailsSection);

        (lgsrFusionBar, _) = AddSliderRow(
            lgsrDetailsSection,
            S["LgsrFusionStrengthTitle"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.LgsrFusionStrength * 100f), 0, 100),
            v => {
                store.LgsrFusionStrength = v * 0.01f;
                ApplyAndRefreshLgsr(rescanTwin: false);
            },
            "%",
            defaultValue: 85);

        lgsrEnvelopeLockSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrEnvelopeLockTitle"], store.LgsrDynamicEnvelopeLock, v => {
            store.LgsrDynamicEnvelopeLock = v;
            ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrEnvelopeLock"]);
        AddDivider(lgsrDetailsSection);

        lgsrClippingGuardSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrClippingGuardTitle"], store.LgsrClippingGuard, v => {
            store.LgsrClippingGuard = v;
            ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrClippingGuard"]);
        AddDivider(lgsrDetailsSection);

        lgsrBitstreamGuideSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrBitstreamGuideTitle"], store.LgsrBitstreamGuide, v => {
            store.LgsrBitstreamGuide = v;
            ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrBitstreamGuide"]);
        AddDivider(lgsrDetailsSection);

        lgsrRejectFakeSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrRejectFakeTitle"], store.LgsrRejectFakeLossless, v => {
            store.LgsrRejectFakeLossless = v;
            ApplyAndRefreshLgsr(rescanTwin: true);
        }, helpBody: S["TipLgsrRejectFake"]);
        AddDivider(lgsrDetailsSection);

        lgsrTier3CleanupSwitch = AddSwitchRow(lgsrDetailsSection, S["LgsrTier3CleanupTitle"], store.LgsrTier3ResidualCleanup, v => {
            store.LgsrTier3ResidualCleanup = v;
            ApplyAndRefreshLgsr(rescanTwin: false);
        }, helpBody: S["TipLgsrTier3Cleanup"]);

        LinearLayout lgsrBtns = HRow();
        lgsrAbBypassBtn = PillButton(S["LgsrAbToggleBtn"], () => {
            if (playerEngine != null) {
                playerEngine.LgsrBypassed = !playerEngine.LgsrBypassed;
                RefreshLgsrUi();
                RefreshSpatialXRayHud();
            }
        });
        lgsrAbBypassBtn.TextSize = 11.2f;
        lgsrAbBypassBtn.SetSingleLine(false);
        lgsrAbBypassBtn.SetMaxLines(2);
        lgsrAbBypassBtn.Ellipsize = null;
        Button lgsrRescanBtn = PillButton(S["LgsrRescanTwinBtn"], () => {
            CavernizeTrack active = GetActiveTrack();
            if (active != null) {
                StartLosslessTwinDiscoveryAsync(active, forceRescan: true);
            } else {
                RefreshLgsrUi();
            }
        });
        lgsrRescanBtn.SetSingleLine(false);
        lgsrRescanBtn.SetMaxLines(2);
        lgsrRescanBtn.Ellipsize = null;
        Button lgsrLicBtn = PillButton(S["LgsrLicensesBtn"], ShowLgsrLicensesModal);
        lgsrLicBtn.SetSingleLine(false);
        lgsrLicBtn.SetMaxLines(2);
        lgsrLicBtn.Ellipsize = null;
        lgsrBtns.AddView(lgsrAbBypassBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.05f) { RightMargin = Dp(6) });
        lgsrBtns.AddView(lgsrRescanBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.05f) { RightMargin = Dp(6) });
        lgsrBtns.AddView(lgsrLicBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.90f));
        lgsrDetailsSection.AddView(lgsrBtns, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = Dp(10)
        });

        slot2cCard.AddView(lgsrDetailsSection);
        RegisterSettingsCard(slot2cCard, categoryIndex: 2, isProOnly: true, "lgsr lossless twin restoration atmos eac3 flac fusion envelope lock tier3");

    }

    static int ResolveNeuralTrackCachePresetIndex(int maxMb) {
        int bestIdx = 1;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < NeuralTrackCachePresetsMb.Length; i++) {
            int diff = Math.Abs(maxMb - NeuralTrackCachePresetsMb[i]);
            if (diff < bestDiff) {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    static void SyncSelector(OneUiInlineSelector sel, int raw, int max) {
        if (sel == null) return;
        int idx = Math.Clamp(raw, 0, max);
        if (sel.SelectedIndex != idx) sel.SetSelection(idx, notify: false);
    }

    static void SyncSwitch(Switch sw, bool value) {
        if (sw != null && sw.Checked != value) sw.Checked = value;
    }

    void ApplyNeuralTrackCacheMaxMb(int mb, Action onCompleted = null) {
        int clamped = Math.Clamp(mb, 256, 4096);
        store.NeuralTrackCacheMaxMb = clamped;
        long maxBytes = (long)clamped * 1024L * 1024L;
        _ = Task.Run(() => {
            neuralTrackCache?.EvictToLimit(maxBytes);
            if (!IsNeuralUiAlive()) return;
            RunOnUiThread(() => {
                if (!IsNeuralUiAlive()) return;
                SyncNeuralRuntimeDiagnostics();
                RefreshNeuralAudioUi();
                RefreshSettingsCategorySubtitles();
                onCompleted?.Invoke();
            });
        });
    }

    void SyncNeuralRuntimeDiagnostics() {
        int seq = Interlocked.Increment(ref neuralDiagSyncGen);
        Context appCtx = ApplicationContext ?? this;
        var cfg = store?.BuildNeuralAudioConfig();
        string installedRtVer = store?.InstalledOnnxRuntimeVersion ?? "";
        int providerIdx = store?.NeuralProviderIndex ?? 0;
        _ = Task.Run(() => {
            bool installed = OnnxRuntimeInstallerService.IsRuntimeInstalled(appCtx);
            bool qnn = OnnxRuntimeInstallerService.IsQnnAvailableOnDisk(appCtx) &&
                       OnnxRuntimeInstallerService.IsQualcommSnapdragonDevice();
            int modelCount = OnnxRuntimeInstallerService.GetInstalledModelIds(appCtx).Count;
            long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
            var cacheStats = neuralTrackCache?.GetStats() ?? default;
            string planSummary = neuralOrchestrator != null && cfg != null
                ? neuralOrchestrator.BuildPlan(Cavernize.Logic.Spatial.NeuralPipelineGoal.StemSeparation, cfg).Summary
                : string.Empty;
            var prefEp = (Cavernize.Logic.Spatial.NeuralExecutionProvider)Math.Clamp(providerIdx, 0, 4);
            string epName = !installed
                ? "Not Installed"
                : (neuralRuntime != null ? neuralRuntime.DescribeEffectiveProvider(prefEp) : "CPU (ARM64 KleidiAI)");
            bool qnnActive = qnn && (neuralRuntime == null || neuralRuntime.SupportsQnnHtp);
            if (!IsNeuralUiAlive() || Volatile.Read(ref neuralDiagSyncGen) != seq) return;
            RunOnUiThread(() => {
                if (!IsNeuralUiAlive() || Volatile.Read(ref neuralDiagSyncGen) != seq) return;
                cachedNeuralRuntimeInstalled = installed;
                cachedNeuralModelCount = modelCount;
                cachedNeuralModelsAndRuntimeBytes = totalBytes;
                cachedNeuralTrackStats = cacheStats;
                hasCachedNeuralDiskSnapshot = true;
                playerEngine?.NeuralStage.UpdateRuntimeDiagnostics(
                    installed, installedRtVer, epName, qnnActive, modelCount, totalBytes,
                    trackCacheEntryCount: cacheStats.EntryCount,
                    trackCacheSizeBytes: cacheStats.TotalBytes,
                    orchestrationSummary: planSummary);
                if (playerEngine != null) {
                    playerEngine.SceneHub.NeuralDiagnostics = playerEngine.NeuralStage.BuildDiagnosticsSnapshot();
                }
                UpdateNeuralDiskViews(installed, modelCount, totalBytes, cacheStats);
            });
        });
    }

    void ApplyAndRefreshNeuralAudio() {
        _ = playerEngine?.ApplyNeuralConfigAsync(store.BuildNeuralAudioConfig());
        SyncNeuralRuntimeDiagnostics();
        RefreshNeuralAudioUi();
    }

    void UpdateNeuralDiskViews(bool installed, int modelCount, long totalBytes, Cavernize.Logic.Spatial.NeuralTrackCacheStats cacheStats) {
        if (!IsNeuralUiAlive()) return;
        double cacheMb = totalBytes / (1024.0 * 1024.0);
        string epName = playerEngine?.NeuralDiagnostics.ActiveProviderName ?? (installed ? "CPU (ARM64 KleidiAI)" : "Not Installed");
        if (neuralModelsBtn != null) neuralModelsBtn.Text = string.Format(S["NeuralModelsBtn"], modelCount);
        if (neuralRuntimeStatusText != null && store != null) {
            if (!installed) {
                neuralRuntimeStatusText.Text = S["NeuralRuntimeNotInstalled"];
                neuralRuntimeStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                string ver = string.IsNullOrEmpty(store.InstalledOnnxRuntimeVersion) ? "local" : "v" + store.InstalledOnnxRuntimeVersion;
                neuralRuntimeStatusText.Text = string.Format(S["NeuralRuntimeInstalled"], ver, epName, modelCount, cacheMb);
                neuralRuntimeStatusText.SetTextColor(OneUiTheme.IconSystemInfo);
            }
        }
        if (neuralPlanSummaryText != null) {
            string summary = playerEngine?.NeuralDiagnostics.OrchestrationSummary ?? "";
            double trackCacheMb = cacheStats.TotalBytes / (1024.0 * 1024.0);
            string planLine = !string.IsNullOrEmpty(summary) ? string.Format(S["NeuralPlanPreviewFmt"], summary) : "";
            string cacheSuffix = cacheStats.EntryCount > 0 ? $" · {cacheStats.EntryCount} ({trackCacheMb:0.0} MB)" : "";
            neuralPlanSummaryText.Text = planLine + cacheSuffix;
            neuralPlanSummaryText.Visibility = string.IsNullOrEmpty(neuralPlanSummaryText.Text) ? ViewStates.Gone : ViewStates.Visible;
        }
        if (neuralTrackCacheSavingsText != null && store != null) {
            double diskMb = cacheStats.TotalBytes / (1024.0 * 1024.0);
            double rawMb = cacheStats.TotalUncompressedBytes / (1024.0 * 1024.0);
            double savedPct = cacheStats.TotalUncompressedBytes > cacheStats.TotalBytes && cacheStats.TotalUncompressedBytes > 0
                ? Math.Clamp((1.0 - (cacheStats.TotalBytes / (double)cacheStats.TotalUncompressedBytes)) * 100.0, 0.0, 99.0)
                : 0.0;
            neuralTrackCacheSavingsText.Text = cacheStats.EntryCount > 0
                ? string.Format(S["NeuralTrackCacheSavingsFmt"], cacheStats.EntryCount, diskMb, savedPct, rawMb)
                : S["NeuralTrackCacheEmptySummary"];
            neuralTrackCacheSavingsText.SetTextColor(cacheStats.EntryCount > 0 ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
        }
    }

    void RefreshNeuralDiskUiSnapshotAsync() {
        int seq = Interlocked.Increment(ref neuralUiRefreshGen);
        Context appCtx = ApplicationContext ?? this;
        bool needQnnStatus = neuralSocCacheStatusText != null;
        _ = Task.Run(() => {
            bool installed = OnnxRuntimeInstallerService.IsRuntimeInstalled(appCtx);
            int modelCount = OnnxRuntimeInstallerService.BuildCatalogSnapshot(appCtx).InstalledModelCount;
            long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
            var cacheStats = neuralTrackCache?.GetStats() ?? default;
            string socLine = null;
            if (needQnnStatus) {
                QnnHardwareCapabilitySnapshot cap = OnnxQnnContextCacheManager.ProbeDeviceQnnCapabilities(appCtx);
                (int files, long bytes) = OnnxQnnContextCacheManager.GetCacheStats(appCtx);
                socLine = string.Format(CultureInfo.InvariantCulture, S["NeuralQnnCacheStatusFmt"], cap.Summary, files, bytes / (1024.0 * 1024.0));
            }
            if (!IsNeuralUiAlive() || Volatile.Read(ref neuralUiRefreshGen) != seq) return;
            RunOnUiThread(() => {
                if (!IsNeuralUiAlive() || Volatile.Read(ref neuralUiRefreshGen) != seq) return;
                cachedNeuralRuntimeInstalled = installed;
                cachedNeuralModelCount = modelCount;
                cachedNeuralModelsAndRuntimeBytes = totalBytes;
                cachedNeuralTrackStats = cacheStats;
                hasCachedNeuralDiskSnapshot = true;
                UpdateNeuralDiskViews(installed, modelCount, totalBytes, cacheStats);
                string aiSummary = BuildActiveAiPickerSummaryText();
                if (neuralModelPickerBtn != null) {
                    neuralModelPickerBtn.Text = aiSummary;
                }
                if (studioAiModelPickerBtn != null) {
                    studioAiModelPickerBtn.Text = aiSummary;
                }
                if (!IsCoordinatorUpdating) {
                    RefreshSettingsCategorySubtitles();
                    RefreshSoundHubCardsUi();
                    if (activeSettingsCategory == 2) RefreshSettingsHubVisibility();
                    RefreshNeuralPrepUi();
                    RefreshStudioReadinessUi();
                }
                if (socLine != null && neuralSocCacheStatusText != null) neuralSocCacheStatusText.Text = socLine;
            });
        });
    }

    void RefreshNeuralAudioUi() {
        if (neuralCacheDetailsSection != null && store != null) {
            neuralCacheDetailsSection.Visibility = store.NeuralTrackCacheEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (karaokeDetailsSection != null && store != null) {
            karaokeDetailsSection.Visibility = store.SpatialKaraokeEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (mvsepConfigBtn != null && store != null) {
            bool showMvsep = store.NeuralExecutionBackendIndex != 1;
            mvsepConfigBtn.Visibility = showMvsep ? ViewStates.Visible : ViewStates.Gone;
            if (mvsepStatusText != null) mvsepStatusText.Visibility = showMvsep ? ViewStates.Visible : ViewStates.Gone;
        }
        if (!IsNeuralUiAlive()) return;
        var snapDiag = playerEngine?.NeuralDiagnostics ?? default;
        bool installedFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralRuntimeInstalled : snapDiag.IsRuntimeInstalled;
        int modelCountFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralModelCount : snapDiag.InstalledModelCount;
        long bytesFallback = hasCachedNeuralDiskSnapshot ? cachedNeuralModelsAndRuntimeBytes : snapDiag.CacheSizeBytes;
        UpdateNeuralDiskViews(installedFallback, modelCountFallback, bytesFallback, cachedNeuralTrackStats);
        RefreshNeuralDiskUiSnapshotAsync();

        if (mvsepStatusText != null && store != null) {
            bool hasToken = !string.IsNullOrWhiteSpace(store.MvsepApiToken);
            var preset = Cavernize.Logic.Spatial.MvsepAlgorithmPreset.FindOrDefault(store.MvsepPresetId);
            mvsepStatusText.Text = hasToken
                ? string.Format(S["MvsepStatusConfiguredFmt"], Cavernize.Logic.Spatial.MvsepCloudClient.MaskToken(store.MvsepApiToken), preset.DisplayName)
                : S["MvsepStatusUnconfigured"];
            mvsepStatusText.SetTextColor(hasToken ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
        }
        if (store != null) {
            SyncSelector(neuralTrackCacheCapSelector, ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb), 4);
            SyncSelector(neuralProviderSelector, store.NeuralProviderIndex, 4);
            SyncSelector(neuralQuantModeSelector, store.NeuralQuantizationModeIndex, 3);
            SyncSwitch(neuralQnnCtxCacheSwitch, store.NeuralQnnContextCacheEnabled);
            SyncSelector(neuralExecBackendSelector, store.NeuralExecutionBackendIndex, 2);
            SyncSelector(neuralComputeBudgetSelector, store.AiComputeBudgetTier, 2);
            SyncSelector(neuralOrchestrationSelector, store.NeuralOrchestrationModeIndex, 1);
            SyncSelector(neuralStudioBundleSelector, store.NeuralStudioBundleIndex, 4);
            SyncSwitch(neuralTrackCacheEnabledSwitch, store.NeuralTrackCacheEnabled);
            SyncSelector(neuralTrackCacheCompSelector, store.NeuralTrackCacheCompressionIndex, 2);
            SyncSlider(neuralOverlapBar, store.NeuralOverlapFactor, 2, 8, "x");
            SyncSwitch(neuralTtaSwitch, store.NeuralTtaEnabled);
            SyncSelector(neuralEnsembleSelector, store.NeuralEnsembleModeIndex, 2);
            SyncSwitch(neuralPhaseFixSwitch, store.NeuralPhaseFixEnabled);
            SyncSwitch(neuralConservationSwitch, store.NeuralEnergyConservation);
            SyncSwitch(spatialKaraokeSwitch, store.SpatialKaraokeEnabled);
            SyncSlider(karaokeVocalLevelBar, (int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100, "%");
            SyncSwitch(karaokePreserveBackingSwitch, store.KaraokePreserveBackingVocals);
            SyncSwitch(karaokeLosslessTwinSwitch, store.UseLosslessTwinForKaraoke);
            SyncSelector(neuralUpmixModeSelector, store.NeuralSpatialUpmixModeIndex, 2);
        }
        if (neuralModelPickerBtn != null) neuralModelPickerBtn.Text = BuildActiveAiPickerSummaryText();
        if (!IsCoordinatorUpdating) {
            RefreshSettingsCategorySubtitles();
            if (activeSettingsCategory == 2) RefreshSettingsHubVisibility();
        }
    }

    async Task CheckOnnxRuntimeUpdateAsync(bool silent) {
        Context appCtx = ApplicationContext ?? this;
        try {
            bool preferQnn = store.NeuralProviderIndex == (int)Cavernize.Logic.Spatial.NeuralExecutionProvider.QnnHtp ||
                             store.NeuralProviderIndex == (int)Cavernize.Logic.Spatial.NeuralExecutionProvider.Auto;
            OnnxRuntimeStatusResult status = await Task.Run(() =>
                OnnxRuntimeInstallerService.CheckStatusAsync(appCtx, store, preferQnn));
            if (status.IsInstalled && neuralRuntime != null) {
                await neuralRuntime.ProbeCapabilitiesAsync();
            }
            latestOnnxStatus = status;
            if (!IsNeuralUiAlive()) {
                return;
            }
            RunOnUiThread(() => {
                if (!IsNeuralUiAlive()) return;
                SyncNeuralRuntimeDiagnostics();
                RefreshNeuralAudioUi();
                if (!silent) {
                    if (status.IsInstalled) {
                        ShowToast(string.Format(S["NeuralRuntimeUpToDate"], string.IsNullOrEmpty(status.InstalledVersion) ? "local" : "v" + status.InstalledVersion));
                    } else {
                        ShowToast(S["NeuralRuntimeNotInstalled"]);
                    }
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn($"ONNX Runtime check failed: {ex.Message}");
            if (!silent && IsNeuralUiAlive()) {
                RunOnUiThread(() => {
                    if (!IsNeuralUiAlive()) return;
                    ShowError(ex.Message);
                });
            }
        }
    }

    void AssignActiveModelSlot(Cavernize.Logic.Spatial.NeuralModelCatalogEntry entry, bool toggleEnsemble = false) {
        if (entry == null) return;
        if (toggleEnsemble) {
            // Cleanly toggle membership without chain-locking back to a removed primary model ID
            store.ToggleNeuralTaskModelId(entry.Task, entry.Id);
            return;
        }
        store.SetNeuralTaskModelIds(entry.Task, [entry.Id]);
        store.SyncPrimarySlotFromTaskSlots(entry.Task);
    }

    // Slot 2C: Lossless-Guided Atmos Restoration (LGSR, W09) Helpers
    void ApplyAndRefreshLgsr(bool rescanTwin) {
        playerEngine?.ApplyLgsrConfig(store.BuildLgsrConfig());
        if (rescanTwin) {
            CavernizeTrack active = GetActiveTrack();
            if (active != null) {
                StartLosslessTwinDiscoveryAsync(active, forceRescan: true);
                return;
            }
        }
        RefreshLgsrUi();
    }

    int lastLgsrUiHash;
    bool hasLgsrUiHash;

    void RefreshLgsrUi() {
        if (lgsrDetailsSection != null && store != null) {
            ViewStates wantVis = store.LgsrEnabled ? ViewStates.Visible : ViewStates.Gone;
            if (lgsrDetailsSection.Visibility != wantVis) {
                lgsrDetailsSection.Visibility = wantVis;
            }
        }
        if (uiDestroyed || lgsrStatusText == null) {
            return;
        }
        Cavernize.Logic.Spatial.LgsrDiagnostics diag = playerEngine?.LgsrDiagnostics ?? Cavernize.Logic.Spatial.LgsrDiagnostics.Default;
        bool byp = playerEngine?.LgsrBypassed ?? false;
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
            if (lgsrEnabledSwitch != null && lgsrEnabledSwitch.Checked != store.LgsrEnabled) {
                lgsrEnabledSwitch.Checked = store.LgsrEnabled;
            }
            if (lgsrAutoDiscoverSwitch != null && lgsrAutoDiscoverSwitch.Checked != store.LgsrAutoDiscoverTwin) {
                lgsrAutoDiscoverSwitch.Checked = store.LgsrAutoDiscoverTwin;
            }
            SyncSlider(lgsrFusionBar, (int)Math.Round(store.LgsrFusionStrength * 100f), 0, 100, "%");
            if (lgsrEnvelopeLockSwitch != null && lgsrEnvelopeLockSwitch.Checked != store.LgsrDynamicEnvelopeLock) {
                lgsrEnvelopeLockSwitch.Checked = store.LgsrDynamicEnvelopeLock;
            }
            if (lgsrClippingGuardSwitch != null && lgsrClippingGuardSwitch.Checked != store.LgsrClippingGuard) {
                lgsrClippingGuardSwitch.Checked = store.LgsrClippingGuard;
            }
            if (lgsrBitstreamGuideSwitch != null && lgsrBitstreamGuideSwitch.Checked != store.LgsrBitstreamGuide) {
                lgsrBitstreamGuideSwitch.Checked = store.LgsrBitstreamGuide;
            }
            if (lgsrRejectFakeSwitch != null && lgsrRejectFakeSwitch.Checked != store.LgsrRejectFakeLossless) {
                lgsrRejectFakeSwitch.Checked = store.LgsrRejectFakeLossless;
            }
            if (lgsrTier3CleanupSwitch != null && lgsrTier3CleanupSwitch.Checked != store.LgsrTier3ResidualCleanup) {
                lgsrTier3CleanupSwitch.Checked = store.LgsrTier3ResidualCleanup;
            }
        }
        switch (diag.State) {
            case Cavernize.Logic.Spatial.LosslessTwinVerificationState.Synced: {
                string fmt = string.IsNullOrEmpty(diag.TwinFormatSummary) ? "FLAC" : diag.TwinFormatSummary;
                string twin = string.IsNullOrEmpty(diag.TwinFileName) ? "Lossless Twin" : diag.TwinFileName;
                lgsrStatusText.Text = string.Format(
                    S["LgsrStatusSynced"],
                    fmt,
                    twin,
                    diag.SyncOffsetMs,
                    diag.DriftPpm,
                    diag.AverageCoherence * 100f,
                    diag.CouplingStartHz / 1000f,
                    diag.SpxStartHz / 1000f);
                lgsrStatusText.SetTextColor(OneUiTheme.IconSystemInfo);
                break;
            }
            case Cavernize.Logic.Spatial.LosslessTwinVerificationState.Searching:
                lgsrStatusText.Text = S["LgsrStatusSearching"];
                lgsrStatusText.SetTextColor(OneUiTheme.Primary);
                break;
            case Cavernize.Logic.Spatial.LosslessTwinVerificationState.BypassedAlreadyLossless:
                lgsrStatusText.Text = S["LgsrStatusBypassedLossless"];
                lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
            case Cavernize.Logic.Spatial.LosslessTwinVerificationState.BypassedFakeLossless:
                lgsrStatusText.Text = S["LgsrStatusBypassedFake"];
                lgsrStatusText.SetTextColor(OneUiTheme.PeachText);
                break;
            case Cavernize.Logic.Spatial.LosslessTwinVerificationState.BypassedLowConfidence:
                lgsrStatusText.Text = S["LgsrStatusBypassedLowConf"];
                lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
            default:
                lgsrStatusText.Text = S["LgsrStatusNone"];
                lgsrStatusText.SetTextColor(OneUiTheme.TextSub);
                break;
        }
        if (lgsrAbBypassBtn != null) {
            bool synced = diag.State == Cavernize.Logic.Spatial.LosslessTwinVerificationState.Synced;
            lgsrAbBypassBtn.Text = $"{S["LgsrAbToggleBtn"]}: {(byp ? "OFF" : "ON")}";
            lgsrAbBypassBtn.Background = synced
                ? (byp
                    ? OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 68), 14f, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 165), 1f)
                    : OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 68), 14f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 165), 1f))
                : OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        }
        UpdateSpatialBadgePillVisuals();
        RefreshStudioW12ContextUi();
    }

    void ShowLgsrLicensesModal() {
        OneUiModalDialog.Show(
            this,
            S["LgsrLicensesTitle"],
            Cavernize.Logic.Spatial.LgsrDiagnostics.BuildAttributionNotice(),
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"]);
    }

    void ShowMvsepCloudConfigModal() {
        if (uiDestroyed || store == null) {
            return;
        }
        Android.App.Dialog dialog = null;
        LinearLayout content = new(this) { Orientation = Orientation.Vertical };

        TextView descTv = Label(S["MvsepConfigDesc"], 12.2f, OneUiTheme.TextSecondary);
        descTv.SetPadding(0, 0, 0, Dp(10));
        content.AddView(descTv);

        TextView tokenLbl = Label(S["MvsepApiTokenLabel"], 12f, ColText);
        tokenLbl.SetTypeface(null, TypefaceStyle.Bold);
        tokenLbl.SetPadding(0, 0, 0, Dp(4));
        content.AddView(tokenLbl);

        EditText tokenInput = new(this) {
            Hint = S["MvsepApiTokenHint"],
            Text = store.MvsepApiToken,
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword,
            TextSize = 13f
        };
        tokenInput.SetTextColor(ColText);
        tokenInput.SetHintTextColor(OneUiTheme.TextMuted);
        tokenInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        tokenInput.Background = OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.SurfaceSubTile, 14f, OneUiTheme.BorderSubtle, 1f);
        content.AddView(tokenInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        string[] serverUrls = [
            Cavernize.Logic.Spatial.MvsepCloudOptions.DefaultBaseUrl,
            Cavernize.Logic.Spatial.MvsepCloudOptions.MirrorBaseUrl
        ];
        string[] serverLabels = ["mvsep.com (Primary)", "de.mvsep.com (EU Mirror)"];
        int serverIdx = string.Equals(store.MvsepServerBaseUrl, serverUrls[1], StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        OneUiInlineSelector serverSel = new(this, S["MvsepServerLabel"]);
        serverSel.SetItems(serverLabels, serverIdx);
        content.AddView(serverSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(6)
        });

        IReadOnlyList<Cavernize.Logic.Spatial.MvsepAlgorithmPreset> presets = Cavernize.Logic.Spatial.MvsepAlgorithmPreset.Presets;
        string[] presetLabels = presets.Select(p => p.DisplayName).ToArray();
        int presetIdx = 0;
        for (int i = 0; i < presets.Count; i++) {
            if (string.Equals(presets[i].Id, store.MvsepPresetId, StringComparison.OrdinalIgnoreCase)) {
                presetIdx = i;
                break;
            }
        }
        OneUiInlineSelector presetSel = new(this, S["MvsepPresetLabel"]);
        presetSel.SetItems(presetLabels, presetIdx);
        content.AddView(presetSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(6)
        });

        Cavernize.Logic.Spatial.MvsepOutputFormat[] formatValues = [
            Cavernize.Logic.Spatial.MvsepOutputFormat.Wav16Bit,
            Cavernize.Logic.Spatial.MvsepOutputFormat.Flac16Bit,
            Cavernize.Logic.Spatial.MvsepOutputFormat.Mp3_320
        ];
        int fmtIdx = Array.IndexOf(formatValues, (Cavernize.Logic.Spatial.MvsepOutputFormat)Math.Clamp(store.MvsepOutputFormatIndex, 0, 2));
        if (fmtIdx < 0) {
            fmtIdx = 0;
        }
        OneUiInlineSelector fmtSel = new(this, S["MvsepOutputFmtLabel"]);
        fmtSel.SetItems(new[] {
            S["MvsepFmtWav16"],
            S["MvsepFmtFlac"],
            S["MvsepFmtMp3"]
        }, fmtIdx);
        content.AddView(fmtSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        TextView testStatusTv = Label("", 11.6f, OneUiTheme.TextSub);
        testStatusTv.SetPadding(0, 0, 0, Dp(6));
        content.AddView(testStatusTv);

        LinearLayout actionRow = HRow();
        Button testBtn = PillButton(S["MvsepTestConnBtn"], () => {
            if (store.IsQaMvsepBlockActive || Cavernize.Logic.Spatial.MvsepCloudClient.IsQaCloudBlockActive) {
                testStatusTv.Text = "Blocked by QA 0-credit MVSEP guard.";
                testStatusTv.SetTextColor(OneUiTheme.PeachText);
                return;
            }
            string chosenUrl = serverUrls[Math.Clamp(serverSel.SelectedIndex, 0, serverUrls.Length - 1)];
            string tokenForRedaction = tokenInput.Text;
            testStatusTv.Text = S["MvsepTestingStatus"];
            testStatusTv.SetTextColor(OneUiTheme.Primary);
            _ = Task.Run(async () => {
                try {
                    using Cavernize.Logic.Spatial.MvsepCloudClient client = new();
                    IReadOnlyList<Cavernize.Logic.Spatial.MvsepRemoteAlgorithmInfo> algos =
                        await client.FetchAlgorithmsAsync(chosenUrl).ConfigureAwait(false);
                    if (!IsNeuralUiAlive()) return;
                    RunOnUiThread(() => {
                        if (!IsNeuralUiAlive()) return;
                        testStatusTv.Text = string.Format(S["MvsepTestOkFmt"], algos.Count);
                        testStatusTv.SetTextColor(OneUiTheme.FunctionalGreen);
                    });
                } catch (Exception ex) {
                    string safe = Cavernize.Logic.Spatial.MvsepCloudClient.RedactSecrets(ex.Message, tokenForRedaction);
                    if (!IsNeuralUiAlive()) return;
                    RunOnUiThread(() => {
                        if (!IsNeuralUiAlive()) return;
                        testStatusTv.Text = string.Format(S["MvsepTestFailFmt"], safe);
                        testStatusTv.SetTextColor(OneUiTheme.FunctionalRed);
                    });
                }
            });
        });
        Button clearTokenBtn = PillButton(S["MvsepClearTokenBtn"], () => {
            ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearMvsepTokenMsg"],
                () => {
                    tokenInput.Text = "";
                    store.MvsepApiToken = "";
                    if (store.NeuralExecutionBackendIndex == (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.MvsepCloud) {
                        store.NeuralExecutionBackendIndex = (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.OnDevice;
                    }
                    ApplyAndRefreshNeuralAudio();
                    testStatusTv.Text = S["MvsepTokenClearedToast"];
                    testStatusTv.SetTextColor(OneUiTheme.TextSub);
                });
        });
        actionRow.AddView(testBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = Dp(8) });
        actionRow.AddView(clearTokenBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.85f));
        content.AddView(actionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(4)
        });

        dialog = OneUiModalDialog.Show(
            this,
            S["MvsepConfigTitle"],
            customContent: content,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["SaveBtn"],
            onPositive: () => {
                store.MvsepApiToken = (tokenInput.Text ?? "").Trim();
                store.MvsepServerBaseUrl = serverUrls[Math.Clamp(serverSel.SelectedIndex, 0, serverUrls.Length - 1)];
                int pIdx = Math.Clamp(presetSel.SelectedIndex, 0, presets.Count - 1);
                store.MvsepPresetId = presets[pIdx].Id;
                store.MvsepOutputFormatIndex = (int)formatValues[Math.Clamp(fmtSel.SelectedIndex, 0, formatValues.Length - 1)];
                ApplyAndRefreshNeuralAudio();
                ShowToast(S["MvsepConfigSavedToast"]);
            },
            negativeText: S["CancelBtn"]);
    }

    // Slot 1 / Slot 4: W10 Pro-Audio Full-Duplex USB Engine & Focusrite Scarlett 2i2 Helpers
}
