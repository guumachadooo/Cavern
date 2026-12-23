using System.IO;
using System.Text;

using Android.Views;
using Android.Widget;

using Cavern.Channels;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Renderers;
using Cavern.Format.Transcoders;
using Cavern.Restoration;
using Cavern.Waveforms.Utilities;

using Cavernize.Logic.CommandLine.HiddenCommands;
using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Controls V4 Export -&gt; Tools (W57.3): ADMValidator BS.2076-2, EnhancedAC3Merger,
/// WAVChannelReorderer, --override-bed w/ SubSampleSyncEngine, --extract, --mlp-presentation, and QuickEQ entry.
/// </summary>
public sealed class ExportToolsController {
    readonly MainUiContext ui;
    LinearLayout exportToolsSection;
    TextView exportToolsStatusTv;
    OneUiInlineSelector toolsMlpPresSelector;
    OneUiInlineSelector toolsWavMapSelector;
    int selectedWavReorderPreset;
    string overrideBedEac3Path = "";
    string overrideBedLosslessPath = "";
    TextView overrideBedStatusTv;
    string mergeBaseEac3Path = "";
    string mergeDepEac3Path = "";
    TextView mergeEac3StatusTv;

    /// <summary>Initializes a new <see cref="ExportToolsController"/> bound to <paramref name="ui"/>.</summary>
    public ExportToolsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout ExportToolsSection => exportToolsSection;

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;

    QuickEqController QuickEq => ui.Controllers.GetOrCreate(() => new QuickEqController(ui));

    public LinearLayout BuildExportToolsSection() {
        exportToolsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };

        // Status banner
        exportToolsStatusTv = ui.Shell.Helpers.Label(S["ExportToolsReadyHint"], 11.8f, OneUiTheme.TextSub);
        exportToolsStatusTv.SetPadding(ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8));
        exportToolsSection.AddView(exportToolsStatusTv);

        // 1. ADM Validator (ITU-R BS.2076-2)
        LinearLayout admCard = ui.Shell.Helpers.Card(S["ToolAdmValidatorTitle"], OneUiIconType.Info, OneUiTheme.IconStudioExport);
        admCard.AddView(ui.Shell.Helpers.Label(S["ToolAdmValidatorDesc"], 11.8f, OneUiTheme.TextSub));
        Button admBtn = ui.Shell.Helpers.PrimaryButton(S["ToolAdmValidatorBtn"], () => PickToolFile(S["ToolAdmValidatorTitle"], [".wav", ".xml", ".axml"], RunAdmValidationOnFile));
        admCard.AddView(admBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
        exportToolsSection.AddView(admCard);

        // 2. Enhanced AC-3 Substream Merger (5.1 + dependent -> 7.1 / 9.1.6)
        LinearLayout eac3Card = ui.Shell.Helpers.Card(S["ToolEac3MergerTitle"], OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix);
        eac3Card.AddView(ui.Shell.Helpers.Label(S["ToolEac3MergerDesc"], 11.8f, OneUiTheme.TextSub));
        mergeEac3StatusTv = ui.Shell.Helpers.Label(S["ToolPickTwoFilesHint"], 11.2f, OneUiTheme.TextMuted);
        mergeEac3StatusTv.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        eac3Card.AddView(mergeEac3StatusTv);
        LinearLayout mergePickRow = ui.Shell.Helpers.HRow();
        Button pickBaseBtn = ui.Shell.Helpers.PillButton(S["ToolPickBaseEac3Btn"], () => PickToolFile(S["ToolPickBaseEac3Btn"], [".ec3", ".eac3", ".ac3"], p => {
            mergeBaseEac3Path = p;
            RefreshMergeEac3Status();
        }));
        Button pickDepBtn = ui.Shell.Helpers.PillButton(S["ToolPickDepEac3Btn"], () => PickToolFile(S["ToolPickDepEac3Btn"], [".ec3", ".eac3", ".ac3"], p => {
            mergeDepEac3Path = p;
            RefreshMergeEac3Status();
        }));
        mergePickRow.AddView(pickBaseBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        mergePickRow.AddView(pickDepBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        eac3Card.AddView(mergePickRow);
        Button mergeRunBtn = ui.Shell.Helpers.PrimaryButton(S["ToolRunEac3MergeBtn"], RunEnhancedAc3MergeTool);
        eac3Card.AddView(mergeRunBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
        exportToolsSection.AddView(eac3Card);

        // 3. WAV Channel Reorderer (InterlacedWaveformReorderer)
        LinearLayout wavCard = ui.Shell.Helpers.Card(S["ToolWavReorderTitle"], OneUiIconType.Sliders, OneUiTheme.IconSpatial);
        wavCard.AddView(ui.Shell.Helpers.Label(S["ToolWavReorderDesc"], 11.8f, OneUiTheme.TextSub));
        toolsWavMapSelector = new OneUiInlineSelector(ui.Activity, S["ToolWavMapLabel"]);
        string[] wavPresets = [
            "SMPTE 5.1 -> Film (L,C,R,Ls,Rs,LFE)",
            "Film 5.1 -> SMPTE (L,R,C,LFE,Ls,Rs)",
            "Swap Surrounds (4 <-> 5)",
            "Swap Stereo L <-> R"
        ];
        toolsWavMapSelector.SetItems(wavPresets, selectedWavReorderPreset);
        toolsWavMapSelector.SelectionChanged += pos => selectedWavReorderPreset = pos;
        wavCard.AddView(toolsWavMapSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(6),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });
        Button wavRunBtn = ui.Shell.Helpers.PrimaryButton(S["ToolRunWavReorderBtn"], () => PickToolFile(S["ToolWavReorderTitle"], [".wav"], RunWavChannelReorderTool));
        wavCard.AddView(wavRunBtn);
        exportToolsSection.AddView(wavCard);

        // 4. Lossless Bed Override (--override-bed phase-aligned via SubSampleSyncEngine)
        LinearLayout bedCard = ui.Shell.Helpers.Card(S["ToolOverrideBedTitle"], OneUiIconType.Sparkles, OneUiTheme.IconStemsCalib);
        bedCard.AddView(ui.Shell.Helpers.Label(S["ToolOverrideBedDesc"], 11.8f, OneUiTheme.TextSub));
        overrideBedStatusTv = ui.Shell.Helpers.Label(S["ToolPickTwoFilesHint"], 11.2f, OneUiTheme.TextMuted);
        overrideBedStatusTv.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        bedCard.AddView(overrideBedStatusTv);
        LinearLayout bedPickRow = ui.Shell.Helpers.HRow();
        Button pickBedEac3Btn = ui.Shell.Helpers.PillButton(S["ToolPickEac3JocBtn"], () => PickToolFile(S["ToolPickEac3JocBtn"], [".ec3", ".eac3", ".ac3"], p => {
            overrideBedEac3Path = p;
            RefreshOverrideBedStatus();
        }));
        Button pickBedWavBtn = ui.Shell.Helpers.PillButton(S["ToolPickLosslessBedBtn"], () => PickToolFile(S["ToolPickLosslessBedBtn"], [".wav", ".flac", ".wv"], p => {
            overrideBedLosslessPath = p;
            RefreshOverrideBedStatus();
        }));
        bedPickRow.AddView(pickBedEac3Btn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        bedPickRow.AddView(pickBedWavBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        bedCard.AddView(bedPickRow);
        Button runBedBtn = ui.Shell.Helpers.PrimaryButton(S["ToolRunOverrideBedBtn"], RunOverrideBedSyncTool);
        bedCard.AddView(runBedBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
        exportToolsSection.AddView(bedCard);

        // 5. Raw Elementary Track Extractor (--extract) & TrueHD MLP Presentation (--mlp-presentation)
        LinearLayout rawCard = ui.Shell.Helpers.Card(S["ToolRawMlpTitle"], OneUiIconType.Queue, OneUiTheme.IconSystemInfo);
        rawCard.AddView(ui.Shell.Helpers.Label(S["ToolRawMlpDesc"], 11.8f, OneUiTheme.TextSub));

        toolsMlpPresSelector = new OneUiInlineSelector(ui.Activity, S["ToolMlpPresLabel"]);
        string[] mlpLabels = [
            S["ToolMlpAuto"],
            "Presentation 0 (2.0 Stereo)",
            "Presentation 1 (5.1 / 7.1 Bed)",
            "Presentation 2 (Atmos 16ch)",
            "Presentation 3 (Extended)"
        ];
        int curMlpIdx = Math.Clamp(Store.MlpPresentation + 1, 0, mlpLabels.Length - 1);
        toolsMlpPresSelector.SetItems(mlpLabels, curMlpIdx);
        toolsMlpPresSelector.SelectionChanged += pos => {
            int val = pos - 1;
            Store.MlpPresentation = val;
            MeridianLosslessPackingRenderer.ForcedPresentation = val >= 0 ? val : null;
            SetToolsStatus($"--mlp-presentation = {(val < 0 ? "Auto" : val.ToString())}");
        };
        rawCard.AddView(toolsMlpPresSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(6),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        Button extractRawBtn = ui.Shell.Helpers.PillButton(S["ToolExtractRawTrackBtn"], RunRawTrackExtractTool);
        rawCard.AddView(extractRawBtn);
        exportToolsSection.AddView(rawCard);

        // 6. QuickEQ Multi-Point Room Calibration (W57.4)
        LinearLayout quickEqCard = ui.Shell.Helpers.Card(S["QuickEqTitle"], OneUiIconType.Sliders, OneUiTheme.IconStemsCalib);
        quickEqCard.AddView(ui.Shell.Helpers.Label(S["QuickEqSub"], 11.8f, OneUiTheme.TextSub));
        Button quickEqOpenBtn = ui.Shell.Helpers.PrimaryButton(S["QuickEqOpenBtn"], () => QuickEq.ShowQuickEqCalibrationDialog());
        quickEqOpenBtn.SetSingleLine(false);
        quickEqOpenBtn.SetMaxLines(2);
        quickEqOpenBtn.Ellipsize = null;
        quickEqCard.AddView(quickEqOpenBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
        exportToolsSection.AddView(quickEqCard);

        return exportToolsSection;
    }

    public static string ResolveToolsExportDir(MainUiContext ui, string subFolder) {
        string baseDir = AndroidFileHelper.GetExportWorkingDir(ui.Activity, ui.Export.StudioJob.GetSelectedExportDestination(), ".wav", out _, out _);
        string dir = Path.Combine(baseDir, subFolder);
        Directory.CreateDirectory(dir);
        return dir;
    }

    string ResolveToolsExportDir(string subFolder) => ResolveToolsExportDir(ui, subFolder);

    void PickToolFile(string title, string[] extensions, Action<string> onSelected) =>
        ui.Shell.Explorer.OpenFileWithExplorerForExtensions(title, extensions, onSelected, CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadFilters, allowAllFiles: true);

    void SetToolsStatus(string msg) {
        ui.RunOnUiThreadSafe(() => {
            if (exportToolsStatusTv != null) {
                exportToolsStatusTv.Text = msg;
            }
        });
    }

    void RefreshMergeEac3Status() {
        if (mergeEac3StatusTv == null) {
            return;
        }
        string a = string.IsNullOrEmpty(mergeBaseEac3Path) ? "—" : Path.GetFileName(mergeBaseEac3Path);
        string b = string.IsNullOrEmpty(mergeDepEac3Path) ? "—" : Path.GetFileName(mergeDepEac3Path);
        mergeEac3StatusTv.Text = $"Base: {a}  |  Substream: {b}";
    }

    void RefreshOverrideBedStatus() {
        if (overrideBedStatusTv == null) {
            return;
        }
        string a = string.IsNullOrEmpty(overrideBedEac3Path) ? "—" : Path.GetFileName(overrideBedEac3Path);
        string b = string.IsNullOrEmpty(overrideBedLosslessPath) ? "—" : Path.GetFileName(overrideBedLosslessPath);
        overrideBedStatusTv.Text = $"E-AC-3 JOC: {a}  |  Bed: {b}";
    }

    void RunAdmValidationOnFile(string path) {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
            return;
        }
        SetToolsStatus($"ADM BS.2076-2: {Path.GetFileName(path)}...");
        Task.Run(() => {
            try {
                AudioDefinitionModel adm;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".xml" || ext == ".axml") {
                    using FileStream fs = File.OpenRead(path);
                    adm = new AudioDefinitionModel(fs, fs.Length, false);
                } else {
                    using RIFFWaveReader wav = new(path);
                    wav.ReadHeader();
                    adm = wav.ADM ?? throw new InvalidOperationException("WAV file contains no ADM axml chunk.");
                }
                AdmValidationReport report = adm.ValidateBs2076_2();
                StringBuilder sb = new();
                sb.AppendLine(report.Summary);
                sb.AppendLine();
                if (report.Errors.Count > 0) {
                    sb.AppendLine("ERRORS:");
                    for (int i = 0; i < Math.Min(report.Errors.Count, 24); i++) {
                        sb.Append("• ").AppendLine(report.Errors[i]);
                    }
                }
                if (report.Warnings.Count > 0) {
                    sb.AppendLine("WARNINGS:");
                    for (int i = 0; i < Math.Min(report.Warnings.Count, 16); i++) {
                        sb.Append("• ").AppendLine(report.Warnings[i]);
                    }
                }
                if (report.IsBs2076Compliant && report.Warnings.Count == 0) {
                    sb.AppendLine("All ITU-R BS.2076-2 checks passed with 0 errors and 0 warnings.");
                }
                string body = sb.ToString();
                SetToolsStatus(report.Summary);
                ui.RunOnUiThreadSafe(() => OneUiModalDialog.Show(
                    ui.Activity,
                    S["ToolAdmValidatorTitle"],
                    body,
                    icon: OneUiIconType.Info,
                    iconBadgeColor: report.IsBs2076Compliant ? OneUiTheme.FunctionalGreen : OneUiTheme.FunctionalRed,
                    positiveText: S["CloseBtn"],
                    monospaceBody: true));
            } catch (Exception ex) {
                SetToolsStatus($"ADM error: {ex.Message}");
                ui.RunOnUiThreadSafe(() => ui.Shell.Explorer.ShowToast(ex.Message));
            }
        });
    }

    void RunEnhancedAc3MergeTool() {
        if (string.IsNullOrEmpty(mergeBaseEac3Path) || string.IsNullOrEmpty(mergeDepEac3Path) ||
            !File.Exists(mergeBaseEac3Path) || !File.Exists(mergeDepEac3Path)) {
            ui.Shell.Explorer.ShowToast(S["ToolPickTwoFilesHint"]);
            return;
        }
        string basePath = mergeBaseEac3Path;
        string depPath = mergeDepEac3Path;
        string outDir = ResolveToolsExportDir("Tools");
        string outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(basePath) + "_merged.ec3");
        ui.Export.JobRunner.RunBackgroundOperation(ct => {
            try {
                int chBase, chDep;
                using (EnhancedAC3Reader ra = new(basePath)) {
                    ra.ReadHeader();
                    chBase = ra.ChannelCount;
                }
                using (EnhancedAC3Reader rb = new(depPath)) {
                    rb.ReadHeader();
                    chDep = rb.ChannelCount;
                }
                ct.ThrowIfCancellationRequested();
                ReferenceChannel[] layout = BuildEac3MergeLayout(chBase + chDep);
                using FileStream fsBase = File.OpenRead(basePath);
                using FileStream fsDep = File.OpenRead(depPath);
                EnhancedAC3Merger merger = new([fsBase, fsDep], layout, outPath);
                try {
                    while (!ct.IsCancellationRequested && !merger.ProcessFrame()) { }
                    ct.ThrowIfCancellationRequested();
                } finally {
                    CloseEnhancedAc3MergerOutput(merger);
                }
                SetToolsStatus($"Merged E-AC-3 ({layout.Length}ch) -> {Path.GetFileName(outPath)}");
            } catch (OperationCanceledException) {
                TryDeletePartialFile(outPath);
                throw;
            }
        }, outPath);
    }

    static ReferenceChannel[] BuildEac3MergeLayout(int totalChannels) {
        ReferenceChannel[] full916 = [
            ReferenceChannel.FrontLeft, ReferenceChannel.FrontRight, ReferenceChannel.FrontCenter,
            ReferenceChannel.ScreenLFE, ReferenceChannel.RearLeft, ReferenceChannel.RearRight,
            ReferenceChannel.SideLeft, ReferenceChannel.SideRight,
            ReferenceChannel.TopFrontLeft, ReferenceChannel.TopFrontRight,
            ReferenceChannel.TopRearLeft, ReferenceChannel.TopRearRight,
            ReferenceChannel.TopSideLeft, ReferenceChannel.TopSideRight,
            ReferenceChannel.WideLeft, ReferenceChannel.WideRight
        ];
        int count = Math.Clamp(totalChannels, 2, full916.Length);
        ReferenceChannel[] layout = new ReferenceChannel[count];
        Array.Copy(full916, layout, count);
        return layout;
    }

    void RunWavChannelReorderTool(string path) {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
            return;
        }
        string outDir = ResolveToolsExportDir("Tools");
        string outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(path) + "_reordered.wav");
        int preset = selectedWavReorderPreset;
        ui.Export.JobRunner.RunBackgroundOperation(ct => {
            try {
                using RIFFWaveReader reader = new(path);
                reader.ReadHeader();
                int ch = reader.ChannelCount;
                int[] map = BuildWavReorderMap(ch, preset);
                InterlacedWaveformReorderer reorderer = new(map);
                using RIFFWaveWriter writer = new(outPath, ch, reader.Length, reader.SampleRate, reader.Bits);
                writer.WriteHeader();
                const int chunkFrames = 4096;
                float[] buf = new float[chunkFrames * ch];
                long remaining = reader.Length;
                while (remaining > 0 && !ct.IsCancellationRequested) {
                    int frames = (int)Math.Min(chunkFrames, remaining);
                    int count = frames * ch;
                    reader.ReadBlock(buf, 0, count);
                    if (count == buf.Length) {
                        reorderer.Process(buf);
                    } else {
                        float[] tail = new float[count];
                        Array.Copy(buf, tail, count);
                        reorderer.Process(tail);
                        Array.Copy(tail, buf, count);
                    }
                    writer.WriteBlock(buf, 0, count);
                    remaining -= frames;
                }
                ct.ThrowIfCancellationRequested();
                SetToolsStatus($"Reordered {ch}ch WAV -> {Path.GetFileName(outPath)}");
            } catch (OperationCanceledException) {
                TryDeletePartialFile(outPath);
                throw;
            }
        }, outPath);
    }

    static int[] BuildWavReorderMap(int channels, int preset) {
        int[] map = new int[channels];
        for (int i = 0; i < channels; i++) {
            map[i] = i;
        }
        if (preset == 0 && channels >= 6) {
            // SMPTE (L,R,C,LFE,Ls,Rs) -> Film (L,C,R,Ls,Rs,LFE)
            map[0] = 0; map[1] = 2; map[2] = 1; map[3] = 4; map[4] = 5; map[5] = 3;
        } else if (preset == 1 && channels >= 6) {
            // Film (L,C,R,Ls,Rs,LFE) -> SMPTE (L,R,C,LFE,Ls,Rs)
            map[0] = 0; map[1] = 2; map[2] = 1; map[3] = 5; map[4] = 3; map[5] = 4;
        } else if (preset == 2 && channels >= 6) {
            map[4] = 5; map[5] = 4;
        } else if (preset == 3 && channels >= 2) {
            map[0] = 1; map[1] = 0;
        }
        return map;
    }

    void RunOverrideBedSyncTool() {
        if (string.IsNullOrEmpty(overrideBedEac3Path) || string.IsNullOrEmpty(overrideBedLosslessPath) ||
            !File.Exists(overrideBedEac3Path) || !File.Exists(overrideBedLosslessPath)) {
            ui.Shell.Explorer.ShowToast(S["ToolPickTwoFilesHint"]);
            return;
        }
        string eac3Path = overrideBedEac3Path;
        string losslessPath = overrideBedLosslessPath;
        string outDir = ResolveToolsExportDir("Tools");
        string outPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(eac3Path) + "_overridebed.wav");
        ui.Export.JobRunner.RunBackgroundOperation(ct => {
            try {
                // Stage 1: Compute sub-sample phase alignment via SubSampleSyncEngine
                float[] eac3Probe = ReadMonoProbe(eac3Path, out int sr);
                float[] bedProbe = ReadMonoProbe(losslessPath, out _);
                ct.ThrowIfCancellationRequested();
                SubSampleSyncResult sync = OverrideBedDecoder.AlignOverrideBed(eac3Probe, bedProbe, sr);
                double offset = sync.IsSynced ? sync.BaseOffsetSamples : 0.0;
                SetToolsStatus(sync.IsSynced
                    ? $"SubSampleSync: Δ={offset:+0.00;-0.00;0.00} smp (conf={sync.Confidence:0.00}) — rendering..."
                    : "OverrideBed: 0-sample direct alignment — rendering...");

                // Stage 2: Decode E-AC-3 JOC with phase-aligned lossless bed override
                using AudioReader bedReader = AudioReader.Open(losslessPath);
                bedReader.ReadHeader();
                using OverrideBedReader ovReader = new(eac3Path, bedReader, offset);
                ovReader.ReadHeader();
                int outCh = ovReader.ChannelCount;
                using RIFFWaveWriter writer = new(outPath, outCh, ovReader.Length, ovReader.SampleRate, BitDepth.Int24);
                writer.WriteHeader();
                const int chunkFrames = 2048;
                float[] block = new float[chunkFrames * outCh];
                long remaining = ovReader.Length;
                while (remaining > 0 && !ct.IsCancellationRequested) {
                    int frames = (int)Math.Min(chunkFrames, remaining);
                    int count = frames * outCh;
                    ovReader.ReadBlock(block, 0, count);
                    writer.WriteBlock(block, 0, count);
                    remaining -= frames;
                }
                ct.ThrowIfCancellationRequested();
                SetToolsStatus($"--override-bed OK (Δ={offset:+0.00;-0.00;0.00} smp) -> {Path.GetFileName(outPath)}");
            } catch (OperationCanceledException) {
                TryDeletePartialFile(outPath);
                throw;
            }
        }, outPath);
    }

    static float[] ReadMonoProbe(string path, out int sampleRate) {
        using AudioReader r = AudioReader.Open(path);
        r.ReadHeader();
        sampleRate = Math.Max(8000, r.SampleRate);
        int ch = Math.Max(1, r.ChannelCount);
        int frames = (int)Math.Min(r.Length, Math.Max(SubSampleSyncEngine.GccFftSize * 2, sampleRate * 4));
        float[] interleaved = new float[frames * ch];
        r.ReadBlock(interleaved, 0, interleaved.Length);
        float[] mono = new float[frames];
        float invCh = 1f / ch;
        for (int f = 0; f < frames; f++) {
            float sum = 0f;
            int b = f * ch;
            for (int c = 0; c < ch; c++) {
                sum += interleaved[b + c];
            }
            mono[f] = sum * invCh;
        }
        return mono;
    }

    void RunRawTrackExtractTool() {
        if (ui.ShellState.isOperationRunning) {
            ui.Shell.Explorer.ShowToast(S["Starting"]);
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        Track tr = active?.Track;
        if (tr?.Source == null) {
            ui.Shell.Explorer.ShowToast(S["SelectFilePill"]);
            return;
        }
        if (ui.PlayerEngine?.IsPlaying == true) {
            ui.Sound.Transport.StopPlayback();
        }
        string outDir = ResolveToolsExportDir("Tools");
        string ext = tr.Format.ToString().ToLowerInvariant();
        string outPath = Path.Combine(outDir, $"track_{ext}.bin");
        ui.Export.JobRunner.RunBackgroundOperation(ct => {
            try {
                if (ui.PlayerEngine?.IsPlaying == true) {
                    ui.PlayerEngine.IsPlaying = false;
                    ui.AudioOutput?.Pause();
                }
                tr.Source.Seek(0);
                using (FileStream fs = File.Create(outPath)) {
                    while (!ct.IsCancellationRequested && tr.IsNextBlockAvailable()) {
                        byte[] block = tr.ReadNextBlock();
                        if (block != null && block.Length > 0) {
                            fs.Write(block, 0, block.Length);
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                }
                SetToolsStatus($"--extract ({tr.Format}) -> {Path.GetFileName(outPath)}");
            } catch (OperationCanceledException) {
                TryDeletePartialFile(outPath);
                throw;
            }
        }, outPath);
    }

    static void TryDeletePartialFile(string path) {
        try {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                File.Delete(path);
            }
        } catch { }
    }

    static void CloseEnhancedAc3MergerOutput(EnhancedAC3Merger merger) {
        if (merger == null) return;
        try {
            System.Reflection.FieldInfo fi = typeof(EnhancedAC3Merger).GetField(
                "output",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (fi?.GetValue(merger) is FileStream fs) {
                fs.Dispose();
            }
        } catch { }
    }
}
