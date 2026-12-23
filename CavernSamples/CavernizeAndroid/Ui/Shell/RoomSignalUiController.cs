using System.Globalization;

using Android.App;
using Android.Views;
using Android.Widget;

using Cavern.Virtualizer;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages 3D Stage / Player output spatialization toggles, classic &amp; neural upmix mode arbitration,
/// Speaker XTC quick-config modal &amp; bento sync, and signal-chain mini spatial chip UI.
/// </summary>
public sealed class RoomSignalUiController {
    readonly MainUiContext ui;

    internal LinearLayout RoomProfRowRef;
    LinearLayout roomSpeakerXtcRow;
    TextView roomSpeakerXtcPresetText;
    bool? lastSpeakerRouteBento;

    /// <summary>Initializes a new <see cref="RoomSignalUiController"/> bound to <paramref name="ui"/>.</summary>
    public RoomSignalUiController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    UiHelpersController Helpers => ui.Controllers.GetOrCreate(() => new UiHelpersController(ui));
    SpatialCoordinatorController SpatialCoordinator =>
        ui.Controllers.GetOrCreate(() => new SpatialCoordinatorController(ui));

    public void ToggleActiveOutputSpatialization() {
        MainActivity host = Host;
        if (ui.ShellState.store == null || SpatialCoordinator.IsCoordinatorUpdating) {
            return;
        }
        if (SpatialCoordinator.IsActiveOutputSpeakerRoute()) {
            ui.ShellState.store.TransauralXtcEnabled = !ui.ShellState.store.TransauralXtcEnabled;
            ui.Settings.Externalization.ApplyAndRefreshTransauralXtc();
            return;
        }
        SpatialCoordinator.SetHeadphoneVirtualizerState(!ui.ShellState.store.HeadphoneVirtualizer);
    }

    public void OpenActiveOutputSpatializationSheet() {
        if (SpatialCoordinator.IsActiveOutputSpeakerRoute()) {
            ShowSpeakerXtcQuickDialog();
        } else {
            ui.Settings.Binaural.ShowBinauralProfileSelectorDialog();
        }
    }

    public bool ShouldHideChannelUpmixSelectors() {
        MainActivity host = Host;
        if (ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()) {
            return true;
        }
        return (ui.ShellState.store != null && ui.ShellState.store.NeuralSpatialUpmixModeIndex != (int)NeuralSpatialUpmixMode.Off) ||
               (ui.ShellState.playerEngine?.IsLiveNeuralStemPlaybackActive == true);
    }

    public void SetClassicUpmixMode(int modeIdx) {
        MainActivity host = Host;
        if (ui.ShellState.store == null || SpatialCoordinator.IsCoordinatorUpdating) {
            return;
        }
        int clamped = Math.Clamp(modeIdx, 0, 2);
        ui.ShellState.store.MatrixUpmixing = clamped >= 1;
        ui.ShellState.store.CavernizeUpmix = clamped >= 2;
        if (ui.ShellState.upmixingSettings != null) {
            ui.ShellState.upmixingSettings.MatrixUpmixing = ui.ShellState.store.MatrixUpmixing;
            ui.ShellState.upmixingSettings.Cavernize = ui.ShellState.store.CavernizeUpmix;
        }
        _ = ui.ShellState.playerEngine?.ApplyUpmixingSettingsAsync(ui.ShellState.upmixingSettings);
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "state_diff",
                "UPMIX",
                $"classicUpmix={clamped} matrix={ui.ShellState.store.MatrixUpmixing} cavernize={ui.ShellState.store.CavernizeUpmix}");
        }
        SpatialCoordinator.NotifyUiDomainChanged(
            UiStateDomain.Upmix | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
            immediate: true);
    }

    public void SetAtmosAwareUpmix(bool enabled) {
        MainActivity host = Host;
        if (ui.ShellState.store == null || SpatialCoordinator.IsCoordinatorUpdating) {
            return;
        }
        ui.ShellState.store.AtmosAwareUpmix = enabled;
        if (ui.ShellState.upmixingSettings != null) {
            ui.ShellState.upmixingSettings.AtmosAware = enabled;
        }
        _ = ui.ShellState.playerEngine?.ApplyUpmixingSettingsAsync(ui.ShellState.upmixingSettings);
        SpatialCoordinator.NotifyUiDomainChanged(UiStateDomain.Upmix | UiStateDomain.Playback | UiStateDomain.Settings, immediate: true);
    }

    public void SetNeuralSpatialUpmixMode(int modeIdx, bool autoPrepareIfMissing = true) {
        MainActivity host = Host;
        if (ui.ShellState.store == null || SpatialCoordinator.IsCoordinatorUpdating) {
            return;
        }
        int clamped = Math.Clamp(modeIdx, 0, 2);
        ui.ShellState.store.NeuralSpatialUpmixModeIndex = clamped;
        _ = ui.ShellState.playerEngine?.ApplyNeuralConfigAsync(ui.ShellState.store.BuildNeuralAudioConfig());
        ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "state_diff",
                "NEURAL",
                $"neuralSpatialUpmix={clamped}");
        }
        SpatialCoordinator.NotifyUiDomainChanged(
            UiStateDomain.Upmix | UiStateDomain.Neural | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
            immediate: true);
        if (autoPrepareIfMissing &&
            clamped != 0 &&
            !(ui.ShellState.playerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems ?? false) &&
            ui.Media.Binding.GetActiveTrack() != null) {
            ui.Neural.Prep.PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.StemSeparation, silentIfNotReady: false);
        }
    }

    string GetTransauralPresetDisplayName(int presetIdx) => Math.Clamp(presetIdx, 0, 3) switch {
        1 => S["TransauralPresetPhonePort"],
        2 => S["TransauralPresetDesktop"],
        3 => S["TransauralPresetHiFi"],
        _ => S["TransauralPresetPhoneLand"]
    };

    void ShowSpeakerXtcQuickDialog() {
        MainActivity host = Host;
        UiHelpersController helpers = Helpers;
        AppSettingsStore store = ui.ShellState.store;
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        LinearLayout body = new(host) { Orientation = Orientation.Vertical };
        Dialog activeDlg = null;

        TextView statusTv = helpers.Label(S["ExtStatusSpeakerBypass"], 11.4f, OneUiTheme.PeachText);
        statusTv.SetPadding(0, 0, 0, helpers.Dp(8));
        body.AddView(statusTv);

        ui.Sound.PlayerTab.AddSwitchRow(body, S["TransauralEnableTitle"], store.TransauralXtcEnabled, v => {
            if (SpatialCoordinator.IsCoordinatorUpdating) return;
            store.TransauralXtcEnabled = v;
            ui.Settings.Externalization.ApplyAndRefreshTransauralXtc();
        }, helpBody: S["TipTransauralXtc"]);

        OneUiInlineSelector presetSel = new(host, S["TransauralPresetTitle"]);
        presetSel.SetItems(
            [
                S["TransauralPresetPhoneLand"],
                S["TransauralPresetPhonePort"],
                S["TransauralPresetDesktop"],
                S["TransauralPresetHiFi"]
            ],
            Math.Clamp(store.TransauralXtcPresetIndex, 0, 3));
        presetSel.SelectionChanged += pos => {
            if (SpatialCoordinator.IsCoordinatorUpdating) return;
            store.TransauralXtcPresetIndex = pos;
            ui.Settings.Externalization.ApplyAndRefreshTransauralXtc();
        };
        body.AddView(helpers.WrapControlWithHelp(presetSel, S["TransauralPresetTitle"].TrimEnd(':'), S["TipTransauralPreset"], bottomMarginDp: 6));

        ui.Sound.PlayerTab.AddSliderRow(
            body,
            S["TransauralStrengthTitle"],
            20,
            100,
            Math.Clamp((int)Math.Round(store.TransauralXtcStrength * 100f), 20, 100),
            v => {
                if (SpatialCoordinator.IsCoordinatorUpdating) return;
                store.TransauralXtcStrength = v * 0.01f;
                ui.Settings.Externalization.ApplyAndRefreshTransauralXtc();
            },
            "%",
            defaultValue: 85);

        ui.Sound.PlayerTab.AddSwitchRow(body, S["TransauralAutoBypassTitle"], store.TransauralXtcAutoBypassHeadphones, v => {
            if (SpatialCoordinator.IsCoordinatorUpdating) return;
            store.TransauralXtcAutoBypassHeadphones = v;
            ui.Settings.Externalization.ApplyAndRefreshTransauralXtc();
        }, helpBody: S["TipTransauralAutoBypass"]);

        activeDlg = OneUiModalDialog.Show(
            host,
            S["TransauralCardTitle"],
            customContent: body,
            icon: OneUiIconType.Speaker,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["CloseBtn"],
            negativeText: S["SettingsCatHeadphonesTitle"],
            onNegative: () => {
                activeDlg?.Dismiss();
                ui.Settings.HubNav.JumpToSettingsCategory(1);
            });
    }

    public LinearLayout BuildRoomSpeakerXtcQuickRow() {
        MainActivity host = Host;
        UiHelpersController helpers = Helpers;
        roomSpeakerXtcRow = helpers.HRow();
        roomSpeakerXtcRow.Background = OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceSubTile, 16f);
        roomSpeakerXtcRow.SetPadding(helpers.Dp(12), helpers.Dp(9), helpers.Dp(12), helpers.Dp(9));
        OneUiTheme.AttachRecoil(roomSpeakerXtcRow, 0.98f);
        roomSpeakerXtcRow.AddView(new OneUiIconView(host, OneUiIconType.Speaker, OneUiTheme.IconSpatial),
            new LinearLayout.LayoutParams(helpers.Dp(17), helpers.Dp(17)) { RightMargin = helpers.Dp(8) });
        roomSpeakerXtcPresetText = helpers.Label("", 12.5f, ui.ColText);
        roomSpeakerXtcPresetText.SetIncludeFontPadding(false);
        roomSpeakerXtcPresetText.Typeface = OneUiTheme.GetAppleFontMedium(host);
        roomSpeakerXtcPresetText.SetSingleLine(true);
        roomSpeakerXtcPresetText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomSpeakerXtcRow.AddView(roomSpeakerXtcPresetText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = helpers.Dp(6) });
        roomSpeakerXtcRow.AddView(new OneUiIconView(host, OneUiIconType.ChevronDown, OneUiTheme.TextSub), new LinearLayout.LayoutParams(helpers.Dp(15), helpers.Dp(15)));
        roomSpeakerXtcRow.Click += (_, _) => ShowSpeakerXtcQuickDialog();
        return roomSpeakerXtcRow;
    }

    public void SyncRoomBentoOutputUi(
        (LinearLayout view, Action refresh) tileHrtf,
        (LinearLayout view, Action refresh) tileDist,
        (LinearLayout view, Action refresh) tileSpeakerXtc) {
        MainActivity host = Host;
        AppSettingsStore store = ui.ShellState.store;
        if (store == null) {
            return;
        }
        bool isSpeaker = SpatialCoordinator.IsActiveOutputSpeakerRoute();
        bool showDist = !isSpeaker && BinauralProfileService.HasVariableDistance(store);
        bool changedLayout = (ui.Sound.PlayerTab.LastDistTileVisible.HasValue && ui.Sound.PlayerTab.LastDistTileVisible.Value != showDist) ||
                             (lastSpeakerRouteBento.HasValue && lastSpeakerRouteBento.Value != isSpeaker);
        if (changedLayout && ui.Sound.PlayerTab.BentoRow1 != null && ui.Sound.PlayerTab.BentoRow1.IsLaidOut) {
            try {
                Android.Transitions.TransitionSet ts = new();
                ts.SetOrdering(Android.Transitions.TransitionOrdering.Together);
                Android.Transitions.ChangeBounds cb = new();
                cb.SetDuration(280);
                Android.Transitions.Fade fd = new();
                fd.SetDuration(200);
                ts.AddTransition(cb);
                ts.AddTransition(fd);
                ts.SetInterpolator(CavernizeAndroid.Ui.Shell.NavigationShellController.CreateOneUiEase());
                Android.Transitions.TransitionManager.BeginDelayedTransition(ui.Sound.PlayerTab.BentoRow1, ts);
            } catch { }
        }
        ui.Sound.PlayerTab.LastDistTileVisible = showDist;
        lastSpeakerRouteBento = isSpeaker;

        tileHrtf.view.Visibility = isSpeaker ? ViewStates.Gone : ViewStates.Visible;
        tileDist.view.Visibility = showDist ? ViewStates.Visible : ViewStates.Gone;
        tileSpeakerXtc.view.Visibility = isSpeaker ? ViewStates.Visible : ViewStates.Gone;

        if (tileHrtf.view.LayoutParameters is LinearLayout.LayoutParams hlp) {
            int targetRight = showDist ? Helpers.Dp(8) : 0;
            if (hlp.RightMargin != targetRight) {
                hlp.RightMargin = targetRight;
                tileHrtf.view.LayoutParameters = hlp;
            }
        }
        if (isSpeaker) {
            tileSpeakerXtc.refresh();
        } else {
            tileHrtf.refresh();
            if (showDist) {
                tileDist.refresh();
            }
        }
        if (RoomProfRowRef != null) {
            RoomProfRowRef.Visibility = isSpeaker ? ViewStates.Gone : ViewStates.Visible;
        }
        if (roomSpeakerXtcRow != null) {
            roomSpeakerXtcRow.Visibility = (isSpeaker && store.TransauralXtcEnabled) ? ViewStates.Visible : ViewStates.Gone;
            if (roomSpeakerXtcPresetText != null) {
                int pct = Math.Clamp((int)Math.Round(store.TransauralXtcStrength * 100f), 20, 100);
                roomSpeakerXtcPresetText.Text = $"{S["RoomXtcPresetRowLabel"]}: {GetTransauralPresetDisplayName(store.TransauralXtcPresetIndex)} · {pct}%";
            }
        }
    }

    public string GetRoomSignalChainSpatialLabel(out bool isStageActive) {
        MainActivity host = Host;
        if (SpatialCoordinator.IsActiveOutputSpeakerRoute()) {
            isStageActive = ui.ShellState.store?.TransauralXtcEnabled == true;
            if (!isStageActive) {
                return S["SignalChainSpeakerDirect"];
            }
            float halfAngle = ui.ShellState.playerEngine?.TransauralXtcDiagnostics.HalfAngleDegrees ?? 0f;
            if (halfAngle <= 0f) {
                var preset = (TransauralSpeakerPreset)Math.Clamp(ui.ShellState.store?.TransauralXtcPresetIndex ?? 0, 0, 4);
                halfAngle = TransauralXtcFilter.ComputeGeometry(preset).HalfAngleDegrees;
            }
            return string.Format(CultureInfo.InvariantCulture, S["SignalChainSpeakerXtcOnFmt"], halfAngle);
        }
        isStageActive = ui.ShellState.store?.HeadphoneVirtualizer == true;
        return isStageActive
            ? string.Format(S["SignalChainHrtfOnFmt"], BinauralProfileService.GetActiveDistanceShortText(ui.ShellState.store, S))
            : S["SignalChainHrtfDirect"];
    }

    public Button BuildRoomMiniSpatialChip() {
        UiHelpersController helpers = Helpers;
        Button chip = helpers.PillButton("", ToggleActiveOutputSpatialization);
        chip.TextSize = 10.2f;
        chip.SetSingleLine(true);
        chip.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        chip.SetMinWidth(0);
        chip.SetMinimumWidth(0);
        chip.SetMinimumHeight(helpers.Dp(30));
        chip.SetPadding(helpers.Dp(7), helpers.Dp(4), helpers.Dp(7), helpers.Dp(4));
        SyncRoomMiniSpatialChipUi(chip);
        return chip;
    }

    public void SyncRoomMiniSpatialChipUi(Button chip) {
        AppSettingsStore store = ui.ShellState.store;
        if (chip == null || store == null) {
            return;
        }
        bool isSpeaker = SpatialCoordinator.IsActiveOutputSpeakerRoute();
        bool active = isSpeaker ? store.TransauralXtcEnabled : store.HeadphoneVirtualizer;
        chip.Text = isSpeaker
            ? (active ? S["SpatialOutSpeakerXtcOnShort"] : S["SpatialOutSpeakerXtcOffShort"])
            : (active ? S["BentoHrtf"] : S["PlayerDirectShort"]);
        chip.Background = active
            ? OneUiTheme.CreateGlassCardDrawable(Host, OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 78), OneUiTheme.PillCornerDp, OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 185))
            : OneUiTheme.CreateGlassCardDrawable(Host, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
        chip.SetTypeface(null, active ? Android.Graphics.TypefaceStyle.Bold : Android.Graphics.TypefaceStyle.Normal);
    }
}
