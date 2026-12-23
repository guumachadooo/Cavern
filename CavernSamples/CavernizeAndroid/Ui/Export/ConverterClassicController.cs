using System.Text;

using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern;
using Cavern.Channels;
using Cavern.Format.Common;
using Cavern.Format.Utilities;

using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Owns the Classic Convert section, shared Studio export footer card, display cutout padding,
/// render-target / wiring / metadata / report dialogs, listener attachment, and single-render launch.
/// </summary>
public sealed class ConverterClassicController {
    readonly MainUiContext ui;

    internal LinearLayout StudioClassicSection { get; private set; }
    internal Button SelectTargetBtn { get; private set; }
    internal Button WiringBtn { get; private set; }
    internal Button RenderBtn { get; private set; }
    internal Button CancelRenderBtn { get; private set; }
    internal Button LocateExportBtn { get; private set; }
    internal Button ShareExportBtn { get; private set; }
    internal Button PlayExportBtn { get; private set; }
    internal Button StudioQueueAddBtn { get; private set; }
    internal Button StudioMetaBtn { get; private set; }
    internal Button StudioReportBtn { get; private set; }
    internal LayoutDiagramView LayoutDiagram { get; private set; }
    internal TextView ConvertStatusText { get; private set; }
    internal TextView LastExportPathText { get; private set; }
    internal OneUiInlineSelector ExportFormatSelector { get; private set; }
    internal OneUiInlineSelector ContainerSelector { get; private set; }
    internal LinearLayout StudioProContentContainer { get; private set; }
    internal OneUiIconView StudioProChevron { get; private set; }
    internal bool IsStudioProExpanded { get; private set; }
    internal OneUiSwitch ApplyRoomToExportCheck { get; private set; }
    internal ProgressBar ConvertProgressBar { get; private set; }
    internal LinearLayout PipelineStageContainer { get; private set; }
    internal TextView PipelineStageTitleTv { get; private set; }
    internal TextView PipelineStagePctTv { get; private set; }
    internal View[] PipelineStageBars { get; } = new View[4];
    internal TextView[] PipelineStageLabels { get; } = new TextView[4];

    /// <summary>Initializes a new <see cref="ConverterClassicController"/> bound to <paramref name="ui"/>.</summary>
    public ConverterClassicController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ExportJobRunnerController ExportJobRunner => ui.Controllers.GetOrCreate(() => new ExportJobRunnerController(ui));
    ConverterTabController ConverterTab => ui.Controllers.GetOrCreate(() => new ConverterTabController(ui));
    ConverterTrackInfoController ConverterTrackInfo => ui.Controllers.GetOrCreate(() => new ConverterTrackInfoController(ui));

    public void ApplyTabPageCutoutPadding(LinearLayout page) {
        if (page == null) {
            return;
        }
        MainActivity host = ui.Host;
        void UpdatePad() {
            if (ui.ShellState.uiDestroyed) {
                return;
            }
            int cutoutL = 0;
            int cutoutR = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(28)) {
                var cutout = host.Window?.DecorView?.RootWindowInsets?.DisplayCutout;
                if (cutout != null) {
                    cutoutL = Math.Max(0, cutout.SafeInsetLeft - ui.ShellState.insetLeftPx);
                    cutoutR = Math.Max(0, cutout.SafeInsetRight - ui.ShellState.insetRightPx);
                }
            }
            int targetL = ui.Shell.Helpers.Dp(14) + cutoutL;
            int targetR = ui.Shell.Helpers.Dp(14) + cutoutR;
            int targetB = ui.Shell.Helpers.Dp(116) + Math.Max(ui.ShellState.insetBarsBottomPx, ui.ShellState.insetImeBottomPx);
            if (page.PaddingLeft != targetL || page.PaddingRight != targetR || page.PaddingBottom < ui.Shell.Helpers.Dp(116)) {
                page.SetPadding(targetL, ui.Shell.Helpers.Dp(6), targetR, Math.Max(page.PaddingBottom, targetB));
            }
        }
        UpdatePad();
        page.LayoutChange += (_, _) => UpdatePad();
    }

    public LinearLayout BuildClassicConvertSection() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;

        // 2B. Classic Workflow Section (System Target + Codec/Container + Collapsible Pro Options)
        StudioClassicSection = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        LinearLayout sysCard = ui.Shell.Helpers.Card(s["SystemTitle"], OneUiIconType.Speaker, OneUiTheme.IconSpatial);
        LinearLayout sysRow = ui.Shell.Helpers.HRow();

        LinearLayout sysLeft = new(host) { Orientation = Orientation.Vertical };
        LinearLayout rtLabelRow = ui.Shell.Helpers.HRow();
        rtLabelRow.AddView(ui.Shell.Helpers.Label(s["RenderTarget"], 12f, ui.ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        rtLabelRow.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(s["RenderTarget"].TrimEnd(':'), s["TipRenderTarget"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        sysLeft.AddView(rtLabelRow);

        SelectTargetBtn = ui.Shell.Helpers.SecondaryButton(host.RenderTarget?.Name ?? s["SelectTarget"], ShowRenderTargetDialog);
        sysLeft.AddView(SelectTargetBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(4) });
        sysRow.AddView(sysLeft, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(10) });

        LayoutDiagram = new LayoutDiagramView(host);
        sysRow.AddView(LayoutDiagram);
        sysCard.AddView(sysRow);
        StudioClassicSection.AddView(sysCard);

        LinearLayout expCard = ui.Shell.Helpers.Card(s["ExportCardTitle"], OneUiIconType.Bolt, OneUiTheme.IconStudioExport);
        ExportFormatSelector = new OneUiInlineSelector(host, s["ExportFormat"]);
        ExportFormat[] formats = ExportFormat.GetFormats();
        ExportFormatSelector.SetItems(
            formats.Select(f => f.Description).ToArray(),
            Math.Clamp(Array.IndexOf(formats, host.ExportFormat), 0, formats.Length - 1));
        ExportFormatSelector.SelectionChanged += pos => {
            ExportFormat[] curFormats = ExportFormat.GetFormats();
            if (pos >= 0 && pos < curFormats.Length) {
                host.ExportFormat = curFormats[pos];
                ui.Store.ExportFormatIndex = pos;
                ConverterTrackInfo.RefreshContainerOptions();
                ConverterTab.RefreshStudioReadinessUi();
            }
        };
        expCard.AddView(ExportFormatSelector);

        ui.Shell.Helpers.AddDivider(expCard);
        ContainerSelector = new OneUiInlineSelector(host, s["Container"]);
        ContainerSelector.SelectionChanged += _ => ConverterTab.RefreshStudioReadinessUi();
        expCard.AddView(ContainerSelector);

        StudioQueueAddBtn = ui.Shell.Helpers.PillButton(s["AddQueueBtn"], ui.Settings.Queue.AddCurrentToQueue);
        expCard.AddView(StudioQueueAddBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(10),
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        ui.Shell.Helpers.AddDivider(expCard);
        LinearLayout proHeader = ui.Shell.Helpers.HRow();
        proHeader.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
        OneUiTheme.AttachRecoil(proHeader, 0.98f);
        proHeader.AddView(OneUiTheme.CreateVectorIconBadge(host, OneUiIconType.Wrench, OneUiTheme.IconSystemInfo, 26));
        TextView proTitleTv = ui.Shell.Helpers.Label(s["StudioProSectionTitle"], 12.8f, ui.ColText);
        proTitleTv.Typeface = OneUiTheme.GetAppleFontBold(host);
        proTitleTv.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
        proHeader.AddView(proTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        StudioProChevron = new OneUiIconView(host, IsStudioProExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown, OneUiTheme.PeachText);
        proHeader.AddView(StudioProChevron, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
        expCard.AddView(proHeader);

        StudioProContentContainer = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = IsStudioProExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        StudioProContentContainer.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        proHeader.Click += (_, _) => {
            IsStudioProExpanded = !IsStudioProExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(StudioProContentContainer, IsStudioProExpanded);
            StudioProChevron.IconType = IsStudioProExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
        };

        ApplyRoomToExportCheck = new OneUiSwitch(host) {
            Text = s["ApplyRoomToExport"],
            Checked = false,
            TextSize = 12.5f
        };
        ApplyRoomToExportCheck.SetTextColor(ui.ColText);
        StudioProContentContainer.AddView(ui.Shell.Helpers.WrapControlWithHelp(ApplyRoomToExportCheck, s["ApplyRoomToExport"], s["TipApplyRoomExport"], bottomMarginDp: 6));

        WiringBtn = ui.Shell.Helpers.PillButton(s["DisplayWiring"], DisplayWiringDialog);
        StudioProContentContainer.AddView(WiringBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        LinearLayout infoBtns = ui.Shell.Helpers.HRow();
        StudioMetaBtn = ui.Shell.Helpers.PillButton(s["ShowMetaBtn"], ShowMetadataDialog);
        StudioReportBtn = ui.Shell.Helpers.PillButton(s["ShowReportBtn"], ShowPostRenderReportDialog);
        infoBtns.AddView(StudioMetaBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        infoBtns.AddView(StudioReportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        StudioProContentContainer.AddView(infoBtns);

        expCard.AddView(StudioProContentContainer);
        StudioClassicSection.AddView(expCard);

        return StudioClassicSection;
    }

    public LinearLayout BuildStudioFooterCard() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;

        // 3. Shared Unified Primary Action, Progress, Status, Cancel, Share & Play Footer Card
        LinearLayout footerCard = ui.Shell.Helpers.Card();
        LinearLayout actRow = ui.Shell.Helpers.HRow();
        actRow.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        RenderBtn = ui.Shell.Helpers.PrimaryButton(s["StudioW12ExportBtn"], ConverterTab.ExecuteActiveStudioPrimaryAction);
        ConverterTab.StudioW12ExportBtn = RenderBtn;
        CancelRenderBtn = ui.Shell.Helpers.PillButton(s["CancelBtn"], () => {
            if (ExportMediaProcessingService.IsExportActive) {
                ExportMediaProcessingService.CancelActiveExport();
            }
            ui.ShellState.activeCts?.Cancel();
        });
        CancelRenderBtn.Enabled = false;
        actRow.AddView(RenderBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 2.1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        actRow.AddView(CancelRenderBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        footerCard.AddView(actRow);

        // Granular 4-stage audio processing pipeline progress tracker (shown automatically while processing)
        PipelineStageContainer = new LinearLayout(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        PipelineStageContainer.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
        PipelineStageContainer.Background = OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SurfaceSubTile, 14f, OneUiTheme.BorderSubtle, 1f);

        LinearLayout stageHdr = ui.Shell.Helpers.HRow();
        PipelineStageTitleTv = ui.Shell.Helpers.Label(s["PipelineStageAnalyzing"], 11.5f, OneUiTheme.PrimaryHigh);
        PipelineStageTitleTv.SetTypeface(null, TypefaceStyle.Bold);
        PipelineStageTitleTv.SetSingleLine(true);
        PipelineStageTitleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        PipelineStagePctTv = ui.Shell.Helpers.Label("0%", 11.5f, OneUiTheme.TextPrimary);
        PipelineStagePctTv.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        PipelineStagePctTv.SetSingleLine(true);
        stageHdr.AddView(PipelineStageTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        stageHdr.AddView(PipelineStagePctTv);
        PipelineStageContainer.AddView(stageHdr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        LinearLayout stageSegRow = ui.Shell.Helpers.HRow();
        LinearLayout lblRow = ui.Shell.Helpers.HRow();
        string[] stageShortNames = [
            s["PipelineStep1Short"],
            s["PipelineStep2Short"],
            s["PipelineStep3Short"],
            s["PipelineStep4Short"]
        ];
        for (int i = 0; i < 4; i++) {
            View bar = new(host) {
                Background = OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SurfaceModalRow, 4f)
            };
            PipelineStageBars[i] = bar;
            stageSegRow.AddView(bar, new LinearLayout.LayoutParams(0, ui.Shell.Helpers.Dp(5), 1f) {
                RightMargin = i < 3 ? ui.Shell.Helpers.Dp(5) : 0
            });

            TextView sLbl = ui.Shell.Helpers.Label(stageShortNames[i], 10f, ui.ColMuted);
            sLbl.SetSingleLine(true);
            sLbl.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            sLbl.Gravity = GravityFlags.Center;
            PipelineStageLabels[i] = sLbl;
            lblRow.AddView(sLbl, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                RightMargin = i < 3 ? ui.Shell.Helpers.Dp(4) : 0
            });
        }
        PipelineStageContainer.AddView(stageSegRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(4) });
        PipelineStageContainer.AddView(lblRow);
        footerCard.AddView(PipelineStageContainer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(4), BottomMargin = ui.Shell.Helpers.Dp(4) });

        ConvertProgressBar = new ProgressBar(host, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000,
            Progress = 0
        };
        OneUiTheme.StyleProgressBar(host, ConvertProgressBar);
        footerCard.AddView(ConvertProgressBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(14)) { TopMargin = ui.Shell.Helpers.Dp(6) });

        ConvertStatusText = ui.Shell.Helpers.Label(s["Ready"], 12f, OneUiTheme.IconSystemInfo);
        ConvertStatusText.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(4));
        footerCard.AddView(ConvertStatusText);

        LastExportPathText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.FunctionalGreen);
        LastExportPathText.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6));
        LastExportPathText.Background = OneUiTheme.CreateRoundedDrawable(
            host, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        LastExportPathText.Visibility = ViewStates.Gone;
        footerCard.AddView(LastExportPathText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        LinearLayout postBtns = ui.Shell.Helpers.HRow();
        LocateExportBtn = ui.Shell.Helpers.PillButton(s["LocateExportBtn"], ExportJobRunner.OnLocateExportClicked);
        ShareExportBtn = ui.Shell.Helpers.PillButton(s["ShareFile"], ExportJobRunner.OnShareLastExportClicked);
        PlayExportBtn = ui.Shell.Helpers.PillButton(s["OpenPlayer"], ExportJobRunner.OnPlayLastExportClicked, active: true);
        LocateExportBtn.Visibility = ViewStates.Gone;
        ShareExportBtn.Visibility = ViewStates.Gone;
        PlayExportBtn.Visibility = ViewStates.Gone;
        postBtns.AddView(LocateExportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        postBtns.AddView(ShareExportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        postBtns.AddView(PlayExportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        footerCard.AddView(postBtns);

        return footerCard;
    }

    public void ShowRenderTargetDialog() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        LinearLayout list = new(host) { Orientation = Orientation.Vertical };

        Dialog dialog = null;
        RenderTarget[] all = RenderTarget.Targets;
        List<RenderTarget> pc = [], matrix = [], multi = [];
        foreach (RenderTarget t in all) {
            if (t.OutputChannels <= 8) {
                if (t is DownmixedRenderTarget dm && dm.IsMatrixWired) {
                    matrix.Add(t);
                } else {
                    pc.Add(t);
                }
            } else {
                multi.Add(t);
            }
        }

        void AddCategory(string header, List<RenderTarget> items) {
            TextView hdr = ui.Shell.Helpers.SectionTitle(header);
            hdr.SetPadding(0, ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(6));
            list.AddView(hdr);
            foreach (RenderTarget item in items) {
                bool isSel = item == host.RenderTarget;
                Button b = isSel ? ui.Shell.Helpers.PrimaryButton(item.Name, null) : ui.Shell.Helpers.SecondaryButton(item.Name, null);
                b.Click += (_, _) => {
                    host.RenderTarget = item;
                    ui.Store.RenderTargetIndex = Array.IndexOf(all, item);
                    ConverterTab.RefreshConverterTabState();
                    dialog?.Dismiss();
                };
                list.AddView(b, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });
            }
        }

        AddCategory(s["CatPC"], pc);
        AddCategory(s["CatMatrix"], matrix);
        AddCategory(s["CatMulti"], multi);

        dialog = OneUiModalDialog.Show(
            host,
            s["RenderTarget"],
            customContent: list,
            icon: OneUiIconType.Speaker,
            positiveText: null,
            negativeText: s["CancelBtn"]);
    }

    public void DisplayWiringDialog() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (host.RenderTarget == null) {
            return;
        }
        ReferenceChannel[] channels = host.RenderTarget.GetNameMappedChannels();
        ChannelPrototype[] prototypes = ChannelPrototype.Get(channels);
        if (channels.Length > 8) {
            string order = string.Join("", prototypes.Select(x => "\n- " + x.Name));
            ui.Shell.Helpers.ShowMessageDialog(s["WrGui"], string.Format(s["Over8"], order), OneUiIconType.Speaker);
            return;
        }

        StringBuilder output = new();
        ReferenceChannel[] standard = ChannelPrototype.GetStandardMatrix(prototypes.Length);
        for (int i = 0; i < prototypes.Length; i++) {
            string chName = ChannelPrototype.Mapping[(int)channels[i]].Name;
            string stdName = ChannelPrototype.Mapping[(int)standard[i]].Name;
            output.AppendLine(string.Format(s["ChCon"], chName, stdName));
        }
        if (host.RenderTarget is DownmixedRenderTarget downmix) {
            var matrixed = downmix.MatrixWirings;
            for (int i = 0; i < matrixed.Length; i++) {
                output.AppendLine(string.Format(s["ChCMx"],
                    ChannelPrototype.Mapping[(int)matrixed[i].source].Name,
                    ChannelPrototype.Mapping[(int)matrixed[i].posPhase].Name,
                    ChannelPrototype.Mapping[(int)matrixed[i].negPhase].Name));
            }
        }
        ui.Shell.Helpers.ShowMessageDialog(s["WrGui"], output.ToString(), OneUiIconType.Speaker);
    }

    public void ShowMetadataDialog() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null) {
            ui.Shell.Helpers.ShowError(s["NoTrack"]);
            return;
        }
        ReadableMetadata meta = active.GetMetadata();
        if (meta == null) {
            ui.Shell.Helpers.ShowError(s["NoCodecMetadata"]);
            return;
        }
        StringBuilder sb = new();
        foreach (var hdr in meta.Headers) {
            sb.AppendLine(string.Format(s["CodecMetaSectionHeaderFmt"], hdr.Name, hdr.Fields.Count));
            foreach (var row in hdr.Fields) {
                sb.AppendLine($"  {row}");
            }
            sb.AppendLine();
        }
        ui.Shell.Helpers.ShowMessageDialog(s["ShowMetaBtn"], sb.ToString(), OneUiIconType.Info, monospace: true);
    }

    public void ShowPostRenderReportDialog() {
        ui.Shell.Helpers.ShowMessageDialog(ui.S["ShowReportBtn"], ui.ShellState.report?.Report ?? "", OneUiIconType.Logs, monospace: true);
    }

    // ICavernizeApp Render Pipeline
    public void PreRender() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            throw new ConcurrencyException(s["OpRunning"]);
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            throw new TrackException(s["NoTrack"]);
        }
        List<string> exts = ConverterTrackInfo.AvailableContainerExts;
        string chosenExt = ContainerSelector != null && ContainerSelector.SelectedIndex >= 0 && ContainerSelector.SelectedIndex < exts.Count
            ? exts[ContainerSelector.SelectedIndex]
            : ".wav";
        bool needsFFmpeg = !string.IsNullOrEmpty(host.ExportFormat.FFName) &&
            host.ExportFormat.Codec != Codec.PCM_Float && host.ExportFormat.Codec != Codec.PCM_LE;
        if ((host.ExportFormat.Codec == Codec.PCM_LE || host.ExportFormat.Codec == Codec.PCM_Float) &&
            chosenExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase) &&
            active.GetVideoTracks() == null) {
            needsFFmpeg = true;
        }
        if (needsFFmpeg && host.ExportFormat.Codec == Codec.FLAC && chosenExt.Equals(".flac", StringComparison.OrdinalIgnoreCase)) {
            needsFFmpeg = false; // Built-in pure-C# FlacAudioConverter guarantees lossless .flac export
        }
        if (needsFFmpeg && !ui.Ffmpeg.Found) {
            throw new TrackException(string.Format(s["FFmpegNeeded"], host.ExportFormat.Codec));
        }
        if (active.Codec != Codec.TrueHD) {
            AttachToListener(active);
        }
    }

    public void AttachToListener(CavernizeTrack track = null) {
        MainActivity host = ui.Host;
        ConversionEnvironment environment = ui.Environment;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        CavernizeTrack target = track ?? ui.Media.Binding.GetActiveTrack();
        ui.Store.ApplyGlobals();
        environment.AttachToListener(target);
        if (ApplyRoomToExportCheck != null && ApplyRoomToExportCheck.Checked && target.Renderer != null) {
            environment.Listener.Position = playerEngine.ListenerPosition;
            environment.Listener.Rotation = playerEngine.ListenerRotation;
            foreach (Source s in target.Renderer.Objects) {
                s.DistanceSimulation = playerEngine.DistanceSimulation && host.RenderTarget is VirtualizerRenderTarget;
                s.VolumeRolloff = playerEngine.VolumeRolloff;
            }
        }
    }

    public Action GetRenderTask(string path) {
        MainActivity host = ui.Host;
        try {
            PreRender();
        } catch (Exception e) {
            ui.Shell.Helpers.ShowError(e.Message);
            return null;
        }

        CavernizeTrack target = ui.Media.Binding.GetActiveTrack();
        if (!ui.Store.ReportOnlyMode) {
            if (string.IsNullOrEmpty(path)) {
                path = BuildDefaultExportPath(target);
            }
            try {
                return ExportJobRunner.CreateRenderAction(path, target);
            } catch (Exception e) {
                ui.Shell.Helpers.ShowError(e.Message);
                return null;
            }
        } else {
            ConverterTrackInfo.BlockSize = CavernizeOutput.GetBlockSize(host.RenderTarget, ui.Environment);
            return () => ExportJobRunner.RenderTask(target, null, null, CancellationToken.None);
        }
    }

    public void RenderContent(string path) {
        Action task = GetRenderTask(path);
        if (task != null) {
            ExportJobRunner.RunBackgroundOperation(token => task(), null);
        }
    }

    public void StartSingleRender() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            ui.Shell.Helpers.ShowError(s["OpRunning"]);
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active != null && active.Codec == Codec.TrueHD) {
            ConverterTrackInfo.PendingTrueHDStudioTrack = ui.ShellState.selectedTrack;
            ConverterTrackInfo.PendingPostTrueHDStudioAction = StartSingleRender;
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }
        ui.Sound.Transport.StopPlayback();
        try {
            PreRender();
        } catch (Exception e) {
            AppLogger.Error("StartSingleRender.PreRender", e);
            ui.Shell.Helpers.ShowError(e.Message);
            return;
        }

        string outPath = ui.Store.ReportOnlyMode ? null : BuildDefaultExportPath(active);
        AppLogger.Info($"Starting single render: codec={host.ExportFormat.Codec}, target={host.RenderTarget?.Name}, out='{outPath}'");
        Action task = ui.Store.ReportOnlyMode
            ? () => ExportJobRunner.RenderTask(active, null, null, ui.ShellState.activeCts?.Token ?? CancellationToken.None)
            : ExportJobRunner.CreateRenderAction(outPath, active);

        ExportJobRunner.RunBackgroundOperation(_ => task(), outPath);
    }

    public string BuildDefaultExportPath(CavernizeTrack track) {
        MainActivity host = ui.Host;
        List<string> exts = ConverterTrackInfo.AvailableContainerExts;
        int selIdx = ContainerSelector != null ? Math.Clamp(ContainerSelector.SelectedIndex, 0, Math.Max(0, exts.Count - 1)) : 0;
        string ext = exts.Count > 0 ? exts[selIdx] : ".wav";
        string dir = AndroidFileHelper.GetExportWorkingDir(host, ui.Export.StudioJob.GetSelectedExportDestination(), ext, out _, out _);
        string fallbackSource = Path.GetFileNameWithoutExtension(ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile?.Path ?? "render");
        ExportMetadataPackage quickMeta = ui.ShellState.currentMediaMeta != null
            ? new ExportMetadataPackage { Title = ui.ShellState.currentMediaMeta.Title ?? "", Artist = ui.ShellState.currentMediaMeta.Artist ?? "" }
            : null;
        string targetLabel = host.RenderTarget?.Name ?? host.ExportFormat?.Description ?? "Spatial";
        string cleanFileName = ExportFileNameFormatter.FormatClassicFileName(quickMeta, fallbackSource, targetLabel, ext);
        return ExportFileNameFormatter.ResolveUniqueOutputPath(dir, cleanFileName);
    }
}
