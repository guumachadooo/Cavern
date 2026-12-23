using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Manages converter tab state, primary studio CTA, prerequisite readiness badges,
/// W12 composable context synchronization, and W12 batch studio exports.
/// </summary>
public sealed class ConverterTabController {
    readonly MainUiContext ui;

    internal Button StudioW12ExportBtn { get; set; }
    internal Button StudioW12BatchBtn { get; set; }
    internal LinearLayout StudioReadinessContainer { get; private set; }
    internal LinearLayout StudioReadinessBadgeRow1 { get; private set; }
    internal LinearLayout StudioReadinessBadgeRow2 { get; private set; }
    internal Button StudioBadgeFfmpegBtn { get; private set; }
    internal Button StudioBadgeTruehdBtn { get; private set; }
    internal Button StudioBadgeOnnxBtn { get; private set; }
    internal Button StudioBadgeTwinBtn { get; private set; }
    internal Button StudioPrereqJumpBtn { get; private set; }

    /// <summary>Initializes a new <see cref="ConverterTabController"/> bound to <paramref name="ui"/>.</summary>
    public ConverterTabController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ExportTabController ExportTab => ui.Controllers.GetOrCreate(() => new ExportTabController(ui));
    ExportJobRunnerController ExportJobRunner => ui.Controllers.GetOrCreate(() => new ExportJobRunnerController(ui));
    ConverterClassicController ConverterClassic => ui.Controllers.GetOrCreate(() => new ConverterClassicController(ui));
    ConverterTrackInfoController ConverterTrackInfo => ui.Controllers.GetOrCreate(() => new ConverterTrackInfoController(ui));

    public LinearLayout BuildConverterTab() => ExportTab.BuildUnifiedExportTab();

    internal void BuildReadinessViews(LinearLayout modeCard) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;

        StudioReadinessContainer = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        ui.Shell.Helpers.AddDivider(StudioReadinessContainer);
        TextView readyHdr = ui.Shell.Helpers.Label(s["StudioReadinessHeader"], 11.5f, ui.ColMuted);
        readyHdr.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        StudioReadinessContainer.AddView(readyHdr);

        StudioReadinessBadgeRow1 = ui.Shell.Helpers.HRow();
        StudioBadgeTruehdBtn = ui.Shell.Helpers.PillButton(s["StudioBadgeTrueHdReady"], OnTrueHdReadinessBadgeClicked);
        StudioBadgeFfmpegBtn = ui.Shell.Helpers.PillButton(s["StudioBadgeFFmpegReady"], () => ui.Sound.Hub.ShowAppSettingsSheet());
        StudioBadgeTruehdBtn.TextSize = 11f;
        StudioBadgeFfmpegBtn.TextSize = 11f;
        StudioReadinessBadgeRow1.AddView(StudioBadgeTruehdBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        StudioReadinessBadgeRow1.AddView(StudioBadgeFfmpegBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        StudioReadinessContainer.AddView(StudioReadinessBadgeRow1, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        StudioReadinessBadgeRow2 = ui.Shell.Helpers.HRow();
        StudioBadgeOnnxBtn = ui.Shell.Helpers.PillButton(s["StudioBadgeOnnxReady"], OnOnnxReadinessBadgeClicked);
        StudioBadgeTwinBtn = ui.Shell.Helpers.PillButton(s["StudioBadgeTwinNone"], OnTwinReadinessBadgeClicked);
        StudioBadgeOnnxBtn.TextSize = 11f;
        StudioBadgeTwinBtn.TextSize = 11f;
        StudioReadinessBadgeRow2.AddView(StudioBadgeOnnxBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        StudioReadinessBadgeRow2.AddView(StudioBadgeTwinBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        StudioReadinessContainer.AddView(StudioReadinessBadgeRow2);
        modeCard.AddView(StudioReadinessContainer);

        StudioPrereqJumpBtn = ui.Shell.Helpers.SecondaryButton(s["OpenSettingsBtn"], OnStudioPrerequisiteJumpClicked);
        StudioPrereqJumpBtn.Visibility = ViewStates.Gone;
        modeCard.AddView(StudioPrereqJumpBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
    }

    public void ExecuteActiveStudioPrimaryAction() {
        switch (ExportTab.SelectedStudioWorkflow) {
            case 0:
                StartStudioW12PresetExport();
                break;
            case 1:
                ConverterClassic.StartSingleRender();
                break;
            case 2:
                ui.Settings.Queue.StartQueueProcessing();
                break;
        }
    }

    public void RefreshStudioPrimaryCtaUi() {
        Button renderBtn = ConverterClassic.RenderBtn;
        if (renderBtn == null) {
            return;
        }
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        bool busy = ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive;
        int workflow = ExportTab.SelectedStudioWorkflow;
        if (workflow == 0) {
            renderBtn.Text = s["StudioW12ExportBtn"];
            renderBtn.Enabled = !busy;
        } else if (workflow == 1) {
            renderBtn.Text = s["RenderBtn"];
            renderBtn.Enabled = !busy;
        } else {
            int qCount = ui.RenderQueue?.Jobs.Count ?? 0;
            renderBtn.Text = qCount > 0 ? $"{s["ProcessQueueBtn"]} ({qCount})" : s["ProcessQueueBtn"];
            renderBtn.Enabled = !busy && qCount > 0;
        }
    }

    public void StyleReadinessBadge(Button btn, string text, Color tint, bool highlight) {
        if (btn == null) {
            return;
        }
        btn.Text = text;
        btn.SetTextColor(highlight ? ui.ColText : OneUiTheme.TextSecondary);
        btn.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Host,
            OneUiTheme.WithAlpha(tint, (byte)(highlight ? 64 : 32)),
            OneUiTheme.PillCornerDp,
            OneUiTheme.WithAlpha(tint, (byte)(highlight ? 175 : 95)),
            1f);
    }

    public void RefreshStudioReadinessUi() {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        AndroidStrings s = ui.S;
        int workflow = ExportTab.SelectedStudioWorkflow;

        string thdPath = TruehddInstallerService.ResolveExistingTruehddPath(host, store);
        bool thdInstalled = !string.IsNullOrEmpty(thdPath) && File.Exists(thdPath);
        bool thdPendingDecode = ui.ShellState.selectedTrack != null && ui.ShellState.selectedTrack.Codec == Codec.TrueHD && ui.ShellState.decodedTrueHDTrack == null;
        bool showTrueHdBadge = !thdInstalled || thdPendingDecode;
        if (StudioBadgeTruehdBtn != null) {
            StudioBadgeTruehdBtn.Visibility = showTrueHdBadge ? ViewStates.Visible : ViewStates.Gone;
            if (!thdInstalled) {
                StyleReadinessBadge(StudioBadgeTruehdBtn, s["StudioBadgeTrueHdMissing"], ui.ColDanger, true);
            } else if (thdPendingDecode) {
                StyleReadinessBadge(StudioBadgeTruehdBtn, s["StudioBadgeTrueHdPending"], OneUiTheme.FunctionalOrange, true);
            }
        }

        bool ffReady = ui.Ffmpeg != null && ui.Ffmpeg.Found;
        bool showFfmpegBadge = !ffReady;
        if (StudioBadgeFfmpegBtn != null) {
            StudioBadgeFfmpegBtn.Visibility = showFfmpegBadge ? ViewStates.Visible : ViewStates.Gone;
            if (showFfmpegBadge) {
                StyleReadinessBadge(StudioBadgeFfmpegBtn, s["StudioBadgeFFmpegMissing"], OneUiTheme.FunctionalOrange, true);
            }
        }

        StudioComposableExportOptions activeOpts = ui.Export.StudioJob.BuildCurrentComposableOptions();
        bool needsOnnxNow = workflow == 0 &&
            ((activeOpts.EnableAiSpatialUpmix && !ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()) ||
             activeOpts.EnableKaraokeInstrumental ||
             activeOpts.EnableLosslessTwinRestoration);
        bool onnxReady = ui.Export.StudioJob.IsComposableExportNeuralReady(activeOpts, out bool onnxRuntimeInstalled);
        bool showOnnxBadge = !onnxReady && (needsOnnxNow || !onnxRuntimeInstalled);
        if (StudioBadgeOnnxBtn != null) {
            StudioBadgeOnnxBtn.Visibility = showOnnxBadge ? ViewStates.Visible : ViewStates.Gone;
            if (showOnnxBadge) {
                StyleReadinessBadge(StudioBadgeOnnxBtn, s["StudioBadgeOnnxMissing"], OneUiTheme.FunctionalOrange, true);
            }
        }

        LgsrDiagnostics lgsr = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool needsTwinNow = workflow == 0 && activeOpts.EnableLosslessTwinRestoration;
        bool twinSynced = ConverterTrackInfo.IsLosslessTwinSynced(out _);
        bool showTwinBadge = needsTwinNow && !twinSynced &&
            lgsr.State != LosslessTwinVerificationState.BypassedAlreadyLossless;
        if (StudioBadgeTwinBtn != null) {
            StudioBadgeTwinBtn.Visibility = showTwinBadge ? ViewStates.Visible : ViewStates.Gone;
            if (showTwinBadge) {
                StyleReadinessBadge(StudioBadgeTwinBtn, s["StudioBadgeTwinNone"], OneUiTheme.PeachText, true);
            }
        }

        if (StudioReadinessBadgeRow1 != null) {
            StudioReadinessBadgeRow1.Visibility = (showTrueHdBadge || showFfmpegBadge) ? ViewStates.Visible : ViewStates.Gone;
            if (StudioBadgeTruehdBtn?.LayoutParameters is LinearLayout.LayoutParams lp1) {
                lp1.RightMargin = (showTrueHdBadge && showFfmpegBadge) ? ui.Shell.Helpers.Dp(6) : 0;
                StudioBadgeTruehdBtn.LayoutParameters = lp1;
            }
        }
        if (StudioReadinessBadgeRow2 != null) {
            StudioReadinessBadgeRow2.Visibility = (showOnnxBadge || showTwinBadge) ? ViewStates.Visible : ViewStates.Gone;
            if (StudioBadgeOnnxBtn?.LayoutParameters is LinearLayout.LayoutParams lp2) {
                lp2.RightMargin = (showOnnxBadge && showTwinBadge) ? ui.Shell.Helpers.Dp(6) : 0;
                StudioBadgeOnnxBtn.LayoutParameters = lp2;
            }
        }
        if (StudioReadinessContainer != null) {
            StudioReadinessContainer.Visibility = (showTrueHdBadge || showFfmpegBadge || showOnnxBadge || showTwinBadge)
                ? ViewStates.Visible
                : ViewStates.Gone;
        }

        if (StudioPrereqJumpBtn != null) {
            bool missingAny = (!thdInstalled && ui.ShellState.selectedTrack?.Codec == Codec.TrueHD) ||
                              (!ffReady && workflow == 1) ||
                              (needsOnnxNow && !onnxReady) ||
                              (needsTwinNow && !twinSynced);
            StudioPrereqJumpBtn.Visibility = missingAny ? ViewStates.Visible : ViewStates.Gone;
            if (needsTwinNow && !twinSynced && ui.Media.Binding.GetActiveTrack() != null) {
                StudioPrereqJumpBtn.Text = s["LgsrRescanTwinBtn"];
            } else {
                StudioPrereqJumpBtn.Text = s["OpenSettingsBtn"];
            }
        }
    }

    public void OnTrueHdReadinessBadgeClicked() {
        MainActivity host = ui.Host;
        if (ui.ShellState.selectedTrack != null && ui.ShellState.selectedTrack.Codec == Codec.TrueHD && ui.ShellState.decodedTrueHDTrack == null) {
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
        } else {
            ui.Sound.Hub.ShowAppSettingsSheet();
        }
    }

    public void OnOnnxReadinessBadgeClicked() {
        MainActivity host = ui.Host;
        if (OnnxRuntimeInstallerService.IsRuntimeInstalledCached(host)) {
            ui.Settings.NeuralModals.ShowNeuralModelsModal();
        } else {
            ui.Sound.Hub.ShowAppSettingsSheet();
        }
    }

    public void OnTwinReadinessBadgeClicked() {
        MainActivity host = ui.Host;
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active != null && !ConverterTrackInfo.IsLosslessTwinSynced(out _)) {
            ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(active);
        } else {
            ui.Settings.HubNav.SwitchToSettingsCategory(2);
        }
    }

    public void OnStudioPrerequisiteJumpClicked() {
        MainActivity host = ui.Host;
        int workflow = ExportTab.SelectedStudioWorkflow;
        StudioComposableExportOptions activeOpts = ui.Export.StudioJob.BuildCurrentComposableOptions();
        if (workflow == 0 && activeOpts.EnableLosslessTwinRestoration && !ConverterTrackInfo.IsLosslessTwinSynced(out _) && ui.Media.Binding.GetActiveTrack() != null) {
            ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(ui.Media.Binding.GetActiveTrack());
            return;
        }
        if (workflow == 0 && !ui.Export.StudioJob.IsComposableExportNeuralReady(activeOpts, out bool rtOk) && rtOk) {
            ui.Settings.NeuralModals.ShowNeuralModelsModal();
            return;
        }
        ui.Sound.Hub.ShowAppSettingsSheet();
    }

    public void RefreshConverterTabState() {
        MainActivity host = ui.Host;
        ConverterClassicController classic = ConverterClassic;
        if (classic.SelectTargetBtn != null && host.RenderTarget != null) {
            classic.SelectTargetBtn.Text = host.RenderTarget.Name;
        }
        classic.LayoutDiagram?.SetRenderTarget(host.RenderTarget);
        if (classic.WiringBtn != null) {
            classic.WiringBtn.Enabled = !ui.ShellState.isOperationRunning && host.RenderTarget is not DriverRenderTarget && host.RenderTarget is not VirtualizerRenderTarget;
        }
        ConverterTrackInfo.RefreshContainerOptions();
        RefreshStudioW12ContextUi();
        RefreshStudioPrimaryCtaUi();
        RefreshStudioReadinessUi();
    }

    public void RefreshStudioW12ContextUi() {
        if (ui.Store == null) {
            return;
        }
        ui.Export.Studio.RefreshStudioComposableExportUi();
        RefreshStudioReadinessUi();
        ui.Export.ExtractorTab.RefreshExtractAiChainPreviewUi();
    }

    public void StartStudioW12PresetExport() => ui.Export.Studio.StartStudioComposableExport();

    public void ShowStudioW12BatchDialog() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            ui.Shell.Helpers.ShowError(s["OpRunning"]);
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(s["NoTrack"]);
            return;
        }
        if (active.Codec == Codec.TrueHD) {
            ConverterTrackInfo.PendingTrueHDStudioTrack = ui.ShellState.selectedTrack;
            ConverterTrackInfo.PendingPostTrueHDStudioAction = ShowStudioW12BatchDialog;
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }

        StudioBaseOutputFormat[] allFormats = [
            StudioBaseOutputFormat.Headphone3D,
            StudioBaseOutputFormat.Cinema714,
            StudioBaseOutputFormat.DolbyAtmosAdm,
            StudioBaseOutputFormat.EclipsaIamf,
            StudioBaseOutputFormat.Ambisonics360
        ];

        LinearLayout content = new(host) { Orientation = Orientation.Vertical };
        OneUiSwitch[] boxes = new OneUiSwitch[allFormats.Length];
        int currentSelected = Math.Clamp(ui.Store?.StudioBaseFormatIndex ?? 0, 0, allFormats.Length - 1);
        for (int i = 0; i < allFormats.Length; i++) {
            StudioBaseOutputFormat fmt = allFormats[i];
            OneUiSwitch cb = new(host) {
                Text = ui.Export.StudioJob.GetStudioBaseFormatLabel(fmt),
                Checked = i == currentSelected || fmt == StudioBaseOutputFormat.Headphone3D || fmt == StudioBaseOutputFormat.EclipsaIamf,
                TextSize = 13f
            };
            cb.SetTextColor(ui.ColText);
            cb.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6));
            content.AddView(cb);
            boxes[i] = cb;
        }

        OneUiModalDialog.Show(
            host,
            s["StudioW12BatchDialogTitle"],
            s["StudioBatchDialogDescClean"],
            customContent: content,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.IconStudioExport,
            positiveText: s["StudioW12BatchStartBtn"],
            onPositive: () => {
                List<StudioBaseOutputFormat> chosen = new();
                for (int i = 0; i < allFormats.Length; i++) {
                    if (boxes[i].Checked) {
                        chosen.Add(allFormats[i]);
                    }
                }
                if (chosen.Count == 0) {
                    ui.Shell.Helpers.ShowError(s["StudioW12BatchSelectAtLeastOne"]);
                    return;
                }
                StartStudioW12BatchExport(ui.Media.Binding.GetActiveTrack(), chosen);
            },
            negativeText: s["CancelBtn"]);
    }

    public void StartStudioW12BatchExport(CavernizeTrack active, List<StudioBaseOutputFormat> formats) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            ui.Shell.Helpers.ShowError(s["OpRunning"]);
            return;
        }
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(s["NoTrack"]);
            return;
        }
        if (active.Codec == Codec.TrueHD) {
            List<StudioBaseOutputFormat> captured = [.. formats];
            ConverterTrackInfo.PendingTrueHDStudioTrack = ui.ShellState.selectedTrack;
            ConverterTrackInfo.PendingPostTrueHDStudioAction = () => StartStudioW12BatchExport(ui.Media.Binding.GetActiveTrack(), captured);
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }
        if (formats == null || formats.Count == 0) {
            return;
        }

        // Stop any active recording cleanly before exporting so the recorded take is finalized
        if (ui.PlayerEngine?.LiveMicBridge?.IsRecordingPerformance == true) {
            ui.Export.StudioPerf.StopStudioPerformanceRecording(autoSelectInExport: true);
        }

        StudioComposableExportOptions baseOpts = ui.Export.StudioJob.BuildCurrentComposableOptions(buildChoreoIfMissing: true);
        if (formats.Any(f => StudioBatchExporter.IsAdmCompressionLocked(f, baseOpts.CompressionTier))) {
            ui.Shell.Helpers.ShowError(s["StudioAtmosTierLockWarn"]);
            return;
        }
        if (baseOpts.IncludeRecordedPerformance && !(ui.PlayerEngine?.LiveMicBridge?.HasRecordedPerformance ?? false)) {
            ui.Shell.Helpers.ShowError(s["StudioRecNeedTakeToast"]);
            return;
        }
        if (baseOpts.EnableAiSpatialUpmix && !ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos() &&
            !ui.Export.StudioJob.IsComposableExportNeuralReady(baseOpts, out bool runtimeInstalled)) {
            ui.Shell.Helpers.ShowError(runtimeInstalled ? s["NeuralModelNeedInstall"] : s["NeuralRuntimeNeedInstall"]);
            return;
        }
        if (baseOpts.EnableLosslessTwinRestoration && !ConverterTrackInfo.IsLosslessTwinSynced(out _)) {
            ui.Shell.Helpers.ShowError(s["LgsrMasterNeedsTwin"]);
            return;
        }

        ExportStorageDestination dest = ui.Export.StudioJob.GetSelectedExportDestination();
        string preflightExt = StudioBatchExporter.GetEffectiveOutputExtension(formats[0], baseOpts.CompressionTier, true);
        string preflightDir = AndroidFileHelper.GetExportWorkingDir(host, dest, preflightExt, out _, out _);
        long estTotalBytes = 0;
        for (int i = 0; i < formats.Count; i++) {
            StudioComposableExportOptions estOpts = new() {
                BaseFormat = formats[i],
                CompressionTier = baseOpts.CompressionTier
            };
            estTotalBytes += ui.Export.StudioJob.EstimateStudioExportBytes(active, estOpts);
        }
        if (!ExportMediaProcessingService.CheckFreeSpacePreflight(preflightDir, estTotalBytes, out string spaceErr)) {
            ui.Shell.Helpers.ShowError(string.IsNullOrWhiteSpace(spaceErr) ? s["StudioExportLowSpaceError"] : spaceErr);
            return;
        }

        ui.PlayerEngine?.SetPerformancePreviewTake(null, enabled: false);
        ui.Sound.Transport.StopPlayback();
        string baseName = Path.GetFileNameWithoutExtension(ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile?.Path ?? "master");

        ExportJobRunner.RunBackgroundOperation(token => {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(s["Starting"], 0);
            });
            ExportMetadataPackage sharedMetadata = ui.Export.StudioJob.BuildExportMetadataPackageForActiveTrack(active);
            List<StudioBatchExportJob> jobs = new(formats.Count);
            for (int i = 0; i < formats.Count; i++) {
                string fmtExt = StudioBatchExporter.GetEffectiveOutputExtension(formats[i], baseOpts.CompressionTier, true);
                string fmtDir = AndroidFileHelper.GetExportWorkingDir(host, dest, fmtExt, out _, out _);
                StudioComposableExportOptions jobOpts = new() {
                    BaseFormat = formats[i],
                    CompressionTier = baseOpts.CompressionTier,
                    DynamicChoreoMode = baseOpts.DynamicChoreoMode,
                    LyricMoodDigests = baseOpts.LyricMoodDigests,
                    FfmpegExecutablePath = baseOpts.FfmpegExecutablePath,
                    ChoreoTrack = baseOpts.ChoreoTrack,
                    OnSigpipeShield = baseOpts.OnSigpipeShield,
                    EnableAiSpatialUpmix = baseOpts.EnableAiSpatialUpmix,
                    EnableKaraokeInstrumental = baseOpts.EnableKaraokeInstrumental,
                    IncludeRecordedPerformance = baseOpts.IncludeRecordedPerformance,
                    EnableLosslessTwinRestoration = baseOpts.EnableLosslessTwinRestoration,
                    ApplyPersonalizedHeadphonePost = baseOpts.ApplyPersonalizedHeadphonePost,
                    RecordedPerformanceStartTrackSample = baseOpts.RecordedPerformanceStartTrackSample,
                    RecordedPerformanceSampleRate = baseOpts.RecordedPerformanceSampleRate
                };
                jobs.Add(ui.Export.StudioJob.BuildComposableExportJob(jobOpts, fmtDir, baseName, sharedMetadata));
            }

            List<StudioBatchExportResult> results = StudioBatchExporter.ExportBatch(
                active,
                jobs,
                (idx, total, prog) => {
                    string label = idx >= 0 && idx < jobs.Count
                        ? ui.Export.StudioJob.GetStudioBaseFormatLabel(jobs[idx].ComposableOptions?.BaseFormat ?? StudioBaseOutputFormat.Headphone3D)
                        : string.Empty;
                    double overall = total > 0 ? Math.Clamp((idx + prog) / total, 0.0, 1.0) : prog;
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        ExportTab.SetConvertStatus(
                            string.Format(s["StudioW12BatchProgressFormat"], idx + 1, total, label),
                            overall);
                    });
                },
                token);

            int okCount = 0;
            bool anyCancelled = token.IsCancellationRequested;
            string lastOkPath = null;
            ExportPublishResult lastPub = null;
            string firstError = null;
            for (int i = 0; i < results.Count; i++) {
                StudioBatchExportResult r = results[i];
                if (r.IsCancelled) {
                    anyCancelled = true;
                }
                if (r.Succeeded && !r.IsCancelled && !string.IsNullOrEmpty(r.OutputPath) && File.Exists(r.OutputPath)) {
                    okCount++;
                    ExportPublishResult pub = AndroidFileHelper.PublishExportedAudio(host, r.OutputPath, dest);
                    lastPub = pub;
                    lastOkPath = !string.IsNullOrEmpty(pub?.LocalPath) ? pub.LocalPath : r.OutputPath;
                } else if (!r.IsCancelled && firstError == null && !string.IsNullOrEmpty(r.ErrorMessage)) {
                    firstError = r.ErrorMessage;
                }
            }

            if (anyCancelled && okCount == 0) {
                throw new System.OperationCanceledException(token);
            }
            if (okCount == 0 && !string.IsNullOrEmpty(firstError)) {
                throw new InvalidOperationException(firstError);
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(string.Format(s["StudioW12BatchDoneFormat"], okCount, results.Count), 1.0);
                if (!string.IsNullOrEmpty(lastOkPath) || lastPub != null) {
                    ExportJobRunner.ShowPublishedExportActions(lastPub, lastOkPath);
                }
            });
        }, null);
    }
}
