using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages the Settings search bar, keyword/view-tree filtering, empty-state cards,
/// and Essential vs. Pro Lab mode toggling and persistence.
/// </summary>
public sealed class SettingsSearchAndProController {
    readonly MainUiContext ui;

    internal EditText settingsSearchInput;
    internal FrameLayout settingsSearchClearBtn;
    internal Button settingsModeToggleBtn;
    internal LinearLayout settingsProHiddenCard, settingsSearchEmptyCard;
    internal string settingsSearchQuery = "";
    internal bool isSettingsProMode = true;
    internal bool suppressSettingsSearchTextChanged;

    /// <summary>Initializes a new <see cref="SettingsSearchAndProController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsSearchAndProController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;

    SettingsHubNavigationController HubNav =>
        ui.Controllers.GetOrCreate(() => new SettingsHubNavigationController(ui));

    public EditText SettingsSearchInput {
        get => settingsSearchInput;
        set => settingsSearchInput = value;
    }

    public FrameLayout SettingsSearchClearBtn {
        get => settingsSearchClearBtn;
        set => settingsSearchClearBtn = value;
    }

    public LinearLayout SettingsProHiddenCard => settingsProHiddenCard;
    public LinearLayout SettingsSearchEmptyCard => settingsSearchEmptyCard;

    public string SettingsSearchQuery {
        get => settingsSearchQuery;
        set => settingsSearchQuery = value;
    }

    public bool IsSettingsProMode {
        get => isSettingsProMode;
        set => isSettingsProMode = value;
    }

    public bool SuppressSettingsSearchTextChanged {
        get => suppressSettingsSearchTextChanged;
        set => suppressSettingsSearchTextChanged = value;
    }

    public void ResetBuildState(bool initialProMode) {
        isSettingsProMode = initialProMode;
        settingsSearchQuery = "";
    }

    public LinearLayout BuildTopSearchAndProRow() {
        LinearLayout topRow = ui.Shell.Helpers.HRow();
        topRow.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(10));

        LinearLayout searchPill = ui.Shell.Helpers.HRow();
        searchPill.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6));
        searchPill.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceElevated, 999f);
        OneUiIconView srchIco = new(ui.Activity, OneUiIconType.Search, OneUiTheme.TextMuted);

        settingsSearchInput = new EditText(ui.Activity) {
            Hint = S["SettingsSearchHint"],
            TextSize = 12.5f,
            ImeOptions = Android.Views.InputMethods.ImeAction.Search
        };
        settingsSearchInput.SetTextColor(ColText);
        settingsSearchInput.SetHintTextColor(ColMuted);
        settingsSearchInput.SetBackgroundColor(Color.Transparent);
        settingsSearchInput.SetSingleLine(true);
        settingsSearchInput.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2));

        settingsSearchClearBtn = new FrameLayout(ui.Activity) {
            Visibility = ViewStates.Gone,
            ContentDescription = S["LibClearSearchDesc"]
        };
        settingsSearchClearBtn.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(36, 255, 255, 255), 99f);
        OneUiTheme.AttachRecoil(settingsSearchClearBtn, 0.88f);
        settingsSearchClearBtn.AddView(new CavernizeAndroid.Ui.Music.SearchClearIconView(ui.Activity, OneUiTheme.TextMuted),
            new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(12)) { Gravity = GravityFlags.Center });
        settingsSearchClearBtn.Click += (_, _) => ClearSettingsSearch();

        settingsSearchInput.TextChanged += (_, _) => {
            if (!ui.IsUiAlive || suppressSettingsSearchTextChanged) {
                return;
            }
            string raw = settingsSearchInput.Text?.Trim() ?? "";
            if (settingsSearchClearBtn != null) {
                settingsSearchClearBtn.Visibility = string.IsNullOrEmpty(raw) ? ViewStates.Gone : ViewStates.Visible;
            }
            if (string.Equals(raw, settingsSearchQuery, StringComparison.Ordinal)) {
                return;
            }
            settingsSearchQuery = raw;
            if (ui.Settings.Neural is { } neural && neural.NeuralProSection != null && !neural.IsNeuralProExpanded) {
                neural.NeuralProSection.Visibility = isSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
            }
            HubNav?.RefreshSettingsHubVisibility();
            ui.Sound.Hub?.RefreshSoundHubCardsUi();
            ui.Sound.XRay?.Refresh3DStageProVisibility();
            ui.Shell.InsetsBack?.SyncPredictiveBackRegistration();
        };

        searchPill.AddView(srchIco, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        searchPill.AddView(settingsSearchInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });
        searchPill.AddView(settingsSearchClearBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        topRow.AddView(searchPill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

        settingsModeToggleBtn = ui.Shell.Helpers.PillButton(
            isSettingsProMode ? S["SettingsModeProChip"] : S["SettingsModeEssentialChip"],
            () => SetSettingsProMode(!isSettingsProMode),
            active: isSettingsProMode);
        settingsModeToggleBtn.TextSize = 12.5f;
        settingsModeToggleBtn.SetMinimumWidth(ui.Shell.Helpers.Dp(72));
        settingsModeToggleBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
        settingsModeToggleBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8));
        topRow.AddView(settingsModeToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        return topRow;
    }

    public void AppendEmptyStateCards(LinearLayout settingsCardsContainer) {
        settingsProHiddenCard = OneUiComponents.CreateEmptyPrereqCard(
            ui.Activity,
            S["SettingsProHiddenTitle"],
            S["SettingsProHiddenSub"],
            S["SettingsSwitchToProCta"],
            () => SetSettingsProMode(true));
        settingsCardsContainer.AddView(settingsProHiddenCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });

        settingsSearchEmptyCard = OneUiComponents.CreateEmptyPrereqCard(
            ui.Activity,
            S["SettingsSearchEmptyTitle"],
            S["SettingsSearchEmptySub"],
            S["SettingsClearSearchCta"],
            ClearSettingsSearch);
        settingsCardsContainer.AddView(settingsSearchEmptyCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });
    }

    public void ClearSettingsSearch() {
        if (!ui.IsUiAlive) {
            return;
        }
        settingsSearchQuery = "";
        if (settingsSearchInput != null && !string.IsNullOrEmpty(settingsSearchInput.Text)) {
            suppressSettingsSearchTextChanged = true;
            try {
                settingsSearchInput.Text = "";
            } finally {
                suppressSettingsSearchTextChanged = false;
            }
        }
        if (settingsSearchClearBtn != null) {
            settingsSearchClearBtn.Visibility = ViewStates.Gone;
        }
        if (ui.Settings.Neural is { } neural && neural.NeuralProSection != null && !neural.IsNeuralProExpanded) {
            neural.NeuralProSection.Visibility = isSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        }
        HubNav?.RefreshSettingsHubVisibility();
        ui.Sound.Hub?.RefreshSoundHubCardsUi();
        ui.Sound.XRay?.Refresh3DStageProVisibility();
        ui.Shell.InsetsBack?.SyncPredictiveBackRegistration();
    }

    public void SetSettingsProMode(bool proMode) => ApplySettingsProMode(proMode, persistPreference: true);

    public void SetSettingsProModeForAudit(bool proMode) => ApplySettingsProMode(proMode, persistPreference: false);

    public void ApplySettingsProMode(bool proMode, bool persistPreference, bool refreshHub = true) {
        if (!ui.IsUiAlive) {
            return;
        }
        isSettingsProMode = proMode;
        if (persistPreference) {
            try {
                ui.Activity.GetSharedPreferences("cavernize_settings", FileCreationMode.Private)?
                    .Edit()?
                    .PutBoolean("settings_pro_mode", proMode)?
                    .Apply();
            } catch { }
        }
        if (settingsModeToggleBtn != null) {
            settingsModeToggleBtn.Text = isSettingsProMode ? S["SettingsModeProChip"] : S["SettingsModeEssentialChip"];
            settingsModeToggleBtn.Background = isSettingsProMode
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ColAccent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceElevated, OneUiTheme.PillCornerDp);
            settingsModeToggleBtn.SetTextColor(isSettingsProMode ? OneUiTheme.OnPrimary : ColText);
        }
        if (HubNav?.SettingsCategoryStatusChip is { } categoryChip) {
            OneUiComponents.UpdateStatusChip(
                ui.Activity,
                categoryChip,
                isSettingsProMode ? S["SettingsModeProChip"] : S["SettingsModeEssentialChip"],
                isSettingsProMode ? OneUiTheme.Primary : OneUiTheme.IconSystemInfo);
        }
        if (ui.Settings.Neural is { } neural && neural.NeuralProSection != null && !neural.IsNeuralProExpanded) {
            neural.NeuralProSection.Visibility = isSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        }
        if (refreshHub) {
            HubNav?.RefreshSettingsHubVisibility();
            ui.Sound.Hub?.RefreshSoundHubCardsUi();
            ui.Sound.XRay?.Refresh3DStageProVisibility();
        }
    }

    public static void CollectViewText(View v, System.Text.StringBuilder sb) {
        if (v == null) {
            return;
        }
        if (v is TextView tv && !string.IsNullOrWhiteSpace(tv.Text)) {
            sb.Append(tv.Text).Append(' ');
        } else if (v is ViewGroup vg) {
            int count = vg.ChildCount;
            for (int i = 0; i < count; i++) {
                CollectViewText(vg.GetChildAt(i), sb);
            }
        }
    }

    public static bool MatchesSettingsSearch(CavernizeAndroid.Ui.SettingsCardEntry entry, string query) {
        if (entry?.Card == null || string.IsNullOrWhiteSpace(query)) {
            return true;
        }
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) {
            return true;
        }
        System.Text.StringBuilder sb = new(256);
        if (!string.IsNullOrEmpty(entry.ExtraKeywords)) {
            sb.Append(entry.ExtraKeywords).Append(' ');
        }
        CollectViewText(entry.Card, sb);
        string haystack = sb.ToString();
        for (int i = 0; i < tokens.Length; i++) {
            if (haystack.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) < 0) {
                return false;
            }
        }
        return true;
    }
}
