using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern.Filters;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.Spatial.Adapters;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages AutoEq Neutral Headphone Engine controls, target curve descriptions,
/// catalog search modal, custom parametric EQ import, and license credits.
/// </summary>
public sealed class SettingsAutoEqBinauralController {
    internal static readonly AutoEqNeutralTarget[] AutoEqTargetUiOrder = [
        AutoEqNeutralTarget.NativeAutoEqProfile,
        AutoEqNeutralTarget.Bk5128Jm1Neutral,
        AutoEqNeutralTarget.HarmanNeutralNoBass,
        AutoEqNeutralTarget.DiffuseFieldNeutral,
        AutoEqNeutralTarget.Bk5128DiffuseField
    ];

    readonly MainUiContext ui;

    LinearLayout autoEqDetailsSection;
    TextView autoEqTargetDescText;

    /// <summary>Initializes a new <see cref="SettingsAutoEqBinauralController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsAutoEqBinauralController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AudioDeviceProfileManager audioDeviceProfileManager => ui.AudioDeviceProfileManager;
    AndroidStrings S => ui.S;

    /// <summary>Maps stored target enum index to selector UI index.</summary>
    public static int AutoEqTargetToUiIndex(int targetIndex) {
        AutoEqNeutralTarget target = (AutoEqNeutralTarget)Math.Clamp(
            targetIndex,
            (int)AutoEqNeutralTarget.DiffuseFieldNeutral,
            (int)AutoEqNeutralTarget.NativeAutoEqProfile);
        int idx = Array.IndexOf(AutoEqTargetUiOrder, target);
        return idx >= 0 ? idx : 0;
    }

    /// <summary>Maps selector UI index back to stored target enum index.</summary>
    public static int AutoEqUiIndexToTargetIndex(int uiIndex) =>
        (int)AutoEqTargetUiOrder[Math.Clamp(uiIndex, 0, AutoEqTargetUiOrder.Length - 1)];

    /// <summary>Updates the AutoEq target curve description text and color.</summary>
    public void UpdateAutoEqTargetDescriptionText() {
        if (autoEqTargetDescText == null) {
            return;
        }
        AutoEqNeutralTarget target = (AutoEqNeutralTarget)Math.Clamp(
            store.AutoEqTargetIndex,
            (int)AutoEqNeutralTarget.DiffuseFieldNeutral,
            (int)AutoEqNeutralTarget.NativeAutoEqProfile);
        (string key, Color color) = target switch {
            AutoEqNeutralTarget.NativeAutoEqProfile => ("AutoEqTargetDescNative", OneUiTheme.TextMuted),
            AutoEqNeutralTarget.Bk5128Jm1Neutral => ("AutoEqTargetDescJm1", OneUiTheme.TextMuted),
            AutoEqNeutralTarget.HarmanNeutralNoBass => ("AutoEqTargetDescLightBass", OneUiTheme.TextMuted),
            AutoEqNeutralTarget.DiffuseFieldNeutral => ("AutoEqTargetDescDfNeutral", OneUiTheme.FunctionalAmber),
            AutoEqNeutralTarget.Bk5128DiffuseField => ("AutoEqTargetDescBk5128Df", OneUiTheme.FunctionalAmber),
            _ => ("AutoEqTargetDescNative", OneUiTheme.TextMuted)
        };
        string next = S[key];
        if (!string.Equals(autoEqTargetDescText.Text, next, StringComparison.Ordinal)) {
            autoEqTargetDescText.Text = next;
        }
        autoEqTargetDescText.SetTextColor(color);
    }

    /// <summary>Builds Slot 6A AutoEq controls inside <paramref name="headphoneOnlyCalibGroup"/>.</summary>
    public void BuildAutoEqSection(LinearLayout headphoneOnlyCalibGroup) {
        // 3B. Slot 6A: AutoEq Neutral Headphone Engine & Auto-Profile per Device
        ui.SettingsRefs.autoEqEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(headphoneOnlyCalibGroup, S["AutoEqEnableTitle"], store.AutoEqEnabled, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.AutoEqEnabled = v;
            ApplyAutoEqRespectingRoute();
            audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
            RefreshAutoEqUi();
        }, helpBody: S["TipAutoEq"]);

        autoEqDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.AutoEqEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        LinearLayout autoEqRow = ui.Shell.Helpers.HRow();
        autoEqRow.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 18f);
        autoEqRow.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(11));
        OneUiTheme.AttachRecoil(autoEqRow, 0.98f);
        autoEqRow.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Sliders, OneUiTheme.IconAtmosUpmix, 32),
            new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(32), ui.Shell.Helpers.Dp(32)) { RightMargin = ui.Shell.Helpers.Dp(10) });

        LinearLayout autoEqCol = new(ui.Activity) { Orientation = Orientation.Vertical };
        ui.SettingsRefs.settingsAutoEqTitleText = ui.Shell.Helpers.Label("", 13.2f, ui.ColText);
        ui.SettingsRefs.settingsAutoEqTitleText.SetIncludeFontPadding(false);
        ui.SettingsRefs.settingsAutoEqTitleText.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        ui.SettingsRefs.settingsAutoEqTitleText.SetSingleLine(true);
        ui.SettingsRefs.settingsAutoEqTitleText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        ui.SettingsRefs.settingsAutoEqSubText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        ui.SettingsRefs.settingsAutoEqSubText.SetSingleLine(true);
        ui.SettingsRefs.settingsAutoEqSubText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        autoEqCol.AddView(ui.SettingsRefs.settingsAutoEqTitleText);
        autoEqCol.AddView(ui.SettingsRefs.settingsAutoEqSubText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
        autoEqRow.AddView(autoEqCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        autoEqRow.AddView(new OneUiIconView(ui.Activity, OneUiIconType.ChevronDown, OneUiTheme.TextSub), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
        autoEqRow.Click += (_, _) => ShowAutoEqProfileSelectorDialog();
        autoEqDetailsSection.AddView(autoEqRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.SettingsRefs.autoEqTargetSelector = new OneUiInlineSelector(ui.Activity, S["AutoEqTargetTitle"]);
        string[] targetNames = [
            S["AutoEqTargetNative"],
            S["AutoEqTargetBk5128Jm1"],
            S["AutoEqTargetHarmanNoBass"],
            S["AutoEqTargetDfNeutral"],
            S["AutoEqTargetBk5128Df"]
        ];
        ui.SettingsRefs.autoEqTargetSelector.SetItems(targetNames, AutoEqTargetToUiIndex(store.AutoEqTargetIndex));
        ui.SettingsRefs.autoEqTargetSelector.SelectionChanged += pos => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.AutoEqTargetIndex = AutoEqUiIndexToTargetIndex(pos);
            ApplyAutoEqRespectingRoute();
            audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
            RefreshAutoEqUi();
        };
        autoEqDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.autoEqTargetSelector, S["AutoEqTargetTitle"], S["TipAutoEqTarget"], bottomMarginDp: 2));

        autoEqTargetDescText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextMuted);
        autoEqTargetDescText.SetMaxLines(2);
        autoEqTargetDescText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        autoEqDetailsSection.AddView(autoEqTargetDescText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(1),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });
        UpdateAutoEqTargetDescriptionText();

        ui.SettingsRefs.autoEqDoubleEqGuardSwitch = ui.Sound.PlayerTab.AddSwitchRow(autoEqDetailsSection, S["AutoEqDoubleEqGuardTitle"], store.AutoEqDoubleEqGuard, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.AutoEqDoubleEqGuard = v;
            ApplyAutoEqRespectingRoute();
            RefreshAutoEqUi();
        }, helpBody: S["TipAutoEqDoubleEqGuard"]);
        ui.Shell.Helpers.AddDivider(autoEqDetailsSection);

        ui.SettingsRefs.autoEqAutoSwitchDeviceSwitch = ui.Sound.PlayerTab.AddSwitchRow(autoEqDetailsSection, S["AutoEqAutoDeviceTitle"], store.AutoEqAutoSwitchByDevice, v => {
            if (ui.Shell.SpatialCoord.IsCoordinatorUpdating) return;
            store.AutoEqAutoSwitchByDevice = v;
            if (v) {
                audioDeviceProfileManager?.RefreshActiveDevice(applyAutoSwitch: true);
            }
            RefreshAutoEqUi();
        }, helpBody: S["TipAutoEqAutoDevice"]);

        LinearLayout autoEqActionsRow = ui.Shell.Helpers.HRow();
        Button importAutoEqBtn = ui.Shell.Helpers.PillButton(S["AutoEqImportBtn"], LaunchCustomAutoEqImporter);
        Button creditsAutoEqBtn = ui.Shell.Helpers.PillButton(S["AutoEqCreditsBtn"], ShowAutoEqLicenseCreditsDialog);
        autoEqActionsRow.AddView(importAutoEqBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        autoEqActionsRow.AddView(creditsAutoEqBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        autoEqDetailsSection.AddView(autoEqActionsRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(10) });
        headphoneOnlyCalibGroup.AddView(autoEqDetailsSection);
    }

    /// <summary>Synchronizes AutoEq widgets, device labels, and active filter diagnostics.</summary>
    public void RefreshAutoEqUi() {
        if (autoEqDetailsSection != null && store != null) {
            autoEqDetailsSection.Visibility = store.AutoEqEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        bool isSpeakerRoute = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute();
        if (ui.SettingsRefs.headphoneCalibBypassHintText != null) {
            ui.SettingsRefs.headphoneCalibBypassHintText.Visibility = isSpeakerRoute ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.SettingsRefs.headphoneOnlyCalibGroup != null) {
            ui.SettingsRefs.headphoneOnlyCalibGroup.Visibility = isSpeakerRoute ? ViewStates.Gone : ViewStates.Visible;
        }
        if (ui.SettingsRefs.autoEqEnabledSwitch != null && ui.SettingsRefs.autoEqEnabledSwitch.Checked != store.AutoEqEnabled) {
            ui.SettingsRefs.autoEqEnabledSwitch.Checked = store.AutoEqEnabled;
        }
        if (ui.SettingsRefs.autoEqDoubleEqGuardSwitch != null && ui.SettingsRefs.autoEqDoubleEqGuardSwitch.Checked != store.AutoEqDoubleEqGuard) {
            ui.SettingsRefs.autoEqDoubleEqGuardSwitch.Checked = store.AutoEqDoubleEqGuard;
        }
        if (ui.SettingsRefs.autoEqAutoSwitchDeviceSwitch != null && ui.SettingsRefs.autoEqAutoSwitchDeviceSwitch.Checked != store.AutoEqAutoSwitchByDevice) {
            ui.SettingsRefs.autoEqAutoSwitchDeviceSwitch.Checked = store.AutoEqAutoSwitchByDevice;
        }
        if (ui.SettingsRefs.autoEqTargetSelector != null) {
            int idx = AutoEqTargetToUiIndex(store.AutoEqTargetIndex);
            if (ui.SettingsRefs.autoEqTargetSelector.SelectedIndex != idx) {
                ui.SettingsRefs.autoEqTargetSelector.SetSelection(idx, notify: false);
            }
        }
        UpdateAutoEqTargetDescriptionText();

        if (ui.SettingsRefs.settingsAutoEqTitleText != null) {
            bool hasProf = !string.IsNullOrWhiteSpace(store.AutoEqProfileName);
            ui.SettingsRefs.settingsAutoEqTitleText.Text = hasProf ? store.AutoEqProfileName : S["AutoEqNoneSelected"];
        }
        AudioDeviceRouteInfo dev = audioDeviceProfileManager?.CurrentDevice;
        if (ui.SettingsRefs.settingsAutoEqSubText != null) {
            AutoEqPostProcessingStage stage = playerEngine?.AutoEqStage;
            if (stage != null && stage.IsEnabled) {
                string guardTag = stage.DoubleEqGuardActive ? $" • {S["AutoEqGuardEngagedTag"]}" : string.Empty;
                ui.SettingsRefs.settingsAutoEqSubText.Text = string.Format(
                    S["AutoEqActiveSummary"],
                    stage.ActiveSectionCount,
                    stage.EffectivePreampDb,
                    guardTag);
            } else if (store.AutoEqEnabled && dev != null && !dev.IsHeadphoneRoute) {
                ui.SettingsRefs.settingsAutoEqSubText.Text = string.Format(S["AutoEqBypassedSpeakerSub"], dev.DisplayName);
            } else {
                int total = AutoEqService.CachedCatalogCount;
                ui.SettingsRefs.settingsAutoEqSubText.Text = string.Format(S["AutoEqCatalogCountSub"], total);
            }
        }
        if (ui.SettingsRefs.settingsAudioDeviceText != null) {
            string devLabel = dev != null ? dev.DisplayName : S["AutoEqUnknownDevice"];
            ui.SettingsRefs.settingsAudioDeviceText.Text = string.Format(S["AutoEqDetectedDevice"], devLabel);
        }
    }

    /// <summary>Applies saved AutoEq settings while respecting active speaker/headphone routing.</summary>
    public void ApplyAutoEqRespectingRoute() {
        AutoEqService.ApplySavedToEngine(ui.Activity, store, playerEngine);
        if (audioDeviceProfileManager?.CurrentDevice is { IsHeadphoneRoute: false } speaker &&
            store.FindDeviceProfile(speaker.DeviceKey) == null) {
            audioDeviceProfileManager.RefreshActiveDevice(applyAutoSwitch: false);
        }
    }

    /// <summary>Opens the file picker to import a custom AutoEq parametric EQ text file.</summary>
    public void LaunchCustomAutoEqImporter() {
        ui.Shell.Explorer.OpenFileWithExplorerForExtensions(
            S["AutoEqImportBtn"],
            [".txt", ".cfg"],
            ImportCustomAutoEqFile,
            CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadAutoEq);
    }

    /// <summary>Imports and applies a custom AutoEq file from <paramref name="path"/>.</summary>
    public void ImportCustomAutoEqFile(string path) {
        if (string.IsNullOrEmpty(path)) {
            return;
        }
        Task.Run(() => {
            bool ok = AutoEqService.ImportCustomEqFile(ui.Activity, store, path, out AutoEqHeadphoneProfile profile, out string err);
            Host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) {
                    return;
                }
                if (ok && profile != null) {
                    AutoEqService.ApplyProfileToEngine(store, playerEngine, profile);
                    audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
                    RefreshAutoEqUi();
                    ui.Shell.Explorer.ShowToast(string.Format(S["AutoEqAppliedToast"], profile.Name));
                } else {
                    ui.Shell.Helpers.ShowError(err ?? S["AutoEqImportFailedFallback"]);
                }
            });
        });
    }

    /// <summary>Displays AutoEq database license credits.</summary>
    public void ShowAutoEqLicenseCreditsDialog() {
        string credits = AutoEqService.ReadLicenseCredits(ui.Activity);
        OneUiModalDialog.Show(
            ui.Activity,
            S["AutoEqCreditsBtn"],
            message: credits,
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["CloseBtn"]);
    }

    /// <summary>Opens the searchable AutoEq headphone profile selector modal.</summary>
    public void ShowAutoEqProfileSelectorDialog() {
        Dialog activeDlg = null;
        bool autoEqDlgClosed = false;
        Handler searchHandler = ui.UiHandler ?? ui.ShellState.uiHandler ?? new Handler(Looper.MainLooper);
        Java.Lang.Runnable searchDebounceRunnable = null;
        LinearLayout root = new(ui.Activity) { Orientation = Orientation.Vertical };

        LinearLayout searchPill = ui.Shell.Helpers.HRow();
        searchPill.BaselineAligned = false;
        searchPill.SetGravity(GravityFlags.CenterVertical);
        searchPill.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
        searchPill.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(4));

        OneUiIconView searchIco = new(ui.Activity, OneUiIconType.Search, OneUiTheme.TextMuted);
        searchPill.AddView(searchIco, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)) { RightMargin = ui.Shell.Helpers.Dp(8) });

        EditText searchBox = new(ui.Activity) {
            Hint = S["AutoEqSearchHint"]
        };
        searchBox.SetSingleLine(true);
        searchBox.SetTextColor(ui.ColText);
        searchBox.SetHintTextColor(OneUiTheme.TextMuted);
        searchBox.SetTextSize(Android.Util.ComplexUnitType.Sp, 13.5f);
        searchBox.SetBackgroundColor(Color.Transparent);
        searchBox.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        searchPill.AddView(searchBox, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(4) });

        FrameLayout clearSearchBtn = new(ui.Activity) {
            Visibility = ViewStates.Gone,
            ContentDescription = S["LibClearSearchDesc"]
        };
        clearSearchBtn.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(36, 255, 255, 255), 99f);
        OneUiTheme.AttachRecoil(clearSearchBtn, 0.88f);
        clearSearchBtn.AddView(new CavernizeAndroid.Ui.Music.SearchClearIconView(ui.Activity, OneUiTheme.TextMuted),
            new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(12)) { Gravity = GravityFlags.Center });
        searchPill.AddView(clearSearchBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));

        root.AddView(searchPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        LinearLayout resultsList = new(ui.Activity) { Orientation = Orientation.Vertical };
        root.AddView(resultsList, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        void PopulateResults(string query) {
            resultsList.RemoveAllViews();
            List<AutoEqCatalogEntry> matches = AutoEqService.SearchCatalog(ui.Activity, query, maxResults: 40);
            if (matches.Count == 0) {
                TextView emptyTv = ui.Shell.Helpers.Label(S["AutoEqNoResults"], 12.2f, OneUiTheme.TextMuted);
                emptyTv.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10));
                resultsList.AddView(emptyTv);
                return;
            }

            string curId = store.AutoEqProfileId;
            for (int i = 0; i < matches.Count; i++) {
                AutoEqCatalogEntry entry = matches[i];
                bool isSel = store.AutoEqEnabled && string.Equals(curId, entry.Id, StringComparison.OrdinalIgnoreCase);

                LinearLayout row = ui.Shell.Helpers.HRow();
                row.Background = isSel
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 82), 16f, OneUiTheme.PrimaryHigh, 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
                row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                OneUiTheme.AttachRecoil(row, 0.985f);

                LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                TextView titleTv = ui.Shell.Helpers.Label(entry.Name, 13f, isSel ? ui.ColText : OneUiTheme.TextPrimary);
                titleTv.SetIncludeFontPadding(false);
                titleTv.Typeface = isSel ? OneUiTheme.GetAppleFontBold(ui.Activity) : OneUiTheme.GetAppleFontMedium(ui.Activity);
                titleTv.SetSingleLine(true);
                titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;

                string offlineTag = entry.IsBundledOffline ? S["AutoEqOfflineTag"] : S["AutoEqOnlineTag"];
                TextView subTv = ui.Shell.Helpers.Label($"{entry.MeasurementRig} • {offlineTag}", 11f, isSel ? OneUiTheme.TextSecondary : OneUiTheme.TextMuted);
                subTv.SetSingleLine(true);
                subTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;

                col.AddView(titleTv);
                col.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
                row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                if (isSel) {
                    row.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Check, OneUiTheme.PrimaryHigh), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
                }

                AutoEqCatalogEntry chosen = entry;
                row.Click += (_, _) => {
                    activeDlg?.Dismiss();
                    ApplyAutoEqCatalogEntryAsync(chosen);
                };
                resultsList.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            }
        }

        PopulateResults(string.Empty);
        clearSearchBtn.Click += (_, _) => {
            if (searchDebounceRunnable != null) {
                searchHandler.RemoveCallbacks(searchDebounceRunnable);
                searchDebounceRunnable = null;
            }
            searchBox.Text = string.Empty;
            clearSearchBtn.Visibility = ViewStates.Gone;
            PopulateResults(string.Empty);
        };
        searchBox.TextChanged += (_, _) => {
            string query = searchBox.Text ?? string.Empty;
            clearSearchBtn.Visibility = string.IsNullOrEmpty(query) ? ViewStates.Gone : ViewStates.Visible;
            if (searchDebounceRunnable != null) {
                searchHandler.RemoveCallbacks(searchDebounceRunnable);
            }
            searchDebounceRunnable = new Java.Lang.Runnable(() => {
                if (!ui.ShellState.uiDestroyed && !autoEqDlgClosed) {
                    PopulateResults(query);
                }
            });
            searchHandler.PostDelayed(searchDebounceRunnable, 180);
        };

        LinearLayout footerRow = ui.Shell.Helpers.HRow();
        footerRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
        Button clearBtn = ui.Shell.Helpers.PillButton(S["AutoEqClearBtn"], () => {
            activeDlg?.Dismiss();
            store.AutoEqEnabled = false;
            store.AutoEqProfileId = string.Empty;
            store.AutoEqProfileName = string.Empty;
            AutoEqService.ApplyProfileToEngine(store, playerEngine, null);
            audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
            RefreshAutoEqUi();
        });
        Button importBtn = ui.Shell.Helpers.PillButton(S["AutoEqImportBtn"], () => {
            activeDlg?.Dismiss();
            LaunchCustomAutoEqImporter();
        });
        footerRow.AddView(clearBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        footerRow.AddView(importBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f));
        root.AddView(footerRow);

        activeDlg = OneUiModalDialog.Show(
            ui.Activity,
            S["AutoEqModalTitle"],
            customContent: root,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["CloseBtn"],
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["AutoEqHelpTitle"], S["AutoEqHelpBody"], OneUiIconType.Sliders),
            helpContentDesc: S["AutoEqHelpTitle"]);
        if (activeDlg != null) {
            activeDlg.DismissEvent += (_, _) => {
                autoEqDlgClosed = true;
                if (searchDebounceRunnable != null) {
                    searchHandler.RemoveCallbacks(searchDebounceRunnable);
                    searchDebounceRunnable = null;
                }
            };
        }
    }

    /// <summary>Resolves and applies the selected AutoEq catalog entry asynchronously.</summary>
    public void ApplyAutoEqCatalogEntryAsync(AutoEqCatalogEntry entry) {
        if (entry == null) {
            return;
        }
        if (!entry.IsBundledOffline) {
            ui.Shell.Explorer.ShowToast(string.Format(S["AutoEqDownloadingToast"], entry.Name));
        }
        Task.Run(async () => {
            try {
                AutoEqHeadphoneProfile profile = await AutoEqService.ResolveProfileAsync(ui.Activity, store, entry.Id).ConfigureAwait(false);
                Host.RunOnUiThread(() => {
                    if (ui.ShellState.uiDestroyed) {
                        return;
                    }
                    if (profile != null && profile.Bands.Length > 0) {
                        store.AutoEqProfileId = profile.Id;
                        store.AutoEqProfileName = profile.Name;
                        store.AutoEqEnabled = true;
                        AutoEqService.ApplyProfileToEngine(store, playerEngine, profile);
                        audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
                        RefreshAutoEqUi();
                        ui.Shell.Explorer.ShowToast(string.Format(S["AutoEqAppliedToast"], profile.Name));
                    } else {
                        ui.Shell.Helpers.ShowError(S["AutoEqDownloadFail"]);
                    }
                });
            } catch (Exception ex) {
                AppLogger.Error($"ApplyAutoEqCatalogEntryAsync({entry.Id})", ex);
                Host.RunOnUiThread(() => {
                    if (!ui.ShellState.uiDestroyed) {
                        ui.Shell.Helpers.ShowError($"{S["AutoEqDownloadFail"]}\n{ex.Message}");
                    }
                });
            }
        });
    }
}
