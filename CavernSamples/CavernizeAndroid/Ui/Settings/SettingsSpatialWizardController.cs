using Android.App;
using Android.Views;
using Android.Widget;

using Cavern.Virtualizer;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Hosts the 3-stage Perceptual HRTF Wizard modal with live audition cue playback
/// and automatic draft rollback on cancel or dismiss.
/// </summary>
public sealed class SettingsSpatialWizardController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsSpatialWizardController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsSpatialWizardController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AndroidStrings S => ui.S;

    SettingsSpatialController Spatial =>
        ui.Controllers.GetOrCreate(() => new SettingsSpatialController(ui));

    SettingsHeadphonesBinauralController Binaural =>
        ui.Controllers.GetOrCreate(() => new SettingsHeadphonesBinauralController(ui));

    /// <summary>Opens the 3-stage Perceptual HRTF Wizard dialog.</summary>
    public void ShowPerceptualHrtfWizardDialog() {
        if (store == null) {
            return;
        }
        // Snapshot original HRTF settings so Cancel / Back / outside tap reverts cleanly.
        string origProfileId = store.BinauralProfileId;
        bool origHeadphoneVirtualizer = store.HeadphoneVirtualizer;
        string origHrirPath = store.HrirPath;
        float origHeadWidthCm = store.HeadWidthCm;
        bool origBiometricItd = store.BiometricItdEnabled;
        float origManualItdOffsetUs = store.ManualItdOffsetUs;
        bool origMinPhase = store.MinimumPhaseHrir;
        int origMagLsOrder = store.MagLsModeIndex;
        float origMagLsCutoffHz = store.MagLsCutoffHz;
        string origClusterId = store.PerceptualClusterId;
        bool origHptfEnabled = store.HptfNotchEnabled;
        float origHptfFreqHz = store.HptfNotchFreqHz;
        float origHptfGainDb = store.HptfNotchGainDb;
        float origHptfQ = store.HptfNotchQ;

        int currentStage = 0;
        string chosenProfileId = BinauralProfileService.ResolveStoredHrtfProfileId(store);
        if (chosenProfileId != "sadie_d1_dfc" && chosenProfileId != "sadie_d2_dfc" && chosenProfileId != "thk_ku100_ff_dfc") {
            chosenProfileId = "sadie_d1_dfc";
        }
        float chosenHeadWidthCm = store.HeadWidthCm;
        bool chosenMinPhase = store.MinimumPhaseHrir;
        int chosenMagLsOrder = store.MagLsModeIndex;
        string chosenClusterId = string.IsNullOrEmpty(store.PerceptualClusterId) ? "cluster_ku100_sadie" : store.PerceptualClusterId;

        bool committed = false;
        bool reverted = false;
        bool hasPreviewed = false;
        object draftSync = new();

        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView stageHeader = ui.Shell.Helpers.Label("", 13.5f, OneUiTheme.PrimaryHigh);
        stageHeader.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        TextView stageSub = ui.Shell.Helpers.Label("", 11.6f, OneUiTheme.TextSub);
        body.AddView(stageHeader);
        body.AddView(stageSub, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(3),
            BottomMargin = ui.Shell.Helpers.Dp(10)
        });

        LinearLayout optionsHost = new(ui.Activity) { Orientation = Orientation.Vertical };
        body.AddView(optionsHost);

        Dialog activeDlg = null;

        void ApplyLivePreview() {
            lock (draftSync) {
                if (reverted) {
                    return;
                }
                hasPreviewed = true;
                store.HeadWidthCm = chosenHeadWidthCm;
                store.BiometricItdEnabled = Math.Abs(chosenHeadWidthCm - BiometricItdScaler.ReferenceHeadWidthCm) >= 0.05f ||
                    Math.Abs(store.ManualItdOffsetUs) >= 1f;
                store.MinimumPhaseHrir = chosenMinPhase;
                store.MagLsModeIndex = chosenMagLsOrder;
                store.PerceptualClusterId = chosenClusterId;
            }
            if (ui.IsUiAlive) {
                Binaural?.ApplyBinauralProfileAsync(chosenProfileId, showToast: false);
            }
        }

        void RevertDraftIfNeeded() {
            bool shouldRestore;
            string restoreId;
            lock (draftSync) {
                if (committed || reverted) {
                    return;
                }
                reverted = true;
                shouldRestore = hasPreviewed;
                if (shouldRestore) {
                    store.BinauralProfileId = origProfileId;
                    store.HeadphoneVirtualizer = origHeadphoneVirtualizer;
                    store.HrirPath = origHrirPath;
                    store.HeadWidthCm = origHeadWidthCm;
                    store.BiometricItdEnabled = origBiometricItd;
                    store.ManualItdOffsetUs = origManualItdOffsetUs;
                    store.MinimumPhaseHrir = origMinPhase;
                    store.MagLsModeIndex = origMagLsOrder;
                    store.MagLsCutoffHz = origMagLsCutoffHz;
                    store.PerceptualClusterId = origClusterId;
                    store.HptfNotchEnabled = origHptfEnabled;
                    store.HptfNotchFreqHz = origHptfFreqHz;
                    store.HptfNotchGainDb = origHptfGainDb;
                    store.HptfNotchQ = origHptfQ;
                }
                restoreId = origHeadphoneVirtualizer
                    ? BinauralProfileService.ResolveStoredHrtfProfileId(store)
                    : BinauralProfileService.Direct20Id;
            }
            if (shouldRestore && ui.IsUiAlive) {
                Binaural?.ApplyBinauralProfileAsync(restoreId, showToast: false);
                Spatial?.RefreshPersonalizationUi();
            }
        }

        void RenderStage() {
            optionsHost.RemoveAllViews();
            IReadOnlyList<PerceptualWizardCandidate> candidates;
            if (currentStage == 0) {
                stageHeader.Text = S["HrtfWizStage1Title"];
                stageSub.Text = S["HrtfWizStage1Sub"];
                candidates = PerceptualHrtfWizardCatalog.Stage1PinnaClusters;
            } else if (currentStage == 1) {
                stageHeader.Text = S["HrtfWizStage2Title"];
                stageSub.Text = S["HrtfWizStage2Sub"];
                candidates = PerceptualHrtfWizardCatalog.Stage2BiometricItdClusters;
            } else {
                stageHeader.Text = S["HrtfWizStage3Title"];
                stageSub.Text = S["HrtfWizStage3Sub"];
                candidates = PerceptualHrtfWizardCatalog.Stage3PhaseAndMagLsModes;
            }

            for (int i = 0; i < candidates.Count; i++) {
                PerceptualWizardCandidate cand = candidates[i];
                bool isSel = currentStage switch {
                    0 => string.Equals(chosenProfileId, cand.BinauralProfileId, StringComparison.OrdinalIgnoreCase),
                    1 => cand.HeadWidthCm.HasValue && MathF.Abs(chosenHeadWidthCm - cand.HeadWidthCm.Value) < 0.35f,
                    _ => cand.MagLsMode.HasValue && chosenMagLsOrder == (int)cand.MagLsMode.Value &&
                         cand.MinimumPhase.HasValue && chosenMinPhase == cand.MinimumPhase.Value
                };

                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                row.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity,
                    isSel ? OneUiTheme.WithAlpha(ui.ColAccent, 82) : OneUiTheme.SurfaceModalRow,
                    16,
                    isSel ? OneUiTheme.Primary : OneUiTheme.Divider,
                    isSel ? 1.5f : 1f);
                OneUiTheme.AttachRecoil(row, 0.97f);

                LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                TextView titleTv = ui.Shell.Helpers.Label(S[cand.LabelKey], 13f, isSel ? ui.ColText : OneUiTheme.TextPrimary);
                titleTv.Typeface = isSel ? OneUiTheme.GetAppleFontBold(ui.Activity) : OneUiTheme.GetAppleFontMedium(ui.Activity);
                titleTv.SetSingleLine(true);
                titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                TextView descTv = ui.Shell.Helpers.Label(S[cand.DescKey], 11.2f, isSel ? OneUiTheme.TextSecondary : OneUiTheme.TextMuted);
                col.AddView(titleTv);
                col.AddView(descTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2) });
                row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                if (isSel) {
                    row.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Check, OneUiTheme.PrimaryHigh), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)));
                }

                row.Click += (_, _) => {
                    if (currentStage == 0 && !string.IsNullOrEmpty(cand.BinauralProfileId)) {
                        chosenProfileId = cand.BinauralProfileId;
                        chosenClusterId = cand.Id;
                    } else if (currentStage == 1 && cand.HeadWidthCm.HasValue) {
                        chosenHeadWidthCm = cand.HeadWidthCm.Value;
                    } else if (currentStage == 2) {
                        if (cand.MinimumPhase.HasValue) chosenMinPhase = cand.MinimumPhase.Value;
                        if (cand.MagLsMode.HasValue) chosenMagLsOrder = (int)cand.MagLsMode.Value;
                    }
                    ApplyLivePreview();
                    RenderStage();
                };
                optionsHost.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(8)
                });
            }

            Button cueBtn = ui.Shell.Helpers.PillButton(S["HrtfWizPlayCueBtn"], () => {
                lock (draftSync) {
                    if (reverted) {
                        return;
                    }
                    hasPreviewed = true;
                }
                string pid = chosenProfileId;
                float hw = chosenHeadWidthCm;
                Task.Run(() => {
                    lock (draftSync) {
                        if (reverted || !ui.IsUiAlive) {
                            return;
                        }
                        BinauralProfileService.ApplyProfile(ui.Activity, store, pid, out _);
                        BinauralProfileService.SyncToSceneHub(playerEngine?.SceneHub, store, S);
                    }
                    int sr = VirtualizerFilter.FilterSampleRate >= 8000 ? VirtualizerFilter.FilterSampleRate : 48000;
                    float[] cue = PerceptualHrtfWizardCatalog.SynthesizeAuditionCueBinaural(sr, hw);
                    lock (draftSync) {
                        if (reverted || !ui.IsUiAlive) {
                            return;
                        }
                    }
                    Spatial?.PlayStereoFloatBufferAsync(cue, sr);
                    lock (draftSync) {
                        if (reverted || !ui.IsUiAlive) {
                            SettingsSpatialController.StopCalibrationTonePlayback(Host);
                        }
                    }
                });
            });
            optionsHost.AddView(cueBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                TopMargin = ui.Shell.Helpers.Dp(2),
                BottomMargin = ui.Shell.Helpers.Dp(10)
            });

            LinearLayout navRow = ui.Shell.Helpers.HRow();
            Button backBtn = ui.Shell.Helpers.PillButton(S["HrtfWizBackBtn"], () => {
                if (currentStage > 0) {
                    currentStage--;
                    RenderStage();
                }
            });
            backBtn.Enabled = currentStage > 0;
            backBtn.Alpha = currentStage > 0 ? 1f : 0.45f;
            Button nextOrFinishBtn = ui.Shell.Helpers.PrimaryButton(
                currentStage < 2 ? S["HrtfWizNextBtn"] : S["HrtfWizApplyBtn"],
                () => {
                    if (currentStage < 2) {
                        currentStage++;
                        RenderStage();
                    } else {
                        committed = true;
                        SettingsSpatialController.StopCalibrationTonePlayback(Host);
                        ApplyLivePreview();
                        Spatial?.RefreshPersonalizationUi();
                        activeDlg?.Dismiss();
                        ui.Shell.Explorer.ShowToast(S["HrtfWizAppliedToast"]);
                    }
                });
            navRow.AddView(backBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            navRow.AddView(nextOrFinishBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.35f));
            optionsHost.AddView(navRow);
        }

        RenderStage();
        activeDlg = OneUiModalDialog.Show(
            ui.Activity,
            S["HrtfWizTitle"],
            customContent: body,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["CancelBtn"],
            onPositive: () => {
                SettingsSpatialController.StopCalibrationTonePlayback(Host);
                RevertDraftIfNeeded();
            },
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["HrtfWizHelpTitle"], S["HrtfWizHelpBody"], OneUiIconType.Sparkles),
            helpContentDesc: S["HrtfWizHelpTitle"]);
        if (activeDlg != null) {
            activeDlg.DismissEvent += (_, _) => {
                SettingsSpatialController.StopCalibrationTonePlayback(Host);
                RevertDraftIfNeeded();
            };
        }
    }
}
