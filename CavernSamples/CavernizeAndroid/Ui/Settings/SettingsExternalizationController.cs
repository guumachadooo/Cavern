using System.Globalization;

using Android.Views;
using Android.Widget;

using Cavern.Virtualizer;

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
/// Controls Physical Externalization (ISM room, near-field DVF, ISO 9613-1 air absorption)
/// and Physical Transaural XTC Spatializer cards in Settings.
/// </summary>
public sealed class SettingsExternalizationController {
    readonly MainUiContext ui;

    LinearLayout ismDetailsSection;
    LinearLayout airAbsDetailsSection;
    LinearLayout xtcDetailsSection;
    Switch transauralXtcSwitch, transauralHeadphoneBypassSwitch;
    OneUiInlineSelector transauralPresetSelector;
    OneUiSeekBar transauralStrengthBar;
    TextView transauralStatusText;

    /// <summary>Initializes a new <see cref="SettingsExternalizationController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsExternalizationController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AudioDeviceProfileManager audioDeviceProfileManager => ui.AudioDeviceProfileManager;
    AndroidStrings S => ui.S;

    /// <summary>Builds the Physical Externalization settings card (Slot 5A).</summary>
    public void BuildExternalizationCard() {
        // Physical Externalization (Allen & Berkley ISM Room, Duda & Martens Near-Field DVF & ISO 9613-1)
        LinearLayout slot5aCard = ui.Shell.Helpers.Card(S["Slot5ACardTitle"], OneUiIconType.Speaker, OneUiTheme.IconSpatial);
        ui.SettingsRefs.slot5aCardRef = slot5aCard;
        ui.SettingsRefs.externalizationStatusText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        ui.SettingsRefs.externalizationStatusText.SetSingleLine(false);
        ui.SettingsRefs.externalizationStatusText.SetMaxLines(2);
        slot5aCard.AddView(ui.SettingsRefs.externalizationStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.SettingsRefs.externalizationDetailsSection = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        ui.SettingsRefs.ismRoomEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(ui.SettingsRefs.externalizationDetailsSection, S["IsmRoomEnableTitle"], store.IsmRoomEnabled, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.IsmRoomEnabled = v;
            ApplyAndRefreshExternalization();
        }, helpBody: S["TipIsmRoom"]);

        ismDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.IsmRoomEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        ui.SettingsRefs.ismRoomPresetSelector = new OneUiInlineSelector(ui.Activity, S["IsmRoomPresetTitle"]);
        string[] ismPresetLabels = [
            S["IsmPresetMastering"],
            S["IsmPresetMixing"],
            S["IsmPresetLiving"],
            S["IsmPresetCinema"],
            S["IsmPresetCustom"]
        ];
        ui.SettingsRefs.ismRoomPresetSelector.SetItems(ismPresetLabels, Math.Clamp(store.IsmRoomPresetIndex, 0, ismPresetLabels.Length - 1));
        ui.SettingsRefs.ismRoomPresetSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.IsmRoomPresetIndex = pos;
            ApplyAndRefreshExternalization();
        };
        ismDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.ismRoomPresetSelector, S["IsmRoomPresetTitle"].TrimEnd(':'), S["TipIsmRoomPreset"], bottomMarginDp: 8));

        ui.SettingsRefs.ismWallMaterialSelector = new OneUiInlineSelector(ui.Activity, S["IsmWallMaterialTitle"]);
        string[] ismMaterialLabels = [
            S["IsmMatBroadband"],
            S["IsmMatTreated"],
            S["IsmMatPlaster"],
            S["IsmMatCinema"],
            S["IsmMatWood"]
        ];
        ui.SettingsRefs.ismWallMaterialSelector.SetItems(ismMaterialLabels, Math.Clamp(store.IsmWallMaterialIndex, 0, ismMaterialLabels.Length - 1));
        ui.SettingsRefs.ismWallMaterialSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.IsmWallMaterialIndex = pos;
            ApplyAndRefreshExternalization();
        };
        ismDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.ismWallMaterialSelector, S["IsmWallMaterialTitle"].TrimEnd(':'), S["TipIsmWallMaterial"], bottomMarginDp: 8));

        ui.SettingsRefs.ismOrderSelector = new OneUiInlineSelector(ui.Activity, S["IsmOrderTitle"]);
        string[] ismOrderLabels = [S["IsmOrder1"], S["IsmOrder2"]];
        ui.SettingsRefs.ismOrderSelector.SetItems(ismOrderLabels, store.IsmReflectionOrder <= 1 ? 0 : 1);
        ui.SettingsRefs.ismOrderSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.IsmReflectionOrder = pos == 0 ? 1 : 2;
            ApplyAndRefreshExternalization();
        };
        ismDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.ismOrderSelector, S["IsmOrderTitle"].TrimEnd(':'), S["TipIsmOrder"], bottomMarginDp: 6));

        (ui.SettingsRefs.ismLevelBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            ismDetailsSection,
            S["IsmLevelTitle"],
            0,
            150,
            Math.Clamp((int)Math.Round(store.IsmReflectionLevel * 100f), 0, 150),
            v => {
                if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
                store.IsmReflectionLevel = v * 0.01f;
                ApplyAndRefreshExternalization();
            },
            "%",
            defaultValue: 100);

        ui.SettingsRefs.externalizationDetailsSection.AddView(ismDetailsSection);
        ui.Shell.Helpers.AddDivider(ui.SettingsRefs.externalizationDetailsSection);
        ui.SettingsRefs.nearFieldEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(ui.SettingsRefs.externalizationDetailsSection, S["NearFieldEnableTitle"], store.NearFieldCompensationEnabled, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.NearFieldCompensationEnabled = v;
            ApplyAndRefreshExternalization();
        }, helpBody: S["TipNearField"]);

        ui.Shell.Helpers.AddDivider(ui.SettingsRefs.externalizationDetailsSection);
        ui.SettingsRefs.airAbsorptionEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(ui.SettingsRefs.externalizationDetailsSection, S["AirAbsEnableTitle"], store.AirAbsorptionEnabled, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.AirAbsorptionEnabled = v;
            ApplyAndRefreshExternalization();
        }, helpBody: S["TipAirAbsorption"]);

        airAbsDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.AirAbsorptionEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        (ui.SettingsRefs.airTempBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            airAbsDetailsSection,
            S["AirTempTitle"],
            0,
            40,
            Math.Clamp((int)Math.Round(store.AirTemperatureCelsius), 0, 40),
            v => {
                if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
                store.AirTemperatureCelsius = v;
                ApplyAndRefreshExternalization();
            },
            " °C",
            defaultValue: 20);

        (ui.SettingsRefs.airHumidityBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            airAbsDetailsSection,
            S["AirHumidityTitle"],
            15,
            90,
            Math.Clamp((int)Math.Round(store.AirRelativeHumidityPct), 15, 90),
            v => {
                if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
                store.AirRelativeHumidityPct = v;
                ApplyAndRefreshExternalization();
            },
            "%",
            defaultValue: 50);

        ui.SettingsRefs.externalizationDetailsSection.AddView(airAbsDetailsSection);
        slot5aCard.AddView(ui.SettingsRefs.externalizationDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(slot5aCard, categoryIndex: 1, isProOnly: true, "physical externalization ism room reflections near field dvf air absorption temperature humidity");
    }

    /// <summary>Builds the Physical Transaural XTC Spatializer settings card.</summary>
    public void BuildTransauralXtcCard() {
        // Wave F (W53.6 / B13): Physical Transaural XTC Spatializer (Phone & External Stereo Speakers, Bit-Exact Headphone Bypass)
        LinearLayout xtcCard = ui.Shell.Helpers.Card(S["TransauralCardTitle"], OneUiIconType.Speaker, OneUiTheme.IconSpatial);
        ui.SettingsRefs.xtcCardRef = xtcCard;
        transauralXtcSwitch = ui.Sound.PlayerTab.AddSwitchRow(xtcCard, S["TransauralEnableTitle"], store.TransauralXtcEnabled, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.TransauralXtcEnabled = v;
            ApplyAndRefreshTransauralXtc();
        }, helpBody: S["TipTransauralXtc"]);

        transauralStatusText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        transauralStatusText.SetSingleLine(false);
        transauralStatusText.SetMaxLines(2);
        xtcCard.AddView(transauralStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        xtcDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.TransauralXtcEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        transauralPresetSelector = new OneUiInlineSelector(ui.Activity, S["TransauralPresetTitle"]);
        string[] xtcPresetLabels = [
            S["TransauralPresetPhoneLand"],
            S["TransauralPresetPhonePort"],
            S["TransauralPresetDesktop"],
            S["TransauralPresetHiFi"]
        ];
        transauralPresetSelector.SetItems(xtcPresetLabels, Math.Clamp(store.TransauralXtcPresetIndex, 0, xtcPresetLabels.Length - 1));
        transauralPresetSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.TransauralXtcPresetIndex = pos;
            ApplyAndRefreshTransauralXtc();
        };
        xtcDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(transauralPresetSelector, S["TransauralPresetTitle"].TrimEnd(':'), S["TipTransauralPreset"], bottomMarginDp: 6));

        (transauralStrengthBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            xtcDetailsSection,
            S["TransauralStrengthTitle"],
            20,
            100,
            Math.Clamp((int)Math.Round(store.TransauralXtcStrength * 100f), 20, 100),
            v => {
                if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
                store.TransauralXtcStrength = v * 0.01f;
                ApplyAndRefreshTransauralXtc();
            },
            "%",
            defaultValue: 85);

        ui.Shell.Helpers.AddDivider(xtcDetailsSection);
        transauralHeadphoneBypassSwitch = ui.Sound.PlayerTab.AddSwitchRow(xtcDetailsSection, S["TransauralAutoBypassTitle"], store.TransauralXtcAutoBypassHeadphones, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.TransauralXtcAutoBypassHeadphones = v;
            ApplyAndRefreshTransauralXtc();
        }, helpBody: S["TipTransauralAutoBypass"]);

        xtcCard.AddView(xtcDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(xtcCard, categoryIndex: 1, isProOnly: false, "transaural xtc crosstalk cancellation speaker spatializer bacch phone stereo speakers headphone bypass");
    }

    /// <summary>Applies Transaural XTC settings to the engine and notifies UI domains.</summary>
    public void ApplyAndRefreshTransauralXtc() {
        if (store == null || playerEngine == null) {
            return;
        }
        playerEngine.ApplyTransauralXtcConfig(store.BuildTransauralXtcConfig());
        if (audioDeviceProfileManager?.CurrentDevice != null) {
            AudioDeviceRouteInfo route = audioDeviceProfileManager.CurrentDevice;
            playerEngine.UpdateOutputRouteForTransaural(route.IsHeadphoneRoute, route.Transport);
        }
        ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
        ui.Shell.SpatialCoord.NotifyUiDomainChanged(
            UiStateDomain.SpatialOutput | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
            immediate: true);
    }

    /// <summary>Synchronizes Transaural XTC widgets and diagnostic text from state.</summary>
    public void RefreshTransauralXtcUi() {
        if (xtcDetailsSection != null && store != null) {
            xtcDetailsSection.Visibility = store.TransauralXtcEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        if (transauralXtcSwitch != null && transauralXtcSwitch.Checked != store.TransauralXtcEnabled) {
            transauralXtcSwitch.Checked = store.TransauralXtcEnabled;
        }
        if (transauralHeadphoneBypassSwitch != null && transauralHeadphoneBypassSwitch.Checked != store.TransauralXtcAutoBypassHeadphones) {
            transauralHeadphoneBypassSwitch.Checked = store.TransauralXtcAutoBypassHeadphones;
        }
        if (transauralPresetSelector != null) {
            int pIdx = Math.Clamp(store.TransauralXtcPresetIndex, 0, 3);
            if (transauralPresetSelector.SelectedIndex != pIdx) {
                transauralPresetSelector.SetSelection(pIdx, notify: false);
            }
        }
        if (transauralStrengthBar != null) {
            int pct = Math.Clamp((int)Math.Round(store.TransauralXtcStrength * 100f), 20, 100);
            if (transauralStrengthBar.Progress != pct) {
                transauralStrengthBar.Progress = pct;
            }
        }
        if (transauralStatusText != null && playerEngine != null) {
            TransauralXtcDiagnostics diag = playerEngine.TransauralXtcDiagnostics;
            if (!diag.UserEnabled) {
                transauralStatusText.Text = S["TransauralStatusOff"];
                transauralStatusText.SetTextColor(OneUiTheme.TextMuted);
            } else if (diag.HeadphoneBypassEngaged) {
                transauralStatusText.Text = S["TransauralStatusHeadphoneBypass"];
                transauralStatusText.SetTextColor(OneUiTheme.PeachText);
            } else if (diag.IsActive) {
                transauralStatusText.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    S["TransauralStatusActive"],
                    diag.HalfAngleDegrees,
                    diag.ContralateralDelayUs,
                    diag.EstimatedCancellationDb);
                transauralStatusText.SetTextColor(OneUiTheme.PrimaryHigh);
            } else {
                transauralStatusText.Text = S["TransauralStatusOff"];
                transauralStatusText.SetTextColor(OneUiTheme.TextSub);
            }
        }
    }

    /// <summary>Applies arbitrated externalization settings and refreshes spatial domains.</summary>
    public void ApplyAndRefreshExternalization() {
        if (store == null || playerEngine == null) {
            return;
        }
        ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
        ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.SpatialOutput | UiStateDomain.Room3D, immediate: true);
    }

    /// <summary>Synchronizes Physical Externalization UI controls and RT60 diagnostics.</summary>
    public void RefreshExternalizationUi() {
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        bool speakerBypass = ui.Shell.SpatialCoord.ShouldAutoBypassRoomAmbienceForSpeakers();
        if (ui.SettingsRefs.externalizationDetailsSection != null) {
            ui.SettingsRefs.externalizationDetailsSection.Visibility = speakerBypass ? ViewStates.Gone : ViewStates.Visible;
        }
        if (ismDetailsSection != null) {
            ismDetailsSection.Visibility = store.IsmRoomEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (airAbsDetailsSection != null) {
            airAbsDetailsSection.Visibility = store.AirAbsorptionEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.SettingsRefs.ismRoomEnabledSwitch != null && ui.SettingsRefs.ismRoomEnabledSwitch.Checked != store.IsmRoomEnabled) {
            ui.SettingsRefs.ismRoomEnabledSwitch.Checked = store.IsmRoomEnabled;
        }
        if (ui.SettingsRefs.nearFieldEnabledSwitch != null && ui.SettingsRefs.nearFieldEnabledSwitch.Checked != store.NearFieldCompensationEnabled) {
            ui.SettingsRefs.nearFieldEnabledSwitch.Checked = store.NearFieldCompensationEnabled;
        }
        if (ui.SettingsRefs.airAbsorptionEnabledSwitch != null && ui.SettingsRefs.airAbsorptionEnabledSwitch.Checked != store.AirAbsorptionEnabled) {
            ui.SettingsRefs.airAbsorptionEnabledSwitch.Checked = store.AirAbsorptionEnabled;
        }
        if (ui.SettingsRefs.ismRoomPresetSelector != null) {
            int pIdx = Math.Clamp(store.IsmRoomPresetIndex, 0, 4);
            if (ui.SettingsRefs.ismRoomPresetSelector.SelectedIndex != pIdx) {
                ui.SettingsRefs.ismRoomPresetSelector.SetSelection(pIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.ismWallMaterialSelector != null) {
            int mIdx = Math.Clamp(store.IsmWallMaterialIndex, 0, 4);
            if (ui.SettingsRefs.ismWallMaterialSelector.SelectedIndex != mIdx) {
                ui.SettingsRefs.ismWallMaterialSelector.SetSelection(mIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.ismOrderSelector != null) {
            int oIdx = store.IsmReflectionOrder <= 1 ? 0 : 1;
            if (ui.SettingsRefs.ismOrderSelector.SelectedIndex != oIdx) {
                ui.SettingsRefs.ismOrderSelector.SetSelection(oIdx, notify: false);
            }
        }
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.ismLevelBar, (int)Math.Round(store.IsmReflectionLevel * 100f), 0, 150, "%");
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.airTempBar, (int)Math.Round(store.AirTemperatureCelsius), 0, 40, " °C");
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.airHumidityBar, (int)Math.Round(store.AirRelativeHumidityPct), 15, 90, "%");
        if (ui.SettingsRefs.externalizationStatusText != null) {
            PhysicalExternalizationDiagnostics diag = playerEngine?.ExternalizationDiagnostics ?? PhysicalExternalizationDiagnostics.Default;
            bool isBrir = BinauralProfileService.IsActiveProfileBrir(store);
            if (speakerBypass) {
                ui.SettingsRefs.externalizationStatusText.Text = S["ExtStatusSpeakerBypass"];
                ui.SettingsRefs.externalizationStatusText.SetTextColor(OneUiTheme.PeachText);
            } else if (!store.HeadphoneVirtualizer) {
                ui.SettingsRefs.externalizationStatusText.Text = S["ExtStatusDirect"];
                ui.SettingsRefs.externalizationStatusText.SetTextColor(OneUiTheme.TextMuted);
            } else if (isBrir) {
                ui.SettingsRefs.externalizationStatusText.Text = S["ExtStatusBrirGuard"];
                ui.SettingsRefs.externalizationStatusText.SetTextColor(OneUiTheme.PeachText);
            } else if (store.IsmRoomEnabled) {
                int reflCount = store.IsmReflectionOrder <= 1
                    ? IsmRoomEngine.Order1ReflectionCount
                    : IsmRoomEngine.Order2ReflectionCount;
                ui.SettingsRefs.externalizationStatusText.Text = string.Format(
                    S["ExtStatusActive"],
                    reflCount,
                    diag.SabineRt60Seconds,
                    diag.EyringRt60Seconds,
                    diag.RoomDimensionsMeters.X,
                    diag.RoomDimensionsMeters.Y,
                    diag.RoomDimensionsMeters.Z);
                ui.SettingsRefs.externalizationStatusText.SetTextColor(OneUiTheme.PrimaryHigh);
            } else {
                ui.SettingsRefs.externalizationStatusText.Text = string.Format(
                    S["ExtStatusOff"],
                    diag.SabineRt60Seconds,
                    diag.EyringRt60Seconds,
                    diag.RoomDimensionsMeters.X,
                    diag.RoomDimensionsMeters.Y,
                    diag.RoomDimensionsMeters.Z);
                ui.SettingsRefs.externalizationStatusText.SetTextColor(OneUiTheme.TextSub);
            }
        }
    }
}
