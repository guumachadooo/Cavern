using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages the 3D Stage mini transport strip, playback transport commands
/// (play/pause, stop, seek, loop, completion), and UI telemetry timer lifecycle.
/// </summary>
public sealed class RoomTransportAndTelemetryController : IDisposable {
    readonly MainUiContext ui;

    LinearLayout roomTransportPlayBtn;
    OneUiIconView roomTransportPlayIcon;
    LinearLayout roomTransportLoopBtn;
    OneUiIconView roomTransportLoopIcon;
    LinearLayout roomMiniSeekDrawer;
    bool isMiniSeekExpanded = true;
    LinearLayout roomMiniVolDrawer;
    bool isMiniVolExpanded;
    TextView roomMiniTimeText;
    Button roomMiniHrtfChip;

    int lastRoomTransportLoopState = -1;
    int lastRoomTransportVolPct = -1;
    int lastRoomTransportMiniVolExp = -1;
    int lastSyncCurSecInt = -1;
    int lastSyncTotSecInt = -1;
    string lastSyncCurStr = "00:00";
    string lastSyncTotStr = "00:00";

    Java.Lang.Runnable telemetryTickRunnable;
    bool isTelemetryTimerActive;

    internal bool IsUserSeeking { get; set; }
    internal OneUiWaveMediaSeekBar PlaybackSeekBar { get; private set; }
    internal OneUiSeekBar RoomMiniVolSeekBar { get; private set; }
    internal Button RoomMiniVolChip { get; private set; }

    PlayerTabController PlayerTabCtrl => ui.Controllers.GetOrCreate(() => new PlayerTabController(ui));
    Room3DSceneController Room3DCtrl => ui.Controllers.GetOrCreate(() => new Room3DSceneController(ui));
    StageXRayControlsController XRayCtrl => ui.Controllers.GetOrCreate(() => new StageXRayControlsController(ui));

    public RoomTransportAndTelemetryController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout BuildMiniTransportStrip() {
        LinearLayout stripCard = new(ui.Activity) { Orientation = Orientation.Vertical };
        stripCard.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, null, 20f);
        stripCard.Elevation = ui.Shell.Helpers.Dp(5);
        stripCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8));
        stripCard.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(10)
        };

        LinearLayout MakeMiniIconBtn(OneUiIconType iconType, int iconDp, bool isPlayPrimary, Color tint, Action onClick, out OneUiIconView iconOut) {
            LinearLayout btn = new(ui.Activity) { Orientation = Orientation.Horizontal, BaselineAligned = false };
            btn.SetGravity(GravityFlags.Center);
            btn.Background = isPlayPrimary
                ? OneUiTheme.CreateGlassCardDrawable(ui.Activity, Color.Argb(58, 255, 255, 255), 999f, OneUiTheme.WithAlpha(ui.ColAccent, 185))
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, Color.Argb(28, 255, 255, 255), 999f, Color.Argb(44, 255, 255, 255));
            OneUiTheme.AttachRecoil(btn, 0.88f);
            iconOut = new OneUiIconView(ui.Activity, iconType, tint);
            btn.AddView(iconOut, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(iconDp), ui.Shell.Helpers.Dp(iconDp)));
            btn.Click += (_, _) => onClick?.Invoke();
            return btn;
        }

        LinearLayout row = ui.Shell.Helpers.HRow();
        roomTransportPlayBtn = MakeMiniIconBtn(OneUiIconType.Play, 17, true, Color.White, TogglePlayPause, out roomTransportPlayIcon);
        LinearLayout back10Btn = MakeMiniIconBtn(OneUiIconType.Rewind10, 15, false, Color.Argb(210, 252, 252, 255), () => SeekRelative(-10), out _);
        LinearLayout fwd10Btn = MakeMiniIconBtn(OneUiIconType.Forward10, 15, false, Color.Argb(210, 252, 252, 255), () => SeekRelative(10), out _);
        roomTransportLoopBtn = MakeMiniIconBtn(OneUiIconType.RepeatLoop, 14, false, Color.Argb(215, 252, 252, 255), ToggleLoopMode, out roomTransportLoopIcon);

        void ToggleInlineSeekDrawer() {
            isMiniSeekExpanded = !isMiniSeekExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(roomMiniSeekDrawer, isMiniSeekExpanded);
        }

        void ToggleInlineVolDrawer() {
            isMiniVolExpanded = !isMiniVolExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(roomMiniVolDrawer, isMiniVolExpanded);
            RefreshRoomTransportButtons();
        }

        roomMiniTimeText = ui.Shell.Helpers.Label("00:00 / 00:00", 10.6f, OneUiTheme.TextSecondary);
        roomMiniTimeText.SetIncludeFontPadding(false);
        roomMiniTimeText.SetSingleLine(false);
        roomMiniTimeText.SetMaxLines(2);
        roomMiniTimeText.Gravity = GravityFlags.CenterVertical;
        roomMiniTimeText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomMiniTimeText.Typeface = OneUiTheme.GetAppleFontMedium(ui.Activity);
        roomMiniTimeText.SetMinWidth(0);
        roomMiniTimeText.SetPadding(ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(4));
        roomMiniTimeText.Click += (_, _) => ToggleInlineSeekDrawer();

        RoomMiniVolChip = ui.Shell.Helpers.PillButton(string.Format(ui.S["RoomMiniVolFmt"], ui.Music.VolumeSub.GetCurrentMasterVolumePercent()), ToggleInlineVolDrawer);
        RoomMiniVolChip.TextSize = 10.2f;
        RoomMiniVolChip.SetSingleLine(true);
        RoomMiniVolChip.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        RoomMiniVolChip.SetMinWidth(0);
        RoomMiniVolChip.SetMinimumWidth(0);
        RoomMiniVolChip.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
        RoomMiniVolChip.SetPadding(ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(4));

        roomMiniHrtfChip = ui.Shell.RoomSignal.BuildRoomMiniSpatialChip();

        row.AddView(roomTransportPlayBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(34), ui.Shell.Helpers.Dp(34)) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(back10Btn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(30), ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(fwd10Btn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(30), ui.Shell.Helpers.Dp(30)) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(roomMiniTimeText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(RoomMiniVolChip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(roomMiniHrtfChip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(4) });
        row.AddView(roomTransportLoopBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(30), ui.Shell.Helpers.Dp(30)));
        stripCard.AddView(row);

        roomMiniVolDrawer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = isMiniVolExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        roomMiniVolDrawer.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2));
        RoomMiniVolSeekBar = new OneUiSeekBar(ui.Activity) {
            Max = 100,
            Progress = ui.Music.VolumeSub.GetCurrentMasterVolumePercent(),
            SlimVolumeMode = true,
            HasDefaultReset = false
        };
        RoomMiniVolSeekBar.UserProgressChanged += v => ui.Music.VolumeSub.SetMasterVolumePercent(v);
        roomMiniVolDrawer.AddView(RoomMiniVolSeekBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        stripCard.AddView(roomMiniVolDrawer);

        roomMiniSeekDrawer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = isMiniSeekExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        roomMiniSeekDrawer.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(2));

        PlaybackSeekBar = new OneUiWaveMediaSeekBar(ui.Activity) {
            Max = 1000,
            CurrentTimeText = "00:00",
            TotalTimeText = "00:00"
        };
        PlaybackSeekBar.SetThemeByColor(OneUiTheme.Primary);
        PlaybackSeekBar.StartTrackingTouch += () => IsUserSeeking = true;
        PlaybackSeekBar.ProgressChanged += (prog, fromUser) => {
            if (fromUser && ui.PlayerEngine != null && ui.PlayerEngine.TotalSeconds > 0) {
                double preview = prog / 1000.0 * ui.PlayerEngine.TotalSeconds;
                string curStr = $"{TimeSpan.FromSeconds(preview):mm\\:ss}";
                string totStr = $"{TimeSpan.FromSeconds(ui.PlayerEngine.TotalSeconds):mm\\:ss}";
                PlaybackSeekBar.CurrentTimeText = curStr;
                PlaybackSeekBar.TotalTimeText = totStr;
                PlaybackSeekBar.Invalidate();
                if (roomMiniTimeText != null) {
                    roomMiniTimeText.Text = $"{curStr} / {totStr}";
                }
                if (ui.Music.Sections.MusicWaveSeekBar != null) {
                    ui.Music.Sections.MusicWaveSeekBar.Progress = prog;
                    ui.Music.Sections.MusicWaveSeekBar.CurrentTimeText = curStr;
                    ui.Music.Sections.MusicWaveSeekBar.TotalTimeText = totStr;
                    if (ui.Music.Sections.MusicWaveSeekBar.IsShown) {
                        ui.Music.Sections.MusicWaveSeekBar.Invalidate();
                    }
                }
            }
        };
        PlaybackSeekBar.StopTrackingTouch += () => {
            IsUserSeeking = false;
            if (ui.PlayerEngine != null && ui.PlayerEngine.TotalSeconds > 0) {
                SeekAbsoluteSeconds(PlaybackSeekBar.Progress / 1000.0 * ui.PlayerEngine.TotalSeconds);
            }
        };
        roomMiniSeekDrawer.AddView(PlaybackSeekBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        stripCard.AddView(roomMiniSeekDrawer);

        RefreshRoomTransportButtons();
        return stripCard;
    }

    public void TogglePlayPause() {
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(ui.S["NoTrack"]);
            return;
        }
        if (active.Codec == Cavern.Format.Common.Codec.TrueHD) {
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: true);
            return;
        }
        if (ui.PlayerEngine == null) {
            return;
        }
        if (ui.PlayerEngine.IsPlaying) {
            ui.PlayerEngine.IsPlaying = false;
            ui.AudioOutput?.Pause();
            double heardSec = ui.PlayerEngine?.HeardSeconds ?? ui.PlayerEngine?.CurrentSeconds ?? 0;
            SyncPlaybackUi(false, heardSec, ui.PlayerEngine.TotalSeconds);
            ui.MediaNotification?.UpdatePlaybackState(false, ui.PlayerEngine.CurrentSeconds, showNotification: true);
            ui.PlaybackStateManager?.NotifyUserPaused(
                ui.PlayerEngine.CurrentSeconds,
                ui.PlayerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? ui.Host.LoadedFile?.Path,
                ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
        } else {
            if (ui.PlayerEngine.TotalSeconds > 0 && ui.PlayerEngine.CurrentSeconds >= ui.PlayerEngine.TotalSeconds - 0.05) {
                ui.PlayerEngine.Seek(0);
            }
            if (ui.PlaybackStateManager != null && !ui.PlaybackStateManager.PrepareForPlaybackStart(
                ui.PlayerEngine.CurrentSeconds,
                ui.PlayerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? ui.Host.LoadedFile?.Path,
                ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000)) {
                AppLogger.Warn("AUDIO", "TogglePlayPause: audio focus denied by system.");
                return;
            }
            ui.PlayerEngine.IsPlaying = true;
            ui.AudioOutput?.Start();
            double heardSec = ui.PlayerEngine?.HeardSeconds ?? ui.PlayerEngine?.CurrentSeconds ?? 0;
            SyncPlaybackUi(true, heardSec, ui.PlayerEngine.TotalSeconds);
            ui.MediaNotification?.UpdatePlaybackState(true, ui.PlayerEngine.CurrentSeconds, showNotification: true);
        }
    }

    public void StopPlayback() {
        ui.Export.StudioPerf.StopStudioPerformanceRecording(autoSelectInExport: false);
        double totalSec = ui.PlayerEngine?.TotalSeconds ?? 0;
        if (ui.PlayerEngine != null) {
            ui.PlayerEngine.SetPerformancePreviewTake(null, enabled: false);
            ui.PlayerEngine.IsPlaying = false;
            ui.PlayerEngine.Seek(0);
        }
        ui.AudioOutput?.Stop();
        ui.Music.Core.MusicVideoStage?.SeekTo(0);
        ui.Music.Core.MusicVideoStage?.SyncPlaybackState(false, 0);
        ui.MediaNotification?.UpdatePlaybackState(false, 0, showNotification: false);
        ui.PlaybackStateManager?.NotifyPlaybackStopped(
            totalSec,
            ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
            ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
        SyncPlaybackUi(false, 0, totalSec);
        ui.Export.StudioPerf.RefreshStudioRecorderUi();
    }

    public void SeekRelative(double deltaSeconds) {
        if (ui.ShellState.selectedTrack == null || ui.PlayerEngine == null || ui.PlayerEngine.TotalSeconds <= 0) {
            return;
        }
        SeekAbsoluteSeconds(ui.PlayerEngine.CurrentSeconds + deltaSeconds);
    }

    public void SeekAbsoluteSeconds(double seconds) {
        if (ui.ShellState.selectedTrack == null || ui.PlayerEngine == null || ui.PlayerEngine.TotalSeconds <= 0) {
            return;
        }
        double target = Math.Clamp(seconds, 0, Math.Max(0, ui.PlayerEngine.TotalSeconds - 0.05));
        ui.PlayerEngine.Seek(target);
        ui.Music.Core.MusicVideoStage?.SeekTo(target);
        SyncPlaybackUi(ui.PlayerEngine.IsPlaying, target, ui.PlayerEngine.TotalSeconds);
        ui.MediaNotification?.UpdatePlaybackState(ui.PlayerEngine.IsPlaying, target, showNotification: true);
        ui.PlaybackStateManager?.NotifyPlaybackStateChanged(
            ui.PlayerEngine.IsPlaying,
            target,
            ui.PlayerEngine.TotalSeconds,
            ui.ShellState.currentMediaUri?.ToString() ?? ui.Host.LoadedFile?.Path,
            ui.ShellState.currentMediaMeta?.Title,
            ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
            ui.AudioOutput?.Diagnostics.SampleRate ?? 48000,
            hasSession: true);
    }

    public void OnPlayerCompleted() {
        if (ui.MusicRefs.activeLibraryQueue.Count > 1 && ui.ShellState.currentMediaMeta?.HasVideo != true && !(ui.PlayerEngine?.Loop ?? false)) {
            ui.Music.Queue.PlayLibraryQueueStep(+1);
            return;
        }
        double totalSec = ui.PlayerEngine?.TotalSeconds ?? 0;
        bool keepSession = ui.ShellState.selectedTrack != null;
        if (keepSession) {
            ui.PlaybackStateManager?.NotifyUserPaused(
                totalSec,
                totalSec,
                ui.ShellState.currentMediaUri?.ToString() ?? ui.Host.LoadedFile?.Path,
                ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
        } else {
            ui.PlaybackStateManager?.NotifyPlaybackStopped(
                totalSec,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName,
                ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
        }
        SyncPlaybackUi(false, totalSec, totalSec);
        ui.MediaNotification?.UpdatePlaybackState(false, totalSec, showNotification: keepSession);
    }

    public void ToggleLoopMode() {
        if (ui.PlayerEngine == null) {
            return;
        }
        ui.PlayerEngine.Loop = !ui.PlayerEngine.Loop;
        RefreshRoomTransportButtons();
        ui.Music.Modals.RefreshMusicPlayerControlsUi();
    }

    public void RefreshRoomTransportButtons() {
        bool isPlaying = ui.PlayerEngine?.IsPlaying ?? false;
        if (roomTransportPlayIcon != null) {
            OneUiIconType targetIcon = isPlaying ? OneUiIconType.Pause : OneUiIconType.Play;
            if (roomTransportPlayIcon.IconType != targetIcon) {
                roomTransportPlayIcon.IconType = targetIcon;
            }
        }
        if (roomTransportLoopBtn != null && roomTransportLoopIcon != null) {
            bool loop = ui.PlayerEngine?.Loop ?? false;
            int loopInt = loop ? 1 : 0;
            if (lastRoomTransportLoopState != loopInt) {
                lastRoomTransportLoopState = loopInt;
                roomTransportLoopBtn.Background = loop
                    ? OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 90), 99f, ui.ColAccent)
                    : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceElevated, 99f);
                roomTransportLoopIcon.IconColor = loop ? ui.ColText : OneUiTheme.TextSub;
            }
        }
        if (RoomMiniVolChip != null && ui.Store != null) {
            int curVolPct = ui.Music.VolumeSub.GetCurrentMasterVolumePercent();
            int expInt = isMiniVolExpanded ? 1 : 0;
            if (lastRoomTransportVolPct != curVolPct) {
                lastRoomTransportVolPct = curVolPct;
                RoomMiniVolChip.Text = string.Format(ui.S["RoomMiniVolFmt"], curVolPct);
            }
            if (lastRoomTransportMiniVolExp != expInt) {
                lastRoomTransportMiniVolExp = expInt;
                RoomMiniVolChip.Background = isMiniVolExpanded
                    ? OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 78), OneUiTheme.PillCornerDp, OneUiTheme.WithAlpha(ui.ColAccent, 185))
                    : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            }
            if (RoomMiniVolSeekBar != null && RoomMiniVolSeekBar.Progress != curVolPct) {
                RoomMiniVolSeekBar.Progress = curVolPct;
                RoomMiniVolSeekBar.Invalidate();
            }
        }
        ui.Shell.RoomSignal.SyncRoomMiniSpatialChipUi(roomMiniHrtfChip);
        PlayerTabCtrl.RefreshSignalChainBarUi();
    }

    public void SyncPlaybackUi(bool isPlaying, double curSeconds, double totSeconds) {
        ui.Music.MiniPlayer.RefreshMiniPlayerPlaybackUi(isPlaying, curSeconds, totSeconds);
        if (!ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
            return;
        }
        int prog = totSeconds > 0 ? Math.Clamp((int)(curSeconds / totSeconds * 1000.0), 0, 1000) : 0;
        int curSecInt = Math.Max(0, (int)curSeconds);
        int totSecInt = Math.Max(0, (int)totSeconds);
        if (curSecInt != lastSyncCurSecInt) {
            lastSyncCurSecInt = curSecInt;
            lastSyncCurStr = $"{TimeSpan.FromSeconds(curSecInt):mm\\:ss}";
        }
        if (totSecInt != lastSyncTotSecInt) {
            lastSyncTotSecInt = totSecInt;
            lastSyncTotStr = $"{TimeSpan.FromSeconds(totSecInt):mm\\:ss}";
        }
        string curStr = lastSyncCurStr;
        string totStr = lastSyncTotStr;

        void ApplyToWaveBar(OneUiWaveMediaSeekBar bar) {
            if (bar == null) {
                return;
            }
            bar.IsWavePlaying = isPlaying;
            if (!IsUserSeeking) {
                bar.Progress = prog;
                bar.CurrentTimeText = curStr;
                bar.TotalTimeText = totStr;
                bar.Invalidate();
            }
        }

        if (ui.Music.NowPlayingSheet.ActiveNowPlayingSubView == 2) {
            RefreshRoomTransportButtons();
            if (roomMiniTimeText != null && !IsUserSeeking) {
                string combined = $"{curStr} / {totStr}";
                if (!string.Equals(roomMiniTimeText.Text, combined, StringComparison.Ordinal)) {
                    roomMiniTimeText.Text = combined;
                }
            }
            ApplyToWaveBar(PlaybackSeekBar);
            Room3DCtrl.UpdateRoomCanvas();
        } else {
            ApplyToWaveBar(ui.Music.Sections.MusicWaveSeekBar);
            ui.Music.Modals.RefreshMusicPlayerControlsUi();
        }
    }

    public void StartTelemetryTimer() {
        int loudnessMeterTick = 0;
        telemetryTickRunnable ??= new Java.Lang.Runnable(() => {
            if (!ui.Shell.Events.IsActiveUiOwner() || !ui.ShellState.isActivityResumed) {
                isTelemetryTimerActive = false;
                return;
            }
            if (ui.PlayerEngine != null && ui.PlayerEngine.IsPlaying) {
                double heardSec = ui.PlayerEngine?.HeardSeconds ?? ui.PlayerEngine?.CurrentSeconds ?? 0;
                SyncPlaybackUi(true, heardSec, ui.PlayerEngine.TotalSeconds);
                if ((++loudnessMeterTick & 3) == 0) {
                    if (ui.ShellState.activeTab == 2 && ui.Settings.Loudness.LoudnessMeterText?.IsShown == true) {
                        ui.Settings.Loudness.RefreshLiveLoudnessMeterUi();
                    }
                    if (ui.ShellState.activeTab == 2 || ui.ShellState.activeTab == 1 || ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
                        ui.Settings.NeuralCache.RefreshLgsrUi();
                    }
                    if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen && ui.Music.NowPlayingSheet.ActiveNowPlayingSubView == 2 && ui.Store?.RoomXRayInspectorExpanded == true) {
                        XRayCtrl.RefreshSpatialXRayHud();
                    }
                }
            }
            if (!ui.ShellState.uiDestroyed && ui.ShellState.isActivityResumed && isTelemetryTimerActive) {
                long nextDelayMs = ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen ? 65 : 180;
                ui.UiHandler?.PostDelayed(telemetryTickRunnable, nextDelayMs);
            }
        });
        ResumeTelemetryTimer();
    }

    public void ResumeTelemetryTimer() {
        if (ui.ShellState.uiDestroyed || telemetryTickRunnable == null || isTelemetryTimerActive) {
            return;
        }
        isTelemetryTimerActive = true;
        ui.UiHandler?.RemoveCallbacks(telemetryTickRunnable);
        ui.UiHandler?.PostDelayed(telemetryTickRunnable, 65);
    }

    public void PauseTelemetryTimer() {
        isTelemetryTimerActive = false;
        if (telemetryTickRunnable != null) {
            ui.UiHandler?.RemoveCallbacks(telemetryTickRunnable);
        }
    }

    public void Dispose() {
        PauseTelemetryTimer();
        telemetryTickRunnable?.Dispose();
        telemetryTickRunnable = null;
    }
}
