using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Slot 2D Auto-Vocal Mix-Match &amp; Live Mastering Vocal Chain controls,
/// Song Vocal DNA extraction, and 4-second live microphone voiceprint calibration.
/// </summary>
public sealed class SettingsVocalChainController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsVocalChainController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsVocalChainController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    AndroidAudioOutput AudioOutput => ui.AudioOutput;
    PlaybackStateManager PlaybackStateManager => ui.PlaybackStateManager;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsProAudioController ProAudioCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsProAudioController(ui));

    SettingsScarlettController ScarlettCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsScarlettController(ui));

    /// <summary>Applies current Vocal Chain macro settings to the live player engine and refreshes HUDs.</summary>
    public void ApplyAndRefreshVocalChain() {
        if (!ui.IsUiAlive || Store == null || PlayerEngine == null) {
            return;
        }
        VocalMacroSettings macros = Store.BuildVocalMacroSettings();
        macros.Bypass = PlayerEngine.VocalChainBypassed;
        PlayerEngine.VocalMixMatchStage.ApplyVocalProfile(PlayerEngine.VocalMixMatchStage.ActiveDna, macros);
        ui.Music.LyricsSing?.RefreshLyricsSingDockUi();
        ui.Sound.XRay?.RefreshSpatialXRayHud();
    }

    /// <summary>Opens the Auto-Vocal Mix-Match &amp; Live Mastering Vocal Chain modal dialog.</summary>
    public void ShowAutoVocalMixMatchModal() {
        if (!ui.IsUiAlive || Store == null || PlayerEngine == null) {
            return;
        }
        const float VoiceprintDurationSec = 4.0f;
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };

        TextView telLabel = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.IconSystemInfo);
        telLabel.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        content.AddView(telLabel);

        // Song Vocal DNA & Mic Voiceprint readout card (W19.b)
        LinearLayout dnaCard = new(ui.Activity) { Orientation = Orientation.Vertical };
        dnaCard.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity, OneUiTheme.SurfaceSubTile, 16f, OneUiTheme.BorderSubtle, 0.9f);
        dnaCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

        TextView dnaTitleTv = ui.Shell.Helpers.Label(S["VocalDnaSectionTitle"], 12.2f, OneUiTheme.TextPrimary);
        dnaTitleTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        dnaCard.AddView(dnaTitleTv);

        TextView dnaSummaryTv = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        dnaSummaryTv.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, 0);
        dnaCard.AddView(dnaSummaryTv);

        TextView vpStatusTv = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextMuted);
        vpStatusTv.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(8));
        dnaCard.AddView(vpStatusTv);

        // Action row 1: [Analyze Song DNA] [Calibrate Mic (4s)]
        LinearLayout dnaActionRow = ui.Shell.Helpers.HRow();
        dnaActionRow.BaselineAligned = false;
        dnaActionRow.SetGravity(GravityFlags.CenterVertical);

        Button analyzeDnaBtn = null;
        Button calibrateMicBtn = null;
        Button resetVpBtn = null;
        Button abCompareBtn = null;
        Switch bypassSwitchRef = null;
        bool dialogClosed = false;

        void RefreshModalLiveState() {
            if (!ui.IsUiAlive || dialogClosed || PlayerEngine == null || Store == null) {
                return;
            }
            VocalChainTelemetry tel = PlayerEngine.SceneHub.VocalChainDiagnostics;
            telLabel.Text = string.Format(
                S["VocalLiveTelemetryFormat"],
                tel.InputDbfs,
                tel.OutputDbfs,
                tel.CompressorReductionDb,
                tel.DeEsserReductionDb,
                tel.SidechainPocketDuckDb);

            VocalMixDnaProfile dna = PlayerEngine.VocalMixMatchStage.ActiveDna;
            if (dna.IsExtractedFromSong) {
                string delayTag = dna.DelayTimeMs > 1f && dna.DelayWetMix > 0.005f
                    ? string.Format(S["VocalDnaDelayTagFmt"], dna.DelayTimeMs)
                    : string.Empty;
                string drrTag = dna.HasMeasuredDereverb && float.IsFinite(dna.MeasuredDrrDb)
                    ? string.Format(S["VocalDnaDrrTagFmt"], dna.MeasuredDrrDb)
                    : string.Empty;
                string trackLabel = string.IsNullOrWhiteSpace(dna.SourceTrackSummary)
                    ? S["TabMusicPlayer"]
                    : dna.SourceTrackSummary;
                dnaSummaryTv.Text = string.Format(
                    S["VocalDnaSummaryFmt"],
                    trackLabel,
                    dna.TargetVocalLufs,
                    dna.CrestFactorDb,
                    dna.ReverbRt60Sec,
                    dna.ReverbWetMix * 100f,
                    delayTag,
                    drrTag);
                dnaSummaryTv.SetTextColor(OneUiTheme.FunctionalGreen);
            } else {
                dnaSummaryTv.Text = S["VocalDnaNeutralStatus"];
                dnaSummaryTv.SetTextColor(OneUiTheme.TextSub);
            }

            bool capturing = PlayerEngine.LiveMicBridge.IsCapturingVoiceprint;
            if (capturing) {
                float progress = PlayerEngine.LiveMicBridge.VoiceprintCaptureProgress;
                float remSec = Math.Max(0f, VoiceprintDurationSec * (1f - progress));
                float livePeak = AudioOutput?.ProAudioDiagnostics.MicPeakDbfs ?? tel.InputDbfs;
                vpStatusTv.Text = string.Format(S["VocalVoiceprintCapturingFmt"], progress * 100f, remSec, livePeak);
                vpStatusTv.SetTextColor(OneUiTheme.FunctionalOrange);
                if (calibrateMicBtn != null) {
                    calibrateMicBtn.Text = string.Format(S["VocalVoiceprintCancelBtn"], remSec);
                    calibrateMicBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, OneUiTheme.FunctionalOrange, OneUiTheme.PillCornerDp);
                }
            } else {
                bool hasVp = PlayerEngine.VocalMixMatchStage.HasMicVoiceprint;
                float[] deltas = PlayerEngine.VocalMixMatchStage.GetActiveMatchEqDeltasDb();
                if (hasVp && deltas != null && deltas.Length >= 8) {
                    float low = (deltas[0] + deltas[1]) * 0.5f;
                    float mid = (deltas[2] + deltas[3] + deltas[4] + deltas[5]) * 0.25f;
                    float air = (deltas[6] + deltas[7]) * 0.5f;
                    vpStatusTv.Text = string.Format(S["VocalVoiceprintActiveFmt"], low, mid, air);
                    vpStatusTv.SetTextColor(OneUiTheme.IconSystemInfo);
                } else if (hasVp) {
                    vpStatusTv.Text = S["VocalVoiceprintWaitingSongDna"];
                    vpStatusTv.SetTextColor(OneUiTheme.IconSystemInfo);
                } else {
                    vpStatusTv.Text = S["VocalVoiceprintUncalibrated"];
                    vpStatusTv.SetTextColor(OneUiTheme.TextMuted);
                }
                if (calibrateMicBtn != null) {
                    calibrateMicBtn.Text = S["VocalVoiceprintCalibrateBtn"];
                    calibrateMicBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(
                        ui.Activity,
                        hasVp ? OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 76) : OneUiTheme.SurfaceCard,
                        OneUiTheme.PillCornerDp);
                }
            }

            if (analyzeDnaBtn != null) {
                analyzeDnaBtn.Text = ui.ShellState.isNeuralPrepRunning
                    ? string.Format(S["VocalDnaBusyBtn"], ui.ShellState.neuralPrepProgress)
                    : S["VocalDnaAnalyzeBtn"];
                Color dnaBg = ui.ShellState.isNeuralPrepRunning
                    ? OneUiTheme.FunctionalOrange
                    : (dna.IsExtractedFromSong ? OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 76) : OneUiTheme.SurfaceCard);
                analyzeDnaBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, dnaBg, OneUiTheme.PillCornerDp);
                analyzeDnaBtn.SetTextColor(ui.ShellState.isNeuralPrepRunning ? OneUiTheme.GetContrastingTextColor(dnaBg) : ColText);
            }

            if (resetVpBtn != null) {
                resetVpBtn.Visibility = PlayerEngine.VocalMixMatchStage.HasMicVoiceprint && !capturing
                    ? ViewStates.Visible
                    : ViewStates.Gone;
            }

            if (abCompareBtn != null) {
                bool dryBypass = PlayerEngine.VocalChainBypassed;
                abCompareBtn.Text = dryBypass ? S["VocalAbStateDry"] : S["VocalAbStateWet"];
                Color abBg = dryBypass ? OneUiTheme.FunctionalOrange : OneUiTheme.Primary;
                abCompareBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, abBg, OneUiTheme.PillCornerDp);
                abCompareBtn.SetTextColor(OneUiTheme.GetContrastingTextColor(abBg));
            }
            if (bypassSwitchRef != null && bypassSwitchRef.Checked != PlayerEngine.VocalChainBypassed) {
                bypassSwitchRef.Checked = PlayerEngine.VocalChainBypassed;
            }
        }

        analyzeDnaBtn = ui.Shell.Helpers.PillButton(S["VocalDnaAnalyzeBtn"], () => {
            if (!ui.IsUiAlive) {
                return;
            }
            ui.Neural.VocalDna?.PrepareSongVocalDnaAsync();
            RefreshModalLiveState();
        });
        analyzeDnaBtn.TextSize = 11.4f;
        analyzeDnaBtn.SetSingleLine(false);
        analyzeDnaBtn.SetMaxLines(2);
        analyzeDnaBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        dnaActionRow.AddView(analyzeDnaBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });

        calibrateMicBtn = ui.Shell.Helpers.PillButton(S["VocalVoiceprintCalibrateBtn"], () => {
            if (!ui.IsUiAlive || PlayerEngine == null) {
                return;
            }
            if (PlayerEngine.LiveMicBridge.IsCapturingVoiceprint) {
                PlayerEngine.CancelMicVoiceprintCalibration();
                PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine.IsLiveMonitoringOrCalibrating);
                RefreshModalLiveState();
                return;
            }
            ui.Shell.Permissions?.RequestRecordAudioPermissionIfNeeded();
            if (!Store.ProAudioEnabled) {
                Store.ProAudioEnabled = true;
            }
            if (!Store.LiveMicEnabled) {
                Store.LiveMicEnabled = true;
            }
            if (Store.LiveMicRoutingIndex == 0) {
                Store.LiveMicRoutingIndex = 1; // MonoChannel1
            }
            ProAudioCtrl?.ApplyAndRefreshProAudio();
            PlaybackStateManager?.NotifyLiveMicActive(true);
            PlayerEngine?.StartMicVoiceprintCalibration(VoiceprintDurationSec, result => {
                PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine?.IsLiveMonitoringOrCalibrating == true);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || PlayerEngine == null) {
                        return;
                    }
                    PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine.IsLiveMonitoringOrCalibrating);
                    if (result.IsValid && result.Profile != null) {
                        Store.SaveMicVoiceprintBands(result.Profile.BandEnergyDb);
                        VocalMacroSettings macros = Store.BuildVocalMacroSettings();
                        macros.Bypass = PlayerEngine.VocalChainBypassed;
                        PlayerEngine.VocalMixMatchStage.ApplyMicVoiceprint(result.Profile.BandEnergyDb, macros);
                        ui.Music.LyricsSing?.RefreshLyricsSingDockUi();
                        ui.Sound.XRay?.RefreshSpatialXRayHud();
                        ui.Shell.Explorer?.ShowToast(string.Format(
                            S["VocalVoiceprintSuccessToast"],
                            result.ActiveRmsDbfs,
                            result.ActiveWindowCount));
                    } else {
                        ui.Shell.Explorer?.ShowToast(string.Format(S["VocalVoiceprintTooQuietFmt"], result.ActiveRmsDbfs));
                    }
                    RefreshModalLiveState();
                });
            });
            RefreshModalLiveState();
        });
        calibrateMicBtn.TextSize = 11.4f;
        calibrateMicBtn.SetSingleLine(false);
        calibrateMicBtn.SetMaxLines(2);
        calibrateMicBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        dnaActionRow.AddView(calibrateMicBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        dnaCard.AddView(dnaActionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Action row 2: [Instant A/B Compare] [Reset Mic]
        LinearLayout abActionRow = ui.Shell.Helpers.HRow();
        abActionRow.BaselineAligned = false;
        abActionRow.SetGravity(GravityFlags.CenterVertical);
        abActionRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);

        abCompareBtn = ui.Shell.Helpers.PillButton(S["VocalAbStateWet"], () => {
            if (!ui.IsUiAlive || PlayerEngine == null) {
                return;
            }
            PlayerEngine.VocalChainBypassed = !PlayerEngine.VocalChainBypassed;
            ApplyAndRefreshVocalChain();
            RefreshModalLiveState();
        });
        abCompareBtn.TextSize = 11.6f;
        abCompareBtn.SetSingleLine(false);
        abCompareBtn.SetMaxLines(2);
        abCompareBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        abActionRow.AddView(abCompareBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        resetVpBtn = ui.Shell.Helpers.PillButton(S["VocalVoiceprintResetBtn"], () => {
            if (!ui.IsUiAlive || PlayerEngine == null) {
                return;
            }
            ui.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["VocalVoiceprintResetToast"],
                () => {
                    if (!ui.IsUiAlive || PlayerEngine == null) {
                        return;
                    }
                    Store.ClearMicVoiceprint();
                    VocalMacroSettings macros = Store.BuildVocalMacroSettings();
                    macros.Bypass = PlayerEngine.VocalChainBypassed;
                    PlayerEngine.VocalMixMatchStage.ClearMicVoiceprint(macros);
                    ui.Music.LyricsSing?.RefreshLyricsSingDockUi();
                    ui.Sound.XRay?.RefreshSpatialXRayHud();
                    ui.Shell.Explorer?.ShowToast(S["VocalVoiceprintResetToast"]);
                    RefreshModalLiveState();
                },
                confirmButtonText: S["VocalVoiceprintResetBtn"]);
        });
        resetVpBtn.TextSize = 11.4f;
        resetVpBtn.SetSingleLine(true);
        resetVpBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        abActionRow.AddView(resetVpBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = ui.Shell.Helpers.Dp(6) });
        dnaCard.AddView(abActionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        content.AddView(dnaCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Sound.PlayerTab.AddSwitchRow(content, S["ProAudioLiveMicTitle"], Store.LiveMicEnabled, v => {
            if (!ui.IsUiAlive) {
                return;
            }
            Store.LiveMicEnabled = v;
            if (v) {
                ui.Shell.Permissions?.RequestRecordAudioPermissionIfNeeded();
                if (!Store.ProAudioEnabled) {
                    Store.ProAudioEnabled = true;
                }
                if (Store.LiveMicRoutingIndex == 0) {
                    Store.LiveMicRoutingIndex = 1;
                }
            }
            ProAudioCtrl?.ApplyAndRefreshProAudio();
            RefreshModalLiveState();
        });
        ui.Shell.Helpers.AddDivider(content);

        ui.Sound.PlayerTab.AddSwitchRow(content, S["VocalEnableTitle"], Store.VocalMixMatchEnabled, v => {
            Store.VocalMixMatchEnabled = v;
            ApplyAndRefreshVocalChain();
            RefreshModalLiveState();
        });
        ui.Shell.Helpers.AddDivider(content);

        bypassSwitchRef = ui.Sound.PlayerTab.AddSwitchRow(content, S["VocalBypassAbTitle"], PlayerEngine?.VocalChainBypassed ?? false, v => {
            if (PlayerEngine != null) {
                PlayerEngine.VocalChainBypassed = v;
            }
            ApplyAndRefreshVocalChain();
            RefreshModalLiveState();
        });
        ui.Shell.Helpers.AddDivider(content);

        ui.Sound.PlayerTab.AddSliderRow(
            content,
            S["VocalMixMatchPctTitle"],
            0,
            100,
            Math.Clamp((int)MathF.Round(Store.VocalMixMatchPct), 0, 100),
            v => {
                Store.VocalMixMatchPct = v;
                ApplyAndRefreshVocalChain();
            },
            "%",
            defaultValue: 75);

        ui.Sound.PlayerTab.AddSliderRow(
            content,
            S["VocalReverbPctTitle"],
            0,
            150,
            Math.Clamp((int)MathF.Round(Store.VocalReverbPct), 0, 150),
            v => {
                Store.VocalReverbPct = v;
                ApplyAndRefreshVocalChain();
            },
            "%",
            defaultValue: 100);

        ui.Sound.PlayerTab.AddSliderRow(
            content,
            S["VocalDynamicsPctTitle"],
            0,
            150,
            Math.Clamp((int)MathF.Round(Store.VocalDynamicsPct), 0, 150),
            v => {
                Store.VocalDynamicsPct = v;
                ApplyAndRefreshVocalChain();
            },
            "%",
            defaultValue: 100);

        ui.Sound.PlayerTab.AddSliderRow(
            content,
            S["VocalWarmthPctTitle"],
            0,
            100,
            Math.Clamp((int)MathF.Round(Store.VocalWarmthPct), 0, 100),
            v => {
                Store.VocalWarmthPct = v;
                ApplyAndRefreshVocalChain();
            },
            "%",
            defaultValue: 35);

        ui.Sound.PlayerTab.AddSliderRow(
            content,
            S["VocalLevelDbTitle"],
            -18,
            12,
            Math.Clamp((int)MathF.Round(Store.VocalLevelDb), -18, 12),
            v => {
                Store.VocalLevelDb = v;
                ApplyAndRefreshVocalChain();
            },
            " dB",
            defaultValue: 0);

        ui.Shell.Helpers.AddDivider(content);
        ui.Sound.PlayerTab.AddSwitchRow(content, S["VocalSidechainGlueTitle"], Store.VocalSidechainPocketGlue, v => {
            Store.VocalSidechainPocketGlue = v;
            ApplyAndRefreshVocalChain();
        });
        ui.Shell.Helpers.AddDivider(content);
        ui.Sound.PlayerTab.AddSwitchRow(content, S["VocalNoiseGateTitle"], Store.VocalNoiseGate, v => {
            Store.VocalNoiseGate = v;
            ApplyAndRefreshVocalChain();
        });
        ui.Shell.Helpers.AddDivider(content);
        ui.Sound.PlayerTab.AddSwitchRow(content, S["VocalDeEsserTitle"], Store.VocalDeEsser, v => {
            Store.VocalDeEsser = v;
            ApplyAndRefreshVocalChain();
        });

        LinearLayout scarlettRow = ui.Shell.Helpers.HRow();
        scarlettRow.BaselineAligned = false;
        scarlettRow.SetGravity(GravityFlags.CenterVertical);
        scarlettRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        Button scarlettQuickBtn = ui.Shell.Helpers.PillButton(S["ScarlettControlsBtn"], () => {
            if (ui.IsUiAlive) ScarlettCtrl?.ShowScarlett2i2ControlsModal();
        });
        scarlettQuickBtn.SetSingleLine(true);
        scarlettQuickBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        scarlettRow.AddView(scarlettQuickBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        content.AddView(scarlettRow);

        RefreshModalLiveState();

        Dialog dlg = OneUiModalDialog.Show(
            ui.Activity,
            S["VocalModalTitle"],
            customContent: content,
            icon: OneUiIconType.Microphone,
            iconBadgeColor: OneUiTheme.Primary,
            positiveText: S["CloseBtn"],
            onHelp: () => { if (ui.IsUiAlive) ui.Settings.Core?.ShowModalGuidedHelp(S["VocalModalHelpTitle"], S["VocalModalHelpBody"], OneUiIconType.Microphone); },
            helpContentDesc: S["VocalModalHelpTitle"]);

        Handler handler = ui.UiHandler ?? ui.ShellState.uiHandler;
        if (dlg != null) {
            Java.Lang.Runnable pollRunnable = null;
            pollRunnable = new Java.Lang.Runnable(() => {
                if (dialogClosed || !ui.IsUiAlive) {
                    return;
                }
                RefreshModalLiveState();
                handler?.PostDelayed(pollRunnable, 250);
            });
            handler?.PostDelayed(pollRunnable, 250);

            dlg.DismissEvent += (_, _) => {
                dialogClosed = true;
                if (pollRunnable != null) {
                    handler?.RemoveCallbacks(pollRunnable);
                }
                if (PlayerEngine?.LiveMicBridge?.IsCapturingVoiceprint == true) {
                    CancelMicCalibAndNotify();
                }
            };
        } else {
            dialogClosed = true;
        }
    }

    /// <summary>Cancels any active mic voiceprint calibration and updates live-mic active notification.</summary>
    public void CancelMicCalibAndNotify() {
        PlayerEngine?.CancelMicVoiceprintCalibration();
        PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine?.IsLiveMonitoringOrCalibrating == true);
    }
}
