using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Manages the Studio Performance Vocal Recorder card: live mic take capture, playback preview,
/// take discard, recording duration timer, and status UI synchronization.
/// </summary>
public sealed class StudioPerformanceRecorderController {
    readonly MainUiContext ui;

    TextView studioRecStatusText;
    Button studioRecRecordBtn, studioRecPreviewBtn, studioRecDiscardBtn;
    LinearLayout studioRecActionRow;
    Java.Lang.Runnable studioRecTimerRunnable;

    /// <summary>Initializes a new <see cref="StudioPerformanceRecorderController"/> bound to <paramref name="ui"/>.</summary>
    public StudioPerformanceRecorderController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public string LastRecordedTrackSourcePath { get; set; } = "";

    StudioExportController ExportCtrl => ui.Controllers.GetOrCreate(() => new StudioExportController(ui));
    AndroidStrings S => ui.S;

    /// <summary>Builds the One UI 9 Studio Performance Vocal Recorder card.</summary>
    public LinearLayout BuildStudioPerformanceRecorderCard() {
        MainActivity host = ui.Host;
        LinearLayout card = ui.Shell.Helpers.Card(S["StudioRecCardTitle"], OneUiIconType.Microphone, OneUiTheme.FunctionalRed);

        TextView sub = ui.Shell.Helpers.Label(S["StudioRecCardSub"], 11.6f, OneUiTheme.TextSub);
        sub.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        card.AddView(sub);

        studioRecStatusText = ui.Shell.Helpers.Label(S["StudioRecStatusIdle"], 12.2f, OneUiTheme.TextSecondary);
        studioRecStatusText.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6));
        studioRecStatusText.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        card.AddView(studioRecStatusText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        studioRecRecordBtn = ui.Shell.Helpers.PrimaryButton(S["StudioRecStartBtn"], OnStudioRecordToggleClicked);
        card.AddView(studioRecRecordBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        studioRecActionRow = ui.Shell.Helpers.HRow();
        studioRecActionRow.Visibility = ViewStates.Gone;
        studioRecPreviewBtn = ui.Shell.Helpers.SecondaryButton(S["StudioRecPreviewBtn"], OnStudioPreviewToggleClicked);
        studioRecDiscardBtn = ui.Shell.Helpers.PillButton(S["StudioRecDiscardBtn"], OnStudioDiscardTakeClicked);
        studioRecActionRow.AddView(studioRecPreviewBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.3f) {
            RightMargin = ui.Shell.Helpers.Dp(8)
        });
        studioRecActionRow.AddView(studioRecDiscardBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.7f));
        card.AddView(studioRecActionRow, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });

        return card;
    }

    /// <summary>Starts or stops live vocal performance recording over the active track.</summary>
    public void OnStudioRecordToggleClicked() {
        MainActivity host = ui.Host;
        if (ui.ShellState.uiDestroyed || ui.PlayerEngine == null) {
            return;
        }
        LiveMicrophoneBridge mic = ui.PlayerEngine.LiveMicBridge;
        if (mic.IsRecordingPerformance) {
            StopStudioPerformanceRecording(autoSelectInExport: true);
            return;
        }

        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(S["NoTrack"]);
            return;
        }
        if (active.Codec == Codec.TrueHD) {
            ui.Export.ConverterTrackInfo.PendingTrueHDStudioTrack = ui.ShellState.selectedTrack;
            ui.Export.ConverterTrackInfo.PendingPostTrueHDStudioAction = OnStudioRecordToggleClicked;
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }
        if (!ui.Shell.Permissions.RequestRecordAudioPermissionIfNeeded()) {
            Toast.MakeText(ui.Activity, S["StudioRecGrantMicToast"], ToastLength.Long).Show();
            return;
        }

        // Stop any active take preview before recording a fresh take
        ui.PlayerEngine.SetPerformancePreviewTake(null, enabled: false);

        if (!(ui.AudioOutput?.EnsureStudioRecordingCapture(true) ?? false)) {
            ui.Shell.Helpers.ShowError(S["StudioRecMicFailedToast"]);
            return;
        }
        ui.PlaybackStateManager?.NotifyLiveMicActive(true);

        if (!ui.PlayerEngine.IsPlaying) {
            if (ui.PlayerEngine.TotalSeconds > 0 && ui.PlayerEngine.CurrentSeconds >= ui.PlayerEngine.TotalSeconds - 0.1) {
                ui.PlayerEngine.Seek(0);
            }
            if (ui.PlaybackStateManager != null && !ui.PlaybackStateManager.PrepareForPlaybackStart(
                ui.PlayerEngine.CurrentSeconds,
                ui.PlayerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? host.LoadedFile?.Path,
                ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000)) {
                ui.AudioOutput?.EnsureStudioRecordingCapture(false);
                ui.PlaybackStateManager.NotifyLiveMicActive(ui.PlayerEngine.IsLiveMonitoringOrCalibrating);
                AppLogger.Warn("AUDIO", "OnStudioRecordToggleClicked: audio focus denied by system.");
                return;
            }
            ui.PlayerEngine.IsPlaying = true;
            ui.AudioOutput?.Start();
            ui.Sound.Transport.SyncPlaybackUi(true, ui.PlayerEngine.CurrentSeconds, ui.PlayerEngine.TotalSeconds);
            ui.MediaNotification?.UpdatePlaybackState(true, ui.PlayerEngine.CurrentSeconds, showNotification: true);
        }

        int captureSr = mic.SampleRate >= 8000 ? mic.SampleRate : ui.PlayerEngine.OutputSampleRate;
        mic.StartPerformanceRecording(captureSr, ui.PlayerEngine.CurrentTrackSample);
        StartStudioRecUiTimer();
        RefreshStudioRecorderUi();
        Toast.MakeText(ui.Activity, S["StudioRecStartedToast"], ToastLength.Short).Show();
    }

    /// <summary>Stops an active performance recording and optionally selects it for Studio Export.</summary>
    public void StopStudioPerformanceRecording(bool autoSelectInExport) {
        MainActivity host = ui.Host;
        StopStudioRecUiTimer();
        if (ui.PlayerEngine == null) {
            ui.PlaybackStateManager?.NotifyLiveMicActive(false);
            return;
        }
        LiveMicrophoneBridge mic = ui.PlayerEngine.LiveMicBridge;
        if (!mic.IsRecordingPerformance) {
            ui.PlaybackStateManager?.NotifyLiveMicActive(ui.PlayerEngine.IsLiveMonitoringOrCalibrating);
            return;
        }
        PerformanceRecordingTake take = mic.StopPerformanceRecording();
        ui.AudioOutput?.EnsureStudioRecordingCapture(false);
        ui.PlaybackStateManager?.NotifyLiveMicActive(ui.PlayerEngine.IsLiveMonitoringOrCalibrating);

        if (take != null && take.HasAudio) {
            if (autoSelectInExport && ui.Store != null) {
                ui.Store.StudioOptPerformance = true;
                Switch perfSwitch = ExportCtrl.OptPerformanceSwitch;
                if (!ui.ShellState.uiDestroyed && perfSwitch != null && !perfSwitch.Checked) {
                    perfSwitch.Checked = true;
                }
            }
            if (!ui.ShellState.uiDestroyed) {
                Toast.MakeText(
                    ui.Activity,
                    string.Format(S["StudioRecStoppedToastFmt"], FormatMmSs(take.DurationSeconds)),
                    ToastLength.Short).Show();
            }
        }
        RefreshStudioRecorderUi();
        ui.Export.ConverterTab.RefreshStudioW12ContextUi();
    }

    /// <summary>Toggles playback preview of the latest recorded vocal performance take.</summary>
    public void OnStudioPreviewToggleClicked() {
        MainActivity host = ui.Host;
        if (ui.ShellState.uiDestroyed || ui.PlayerEngine == null) {
            return;
        }
        PerformanceRecordingTake take = ui.PlayerEngine.LiveMicBridge.LatestRecordedTake;
        if (take == null || !take.HasAudio) {
            Toast.MakeText(ui.Activity, S["StudioRecNeedTakeToast"], ToastLength.Short).Show();
            return;
        }

        if (ui.PlayerEngine.IsPreviewingRecordedPerformance && ui.PlayerEngine.IsPlaying) {
            ui.PlayerEngine.SetPerformancePreviewTake(null, enabled: false);
            ui.PlayerEngine.IsPlaying = false;
            ui.AudioOutput?.Pause();
            ui.Sound.Transport.SyncPlaybackUi(false, ui.PlayerEngine.CurrentSeconds, ui.PlayerEngine.TotalSeconds);
            ui.MediaNotification?.UpdatePlaybackState(false, ui.PlayerEngine.CurrentSeconds, showNotification: true);
            ui.PlaybackStateManager?.NotifyUserPaused(
                ui.PlayerEngine.CurrentSeconds,
                ui.PlayerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? host.LoadedFile?.Path,
                ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
            RefreshStudioRecorderUi();
            return;
        }

        int trackSr = ui.Media.Binding.GetActiveTrack()?.SampleRate is int sr && sr > 0
            ? sr
            : (take.SampleRate > 0 ? take.SampleRate : 48000);
        double startSec = (double)take.StartTrackSample / trackSr;
        if (ui.PlayerEngine.TotalSeconds > 0) {
            startSec = Math.Clamp(startSec, 0.0, Math.Max(0.0, ui.PlayerEngine.TotalSeconds - 0.1));
        }
        ui.PlayerEngine.Seek(startSec);
        if (ui.PlaybackStateManager != null && !ui.PlaybackStateManager.PrepareForPlaybackStart(
            startSec,
            ui.PlayerEngine.TotalSeconds,
            ui.ShellState.currentMediaUri?.ToString() ?? host.LoadedFile?.Path,
            ui.ShellState.currentMediaMeta?.Title,
            ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
            ui.AudioOutput?.Diagnostics.SampleRate ?? 48000)) {
            AppLogger.Warn("AUDIO", "OnStudioPreviewToggleClicked: audio focus denied by system.");
            return;
        }
        ui.PlayerEngine.SetPerformancePreviewTake(take, enabled: true);
        ui.PlayerEngine.IsPlaying = true;
        ui.AudioOutput?.Start();
        ui.Sound.Transport.SyncPlaybackUi(true, startSec, ui.PlayerEngine.TotalSeconds);
        ui.MediaNotification?.UpdatePlaybackState(true, startSec, showNotification: true);
        RefreshStudioRecorderUi();
        Toast.MakeText(ui.Activity, S["StudioRecPreviewingToast"], ToastLength.Short).Show();
    }

    /// <summary>Discards any recorded performance take and clears the Studio Export inclusion toggle.</summary>
    public void OnStudioDiscardTakeClicked() {
        if (ui.PlayerEngine == null) {
            return;
        }
        LiveMicrophoneBridge mic = ui.PlayerEngine.LiveMicBridge;
        if (mic == null || (!mic.IsRecordingPerformance && !mic.HasRecordedPerformance)) {
            return;
        }
        ui.ConfirmDestructiveAction(
            S["ConfirmDeleteTitle"],
            $"{S["StudioRecDiscardBtn"]} — {S["StudioRecCardTitle"]}",
            () => {
                if (ui.PlayerEngine == null) {
                    return;
                }
                StopStudioPerformanceRecording(autoSelectInExport: false);
                ui.PlayerEngine.SetPerformancePreviewTake(null, enabled: false);
                ui.PlayerEngine.LiveMicBridge.ClearRecordedPerformance();
                if (ui.Store != null && ui.Store.StudioOptPerformance) {
                    ui.Store.StudioOptPerformance = false;
                    Switch perfSwitch = ExportCtrl.OptPerformanceSwitch;
                    if (perfSwitch != null && perfSwitch.Checked) {
                        perfSwitch.Checked = false;
                    }
                }
                RefreshStudioRecorderUi();
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
                if (ui.IsUiAlive) {
                    Toast.MakeText(ui.Activity, S["StudioRecDiscardedToast"], ToastLength.Short).Show();
                }
            },
            S["StudioRecDiscardBtn"]);
    }

    void StartStudioRecUiTimer() {
        StopStudioRecUiTimer();
        studioRecTimerRunnable = new Java.Lang.Runnable(() => {
            if (ui.ShellState.uiDestroyed || ui.PlayerEngine == null || !ui.PlayerEngine.LiveMicBridge.IsRecordingPerformance) {
                return;
            }
            RefreshStudioRecorderUi();
            ui.UiHandler?.PostDelayed(studioRecTimerRunnable, 200);
        });
        ui.UiHandler?.PostDelayed(studioRecTimerRunnable, 200);
    }

    void StopStudioRecUiTimer() {
        if (studioRecTimerRunnable != null) {
            ui.UiHandler?.RemoveCallbacks(studioRecTimerRunnable);
            studioRecTimerRunnable = null;
        }
    }

    /// <summary>Updates recorder status badge, button labels, and action-row visibility.</summary>
    public void RefreshStudioRecorderUi() {
        if (ui.ShellState.uiDestroyed || studioRecStatusText == null || ui.PlayerEngine == null) {
            return;
        }
        LiveMicrophoneBridge mic = ui.PlayerEngine.LiveMicBridge;
        bool isRec = mic.IsRecordingPerformance;
        PerformanceRecordingTake take = mic.LatestRecordedTake;
        bool hasTake = take != null && take.HasAudio;
        bool isPreviewing = ui.PlayerEngine.IsPreviewingRecordedPerformance && ui.PlayerEngine.IsPlaying;

        if (isRec) {
            string dur = FormatMmSs(mic.RecordingDurationSeconds);
            studioRecStatusText.Text = string.Format(S["StudioRecStatusRecordingFmt"], dur, mic.PeakDbfs);
            studioRecStatusText.SetTextColor(OneUiTheme.FunctionalRed);
            studioRecStatusText.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 32), 12f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalRed, 150), 1f);
            if (studioRecRecordBtn != null) {
                studioRecRecordBtn.Text = S["StudioRecStopBtn"];
                studioRecRecordBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.FunctionalRed, OneUiTheme.PillCornerDp);
            }
            if (studioRecActionRow != null) {
                studioRecActionRow.Visibility = ViewStates.Gone;
            }
        } else if (hasTake) {
            string dur = FormatMmSs(take.DurationSeconds);
            studioRecStatusText.Text = isPreviewing
                ? string.Format(S["StudioRecStatusPreviewingFmt"], dur)
                : string.Format(S["StudioRecStatusReadyFmt"], dur, take.PeakDbfs);
            studioRecStatusText.SetTextColor(isPreviewing ? OneUiTheme.IconSystemInfo : OneUiTheme.FunctionalGreen);
            Color tint = isPreviewing ? OneUiTheme.IconSystemInfo : OneUiTheme.FunctionalGreen;
            studioRecStatusText.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(tint, 26), 12f, OneUiTheme.WithAlpha(tint, 130), 1f);
            if (studioRecRecordBtn != null) {
                studioRecRecordBtn.Text = S["StudioRecReRecordBtn"];
                studioRecRecordBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.Primary, OneUiTheme.PillCornerDp);
                studioRecRecordBtn.SetTextColor(OneUiTheme.OnPrimary);
            }
            if (studioRecPreviewBtn != null) {
                studioRecPreviewBtn.Text = isPreviewing ? S["StudioRecStopPreviewBtn"] : S["StudioRecPreviewBtn"];
            }
            if (studioRecActionRow != null) {
                studioRecActionRow.Visibility = ViewStates.Visible;
            }
        } else {
            studioRecStatusText.Text = S["StudioRecStatusIdle"];
            studioRecStatusText.SetTextColor(OneUiTheme.TextSecondary);
            studioRecStatusText.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
            if (studioRecRecordBtn != null) {
                studioRecRecordBtn.Text = S["StudioRecStartBtn"];
                studioRecRecordBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.Primary, OneUiTheme.PillCornerDp);
                studioRecRecordBtn.SetTextColor(OneUiTheme.OnPrimary);
            }
            if (studioRecActionRow != null) {
                studioRecActionRow.Visibility = ViewStates.Gone;
            }
        }
    }

    internal void SetControlsBusy(bool running) {
        if (studioRecRecordBtn != null) studioRecRecordBtn.Enabled = !running;
        if (studioRecPreviewBtn != null) studioRecPreviewBtn.Enabled = !running;
        if (studioRecDiscardBtn != null) studioRecDiscardBtn.Enabled = !running;
    }

    /// <summary>Formats <paramref name="seconds"/> as <c>mm:ss</c>.</summary>
    public static string FormatMmSs(double seconds) {
        int totalSec = Math.Max(0, (int)Math.Floor(seconds));
        return $"{totalSec / 60:00}:{totalSec % 60:00}";
    }
}
