using System.Globalization;

using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Builds Headphone Calibration, QuickEQ Room Filters, Low-Latency USB DAC,
/// and 3DoF/6DoF Head Tracking settings cards and modals.
/// </summary>
public sealed class SettingsHeadphonesController {
    readonly MainUiContext ui;

    LinearLayout headTrackingDetailsSection;

    /// <summary>Initializes a new <see cref="SettingsHeadphonesController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsHeadphonesController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    AndroidRenderingSettings renderingSettings => ui.RenderingSettings;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AndroidAudioOutput audioOutput => ui.AudioOutput;
    AudioDeviceProfileManager audioDeviceProfileManager => ui.AudioDeviceProfileManager;
    HeadTrackingManager headTrackingManager => ui.HeadTrackingManager;
    AndroidStrings S => ui.S;

    SettingsHeadphonesBinauralController Binaural =>
        ui.Controllers.GetOrCreate(() => new SettingsHeadphonesBinauralController(ui));

    SettingsAutoEqBinauralController AutoEq =>
        ui.Controllers.GetOrCreate(() => new SettingsAutoEqBinauralController(ui));

    /// <summary>Builds the Headphone Calibration and Low-Latency/Head-Tracking cards.</summary>
    public void BuildSettingsHeadphonesCards() {
        LinearLayout rendCard = ui.Shell.Helpers.Card(S["CalibTitle"], OneUiIconType.Headphones, OneUiTheme.IconStemsCalib);

        ui.SettingsRefs.headphoneCalibBypassHintText = ui.Shell.Helpers.Label(S["HeadphoneCalibSpeakerBypassHint"], 11.4f, OneUiTheme.PeachText);
        ui.SettingsRefs.headphoneCalibBypassHintText.Visibility = ViewStates.Gone;
        ui.SettingsRefs.headphoneCalibBypassHintText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        rendCard.AddView(ui.SettingsRefs.headphoneCalibBypassHintText);

        ui.SettingsRefs.headphoneOnlyCalibGroup = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };

        LinearLayout profileRow = ui.Shell.Helpers.HRow();
        profileRow.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 18f);
        profileRow.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(11));
        OneUiTheme.AttachRecoil(profileRow, 0.98f);
        profileRow.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Headphones, OneUiTheme.IconSpatial, 32),
            new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(32), ui.Shell.Helpers.Dp(32)) { RightMargin = ui.Shell.Helpers.Dp(10) });

        LinearLayout profTextCol = new(ui.Activity) { Orientation = Orientation.Vertical };
        ui.SettingsRefs.settingsBinauralTitleText = ui.Shell.Helpers.Label("", 13.2f, ui.ColText);
        ui.SettingsRefs.settingsBinauralTitleText.SetIncludeFontPadding(false);
        ui.SettingsRefs.settingsBinauralTitleText.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        ui.SettingsRefs.settingsBinauralTitleText.SetSingleLine(true);
        ui.SettingsRefs.settingsBinauralTitleText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        ui.SettingsRefs.settingsBinauralSubText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        ui.SettingsRefs.settingsBinauralSubText.SetSingleLine(true);
        ui.SettingsRefs.settingsBinauralSubText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        profTextCol.AddView(ui.SettingsRefs.settingsBinauralTitleText);
        profTextCol.AddView(ui.SettingsRefs.settingsBinauralSubText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
        profileRow.AddView(profTextCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        profileRow.AddView(new OneUiIconView(ui.Activity, OneUiIconType.ChevronDown, OneUiTheme.TextSub), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
        profileRow.Click += (_, _) => Binaural.ShowBinauralProfileSelectorDialog();
        ui.SettingsRefs.headphoneOnlyCalibGroup.AddView(ui.Shell.Helpers.WrapControlWithHelp(profileRow, S["BinauralProfileTitle"], S["TipBinauralProfile"], bottomMarginDp: 8));

        LinearLayout hrirActionsRow = ui.Shell.Helpers.HRow();
        Button importHrirBtn = ui.Shell.Helpers.PillButton(S["BinauralProfileImportBtn"], Binaural.LaunchCustomHrirImporter);
        Button creditsHrirBtn = ui.Shell.Helpers.PillButton(S["BinauralProfileCreditsBtn"], Binaural.ShowBinauralLicenseCreditsDialog);
        hrirActionsRow.AddView(importHrirBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        hrirActionsRow.AddView(creditsHrirBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        ui.SettingsRefs.headphoneOnlyCalibGroup.AddView(hrirActionsRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(10) });

        ui.Shell.Helpers.AddDivider(ui.SettingsRefs.headphoneOnlyCalibGroup);

        AutoEq.BuildAutoEqSection(ui.SettingsRefs.headphoneOnlyCalibGroup);

        ui.Shell.Helpers.AddDivider(ui.SettingsRefs.headphoneOnlyCalibGroup);
        rendCard.AddView(ui.SettingsRefs.headphoneOnlyCalibGroup);

        ui.SettingsRefs.settingsAudioDeviceText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextMuted);
        ui.SettingsRefs.settingsAudioDeviceText.SetSingleLine(true);
        ui.SettingsRefs.settingsAudioDeviceText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        rendCard.AddView(ui.SettingsRefs.settingsAudioDeviceText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.SettingsRefs.filtersBtn = ui.Shell.Helpers.PillButton(S["LoadFilters"], () => {
            if (renderingSettings.RoomCorrection != null) {
                renderingSettings.RoomCorrection = null;
                store.RoomCorrectionPath = "";
                ui.Settings.Audio.RefreshSettingsTabButtons();
            } else {
                ui.Shell.Explorer.OpenFileWithExplorerForExtensions(
                    S["LoadFilters"],
                    [".txt", ".cfg"],
                    TryLoadRoomFilters,
                    CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadFilters);
            }
        });
        rendCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.filtersBtn, S["LoadFilters"], S["TipQuickEQ"], bottomMarginDp: 8));

        ui.SettingsRefs.speakerVirtSwitch = ui.Sound.PlayerTab.AddSwitchRow(rendCard, S["SpeakerVirt"], store.SpeakerVirtualizer, v => store.SpeakerVirtualizer = v, helpBody: S["TipSpeakerVirt"]);
        ui.Settings.HubNav.RegisterSettingsCard(rendCard, categoryIndex: 3, isProOnly: false, "headphones binaural hrir brir sofa autoeq quickeq speaker virtualizer calibration");

        // Low-Latency Audio, USB DAC & 3DoF/6DoF Head Tracking
        LinearLayout slot4Card = ui.Shell.Helpers.Card(S["Slot4CardTitle"], OneUiIconType.Bolt, OneUiTheme.IconSpatial);
        ui.SettingsRefs.lowLatencyAudioSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot4Card, S["LowLatencyAudioTitle"], store.LowLatencyAudio, v => {
            store.LowLatencyAudio = v;
            if (audioOutput != null) {
                audioOutput.LowLatencyMode = v;
            }
            RefreshHeadTrackingUi();
        }, helpBody: S["TipLowLatencyAudio"]);
        ui.Shell.Helpers.AddDivider(slot4Card);
        ui.SettingsRefs.usbDacNativeSrSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot4Card, S["UsbDacNativeSrTitle"], store.UsbDacNativeSampleRate, v => {
            store.UsbDacNativeSampleRate = v;
            if (playerEngine != null) {
                playerEngine.UsbDacNativeSampleRateEnabled = v;
            }
            if (audioOutput != null) {
                audioOutput.UsbDacNativeSampleRate = v;
                audioOutput.UpdateOutputRoute(audioDeviceProfileManager?.CurrentDevice);
            }
            RefreshHeadTrackingUi();
        }, helpBody: S["TipUsbDacNativeSr"]);

        ui.SettingsRefs.audioOutputDiagText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextMuted);
        ui.SettingsRefs.audioOutputDiagText.SetSingleLine(true);
        ui.SettingsRefs.audioOutputDiagText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        slot4Card.AddView(ui.SettingsRefs.audioOutputDiagText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Shell.Helpers.AddDivider(slot4Card);
        ui.SettingsRefs.headTrackingEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot4Card, S["HeadTrackingEnableTitle"], store.HeadTrackingEnabled, v => {
            store.HeadTrackingEnabled = v;
            HeadTrackerSourceKind src = (HeadTrackerSourceKind)Math.Clamp(store.HeadTrackerSourceIndex, 0, 3);
            if (v) {
                ui.Shell.Permissions.RequestBluetoothPermissionsIfNeeded(src);
            }
            headTrackingManager?.ApplySettings();
            audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
            RefreshHeadTrackingUi();
        }, helpBody: S["TipHeadTracking"]);

        headTrackingDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.HeadTrackingEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        ui.SettingsRefs.headTrackerSourceSelector = new OneUiInlineSelector(ui.Activity, S["HeadTrackerSourceTitle"]);
        string[] trackerLabels = [
            S["HeadTrackerManual"],
            S["HeadTrackerGalaxyBuds"],
            S["HeadTrackerAndroidImu"],
            S["HeadTrackerBleOsc"]
        ];
        ui.SettingsRefs.headTrackerSourceSelector.SetItems(trackerLabels, Math.Clamp(store.HeadTrackerSourceIndex, 0, trackerLabels.Length - 1));
        ui.SettingsRefs.headTrackerSourceSelector.SelectionChanged += pos => {
            store.HeadTrackerSourceIndex = pos;
            HeadTrackerSourceKind src = (HeadTrackerSourceKind)Math.Clamp(pos, 0, 3);
            if (store.HeadTrackingEnabled) {
                ui.Shell.Permissions.RequestBluetoothPermissionsIfNeeded(src);
            }
            headTrackingManager?.ApplySettings();
            RefreshHeadTrackingUi();
        };
        LinearLayout htSrcWrap = ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.headTrackerSourceSelector, S["HeadTrackerSourceTitle"].TrimEnd(':'), S["TipHeadTrackerSource"], bottomMarginDp: 8);
        htSrcWrap.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, 0);
        headTrackingDetailsSection.AddView(htSrcWrap);

        ui.SettingsRefs.headTrackingAutoRecenterSwitch = ui.Sound.PlayerTab.AddSwitchRow(headTrackingDetailsSection, S["HeadTrackingAutoRecenterTitle"], store.HeadTrackingAutoRecenter, v => {
            store.HeadTrackingAutoRecenter = v;
            headTrackingManager?.ApplySettings();
        });
        ui.Shell.Helpers.AddDivider(headTrackingDetailsSection);
        ui.SettingsRefs.headTrackingLockRollSwitch = ui.Sound.PlayerTab.AddSwitchRow(headTrackingDetailsSection, S["HeadTrackingLockRollTitle"], store.HeadTrackingLockRoll, v => {
            store.HeadTrackingLockRoll = v;
            headTrackingManager?.ApplySettings();
        });
        ui.Shell.Helpers.AddDivider(headTrackingDetailsSection);
        (ui.SettingsRefs.headTrackingPredictBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            headTrackingDetailsSection,
            S["HeadTrackingPredictMs"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.HeadTrackingPredictionMs), 0, 100),
            v => {
                store.HeadTrackingPredictionMs = v;
                headTrackingManager?.ApplySettings();
            },
            " ms",
            defaultValue: 25,
            helpBody: S["TipHeadTrackingPredict"]);

        ui.SettingsRefs.headTrackingStatusText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        ui.SettingsRefs.headTrackingStatusText.SetSingleLine(true);
        ui.SettingsRefs.headTrackingStatusText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        headTrackingDetailsSection.AddView(ui.SettingsRefs.headTrackingStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        LinearLayout htActionsRow = ui.Shell.Helpers.HRow();
        Button recenterNowBtn = ui.Shell.Helpers.PillButton(S["HeadTrackingRecenterBtn"], () => {
            headTrackingManager?.Recenter();
            ui.Shell.Explorer.ShowToast(S["HeadTrackingRecenteredToast"]);
        }, active: true);
        ui.SettingsRefs.headTrackingOscPortBtn = ui.Shell.Helpers.PillButton(string.Format(S["HeadTrackingOscPortBtn"], store.HeadTrackingOscPort), ShowOscPortModal);
        htActionsRow.AddView(recenterNowBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        htActionsRow.AddView(ui.SettingsRefs.headTrackingOscPortBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        headTrackingDetailsSection.AddView(htActionsRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        slot4Card.AddView(headTrackingDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(slot4Card, categoryIndex: 3, isProOnly: false, "low latency usb dac head tracking imu galaxy buds ble osc gyro");
    }

    /// <summary>Handles audio route transitions and notifies affected spatial/UI domains.</summary>
    public void OnAudioDeviceRouteChanged(AudioDeviceRouteInfo device, AudioDeviceProfileBinding binding, bool autoMatched) {
        Host.RunOnUiThread(() => {
            if (ui.ShellState.uiDestroyed) {
                return;
            }
            headTrackingManager?.OnAudioDeviceChanged(device);
            ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
            ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                UiStateDomain.SpatialOutput | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
                immediate: true);
            if (autoMatched && binding != null && !string.IsNullOrEmpty(binding.AutoEqProfileName)) {
                ui.Shell.Explorer.ShowToast(string.Format(S["AutoEqAutoMatchedToast"], device.DisplayName, binding.AutoEqProfileName));
            }
        });
    }

    /// <summary>Synchronizes Low-Latency, USB DAC, and Head Tracking UI controls.</summary>
    public void RefreshHeadTrackingUi() {
        if (headTrackingDetailsSection != null && store != null) {
            headTrackingDetailsSection.Visibility = store.HeadTrackingEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        if (ui.SettingsRefs.lowLatencyAudioSwitch != null && ui.SettingsRefs.lowLatencyAudioSwitch.Checked != store.LowLatencyAudio) {
            ui.SettingsRefs.lowLatencyAudioSwitch.Checked = store.LowLatencyAudio;
        }
        if (ui.SettingsRefs.usbDacNativeSrSwitch != null && ui.SettingsRefs.usbDacNativeSrSwitch.Checked != store.UsbDacNativeSampleRate) {
            ui.SettingsRefs.usbDacNativeSrSwitch.Checked = store.UsbDacNativeSampleRate;
        }
        if (ui.SettingsRefs.headTrackingEnabledSwitch != null && ui.SettingsRefs.headTrackingEnabledSwitch.Checked != store.HeadTrackingEnabled) {
            ui.SettingsRefs.headTrackingEnabledSwitch.Checked = store.HeadTrackingEnabled;
        }
        if (ui.SettingsRefs.headTrackingAutoRecenterSwitch != null && ui.SettingsRefs.headTrackingAutoRecenterSwitch.Checked != store.HeadTrackingAutoRecenter) {
            ui.SettingsRefs.headTrackingAutoRecenterSwitch.Checked = store.HeadTrackingAutoRecenter;
        }
        if (ui.SettingsRefs.headTrackingLockRollSwitch != null && ui.SettingsRefs.headTrackingLockRollSwitch.Checked != store.HeadTrackingLockRoll) {
            ui.SettingsRefs.headTrackingLockRollSwitch.Checked = store.HeadTrackingLockRoll;
        }
        if (ui.SettingsRefs.headTrackerSourceSelector != null) {
            int idx = Math.Clamp(store.HeadTrackerSourceIndex, 0, 3);
            if (ui.SettingsRefs.headTrackerSourceSelector.SelectedIndex != idx) {
                ui.SettingsRefs.headTrackerSourceSelector.SetSelection(idx, notify: false);
            }
        }
        if (ui.SettingsRefs.headTrackingOscPortBtn != null) {
            string nextPortTxt = string.Format(S["HeadTrackingOscPortBtn"], store.HeadTrackingOscPort);
            if (!string.Equals(ui.SettingsRefs.headTrackingOscPortBtn.Text, nextPortTxt, StringComparison.Ordinal)) {
                ui.SettingsRefs.headTrackingOscPortBtn.Text = nextPortTxt;
            }
        }
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.headTrackingPredictBar, (int)Math.Round(store.HeadTrackingPredictionMs), 0, 100, " ms");
        if (ui.SettingsRefs.audioOutputDiagText != null) {
            AudioOutputDiagnostics diag = audioOutput?.Diagnostics ?? AudioOutputDiagnostics.Default;
            string fmt = diag.IsFloat32 ? "Float32" : "PCM16";
            string latTag = diag.IsLowLatency ? S["AudioOutputLowLatTag"] : S["AudioOutputBalancedTag"];
            string usbTag = diag.IsUsbDacPreferred ? S["AudioOutputUsbTag"] : string.Empty;
            string nextDiagTxt = string.Format(
                S["AudioOutputDiagFormat"],
                diag.SampleRate / 1000.0,
                fmt,
                latTag,
                diag.EstimatedLatencyMs,
                usbTag);
            if (!string.Equals(ui.SettingsRefs.audioOutputDiagText.Text, nextDiagTxt, StringComparison.Ordinal)) {
                ui.SettingsRefs.audioOutputDiagText.Text = nextDiagTxt;
            }
        }
        if (ui.SettingsRefs.headTrackingStatusText != null) {
            string summary = headTrackingManager?.StatusSummary ?? string.Empty;
            string nextHtTxt = (!store.HeadTrackingEnabled || string.IsNullOrWhiteSpace(summary))
                ? S["HeadTrackingStatusIdle"]
                : (headTrackingManager.IsLive ? string.Format(S["HeadTrackingStatusLive"], summary) : summary);
            if (!string.Equals(ui.SettingsRefs.headTrackingStatusText.Text, nextHtTxt, StringComparison.Ordinal)) {
                ui.SettingsRefs.headTrackingStatusText.Text = nextHtTxt;
            }
        }
    }

    /// <summary>Opens the OSC UDP port configuration modal for head tracking.</summary>
    public void ShowOscPortModal() {
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView hint = ui.Shell.Helpers.Label(S["HeadTrackingOscPortHint"], 12.2f, OneUiTheme.TextSub);
        hint.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        content.AddView(hint);

        EditText portBox = ui.Settings.Core.NumBox(store.HeadTrackingOscPort.ToString(CultureInfo.InvariantCulture));
        content.AddView(portBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        OneUiModalDialog.Show(
            ui.Activity,
            S["HeadTrackingOscPortModalTitle"],
            customContent: content,
            icon: OneUiIconType.Bolt,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["OkBtn"],
            onPositive: () => {
                if (int.TryParse(portBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)) {
                    store.HeadTrackingOscPort = Math.Clamp(port, 1024, 65535);
                    headTrackingManager?.ApplySettings();
                    RefreshHeadTrackingUi();
                }
            },
            negativeText: S["CancelBtn"]);
    }

    /// <summary>Loads QuickEQ room correction filters from <paramref name="path"/>.</summary>
    public void TryLoadRoomFilters(string path) {
        try {
            Host.LoadRoomCorrection(path);
            store.RoomCorrectionPath = path;
            ui.Settings.Audio.RefreshSettingsTabButtons();
            AppLogger.Info($"Loaded room filters: '{path}'");
        } catch (Exception ex) {
            AppLogger.Error("TryLoadRoomFilters", ex);
            renderingSettings.RoomCorrection = null;
            ui.Shell.Helpers.ShowError(ex.Message);
        }
    }
}
