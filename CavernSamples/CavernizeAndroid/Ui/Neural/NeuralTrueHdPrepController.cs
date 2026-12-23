using Android.App;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Manages TrueHD license confirmation, cancellable TrueHD-to-PCM decode worker,
/// progress modal UI, and active decoded track binding.
/// </summary>
public sealed class NeuralTrueHdPrepController {
    static readonly Android.OS.Handler MainThreadHandler = Android.OS.Looper.MainLooper != null ? new Android.OS.Handler(Android.OS.Looper.MainLooper) : null;
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="NeuralTrueHdPrepController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralTrueHdPrepController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    /// <summary>Prompts for TrueHD license acceptance if needed and starts decoding <paramref name="sourceTrack"/>.</summary>
    public void PrepareSelectedTrueHDTrackAsync(CavernizeTrack sourceTrack, bool autoPlayAfter) {
        if (sourceTrack == null || ui.ShellState.isPreparingTrueHD || ui.ShellState.uiDestroyed) {
            return;
        }
        string existingBin = TruehddInstallerService.ResolveExistingTruehddPath(ui.Host, ui.Store);
        if (string.IsNullOrEmpty(existingBin) || !File.Exists(existingBin)) {
            ui.Shell.Helpers.ShowError(ui.S["TruehddNotInstalled"]);
            ui.Media.Binding.BindActiveTrackToUiAndPlayer(sourceTrack);
            return;
        }

        if (!ui.Store.TruehddLicenceAccepted) {
            _ = Task.Run(async () => {
                string licText = await TruehddInstallerService.FetchLicenceTextAsync(ui.Host).ConfigureAwait(false);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || ui.ShellState.selectedTrack != sourceTrack) {
                        return;
                    }
                    OneUiModalDialog.Show(
                        ui.Host,
                        ui.S["TrueHDLicenceTitle"],
                        $"{ui.S["TrueHDLicenceDesc"]}\n\n{licText}",
                        icon: OneUiIconType.Sparkles,
                        iconBadgeColor: OneUiTheme.Primary,
                        positiveText: ui.S["TrueHDDownloadDecode"],
                        onPositive: () => {
                            ui.Store.TruehddLicenceAccepted = true;
                            StartTrueHDPrepareWorker(sourceTrack, autoPlayAfter);
                        },
                        negativeText: ui.S["CancelBtn"],
                        onNegative: () => {
                            ui.Export.Tab.SetConvertStatus(ui.S["TrueHDCancelled"], 0);
                            ui.Media.Binding.BindActiveTrackToUiAndPlayer(sourceTrack);
                        },
                        cancelable: false);
                });
            });
            return;
        }

        StartTrueHDPrepareWorker(sourceTrack, autoPlayAfter);
    }

    /// <summary>Runs the background TrueHD decoder worker with modal progress and cancellation.</summary>
    public void StartTrueHDPrepareWorker(CavernizeTrack sourceTrack, bool autoPlayAfter) {
        if (ui.ShellState.uiDestroyed || ui.ShellState.selectedTrack != sourceTrack) {
            return;
        }
        int myGen = ++ui.ShellState.truehdPrepareGeneration;
        ui.ShellState.truehdPrepareCts?.Cancel();
        ui.ShellState.truehdPrepareCts?.Dispose();
        ui.ShellState.truehdPrepareCts = new CancellationTokenSource();
        CancellationToken token = ui.ShellState.truehdPrepareCts.Token;
        ui.ShellState.isPreparingTrueHD = true;

        LinearLayout dlgContent = new(ui.Host) { Orientation = Orientation.Vertical };
        TextView dlgStatus = ui.Shell.Helpers.Label(ui.S["TrueHDDecoding"], 12.5f, OneUiTheme.TextSecondary);
        dlgStatus.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        ProgressBar dlgProgress = new(ui.Host, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000,
            Indeterminate = true
        };
        OneUiTheme.StyleProgressBar(ui.Host, dlgProgress);
        dlgContent.AddView(dlgStatus);
        dlgContent.AddView(dlgProgress, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(14)));

        Dialog progressDlg = OneUiModalDialog.Show(
            ui.Host,
            ui.S["TrueHDTitle"],
            customContent: dlgContent,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.Tertiary,
            positiveText: null,
            negativeText: ui.S["CancelBtn"],
            onNegative: () => {
                if (myGen == ui.ShellState.truehdPrepareGeneration) {
                    ui.ShellState.truehdPrepareGeneration++;
                    ui.ShellState.isPreparingTrueHD = false;
                }
                ui.ShellState.truehdPrepareCts?.Cancel();
                ui.Export.Tab.SetConvertStatus(ui.S["TrueHDCancelled"], 0);
                ui.Media.Binding.BindActiveTrackToUiAndPlayer(sourceTrack);
            },
            cancelable: false);
        ui.Modals.TrackDialog(progressDlg);

        void UpdatePrepUi(double p, string msg) {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive || myGen != ui.ShellState.truehdPrepareGeneration) return;
                dlgStatus.Text = msg ?? "";
                if (p < 0) {
                    dlgProgress.Indeterminate = true;
                } else {
                    dlgProgress.Indeterminate = false;
                    dlgProgress.Progress = Math.Clamp((int)Math.Round(p * 1000.0), 0, 1000);
                }
                ui.Export.Tab.SetConvertStatus(msg, p);
            });
        }

        Task.Run(() => {
            try {
                string truehddPath = TruehddInstallerService.ResolveExistingTruehddPath(ui.Host, ui.Store);
                if (string.IsNullOrEmpty(truehddPath) || !File.Exists(truehddPath)) {
                    throw new FileNotFoundException(ui.S["TruehddNotInstalled"]);
                }
                Truehdd.CustomExecutablePath = truehddPath;

                token.ThrowIfCancellationRequested();
                int? forcedPres = ui.Store.MlpPresentation >= 0 ? ui.Store.MlpPresentation : null;
                TrueHDDecodeResult res = TrueHDDecoderService.DecodeTrack(
                    ui.Host,
                    sourceTrack,
                    ui.Host.LoadedFile?.Path,
                    ui.Ffmpeg.Found ? ui.Ffmpeg.Location : null,
                    truehddPath,
                    forcedPres,
                    UpdatePrepUi,
                    token);

                void CleanupDecodedResult() {
                    try { TrueHDDecoderService.CleanupWorkDirectory(res.SessionDirectory); } catch { }
                    try { res.DecodedTrack?.Dispose(); } catch { }
                }
                if (!ui.IsUiAlive) {
                    if (myGen == ui.ShellState.truehdPrepareGeneration) {
                        ui.ShellState.isPreparingTrueHD = false;
                    }
                    CleanupDecodedResult();
                    return;
                }
                bool posted = MainThreadHandler?.Post(() => {
                    bool uiAccepted = false;
                    try {
                        try { progressDlg?.Dismiss(); } catch { }
                        if (myGen == ui.ShellState.truehdPrepareGeneration) {
                            ui.ShellState.isPreparingTrueHD = false;
                        }
                        if (!ui.IsUiAlive || ui.ShellState.selectedTrack != sourceTrack || myGen != ui.ShellState.truehdPrepareGeneration) {
                            return;
                        }
                        ui.ShellState.decodedTrueHDTrack = res.DecodedTrack;
                        ui.ShellState.activeTrueHDSessionDir = res.SessionDirectory;
                        uiAccepted = true;
                        ui.Export.Tab.SetConvertStatus(ui.S["Ready"], 0);
                        ui.Media.Binding.BindActiveTrackToUiAndPlayer(ui.ShellState.decodedTrueHDTrack);
                        if (autoPlayAfter && ui.ShellState.decodedTrueHDTrack != null) {
                            ui.Sound.Transport.TogglePlayPause();
                        }
                    } finally {
                        if (!uiAccepted) {
                            CleanupDecodedResult();
                        }
                    }
                }) == true;
                if (!posted) {
                    if (myGen == ui.ShellState.truehdPrepareGeneration) {
                        ui.ShellState.isPreparingTrueHD = false;
                    }
                    CleanupDecodedResult();
                }
            } catch (System.OperationCanceledException) {
                AppLogger.Info("TrueHD decode cancelled by user.");
                if (!ui.IsUiAlive && myGen == ui.ShellState.truehdPrepareGeneration) {
                    ui.ShellState.isPreparingTrueHD = false;
                }
                ui.RunOnUiThreadSafe(() => {
                    try { progressDlg?.Dismiss(); } catch { }
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    if (myGen == ui.ShellState.truehdPrepareGeneration) {
                        ui.ShellState.isPreparingTrueHD = false;
                        ui.Export.Tab.SetConvertStatus(ui.S["TrueHDCancelled"], 0);
                        ui.Media.Binding.BindActiveTrackToUiAndPlayer(sourceTrack);
                    }
                });
            } catch (Exception ex) {
                AppLogger.Error("PrepareSelectedTrueHDTrackAsync", ex);
                if (!ui.IsUiAlive && myGen == ui.ShellState.truehdPrepareGeneration) {
                    ui.ShellState.isPreparingTrueHD = false;
                }
                ui.RunOnUiThreadSafe(() => {
                    try { progressDlg?.Dismiss(); } catch { }
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    if (myGen == ui.ShellState.truehdPrepareGeneration) {
                        ui.ShellState.isPreparingTrueHD = false;
                        ui.Export.Tab.SetConvertStatus(ex.Message, 0);
                        ui.Media.Binding.BindActiveTrackToUiAndPlayer(sourceTrack);
                        ui.Shell.Helpers.ShowError(ex.Message);
                    }
                });
            }
        });
    }
}
