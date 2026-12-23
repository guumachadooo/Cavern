using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Psychoacoustics &amp; Studio Loudness Standards card (ISO 226:2023, ITU-R BS.1770-5 / EBU R128,
/// Spatial Dialog Enhancement, 4x True-Peak Limiter) and live LUFS/True-Peak metering UI.
/// </summary>
public sealed class SettingsAudioLoudnessController {
    readonly MainUiContext ui;

    internal Switch iso226EnabledSwitch, iso226TrackVolSwitch, respectDialnormSwitch, dialogEnhanceSwitch;
    internal LinearLayout iso226DetailsSection, loudnessNormDetailsSection, dialogDetailsSection;
    internal OneUiSeekBar iso226RefSplBar, iso226ListenSplBar, dialogBoostBar;
    internal OneUiInlineSelector loudnessNormSelector, truePeakCeilingSelector;
    internal TextView loudnessMeterText, loudnessStatusText;
    internal int lastLoudnessMeterHash;
    internal bool hasLoudnessMeterHash;
    internal long lastLoudnessRecordedMs;

    /// <summary>Initializes a new <see cref="SettingsAudioLoudnessController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsAudioLoudnessController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;

    SettingsHubNavigationController HubNav =>
        ui.Controllers.GetOrCreate(() => new SettingsHubNavigationController(ui));

    public TextView LoudnessMeterText {
        get => loudnessMeterText;
        set => loudnessMeterText = value;
    }

    public void BuildLoudnessCard() {
        LinearLayout slot6bCard = ui.Shell.Helpers.Card(S["Slot6BCardTitle"], OneUiIconType.SpeakerHigh, OneUiTheme.IconSliderMedia);

        loudnessMeterText = ui.Shell.Helpers.Label(string.Format(S["LoudnessMeterIdle"], Store.ResolveTruePeakCeilingDbtp()), 12f, OneUiTheme.PrimaryHigh);
        slot6bCard.AddView(loudnessMeterText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        loudnessStatusText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        slot6bCard.AddView(loudnessStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        iso226EnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot6bCard, S["Iso226EnableTitle"], Store.Iso226Enabled, v => {
            Store.Iso226Enabled = v;
            ApplyAndRefreshLoudness();
        }, helpBody: S["TipIso226"]);

        iso226DetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = Store.Iso226Enabled ? ViewStates.Visible : ViewStates.Gone
        };
        iso226TrackVolSwitch = ui.Sound.PlayerTab.AddSwitchRow(iso226DetailsSection, S["Iso226TrackVolTitle"], Store.Iso226TrackVolume, v => {
            Store.Iso226TrackVolume = v;
            ApplyAndRefreshLoudness();
        });

        (iso226RefSplBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            iso226DetailsSection,
            S["Iso226RefSplTitle"],
            70,
            85,
            Math.Clamp((int)Math.Round(Store.Iso226ReferenceSplPhon), 70, 85),
            v => {
                Store.Iso226ReferenceSplPhon = v;
                ApplyAndRefreshLoudness();
            },
            " phon",
            defaultValue: 80);

        (iso226ListenSplBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            iso226DetailsSection,
            S["Iso226ListenSplTitle"],
            40,
            95,
            Math.Clamp((int)Math.Round(Store.Iso226ListeningSplPhon), 40, 95),
            v => {
                Store.Iso226ListeningSplPhon = v;
                ApplyAndRefreshLoudness();
            },
            " phon",
            defaultValue: 68);
        slot6bCard.AddView(iso226DetailsSection, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        ui.Shell.Helpers.AddDivider(slot6bCard);

        loudnessNormSelector = new OneUiInlineSelector(ui.Activity, S["LoudnessNormTitle"]);
        string[] normLabels = [
            S["LoudnessNormOff"],
            S["LoudnessNormEbu"],
            S["LoudnessNormAtmos"],
            S["LoudnessNormStream"],
            S["LoudnessNormDialnorm"]
        ];
        loudnessNormSelector.SetItems(normLabels, Math.Clamp(Store.LoudnessNormModeIndex, 0, normLabels.Length - 1));
        loudnessNormSelector.SelectionChanged += pos => {
            Store.LoudnessNormModeIndex = pos;
            ApplyAndRefreshLoudness();
        };
        slot6bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(loudnessNormSelector, S["LoudnessNormTitle"].TrimEnd(':'), S["TipLoudnessNorm"], bottomMarginDp: 8));

        loudnessNormDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = Store.LoudnessNormModeIndex > 0 ? ViewStates.Visible : ViewStates.Gone
        };
        respectDialnormSwitch = ui.Sound.PlayerTab.AddSwitchRow(loudnessNormDetailsSection, S["RespectDialnormTitle"], Store.RespectDolbyDialnorm, v => {
            Store.RespectDolbyDialnorm = v;
            ApplyAndRefreshLoudness();
        }, helpBody: S["TipRespectDialnorm"]);
        slot6bCard.AddView(loudnessNormDetailsSection, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        ui.Shell.Helpers.AddDivider(slot6bCard);

        dialogEnhanceSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot6bCard, S["DialogEnhanceTitle"], Store.DialogEnhancementEnabled, v => {
            Store.DialogEnhancementEnabled = v;
            ApplyAndRefreshLoudness();
        }, helpBody: S["TipDialogEnhance"]);

        dialogDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = Store.DialogEnhancementEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        (dialogBoostBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            dialogDetailsSection,
            S["DialogBoostTitle"],
            0,
            60,
            Math.Clamp((int)Math.Round(Store.DialogEnhancementDb * 10f), 0, 60),
            v => {
                Store.DialogEnhancementDb = v * 0.1f;
                if (dialogBoostBar != null) {
                    dialogBoostBar.ValueText = $"+{Store.DialogEnhancementDb:0.0} dB";
                    dialogBoostBar.Invalidate();
                }
                ApplyAndRefreshLoudness();
            },
            " dB",
            defaultValue: 30);
        if (dialogBoostBar != null) {
            dialogBoostBar.ValueText = $"+{Store.DialogEnhancementDb:0.0} dB";
        }
        slot6bCard.AddView(dialogDetailsSection, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        ui.Shell.Helpers.AddDivider(slot6bCard);

        truePeakCeilingSelector = new OneUiInlineSelector(ui.Activity, S["TruePeakCeilingTitle"]);
        string[] ceilLabels = [
            S["TruePeakCeil01"],
            S["TruePeakCeil10"],
            S["TruePeakCeil20"]
        ];
        truePeakCeilingSelector.SetItems(ceilLabels, Math.Clamp(Store.TruePeakCeilingIndex, 0, ceilLabels.Length - 1));
        truePeakCeilingSelector.SelectionChanged += pos => {
            Store.TruePeakCeilingIndex = pos;
            ApplyAndRefreshLoudness();
        };
        slot6bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(truePeakCeilingSelector, S["TruePeakCeilingTitle"].TrimEnd(':'), S["TipTruePeakCeiling"], bottomMarginDp: 8));

        Button resetLoudnessMeterBtn = ui.Shell.Helpers.PillButton(S["LoudnessResetMeterBtn"], () => {
            ui.PlayerEngine?.ResetLoudnessMeter();
            RefreshLiveLoudnessMeterUi();
            ui.Shell.Explorer.ShowToast(S["LoudnessMeterResetToast"]);
        });
        slot6bCard.AddView(resetLoudnessMeterBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4)
        });

        HubNav.RegisterSettingsCard(slot6bCard, categoryIndex: 0, isProOnly: false, "normalizer limiter normalization psychoacoustics loudness iso 226 phon ebu r128 lufs dialnorm dialog boost true peak ceiling");
    }

    public void ApplyAndRefreshLoudness() {
        if (Store == null) {
            return;
        }
        ui.PlayerEngine?.ApplyLoudnessConfig(Store.BuildLoudnessConfig());
        RefreshLoudnessUi();
        HubNav?.RefreshSettingsCategorySubtitles();
    }

    public void RefreshLoudnessUi() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        if (iso226EnabledSwitch != null && iso226EnabledSwitch.Checked != Store.Iso226Enabled) {
            iso226EnabledSwitch.Checked = Store.Iso226Enabled;
        }
        if (iso226DetailsSection != null) {
            iso226DetailsSection.Visibility = Store.Iso226Enabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (iso226TrackVolSwitch != null && iso226TrackVolSwitch.Checked != Store.Iso226TrackVolume) {
            iso226TrackVolSwitch.Checked = Store.Iso226TrackVolume;
        }
        if (iso226RefSplBar != null) {
            int r = Math.Clamp((int)Math.Round(Store.Iso226ReferenceSplPhon), 70, 85);
            if (iso226RefSplBar.Progress != r - 70) {
                iso226RefSplBar.Progress = r - 70;
            }
        }
        if (iso226ListenSplBar != null) {
            int l = Math.Clamp((int)Math.Round(Store.Iso226ListeningSplPhon), 40, 95);
            if (iso226ListenSplBar.Progress != l - 40) {
                iso226ListenSplBar.Progress = l - 40;
            }
        }
        if (loudnessNormSelector != null) {
            int nIdx = Math.Clamp(Store.LoudnessNormModeIndex, 0, 4);
            if (loudnessNormSelector.SelectedIndex != nIdx) {
                loudnessNormSelector.SetSelection(nIdx, notify: false);
            }
        }
        if (loudnessNormDetailsSection != null) {
            loudnessNormDetailsSection.Visibility = Store.LoudnessNormModeIndex > 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        if (respectDialnormSwitch != null && respectDialnormSwitch.Checked != Store.RespectDolbyDialnorm) {
            respectDialnormSwitch.Checked = Store.RespectDolbyDialnorm;
        }
        if (dialogEnhanceSwitch != null && dialogEnhanceSwitch.Checked != Store.DialogEnhancementEnabled) {
            dialogEnhanceSwitch.Checked = Store.DialogEnhancementEnabled;
        }
        if (dialogDetailsSection != null) {
            dialogDetailsSection.Visibility = Store.DialogEnhancementEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (dialogBoostBar != null) {
            int tenths = Math.Clamp((int)Math.Round(Store.DialogEnhancementDb * 10f), 0, 60);
            if (dialogBoostBar.Progress != tenths) {
                dialogBoostBar.Progress = tenths;
            }
            dialogBoostBar.ValueText = $"+{Store.DialogEnhancementDb:0.0} dB";
            dialogBoostBar.Invalidate();
        }
        if (truePeakCeilingSelector != null) {
            int cIdx = Math.Clamp(Store.TruePeakCeilingIndex, 0, 2);
            if (truePeakCeilingSelector.SelectedIndex != cIdx) {
                truePeakCeilingSelector.SetSelection(cIdx, notify: false);
            }
        }
        RefreshLiveLoudnessMeterUi();
    }

    public void RefreshLiveLoudnessMeterUi() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        var diag = ui.PlayerEngine?.LoudnessDiagnostics ?? Cavernize.Logic.Spatial.LoudnessStandardsDiagnostics.Default;
        int curHash = HashCode.Combine(
            float.IsNaN(diag.MomentaryLufs) ? int.MinValue : (int)MathF.Round(diag.MomentaryLufs * 10f),
            float.IsNaN(diag.ShortTermLufs) ? int.MinValue : (int)MathF.Round(diag.ShortTermLufs * 10f),
            float.IsNaN(diag.IntegratedLufs) ? int.MinValue : (int)MathF.Round(diag.IntegratedLufs * 10f),
            (int)MathF.Round(diag.TruePeakDbtp * 10f),
            (int)MathF.Round(diag.LimiterGainReductionDb * 10f),
            HashCode.Combine(diag.Iso226Active, (int)MathF.Round(diag.Iso226EffectivePhon), diag.DialogActive, diag.DialogIsSpatialMode),
            HashCode.Combine(Store.Iso226Enabled, Store.LoudnessNormModeIndex, (int)MathF.Round(Store.DialogEnhancementDb * 10f), Store.TruePeakCeilingIndex));
        if (hasLoudnessMeterHash && curHash == lastLoudnessMeterHash) {
            return;
        }
        hasLoudnessMeterHash = true;
        lastLoudnessMeterHash = curHash;
        if (DiagnosticFlightRecorderService.IsRecording) {
            long nowMs = SystemClock.ElapsedRealtime();
            if (nowMs - lastLoudnessRecordedMs >= 1000L) {
                lastLoudnessRecordedMs = nowMs;
                string mVal = float.IsNaN(diag.MomentaryLufs) ? "nan" : $"{diag.MomentaryLufs:0.0}";
                string sVal = float.IsNaN(diag.ShortTermLufs) ? "nan" : $"{diag.ShortTermLufs:0.0}";
                string iVal = float.IsNaN(diag.IntegratedLufs) ? "nan" : $"{diag.IntegratedLufs:0.0}";
                string dnVal = float.IsNaN(diag.DialnormLufs) ? "none" : $"{diag.DialnormLufs:0.0}";
                DiagnosticFlightRecorderService.RecordEvent(
                    "loudness",
                    "DSP",
                    $"M={mVal} S={sVal} I={iVal} TP={diag.TruePeakDbtp:0.0} GR={diag.LimiterGainReductionDb:0.0} DN={dnVal} normMode={Store.LoudnessNormModeIndex}");
            }
        }

        if (loudnessMeterText != null) {
            bool hasSignal = !float.IsNaN(diag.MomentaryLufs) || !float.IsNaN(diag.IntegratedLufs);
            if (!hasSignal) {
                loudnessMeterText.Text = string.Format(S["LoudnessMeterIdle"], Store.ResolveTruePeakCeilingDbtp());
                loudnessMeterText.SetTextColor(OneUiTheme.TextMuted);
            } else {
                string mStr = float.IsNaN(diag.MomentaryLufs) ? "--" : $"{diag.MomentaryLufs:0.0}";
                string sStr = float.IsNaN(diag.ShortTermLufs) ? "--" : $"{diag.ShortTermLufs:0.0}";
                string iStr = float.IsNaN(diag.IntegratedLufs) ? "--" : $"{diag.IntegratedLufs:0.0}";
                string dnPart = !float.IsNaN(diag.DialnormLufs) ? $" · DN {diag.DialnormLufs:0} LUFS" : "";
                string grPart = diag.LimiterGainReductionDb < -0.05f ? $" · GR {diag.LimiterGainReductionDb:0.0} dB" : "";
                loudnessMeterText.Text = string.Format(
                    S["LoudnessMeterLive"],
                    mStr,
                    sStr,
                    iStr,
                    diag.LoudnessRangeLu,
                    diag.TruePeakDbtp,
                    dnPart,
                    grPart);
                loudnessMeterText.SetTextColor(diag.LimiterGainReductionDb < -1.0f ? OneUiTheme.PeachText : OneUiTheme.PrimaryHigh);
            }
        }
        if (loudnessStatusText != null) {
            string isoPart = diag.Iso226Active
                ? $"{diag.Iso226EffectivePhon:0} phon (+{diag.Iso226MaxBoostDb:0.0} dB)"
                : (Store.Iso226Enabled ? S["Iso226UnityTag"] : S["StatusOffTag"]);
            string diagPart = diag.DialogActive
                ? (diag.DialogIsSpatialMode
                    ? string.Format(S["DialogSpatialTag"], Store.DialogEnhancementDb)
                    : string.Format(S["DialogMsLr4Tag"], Store.DialogEnhancementDb))
                : S["StatusOffTag"];
            loudnessStatusText.Text = string.Format(
                S["LoudnessStatusSummary"],
                isoPart,
                diagPart,
                Store.ResolveTruePeakCeilingDbtp());
            bool anyActive = diag.Iso226Active || diag.DialogActive || Store.LoudnessNormModeIndex > 0;
            loudnessStatusText.SetTextColor(anyActive ? OneUiTheme.PrimaryHigh : OneUiTheme.TextSub);
        }
    }
}
