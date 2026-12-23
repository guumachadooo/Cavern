using Android.Views;
using Android.Widget;

using Cavern.Filters;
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
/// Orchestrates Spatial Settings cards (delegating Externalization/XTC and HRTF Wizard),
/// manages MagLS Ambisonics, Biometric ITD, HpTF Ear-Canal Notch personalization,
/// and plays HpTF calibration test tones.
/// </summary>
public sealed class SettingsSpatialController {
    readonly MainUiContext ui;

    LinearLayout biometricItdDetailsSection;
    LinearLayout hptfNotchDetailsSection;

    /// <summary>Initializes a new <see cref="SettingsSpatialController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsSpatialController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    RealtimePlayerEngine playerEngine => ui.PlayerEngine;
    AndroidStrings S => ui.S;

    SettingsExternalizationController Externalization =>
        ui.Controllers.GetOrCreate(() => new SettingsExternalizationController(ui));

    SettingsSpatialWizardController Wizard =>
        ui.Controllers.GetOrCreate(() => new SettingsSpatialWizardController(ui));

    SettingsHeadphonesBinauralController Binaural =>
        ui.Controllers.GetOrCreate(() => new SettingsHeadphonesBinauralController(ui));

    /// <summary>Builds all Spatial category cards in order (Slot 5A, Slot 5B, Transaural XTC).</summary>
    public void BuildSettingsSpatialCards() {
        Externalization.BuildExternalizationCard();
        BuildPersonalizationCard();
        Externalization.BuildTransauralXtcCard();
    }

    void BuildPersonalizationCard() {
        // MagLS Ambisonics, Woodworth-Schlosberg Biometric ITD & HpTF Ear-Canal Notch
        LinearLayout slot5bCard = ui.Shell.Helpers.Card(S["Slot5BCardTitle"], OneUiIconType.Headphones, OneUiTheme.IconSpatial);
        ui.SettingsRefs.slot5bCardRef = slot5bCard;

        ui.SettingsRefs.personalizationStatusText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        ui.SettingsRefs.personalizationStatusText.SetSingleLine(true);
        ui.SettingsRefs.personalizationStatusText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        slot5bCard.AddView(ui.SettingsRefs.personalizationStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.SettingsRefs.magLsModeSelector = new OneUiInlineSelector(ui.Activity, S["MagLsModeTitle"]);
        string[] magLsLabels = [
            S["MagLsModeOff"],
            S["MagLsModeO1"],
            S["MagLsModeO2"],
            S["MagLsModeO3"]
        ];
        ui.SettingsRefs.magLsModeSelector.SetItems(magLsLabels, Math.Clamp(store.MagLsModeIndex, 0, magLsLabels.Length - 1));
        ui.SettingsRefs.magLsModeSelector.SelectionChanged += pos => {
            store.MagLsModeIndex = pos;
            ApplyAndRefreshPersonalization(rebuildHrir: true);
        };
        slot5bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.magLsModeSelector, S["MagLsModeTitle"].TrimEnd(':'), S["TipMagLsMode"], bottomMarginDp: 8));

        ui.SettingsRefs.magLsCutoffSelector = new OneUiInlineSelector(ui.Activity, S["MagLsCutoffTitle"]);
        string[] magLsCutoffLabels = [S["MagLsCutoffAuto"], "1.5 kHz", "2.5 kHz", "3.5 kHz", "5.0 kHz"];
        ui.SettingsRefs.magLsCutoffSelector.SetItems(magLsCutoffLabels, ResolveMagLsCutoffIndex(store.MagLsCutoffHz));
        ui.SettingsRefs.magLsCutoffSelector.SelectionChanged += pos => {
            int safe = Math.Clamp(pos, 0, CavernizeAndroid.Ui.SettingsPresetConstants.MagLsCutoffPresets.Length - 1);
            store.MagLsCutoffHz = CavernizeAndroid.Ui.SettingsPresetConstants.MagLsCutoffPresets[safe];
            ApplyAndRefreshPersonalization(rebuildHrir: true);
        };
        slot5bCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.magLsCutoffSelector, S["MagLsCutoffTitle"].TrimEnd(':'), S["TipMagLsCutoff"], bottomMarginDp: 8));

        ui.Shell.Helpers.AddDivider(slot5bCard);
        ui.SettingsRefs.biometricItdSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot5bCard, S["BiometricItdEnableTitle"], store.BiometricItdEnabled, v => {
            store.BiometricItdEnabled = v;
            ApplyAndRefreshPersonalization(rebuildHrir: true);
        }, helpBody: S["TipBiometricItd"]);

        biometricItdDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.BiometricItdEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        (ui.SettingsRefs.headWidthBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            biometricItdDetailsSection,
            S["HeadWidthTitle"],
            130,
            180,
            Math.Clamp((int)Math.Round(store.HeadWidthCm * 10f), 130, 180),
            v => {
                store.HeadWidthCm = v * 0.1f;
                if (ui.SettingsRefs.headWidthBar != null) {
                    ui.SettingsRefs.headWidthBar.ValueText = FormatHeadWidthLabel(store.HeadWidthCm, store.ManualItdOffsetUs);
                    ui.SettingsRefs.headWidthBar.Invalidate();
                }
                ApplyAndRefreshPersonalization(rebuildHrir: store.BiometricItdEnabled);
            },
            " mm",
            defaultValue: 155,
            helpBody: S["TipHeadWidth"]);
        if (ui.SettingsRefs.headWidthBar != null) {
            ui.SettingsRefs.headWidthBar.ValueText = FormatHeadWidthLabel(store.HeadWidthCm, store.ManualItdOffsetUs);
        }

        (ui.SettingsRefs.manualItdBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            biometricItdDetailsSection,
            S["ManualItdOffsetTitle"],
            -120,
            120,
            Math.Clamp((int)Math.Round(store.ManualItdOffsetUs), -120, 120),
            v => {
                store.ManualItdOffsetUs = v;
                if (ui.SettingsRefs.headWidthBar != null) {
                    ui.SettingsRefs.headWidthBar.ValueText = FormatHeadWidthLabel(store.HeadWidthCm, store.ManualItdOffsetUs);
                    ui.SettingsRefs.headWidthBar.Invalidate();
                }
                ApplyAndRefreshPersonalization(rebuildHrir: store.BiometricItdEnabled);
            },
            " µs",
            defaultValue: 0);

        slot5bCard.AddView(biometricItdDetailsSection);
        ui.Shell.Helpers.AddDivider(slot5bCard);
        ui.SettingsRefs.hptfNotchSwitch = ui.Sound.PlayerTab.AddSwitchRow(slot5bCard, S["HptfNotchEnableTitle"], store.HptfNotchEnabled, v => {
            store.HptfNotchEnabled = v;
            ApplyAndRefreshPersonalization(rebuildHrir: false);
        }, helpBody: S["TipHptfNotch"]);

        hptfNotchDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.HptfNotchEnabled ? ViewStates.Visible : ViewStates.Gone
        };

        (ui.SettingsRefs.hptfFreqBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            hptfNotchDetailsSection,
            S["HptfFreqTitle"],
            6000,
            10000,
            Math.Clamp((int)Math.Round(store.HptfNotchFreqHz), 6000, 10000),
            v => {
                store.HptfNotchFreqHz = v;
                ApplyAndRefreshPersonalization(rebuildHrir: false);
            },
            " Hz",
            defaultValue: 8000);

        (ui.SettingsRefs.hptfGainBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            hptfNotchDetailsSection,
            S["HptfGainTitle"],
            -12,
            0,
            Math.Clamp((int)Math.Round(store.HptfNotchGainDb), -12, 0),
            v => {
                store.HptfNotchGainDb = v;
                ApplyAndRefreshPersonalization(rebuildHrir: false);
            },
            " dB",
            defaultValue: -4);

        (ui.SettingsRefs.hptfQBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            hptfNotchDetailsSection,
            S["HptfQTitle"],
            3,
            16,
            Math.Clamp((int)Math.Round(store.HptfNotchQ), 3, 16),
            v => {
                store.HptfNotchQ = v;
                ApplyAndRefreshPersonalization(rebuildHrir: false);
            },
            "",
            defaultValue: 8);

        LinearLayout slot5bRow1 = ui.Shell.Helpers.HRow();
        slot5bRow1.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
        Button wizardBtn = ui.Shell.Helpers.PrimaryButton(S["HrtfWizLaunchBtn"], Wizard.ShowPerceptualHrtfWizardDialog);
        Button toneBtn = ui.Shell.Helpers.PillButton(S["HptfToneTestBtn"], () => PlayHptfTestToneAsync(sweep: false));
        slot5bRow1.AddView(wizardBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.25f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        slot5bRow1.AddView(toneBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        hptfNotchDetailsSection.AddView(slot5bRow1, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        LinearLayout slot5bRow2 = ui.Shell.Helpers.HRow();
        slot5bRow2.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        Button sweepBtn = ui.Shell.Helpers.PillButton(S["HptfSweepTestBtn"], () => PlayHptfTestToneAsync(sweep: true));
        Button import5bBtn = ui.Shell.Helpers.PillButton(S["Slot5BImportBtn"], Binaural.LaunchCustomHrirImporter);
        slot5bRow2.AddView(sweepBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        slot5bRow2.AddView(import5bBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f));
        hptfNotchDetailsSection.AddView(slot5bRow2, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        slot5bCard.AddView(hptfNotchDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(slot5bCard, categoryIndex: 1, isProOnly: true, "hrtf personalization magls ambisonics biometric itd head width hptf notch wizard");
    }

    /// <summary>Formats the head width slider readout with computed Woodworth ITD microseconds.</summary>
    public static string FormatHeadWidthLabel(float headWidthCm, float manualOffsetUs) {
        double itdUs = BiometricItdScaler.ComputeWoodworthItdUs(90.0, 0.0, headWidthCm) + manualOffsetUs;
        return $"{headWidthCm:0.0} cm ({itdUs:0} µs)";
    }

    /// <summary>Applies personalization parameters and debounces HRIR rebuilds when required.</summary>
    public void ApplyAndRefreshPersonalization(bool rebuildHrir) {
        if (store == null || playerEngine == null) {
            return;
        }
        playerEngine.ApplyPersonalizationConfig(store.BuildPersonalizationConfig());
        if (!rebuildHrir) {
            BinauralProfileService.SyncToSceneHub(playerEngine.SceneHub, store, S);
            RefreshPersonalizationUi();
            return;
        }

        int seq = Interlocked.Increment(ref ui.SettingsRefs.personalizationRebuildSeq);
        _ = Task.Run(async () => {
            await Task.Delay(80);
            if (seq != Volatile.Read(ref ui.SettingsRefs.personalizationRebuildSeq) || ui.ShellState.uiDestroyed) {
                return;
            }
            playerEngine?.RequestSmoothTransition();
            bool ok = BinauralProfileService.ApplyPersonalization(ui.Activity, store, out string err);
            Host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) {
                    return;
                }
                if (ok) {
                    if (playerEngine != null) {
                        BinauralProfileService.SyncToSceneHub(playerEngine.SceneHub, store, S);
                    }
                    Binaural.RefreshBinauralProfileUi();
                    RefreshPersonalizationUi();
                    ui.Music.Modals.RefreshMusicPlayerControlsUi();
                    ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
                } else if (!string.IsNullOrEmpty(err)) {
                    ui.Shell.Helpers.ShowError(err);
                }
            });
        });
    }

    /// <summary>Resolves the nearest MagLS cutoff selector index for <paramref name="cutoffHz"/>.</summary>
    public static int ResolveMagLsCutoffIndex(float cutoffHz) {
        if (cutoffHz <= 0f) {
            return 0;
        }
        int bestIdx = 1;
        float bestDiff = float.MaxValue;
        for (int i = 1; i < CavernizeAndroid.Ui.SettingsPresetConstants.MagLsCutoffPresets.Length; i++) {
            float diff = MathF.Abs(cutoffHz - CavernizeAndroid.Ui.SettingsPresetConstants.MagLsCutoffPresets[i]);
            if (diff < bestDiff) {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    /// <summary>Synchronizes personalization widgets and diagnostics summary text.</summary>
    public void RefreshPersonalizationUi() {
        if (biometricItdDetailsSection != null && store != null) {
            biometricItdDetailsSection.Visibility = store.BiometricItdEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (hptfNotchDetailsSection != null && store != null) {
            hptfNotchDetailsSection.Visibility = store.HptfNotchEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        if (ui.SettingsRefs.magLsModeSelector != null) {
            int mIdx = Math.Clamp(store.MagLsModeIndex, 0, 3);
            if (ui.SettingsRefs.magLsModeSelector.SelectedIndex != mIdx) {
                ui.SettingsRefs.magLsModeSelector.SetSelection(mIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.magLsCutoffSelector != null) {
            int cIdx = ResolveMagLsCutoffIndex(store.MagLsCutoffHz);
            if (ui.SettingsRefs.magLsCutoffSelector.SelectedIndex != cIdx) {
                ui.SettingsRefs.magLsCutoffSelector.SetSelection(cIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.biometricItdSwitch != null && ui.SettingsRefs.biometricItdSwitch.Checked != store.BiometricItdEnabled) {
            ui.SettingsRefs.biometricItdSwitch.Checked = store.BiometricItdEnabled;
        }
        if (ui.SettingsRefs.headWidthBar != null) {
            int mm = Math.Clamp((int)Math.Round(store.HeadWidthCm * 10f), 130, 180);
            if (ui.SettingsRefs.headWidthBar.Progress != mm - 130) {
                ui.SettingsRefs.headWidthBar.Progress = mm - 130;
            }
            ui.SettingsRefs.headWidthBar.ValueText = FormatHeadWidthLabel(store.HeadWidthCm, store.ManualItdOffsetUs);
            ui.SettingsRefs.headWidthBar.Invalidate();
        }
        if (ui.SettingsRefs.manualItdBar != null) {
            int offsetUs = Math.Clamp((int)Math.Round(store.ManualItdOffsetUs), -120, 120);
            if (ui.SettingsRefs.manualItdBar.Progress != offsetUs + 120) {
                ui.SettingsRefs.manualItdBar.Progress = offsetUs + 120;
            }
        }
        if (ui.SettingsRefs.hptfNotchSwitch != null && ui.SettingsRefs.hptfNotchSwitch.Checked != store.HptfNotchEnabled) {
            ui.SettingsRefs.hptfNotchSwitch.Checked = store.HptfNotchEnabled;
        }
        if (ui.SettingsRefs.hptfFreqBar != null) {
            int hz = Math.Clamp((int)Math.Round(store.HptfNotchFreqHz), 6000, 10000);
            if (ui.SettingsRefs.hptfFreqBar.Progress != hz - 6000) {
                ui.SettingsRefs.hptfFreqBar.Progress = hz - 6000;
            }
        }
        if (ui.SettingsRefs.hptfGainBar != null) {
            int db = Math.Clamp((int)Math.Round(store.HptfNotchGainDb), -12, 0);
            if (ui.SettingsRefs.hptfGainBar.Progress != db + 12) {
                ui.SettingsRefs.hptfGainBar.Progress = db + 12;
            }
        }
        if (ui.SettingsRefs.hptfQBar != null) {
            int q = Math.Clamp((int)Math.Round(store.HptfNotchQ), 3, 16);
            if (ui.SettingsRefs.hptfQBar.Progress != q - 3) {
                ui.SettingsRefs.hptfQBar.Progress = q - 3;
            }
        }
        if (ui.SettingsRefs.personalizationStatusText != null) {
            HrtfPersonalizationDiagnostics diag = BinauralProfileService.BuildMergedDiagnostics(store);
            if (!store.HeadphoneVirtualizer) {
                ui.SettingsRefs.personalizationStatusText.Text = S["PersStatusDirect"];
                ui.SettingsRefs.personalizationStatusText.SetTextColor(OneUiTheme.TextMuted);
            } else if (diag.IsBrirBypassed) {
                ui.SettingsRefs.personalizationStatusText.Text = S["PersStatusBrirGuard"];
                ui.SettingsRefs.personalizationStatusText.SetTextColor(OneUiTheme.PeachText);
            } else {
                string magPart = diag.IsMagLsActive
                    ? $"MagLS O{diag.MagLsOrder} ({diag.MagLsCutoffHz:0} Hz, {diag.MagLsHfErrorDb:0.00} dB)"
                    : S["MagLsDirectHrirTag"];
                string itdPart = diag.IsBiometricItdActive
                    ? $"ITD {diag.MaxLateralItdUs:0} µs ({diag.ItdDeltaAt90DegUs:+0;-0;0})"
                    : $"ITD Ref ({diag.MaxLateralItdUs:0} µs)";
                string hptfPart = diag.IsHptfNotchActive
                    ? $"HpTF {diag.HptfNotchFreqHz * 0.001f:0.0}k {diag.HptfNotchGainDb:0.#} dB"
                    : S["HptfOffTag"];
                ui.SettingsRefs.personalizationStatusText.Text = string.Format(S["PersStatusSummary"], magPart, itdPart, hptfPart);
                bool anyActive = diag.IsMagLsActive || diag.IsBiometricItdActive || diag.IsHptfNotchActive;
                ui.SettingsRefs.personalizationStatusText.SetTextColor(anyActive ? OneUiTheme.PrimaryHigh : OneUiTheme.TextSub);
            }
        }
    }

    /// <summary>Plays a synthetic HpTF ear-canal calibration tone or frequency sweep.</summary>
    public void PlayHptfTestToneAsync(bool sweep) {
        const int sr = 48000;
        float[] stereo = sweep
            ? HptfNotchFilter.GenerateCalibrationSweepStereo(
                HptfNotchFilter.MinFrequencyHz,
                HptfNotchFilter.MaxFrequencyHz,
                sr,
                4.0)
            : HptfNotchFilter.GenerateCalibrationToneStereo(store.HptfNotchFreqHz, sr, 2.2f);
        if (store.HptfNotchEnabled && store.HptfNotchGainDb < -0.05f) {
            HptfNotchFilter liveNotch = new(sr, 2);
            liveNotch.SetParameters(true, store.HptfNotchFreqHz, store.HptfNotchGainDb, store.HptfNotchQ);
            liveNotch.ProcessInterleaved(stereo, 0, stereo.Length / 2, 2);
        }
        ui.Shell.Explorer.ShowToast(sweep
            ? S["HptfSweepPlayingToast"]
            : string.Format(S["HptfTonePlayingToast"], store.HptfNotchFreqHz));
        PlayStereoFloatBufferAsync(stereo, sr);
    }

    /// <summary>Cancels and disposes any active calibration tone playback.</summary>
    public void StopCalibrationTonePlayback() => StopCalibrationTonePlayback(Host);

    /// <summary>Cancels and disposes any active calibration tone playback on <paramref name="host"/>.</summary>
    public static void StopCalibrationTonePlayback(MainActivity host) {
        if (host == null) {
            return;
        }
        CancellationTokenSource prev = Interlocked.Exchange(ref host.Ui.SettingsRefs.calibrationAudioCts, null);
        if (prev != null) {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
    }

    /// <summary>Streams a stereo PCM-float buffer through an Android <see cref="Android.Media.AudioTrack"/>.</summary>
    public void PlayStereoFloatBufferAsync(float[] stereo, int sampleRate) {
        if (stereo == null || stereo.Length < 2) {
            return;
        }
        StopCalibrationTonePlayback();
        CancellationTokenSource cts = new();
        ui.SettingsRefs.calibrationAudioCts = cts;
        CancellationToken token = cts.Token;

        _ = Task.Run(() => {
            Android.Media.AudioTrack track = null;
            try {
                int minBytes = Android.Media.AudioTrack.GetMinBufferSize(
                    sampleRate,
                    Android.Media.ChannelOut.Stereo,
                    Android.Media.Encoding.PcmFloat);
                if (minBytes <= 0) {
                    return;
                }
                Android.Media.AudioAttributes attrs = new Android.Media.AudioAttributes.Builder()
                    .SetUsage(Android.Media.AudioUsageKind.Media)
                    .SetContentType(Android.Media.AudioContentType.Music)
                    .Build();
                Android.Media.AudioFormat fmt = new Android.Media.AudioFormat.Builder()
                    .SetEncoding(Android.Media.Encoding.PcmFloat)
                    .SetChannelMask(Android.Media.ChannelOut.Stereo)
                    .SetSampleRate(sampleRate)
                    .Build();
                track = new Android.Media.AudioTrack.Builder()
                    .SetAudioAttributes(attrs)
                    .SetAudioFormat(fmt)
                    .SetTransferMode(Android.Media.AudioTrackMode.Stream)
                    .SetBufferSizeInBytes(Math.Max(minBytes, 4096 * 2 * sizeof(float)))
                    .Build();
                if (track.State != Android.Media.AudioTrackState.Initialized) {
                    return;
                }
                track.Play();
                int chunk = 2048 * 2;
                for (int offset = 0; offset < stereo.Length && !token.IsCancellationRequested; offset += chunk) {
                    int count = Math.Min(chunk, stereo.Length - offset);
                    track.Write(stereo, offset, count, Android.Media.WriteMode.Blocking);
                }
            } catch (Exception ex) {
                AppLogger.Warn($"Calibration audio playback interrupted: {ex.Message}");
            } finally {
                if (track != null) {
                    try { track.Stop(); } catch { }
                    try { track.Release(); } catch { }
                    try { track.Dispose(); } catch { }
                }
            }
        });
    }
}
