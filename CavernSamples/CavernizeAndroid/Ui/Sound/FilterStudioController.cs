using System.Globalization;
using System.IO;
using System.Text;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Renderers;
using Cavern.Waveforms.Utilities;

using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial.Adapters;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Controls Wave C3 (W57.3) FilterStudio: click-free Cytomic SVF + Nyquist-decramped EQ,
/// 120 Hz log spectrum/phase graph, and universal EQ/FIR export.
/// </summary>
public sealed class FilterStudioController {
    readonly MainUiContext ui;
    TextView filterStudioSummaryTv;

    /// <summary>Initializes a new <see cref="FilterStudioController"/> bound to <paramref name="ui"/>.</summary>
    public FilterStudioController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    AndroidStrings S => ui.S;

    /// <summary>Synchronizes persisted FilterStudio EQ settings and MLP presentation override into live engines.</summary>
    public void SyncFilterStudioAndToolsFromStore() {
        if (Store == null) {
            return;
        }
        MeridianLosslessPackingRenderer.ForcedPresentation = Store.MlpPresentation >= 0 ? Store.MlpPresentation : null;
        if (PlayerEngine?.FilterStudioStage != null) {
            FilterStudioPostProcessingStage fs = PlayerEngine.FilterStudioStage;
            fs.NyquistMatched = Store.FilterStudioNyquistMatched;
            fs.LoadBandsJson(Store.FilterStudioBandsJson);
            fs.UserEnabled = Store.FilterStudioEnabled;
        }
        if (Store.QuickEqEnabled && string.IsNullOrWhiteSpace(Store.FilterStudioBandsJson)) {
            QuickEqCalibrationService.SyncSavedToEngine(Store, PlayerEngine);
        }
        RefreshFilterStudioSummaryUi();
    }

    public void RefreshFilterStudioSummaryUi() {
        if (filterStudioSummaryTv == null || Store == null) {
            return;
        }
        int bandsCount = PlayerEngine?.FilterStudioStage?.GetBandsSnapshot().Count ?? 5;
        string state = Store.FilterStudioEnabled ? S["FilterStudioStateOn"] : S["FilterStudioStateOff"];
        string nyq = Store.FilterStudioNyquistMatched ? S["FilterStudioNyquistTag"] : "SVF";
        filterStudioSummaryTv.Text = string.Format(S["FilterStudioSummaryFmt"], state, bandsCount, nyq);
    }

    /// <summary>Compact FilterStudio card mounted inside Sound Pro/Lab (Category 0) and launchable from Sound Hub.</summary>
    public LinearLayout BuildFilterStudioProCard() {
        LinearLayout card = ui.Shell.Helpers.Card(S["FilterStudioTitle"], OneUiIconType.Sliders, OneUiTheme.IconStudioExport);
        filterStudioSummaryTv = ui.Shell.Helpers.Label("", 11.8f, OneUiTheme.TextSub);
        filterStudioSummaryTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        card.AddView(filterStudioSummaryTv);

        LinearLayout row = ui.Shell.Helpers.HRow();
        Button openBtn = ui.Shell.Helpers.PrimaryButton(S["FilterStudioOpenBtn"], ShowFilterStudioDialog);
        Button exportBtn = ui.Shell.Helpers.PillButton(S["FilterStudioExportBtn"], ShowFilterStudioExportDialog);
        row.AddView(openBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.35f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        row.AddView(exportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        card.AddView(row);
        RefreshFilterStudioSummaryUi();
        return card;
    }

    /// <summary>
    /// Interactive FilterStudio One UI 9 SecQSDetail modal with 120 Hz log graph, draggable nodes,
    /// live click-free Cytomic SVF processing, Nyquist decramping, and universal export.
    /// </summary>
    public void ShowFilterStudioDialog() {
        if (ui.ShellState.uiDestroyed || PlayerEngine?.FilterStudioStage == null) {
            return;
        }
        FilterStudioPostProcessingStage stage = PlayerEngine.FilterStudioStage;
        List<FilterStudioBandSpec> bands = stage.GetBandsSnapshot();
        if (bands.Count == 0) {
            bands = FilterStudioPostProcessingStage.CreateDefaultBands();
            stage.SetBands(bands);
        }
        int selIdx = 0;

        LinearLayout root = new(ui.Activity) { Orientation = Orientation.Vertical };

        // Top switches: Master Enable + Nyquist Decramped + Phase Overlay
        ui.Sound.PlayerTab.AddSwitchRow(root, S["FilterStudioEnableToggle"], Store.FilterStudioEnabled, v => {
            Store.FilterStudioEnabled = v;
            stage.UserEnabled = v;
            RefreshFilterStudioSummaryUi();
        });
        ui.Sound.PlayerTab.AddSwitchRow(root, S["FilterStudioNyquistToggle"], Store.FilterStudioNyquistMatched, v => {
            Store.FilterStudioNyquistMatched = v;
            stage.NyquistMatched = v;
            for (int i = 0; i < bands.Count; i++) {
                bands[i].NyquistMatched = v;
            }
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            RefreshFilterStudioSummaryUi();
        });

        FilterStudioGraphView graph = new(ui.Activity, stage) {
            ShowPhaseOverlay = true
        };
        graph.SetBands(bands, selIdx);
        root.AddView(graph, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(205)) {
            TopMargin = ui.Shell.Helpers.Dp(6),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Sound.PlayerTab.AddSwitchRow(root, S["FilterStudioPhaseToggle"], true, v => graph.ShowPhaseOverlay = v);

        // Band selector chip strip + Add / Remove / Reset
        HorizontalScrollView bandScroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout bandStrip = ui.Shell.Helpers.HRow();
        bandScroll.AddView(bandStrip);
        root.AddView(bandScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        // Selected band parameter readout & controls
        TextView bandInfoTv = ui.Shell.Helpers.Label("", 12f, ui.ColText);
        bandInfoTv.SetTypeface(null, TypefaceStyle.Bold);
        bandInfoTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        root.AddView(bandInfoTv);

        OneUiInlineSelector typeSelector = new(ui.Activity, S["FilterStudioTypeLabel"]);
        string[] typeLabels = ["Peak", "LowShelf", "HighShelf", "Lowpass", "Highpass", "Bandpass", "Notch", "Allpass"];
        CytomicSvfType[] typeValues = [
            CytomicSvfType.Peak, CytomicSvfType.LowShelf, CytomicSvfType.HighShelf,
            CytomicSvfType.Lowpass, CytomicSvfType.Highpass, CytomicSvfType.Bandpass,
            CytomicSvfType.Notch, CytomicSvfType.Allpass
        ];
        root.AddView(typeSelector);

        bool suppressSlider = false;
        OneUiSeekBar freqSeek = null, gainSeek = null, qSeek = null;
        (freqSeek, _) = AddSliderRow(root, S["FilterStudioFreqLabel"], 0, 1000, 500, pos => {
            if (suppressSlider || selIdx < 0 || selIdx >= bands.Count) {
                return;
            }
            double hz = Math.Round(20.0 * Math.Pow(1000.0, pos / 1000.0));
            bands[selIdx].FrequencyHz = hz;
            stage.UpdateBandLive(selIdx, hz, bands[selIdx].GainDb, bands[selIdx].Q);
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            graph.SetBands(bands, selIdx);
            UpdateBandInfo();
        }, " Hz", formatValue: pos => $"{Math.Round(20.0 * Math.Pow(1000.0, pos / 1000.0)):0} Hz");

        (gainSeek, _) = AddSliderRow(root, S["FilterStudioGainLabel"], 0, 144, 72, pos => {
            if (suppressSlider || selIdx < 0 || selIdx >= bands.Count) {
                return;
            }
            double db = (pos - 72) * 0.25;
            bands[selIdx].GainDb = db;
            stage.UpdateBandLive(selIdx, bands[selIdx].FrequencyHz, db, bands[selIdx].Q);
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            graph.SetBands(bands, selIdx);
            UpdateBandInfo();
        }, " dB", defaultValue: 72, formatValue: pos => $"{(pos - 72) * 0.25:+0.0;-0.0;0.0} dB");

        (qSeek, _) = AddSliderRow(root, S["FilterStudioQLabel"], 2, 160, 10, pos => {
            if (suppressSlider || selIdx < 0 || selIdx >= bands.Count) {
                return;
            }
            double qv = pos * 0.1;
            bands[selIdx].Q = qv;
            stage.UpdateBandLive(selIdx, bands[selIdx].FrequencyHz, bands[selIdx].GainDb, qv);
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            graph.SetBands(bands, selIdx);
            UpdateBandInfo();
        }, "", defaultValue: 10, formatValue: pos => $"{pos * 0.1:0.00}");

        void UpdateBandInfo() {
            if (selIdx < 0 || selIdx >= bands.Count) {
                return;
            }
            FilterStudioBandSpec b = bands[selIdx];
            bandInfoTv.Text = $"#{selIdx + 1} · {b.Type} · {b.FrequencyHz:0} Hz · {b.GainDb:+0.0;-0.0;0.0} dB · Q {b.Q:0.00}";
            freqSeek.ValueText = $"{b.FrequencyHz:0} Hz";
            freqSeek.Invalidate();
            gainSeek.ValueText = $"{b.GainDb:+0.0;-0.0;0.0} dB";
            gainSeek.Invalidate();
            qSeek.ValueText = $"{b.Q:0.00}";
            qSeek.Invalidate();
        }

        void SyncControlsToSelected() {
            if (selIdx < 0 || selIdx >= bands.Count) {
                return;
            }
            suppressSlider = true;
            FilterStudioBandSpec b = bands[selIdx];
            int tIdx = Array.IndexOf(typeValues, b.Type);
            typeSelector.SetItems(typeLabels, tIdx >= 0 ? tIdx : 0);
            freqSeek.Progress = Math.Clamp((int)Math.Round(Math.Log10(Math.Clamp(b.FrequencyHz, 20.0, 20000.0) / 20.0) / 3.0 * 1000.0), 0, 1000);
            gainSeek.Progress = Math.Clamp((int)Math.Round(b.GainDb / 0.25) + 72, 0, 144);
            qSeek.Progress = Math.Clamp((int)Math.Round(b.Q * 10.0) - 2, 0, 158);
            suppressSlider = false;
            UpdateBandInfo();
        }

        void RebuildBandStrip() {
            bandStrip.RemoveAllViews();
            for (int i = 0; i < bands.Count; i++) {
                int captured = i;
                Button chip = ui.Shell.Helpers.PillButton($"B{i + 1}", () => {
                    selIdx = captured;
                    graph.SelectedBandIndex = selIdx;
                    RebuildBandStrip();
                    SyncControlsToSelected();
                }, active: i == selIdx);
                chip.TextSize = 11.5f;
                chip.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
                chip.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
                bandStrip.AddView(chip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                    RightMargin = ui.Shell.Helpers.Dp(6)
                });
            }
            if (bands.Count < FilterStudioPostProcessingStage.MaxBands) {
                Button addBtn = ui.Shell.Helpers.PillButton("+ " + S["FilterStudioAddBandBtn"], () => {
                    bands.Add(new FilterStudioBandSpec(CytomicSvfType.Peak, 1000.0, 0.0, 1.0, true, Store.FilterStudioNyquistMatched));
                    selIdx = bands.Count - 1;
                    stage.SetBands(bands);
                    Store.FilterStudioBandsJson = stage.SerializeBandsJson();
                    graph.SetBands(bands, selIdx);
                    RebuildBandStrip();
                    SyncControlsToSelected();
                    RefreshFilterStudioSummaryUi();
                });
                addBtn.TextSize = 11.5f;
                addBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
                bandStrip.AddView(addBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                    RightMargin = ui.Shell.Helpers.Dp(6)
                });
            }
            if (bands.Count > 1) {
                Button delBtn = ui.Shell.Helpers.PillButton(S["FilterStudioRemoveBandBtn"], () => {
                    bands.RemoveAt(selIdx);
                    selIdx = Math.Clamp(selIdx, 0, bands.Count - 1);
                    stage.SetBands(bands);
                    Store.FilterStudioBandsJson = stage.SerializeBandsJson();
                    graph.SetBands(bands, selIdx);
                    RebuildBandStrip();
                    SyncControlsToSelected();
                    RefreshFilterStudioSummaryUi();
                });
                delBtn.TextSize = 11.5f;
                delBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
                bandStrip.AddView(delBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            }
        }

        typeSelector.SelectionChanged += pos => {
            if (suppressSlider || selIdx < 0 || selIdx >= bands.Count || pos < 0 || pos >= typeValues.Length) {
                return;
            }
            bands[selIdx].Type = typeValues[pos];
            stage.UpdateBandLive(selIdx, bands[selIdx].FrequencyHz, bands[selIdx].GainDb, bands[selIdx].Q, typeValues[pos]);
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            graph.SetBands(bands, selIdx);
            UpdateBandInfo();
        };

        graph.BandSelected += idx => {
            selIdx = idx;
            RebuildBandStrip();
            SyncControlsToSelected();
        };
        graph.BandDragged += (idx, hz, db) => {
            selIdx = idx;
            stage.UpdateBandLive(idx, hz, db, bands[idx].Q);
            Store.FilterStudioBandsJson = stage.SerializeBandsJson();
            SyncControlsToSelected();
        };

        LinearLayout actionRow = ui.Shell.Helpers.HRow();
        actionRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        Button flatBtn = ui.Shell.Helpers.PillButton(S["FilterStudioResetFlatBtn"], () => {
            List<FilterStudioBandSpec> defaultBands = FilterStudioPostProcessingStage.CreateDefaultBands();
            bool alreadyDefault = bands.Count == defaultBands.Count;
            for (int i = 0; alreadyDefault && i < bands.Count; i++) {
                FilterStudioBandSpec a = bands[i];
                FilterStudioBandSpec b = defaultBands[i];
                alreadyDefault = a.Type == b.Type &&
                    Math.Abs(a.FrequencyHz - b.FrequencyHz) < 0.01 &&
                    Math.Abs(a.GainDb - b.GainDb) < 0.01 &&
                    Math.Abs(a.Q - b.Q) < 0.001;
            }
            if (alreadyDefault) {
                return;
            }
            ui.ConfirmDestructiveAction(
                S["FilterStudioResetFlatBtn"],
                $"{S["FilterStudioResetFlatBtn"]} — {S["FilterStudioTitle"]}",
                () => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    bands = FilterStudioPostProcessingStage.CreateDefaultBands();
                    selIdx = 0;
                    stage.SetBands(bands);
                    Store.FilterStudioBandsJson = stage.SerializeBandsJson();
                    graph.SetBands(bands, selIdx);
                    RebuildBandStrip();
                    SyncControlsToSelected();
                    RefreshFilterStudioSummaryUi();
                },
                S["FilterStudioResetFlatBtn"]);
        });
        Button exportBtn = ui.Shell.Helpers.PrimaryButton(S["FilterStudioExportBtn"], ShowFilterStudioExportDialog);
        actionRow.AddView(flatBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        actionRow.AddView(exportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.3f));
        root.AddView(actionRow);

        RebuildBandStrip();
        SyncControlsToSelected();

        OneUiModalDialog.Show(
            ui.Activity,
            S["FilterStudioTitle"],
            S["FilterStudioSubtitle"],
            customContent: root,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconStudioExport,
            positiveText: S["CloseBtn"]);
    }

    /// <summary>Universal EQ / FIR exporter modal supporting Equalizer APO, CamillaDSP, MiniDSP, PipeWire, and FIR WAV.</summary>
    public void ShowFilterStudioExportDialog() {
        if (ui.ShellState.uiDestroyed || PlayerEngine?.FilterStudioStage == null) {
            return;
        }
        FilterStudioPostProcessingStage stage = PlayerEngine.FilterStudioStage;
        List<FilterStudioBandSpec> bands = stage.GetBandsSnapshot();
        int sr = Math.Max(44100, stage.SampleRate);
        double preampDb = EqExportFormatter.ComputeAutoPreampDb(bands, sr);

        LinearLayout wrap = new(ui.Activity) { Orientation = Orientation.Vertical };
        void AddExportRow(string label, EqExportFormat fmt, string ext) {
            Button b = ui.Shell.Helpers.PillButton(label, () => {
                try {
                    string outDir = ExportToolsController.ResolveToolsExportDir(ui, "FilterStudio");
                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    string outPath = Path.Combine(outDir, $"Cavern_FilterStudio_{fmt}_{stamp}.{ext}");
                    if (fmt == EqExportFormat.FirWav) {
                        float[] ir = EqExportFormatter.RenderFirImpulse(bands, sr, 4096, preampDb);
                        using RIFFWaveWriter writer = new(outPath, 1, ir.Length, sr, BitDepth.Float32);
                        writer.WriteHeader();
                        writer.WriteBlock(ir, 0, ir.Length);
                    } else {
                        string content = fmt switch {
                            EqExportFormat.EqualizerApo => EqExportFormatter.ToEqualizerApo(bands, preampDb),
                            EqExportFormat.CamillaDsp => EqExportFormatter.ToCamillaDspYaml(bands, sr, preampDb),
                            EqExportFormat.MiniDsp => EqExportFormatter.ToMiniDspBiquads(bands, sr),
                            _ => EqExportFormatter.ToPipeWireFilterChain(bands, preampDb)
                        };
                        File.WriteAllText(outPath, content, Encoding.UTF8);
                    }
                    ui.Shell.Explorer.ShowToast(string.Format(S["FilterStudioExportSavedFmt"], Path.GetFileName(outPath)));
                } catch (Exception ex) {
                    ui.Shell.Explorer.ShowToast(ex.Message);
                }
            });
            b.SetMinimumHeight(ui.Shell.Helpers.Dp(44));
            wrap.AddView(b, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        }

        AddExportRow("Equalizer APO (.txt)", EqExportFormat.EqualizerApo, "txt");
        AddExportRow("CamillaDSP YAML (.yml)", EqExportFormat.CamillaDsp, "yml");
        AddExportRow("MiniDSP Biquads (.txt)", EqExportFormat.MiniDsp, "txt");
        AddExportRow("PipeWire Filter-Chain (.conf)", EqExportFormat.PipeWire, "conf");
        AddExportRow("Minimum-Phase FIR Impulse (.wav)", EqExportFormat.FirWav, "wav");

        OneUiModalDialog.Show(
            ui.Activity,
            S["FilterStudioExportTitle"],
            string.Format(S["FilterStudioExportSubFmt"], bands.Count, sr, preampDb),
            customContent: wrap,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconStudioExport,
            positiveText: S["CloseBtn"]);
    }

    (OneUiSeekBar bar, TextView valLabel) AddSliderRow(
        LinearLayout parent,
        string label,
        int min,
        int max,
        int initial,
        Action<int> onChanged,
        string suffix = "",
        bool useBlue = false,
        int? defaultValue = null,
        string helpBody = null,
        Func<int, string> formatValue = null) {
        int def = defaultValue ?? initial;
        string FormatSliderVal(int val) => formatValue != null ? formatValue(val) : $"{val}{suffix}";
        OneUiSeekBar bar = new(ui.Activity) {
            Max = max - min,
            Progress = Math.Clamp(initial - min, 0, max - min),
            DefaultProgress = Math.Clamp(def - min, 0, max - min),
            HasDefaultReset = true,
            LabelText = label,
            ValueText = FormatSliderVal(initial),
            UseBlueAccent = useBlue
        };
        bar.ProgressChanged += (_, e) => {
            int val = e.Progress + min;
            bar.ValueText = FormatSliderVal(val);
            bar.Invalidate();
            if (e.FromUser) {
                onChanged?.Invoke(val);
            }
        };
        bar.UserProgressChanged += prog => {
            int val = prog + min;
            bar.ValueText = FormatSliderVal(val);
            bar.Invalidate();
            onChanged?.Invoke(val);
        };
        bar.ResetRequested += prog => {
            int val = prog + min;
            bar.ValueText = FormatSliderVal(val);
            bar.Invalidate();
            onChanged?.Invoke(val);
        };
        if (string.IsNullOrEmpty(helpBody)) {
            parent.AddView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        } else {
            parent.AddView(ui.Shell.Helpers.WrapControlWithHelp(bar, label, helpBody, bottomMarginDp: 8));
        }
        return (bar, null);
    }
}
