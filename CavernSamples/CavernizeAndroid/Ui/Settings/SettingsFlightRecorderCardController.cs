using System.Globalization;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages the Settings Flight Recorder status/switches sync and the Saved Recordings Manager modal.
/// </summary>
public sealed class SettingsFlightRecorderCardController {
    readonly MainUiContext ui;

    internal Switch floatingRecorderVoiceNarrationSwitch;

    /// <summary>Initializes a new <see cref="SettingsFlightRecorderCardController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsFlightRecorderCardController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsDiagnosticsController DiagCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsDiagnosticsController(ui));

    /// <summary>Synchronizes the Flight Recorder switches, overlay toggle visuals, and live/saved recording count.</summary>
    public void RefreshFlightRecorderUi() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        if (ui.SettingsRefs.floatingRecorderEnableSwitch != null && ui.SettingsRefs.floatingRecorderEnableSwitch.Checked != Store.FloatingRecorderEnabled) {
            ui.SettingsRefs.floatingRecorderEnableSwitch.Checked = Store.FloatingRecorderEnabled;
        }
        if (ui.SettingsRefs.floatingRecorderDuplexSwitch != null && ui.SettingsRefs.floatingRecorderDuplexSwitch.Checked != Store.FloatingRecorderIncludeDuplexInput) {
            ui.SettingsRefs.floatingRecorderDuplexSwitch.Checked = Store.FloatingRecorderIncludeDuplexInput;
        }
        if (floatingRecorderVoiceNarrationSwitch != null && floatingRecorderVoiceNarrationSwitch.Checked != Store.FloatingRecorderIncludeVoiceNarration) {
            floatingRecorderVoiceNarrationSwitch.Checked = Store.FloatingRecorderIncludeVoiceNarration;
        }
        ui.ShellState.floatingRecorderOverlay?.RefreshVoiceToggleVisuals();

        FlightRecorderLiveStatus live = DiagnosticFlightRecorderService.GetLiveStatus();
        if (ui.SettingsRefs.floatingRecorderStatusText != null) {
            if (live.State == FlightRecorderState.Recording) {
                int totalSec = Math.Max(0, (int)Math.Floor(live.ElapsedSeconds));
                string mmss = $"{totalSec / 60:00}:{totalSec % 60:00}";
                ui.SettingsRefs.floatingRecorderStatusText.Text = string.Format(
                    S["FlightRecStatusRecordingFmt"],
                    mmss,
                    live.EventCount,
                    live.BookmarkCount);
                ui.SettingsRefs.floatingRecorderStatusText.SetTextColor(OneUiTheme.FunctionalRed);
            } else {
                int shownCount = Math.Max(0, ui.SettingsRefs.cachedFlightRecCount);
                string pillState = Store.FloatingRecorderEnabled ? S["StatusOnTag"] : S["StatusOffTag"];
                ui.SettingsRefs.floatingRecorderStatusText.Text = string.Format(S["FlightRecStatusIdleFmt"], shownCount, pillState);
                ui.SettingsRefs.floatingRecorderStatusText.SetTextColor(Store.FloatingRecorderEnabled ? OneUiTheme.FunctionalGreen : OneUiTheme.TextSub);
            }
        }

        int myGen = Interlocked.Increment(ref ui.SettingsRefs.flightRecRefreshGen);
        _ = Task.Run(() => {
            int count = DiagnosticFlightRecorderService.ListRecordings(ui.Activity).Count;
            if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.SettingsRefs.flightRecRefreshGen)) {
                return;
            }
            bool changed = count != ui.SettingsRefs.cachedFlightRecCount;
            ui.SettingsRefs.cachedFlightRecCount = count;
            if (changed && !ui.ShellState.uiDestroyed) {
                Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed || ui.SettingsRefs.floatingRecorderStatusText == null || Store == null) {
                        return;
                    }
                    if (!DiagnosticFlightRecorderService.IsRecording) {
                        string pillState = Store.FloatingRecorderEnabled ? S["StatusOnTag"] : S["StatusOffTag"];
                        ui.SettingsRefs.floatingRecorderStatusText.Text = string.Format(S["FlightRecStatusIdleFmt"], count, pillState);
                    }
                });
            }
        });
    }

    /// <summary>Opens the Saved Flight Recordings manager modal with ZIP share, cloud upload, and delete.</summary>
    public void ShowSavedRecordingsManagerModal() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        LinearLayout listHost = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView loadingTv = ui.Shell.Helpers.Label(S["LibraryLoadingCached"], 12f, OneUiTheme.TextSub);
        loadingTv.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        listHost.AddView(loadingTv);
        body.AddView(listHost);

        void ReloadList() {
            _ = Task.Run(() => {
                List<FlightRecordingManifest> items = DiagnosticFlightRecorderService.ListRecordings(ui.Activity);
                ui.SettingsRefs.cachedFlightRecCount = items.Count;
                if (ui.ShellState.uiDestroyed) {
                    return;
                }
                Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed) {
                        return;
                    }
                    listHost.RemoveAllViews();
                    if (items.Count == 0) {
                        TextView emptyTv = ui.Shell.Helpers.Label(S["FlightRecEmptyListMsg"], 12.2f, OneUiTheme.TextSub);
                        emptyTv.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8));
                        listHost.AddView(emptyTv);
                        RefreshFlightRecorderUi();
                        return;
                    }
                    foreach (FlightRecordingManifest rec in items) {
                        FlightRecordingManifest item = rec;
                        LinearLayout rowCard = new(ui.Activity) { Orientation = Orientation.Vertical };
                        rowCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                        rowCard.Background = OneUiTheme.CreateRoundedDrawable(
                            ui.Activity,
                            OneUiTheme.SurfaceElevated,
                            14f,
                            OneUiTheme.BorderSubtle,
                            1f);
                        LinearLayout.LayoutParams rowLp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                            BottomMargin = ui.Shell.Helpers.Dp(8)
                        };

                        string titleText = string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name;
                        TextView nameTv = ui.Shell.Helpers.Label(titleText, 13.2f, ColText);
                        nameTv.SetTypeface(null, TypefaceStyle.Bold);
                        rowCard.AddView(nameTv);

                        string when = item.CreatedUtc;
                        if (DateTime.TryParse(item.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime utcDt)) {
                            when = utcDt.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                        }
                        string audioTag = !string.IsNullOrEmpty(item.AudioOutputFile)
                            ? $"{item.AudioSampleRate / 1000.0:0.#}kHz {(item.FlacCompressed ? "FLAC" : "WAV")}"
                            : S["FlightRecAudioNone"];
                        long sizeKb = Math.Max(1L, item.TotalBytes / 1024L);
                        string metaText = $"{when} · {item.DurationSeconds:0.0}s · {audioTag} · {sizeKb} KB · {item.JankCount} jank · {item.GlitchWindows} glitch · {item.ErrorCount} err";
                        TextView metaTv = ui.Shell.Helpers.Label(metaText, 11.2f, OneUiTheme.TextSub);
                        metaTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
                        rowCard.AddView(metaTv);

                        if (!string.IsNullOrWhiteSpace(item.Notes)) {
                            TextView notesTv = ui.Shell.Helpers.Label(item.Notes, 11.2f, OneUiTheme.TextMuted);
                            notesTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
                            rowCard.AddView(notesTv);
                        }

                        LinearLayout btnRow = ui.Shell.Helpers.HRow();
                        Button zipBtn = ui.Shell.Helpers.PillButton(S["FlightRecShareZipBtn"], () => {
                            _ = Task.Run(async () => {
                                string zipPath = null;
                                string err = "";
                                try {
                                    zipPath = await DiagnosticFlightRecorderService.CreateShareableZipAsync(ui.Activity, item.Id).ConfigureAwait(false);
                                } catch (Exception ex) {
                                    err = ex.Message;
                                }
                                if (!ui.ShellState.uiDestroyed) {
                                    Host.RunOnUiThread(() => {
                                        if (!string.IsNullOrEmpty(zipPath)) {
                                            ui.Export.JobRunner.ShareLocalFile(zipPath);
                                        } else {
                                            Toast.MakeText(ui.Activity, string.Format(S["FlightRecZipFailToast"], string.IsNullOrEmpty(err) ? "empty archive" : err), ToastLength.Long).Show();
                                        }
                                    });
                                }
                            });
                        }, active: true);
                        Button uploadBtn = ui.Shell.Helpers.PillButton(S["FlightRecUploadBtn"], () => {
                            Toast.MakeText(ui.Activity, S["FlightRecUploadStartedToast"], ToastLength.Short).Show();
                            _ = Task.Run(async () => {
                                CloudLogSyncResult res = await CloudLogSyncService.UploadFlightRecordingSummaryAsync(ui.Activity, Store, item.Id).ConfigureAwait(false);
                                if (!ui.ShellState.uiDestroyed) {
                                    Host.RunOnUiThread(() => {
                                        Toast.MakeText(ui.Activity, res.Message, ToastLength.Long).Show();
                                        DiagCtrl.RefreshLogSummaryLabel();
                                    });
                                }
                            });
                        });
                        Button delBtn = ui.Shell.Helpers.PillButton(S["FlightRecDeleteBtn"], () => {
                            ui.Shell.Helpers.ConfirmDestructiveAction(
                                S["FlightRecDeleteConfirmTitle"],
                                string.Format(S["FlightRecDeleteConfirmMsgFmt"], titleText),
                                () => {
                                    _ = Task.Run(() => {
                                        (bool deleted, _) = DiagnosticFlightRecorderService.DeleteRecording(item.Id);
                                        if (!ui.ShellState.uiDestroyed) {
                                            Host.RunOnUiThread(() => {
                                                if (deleted) {
                                                    Toast.MakeText(ui.Activity, S["FlightRecDeletedToast"], ToastLength.Short).Show();
                                                }
                                                ReloadList();
                                            });
                                        }
                                    });
                                },
                                S["FlightRecDeleteBtn"]);
                        });
                        btnRow.AddView(zipBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
                        btnRow.AddView(uploadBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
                        btnRow.AddView(delBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.85f));
                        rowCard.AddView(btnRow);

                        listHost.AddView(rowCard, rowLp);
                    }
                    RefreshFlightRecorderUi();
                });
            });
        }

        ReloadList();
        OneUiModalDialog.Show(
            ui.Activity,
            S["FlightRecManageModalTitle"],
            customContent: body,
            icon: OneUiIconType.Logs,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["OkBtn"],
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["FlightRecHelpTitle"], S["FlightRecHelpBody"], OneUiIconType.Logs));
    }
}
