using System.IO;

using Android.Views;
using Android.Widget;

using Cavern.Filters;
using Cavern.ProAudio;

using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial.Adapters;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Controls multi-point Farina ESS QuickEQ room/headphone calibration and universal EQ/FIR export.
/// </summary>
public sealed class QuickEqController {
    readonly MainUiContext ui;
    readonly QuickEqCalibrationService quickEqService = new();

    /// <summary>Initializes a new <see cref="QuickEqController"/> bound to <paramref name="ui"/>.</summary>
    public QuickEqController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AndroidAudioOutput audioOutput => ui.AudioOutput;
    AndroidStrings S => ui.S;

    FilterStudioController FilterStudio => ui.Controllers.GetOrCreate(() => new FilterStudioController(ui));
    SoundHubController SoundHub => ui.Controllers.GetOrCreate(() => new SoundHubController(ui));

    /// <summary>
    /// Opens the One UI 9 SecQSDetail modal for multi-point Farina ESS QuickEQ calibration,
    /// FDW+ERB spatial averaging, Cytomic SVF solving, and universal EQ/FIR export.
    /// </summary>
    public void ShowQuickEqCalibrationDialog() {
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }

        LinearLayout root = new(ui.Activity) { Orientation = Orientation.Vertical };

        int initialTarget = Math.Clamp(store.QuickEqTargetIndex, 0, 3);
        quickEqService.TargetCurve = (QuickEqTargetCurve)initialTarget;

        OneUiInlineSelector targetSelector = new(ui.Activity, S["QuickEqTargetLabel"]);
        targetSelector.SetItems(["Harman", "Brüel & Kjær", "Warm Tilt", "Flat"], initialTarget);
        targetSelector.SelectionChanged += pos => {
            int clamped = Math.Clamp(pos, 0, 3);
            quickEqService.TargetCurve = (QuickEqTargetCurve)clamped;
            store.QuickEqTargetIndex = clamped;
        };
        root.AddView(targetSelector, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView pointsBadgeTv = ui.Shell.Helpers.Label("", 12.2f, ui.ColAccent);
        pointsBadgeTv.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        pointsBadgeTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        root.AddView(pointsBadgeTv);

        TextView statusTv = ui.Shell.Helpers.Label("", 11.8f, OneUiTheme.TextSub);
        statusTv.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
        statusTv.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity,
            OneUiTheme.SurfaceSubTile,
            12f,
            OneUiTheme.BorderSubtle,
            0.8f);
        root.AddView(statusTv, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });

        void RefreshQuickEqDialogStatus() {
            int count = quickEqService.TakeCount;
            pointsBadgeTv.Text = string.Format(S["QuickEqPointsBadgeFmt"], count, QuickEqCalibrationService.MaxPoints);
            if (count > 0) {
                List<QuickEqTakeSummary> takes = quickEqService.GetTakesSnapshot();
                System.Text.StringBuilder sb = new();
                for (int i = 0; i < takes.Count; i++) {
                    if (i > 0) sb.Append('\n');
                    sb.Append(takes[i].StatusNote);
                }
                statusTv.Text = sb.ToString();
            } else if (!string.IsNullOrWhiteSpace(store.QuickEqLastSummary)) {
                statusTv.Text = store.QuickEqLastSummary;
            } else {
                statusTv.Text = S["QuickEqStatusEmpty"];
            }
        }

        static void ConfigureWrapButton(Button b) {
            b.SetSingleLine(false);
            b.SetMaxLines(2);
            b.Ellipsize = null;
        }

        LinearLayout primaryRow = ui.Shell.Helpers.HRow();
        primaryRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));

        Button takeSweepBtn = null;
        takeSweepBtn = ui.Shell.Helpers.PrimaryButton(S["QuickEqTakeSweepBtn"], async () => {
            if (!ui.Shell.Permissions.RequestRecordAudioPermissionIfNeeded()) {
                ui.Shell.Explorer.ShowToast(S["ProAudioMicPermNeededToast"]);
                return;
            }
            if (takeSweepBtn != null) {
                takeSweepBtn.Enabled = false;
            }
            try {
                QuickEqTakeSummary take = await quickEqService.CaptureTakeAsync(playerEngine, audioOutput, ui.TeardownToken);
                if (!ui.IsUiAlive) {
                    return;
                }
                if (take.IsValid) {
                    ui.Shell.Explorer.ShowToast(string.Format(
                        S["QuickEqTakeDoneFmt"],
                        take.PointIndex,
                        QuickEqCalibrationService.MaxPoints,
                        take.SnrDb,
                        take.Harmonic2Db));
                } else {
                    ui.Shell.Explorer.ShowToast(take.StatusNote);
                }
                RefreshQuickEqDialogStatus();
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                AppLogger.Warn($"QuickEQ sweep capture failed: {ex.Message}");
                if (ui.IsUiAlive) {
                    ui.Shell.Explorer.ShowToast(ex.Message);
                }
            } finally {
                if (ui.IsUiAlive && takeSweepBtn != null) {
                    takeSweepBtn.Enabled = true;
                }
            }
        });
        ConfigureWrapButton(takeSweepBtn);

        Button solveApplyBtn = ui.Shell.Helpers.PillButton(S["QuickEqSolveApplyBtn"], () => {
            if (quickEqService.TakeCount == 0) {
                ui.Shell.Explorer.ShowToast(S["QuickEqStatusEmpty"]);
                return;
            }
            QuickEqTargetCurve target = (QuickEqTargetCurve)Math.Clamp(targetSelector.SelectedIndex, 0, 3);
            QuickEqCalibrationResult res = quickEqService.SolveCurrentSession(target);
            FilterStudioBandSpec[] specs = QuickEqCalibrationService.ApplyAndSave(res, store, playerEngine, enable: true);
            store.FilterStudioNyquistMatched = playerEngine?.FilterStudioStage?.NyquistMatched ?? true;
            store.FilterStudioBandsJson = playerEngine?.FilterStudioStage?.SerializeBandsJson() ?? "";
            store.FilterStudioEnabled = true;
            FilterStudio.RefreshFilterStudioSummaryUi();
            SoundHub.RefreshSoundHubCardsUi();
            RefreshQuickEqDialogStatus();
            ui.Shell.Explorer.ShowToast(string.Format(S["QuickEqAppliedFmt"], specs.Length, res.PreampDb));
        });
        ConfigureWrapButton(solveApplyBtn);

        primaryRow.AddView(takeSweepBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        primaryRow.AddView(solveApplyBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        root.AddView(primaryRow);

        LinearLayout secondaryRow = ui.Shell.Helpers.HRow();
        Button clearBtn = ui.Shell.Helpers.PillButton(S["QuickEqClearTakesBtn"], () => {
            if (quickEqService.TakeCount == 0) {
                return;
            }
            ui.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                $"{S["QuickEqClearTakesBtn"]} — {S["QuickEqTitle"]} ({string.Format(S["QuickEqPointsBadgeFmt"], quickEqService.TakeCount, QuickEqCalibrationService.MaxPoints)})",
                () => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    quickEqService.ClearSession();
                    RefreshQuickEqDialogStatus();
                },
                S["QuickEqClearTakesBtn"]);
        });
        ConfigureWrapButton(clearBtn);

        Button exportBtn = ui.Shell.Helpers.PillButton(S["QuickEqExportBtn"], ShowQuickEqExportDialog);
        ConfigureWrapButton(exportBtn);

        secondaryRow.AddView(clearBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        secondaryRow.AddView(exportBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        root.AddView(secondaryRow);

        RefreshQuickEqDialogStatus();

        OneUiModalDialog.Show(
            ui.Activity,
            S["QuickEqTitle"],
            S["QuickEqSub"],
            customContent: root,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconStemsCalib,
            positiveText: S["CloseBtn"]);
    }

    /// <summary>Opens the export format picker for QuickEQ solved or saved bands.</summary>
    public void ShowQuickEqExportDialog() {
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        List<FilterStudioBandSpec> bands = [];
        if (quickEqService.TakeCount > 0) {
            QuickEqCalibrationResult solved = quickEqService.SolveCurrentSession();
            bands = new List<FilterStudioBandSpec>(QuickEqSweepEngine.ToExportBands(solved.Bands));
        }
        if (bands.Count == 0) {
            bands = QuickEqCalibrationService.LoadSavedBands(store);
        }
        if (bands.Count == 0 && playerEngine?.FilterStudioStage != null) {
            bands = playerEngine.FilterStudioStage.GetBandsSnapshot();
        }
        if (bands.Count == 0) {
            ui.Shell.Explorer.ShowToast(S["QuickEqStatusEmpty"]);
            return;
        }

        int sr = Math.Max(44100, playerEngine?.OutputSampleRate ?? 48000);
        LinearLayout wrap = new(ui.Activity) { Orientation = Orientation.Vertical };

        void AddQuickEqExportRow(string label, EqExportFormat fmt) {
            Button b = ui.Shell.Helpers.PillButton(label, () => {
                try {
                    string outPath = QuickEqCalibrationService.ExportToFile(
                        ui.Activity,
                        bands,
                        fmt,
                        sr,
                        ui.Export.StudioJob.GetSelectedExportDestination());
                    ui.Shell.Explorer.ShowToast(string.Format(S["FilterStudioExportSavedFmt"], Path.GetFileName(outPath)));
                } catch (Exception ex) {
                    ui.Shell.Explorer.ShowToast(ex.Message);
                }
            });
            b.SetSingleLine(false);
            b.SetMaxLines(2);
            b.Ellipsize = null;
            b.SetMinimumHeight(ui.Shell.Helpers.Dp(44));
            wrap.AddView(b, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        }

        AddQuickEqExportRow("Equalizer APO (.txt)", EqExportFormat.EqualizerApo);
        AddQuickEqExportRow("CamillaDSP YAML (.yml)", EqExportFormat.CamillaDsp);
        AddQuickEqExportRow("MiniDSP Biquads (.txt)", EqExportFormat.MiniDsp);
        AddQuickEqExportRow("PipeWire Filter-Chain (.conf)", EqExportFormat.PipeWire);
        AddQuickEqExportRow("Minimum-Phase FIR Impulse (.wav)", EqExportFormat.FirWav);

        OneUiModalDialog.Show(
            ui.Activity,
            S["QuickEqExportTitle"],
            customContent: wrap,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconStemsCalib,
            positiveText: S["CloseBtn"]);
    }
}
