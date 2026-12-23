using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages system/USB-DAC master volume synchronization and video subtitle
/// selection/online-search dialogs.
/// </summary>
public sealed class MusicVolumeAndSubtitleController {
    readonly MainUiContext ui;
    bool isSyncingSystemVolumeUi;
    int lastSyncedMasterVolPct = -1;
    bool lastSyncedDirectUsbVol;

    MusicNowPlayingController NowPlayingCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicNowPlayingController(ui));
    MusicModalsController ModalsCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicModalsController(ui));
    Ui.Sound.RoomTransportAndTelemetryController RoomTransportCtrl =>
        ui.Controllers.GetOrCreate(() => new Ui.Sound.RoomTransportAndTelemetryController(ui));

    public MusicVolumeAndSubtitleController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void ShowSubtitlesDialog() {
        MainActivity host = ui.Host;
        LinearLayout list = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;

        void AddOptionRow(string labelText, bool selected, Action onClick) {
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
            row.Background = selected
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 85), 16f, OneUiTheme.PrimaryHigh, 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
            OneUiTheme.AttachRecoil(row, 0.97f);
            TextView tv = ui.Shell.Helpers.Label(labelText, 13f, selected ? ui.ColText : OneUiTheme.TextSecondary);
            tv.SetTypeface(null, selected ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            row.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.Click += (_, _) => {
                dlg?.Dismiss();
                onClick?.Invoke();
            };
            list.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });
        }

        AddOptionRow(ui.S["SubtitlesOff"], string.IsNullOrEmpty(ui.ShellState.activeSubtitleTrackId), () => {
            ui.ShellState.activeSubtitleTrackId = null;
            ui.ShellState.activeSubtitleCues = [];
            ui.Music.Core.MusicVideoStage?.SetSubtitles(ui.ShellState.activeSubtitleCues);
            NowPlayingCtrl.RefreshBottomActionBarVisuals();
        });

        for (int i = 0; i < ui.ShellState.discoveredSubtitles.Count; i++) {
            SubtitleTrackInfo tr = ui.ShellState.discoveredSubtitles[i];
            bool isSel = string.Equals(ui.ShellState.activeSubtitleTrackId, tr.Id, StringComparison.Ordinal);
            AddOptionRow(tr.Title, isSel, () => SelectSubtitleTrack(tr));
        }

        if (ui.ShellState.discoveredSubtitles.Count == 0) {
            TextView emptyTv = ui.Shell.Helpers.Label(ui.S["SubtitlesNoneFound"], 12f, OneUiTheme.TextMuted);
            emptyTv.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8));
            list.AddView(emptyTv);
        }

        Button onlineSubBtn = ui.Shell.Helpers.PrimaryButton(ui.S["OnlineSubsBtn"], () => {
            dlg?.Dismiss();
            ShowOnlineSubtitlesSearchDialog();
        });
        list.AddView(onlineSubBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        Button importBtn = ui.Shell.Helpers.PillButton(ui.S["SubtitlesImportBtn"], () => {
            dlg?.Dismiss();
            ui.Shell.Explorer.OpenFileWithExplorerForExtensions(
                ui.S["VideoSubtitlesTitle"],
                [".srt", ".vtt", ".ass", ".ssa", ".sub", ".txt"],
                ui.Shell.Explorer.LoadExternalSubtitleFromPath,
                CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadSubtitles);
        });
        list.AddView(importBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["VideoSubtitlesTitle"],
            null,
            icon: OneUiIconType.SubtitlesCc,
            iconBadgeColor: ui.ColAccent,
            positiveText: ui.S["DismissBtn"],
            customContent: list);
    }

    public void ShowOnlineSubtitlesSearchDialog() {
        MainActivity host = ui.Host;
        LinearLayout box = new(ui.Activity) { Orientation = Orientation.Vertical };
        string defaultQ = OnlineMetadataService.CleanSearchTerm(
            ui.ShellState.currentMediaMeta?.Title ?? (host.LoadedFile != null ? Path.GetFileNameWithoutExtension(host.LoadedFile.Path) : ""));

        EditText qInput = new(ui.Activity) {
            Text = defaultQ,
            Hint = ui.S["OnlineSearchQueryHint"],
            TextSize = 13.5f
        };
        qInput.SetTextColor(ui.ColText);
        qInput.SetHintTextColor(ui.ColMuted);
        qInput.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
        qInput.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        box.AddView(qInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["OnlineAutoBestSwitch"], ui.Store.OnlineAutoSelectBestMatch, v => ui.Store.OnlineAutoSelectBestMatch = v);

        LinearLayout resultsHost = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;

        void ApplySubtitleCandidate(OnlineSubtitleCandidate cand, bool autoPicked) {
            dlg?.Dismiss();
            Task.Run(async () => {
                string path = await OnlineMetadataService.DownloadAndExtractSubtitleAsync(ui.Activity, cand).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path)) return;
                List<SubtitleCue> cues = SubtitleService.LoadFromFilePath(path);
                ui.Activity.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed || cues.Count == 0) return;
                    SubtitleTrackInfo tr = new() {
                        Id = "ext:" + path,
                        Title = $"{cand.Title} ({cand.Language})",
                        Language = cand.Language,
                        ExternalFilePath = path
                    };
                    ui.ShellState.discoveredSubtitles.RemoveAll(s => string.Equals(s.Id, tr.Id, StringComparison.OrdinalIgnoreCase));
                    ui.ShellState.discoveredSubtitles.Insert(0, tr);
                    ui.ShellState.activeSubtitleTrackId = tr.Id;
                    ui.ShellState.activeSubtitleCues = cues;
                    ui.Music.Core.MusicVideoStage?.SetSubtitles(ui.ShellState.activeSubtitleCues);
                    NowPlayingCtrl.RefreshBottomActionBarVisuals();
                    string msg = autoPicked
                        ? string.Format(ui.S["OnlineAutoBestAppliedSub"], cand.Source, cand.Title)
                        : ui.S["OnlineAppliedSub"];
                    Toast.MakeText(ui.Activity, msg, ToastLength.Short).Show();
                });
            });
        }

        void ExecuteSubSearch() {
            string q = qInput.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(q)) return;
            resultsHost.RemoveAllViews();
            resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineSearching"], 12f, OneUiTheme.PeachText));

            Task.Run(async () => {
                List<OnlineSubtitleCandidate> list = await OnlineMetadataService.SearchSubtitlesAsync(q, ui.S["SubtitlesSearchLangCode"]).ConfigureAwait(false);
                ui.Activity.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed) return;
                    resultsHost.RemoveAllViews();
                    if (list.Count == 0) {
                        resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineNoResults"], 12f, ui.ColMuted));
                        return;
                    }

                    OnlineSubtitleCandidate exactBest = ui.Store.OnlineAutoSelectBestMatch
                        ? list.FirstOrDefault(s => s.IsExactMatch)
                        : null;
                    if (exactBest != null) {
                        ApplySubtitleCandidate(exactBest, autoPicked: true);
                        return;
                    }

                    if (ui.Store.OnlineAutoSelectBestMatch) {
                        TextView hint = ui.Shell.Helpers.Label(ui.S["OnlineNoExactFallback"], 11.5f, OneUiTheme.PeachText);
                        hint.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
                        resultsHost.AddView(hint);
                    }

                    foreach (OnlineSubtitleCandidate cand in list) {
                        LinearLayout row = ui.Shell.Helpers.HRow();
                        row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                        row.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                        OneUiTheme.AttachRecoil(row, 0.97f);

                        LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                        string exactTag = cand.IsExactMatch ? ui.S["OnlineExactMatchBadge"] : "";
                        TextView t1 = ui.Shell.Helpers.Label($"{cand.Title}{exactTag}", 12.5f, ui.ColText);
                        t1.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
                        TextView t2 = ui.Shell.Helpers.Label($"{cand.Language} • {cand.Source}", 11f, OneUiTheme.PrimaryHigh);
                        col.AddView(t1);
                        col.AddView(t2);
                        row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                        row.Click += (_, _) => ApplySubtitleCandidate(cand, autoPicked: false);
                        resultsHost.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                            BottomMargin = ui.Shell.Helpers.Dp(6)
                        });
                    }
                });
            });
        }

        Button searchBtn = ui.Shell.Helpers.PrimaryButton(ui.S["OnlineSearchAction"], ExecuteSubSearch);
        box.AddView(searchBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });
        box.AddView(resultsHost);

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["OnlineSubsBtn"],
            null,
            icon: OneUiIconType.SubtitlesCc,
            iconBadgeColor: ui.ColAccent,
            positiveText: ui.S["DismissBtn"],
            customContent: box);

        if (!string.IsNullOrWhiteSpace(defaultQ)) {
            ExecuteSubSearch();
        }
    }

    public void SelectSubtitleTrack(SubtitleTrackInfo track) {
        if (track == null) return;
        MainActivity host = ui.Host;
        string mediaPath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile?.Path;
        Task.Run(() => {
            List<SubtitleCue> cues = SubtitleService.LoadCues(ui.Activity, track, mediaPath, ui.Ffmpeg);
            ui.Activity.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) return;
                ui.ShellState.activeSubtitleTrackId = track.Id;
                ui.ShellState.activeSubtitleCues = cues;
                ui.Music.Core.MusicVideoStage?.SetSubtitles(ui.ShellState.activeSubtitleCues);
                NowPlayingCtrl.RefreshBottomActionBarVisuals();
                if (cues.Count == 0) {
                    ui.Shell.Helpers.ShowError(ui.S["SubtitlesNoneFound"]);
                }
            });
        });
    }

    /// <summary>
    /// True ONLY when Path B direct libusb UAC2 is streaming (bypassing Android AudioFlinger's media volume mixer).
    /// All standard Android audio routes (speaker, headphones, Bluetooth, AAudio, AudioTrack) link directly to Stream.Music.
    /// </summary>
    public bool IsDirectUsbSoftwareVolumeActive() =>
        ui.AudioOutput?.ProAudioDiagnostics.ActiveBackend == ActiveProAudioBackendKind.LibUsbUac2Direct;

    public int ReadSystemMediaVolumePercent(out int curIdx, out int maxIdx) {
        curIdx = 0;
        maxIdx = 15;
        try {
            if (ui.Activity.GetSystemService(Context.AudioService) is AudioManager am) {
                maxIdx = Math.Max(1, am.GetStreamMaxVolume(Android.Media.Stream.Music));
                curIdx = Math.Clamp(am.GetStreamVolume(Android.Media.Stream.Music), 0, maxIdx);
                return Math.Clamp((int)Math.Round(curIdx * 100.0 / maxIdx), 0, 100);
            }
        } catch {
            // Fallback outside AudioManager runtime
        }
        return Math.Clamp((int)Math.Round((ui.Store?.PlayerVolume ?? 1f) * 100f), 0, 100);
    }

    public int GetCurrentMasterVolumePercent() =>
        IsDirectUsbSoftwareVolumeActive()
            ? Math.Clamp((int)Math.Round((ui.Store?.PlayerVolume ?? 1f) * 100f), 0, 100)
            : ReadSystemMediaVolumePercent(out _, out _);

    public void SyncUiFromSystemMediaVolume(bool updateEngine = true) {
        MainActivity host = ui.Host;
        if (ui.ShellState.uiDestroyed || isSyncingSystemVolumeUi) {
            return;
        }
        isSyncingSystemVolumeUi = true;
        try {
            bool isDirectUsb = IsDirectUsbSoftwareVolumeActive();
            int pct;
            if (isDirectUsb) {
                pct = Math.Clamp((int)Math.Round((ui.Store?.PlayerVolume ?? 1f) * 100f), 0, 100);
                if (updateEngine && ui.PlayerEngine != null) {
                    ui.PlayerEngine.Volume = pct / 100f;
                    ui.PlayerEngine.SystemPlaybackVolume01 = 1f;
                }
            } else {
                pct = ReadSystemMediaVolumePercent(out int curIdx, out int maxIdx);
                float ratio01 = maxIdx > 0 ? Math.Clamp(curIdx / (float)maxIdx, 0f, 1f) : 1f;
                if (updateEngine && ui.PlayerEngine != null) {
                    // Keep DSP master gain at unity 1.0f (zero double attenuation) while feeding real hardware ratio to ISO 226
                    ui.PlayerEngine.Volume = 1.0f;
                    ui.PlayerEngine.SystemPlaybackVolume01 = ratio01;
                }
            }

            bool uiMatches = pct == lastSyncedMasterVolPct &&
                             isDirectUsb == lastSyncedDirectUsbVol &&
                             (ui.Music.Sections.MusicVolSeekBar == null || ui.Music.Sections.MusicVolSeekBar.Progress == pct);
            if (uiMatches) {
                return;
            }
            lastSyncedMasterVolPct = pct;
            lastSyncedDirectUsbVol = isDirectUsb;

            if (ui.Music.Sections.MusicVolSeekBar != null) {
                if (ui.Music.Sections.MusicVolSeekBar.Max != 100) ui.Music.Sections.MusicVolSeekBar.Max = 100;
                if (ui.Music.Sections.MusicVolSeekBar.Progress != pct) {
                    ui.Music.Sections.MusicVolSeekBar.Progress = pct;
                    ui.Music.Sections.MusicVolSeekBar.Invalidate();
                }
            }
            if (RoomTransportCtrl.RoomMiniVolSeekBar != null) {
                if (RoomTransportCtrl.RoomMiniVolSeekBar.Max != 100) RoomTransportCtrl.RoomMiniVolSeekBar.Max = 100;
                if (RoomTransportCtrl.RoomMiniVolSeekBar.Progress != pct) {
                    RoomTransportCtrl.RoomMiniVolSeekBar.Progress = pct;
                    RoomTransportCtrl.RoomMiniVolSeekBar.Invalidate();
                }
            }
            if (RoomTransportCtrl.RoomMiniVolChip != null) {
                RoomTransportCtrl.RoomMiniVolChip.Text = string.Format(ui.S["RoomMiniVolFmt"], pct);
            }
            ModalsCtrl.RefreshMusicPlayerControlsUi();
        } finally {
            isSyncingSystemVolumeUi = false;
        }
    }

    public void StepMasterVolumeByDelta(int deltaSteps) {
        if (deltaSteps == 0) {
            return;
        }
        if (IsDirectUsbSoftwareVolumeActive()) {
            int curPct = Math.Clamp((int)Math.Round((ui.Store?.PlayerVolume ?? 1f) * 100f), 0, 100);
            SetMasterVolumePercent(Math.Clamp(curPct + deltaSteps * 10, 0, 100));
            return;
        }
        try {
            if (ui.Activity.GetSystemService(Context.AudioService) is AudioManager am) {
                int maxIdx = Math.Max(1, am.GetStreamMaxVolume(Android.Media.Stream.Music));
                int curIdx = am.GetStreamVolume(Android.Media.Stream.Music);
                int nextIdx = Math.Clamp(curIdx + deltaSteps, 0, maxIdx);
                if (nextIdx != curIdx) {
                    am.SetStreamVolume(Android.Media.Stream.Music, nextIdx, (VolumeNotificationFlags)0);
                }
                SyncUiFromSystemMediaVolume(updateEngine: true);
                return;
            }
        } catch {
            // Fall back to percent step
        }
        SetMasterVolumePercent(Math.Clamp(ReadSystemMediaVolumePercent(out _, out _) + deltaSteps * 10, 0, 100));
    }

    public void SetMasterVolumePercent(int percent) {
        MainActivity host = ui.Host;
        if (isSyncingSystemVolumeUi) {
            return;
        }
        percent = Math.Clamp(percent, 0, 100);
        isSyncingSystemVolumeUi = true;
        try {
            bool isDirectUsb = IsDirectUsbSoftwareVolumeActive();
            if (isDirectUsb) {
                float vol = percent / 100f;
                ui.Store.PlayerVolume = vol;
                if (ui.PlayerEngine != null) {
                    ui.PlayerEngine.Volume = vol;
                    ui.PlayerEngine.SystemPlaybackVolume01 = 1f;
                }
            } else {
                float ratio01 = percent / 100f;
                try {
                    if (ui.Activity.GetSystemService(Context.AudioService) is AudioManager am) {
                        int maxIdx = Math.Max(1, am.GetStreamMaxVolume(Android.Media.Stream.Music));
                        int curIdx = am.GetStreamVolume(Android.Media.Stream.Music);
                        int targetIdx = Math.Clamp((int)Math.Round(percent * maxIdx / 100.0), 0, maxIdx);
                        if (targetIdx != curIdx) {
                            am.SetStreamVolume(Android.Media.Stream.Music, targetIdx, (VolumeNotificationFlags)0);
                        }
                        ratio01 = Math.Clamp(targetIdx / (float)maxIdx, 0f, 1f);
                    }
                } catch {
                    // Best-effort system stream write
                }
                if (ui.PlayerEngine != null) {
                    ui.PlayerEngine.Volume = 1.0f;
                    ui.PlayerEngine.SystemPlaybackVolume01 = ratio01;
                }
            }

            lastSyncedMasterVolPct = percent;
            lastSyncedDirectUsbVol = isDirectUsb;

            if (ui.Music.Sections.MusicVolSeekBar != null && ui.Music.Sections.MusicVolSeekBar.Progress != percent) {
                ui.Music.Sections.MusicVolSeekBar.Progress = percent;
                ui.Music.Sections.MusicVolSeekBar.Invalidate();
            }
            if (RoomTransportCtrl.RoomMiniVolSeekBar != null && RoomTransportCtrl.RoomMiniVolSeekBar.Progress != percent) {
                RoomTransportCtrl.RoomMiniVolSeekBar.Progress = percent;
                RoomTransportCtrl.RoomMiniVolSeekBar.Invalidate();
            }
            if (RoomTransportCtrl.RoomMiniVolChip != null) {
                RoomTransportCtrl.RoomMiniVolChip.Text = string.Format(ui.S["RoomMiniVolFmt"], percent);
            }
            ModalsCtrl.RefreshMusicPlayerControlsUi();
        } finally {
            isSyncingSystemVolumeUi = false;
        }
    }
}
