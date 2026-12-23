using System.Numerics;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages the 3D Room Simulator canvas, lock/preset/fine-tune controls,
/// Spatial Choreography selector/clarifier, and Neural 3D prep status UI.
/// </summary>
public sealed class Room3DSceneController {
    readonly MainUiContext ui;
    readonly List<Button> roomPresetBtns = [];

    LinearLayout roomLockBtn;
    OneUiIconView roomLockIcon;
    TextView roomLockText;
    Button fineTuneToggleBtn;
    LinearLayout fineTuneContainer;
    bool isFineTuneExpanded;
    OneUiSeekBar seekBarPosX, seekBarPosZ, seekBarPosY, seekBarYaw, seekBarPitch;
    TextView roomTelemetryText;
    Button roomResetAllBtn;

    internal RoomSimulatorView RoomView { get; private set; }
    internal OneUiInlineSelector SpatialChoreoSelector { get; private set; }
    internal TextView SpatialChoreoTierBadgeText { get; private set; }
    internal int ChoreoBuildGeneration { get; set; }
    internal NeuralSeparatedTrack LastChoreoBuiltStemTrack { get; set; }
    internal SpatialChoreoMode LastChoreoBuiltMode { get; set; } = SpatialChoreoMode.Off;
    internal string LastChoreoBuiltLyricsSig { get; set; } = string.Empty;
    internal Button RoomNeuralPrepBtn { get; set; }
    internal TextView RoomNeuralStatusText { get; set; }

    PlayerTabController PlayerTabCtrl => ui.Controllers.GetOrCreate(() => new PlayerTabController(ui));
    StageMixerRowController StageMixerCtrl => ui.Controllers.GetOrCreate(() => new StageMixerRowController(ui));
    StageXRayControlsController XRayCtrl => ui.Controllers.GetOrCreate(() => new StageXRayControlsController(ui));
    SpatialV42Controller SpatialV42Ctrl => ui.Controllers.GetOrCreate(() => new SpatialV42Controller(ui));

    public Room3DSceneController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout BuildRoomSimulatorCard() {
        LinearLayout roomCard = ui.Shell.Helpers.Card();

        LinearLayout roomHeader = ui.Shell.Helpers.HRow();
        roomHeader.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        roomHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Room3D, OneUiTheme.IconSpatial, 30));
        TextView roomTitleTv = ui.Shell.Helpers.SectionTitle(ui.S["RoomTitle"]);
        roomTitleTv.SetSingleLine(true);
        roomTitleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomTitleTv.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
        roomHeader.AddView(roomTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        roomLockBtn = ui.Shell.Helpers.HRow();
        roomLockBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(7));
        OneUiTheme.AttachRecoil(roomLockBtn, 0.94f);
        roomLockIcon = new OneUiIconView(ui.Activity, OneUiIconType.Unlock, ui.ColText);
        roomLockText = ui.Shell.Helpers.Label("", 11.5f, ui.ColText);
        roomLockText.SetIncludeFontPadding(false);
        roomLockText.SetSingleLine(true);
        roomLockText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomLockText.SetTypeface(null, TypefaceStyle.Bold);
        roomLockBtn.AddView(roomLockIcon, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(14)) { RightMargin = ui.Shell.Helpers.Dp(5) });
        roomLockBtn.AddView(roomLockText);
        roomLockBtn.Click += (_, _) => {
            ui.Store.RoomPositionLocked = !ui.Store.RoomPositionLocked;
            if (RoomView != null) {
                RoomView.IsPositionLocked = ui.Store.RoomPositionLocked;
                RoomView.Invalidate();
            }
            UpdateRoomLockButtonUi();
        };
        roomHeader.AddView(roomLockBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        roomCard.AddView(roomHeader);

        TextView hintTv = ui.Shell.Helpers.Label(ui.S["RoomTouchHint"], 11.5f, OneUiTheme.TextMuted);
        hintTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        roomCard.AddView(hintTv);

        SpatialXRayBandMode initialBandMode = (SpatialXRayBandMode)Math.Clamp(ui.Store.RoomXRayBandMode, 0, 3);
        if (ui.PlayerEngine?.SceneHub != null) {
            ui.PlayerEngine.SceneHub.ActiveXRayBandMode = initialBandMode;
        }
        RoomView = new RoomSimulatorView(ui.Activity) {
            IsPositionLocked = ui.Store.RoomPositionLocked,
            InvertOrbitDrag = ui.Store.RoomInvertOrbitDrag,
            IsXRayEnabled = ui.Store.RoomXRayOverlayEnabled,
            XRayBandMode = initialBandMode
        };
        UpdateRoomLockButtonUi();
        RoomView.ListenerPositionChanged += pos => {
            ui.PlayerEngine.ListenerPosition = pos;
            SyncRoomSlidersFromEngine();
            UpdateRoomTelemetryText();
        };
        RoomView.ListenerRotationChanged += rot => {
            ui.PlayerEngine.ListenerRotation = new Vector3(rot.X, rot.Y, 0);
            SyncRoomSlidersFromEngine();
            UpdateRoomTelemetryText();
        };
        RoomView.SourceSoloToggled += toggled => {
            if (ui.PlayerEngine != null && ui.PlayerEngine.DynamicCeilingOnly) {
                ui.PlayerEngine.DynamicCeilingOnly = false;
                StageMixerCtrl.ClearCeilingTracking();
                IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
                for (int k = 0; k < items.Count; k++) {
                    items[k].IsDynamicallyFilteredOut = false;
                }
            }
            TrackSourceItem live = StageMixerCtrl.ResolveLiveSourceItem(toggled);
            if (live != null && toggled != null && !ReferenceEquals(live, toggled)) {
                live.IsSolo = toggled.IsSolo;
            }
            StageMixerCtrl.SyncMixerRowsVisualAndOrder(animate: true, forceImmediate: true);
            StageMixerCtrl.RefreshFilterButtonsUi();
            PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
            if (live != null && !ReferenceEquals(live, toggled)) {
                UpdateRoomCanvas();
            }
        };
        RoomView.SourcePositionDragged += (item, normPos) => {
            TrackSourceItem live = StageMixerCtrl.ResolveLiveSourceItem(item) ?? item;
            ui.PlayerEngine?.SetSourceCustomPosition(live, normPos);
            if (!ReferenceEquals(live, item)) {
                UpdateRoomCanvas();
            } else {
                StageMixerCtrl.UpdateMixerRowsLive();
            }
        };
        RoomView.SourcePositionResetRequested += item => {
            TrackSourceItem live = StageMixerCtrl.ResolveLiveSourceItem(item) ?? item;
            ui.PlayerEngine?.ClearSourceCustomPosition(live);
            UpdateRoomCanvas();
        };
        RoomView.XRayToggled += enabled => {
            ui.Store.RoomXRayOverlayEnabled = enabled;
            if (XRayCtrl.XrayOverlaySwitch != null && XRayCtrl.XrayOverlaySwitch.Checked != enabled) {
                XRayCtrl.XrayOverlaySwitch.Checked = enabled;
            }
            if (enabled) {
                XRayCtrl.EnsureXRayInspectorExpanded();
            }
            UpdateRoomCanvas();
        };
        RoomView.XRayBandModeChanged += band => {
            ui.Store.RoomXRayBandMode = (int)band;
            ui.PlayerEngine.SceneHub.ActiveXRayBandMode = band;
            XRayCtrl.RefreshXRayBandButtonsUi();
        };
        roomCard.AddView(RoomView);

        // Seat Presets Pill Row
        HorizontalScrollView presetScroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout presetRow = ui.Shell.Helpers.HRow();
        presetRow.SetPadding(0, ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(6));
        (string label, Func<Vector3, Vector3> posFn)[] presets = [
            (ui.S["PresetCenter"], e => Vector3.Zero),
            (ui.S["PresetFront"], e => new Vector3(0, 0, e.Z * 0.65f)),
            (ui.S["PresetBack"], e => new Vector3(0, 0, -e.Z * 0.65f)),
            (ui.S["PresetLeft"], e => new Vector3(-e.X * 0.65f, 0, 0)),
            (ui.S["PresetRight"], e => new Vector3(e.X * 0.65f, 0, 0)),
            (ui.S["PresetCeiling"], e => new Vector3(0, e.Y * 0.65f, 0)),
        ];
        roomPresetBtns.Clear();
        foreach (var (label, posFn) in presets) {
            Button pb = ui.Shell.Helpers.PillButton(label, () => {
                if (ui.Store.RoomPositionLocked) {
                    Toast.MakeText(ui.Activity, ui.S["RoomPositionLockedToast"], ToastLength.Short).Show();
                    return;
                }
                ui.PlayerEngine.ListenerPosition = posFn(ui.PlayerEngine.EnvironmentSize);
                if (label == ui.S["PresetCenter"]) {
                    ui.PlayerEngine.ListenerRotation = Vector3.Zero;
                }
                SyncRoomSlidersFromEngine();
                UpdateRoomCanvas();
            });
            pb.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(6));
            pb.SetMinimumHeight(ui.Shell.Helpers.Dp(36));
            roomPresetBtns.Add(pb);
            presetRow.AddView(pb, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
        }
        presetScroll.AddView(presetRow);
        roomCard.AddView(presetScroll);

        roomTelemetryText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.PeachText);
        roomTelemetryText.SetSingleLine(true);
        roomTelemetryText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomTelemetryText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        roomCard.AddView(roomTelemetryText);

        // Collapsible Fine-Tune Capsule Sliders + Quick Reset
        LinearLayout roomCtrlRow = ui.Shell.Helpers.HRow();
        fineTuneToggleBtn = ui.Shell.Helpers.PillButton(isFineTuneExpanded ? ui.S["FineTuneHideBtn"] : ui.S["FineTuneBtn"], () => {
            isFineTuneExpanded = !isFineTuneExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(fineTuneContainer, isFineTuneExpanded);
            fineTuneToggleBtn.Text = isFineTuneExpanded ? ui.S["FineTuneHideBtn"] : ui.S["FineTuneBtn"];
        });
        Button resetRoomBtn = ui.Shell.Helpers.PillButton(ui.S["RoomResetAll"], () => {
            if (ui.Store.RoomPositionLocked) {
                Toast.MakeText(ui.Activity, ui.S["RoomPositionLockedToast"], ToastLength.Short).Show();
                return;
            }
            ui.PlayerEngine.ListenerPosition = Vector3.Zero;
            ui.PlayerEngine.ListenerRotation = Vector3.Zero;
            ui.PlayerEngine.ResetAllCustomPositions();
            if (!ui.ShellState.useLiveEngineSources) {
                IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
                for (int i = 0; i < items.Count; i++) {
                    items[i].ResetPosition();
                }
            }
            ui.HeadTrackingManager?.Recenter();
            SyncRoomSlidersFromEngine();
            UpdateRoomCanvas();
        });
        roomResetAllBtn = resetRoomBtn;
        fineTuneToggleBtn.SetSingleLine(false);
        fineTuneToggleBtn.SetMaxLines(2);
        fineTuneToggleBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
        resetRoomBtn.SetSingleLine(false);
        resetRoomBtn.SetMaxLines(2);
        resetRoomBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
        roomCtrlRow.AddView(fineTuneToggleBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.25f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        roomCtrlRow.AddView(resetRoomBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        roomCard.AddView(roomCtrlRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        SpatialChoreoMode initialChoreoMode = (SpatialChoreoMode)Math.Clamp(ui.Store.SpatialChoreoModeIndex, 0, 4);
        if (ui.PlayerEngine?.SceneHub != null) {
            ui.PlayerEngine.SceneHub.ActiveChoreoMode = initialChoreoMode;
        }
        Cavern.Neural.NeuralStemSpatializer.ActiveChoreoMode = initialChoreoMode;

        SpatialChoreoSelector = new OneUiInlineSelector(ui.Activity, ui.S["SpatialChoreoLabel"]);
        SpatialChoreoSelector.SetItems(new[] {
            ui.S["SpatialChoreoOff"],
            ui.S["SpatialChoreoSubtle"],
            ui.S["SpatialChoreoMusical"],
            ui.S["SpatialChoreoCinematic"],
            ui.S["SpatialChoreoOrbit"]
        }, (int)initialChoreoMode);
        SpatialChoreoSelector.SelectionChanged += idx => {
            OnSpatialChoreoModeSelected((SpatialChoreoMode)Math.Clamp(idx, 0, 4));
        };
        LinearLayout choreoContainer = ui.Shell.Helpers.WrapControlWithHelp(
            SpatialChoreoSelector,
            ui.S["SpatialChoreoLabel"].TrimEnd(':'),
            ui.S["TipSpatialChoreo"],
            bottomMarginDp: 2);
        choreoContainer.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        SpatialV42Ctrl.SpatialChoreoContainer = choreoContainer;
        roomCard.AddView(choreoContainer);

        SpatialChoreoTierBadgeText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        SpatialChoreoTierBadgeText.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(2));
        roomCard.AddView(SpatialChoreoTierBadgeText);
        RefreshSpatialChoreoClarifierUi();

        fineTuneContainer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = isFineTuneExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        fineTuneContainer.SetPadding(0, ui.Shell.Helpers.Dp(10), 0, 0);

        TextView resetHint = ui.Shell.Helpers.Label(ui.S["SliderResetHint"], 11f, ui.ColMuted);
        resetHint.SetPadding(ui.Shell.Helpers.Dp(4), 0, 0, ui.Shell.Helpers.Dp(8));
        fineTuneContainer.AddView(resetHint);

        (seekBarPosX, _) = PlayerTabCtrl.AddSliderRow(fineTuneContainer, ui.S["PosX"], -100, 100, 0, v => {
            if (ui.Store.RoomPositionLocked) {
                SyncRoomSlidersFromEngine();
                return;
            }
            float nx = v / 100f;
            ui.PlayerEngine.ListenerPosition = new Vector3(nx * ui.PlayerEngine.EnvironmentSize.X, ui.PlayerEngine.ListenerPosition.Y, ui.PlayerEngine.ListenerPosition.Z);
            UpdateRoomCanvas();
        }, "%", useBlue: true, defaultValue: 0);
        (seekBarPosZ, _) = PlayerTabCtrl.AddSliderRow(fineTuneContainer, ui.S["PosZ"], -100, 100, 0, v => {
            if (ui.Store.RoomPositionLocked) {
                SyncRoomSlidersFromEngine();
                return;
            }
            float nz = v / 100f;
            ui.PlayerEngine.ListenerPosition = new Vector3(ui.PlayerEngine.ListenerPosition.X, ui.PlayerEngine.ListenerPosition.Y, nz * ui.PlayerEngine.EnvironmentSize.Z);
            UpdateRoomCanvas();
        }, "%", useBlue: true, defaultValue: 0);
        (seekBarPosY, _) = PlayerTabCtrl.AddSliderRow(fineTuneContainer, ui.S["PosY"], -100, 100, 0, v => {
            if (ui.Store.RoomPositionLocked) {
                SyncRoomSlidersFromEngine();
                return;
            }
            float ny = v / 100f;
            ui.PlayerEngine.ListenerPosition = new Vector3(ui.PlayerEngine.ListenerPosition.X, ny * ui.PlayerEngine.EnvironmentSize.Y, ui.PlayerEngine.ListenerPosition.Z);
            UpdateRoomCanvas();
        }, "%", useBlue: true, defaultValue: 0);
        (seekBarYaw, _) = PlayerTabCtrl.AddSliderRow(fineTuneContainer, ui.S["RotYaw"], -180, 180, 0, v => {
            if (ui.Store.RoomPositionLocked) {
                SyncRoomSlidersFromEngine();
                return;
            }
            ui.PlayerEngine.ListenerRotation = new Vector3(ui.PlayerEngine.ListenerRotation.X, v, 0);
            UpdateRoomCanvas();
        }, "°", defaultValue: 0);
        (seekBarPitch, _) = PlayerTabCtrl.AddSliderRow(fineTuneContainer, ui.S["RotPitch"], -90, 90, 0, v => {
            if (ui.Store.RoomPositionLocked) {
                SyncRoomSlidersFromEngine();
                return;
            }
            ui.PlayerEngine.ListenerRotation = new Vector3(v, ui.PlayerEngine.ListenerRotation.Y, 0);
            UpdateRoomCanvas();
        }, "°", defaultValue: 0);
        UpdateRoomLockButtonUi();
        roomCard.AddView(fineTuneContainer);
        return roomCard;
    }

    public void UpdateRoomLockButtonUi() {
        if (roomLockBtn == null) {
            return;
        }
        bool locked = ui.Store.RoomPositionLocked;
        Color lockInk = locked ? OneUiTheme.OnPrimary : ui.ColText;
        roomLockIcon.IconType = locked ? OneUiIconType.Lock : OneUiIconType.Unlock;
        roomLockIcon.IconColor = lockInk;
        roomLockText.Text = locked ? ui.S["UnlockRoom"] : ui.S["LockRoom"];
        roomLockText.SetTextColor(lockInk);
        roomLockBtn.Background = locked
            ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.Primary, OneUiTheme.PillCornerDp)
            : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);

        float ctrlAlpha = locked ? 0.45f : 1f;
        for (int i = 0; i < roomPresetBtns.Count; i++) {
            Button pb = roomPresetBtns[i];
            if (pb != null) {
                pb.Enabled = !locked;
                pb.Alpha = ctrlAlpha;
            }
        }
        if (roomResetAllBtn != null) {
            roomResetAllBtn.Enabled = !locked;
            roomResetAllBtn.Alpha = ctrlAlpha;
        }
        OneUiSeekBar[] posBars = [seekBarPosX, seekBarPosZ, seekBarPosY, seekBarYaw, seekBarPitch];
        for (int i = 0; i < posBars.Length; i++) {
            OneUiSeekBar sb = posBars[i];
            if (sb != null) {
                sb.Enabled = !locked;
                sb.Alpha = ctrlAlpha;
            }
        }
    }

    public void SyncRoomSlidersFromEngine() {
        Vector3 env = ui.PlayerEngine.EnvironmentSize;
        Vector3 pos = ui.PlayerEngine.ListenerPosition;
        Vector3 rot = ui.PlayerEngine.ListenerRotation;
        if (seekBarPosX != null) seekBarPosX.Progress = Math.Clamp((int)Math.Round(pos.X / env.X * 100f) + 100, 0, 200);
        if (seekBarPosZ != null) seekBarPosZ.Progress = Math.Clamp((int)Math.Round(pos.Z / env.Z * 100f) + 100, 0, 200);
        if (seekBarPosY != null) seekBarPosY.Progress = Math.Clamp((int)Math.Round(pos.Y / env.Y * 100f) + 100, 0, 200);
        if (seekBarYaw != null) seekBarYaw.Progress = Math.Clamp((int)Math.Round(rot.Y) + 180, 0, 360);
        if (seekBarPitch != null) seekBarPitch.Progress = Math.Clamp((int)Math.Round(rot.X) + 90, 0, 180);
    }

    public void UpdateRoomTelemetryText() {
        if (roomTelemetryText != null && ui.PlayerEngine != null) {
            Vector3 p = ui.PlayerEngine.ListenerPosition;
            Vector3 r = ui.PlayerEngine.ListenerRotation;
            string htSuffix = ui.PlayerEngine.SceneHub.IsHeadTrackingLive
                ? string.Format(ui.S["RoomTelemetryHeadTrackerFmt"], ui.PlayerEngine.SceneHub.ActiveHeadTrackerName)
                : string.Empty;
            roomTelemetryText.Text = string.Format(ui.S["RoomTelemetryCoordsFmt"], p.X, p.Y, p.Z, r.Y, r.X, htSuffix);
        }
    }

    public void UpdateRoomCanvas() {
        if (RoomView == null || ui.PlayerEngine == null) {
            return;
        }
        RoomView.UpdateState(ui.TrackSourceItems, ui.PlayerEngine.EnvironmentSize, ui.PlayerEngine.ListenerPosition, ui.PlayerEngine.ListenerRotation, ui.PlayerEngine.IsPlaying);
        SpatialV42Ctrl.SyncEarCandyToRoomCanvas();
        RoomView.UpdateXRayState(ui.PlayerEngine.SceneHub.XRayPowermap, ui.PlayerEngine.SceneHub.Telemetry);
        UpdateRoomTelemetryText();
        StageMixerCtrl.UpdateMixerRowsLive();
    }

    public void RefreshNeuralPrepUi() {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        bool hasSpatialStems = ui.PlayerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems == true;
        bool hasKaraokeRef = ui.PlayerEngine?.NeuralStage?.HasIsolatedNeuralVocalReference == true;
        bool live3D = ui.PlayerEngine?.IsLiveNeuralStemPlaybackActive == true;
        int stemCount = ui.PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack?.Stems?.Count ?? 0;

        if (ui.Music.Sections.MusicLyricsAiPrepBtn != null) {
            if (ui.ShellState.isNeuralPrepRunning && ui.ShellState.activeNeuralPrepGoal == NeuralPipelineGoal.SpatialKaraoke) {
                ui.Music.Sections.MusicLyricsAiPrepBtn.Text = string.Format(ui.S["NeuralPrepBusyFmt"], ui.ShellState.neuralPrepProgress);
                ui.Music.Sections.MusicLyricsAiPrepBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 82), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 185), 1f);
            } else if (hasKaraokeRef) {
                ui.Music.Sections.MusicLyricsAiPrepBtn.Text = ui.S["NeuralPrepReadyBadge"];
                ui.Music.Sections.MusicLyricsAiPrepBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 72), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 175), 1f);
            } else {
                ui.Music.Sections.MusicLyricsAiPrepBtn.Text = ui.S["NeuralPrepBtn"];
                ui.Music.Sections.MusicLyricsAiPrepBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, Color.Argb(36, 255, 255, 255), 99f, Color.Argb(54, 255, 255, 255), 0.9f);
            }
        }
        if (ui.Music.Sections.MusicLyricsAiStatusText != null) {
            if (ui.ShellState.isNeuralPrepRunning && !string.IsNullOrEmpty(ui.ShellState.neuralPrepStatusText)) {
                ui.Music.Sections.MusicLyricsAiStatusText.Text = $"{string.Format(ui.S["NeuralPrepBusyFmt"], ui.ShellState.neuralPrepProgress)} · {ui.ShellState.neuralPrepStatusText}";
                ui.Music.Sections.MusicLyricsAiStatusText.SetTextColor(OneUiTheme.FunctionalOrange);
                ui.Music.Sections.MusicLyricsAiStatusText.Visibility = ViewStates.Visible;
            } else if (ui.Store != null && ui.Store.LiveMicEnabled && ui.PlayerEngine?.VocalMixMatchStage != null) {
                Cavern.VocalChain.VocalMixDnaProfile dna = ui.PlayerEngine.VocalMixMatchStage.ActiveDna;
                string vpTag = ui.PlayerEngine.VocalMixMatchStage.HasMicVoiceprint
                    ? ui.S["VocalSingDockVpOn"]
                    : ui.S["VocalSingDockVpOff"];
                if (dna.IsExtractedFromSong) {
                    string drrTag = dna.HasMeasuredDereverb && float.IsFinite(dna.MeasuredDrrDb)
                        ? string.Format(ui.S["VocalDnaDrrTagFmt"], dna.MeasuredDrrDb)
                        : string.Empty;
                    ui.Music.Sections.MusicLyricsAiStatusText.Text = string.Format(
                        ui.S["VocalSingDockDnaReadyFmt"],
                        dna.ReverbRt60Sec,
                        drrTag,
                        vpTag);
                    ui.Music.Sections.MusicLyricsAiStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
                } else {
                    ui.Music.Sections.MusicLyricsAiStatusText.Text = string.Format(ui.S["VocalSingDockNeutralFmt"], vpTag);
                    ui.Music.Sections.MusicLyricsAiStatusText.SetTextColor(OneUiTheme.TextSub);
                }
                ui.Music.Sections.MusicLyricsAiStatusText.Visibility = ViewStates.Visible;
            } else {
                ui.Music.Sections.MusicLyricsAiStatusText.Visibility = ViewStates.Gone;
            }
        }

        if (RoomNeuralPrepBtn != null) {
            if (ui.ShellState.isNeuralPrepRunning && ui.ShellState.activeNeuralPrepGoal == NeuralPipelineGoal.StemSeparation) {
                RoomNeuralPrepBtn.Text = ui.S["NeuralPrepCancelBtn"];
                RoomNeuralPrepBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.FunctionalOrange, OneUiTheme.PillCornerDp);
            } else if (hasSpatialStems) {
                RoomNeuralPrepBtn.Text = ui.S["NeuralPrepReadyBadge"];
                RoomNeuralPrepBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.FunctionalGreen, OneUiTheme.PillCornerDp);
            } else {
                RoomNeuralPrepBtn.Text = ui.S["NeuralPrep3DBtn"];
                RoomNeuralPrepBtn.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            }
        }
        if (RoomNeuralStatusText != null) {
            if (ui.ShellState.isNeuralPrepRunning) {
                RoomNeuralStatusText.Text = $"{string.Format(ui.S["NeuralPrepBusyFmt"], ui.ShellState.neuralPrepProgress)} · {ui.ShellState.neuralPrepStatusText}";
                RoomNeuralStatusText.SetTextColor(OneUiTheme.FunctionalOrange);
            } else if (live3D) {
                string modeLabel = ui.Store.NeuralSpatialUpmixModeIndex == 2 ? ui.S["NeuralUpmixHybrid714"] : ui.S["NeuralUpmixStems3D"];
                RoomNeuralStatusText.Text = string.Format(ui.S["NeuralLiveStemsActiveFmt"], stemCount, modeLabel);
                RoomNeuralStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else if (hasSpatialStems) {
                RoomNeuralStatusText.Text = $"{ui.S["NeuralPrepReadyBadge"]} ({stemCount})";
                RoomNeuralStatusText.SetTextColor(OneUiTheme.IconSliderMedia);
            } else if (ui.Media.Binding.GetActiveTrack() == null) {
                RoomNeuralStatusText.Text = ui.S["NeuralPrepNoTrackToast"];
                RoomNeuralStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                ui.Settings.HubNav.EnsureOnnxModelCacheWarmedHook();
                OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot catalogSnap =
                    OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(ui.Activity);
                NeuralExecutionPlan plan = ui.NeuralOrchestrator?.BuildPreviewPlan(
                    NeuralPipelineGoal.StemSeparation,
                    ui.Store.BuildNeuralAudioConfig(),
                    catalogSnap.InstalledModels,
                    catalogSnap.InstalledModelPaths);
                string summary = plan != null && plan.IsRunnable && !string.IsNullOrEmpty(plan.Summary)
                    ? plan.Summary.Replace("libonnxruntime.so", "ONNX Runtime")
                    : ui.S["RoomNeuralIdleHint"];
                RoomNeuralStatusText.Text = summary;
                RoomNeuralStatusText.SetTextColor(OneUiTheme.TextSub);
            }
        }
        if (!ui.IsCoordinatorUpdating) {
            PlayerTabCtrl.RefreshSignalChainBarUi();
            ui.Music.NowPlaying.RefreshBottomActionBarVisuals();
            RefreshSpatialChoreoClarifierUi();
        }
        SyncSpatialChoreoTrackIfNeeded();
    }

    public void RefreshSpatialChoreoClarifierUi() {
        SpatialV42Ctrl.RefreshSpatialChoreoClarifierV42();
    }

    public void OnSpatialChoreoModeSelected(SpatialChoreoMode mode) {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        ui.Store.SpatialChoreoModeIndex = (int)mode;
        if (ui.PlayerEngine?.SceneHub != null) {
            ui.PlayerEngine.SceneHub.ActiveChoreoMode = mode;
        }
        Cavern.Neural.NeuralStemSpatializer.ActiveChoreoMode = mode;
        RefreshSpatialChoreoClarifierUi();

        if (mode == SpatialChoreoMode.Off) {
            ChoreoBuildGeneration++;
            LastChoreoBuiltStemTrack = null;
            LastChoreoBuiltMode = SpatialChoreoMode.Off;
            LastChoreoBuiltLyricsSig = string.Empty;
            Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(null);
            ui.PlayerEngine?.SceneHub?.SetChoreoTrack(null);
            ui.PlayerEngine?.SyncChoreographyPositions();
            UpdateRoomCanvas();
            return;
        }

        SyncSpatialChoreoTrackIfNeeded(forceRebuild: true);
        UpdateRoomCanvas();
    }

    public void SyncSpatialChoreoTrackIfNeeded(bool forceRebuild = false) {
        SpatialV42Ctrl.SyncSpatialChoreoTrackIfNeededV42(forceRebuild);
    }
}
