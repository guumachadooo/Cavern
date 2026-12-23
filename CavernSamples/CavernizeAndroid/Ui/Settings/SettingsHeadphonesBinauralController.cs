using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Binaural HRIR/BRIR profile selection, custom SOFA/WAV import,
/// minimum-phase toggling, and license credits display.
/// </summary>
public sealed class SettingsHeadphonesBinauralController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsHeadphonesBinauralController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsHeadphonesBinauralController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AudioDeviceProfileManager audioDeviceProfileManager => ui.AudioDeviceProfileManager;
    AndroidStrings S => ui.S;

    SettingsSpatialController Spatial =>
        ui.Controllers.GetOrCreate(() => new SettingsSpatialController(ui));

    /// <summary>Synchronizes Binaural profile labels and speaker-route visibility.</summary>
    public void RefreshBinauralProfileUi() {
        bool isSpeakerRoute = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute();
        if (ui.SettingsRefs.headphoneCalibBypassHintText != null) {
            ui.SettingsRefs.headphoneCalibBypassHintText.Visibility = isSpeakerRoute ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.SettingsRefs.headphoneOnlyCalibGroup != null) {
            ui.SettingsRefs.headphoneOnlyCalibGroup.Visibility = isSpeakerRoute ? ViewStates.Gone : ViewStates.Visible;
        }
        string activeId = BinauralProfileService.GetEffectiveProfileId(store);
        BinauralProfileInfo info = BinauralProfileService.FindById(activeId) ?? BinauralProfileService.FindById(BinauralProfileService.DefaultProfileId);
        string title = BinauralProfileService.GetActiveDisplayTitle(store, S);
        string sub = info != null ? S[info.SubtitleKey] : "";
        if (ui.SettingsRefs.settingsBinauralTitleText != null) {
            ui.SettingsRefs.settingsBinauralTitleText.Text = title;
        }
        if (ui.SettingsRefs.settingsBinauralSubText != null) {
            ui.SettingsRefs.settingsBinauralSubText.Text = sub;
        }
        if (ui.Sound.PlayerTab.RoomBinauralProfileText != null) {
            ui.Sound.PlayerTab.RoomBinauralProfileText.Text = title;
        }
        if (!ui.Shell.SpatialCoord.IsCoordinatorUpdating) {
            ui.Sound.PlayerTab.RefreshBentoTilesUi?.Invoke();
        }
    }

    /// <summary>Opens the file picker to import a custom SOFA or WAV HRIR file.</summary>
    public void LaunchCustomHrirImporter() {
        ui.Shell.Explorer.OpenFileWithExplorerForExtensions(
            S["LoadHRIR"],
            [".sofa", ".wav"],
            ImportCustomBinauralFile,
            CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadHrir);
    }

    /// <summary>Imports a custom binaural HRIR/BRIR file from <paramref name="path"/>.</summary>
    public void ImportCustomBinauralFile(string path) {
        if (string.IsNullOrEmpty(path)) {
            return;
        }
        Task.Run(() => {
            playerEngine?.RequestSmoothTransition();
            bool ok = BinauralProfileService.ImportCustomFile(ui.Activity, store, path, out string err);
            Host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) return;
                if (ok) {
                    if (playerEngine != null) {
                        playerEngine.HeadphoneVirtualizer = store.HeadphoneVirtualizer;
                        BinauralProfileService.SyncToSceneHub(playerEngine.SceneHub, store, S);
                    }
                    AutoEqService.SyncBinauralModeToEngine(store, playerEngine);
                    ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
                    audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                        UiStateDomain.SpatialOutput | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
                        immediate: true);
                    ui.Shell.Explorer.ShowToast(string.Format(S["BinauralProfileApplied"], BinauralProfileService.GetActiveDisplayTitle(store, S)));
                } else {
                    ui.Shell.Helpers.ShowError(err ?? S["HrirLoadFailedFallback"]);
                }
            });
        });
    }

    /// <summary>Applies the binaural profile identified by <paramref name="profileId"/> asynchronously.</summary>
    public void ApplyBinauralProfileAsync(string profileId, bool showToast = true) {
        Task.Run(() => {
            playerEngine?.RequestSmoothTransition();
            bool ok = BinauralProfileService.ApplyProfile(ui.Activity, store, profileId, out string err);
            Host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) return;
                if (ok) {
                    if (playerEngine != null) {
                        playerEngine.HeadphoneVirtualizer = store.HeadphoneVirtualizer;
                        BinauralProfileService.SyncToSceneHub(playerEngine.SceneHub, store, S);
                    }
                    AutoEqService.SyncBinauralModeToEngine(store, playerEngine);
                    ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
                    audioDeviceProfileManager?.SaveCurrentSettingsForActiveDevice();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                        UiStateDomain.SpatialOutput | UiStateDomain.Room3D | UiStateDomain.Playback | UiStateDomain.Settings,
                        immediate: true);
                    if (showToast) {
                        ui.Shell.Explorer.ShowToast(string.Format(S["BinauralProfileApplied"], BinauralProfileService.GetActiveDisplayTitle(store, S)));
                    }
                } else {
                    ui.Shell.Helpers.ShowError(err ?? S["BinauralApplyFailedFallback"]);
                }
            });
        });
    }

    /// <summary>Cycles the TH Köln KU100 variable-distance BRIR preset.</summary>
    public void CycleThKolnDistance() {
        if (!BinauralProfileService.HasVariableDistance(store)) {
            return;
        }
        string nextId = BinauralProfileService.GetNextDistanceProfileId(store);
        ApplyBinauralProfileAsync(nextId, showToast: false);
    }

    /// <summary>Toggles minimum-phase HRIR conversion asynchronously.</summary>
    public void ApplyMinimumPhaseAsync(bool enabled) {
        Task.Run(() => {
            playerEngine?.RequestSmoothTransition();
            bool ok = BinauralProfileService.SetMinimumPhase(ui.Activity, store, enabled, out string err);
            Host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) return;
                if (ok) {
                    if (playerEngine != null) {
                        BinauralProfileService.SyncToSceneHub(playerEngine.SceneHub, store, S);
                    }
                    RefreshBinauralProfileUi();
                    Spatial.RefreshPersonalizationUi();
                    ui.Music.Modals.RefreshMusicPlayerControlsUi();
                    ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
                } else {
                    ui.Shell.Helpers.ShowError(err ?? S["MinPhaseUpdateFailedFallback"]);
                }
            });
        });
    }

    /// <summary>Displays bundled binaural dataset license credits.</summary>
    public void ShowBinauralLicenseCreditsDialog() {
        string credits = BinauralProfileService.ReadLicenseCredits(ui.Activity);
        ui.Shell.Helpers.ShowMessageDialog(S["BinauralProfileCreditsBtn"], credits, OneUiIconType.Info, monospace: false);
    }

    /// <summary>Opens the binaural HRIR/BRIR profile selector modal.</summary>
    public void ShowBinauralProfileSelectorDialog() {
        LinearLayout list = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog activeDlg = null;
        string currentId = BinauralProfileService.GetEffectiveProfileId(store);

        // Universal Mathematical Minimum-Phase + ITD toggle card (applies to all anechoic HRIRs, auto-bypassed on BRIRs)
        LinearLayout minPhaseCard = ui.Shell.Helpers.HRow();
        minPhaseCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(10));
        minPhaseCard.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity,
            store.MinimumPhaseHrir ? OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 48) : OneUiTheme.SurfaceModalRow,
            16f,
            store.MinimumPhaseHrir ? OneUiTheme.IconSpatial : OneUiTheme.BorderSubtle,
            1f);
        LinearLayout mpTextCol = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView mpTitle = ui.Shell.Helpers.Label(S["BinauralMinPhaseTitle"], 12.8f, ui.ColText);
        mpTitle.SetIncludeFontPadding(false);
        mpTitle.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        TextView mpSub = ui.Shell.Helpers.Label(S["BinauralMinPhaseSub"], 10.8f, OneUiTheme.TextSecondary);
        mpTextCol.AddView(mpTitle);
        mpTextCol.AddView(mpSub, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
        OneUiSwitch mpSwitch = new(ui.Activity) { Checked = store.MinimumPhaseHrir };
        mpSwitch.CheckedChange += (_, e) => {
            bool on = e.IsChecked;
            minPhaseCard.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity,
                on ? OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 48) : OneUiTheme.SurfaceModalRow,
                16f,
                on ? OneUiTheme.IconSpatial : OneUiTheme.BorderSubtle,
                1f);
            ApplyMinimumPhaseAsync(on);
        };
        mpTextCol.Click += (_, _) => mpSwitch.Checked = !mpSwitch.Checked;
        minPhaseCard.AddView(mpTextCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        minPhaseCard.AddView(mpSwitch, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        list.AddView(minPhaseCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        (BinauralProfileGroup group, string headerKey)[] groupOrder = [
            (BinauralProfileGroup.SadieD1, "BinauralGroupSadieD1"),
            (BinauralProfileGroup.ThKoln, "BinauralGroupThKoln"),
            (BinauralProfileGroup.SadieD2, "BinauralGroupSadieD2"),
            (BinauralProfileGroup.Standard, "BinauralGroupStandard"),
            (BinauralProfileGroup.Custom, "BinauralGroupCustom")
        ];

        foreach ((BinauralProfileGroup group, string headerKey) in groupOrder) {
            List<BinauralProfileInfo> items = [];
            for (int i = 0; i < BinauralProfileService.Profiles.Count; i++) {
                BinauralProfileInfo p = BinauralProfileService.Profiles[i];
                if (p.Group != group) continue;
                if (p.IsCustom && (string.IsNullOrEmpty(store.HrirPath) || !File.Exists(store.HrirPath))) continue;
                if (p.IsThKolnDistanceSeries) continue; // Rendered as one unified multi-distance card below
                items.Add(p);
            }
            bool hasThkSeries = group == BinauralProfileGroup.ThKoln;
            if (items.Count == 0 && !hasThkSeries) continue;

            TextView grpHdr = ui.Shell.Helpers.Label(S[headerKey], 11.5f, OneUiTheme.PeachText);
            grpHdr.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
            grpHdr.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6));
            list.AddView(grpHdr);

            // Unified TH Köln KU100 DFC card with inline laboratory distance selector pills
            if (hasThkSeries) {
                BinauralProfileInfo activeCur = BinauralProfileService.FindById(currentId);
                bool anyThkSelected = activeCur != null && activeCur.IsThKolnDistanceSeries;

                LinearLayout seriesCard = new(ui.Activity) { Orientation = Orientation.Vertical };
                seriesCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                seriesCard.Background = anyThkSelected
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 72), 16f, OneUiTheme.PrimaryHigh, 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);

                LinearLayout sHead = ui.Shell.Helpers.HRow();
                LinearLayout sCol = new(ui.Activity) { Orientation = Orientation.Vertical };
                TextView sTitle = ui.Shell.Helpers.Label(S["ProfThkDfcSeriesTitle"], 13f, anyThkSelected ? ui.ColText : OneUiTheme.TextPrimary);
                sTitle.SetIncludeFontPadding(false);
                sTitle.Typeface = anyThkSelected ? OneUiTheme.GetAppleFontBold(ui.Activity) : OneUiTheme.GetAppleFontMedium(ui.Activity);
                sTitle.SetSingleLine(true);
                sTitle.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                TextView sSub = ui.Shell.Helpers.Label(S["ProfThkDfcSeriesSub"], 11f, anyThkSelected ? OneUiTheme.TextSecondary : OneUiTheme.TextMuted);
                sSub.SetSingleLine(true);
                sSub.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                sCol.AddView(sTitle);
                sCol.AddView(sSub, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
                sHead.AddView(sCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                if (anyThkSelected) {
                    sHead.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Check, OneUiTheme.PrimaryHigh), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
                }
                seriesCard.AddView(sHead);

                LinearLayout distPillRow = ui.Shell.Helpers.HRow();
                distPillRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
                for (int d = 0; d < BinauralProfileService.ThKolnDistanceSeries.Length; d++) {
                    (string distId, _, string shortLbl) = BinauralProfileService.ThKolnDistanceSeries[d];
                    bool dSel = string.Equals(currentId, distId, StringComparison.OrdinalIgnoreCase);
                    TextView dpBtn = ui.Shell.Helpers.Label(shortLbl, 10.8f, dSel ? OneUiTheme.OnPrimary : OneUiTheme.TextSecondary);
                    dpBtn.SetIncludeFontPadding(false);
                    dpBtn.Typeface = dSel ? OneUiTheme.GetAppleFontBold(ui.Activity) : OneUiTheme.GetAppleFontMedium(ui.Activity);
                    dpBtn.Gravity = GravityFlags.Center;
                    dpBtn.SetSingleLine(true);
                    dpBtn.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6));
                    dpBtn.Background = OneUiTheme.CreateRoundedDrawable(
                        ui.Activity,
                        dSel ? OneUiTheme.Primary : Color.Argb(34, 255, 255, 255),
                        10f,
                        dSel ? OneUiTheme.PrimaryHigh : OneUiTheme.BorderSubtle,
                        0.8f);
                    OneUiTheme.AttachRecoil(dpBtn, 0.94f);
                    string chosenDistId = distId;
                    dpBtn.Click += (_, _) => {
                        activeDlg?.Dismiss();
                        ApplyBinauralProfileAsync(chosenDistId);
                    };
                    distPillRow.AddView(dpBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                        RightMargin = d < BinauralProfileService.ThKolnDistanceSeries.Length - 1 ? ui.Shell.Helpers.Dp(5) : 0
                    });
                }
                seriesCard.AddView(distPillRow);
                list.AddView(seriesCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            }

            foreach (BinauralProfileInfo prof in items) {
                bool isSel = string.Equals(currentId, prof.Id, StringComparison.OrdinalIgnoreCase);
                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                row.Background = isSel
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 82), 16f, OneUiTheme.PrimaryHigh, 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
                OneUiTheme.AttachRecoil(row, 0.98f);

                LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                string rowTitle = prof.IsCustom && !string.IsNullOrEmpty(store.HrirPath)
                    ? $"{S[prof.TitleKey]} ({Path.GetFileName(store.HrirPath)})"
                    : S[prof.TitleKey];
                TextView titleTv = ui.Shell.Helpers.Label(rowTitle, 13f, isSel ? ui.ColText : OneUiTheme.TextPrimary);
                titleTv.SetIncludeFontPadding(false);
                titleTv.Typeface = isSel ? OneUiTheme.GetAppleFontBold(ui.Activity) : OneUiTheme.GetAppleFontMedium(ui.Activity);
                titleTv.SetSingleLine(true);
                titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;

                TextView subTv = ui.Shell.Helpers.Label(S[prof.SubtitleKey], 11f, isSel ? OneUiTheme.TextSecondary : OneUiTheme.TextMuted);
                subTv.SetSingleLine(true);
                subTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                col.AddView(titleTv);
                col.AddView(subTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });

                row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                if (isSel) {
                    row.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Check, OneUiTheme.PrimaryHigh), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
                }

                string chosenId = prof.Id;
                row.Click += (_, _) => {
                    activeDlg?.Dismiss();
                    ApplyBinauralProfileAsync(chosenId);
                };
                list.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            }
        }

        LinearLayout footerRow = ui.Shell.Helpers.HRow();
        footerRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
        Button importBtn = ui.Shell.Helpers.PillButton(S["BinauralProfileImportBtn"], () => {
            activeDlg?.Dismiss();
            LaunchCustomHrirImporter();
        });
        Button creditsBtn = ui.Shell.Helpers.PillButton(S["BinauralProfileCreditsBtn"], () => {
            activeDlg?.Dismiss();
            ShowBinauralLicenseCreditsDialog();
        });
        footerRow.AddView(importBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        footerRow.AddView(creditsBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        list.AddView(footerRow);

        activeDlg = OneUiModalDialog.Show(
            ui.Activity,
            S["BinauralProfileTitle"],
            customContent: list,
            icon: OneUiIconType.Headphones,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["CloseBtn"]);
    }
}
