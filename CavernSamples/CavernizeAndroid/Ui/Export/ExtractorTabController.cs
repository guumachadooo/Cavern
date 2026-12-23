using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Manages the Extractor sub-tab UI: extraction goal/mode selection cards, bit-depth capsule pills,
/// live Slot 7 AI chain preview badges, track/object checklist, and extracted file output rows.
/// </summary>
public sealed class ExtractorTabController {
    readonly MainUiContext ui;
    readonly List<(int modeIdx, LinearLayout row, View radioDot, TextView title, TextView subtitle)> extractModeRows = [];
    readonly List<Button> extractBitButtons = [];
    readonly List<(int index, OneUiSwitch box)> extractCheckboxes = [];

    LinearLayout extractBitSection, extractJsonCheckWrap, extractResidualCheckWrap, extractSelectionSection;
    LinearLayout extractAiChainCard, extractBadgeRow;
    TextView extractAiChainSummaryText;
    Button extractBadgeOnnxBtn, extractBadgeTwinBtn, extractAiModelPickerBtn;
    LinearLayout extractorChecklistContainer, extractedFilesContainer;
    OneUiSwitch extractJsonCheck, extractResidualCheck;
    Button extractBtn, cancelExtractBtn;
    ProgressBar extractProgressBar;
    TextView extractStatusText;

    /// <summary>Initializes a new <see cref="ExtractorTabController"/> bound to <paramref name="ui"/>.</summary>
    public ExtractorTabController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public int SelectedExtractMode { get; internal set; }
    public int SelectedExtractBitDepth { get; internal set; } = 1; // 0 = 16-bit, 1 = 24-bit, 2 = 32-bit float
    public Button ExtractBtn => extractBtn;
    public Button CancelExtractBtn => cancelExtractBtn;
    public OneUiSwitch ExtractJsonCheck => extractJsonCheck;
    public OneUiSwitch ExtractResidualCheck => extractResidualCheck;
    public List<Button> ExtractBitButtons => extractBitButtons;
    internal IReadOnlyList<(int index, OneUiSwitch box)> ExtractCheckboxes => extractCheckboxes;
    internal ProgressBar ExtractProgressBar => extractProgressBar;
    internal TextView ExtractStatusText => extractStatusText;
    internal LinearLayout ExtractedFilesContainer => extractedFilesContainer;

    ExtractorWorkflowController Workflow => ui.Controllers.GetOrCreate(() => new ExtractorWorkflowController(ui));

    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;

    /// <summary>Builds the standalone Extractor tab page with cutout padding.</summary>
    public LinearLayout BuildExtractorTab() {
        LinearLayout page = new(ui.Activity) { Orientation = Orientation.Vertical };
        ui.Export.ConverterClassic.ApplyTabPageCutoutPadding(page);
        page.AddView(BuildExtractorTabContent());
        return page;
    }

    /// <summary>Builds the Extractor sub-tab content cards (mode selector, options, checklist, progress, output list).</summary>
    public LinearLayout BuildExtractorTabContent() {
        MainActivity host = ui.Host;
        LinearLayout page = new(ui.Activity) { Orientation = Orientation.Vertical };

        // WorkspaceSourceBar is hoisted stationary above contentFrame across non-Play tabs
        LinearLayout card = ui.Shell.Helpers.Card(S["ExtractTitle"], OneUiIconType.Scissors, OneUiTheme.IconStemsCalib);
        TextView desc = ui.Shell.Helpers.Label(S["ExtractDesc"], 12f, OneUiTheme.TextSub);
        desc.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        card.AddView(desc);

        // One UI 9 Grouped Goal Cards for Extraction Modes
        LinearLayout modeHeaderRow = ui.Shell.Helpers.HRow();
        modeHeaderRow.AddView(ui.Shell.Helpers.Label(S["ExtractMode"], 12f, ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        modeHeaderRow.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["ExtractMode"].TrimEnd(':'), S["TipExtractModesAll"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        card.AddView(modeHeaderRow);

        extractModeRows.Clear();
        (string goalHeader, (int modeIdx, string title, string sub)[] items)[] goalGroups = [
            (S["ExtractGoalRawTitle"], [
                (0, S["ModeRawStems"], S["ModeRawStemsSub"]),
                (3, S["ModeRawBitstreamClean"], S["ModeRawBitstreamSub"])
            ]),
            (S["ExtractGoalSpatialTitle"], [
                (1, S["ModeSpatialEach"], S["ModeSpatialEachSub"]),
                (2, S["Mode3DCombined"], S["Mode3DCombinedSub"])
            ]),
            (S["ExtractGoalNeuralTitle"], [
                (4, S["ModeNeuralStemsClean"], S["ModeNeuralStemsSub"])
            ]),
            (S["ExtractGoalRestoreTitle"], [
                (5, S["ModeNeuralRestorerClean"], S["ModeNeuralRestorerSub"]),
                (6, S["ModeLgsrHybridStemsClean"], S["ModeLgsrHybridStemsSub"])
            ])
        ];

        for (int g = 0; g < goalGroups.Length; g++) {
            var (goalHeader, items) = goalGroups[g];
            if (g > 0) {
                ui.Shell.Helpers.AddDivider(card);
            }
            LinearLayout goalCard = new(ui.Activity) { Orientation = Orientation.Vertical };
            goalCard.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));

            TextView goalHdrTv = ui.Shell.Helpers.Label(goalHeader, 11.3f, OneUiTheme.PeachText);
            goalHdrTv.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
            goalHdrTv.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
            goalCard.AddView(goalHdrTv);

            for (int i = 0; i < items.Length; i++) {
                var (modeIdx, modeTitle, modeSub) = items[i];
                if (i > 0) {
                    ui.Shell.Helpers.AddDivider(goalCard);
                }
                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8));
                OneUiTheme.AttachRecoil(row, 0.98f);

                View radioDot = new(ui.Activity);
                LinearLayout textCol = new(ui.Activity) { Orientation = Orientation.Vertical };
                TextView modeTv = ui.Shell.Helpers.Label(modeTitle, 12.8f, ColText);
                modeTv.SetIncludeFontPadding(false);
                TextView subTv = ui.Shell.Helpers.Label(modeSub, 11.1f, OneUiTheme.TextSub);
                textCol.AddView(modeTv);
                textCol.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(2)
                });

                row.AddView(radioDot, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) { RightMargin = ui.Shell.Helpers.Dp(10) });
                row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                int capturedIdx = modeIdx;
                row.Click += (_, _) => {
                    if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD) {
                        return;
                    }
                    SelectedExtractMode = capturedIdx;
                    RefreshExtractModeUi();
                };
                extractModeRows.Add((modeIdx, row, radioDot, modeTv, subTv));
                goalCard.AddView(row);
            }

            card.AddView(goalCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                TopMargin = ui.Shell.Helpers.Dp(6),
                BottomMargin = g == goalGroups.Length - 1 ? ui.Shell.Helpers.Dp(10) : ui.Shell.Helpers.Dp(2)
            });
        }

        // Live Slot 7 AI Processing Chain Preview Card (with ONNX & Lossless Twin Readiness Badges)
        extractAiChainCard = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        extractAiChainCard.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity,
            OneUiTheme.WithAlpha(OneUiTheme.IconAtmosUpmix, 28),
            18f,
            OneUiTheme.WithAlpha(OneUiTheme.IconAtmosUpmix, 110),
            1f);
        extractAiChainCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

        TextView aiCardTitle = ui.Shell.Helpers.Label(S["ExtractAiChainCardTitle"], 11.8f, OneUiTheme.PeachText);
        aiCardTitle.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        extractAiChainCard.AddView(aiCardTitle);

        extractAiChainSummaryText = ui.Shell.Helpers.Label("", 11.4f, ColText);
        extractAiChainSummaryText.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(8));
        extractAiChainCard.AddView(extractAiChainSummaryText);

        extractAiModelPickerBtn = ui.Shell.Helpers.PillButton(S["AiPickerLaunchBtn"], () => ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog());
        extractAiModelPickerBtn.TextSize = 11.2f;
        extractAiModelPickerBtn.SetSingleLine(true);
        extractAiModelPickerBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        extractAiChainCard.AddView(extractAiModelPickerBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        extractBadgeRow = ui.Shell.Helpers.HRow();
        extractBadgeRow.Visibility = ViewStates.Gone;
        extractBadgeOnnxBtn = ui.Shell.Helpers.PillButton(S["StudioBadgeOnnxMissing"], ui.Export.ConverterTab.OnOnnxReadinessBadgeClicked);
        extractBadgeTwinBtn = ui.Shell.Helpers.PillButton(S["StudioBadgeTwinNone"], ui.Export.ConverterTab.OnTwinReadinessBadgeClicked);
        extractBadgeOnnxBtn.TextSize = 11f;
        extractBadgeTwinBtn.TextSize = 11f;
        extractBadgeRow.AddView(extractBadgeOnnxBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        extractBadgeRow.AddView(extractBadgeTwinBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        extractAiChainCard.AddView(extractBadgeRow);

        card.AddView(extractAiChainCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });

        // One UI 9 Segmented Capsule Pills for Bit Depth (hidden/disabled in Mode 3 Raw Bitstream)
        extractBitSection = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        extractBitSection.AddView(ui.Shell.Helpers.Label(S["BitDepthLabel"], 12f, ColMuted));
        LinearLayout bitRow = ui.Shell.Helpers.HRow();
        bitRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(8));
        extractBitButtons.Clear();
        string[] bitLabels = [S["BitDepth16Pcm"], S["BitDepth24Pcm"], S["BitDepth32Float"]];
        for (int i = 0; i < bitLabels.Length; i++) {
            int bitIdx = i;
            Button bb = ui.Shell.Helpers.PillButton(bitLabels[i], () => {
                if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || SelectedExtractMode == 3) {
                    return;
                }
                SelectedExtractBitDepth = bitIdx;
                RefreshExtractBitButtonsUi();
            });
            bb.TextSize = 11.4f;
            bb.SetMinimumWidth(0);
            bb.SetPadding(ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(9));
            extractBitButtons.Add(bb);
            bitRow.AddView(bb, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                RightMargin = i < bitLabels.Length - 1 ? ui.Shell.Helpers.Dp(8) : 0
            });
        }
        extractBitSection.AddView(bitRow);
        card.AddView(extractBitSection);
        RefreshExtractBitButtonsUi();

        // Mode 0 only: 3D object trajectory metadata (.json)
        extractJsonCheck = new OneUiSwitch(ui.Activity) {
            Text = S["ExportJsonCheck"],
            Checked = true,
            TextSize = 12.5f
        };
        extractJsonCheck.SetTextColor(ColText);
        extractJsonCheckWrap = ui.Shell.Helpers.WrapControlWithHelp(extractJsonCheck, S["ExportJsonCheck"], S["TipExtractJson"], bottomMarginDp: 4);
        card.AddView(extractJsonCheckWrap);

        // Mode 6 only: Dedicated Atmos-exclusive residual stem toggle (never hijacking extractJsonCheck!)
        extractResidualCheck = new OneUiSwitch(ui.Activity) {
            Text = S["ExportResidualTrackCheck"],
            Checked = true,
            TextSize = 12.5f
        };
        extractResidualCheck.SetTextColor(ColText);
        extractResidualCheckWrap = ui.Shell.Helpers.WrapControlWithHelp(extractResidualCheck, S["ExportResidualTrackCheck"], S["TipExtractResidual"], bottomMarginDp: 4);
        card.AddView(extractResidualCheckWrap);

        // Modes 0..2 only: Quick selection pills & per-channel/object checklist
        extractSelectionSection = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        ui.Shell.Helpers.AddDivider(extractSelectionSection);
        HorizontalScrollView selScroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout selRow = ui.Shell.Helpers.HRow();
        selRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8));
        selRow.AddView(QuickSelBtn(S["SelectAll"], () => SetExtractSelection(_ => true)));
        selRow.AddView(QuickSelBtn(S["Select3D"], item => item.IsDynamicObject));
        selRow.AddView(QuickSelBtn(S["SelectBeds"], item => item.IsBed));
        selRow.AddView(QuickSelBtn(S["InvertSel"], () => {
            foreach (var (_, box) in extractCheckboxes) {
                box.Checked = !box.Checked;
            }
        }));
        selScroll.AddView(selRow);
        extractSelectionSection.AddView(selScroll);

        extractorChecklistContainer = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        extractSelectionSection.AddView(extractorChecklistContainer);
        card.AddView(extractSelectionSection);

        LinearLayout actionRow = ui.Shell.Helpers.HRow();
        actionRow.SetPadding(0, ui.Shell.Helpers.Dp(12), 0, ui.Shell.Helpers.Dp(8));
        extractBtn = ui.Shell.Helpers.PrimaryButton(S["ExtractBtn"], () => Workflow.StartExtraction());
        cancelExtractBtn = ui.Shell.Helpers.PillButton(S["CancelBtn"], () => ui.ShellState.activeCts?.Cancel());
        cancelExtractBtn.Enabled = false;
        actionRow.AddView(extractBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 2.2f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        actionRow.AddView(cancelExtractBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        card.AddView(actionRow);

        extractProgressBar = new ProgressBar(ui.Activity, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000,
            Progress = 0
        };
        OneUiTheme.StyleProgressBar(ui.Activity, extractProgressBar);
        card.AddView(extractProgressBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(14)) { TopMargin = ui.Shell.Helpers.Dp(4) });

        extractStatusText = ui.Shell.Helpers.Label(S["Ready"], 12f, OneUiTheme.IconSystemInfo);
        extractStatusText.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(4));
        card.AddView(extractStatusText);

        page.AddView(card);

        LinearLayout outCard = ui.Shell.Helpers.Card(S["ExtractOutputCardTitle"], OneUiIconType.Folder, OneUiTheme.IconStudioExport);
        extractedFilesContainer = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        outCard.AddView(extractedFilesContainer);
        page.AddView(outCard);

        RefreshExtractModeUi();
        RefreshExtractorChecklist();
        PopulateExtractedFiles(null);
        return page;
    }

    /// <summary>Updates extraction mode selection visuals and dependent option sections.</summary>
    public void RefreshExtractModeUi() {
        for (int i = 0; i < extractModeRows.Count; i++) {
            var (modeIdx, row, dot, title, subtitle) = extractModeRows[i];
            bool sel = modeIdx == SelectedExtractMode;
            row.Background = sel
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ColAccent, 56), 14f)
                : null;
            dot.Background = sel
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, ColAccent, OneUiTheme.PillCornerDp, ColText, 3f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Transparent, OneUiTheme.PillCornerDp, OneUiTheme.TextMuted, 1.5f);
            title.SetTypeface(null, sel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            title.SetTextColor(sel ? ColText : OneUiTheme.TextSecondary);
            subtitle.SetTextColor(sel ? OneUiTheme.TextSecondary : OneUiTheme.TextMuted);
        }

        bool isRawBitstream = SelectedExtractMode == 3;
        if (extractBitSection != null) {
            extractBitSection.Visibility = isRawBitstream ? ViewStates.Gone : ViewStates.Visible;
        }
        for (int i = 0; i < extractBitButtons.Count; i++) {
            extractBitButtons[i].Enabled = !ui.ShellState.isOperationRunning && !isRawBitstream;
        }

        if (extractJsonCheckWrap != null) {
            extractJsonCheckWrap.Visibility = SelectedExtractMode == 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (extractResidualCheckWrap != null) {
            extractResidualCheckWrap.Visibility = SelectedExtractMode == 6 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (extractSelectionSection != null) {
            extractSelectionSection.Visibility = SelectedExtractMode <= 2 ? ViewStates.Visible : ViewStates.Gone;
        }

        RefreshExtractAiChainPreviewUi();
    }

    /// <summary>Updates the Slot 7 AI chain preview summary and ONNX/Lossless Twin readiness badges.</summary>
    public void RefreshExtractAiChainPreviewUi() {
        AppSettingsStore store = ui.Store;
        if (ui.ShellState.uiDestroyed || extractAiChainCard == null || store == null) {
            return;
        }
        int mode = SelectedExtractMode;
        bool isAiMode = mode >= 4;
        extractAiChainCard.Visibility = isAiMode ? ViewStates.Visible : ViewStates.Gone;
        if (!isAiMode) {
            return;
        }

        ui.Settings.HubNav.EnsureOnnxModelCacheWarmedHook();
        NeuralAudioConfig neuralCfg = store.BuildNeuralAudioConfig();
        bool neuralKaraokeAtmos = mode == 4 && neuralCfg.SpatialKaraokeEnabled && ui.TrackSourceItems.Count > 2;
        NeuralPipelineGoal goal = mode == 5
            ? NeuralPipelineGoal.LosslessResidualRestore
            : (neuralKaraokeAtmos
                ? NeuralPipelineGoal.SpatialKaraoke
                : NeuralPipelineGoal.StemSeparation);
        OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot catalogSnap =
            OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(ui.Activity);
        NeuralExecutionPlan plan = ui.NeuralOrchestrator?.BuildPreviewPlan(
            goal, neuralCfg, catalogSnap.InstalledModels, catalogSnap.InstalledModelPaths);
        string modelId = mode == 5
            ? neuralCfg.ActiveRestorerModelId
            : (neuralKaraokeAtmos ? neuralCfg.ActiveKaraokeModelId : neuralCfg.ActiveStemModelId);
        string modelPath = OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(ui.Activity).ResolvePath(modelId);
        bool runtimeReady = OnnxRuntimeInstallerService.IsRuntimeInstalledCached(ui.Activity);
        bool modelReady = runtimeReady && ((plan != null && plan.IsRunnable) || !string.IsNullOrEmpty(modelPath));

        if (extractAiChainSummaryText != null) {
            if (plan != null && !string.IsNullOrEmpty(plan.Summary) && plan.IsRunnable) {
                extractAiChainSummaryText.Text = string.Format(S["NeuralPlanPreviewFmt"], plan.Summary);
                extractAiChainSummaryText.SetTextColor(OneUiTheme.IconSystemInfo);
            } else if (!string.IsNullOrEmpty(modelPath)) {
                extractAiChainSummaryText.Text = string.Format(S["NeuralPlanPreviewFmt"], Path.GetFileNameWithoutExtension(modelPath));
                extractAiChainSummaryText.SetTextColor(OneUiTheme.IconSystemInfo);
            } else {
                extractAiChainSummaryText.Text = S["ExtractAiChainNoModel"];
                extractAiChainSummaryText.SetTextColor(OneUiTheme.PeachText);
            }
        }

        if (extractAiModelPickerBtn != null) {
            extractAiModelPickerBtn.Text = ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText();
        }

        bool showOnnxErr = !modelReady;
        if (extractBadgeOnnxBtn != null) {
            extractBadgeOnnxBtn.Visibility = showOnnxErr ? ViewStates.Visible : ViewStates.Gone;
            if (showOnnxErr) {
                ui.Export.ConverterTab.StyleReadinessBadge(extractBadgeOnnxBtn, S["StudioBadgeOnnxMissing"], OneUiTheme.FunctionalOrange, true);
            }
        }

        bool twinSynced = ui.Export.ConverterTrackInfo.IsLosslessTwinSynced(out _);
        LgsrDiagnostics lgsr = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool showTwinErr = mode == 6 && !twinSynced &&
            lgsr.State != LosslessTwinVerificationState.BypassedAlreadyLossless;
        if (extractBadgeTwinBtn != null) {
            extractBadgeTwinBtn.Visibility = showTwinErr ? ViewStates.Visible : ViewStates.Gone;
            if (showTwinErr) {
                ui.Export.ConverterTab.StyleReadinessBadge(extractBadgeTwinBtn, S["StudioBadgeTwinNone"], OneUiTheme.PeachText, true);
            }
        }
        if (extractBadgeRow != null) {
            extractBadgeRow.Visibility = (showOnnxErr || showTwinErr) ? ViewStates.Visible : ViewStates.Gone;
            if (extractBadgeOnnxBtn?.LayoutParameters is LinearLayout.LayoutParams lpOnnx) {
                lpOnnx.RightMargin = (showOnnxErr && showTwinErr) ? ui.Shell.Helpers.Dp(6) : 0;
                extractBadgeOnnxBtn.LayoutParameters = lpOnnx;
            }
        }
    }

    /// <summary>Updates bit-depth segmented pill visual selection state.</summary>
    public void RefreshExtractBitButtonsUi() {
        for (int i = 0; i < extractBitButtons.Count; i++) {
            bool sel = i == SelectedExtractBitDepth;
            Button b = extractBitButtons[i];
            b.Background = sel
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ColAccent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            b.SetTextColor(sel ? OneUiTheme.OnPrimary : ColText);
            b.SetTypeface(null, sel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }
    }

    Button QuickSelBtn(string text, Func<TrackSourceItem, bool> predicate) =>
        QuickSelBtn(text, () => SetExtractSelection(predicate));

    Button QuickSelBtn(string text, Action onClick) {
        MainActivity host = ui.Host;
        Button b = ui.Shell.Helpers.PillButton(text, onClick);
        b.TextSize = 11.5f;
        b.SetPadding(ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(7));
        b.SetMinimumHeight(ui.Shell.Helpers.Dp(36));
        b.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            RightMargin = ui.Shell.Helpers.Dp(6)
        };
        return b;
    }

    /// <summary>Applies <paramref name="predicate"/> to update checked state across extractor source items.</summary>
    public void SetExtractSelection(Func<TrackSourceItem, bool> predicate) {
        IReadOnlyList<TrackSourceItem> sources = ui.TrackSourceItems;
        foreach (var (idx, box) in extractCheckboxes) {
            if (idx >= 0 && idx < sources.Count) {
                box.Checked = predicate(sources[idx]);
            }
        }
    }

    /// <summary>Rebuilds the extractor per-channel/object checklist and triggers any pending TrueHD auto-resume.</summary>
    public void RefreshExtractorChecklist() {
        if (extractorChecklistContainer == null) {
            return;
        }
        extractorChecklistContainer.RemoveAllViews();
        extractCheckboxes.Clear();

        IReadOnlyList<TrackSourceItem> sources = ui.TrackSourceItems;
        if (sources.Count == 0) {
            extractorChecklistContainer.AddView(ui.Shell.Helpers.Label(S["NoTrack"], 12f, ColMuted));
        } else {
            foreach (TrackSourceItem item in sources) {
                OneUiSwitch cb = new(ui.Activity) {
                    Text = item.Name,
                    Checked = true,
                    TextSize = 12.5f
                };
                cb.SetTextColor(item.IsDynamicObject ? OneUiTheme.DynamicObject : ColText);
                extractorChecklistContainer.AddView(cb);
                extractCheckboxes.Add((item.Index, cb));
            }
        }

        RefreshExtractAiChainPreviewUi();
        if (extractedFilesContainer != null && !ui.ShellState.isOperationRunning && extractedFilesContainer.ChildCount <= 1) {
            PopulateExtractedFiles(null);
        }

        Workflow.TryResumePendingTrueHDExtraction();
    }

    /// <summary>Populates the extracted files output card with play/share action rows or an empty-state hint.</summary>
    public void PopulateExtractedFiles(List<string> paths) {
        if (extractedFilesContainer == null) {
            return;
        }
        MainActivity host = ui.Host;
        extractedFilesContainer.RemoveAllViews();
        if (paths == null || paths.Count == 0) {
            string emptyMsg = ui.Media.Binding.GetActiveTrack() == null
                ? S["ExtractOutputEmptyNoTrack"]
                : S["ExtractOutputEmptyReady"];
            TextView emptyTv = ui.Shell.Helpers.Label(emptyMsg, 12f, OneUiTheme.TextMuted);
            emptyTv.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6));
            extractedFilesContainer.AddView(emptyTv);
            return;
        }
        foreach (string path in paths) {
            string localPath = path;
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 18f);
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(9));
            LinearLayout.LayoutParams lp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            };

            TextView nameTv = ui.Shell.Helpers.Label(Path.GetFileName(localPath), 12f, ColText);
            row.AddView(nameTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            if (localPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) {
                LinearLayout playBtn = OneUiPillFactory.CreateIconActionPill(ui.Activity, OneUiIconType.Play, null, () => {
                    try {
                        ui.Media.Loader.OpenLocalPathWithFallbackAsync(localPath, switchToTab: 0);
                    } catch (Exception ex) {
                        ui.Shell.Helpers.ShowError(ex.Message);
                    }
                }, primary: true);
                row.AddView(playBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                    RightMargin = ui.Shell.Helpers.Dp(6)
                });
            }

            LinearLayout shareBtn = OneUiPillFactory.CreateIconActionPill(ui.Activity, OneUiIconType.Share, null, () => ui.Export.JobRunner.ShareLocalFile(localPath));
            row.AddView(shareBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            extractedFilesContainer.AddView(row, lp);
        }
    }
}
