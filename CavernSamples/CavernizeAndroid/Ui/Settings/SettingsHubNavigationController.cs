using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages the Settings 6-category hub layout, card registry, category drill-down navigation,
/// predictive-back handling, live category subtitles, and ONNX catalog warmup hooks.
/// </summary>
public sealed class SettingsHubNavigationController {
    readonly MainUiContext ui;

    internal readonly List<CavernizeAndroid.Ui.SettingsCardEntry> settingsCardsRegistry = [];
    internal readonly TextView[] settingsCatSubtitleViews = new TextView[6];
    internal LinearLayout settingsHubTilesContainer;
    internal LinearLayout settingsCategoryHeaderBar;
    internal TextView settingsCategoryHeaderTitle, settingsCategoryHeaderSub, settingsCategoryStatusChip;
    internal LinearLayout settingsCardsContainer;
    internal LinearLayout settingsNeuralPrereqCard, settingsUsbPrereqCard;
    internal int activeSettingsCategory = -1;
    internal bool onnxCacheWarmedHooked;

    /// <summary>Initializes a new <see cref="SettingsHubNavigationController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsHubNavigationController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsCoreController CoreCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsCoreController(ui));

    SettingsSearchAndProController SearchAndPro =>
        ui.Controllers.GetOrCreate(() => new SettingsSearchAndProController(ui));

    SettingsAudioController AudioCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsAudioController(ui));

    public List<CavernizeAndroid.Ui.SettingsCardEntry> SettingsCardsRegistry => settingsCardsRegistry;
    public TextView[] SettingsCatSubtitleViews => settingsCatSubtitleViews;

    public LinearLayout SettingsHubTilesContainer {
        get => settingsHubTilesContainer;
        set => settingsHubTilesContainer = value;
    }

    public LinearLayout SettingsCardsContainer {
        get => settingsCardsContainer;
        set => settingsCardsContainer = value;
    }

    public TextView SettingsCategoryStatusChip => settingsCategoryStatusChip;

    public int ActiveSettingsCategory {
        get => activeSettingsCategory;
        set => activeSettingsCategory = value;
    }

    public void EnsureOnnxModelCacheWarmedHook() {
        if (onnxCacheWarmedHooked || !ui.Settings.IsNeuralUiAliveSafe()) {
            return;
        }
        onnxCacheWarmedHooked = true;
        OnnxRuntimeInstallerService.ModelCatalogCacheWarmed += OnOnnxModelCatalogCacheWarmed;
    }

    public void DetachOnnxModelCacheWarmedHook() {
        OnnxRuntimeInstallerService.ModelCatalogCacheWarmed -= OnOnnxModelCatalogCacheWarmed;
        onnxCacheWarmedHooked = false;
    }

    public void OnOnnxModelCatalogCacheWarmed() {
        if (!ui.Settings.IsNeuralUiAliveSafe()) {
            DetachOnnxModelCacheWarmedHook();
            return;
        }
        Host.RunOnUiThread(() => {
            if (!ui.Settings.IsNeuralUiAliveSafe()) {
                DetachOnnxModelCacheWarmedHook();
                return;
            }
            RefreshSettingsCategorySubtitles();
            ui.Sound.Hub.RefreshSoundHubCardsUi();
            if (activeSettingsCategory == 2) {
                RefreshSettingsHubVisibility();
            }
            string aiSummary = ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText();
            if (ui.SettingsRefs.neuralModelPickerBtn != null) {
                ui.SettingsRefs.neuralModelPickerBtn.Text = aiSummary;
            }
            if (ui.Export.Studio.AiModelPickerBtn != null) {
                ui.Export.Studio.AiModelPickerBtn.Text = aiSummary;
            }
            ui.Export.ExtractorTab.RefreshExtractAiChainPreviewUi();
            ui.Sound.Room3D.RefreshNeuralPrepUi();
            ui.Export.ConverterTab.RefreshStudioReadinessUi();
        });
    }

    public void RegisterSettingsCard(LinearLayout card, int categoryIndex, bool isProOnly, string extraKeywords) {
        if (card == null) {
            return;
        }
        settingsCardsRegistry.Add(new CavernizeAndroid.Ui.SettingsCardEntry {
            Card = card,
            CategoryIndex = categoryIndex,
            IsProOnly = isProOnly,
            ExtraKeywords = extraKeywords ?? ""
        });
    }

    public LinearLayout BuildSettingsTab() {
        EnsureOnnxModelCacheWarmedHook();
        LinearLayout page = new(ui.Activity) { Orientation = Orientation.Vertical };
        page.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(116));

        bool initialProMode = ui.Activity.GetSharedPreferences("cavernize_settings", FileCreationMode.Private)?
            .GetBoolean("settings_pro_mode", false) ?? false;
        SearchAndPro.ResetBuildState(initialProMode);
        settingsCardsRegistry.Clear();
        activeSettingsCategory = -1;

        // Top Bar: Search Pill (with Clear 'X') + Essential/Pro Mode Toggle Chip
        page.AddView(
            SearchAndPro.BuildTopSearchAndProRow(),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Category Drill-Down & Back Header
        settingsCategoryHeaderBar = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        LinearLayout catNavRow = ui.Shell.Helpers.HRow();
        catNavRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        Button backToHubBtn = ui.Shell.Helpers.PillButton(S["SettingsBackToHubBtn"], () => {
            SearchAndPro.ClearSettingsSearch();
            OpenSettingsCategory(-1);
        });
        backToHubBtn.TextSize = 12f;
        catNavRow.AddView(backToHubBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        catNavRow.AddView(new View(ui.Activity), new LinearLayout.LayoutParams(0, 1, 1f));
        settingsCategoryStatusChip = OneUiComponents.CreateStatusChip(
            ui.Activity,
            initialProMode ? S["SettingsModeProChip"] : S["SettingsModeEssentialChip"],
            initialProMode ? OneUiTheme.Primary : OneUiTheme.IconSystemInfo);
        catNavRow.AddView(settingsCategoryStatusChip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        settingsCategoryHeaderBar.AddView(catNavRow);

        LinearLayout catTitleWrap = new(ui.Activity) { Orientation = Orientation.Vertical };
        catTitleWrap.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10));
        settingsCategoryHeaderTitle = ui.Shell.Helpers.Label("", 17.5f, ColText);
        settingsCategoryHeaderTitle.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        settingsCategoryHeaderTitle.SetIncludeFontPadding(false);
        settingsCategoryHeaderTitle.SetSingleLine(true);
        settingsCategoryHeaderTitle.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        settingsCategoryHeaderSub = ui.Shell.Helpers.Label("", 11.8f, OneUiTheme.TextSub);
        settingsCategoryHeaderSub.SetSingleLine(true);
        settingsCategoryHeaderSub.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        settingsCategoryHeaderSub.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, 0);
        catTitleWrap.AddView(settingsCategoryHeaderTitle);
        catTitleWrap.AddView(settingsCategoryHeaderSub);
        settingsCategoryHeaderBar.AddView(catTitleWrap);
        page.AddView(settingsCategoryHeaderBar);

        // One UI 9 6-Category Hub Tiles
        settingsHubTilesContainer = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        TextView hubIntroTv = ui.Shell.Helpers.Label(S["SettingsHubHeaderSub"], 11.8f, OneUiTheme.TextSub);
        hubIntroTv.SetPadding(ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8));
        settingsHubTilesContainer.AddView(hubIntroTv);

        (OneUiIconType icon, Color color, string titleKey)[] hubDefs = [
            (OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix, "SettingsCatPlaybackTitle"),
            (OneUiIconType.Headphones, OneUiTheme.IconStemsCalib, "SettingsCatHeadphonesTitle"),
            (OneUiIconType.Sparkles, OneUiTheme.Primary, "SettingsCatAiTitle"),
            (OneUiIconType.Bolt, OneUiTheme.IconSpatial, "SettingsCatProAudioTitle"),
            (OneUiIconType.Wrench, OneUiTheme.IconStudioExport, "SettingsCatEnginesTitle"),
            (OneUiIconType.Info, OneUiTheme.IconSystemInfo, "SettingsCatAboutTitle")
        ];
        for (int i = 0; i < hubDefs.Length; i++) {
            int catIdx = i;
            var def = hubDefs[i];
            LinearLayout tile = OneUiTheme.CreateCategoryHubTile(
                ui.Activity,
                def.icon,
                def.color,
                S[def.titleKey],
                "",
                () => OpenSettingsCategory(catIdx),
                out TextView subView);
            settingsCatSubtitleViews[catIdx] = subView;
            settingsHubTilesContainer.AddView(tile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(10)
            });
        }
        page.AddView(settingsHubTilesContainer);

        settingsCardsContainer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        page.AddView(settingsCardsContainer);

        AudioCtrl.BuildSettingsAudioCards();
        ui.Settings.Headphones.BuildSettingsHeadphonesCards();
        ui.Settings.ProAudio.BuildSettingsProAudioCards();
        ui.Settings.Spatial.BuildSettingsSpatialCards();
        ui.Settings.Neural.BuildSettingsNeuralCards();
        CoreCtrl.BuildSettingsSystemCards();
        ui.Settings.Diagnostics.BuildSettingsDiagnosticsCard();
        CoreCtrl.BuildSettingsAboutCard();

        // Assemble Category Cards & Prerequisite States in Category Order (0..5)
        settingsNeuralPrereqCard = OneUiComponents.CreateEmptyPrereqCard(
            ui.Activity,
            S["SettingsPrereqNeuralTitle"],
            S["SettingsPrereqNeuralSub"],
            S["SettingsPrereqNeuralCta"],
            ui.Settings.NeuralModals.ShowNeuralModelsModal);
        settingsUsbPrereqCard = OneUiComponents.CreateEmptyPrereqCard(
            ui.Activity,
            S["SettingsPrereqUsbTitle"],
            S["SettingsPrereqUsbSub"],
            S["ProAudioGrantUsbBtn"],
            () => ui.SettingsRefs.proAudioGrantUsbBtn?.PerformClick());

        for (int cat = 0; cat < 6; cat++) {
            if (cat == 2) {
                settingsCardsContainer.AddView(settingsNeuralPrereqCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(10)
                });
            } else if (cat == 3) {
                settingsCardsContainer.AddView(settingsUsbPrereqCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(10)
                });
            }
            foreach (CavernizeAndroid.Ui.SettingsCardEntry entry in settingsCardsRegistry) {
                if (entry.CategoryIndex == cat && entry.Card != null) {
                    settingsCardsContainer.AddView(entry.Card);
                }
            }
        }

        SearchAndPro.AppendEmptyStateCards(settingsCardsContainer);

        AudioCtrl.RefreshSettingsTabButtons();
        CoreCtrl.RefreshFFmpegCardUi();
        CoreCtrl.RefreshTruehddCardUi();
        CoreCtrl.RefreshSettingsUpdateUi();
        RefreshSettingsCategorySubtitles();
        if (ui.Settings.Neural.NeuralProSection != null && !ui.Settings.Neural.IsNeuralProExpanded) {
            ui.Settings.Neural.NeuralProSection.Visibility = SearchAndPro.IsSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        }
        RefreshSettingsHubVisibility();
        ui.Sound.Hub.RefreshSoundHubCardsUi();
        ui.Sound.XRay.Refresh3DStageProVisibility();
        return page;
    }

    public bool HasSettingsInternalBackStep() =>
        !string.IsNullOrWhiteSpace(SearchAndPro.SettingsSearchQuery) || activeSettingsCategory >= 0;

    public bool TryHandleSettingsBackStep() {
        if (!string.IsNullOrWhiteSpace(SearchAndPro.SettingsSearchQuery)) {
            SearchAndPro.ClearSettingsSearch();
            return true;
        }
        if (activeSettingsCategory >= 0) {
            OpenSettingsCategory(-1);
            return true;
        }
        return false;
    }

    public void JumpToSettingsCategory(int catIndex) => SwitchToSettingsCategory(catIndex);

    public void SwitchToSettingsCategory(int catIndex) {
        int clamped = Math.Clamp(catIndex, -1, 5);
        if (clamped >= 4) {
            ui.Sound.Hub.ShowAppSettingsSheet(openDeveloperSubPage: clamped == 5 && ui.Sound.Hub.IsDeveloperSubPageEnabled);
            return;
        }
        ui.Shell.Navigation.SwitchTab(1);
        SearchAndPro.ClearSettingsSearch();
        OpenSettingsCategory(clamped);
    }

    public void OpenSettingsCategory(int catIndex) {
        activeSettingsCategory = Math.Clamp(catIndex, -1, 5);
        RefreshSettingsCategorySubtitles();
        if (ui.Settings.Neural.NeuralProSection != null && !ui.Settings.Neural.IsNeuralProExpanded) {
            ui.Settings.Neural.NeuralProSection.Visibility = SearchAndPro.IsSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        }
        RefreshSettingsHubVisibility();
        ui.Sound.Hub.RefreshSoundHubCardsUi();
        ui.Sound.XRay.Refresh3DStageProVisibility();
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
    }

    public string GetSettingsCategoryTitle(int catIndex) => catIndex switch {
        0 => S["SettingsCatPlaybackTitle"],
        1 => S["SettingsCatHeadphonesTitle"],
        2 => S["SettingsCatAiTitle"],
        3 => S["SettingsCatProAudioTitle"],
        4 => S["SettingsCatEnginesTitle"],
        5 => S["SettingsCatAboutTitle"],
        _ => S["TabSettings"]
    };

    public string BuildSettingsCategoryLiveSubtitle(int catIndex) {
        if (Store == null) {
            return "";
        }
        switch (catIndex) {
            case 0: {
                string upmixTag = Store.CavernizeUpmix
                    ? S["UpmixModeFull3DShort"]
                    : (Store.MatrixUpmixing ? S["UpmixModeSurroundShort"] : S["SignalChainUpmixDirect"]);
                string roomTag = $"{Store.RoomSizeX:0.#}×{Store.RoomSizeY:0.#}×{Store.RoomSizeZ:0.#}m";
                string loudTag = Store.Iso226Enabled
                    ? "ISO 226"
                    : (Store.LoudnessNormModeIndex > 0 ? "BS.1770" : $"TP {Store.ResolveTruePeakCeilingDbtp():0.#} dB");
                return $"{upmixTag} · {roomTag} · {loudTag}";
            }
            case 1: {
                string hrirTitle = BinauralProfileService.GetActiveDisplayTitle(Store, S);
                string eqTag = Store.AutoEqEnabled && !string.IsNullOrWhiteSpace(Store.AutoEqProfileName)
                    ? Store.AutoEqProfileName
                    : S["StatusOffTag"];
                string extTag = Store.IsmRoomEnabled ? "ISM" : (Store.BiometricItdEnabled ? "Bio-ITD" : "HRIR");
                return $"{hrirTitle} · AutoEq: {eqTag} · {extTag}";
            }
            case 2: {
                EnsureOnnxModelCacheWarmedHook();
                int modelCount = OnnxRuntimeInstallerService.GetCachedInstalledModelCount(ui.Activity);
                bool installed = OnnxRuntimeInstallerService.IsRuntimeInstalledCached(ui.Activity);
                string ep = ui.PlayerEngine?.NeuralDiagnostics.ActiveProviderName ?? (installed ? "CPU (ARM64 KleidiAI)" : "Not Installed");
                string restTag = Store.LgsrEnabled
                    ? "LGSR"
                    : (Store.SpatialKaraokeEnabled ? "Karaoke" : $"{Store.NeuralTrackCacheMaxMb} MB");
                return string.Format(S["SettingsCatAiLiveSubFmt"], ep, modelCount, restTag);
            }
            case 3: {
                string latPart = Store.ProAudioEnabled
                    ? S["ProAudioEnableTitle"]
                    : (Store.LowLatencyAudio ? S["AudioOutputLowLatTag"] : S["AudioOutputBalancedTag"]);
                string htPart = Store.HeadTrackingEnabled ? S["HeadTrackingEnableTitle"] : S["HeadTrackingStatusIdle"];
                string micPart = Store.LiveMicEnabled ? S["ProAudioLiveMicTitle"] : S["ProAudioMicOff"];
                return $"{latPart} · {htPart} · {micPart}";
            }
            case 4: {
                EnsureOnnxModelCacheWarmedHook();
                bool ffOk = ui.Ffmpeg?.Found == true || !string.IsNullOrEmpty(FFmpegInstallerService.ResolveExistingFFmpegPath(ui.Activity, Store));
                bool thdOk = !string.IsNullOrEmpty(TruehddInstallerService.ResolveExistingTruehddPath(ui.Activity, Store));
                bool onnxOk = OnnxRuntimeInstallerService.IsRuntimeInstalledCached(ui.Activity);
                return string.Format(
                    S["SettingsCatEnginesLiveSubFmt"],
                    ffOk ? "FFmpeg ✓" : "FFmpeg —",
                    thdOk ? "TrueHD ✓" : "TrueHD —",
                    onnxOk ? "ONNX ✓" : "ONNX —");
            }
            case 5: {
                (string verName, _) = AppUpdateService.GetInstalledVersion(ui.Activity);
                double kb = AppLogger.GetLogSizeBytes() / 1024.0;
                string langTag = string.IsNullOrEmpty(Store.LanguageCode) ? S["LangAutoSystem"] : Store.LanguageCode;
                return $"v{verName} · {langTag} · {kb:0.0} KB";
            }
            default:
                return "";
        }
    }

    public void RefreshSettingsCategorySubtitles() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        for (int i = 0; i < settingsCatSubtitleViews.Length; i++) {
            TextView tv = settingsCatSubtitleViews[i];
            if (tv != null) {
                tv.Text = BuildSettingsCategoryLiveSubtitle(i);
            }
        }
        if (activeSettingsCategory >= 0 && activeSettingsCategory < 6 && string.IsNullOrWhiteSpace(SearchAndPro.SettingsSearchQuery)) {
            if (settingsCategoryHeaderTitle != null) {
                settingsCategoryHeaderTitle.Text = GetSettingsCategoryTitle(activeSettingsCategory);
            }
            if (settingsCategoryHeaderSub != null) {
                settingsCategoryHeaderSub.Text = BuildSettingsCategoryLiveSubtitle(activeSettingsCategory);
            }
        }
    }

    public void RefreshSettingsHubVisibility() {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        string query = SearchAndPro.SettingsSearchQuery;
        bool isPro = SearchAndPro.IsSettingsProMode;
        bool isSearching = !string.IsNullOrWhiteSpace(query);
        bool inHubHome = !isSearching && activeSettingsCategory < 0;

        if (settingsHubTilesContainer != null) {
            settingsHubTilesContainer.Visibility = inHubHome ? ViewStates.Visible : ViewStates.Gone;
        }
        if (settingsCategoryHeaderBar != null) {
            settingsCategoryHeaderBar.Visibility = inHubHome ? ViewStates.Gone : ViewStates.Visible;
        }
        if (settingsCardsContainer != null) {
            settingsCardsContainer.Visibility = inHubHome ? ViewStates.Gone : ViewStates.Visible;
        }
        if (inHubHome) {
            return;
        }

        int visibleCount = 0;
        int hiddenProCount = 0;
        for (int i = 0; i < settingsCardsRegistry.Count; i++) {
            CavernizeAndroid.Ui.SettingsCardEntry entry = settingsCardsRegistry[i];
            if (entry?.Card == null) {
                continue;
            }
            bool show;
            if (isSearching) {
                show = SettingsSearchAndProController.MatchesSettingsSearch(entry, query);
                if (show && entry.CategoryIndex == 4 && entry.IsProOnly && CoreCtrl.AdvContentContainer != null && !CoreCtrl.IsAdvancedExpanded) {
                    CoreCtrl.IsAdvancedExpanded = true;
                    CoreCtrl.AdvContentContainer.Visibility = ViewStates.Visible;
                    if (CoreCtrl.AdvChevron != null) {
                        CoreCtrl.AdvChevron.IconType = OneUiIconType.ChevronUp;
                    }
                }
            } else {
                bool isSpeakerRoute = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute();
                bool inCat = entry.CategoryIndex == activeSettingsCategory;
                if (inCat && entry.IsProOnly && !isPro) {
                    show = false;
                    hiddenProCount++;
                } else if (inCat && ((entry.Card == ui.SettingsRefs.slot5bCardRef && isSpeakerRoute) || (entry.Card == ui.SettingsRefs.xtcCardRef && !isSpeakerRoute))) {
                    show = false;
                } else {
                    show = inCat;
                }
            }
            entry.Card.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            if (show) {
                visibleCount++;
            }
        }

        if (settingsNeuralPrereqCard != null) {
            bool showNeuralPrereq = !isSearching &&
                                    activeSettingsCategory == 2 &&
                                    OnnxRuntimeInstallerService.GetCachedInstalledModelCount(ui.Activity) == 0;
            settingsNeuralPrereqCard.Visibility = showNeuralPrereq ? ViewStates.Visible : ViewStates.Gone;
        }
        if (settingsUsbPrereqCard != null) {
            UsbProAudioDeviceSnapshot usbSnap = ui.UsbProAudioManager?.CurrentSnapshot;
            bool showUsbPrereq = !isSearching &&
                                 activeSettingsCategory == 3 &&
                                 (usbSnap == null || !usbSnap.IsAttached);
            settingsUsbPrereqCard.Visibility = showUsbPrereq ? ViewStates.Visible : ViewStates.Gone;
        }
        if (SearchAndPro.SettingsProHiddenCard != null) {
            SearchAndPro.SettingsProHiddenCard.Visibility = (!isSearching && hiddenProCount > 0) ? ViewStates.Visible : ViewStates.Gone;
        }
        if (SearchAndPro.SettingsSearchEmptyCard != null) {
            SearchAndPro.SettingsSearchEmptyCard.Visibility = (isSearching && visibleCount == 0) ? ViewStates.Visible : ViewStates.Gone;
        }

        if (isSearching) {
            if (settingsCategoryHeaderTitle != null) {
                settingsCategoryHeaderTitle.Text = string.Format(S["SettingsSearchResultsTitleFmt"], visibleCount);
            }
            if (settingsCategoryHeaderSub != null) {
                settingsCategoryHeaderSub.Text = string.Format(S["SettingsSearchResultsSubFmt"], query);
            }
        } else if (activeSettingsCategory >= 0 && activeSettingsCategory < 6) {
            if (settingsCategoryHeaderTitle != null) {
                settingsCategoryHeaderTitle.Text = GetSettingsCategoryTitle(activeSettingsCategory);
            }
            if (settingsCategoryHeaderSub != null) {
                settingsCategoryHeaderSub.Text = BuildSettingsCategoryLiveSubtitle(activeSettingsCategory);
            }
        }
    }
}
