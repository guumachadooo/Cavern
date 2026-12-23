using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models.RenderTargets;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Owns the unified Export tab shell, sub-mode switcher (Master | Convert | Extract | Tools),
/// local source file bar updates, queue badge synchronization, and processing/progress UI state.
/// </summary>
public sealed class ExportTabController {
    readonly MainUiContext ui;

    internal LinearLayout ExportSourceBarHost { get; private set; }
    internal LinearLayout ExportExtractSection { get; private set; }
    internal LinearLayout ExportUnifiedQueueCard { get; private set; }
    internal LinearLayout ExportFooterCard { get; private set; }
    internal Button ExportProcessQueueBtn { get; private set; }
    internal TextView ExportQueueBadgeTv { get; private set; }
    internal List<Button> ExportSubModeBtns { get; } = [];
    internal int SelectedExportSubMode { get; private set; }

    internal List<Button> StudioWorkflowPillBtns { get; } = [];
    internal LinearLayout StudioMasterSection { get; private set; }
    internal LinearLayout StudioQueueSection { get; private set; }
    internal int SelectedStudioWorkflow { get; private set; }

    internal Button StudioQueueAddInQueueTabBtn { get; private set; }
    internal Button StudioBatchAddBtn { get; private set; }
    internal Button StudioQueueRemoveBtn { get; private set; }

    internal DateTime PipelineStartedUtc { get; set; } = DateTime.MinValue;
    internal int LastPipelineStageIndex { get; set; } = -1;

    /// <summary>Initializes a new <see cref="ExportTabController"/> bound to <paramref name="ui"/>.</summary>
    public ExportTabController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ConverterTabController ConverterTab => ui.Controllers.GetOrCreate(() => new ConverterTabController(ui));
    ConverterClassicController ConverterClassic => ui.Controllers.GetOrCreate(() => new ConverterClassicController(ui));

    /// <summary>
    /// Unified Export Workbench (W55.4.3): merges legacy Studio (Master + Convert) and Stems (Extract)
    /// under a single Export tab with a local Source File bar, 3-way Master | Convert | Extract switcher,
    /// and a shared unified Batch Queue card.
    /// </summary>
    public LinearLayout BuildUnifiedExportTab() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;

        LinearLayout page = new(host) { Orientation = Orientation.Vertical };
        ConverterClassic.ApplyTabPageCutoutPadding(page);

        // 1. Local Source File Bar (replaces removed global workspaceChromeHost)
        ExportSourceBarHost = new LinearLayout(host) { Orientation = Orientation.Vertical };
        ExportSourceBarHost.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        ExportSourceBarHost.AddView(
            ui.Shell.RootLayout.CreateWorkspaceSourceBar(),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        page.AddView(ExportSourceBarHost);

        // 2. Top-level One UI 9 Segmented Switcher (Master | Convert | Extract | Tools) + Conditional Readiness Card
        LinearLayout modeCard = ui.Shell.Helpers.Card();
        string[] subModeNames = [
            s["ExportSubModeMaster"],
            s["ExportSubModeConvert"],
            s["ExportSubModeExtract"],
            s["ExportSubModeTools"]
        ];

        LinearLayout segCapsule = new(host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        segCapsule.SetGravity(GravityFlags.CenterVertical);
        segCapsule.Background = OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp, OneUiTheme.BorderSubtle, 1f);
        segCapsule.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(4));

        ExportSubModeBtns.Clear();
        StudioWorkflowPillBtns.Clear();
        for (int i = 0; i < subModeNames.Length; i++) {
            int capturedIdx = i;
            Button pill = ui.Shell.Helpers.PillButton(subModeNames[i], () => SelectExportSubMode(capturedIdx), active: i == SelectedExportSubMode);
            pill.TextSize = 11.0f;
            pill.SetSingleLine(true);
            pill.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            pill.SetPadding(ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(8));
            ExportSubModeBtns.Add(pill);
            StudioWorkflowPillBtns.Add(pill);
            segCapsule.AddView(pill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                RightMargin = i < subModeNames.Length - 1 ? ui.Shell.Helpers.Dp(3) : 0
            });
        }
        modeCard.AddView(segCapsule);

        ConverterTab.BuildReadinessViews(modeCard);
        page.AddView(modeCard);

        // 3. Sub-Mode 0: Master (Studio Spatial Mastering & Vocal Performance Recorder)
        StudioMasterSection = new LinearLayout(host) { Orientation = Orientation.Vertical };
        StudioMasterSection.AddView(ui.Export.StudioPerf.BuildStudioPerformanceRecorderCard());
        StudioMasterSection.AddView(ui.Export.StudioCards.BuildStudioComposableExportCard());
        page.AddView(StudioMasterSection);

        // 4. Sub-Mode 1: Convert (System Target + Codec/Container + Pro Options)
        page.AddView(ConverterClassic.BuildClassicConvertSection());

        // 5. Sub-Mode 2: Extract (Stem & AI Object Separation)
        ExportExtractSection = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        ExportExtractSection.AddView(ui.Export.ExtractorTab.BuildExtractorTabContent());
        page.AddView(ExportExtractSection);

        // 5b. Sub-Mode 3: Tools (ADMValidator, EnhancedAC3Merger, WAVChannelReorderer, --override-bed, --extract, --mlp-presentation)
        page.AddView(ui.Sound.ExportTools.BuildExportToolsSection());

        // 6. Primary Action, 4-Stage Pipeline Progress, Cancel, Locate/Share/Play Footer (Master & Convert)
        ExportFooterCard = ConverterClassic.BuildStudioFooterCard();
        page.AddView(ExportFooterCard);

        // 7. Unified Shared Batch Queue Card (accessible across Master | Convert | Extract)
        StudioQueueSection = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Visible
        };
        ExportUnifiedQueueCard = ui.Shell.Helpers.Card(s["QueueTitle"], OneUiIconType.Queue, OneUiTheme.IconAtmosUpmix);
        LinearLayout qMetaRow = ui.Shell.Helpers.HRow();
        qMetaRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        ExportQueueBadgeTv = ui.Shell.Helpers.Label(s["QueueEmpty"], 11.5f, OneUiTheme.TextSub);
        qMetaRow.AddView(ExportQueueBadgeTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        ExportUnifiedQueueCard.AddView(qMetaRow);

        ui.Settings.Queue.QueueListContainer = new LinearLayout(host) { Orientation = Orientation.Vertical };
        ExportUnifiedQueueCard.AddView(ui.Settings.Queue.QueueListContainer);

        LinearLayout qRow1 = ui.Shell.Helpers.HRow();
        qRow1.SetPadding(0, ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(6));
        StudioQueueAddInQueueTabBtn = ui.Shell.Helpers.PillButton(s["AddQueueBtn"], ui.Settings.Queue.AddCurrentToQueue);
        StudioBatchAddBtn = ui.Shell.Helpers.PillButton(s["BatchAddBtn"], () => ui.Shell.Explorer.OpenMultiFilesWithExplorer(ui.Settings.Queue.AddLocalPathsToQueue));
        qRow1.AddView(StudioQueueAddInQueueTabBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        qRow1.AddView(StudioBatchAddBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        ExportUnifiedQueueCard.AddView(qRow1);

        LinearLayout qRow2 = ui.Shell.Helpers.HRow();
        ExportProcessQueueBtn = ui.Shell.Helpers.PrimaryButton(s["ProcessQueueBtn"], ui.Settings.Queue.StartQueueProcessing);
        StudioQueueRemoveBtn = ui.Shell.Helpers.PillButton(s["RemoveQueueBtn"], ui.Settings.Queue.RemoveLastFromQueue);
        qRow2.AddView(ExportProcessQueueBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.5f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        qRow2.AddView(StudioQueueRemoveBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        ExportUnifiedQueueCard.AddView(qRow2);

        StudioQueueSection.AddView(ExportUnifiedQueueCard);
        page.AddView(StudioQueueSection);

        ui.Settings.Queue.RefreshQueueList();
        ConverterTab.RefreshConverterTabState();
        SelectExportSubMode(SelectedExportSubMode);
        return page;
    }

    public void SelectExportSubMode(int modeIndex) {
        MainActivity host = ui.Host;
        SelectedExportSubMode = Math.Clamp(modeIndex, 0, 3);
        SelectedStudioWorkflow = SelectedExportSubMode;

        for (int i = 0; i < ExportSubModeBtns.Count; i++) {
            bool sel = i == SelectedExportSubMode;
            Button b = ExportSubModeBtns[i];
            b.Background = sel
                ? OneUiTheme.CreateRippleRoundedDrawable(host, ui.ColAccent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateRoundedDrawable(host, Color.Transparent, OneUiTheme.PillCornerDp);
            b.SetTextColor(sel ? OneUiTheme.OnPrimary : ui.ColText);
            b.SetTypeface(null, sel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }

        if (StudioMasterSection != null) {
            StudioMasterSection.Visibility = SelectedExportSubMode == 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ConverterClassic.StudioClassicSection != null) {
            ConverterClassic.StudioClassicSection.Visibility = SelectedExportSubMode == 1 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ExportExtractSection != null) {
            ExportExtractSection.Visibility = SelectedExportSubMode == 2 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.Sound.ExportTools.ExportToolsSection != null) {
            ui.Sound.ExportTools.ExportToolsSection.Visibility = SelectedExportSubMode == 3 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ExportFooterCard != null) {
            ExportFooterCard.Visibility = SelectedExportSubMode >= 2 ? ViewStates.Gone : ViewStates.Visible;
        }
        if (StudioQueueSection != null) {
            StudioQueueSection.Visibility = SelectedExportSubMode == 3 ? ViewStates.Gone : ViewStates.Visible;
        }

        ui.Settings.Queue.RefreshQueueList();
        ConverterTab.RefreshStudioPrimaryCtaUi();
        ConverterTab.RefreshStudioReadinessUi();
        if (SelectedExportSubMode == 2) {
            ui.Export.ExtractorTab.RefreshExtractAiChainPreviewUi();
        }
    }

    public void SetStudioWorkflowMode(int modeIdx) => SelectExportSubMode(modeIdx);

    public void RefreshExportSourceFileBar(string displayName, string subtitle) {
        if (!string.IsNullOrWhiteSpace(displayName)) {
            ui.Shell.RootLayout.SetWorkspaceHeaderText(displayName);
        }
        if (subtitle != null) {
            ui.Shell.RootLayout.SetWorkspaceSummaryText(subtitle);
        }
    }

    public void SyncUnifiedExportQueueUi() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        int qCount = ui.RenderQueue?.Jobs.Count ?? 0;
        bool busy = ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive;
        if (ExportQueueBadgeTv != null) {
            ExportQueueBadgeTv.Text = qCount > 0
                ? string.Format(s["ExportQueueCountFmt"], qCount)
                : s["QueueEmpty"];
        }
        if (ExportProcessQueueBtn != null) {
            ExportProcessQueueBtn.Text = qCount > 0 ? $"{s["ProcessQueueBtn"]} ({qCount})" : s["ProcessQueueBtn"];
            ExportProcessQueueBtn.Enabled = !busy && qCount > 0;
        }
    }

    public void SetRunningUiState(bool running) {
        MainActivity host = ui.Host;
        ConverterClassicController classic = ConverterClassic;
        ConverterTabController convTab = ConverterTab;

        if (classic.RenderBtn != null) classic.RenderBtn.Enabled = !running;
        if (convTab.StudioW12ExportBtn != null) convTab.StudioW12ExportBtn.Enabled = !running;
        if (convTab.StudioW12BatchBtn != null) convTab.StudioW12BatchBtn.Enabled = !running;
        if (classic.SelectTargetBtn != null) classic.SelectTargetBtn.Enabled = !running;
        if (classic.ApplyRoomToExportCheck != null) classic.ApplyRoomToExportCheck.Enabled = !running;
        if (classic.StudioQueueAddBtn != null) classic.StudioQueueAddBtn.Enabled = !running;
        if (StudioQueueAddInQueueTabBtn != null) StudioQueueAddInQueueTabBtn.Enabled = !running;
        if (StudioBatchAddBtn != null) StudioBatchAddBtn.Enabled = !running;
        if (StudioQueueRemoveBtn != null) StudioQueueRemoveBtn.Enabled = !running;
        if (classic.StudioMetaBtn != null) classic.StudioMetaBtn.Enabled = !running;
        if (classic.StudioReportBtn != null) classic.StudioReportBtn.Enabled = !running;
        if (classic.WiringBtn != null) {
            classic.WiringBtn.Enabled = !running && host.RenderTarget is not DriverRenderTarget && host.RenderTarget is not VirtualizerRenderTarget;
        }
        for (int i = 0; i < StudioWorkflowPillBtns.Count; i++) {
            StudioWorkflowPillBtns[i].Enabled = !running;
        }
        ui.Export.Studio.SetStudioExportControlsBusy(running);
        if (classic.ExportFormatSelector != null) {
            classic.ExportFormatSelector.Enabled = !running;
            classic.ExportFormatSelector.Alpha = running ? 0.55f : 1f;
        }
        if (classic.ContainerSelector != null) {
            classic.ContainerSelector.Enabled = !running;
            classic.ContainerSelector.Alpha = running ? 0.55f : 1f;
        }
        if (classic.CancelRenderBtn != null) classic.CancelRenderBtn.Enabled = running || ExportMediaProcessingService.IsExportActive;
        if (ui.Export.ExtractorTab.ExtractBtn != null) ui.Export.ExtractorTab.ExtractBtn.Enabled = !running;
        if (ui.Export.ExtractorTab.CancelExtractBtn != null) ui.Export.ExtractorTab.CancelExtractBtn.Enabled = running;
        if (ui.Export.ExtractorTab.ExtractJsonCheck != null) ui.Export.ExtractorTab.ExtractJsonCheck.Enabled = !running;
        if (ui.Export.ExtractorTab.ExtractResidualCheck != null) ui.Export.ExtractorTab.ExtractResidualCheck.Enabled = !running;
        for (int i = 0; i < ui.Export.ExtractorTab.ExtractBitButtons.Count; i++) {
            ui.Export.ExtractorTab.ExtractBitButtons[i].Enabled = !running && ui.Export.ExtractorTab.SelectedExtractMode != 3;
        }
        if (running) {
            PipelineStartedUtc = DateTime.UtcNow;
            LastPipelineStageIndex = 0;
            UpdatePipelineStageVisuals(0, 0.0, isCompleted: false, visible: true);
        } else if (classic.PipelineStageContainer != null && LastPipelineStageIndex < 0) {
            classic.PipelineStageContainer.Visibility = ViewStates.Gone;
        }
        convTab.RefreshStudioPrimaryCtaUi();
    }

    public void SetConvertStatus(string text, double progress) {
        ConverterClassicController classic = ConverterClassic;
        if (classic.ConvertStatusText != null) {
            classic.ConvertStatusText.Text = text ?? "";
        }
        if (classic.ConvertProgressBar != null) {
            if (progress < 0) {
                classic.ConvertProgressBar.Indeterminate = true;
            } else {
                classic.ConvertProgressBar.Indeterminate = false;
                classic.ConvertProgressBar.Progress = Math.Clamp((int)Math.Round(progress * 1000.0), 0, 1000);
            }
        }
        bool isOperationRunning = ui.ShellState.isOperationRunning;
        bool isDone = !isOperationRunning && progress >= 0.999;
        bool shouldShow = isOperationRunning || isDone;
        if (shouldShow) {
            int stage = ResolvePipelineStageIndex(text ?? "", progress, isDone);
            LastPipelineStageIndex = stage;
            UpdatePipelineStageVisuals(stage, progress, isDone, visible: true);
        } else if (classic.PipelineStageContainer != null) {
            LastPipelineStageIndex = -1;
            classic.PipelineStageContainer.Visibility = ViewStates.Gone;
        }
    }

    public static int ResolvePipelineStageIndex(string statusText, double progress, bool isDone) {
        if (isDone) {
            return 4;
        }
        string t = (statusText ?? "").ToLowerInvariant();
        if (t.Contains("encod") || t.Contains("mux") || t.Contains("flac") || t.Contains("export") ||
            t.Contains("saving") || t.Contains("salvando") || t.Contains("finaliz") || t.Contains("merging") ||
            t.Contains("gravando") || t.Contains("packing")) {
            return 3;
        }
        if (t.Contains("render") || t.Contains("spatial") || t.Contains("espacial") || t.Contains("upmix") ||
            t.Contains("binaural") || t.Contains("atmos") || t.Contains("master") || t.Contains("convolv") ||
            t.Contains("loudness") || t.Contains("iamf")) {
            return 2;
        }
        if (t.Contains("neural") || t.Contains("onnx") || t.Contains("scnet") || t.Contains("vocal") ||
            t.Contains("stem") || t.Contains("separat") || t.Contains("isolat") || t.Contains("isoland") ||
            t.Contains("karaoke") || t.Contains("demux") || t.Contains("dna")) {
            return 1;
        }
        if (t.Contains("analy") || t.Contains("analis") || t.Contains("decod") || t.Contains("probe") ||
            t.Contains("truehd") || t.Contains("prepar") || t.Contains("load") || t.Contains("carreg")) {
            return 0;
        }
        if (progress < 0) {
            return 0;
        }
        if (progress >= 0.85) return 3;
        if (progress >= 0.45) return 2;
        if (progress >= 0.15) return 1;
        return 0;
    }

    public void UpdatePipelineStageVisuals(int activeStage, double progress, bool isCompleted, bool visible) {
        ConverterClassicController classic = ConverterClassic;
        if (classic.PipelineStageContainer == null) {
            return;
        }
        classic.PipelineStageContainer.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        if (!visible) {
            return;
        }
        AndroidStrings s = ui.S;
        string[] stageTitles = [
            s["PipelineStageAnalyzing"],
            s["PipelineStageIsolating"],
            s["PipelineStageRendering"],
            s["PipelineStageExporting"],
            s["PipelineStageDone"]
        ];
        int titleIdx = Math.Clamp(isCompleted ? 4 : activeStage, 0, 4);
        if (classic.PipelineStageTitleTv != null) {
            classic.PipelineStageTitleTv.Text = stageTitles[titleIdx];
            classic.PipelineStageTitleTv.SetTextColor(isCompleted ? OneUiTheme.FunctionalGreen : OneUiTheme.PrimaryHigh);
        }
        if (classic.PipelineStagePctTv != null) {
            string elapsed = PipelineStartedUtc != DateTime.MinValue
                ? $" · {Math.Max(0, (int)(DateTime.UtcNow - PipelineStartedUtc).TotalSeconds)}s"
                : "";
            if (isCompleted) {
                classic.PipelineStagePctTv.Text = $"100%{elapsed}";
                classic.PipelineStagePctTv.SetTextColor(OneUiTheme.FunctionalGreen);
            } else if (progress < 0) {
                classic.PipelineStagePctTv.Text = $"...{elapsed}";
                classic.PipelineStagePctTv.SetTextColor(OneUiTheme.PrimaryHigh);
            } else {
                int pct = Math.Clamp((int)Math.Round(progress * 100.0), 0, 100);
                classic.PipelineStagePctTv.Text = $"{pct}%{elapsed}";
                classic.PipelineStagePctTv.SetTextColor(OneUiTheme.TextPrimary);
            }
        }
        MainActivity host = ui.Host;
        for (int i = 0; i < 4; i++) {
            bool stepDone = isCompleted || i < activeStage;
            bool stepActive = !isCompleted && i == activeStage;
            if (classic.PipelineStageBars[i] != null) {
                Color barCol = stepDone
                    ? OneUiTheme.FunctionalGreen
                    : (stepActive ? OneUiTheme.PrimaryHigh : OneUiTheme.SurfaceModalRow);
                classic.PipelineStageBars[i].Background = OneUiTheme.CreateRoundedDrawable(host, barCol, 4f);
            }
            if (classic.PipelineStageLabels[i] != null) {
                Color lblCol = stepDone
                    ? OneUiTheme.FunctionalGreen
                    : (stepActive ? OneUiTheme.TextPrimary : ui.ColMuted);
                classic.PipelineStageLabels[i].SetTextColor(lblCol);
                classic.PipelineStageLabels[i].SetTypeface(null, stepActive ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            }
        }
    }
}
