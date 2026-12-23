using System.Globalization;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern;

using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Category 0 Playback &amp; Audio settings cards (Spatial 3D Upmixing,
/// Room Acoustics &amp; Pre-Render Gain, Lyrics Highlight) and tab-wide widget sync.
/// </summary>
public sealed class SettingsAudioController {
    readonly MainUiContext ui;

    internal OneUiSeekBar upmixEffectBar, upmixSmoothBar;
    internal OneUiInlineSelector upmixModeSelector;
    internal LinearLayout atmosAwareUpmixSection, upmixControlsGroup;
    internal TextView upmixArbitratedHintText;
    internal Switch atmosAwareUpmixSwitch;
    internal Switch settingsRoomInvertOrbitSwitch;
    internal OneUiInlineSelector lyricsHighlightSelector;

    /// <summary>Initializes a new <see cref="SettingsAudioController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsAudioController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColMuted => ui.ColMuted;

    SettingsHubNavigationController HubNav =>
        ui.Controllers.GetOrCreate(() => new SettingsHubNavigationController(ui));

    SettingsCoreController CoreCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsCoreController(ui));

    SettingsAudioLoudnessController LoudnessCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsAudioLoudnessController(ui));

    public void BuildSettingsAudioCards() {
        // 1. Spatial 3D Upmixing (DirAC 1024-pt STFT always active internally)
        LinearLayout upmixCard = ui.Shell.Helpers.Card(S["UpmixTitle"], OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix);
        upmixArbitratedHintText = ui.Shell.Helpers.Label(S["UpmixHiddenAtmosHint"], 11.4f, OneUiTheme.PeachText);
        upmixArbitratedHintText.Visibility = ViewStates.Gone;
        upmixArbitratedHintText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        upmixCard.AddView(upmixArbitratedHintText);

        upmixControlsGroup = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        upmixModeSelector = new OneUiInlineSelector(ui.Activity, S["UpmixModeLabel"]);
        upmixModeSelector.SetItems([S["UpmixModeDirect"], S["UpmixModeSurround"], S["UpmixModeFull3D"]], ResolveUpmixModeIndex());
        upmixModeSelector.SelectionChanged += pos => ui.Shell.RoomSignal.SetClassicUpmixMode(pos);
        upmixControlsGroup.AddView(ui.Shell.Helpers.WrapControlWithHelp(upmixModeSelector, S["UpmixModeLabel"].TrimEnd(':'), S["TipUpmixMode"], bottomMarginDp: 2));

        atmosAwareUpmixSection = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        ui.Shell.Helpers.AddDivider(atmosAwareUpmixSection);
        atmosAwareUpmixSwitch = ui.Sound.PlayerTab.AddSwitchRow(atmosAwareUpmixSection, S["AtmosAwareUpmix"], Store.AtmosAwareUpmix, ui.Shell.RoomSignal.SetAtmosAwareUpmix, helpBody: S["TipAtmosAwareUpmix"]);
        atmosAwareUpmixSection.Visibility = (Store.MatrixUpmixing || Store.CavernizeUpmix) ? ViewStates.Visible : ViewStates.Gone;
        upmixControlsGroup.AddView(atmosAwareUpmixSection, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        ui.Shell.Helpers.AddDivider(upmixControlsGroup);
        (upmixEffectBar, _) = ui.Sound.PlayerTab.AddSliderRow(upmixControlsGroup, S["UpmixEffect"], 0, 100, (int)Math.Round(Store.UpmixEffect * 100), v => {
            if (ui.IsCoordinatorUpdating) return;
            Store.UpmixEffect = v * 0.01f;
            _ = ui.PlayerEngine?.ApplyUpmixingSettingsAsync(ui.UpmixingSettings);
        }, "%", defaultValue: 75, helpBody: S["TipUpmixEffect"]);
        (upmixSmoothBar, _) = ui.Sound.PlayerTab.AddSliderRow(upmixControlsGroup, S["UpmixSmooth"], 0, 100, (int)Math.Round(Store.UpmixSmoothness * 100), v => {
            if (ui.IsCoordinatorUpdating) return;
            Store.UpmixSmoothness = v * 0.01f;
            _ = ui.PlayerEngine?.ApplyUpmixingSettingsAsync(ui.UpmixingSettings);
        }, "%", defaultValue: 80, helpBody: S["TipUpmixSmooth"]);
        Button resetUpmixBtn = ui.Shell.Helpers.PillButton(S["ResetUpmix"], () => {
            Store.UpmixEffect = 0.75f;
            Store.UpmixSmoothness = 0.80f;
            ui.Shell.RoomSignal.SetAtmosAwareUpmix(true);
            ui.Shell.RoomSignal.SetClassicUpmixMode(0);
            SettingsCoreController.SyncSlider(upmixEffectBar, 75, 0, 100, "%");
            SettingsCoreController.SyncSlider(upmixSmoothBar, 80, 0, 100, "%");
        });
        upmixControlsGroup.AddView(resetUpmixBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(4) });
        upmixCard.AddView(upmixControlsGroup);
        HubNav.RegisterSettingsCard(upmixCard, categoryIndex: 0, isProOnly: false, "upmix matrix cavernize dirac stft atmos spatial 3d surround direct");

        // 2. Room Acoustics & Pre-Render Gain
        LinearLayout acousticsCard = ui.Shell.Helpers.Card(S["RoomAcousticsTitle"], OneUiIconType.Sliders, OneUiTheme.IconSpatial);
        ui.Sound.PlayerTab.AddSliderRow(acousticsCard, S["RenderGain"], -24, 24, (int)Math.Round(Store.RenderGainDb), v => {
            Store.RenderGainDb = v;
            Store.ApplyGlobals();
        }, " dB", defaultValue: 0, helpBody: S["TipRenderGain"]);
        ui.Sound.PlayerTab.AddSliderRow(acousticsCard, S["HeightSqueeze"], 0, 100, (int)Math.Round(Store.HeightSqueezePercent), v => {
            Store.HeightSqueezePercent = v;
            Store.ApplyGlobals();
        }, "%", defaultValue: 0, helpBody: S["TipHeightSqueeze"]);

        OneUiInlineSelector envSelector = new(ui.Activity, S["EnvType"]);
        string[] envNames = Enum.GetNames(typeof(Environments));
        envSelector.SetItems(envNames, Math.Clamp(Store.EnvironmentTypeIndex, 0, envNames.Length - 1));
        envSelector.SelectionChanged += pos => {
            Store.EnvironmentTypeIndex = pos;
            Store.ApplyGlobals();
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.EnvironmentType = (Environments)pos;
            }
            ui.Sound.Room3D.UpdateRoomCanvas();
            HubNav.RefreshSettingsCategorySubtitles();
        };
        acousticsCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(envSelector, S["EnvType"].TrimEnd(':'), S["TipEnvType"]));

        ui.Shell.Helpers.AddDivider(acousticsCard);
        LinearLayout roomSizeHeader = ui.Shell.Helpers.HRow();
        roomSizeHeader.AddView(ui.Shell.Helpers.Label(S["RoomSize"], 12f, ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        roomSizeHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["RoomSize"], S["TipRoomSize"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        acousticsCard.AddView(roomSizeHeader);
        LinearLayout roomDimRow = ui.Shell.Helpers.HRow();
        roomDimRow.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(2));
        EditText rx = CoreCtrl.NumBox(Store.RoomSizeX.ToString("0.0", CultureInfo.InvariantCulture));
        EditText ry = CoreCtrl.NumBox(Store.RoomSizeY.ToString("0.0", CultureInfo.InvariantCulture));
        EditText rz = CoreCtrl.NumBox(Store.RoomSizeZ.ToString("0.0", CultureInfo.InvariantCulture));
        Button applyRoomBtn = ui.Shell.Helpers.PillButton(S["OkBtn"], () => {
            if (float.TryParse(rx.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float vx) &&
                float.TryParse(ry.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float vy) &&
                float.TryParse(rz.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float vz)) {
                Store.RoomSizeX = Math.Clamp(vx, 1f, 50f);
                Store.RoomSizeY = Math.Clamp(vy, 1f, 50f);
                Store.RoomSizeZ = Math.Clamp(vz, 1f, 50f);
                Store.ApplyGlobals();
                if (ui.PlayerEngine != null) {
                    ui.PlayerEngine.EnvironmentSize = Listener.EnvironmentSize;
                }
                ui.Settings.Externalization.ApplyAndRefreshExternalization();
                ui.Sound.Room3D.SyncRoomSlidersFromEngine();
                ui.Sound.Room3D.UpdateRoomCanvas();
                HubNav.RefreshSettingsCategorySubtitles();
            }
        }, active: true);
        roomDimRow.AddView(rx, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        roomDimRow.AddView(ry, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        roomDimRow.AddView(rz, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        roomDimRow.AddView(applyRoomBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(60), ViewGroup.LayoutParams.WrapContent));
        acousticsCard.AddView(roomDimRow);

        ui.Shell.Helpers.AddDivider(acousticsCard);
        settingsRoomInvertOrbitSwitch = ui.Sound.PlayerTab.AddSwitchRow(
            acousticsCard,
            S["RoomInvertOrbitTitle"],
            Store.RoomInvertOrbitDrag,
            v => {
                if (ui.IsCoordinatorUpdating) return;
                Store.RoomInvertOrbitDrag = v;
                SyncRoomInvertOrbitUi();
            },
            helpBody: S["TipRoomInvertOrbit"]);

        ui.Shell.Helpers.AddDivider(acousticsCard);
        lyricsHighlightSelector = new OneUiInlineSelector(ui.Activity, S["LyricsHighlightStyleTitle"]);
        string[] lyricsStyleLabels = [
            S["LyricsStyleSmoothGlow"],
            S["LyricsStyleMinimalClean"],
            S["LyricsStyleSoftPill"]
        ];
        lyricsHighlightSelector.SetItems(lyricsStyleLabels, Math.Clamp(Store.LyricsHighlightStyleIndex, 0, lyricsStyleLabels.Length - 1));
        lyricsHighlightSelector.SelectionChanged += pos => {
            Store.LyricsHighlightStyleIndex = pos;
            if (ui.Music.Sections.MusicLyricsView != null) {
                ui.Music.Sections.MusicLyricsView.WordHighlightStyle = (LyricsWordHighlightStyle)Math.Clamp(pos, 0, 2);
            }
        };
        acousticsCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(
            lyricsHighlightSelector,
            S["LyricsHighlightStyleTitle"].TrimEnd(':'),
            S["TipLyricsHighlightStyle"],
            bottomMarginDp: 2));

        HubNav.RegisterSettingsCard(acousticsCard, categoryIndex: 0, isProOnly: false, "room acoustics gain height squeeze dimensions environment orbit drag invert lyrics highlight glow word");

        // 3. Psychoacoustics & Studio Loudness Standards + Filter Studio Pro
        LoudnessCtrl.BuildLoudnessCard();
        HubNav.RegisterSettingsCard(ui.Sound.FilterStudio.BuildFilterStudioProCard(), categoryIndex: 0, isProOnly: true, "filter studio parametric eq cytomic svf nyquist decramped phase spectrum export equalizer apo camilladsp minidsp pipewire fir wav");
    }

    public int ResolveUpmixModeIndex() {
        if (Store == null) {
            return 0;
        }
        if (Store.CavernizeUpmix) {
            return 2;
        }
        return Store.MatrixUpmixing ? 1 : 0;
    }

    public void SyncUpmixModeUi() {
        bool hideChannelUpmix = ui.Shell.RoomSignal.ShouldHideChannelUpmixSelectors();
        if (upmixControlsGroup != null) {
            upmixControlsGroup.Visibility = hideChannelUpmix ? ViewStates.Gone : ViewStates.Visible;
        }
        if (upmixArbitratedHintText != null) {
            upmixArbitratedHintText.Visibility = hideChannelUpmix ? ViewStates.Visible : ViewStates.Gone;
            if (hideChannelUpmix) {
                upmixArbitratedHintText.Text = ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()
                    ? S["UpmixHiddenAtmosHint"]
                    : S["UpmixHiddenAi3DHint"];
            }
        }
        int idx = ResolveUpmixModeIndex();
        if (upmixModeSelector != null && upmixModeSelector.SelectedIndex != idx) {
            upmixModeSelector.SetSelection(idx, notify: false);
        }
        if (atmosAwareUpmixSwitch != null && Store != null && atmosAwareUpmixSwitch.Checked != Store.AtmosAwareUpmix) {
            ui.UiState.RunGuarded(() => atmosAwareUpmixSwitch.Checked = Store.AtmosAwareUpmix);
        }
        if (atmosAwareUpmixSection != null) {
            atmosAwareUpmixSection.Visibility = idx > 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (!ui.IsCoordinatorUpdating) {
            ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi();
        }
    }

    public void SyncRoomInvertOrbitUi() {
        if (Store == null) {
            return;
        }
        bool inv = Store.RoomInvertOrbitDrag;
        if (ui.Sound.Room3D.RoomView != null) {
            ui.Sound.Room3D.RoomView.InvertOrbitDrag = inv;
        }
        if (settingsRoomInvertOrbitSwitch != null && settingsRoomInvertOrbitSwitch.Checked != inv) {
            ui.UiState.RunGuarded(() => settingsRoomInvertOrbitSwitch.Checked = inv);
        }
    }

    public void RefreshSettingsTabButtons() {
        if (!ui.IsCoordinatorUpdating) {
            ui.Settings.Binaural.RefreshBinauralProfileUi();
            ui.Settings.AutoEq.RefreshAutoEqUi();
            ui.Settings.Externalization.RefreshExternalizationUi();
            ui.Settings.Spatial.RefreshPersonalizationUi();
            LoudnessCtrl.RefreshLoudnessUi();
            ui.Settings.Headphones.RefreshHeadTrackingUi();
            ui.Settings.ProAudio.RefreshProAudioUi();
            ui.Settings.NeuralCache.RefreshNeuralAudioUi();
            ui.Settings.NeuralCache.RefreshLgsrUi();
            SyncUpmixModeUi();
            SyncRoomInvertOrbitUi();
        }
        if (ui.SettingsRefs.filtersBtn != null) {
            ui.SettingsRefs.filtersBtn.Text = ui.RenderingSettings.RoomCorrection != null
                ? $"{S["ClearFilters"]} ({Path.GetFileName(Store.RoomCorrectionPath)})"
                : S["LoadFilters"];
        }
        if (CoreCtrl.muteBedSwitch != null && CoreCtrl.muteBedSwitch.Checked != Store.MuteBed) {
            CoreCtrl.muteBedSwitch.Checked = Store.MuteBed;
        }
        if (CoreCtrl.muteGroundSwitch != null && CoreCtrl.muteGroundSwitch.Checked != Store.MuteGround) {
            CoreCtrl.muteGroundSwitch.Checked = Store.MuteGround;
        }
        if (lyricsHighlightSelector != null) {
            int lIdx = Math.Clamp(Store.LyricsHighlightStyleIndex, 0, 2);
            if (lyricsHighlightSelector.SelectedIndex != lIdx) {
                lyricsHighlightSelector.SetSelection(lIdx, notify: false);
            }
        }
        if (ui.Music.Sections.MusicLyricsView != null) {
            ui.Music.Sections.MusicLyricsView.WordHighlightStyle = (LyricsWordHighlightStyle)Math.Clamp(Store.LyricsHighlightStyleIndex, 0, 2);
        }
        if (atmosAwareUpmixSwitch != null && atmosAwareUpmixSwitch.Checked != Store.AtmosAwareUpmix) {
            atmosAwareUpmixSwitch.Checked = Store.AtmosAwareUpmix;
        }
        SettingsCoreController.SyncSlider(upmixEffectBar, (int)Math.Round(Store.UpmixEffect * 100f), 0, 100, "%");
        SettingsCoreController.SyncSlider(upmixSmoothBar, (int)Math.Round(Store.UpmixSmoothness * 100f), 0, 100, "%");
        if (ui.SettingsRefs.speakerVirtSwitch != null && ui.SettingsRefs.speakerVirtSwitch.Checked != Store.SpeakerVirtualizer) {
            ui.SettingsRefs.speakerVirtSwitch.Checked = Store.SpeakerVirtualizer;
        }
        if (CoreCtrl.force24Switch != null && CoreCtrl.force24Switch.Checked != Store.Force24Bit) {
            CoreCtrl.force24Switch.Checked = Store.Force24Bit;
        }
        if (CoreCtrl.surroundSwapSwitch != null && CoreCtrl.surroundSwapSwitch.Checked != Store.SurroundSwap) {
            CoreCtrl.surroundSwapSwitch.Checked = Store.SurroundSwap;
        }
        if (CoreCtrl.wavSkipSwitch != null && CoreCtrl.wavSkipSwitch.Checked != Store.WavChannelSkip) {
            CoreCtrl.wavSkipSwitch.Checked = Store.WavChannelSkip;
        }
        if (CoreCtrl.reportModeSwitch != null && CoreCtrl.reportModeSwitch.Checked != Store.ReportOnlyMode) {
            CoreCtrl.reportModeSwitch.Checked = Store.ReportOnlyMode;
        }
        if (CoreCtrl.gradingSwitch != null && CoreCtrl.gradingSwitch.Checked != Store.QualityGrading) {
            CoreCtrl.gradingSwitch.Checked = Store.QualityGrading;
        }
        if (CoreCtrl.pedanticSwitch != null && CoreCtrl.pedanticSwitch.Checked != Store.Pedantic) {
            CoreCtrl.pedanticSwitch.Checked = Store.Pedantic;
        }
        if (CoreCtrl.unsafeSwitch != null && CoreCtrl.unsafeSwitch.Checked != Store.Unsafe) {
            CoreCtrl.unsafeSwitch.Checked = Store.Unsafe;
        }
        if (CoreCtrl.keepTempSwitch != null && CoreCtrl.keepTempSwitch.Checked != Store.KeepTempFiles) {
            CoreCtrl.keepTempSwitch.Checked = Store.KeepTempFiles;
        }
        if (CoreCtrl.autoCheckUpdatesSwitch != null && CoreCtrl.autoCheckUpdatesSwitch.Checked != Store.AutoCheckUpdates) {
            CoreCtrl.autoCheckUpdatesSwitch.Checked = Store.AutoCheckUpdates;
        }
        ui.Settings.Diagnostics.RefreshLogSummaryLabel();
        HubNav.RefreshSettingsCategorySubtitles();
    }
}
