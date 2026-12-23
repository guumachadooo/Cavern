using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Controls the unified Sound Hub (Tab 1, W55.4.2), slimmed App Settings Sheet,
/// and opt-in Developer &amp; Diagnostics Sub-Page.
/// </summary>
public sealed class SoundHubController {
    readonly MainUiContext ui;
    LinearLayout soundHubHomeContainer;
    readonly TextView[] soundHubSubtitles = new TextView[4];
    Button soundHubQuickSpatialBtn, soundHubQuickAiBtn;
    bool isDeveloperSubPageEnabled;
    bool isAppSettingsSheetOpen;
    bool isDevSheetOpen;

    /// <summary>Initializes a new <see cref="SoundHubController"/> bound to <paramref name="ui"/>.</summary>
    public SoundHubController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout DiagnosticsDeveloperCardRef { get; set; }
    public View SettingsGearOtaDot { get; set; }
    public bool IsDeveloperSubPageEnabled => isDeveloperSubPageEnabled;

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;

    FilterStudioController FilterStudio => ui.Controllers.GetOrCreate(() => new FilterStudioController(ui));
    PresetsAndSymbiosisController PresetsAndSymbiosis => ui.Controllers.GetOrCreate(() => new PresetsAndSymbiosisController(ui));
    QuickEqController QuickEq => ui.Controllers.GetOrCreate(() => new QuickEqController(ui));

    /// <summary>
    /// Builds the unified Sound Hub (Tab 1, W55.4.2): hosts 4 Essential audio cards
    /// (Preset &amp; Output, 3D &amp; Space, AI Stems &amp; Vocals, Headphones &amp; Hardware)
    /// with Essential-by-default mode, search, and Collapse-When-Disabled drill-in.
    /// </summary>
    public LinearLayout BuildSoundHubTab() {
        isDeveloperSubPageEnabled = ui.Activity.GetSharedPreferences("cavernize_settings", FileCreationMode.Private)?
            .GetBoolean("developer_mode_enabled", false) ?? false;

        LinearLayout settingsPage = ui.Settings.HubNav.BuildSettingsTab();
        ui.Export.ConverterClassic.ApplyTabPageCutoutPadding(settingsPage);

        if (ui.Settings.HubNav.SettingsHubTilesContainer != null) {
            ui.Settings.HubNav.SettingsHubTilesContainer.RemoveAllViews();
            soundHubHomeContainer = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };

            // Card 1: Preset & Output (Category 0)
            LinearLayout card0 = BuildSoundHubEssentialCard(
                0,
                S["SoundHubPresetOutputTitle"],
                OneUiIconType.Sliders,
                OneUiTheme.IconSpatial,
                out soundHubSubtitles[0]);
            LinearLayout quickOutRow = ui.Shell.Helpers.HRow();
            quickOutRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
            soundHubQuickSpatialBtn = ui.Shell.Helpers.PillButton(S["SoundHubSpatialQuickBtn"], () => {
                ui.Shell.RoomSignal.ToggleActiveOutputSpatialization();
                RefreshSoundHubCardsUi();
            });
            Button openFsBtn = ui.Shell.Helpers.PillButton(S["FilterStudioTitle"], () => FilterStudio.ShowFilterStudioDialog());
            ConfigureWrapButton(soundHubQuickSpatialBtn);
            ConfigureWrapButton(openFsBtn);
            quickOutRow.AddView(soundHubQuickSpatialBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            quickOutRow.AddView(openFsBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            card0.AddView(quickOutRow);

            LinearLayout presetOutRow = ui.Shell.Helpers.HRow();
            presetOutRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
            Button openPresetsBtn = ui.Shell.Helpers.PillButton(S["PresetsSheetTitle"], () => PresetsAndSymbiosis.ShowPresetsAndPortabilityModal());
            Button openOutBtn = ui.Shell.Helpers.PillButton(S["SoundHubConfigureBtn"], () => ui.Settings.HubNav.OpenSettingsCategory(0));
            ConfigureWrapButton(openPresetsBtn);
            ConfigureWrapButton(openOutBtn);
            presetOutRow.AddView(openPresetsBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            presetOutRow.AddView(openOutBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.85f));
            card0.AddView(presetOutRow);
            soundHubHomeContainer.AddView(card0);

            // Card 2: 3D & Space (Category 1)
            LinearLayout card1 = BuildSoundHubEssentialCard(
                1,
                S["SoundHub3dSpaceTitle"],
                OneUiIconType.Room3D,
                OneUiTheme.IconSpatial,
                out soundHubSubtitles[1]);
            LinearLayout spaceRow = ui.Shell.Helpers.HRow();
            spaceRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
            Button openStageBtn = ui.Shell.Helpers.PillButton(S["NowPlaying3dStageTab"], () => ui.Music.NowPlayingSheet.OpenNowPlayingSheet(subViewIndex: 2));
            Button openSpaceBtn = ui.Shell.Helpers.PillButton(S["SoundHubConfigureBtn"], () => ui.Settings.HubNav.OpenSettingsCategory(1));
            ConfigureWrapButton(openStageBtn);
            ConfigureWrapButton(openSpaceBtn);
            spaceRow.AddView(openStageBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            spaceRow.AddView(openSpaceBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            card1.AddView(spaceRow);
            soundHubHomeContainer.AddView(card1);

            // Card 3: AI Stems & Vocals (Category 2)
            LinearLayout card2 = BuildSoundHubEssentialCard(
                2,
                S["SoundHubAiStemsTitle"],
                OneUiIconType.Sparkles,
                OneUiTheme.IconAtmosUpmix,
                out soundHubSubtitles[2]);
            LinearLayout aiRow = ui.Shell.Helpers.HRow();
            aiRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
            soundHubQuickAiBtn = ui.Shell.Helpers.PillButton(S["AiPickerShortBtn"], () => ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog(RefreshSoundHubCardsUi));
            Button openAiBtn = ui.Shell.Helpers.PillButton(S["SoundHubConfigureBtn"], () => ui.Settings.HubNav.OpenSettingsCategory(2));
            ConfigureWrapButton(soundHubQuickAiBtn);
            ConfigureWrapButton(openAiBtn);
            aiRow.AddView(soundHubQuickAiBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.25f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            aiRow.AddView(openAiBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            card2.AddView(aiRow);
            soundHubHomeContainer.AddView(card2);

            // Card 4: Headphones & Hardware (Category 3)
            LinearLayout card3 = BuildSoundHubEssentialCard(
                3,
                S["SoundHubHeadphonesHwTitle"],
                OneUiIconType.Headphones,
                OneUiTheme.IconStemsCalib,
                out soundHubSubtitles[3]);
            LinearLayout hwRow = ui.Shell.Helpers.HRow();
            hwRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
            Button pickAutoEqBtn = ui.Shell.Helpers.PillButton(S["AutoEqSelectBtn"], ui.Settings.AutoEq.ShowAutoEqProfileSelectorDialog);
            Button quickEqBtn = ui.Shell.Helpers.PillButton(S["QuickEqOpenBtn"], () => QuickEq.ShowQuickEqCalibrationDialog());
            Button openHwBtn = ui.Shell.Helpers.PillButton(S["SoundHubConfigureBtn"], () => ui.Settings.HubNav.OpenSettingsCategory(3));
            ConfigureWrapButton(pickAutoEqBtn);
            ConfigureWrapButton(quickEqBtn);
            ConfigureWrapButton(openHwBtn);
            hwRow.AddView(pickAutoEqBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(6) });
            hwRow.AddView(quickEqBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.9f) { RightMargin = ui.Shell.Helpers.Dp(6) });
            hwRow.AddView(openHwBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.95f));
            card3.AddView(hwRow);
            soundHubHomeContainer.AddView(card3);

            ui.Settings.HubNav.SettingsHubTilesContainer.AddView(soundHubHomeContainer);
        }

        RefreshSoundHubCardsUi();
        return settingsPage;
    }

    public LinearLayout BuildSoundHubEssentialCard(
        int categoryIndex,
        string title,
        OneUiIconType icon,
        Color accentColor,
        out TextView subtitleTv) {
        LinearLayout card = ui.Shell.Helpers.Card(title, icon, accentColor);
        subtitleTv = ui.Shell.Helpers.Label(ui.Settings.HubNav.BuildSettingsCategoryLiveSubtitle(categoryIndex), 11.8f, OneUiTheme.TextSub);
        subtitleTv.SetMaxLines(2);
        subtitleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        card.AddView(subtitleTv);
        card.Click += (_, _) => ui.Settings.HubNav.OpenSettingsCategory(categoryIndex);
        return card;
    }

    public void RefreshSoundHubCardsUi() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        for (int i = 0; i < soundHubSubtitles.Length; i++) {
            if (soundHubSubtitles[i] != null) {
                soundHubSubtitles[i].Text = ui.Settings.HubNav.BuildSettingsCategoryLiveSubtitle(i);
            }
        }
        if (soundHubQuickSpatialBtn != null) {
            bool active = ui.Shell.SpatialCoord.IsSpeakerXtcOutputActive() || (!ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute() && Store.HeadphoneVirtualizer);
            soundHubQuickSpatialBtn.Text = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute()
                ? (Store.TransauralXtcEnabled ? S["SpeakerXtcOnShort"] : S["SpeakerXtcOffShort"])
                : (Store.HeadphoneVirtualizer ? S["SpatialActiveShort"] : S["SpatialOffShort"]);
            soundHubQuickSpatialBtn.Background = active
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ColAccent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            soundHubQuickSpatialBtn.SetTextColor(active ? OneUiTheme.OnPrimary : ColText);
        }
    }

    /// <summary>Updates the OTA update indicator dot on the top-right Settings Gear button.</summary>
    public void UpdateSettingsGearOtaBadge(bool hasUpdate) {
        if (SettingsGearOtaDot != null) {
            SettingsGearOtaDot.Visibility = hasUpdate ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    /// <summary>
    /// Slimmed One UI 9 App Settings Sheet (W55.4.2): displays ONLY app preferences
    /// (Language, Theme/Pro Lab mode, Storage/Engines, Modular Blocks, Updates &amp; About)
    /// and isolates Developer &amp; Diagnostics behind an explicit opt-in Developer sub-page.
    /// </summary>
    public void ShowAppSettingsSheet(bool openDeveloperSubPage = false) {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        if (openDeveloperSubPage) {
            ShowDeveloperDiagnosticsSheet();
            return;
        }
        if (isAppSettingsSheetOpen) {
            return;
        }
        isAppSettingsSheetOpen = true;

        List<(LinearLayout card, ViewGroup oldParent)> mountedCards = [];
        LinearLayout sheetBody = new(ui.Activity) { Orientation = Orientation.Vertical };

        LinearLayout prefCard = ui.Shell.Helpers.Card(S["AppSettingsPrefsTitle"], OneUiIconType.Sliders, OneUiTheme.IconSystemInfo);
        ui.Sound.PlayerTab.AddSwitchRow(prefCard, S["AppSettingsProLabToggle"], ui.Settings.SearchPro.IsSettingsProMode, v => {
            ui.Settings.SearchPro.SetSettingsProMode(v);
        });
        Button openPresetsSheetBtn = ui.Shell.Helpers.SecondaryButton(S["PresetsSheetTitle"], () => PresetsAndSymbiosis.ShowPresetsAndPortabilityModal());
        ConfigureWrapButton(openPresetsSheetBtn);
        prefCard.AddView(openPresetsSheetBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8),
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });
        ui.Shell.Helpers.AddDivider(prefCard);
        LinearLayout devRowWrap = new(ui.Activity) { Orientation = Orientation.Vertical };
        Button openDevBtn = null;
        ui.Sound.PlayerTab.AddSwitchRow(prefCard, S["AppSettingsDevModeToggle"], isDeveloperSubPageEnabled, v => {
            isDeveloperSubPageEnabled = v;
            try {
                ui.Activity.GetSharedPreferences("cavernize_settings", FileCreationMode.Private)?
                    .Edit()?
                    .PutBoolean("developer_mode_enabled", v)?
                    .Apply();
            } catch { }
            if (openDevBtn != null) {
                openDevBtn.Visibility = v ? ViewStates.Visible : ViewStates.Gone;
            }
        });
        openDevBtn = ui.Shell.Helpers.SecondaryButton(S["AppSettingsOpenDevSubPageBtn"], ShowDeveloperDiagnosticsSheet);
        openDevBtn.Visibility = isDeveloperSubPageEnabled ? ViewStates.Visible : ViewStates.Gone;
        devRowWrap.AddView(openDevBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });
        prefCard.AddView(devRowWrap);
        sheetBody.AddView(prefCard);

        foreach (CavernizeAndroid.Ui.SettingsCardEntry entry in ui.Settings.HubNav.SettingsCardsRegistry) {
            if (entry?.Card == null || entry.CategoryIndex < 4) {
                continue;
            }
            if (ReferenceEquals(entry.Card, DiagnosticsDeveloperCardRef)) {
                continue;
            }
            if (entry.IsProOnly && !ui.Settings.SearchPro.IsSettingsProMode) {
                continue;
            }
            ViewGroup oldParent = entry.Card.Parent as ViewGroup;
            oldParent?.RemoveView(entry.Card);
            entry.Card.Visibility = ViewStates.Visible;
            sheetBody.AddView(entry.Card);
            mountedCards.Add((entry.Card, oldParent));
        }

        ui.Settings.Core.RefreshSettingsUpdateUi();
        ui.Settings.Core.RefreshFFmpegCardUi();
        ui.Settings.Core.RefreshTruehddCardUi();

        bool restored = false;
        void RestoreMountedCards() {
            if (restored) {
                return;
            }
            restored = true;
            isAppSettingsSheetOpen = false;
            for (int i = 0; i < mountedCards.Count; i++) {
                var (card, oldParent) = mountedCards[i];
                (card.Parent as ViewGroup)?.RemoveView(card);
                if (oldParent != null) {
                    oldParent.AddView(card);
                }
            }
            ui.Settings.HubNav.RefreshSettingsHubVisibility();
        }

        Dialog dlg = OneUiModalDialog.Show(
            ui.Activity,
            S["TabSettings"],
            S["AppSettingsSheetSub"],
            customContent: sheetBody,
            icon: OneUiIconType.Gear,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"],
            onPositive: RestoreMountedCards);
        if (dlg != null) {
            dlg.DismissEvent += (_, _) => RestoreMountedCards();
        } else {
            RestoreMountedCards();
        }
    }

    /// <summary>Isolated opt-in Developer &amp; Diagnostics Sub-Page (Logs, SelfCheck, OmniBridge, CloudLogSync).</summary>
    public void ShowDeveloperDiagnosticsSheet() {
        if (ui.ShellState.uiDestroyed || isDevSheetOpen || DiagnosticsDeveloperCardRef == null) {
            return;
        }
        isDevSheetOpen = true;
        ViewGroup oldParent = DiagnosticsDeveloperCardRef.Parent as ViewGroup;
        oldParent?.RemoveView(DiagnosticsDeveloperCardRef);
        DiagnosticsDeveloperCardRef.Visibility = ViewStates.Visible;
        ui.Settings.Diagnostics.RefreshLogSummaryLabel();

        LinearLayout wrap = new(ui.Activity) { Orientation = Orientation.Vertical };
        wrap.AddView(DiagnosticsDeveloperCardRef);

        bool restored = false;
        void RestoreDevCard() {
            if (restored) {
                return;
            }
            restored = true;
            isDevSheetOpen = false;
            (DiagnosticsDeveloperCardRef.Parent as ViewGroup)?.RemoveView(DiagnosticsDeveloperCardRef);
            if (oldParent != null) {
                oldParent.AddView(DiagnosticsDeveloperCardRef);
            }
            ui.Settings.HubNav.RefreshSettingsHubVisibility();
        }

        Dialog dlg = OneUiModalDialog.Show(
            ui.Activity,
            S["DevSubPageTitle"],
            S["DevSubPageSub"],
            customContent: wrap,
            icon: OneUiIconType.Logs,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"],
            onPositive: RestoreDevCard);
        if (dlg != null) {
            dlg.DismissEvent += (_, _) => RestoreDevCard();
        } else {
            RestoreDevCard();
        }
    }

    static void ConfigureWrapButton(Button b) {
        b.SetSingleLine(false);
        b.SetMaxLines(2);
        b.Ellipsize = null;
    }
}
