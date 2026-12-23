using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Category 3 Pro-Audio Full-Duplex USB / AAudio settings cards,
/// live mic routing, gain/monitor controls, RTT latency calibration, and Pro-Audio credits.
/// </summary>
public sealed class SettingsProAudioController {
    readonly MainUiContext ui;

    internal LinearLayout proAudioDetailsSection;
    internal LinearLayout proAudioLiveMicDetailsSection;
    internal OneUiInlineSelector proAudioMicSourceSelector;

    /// <summary>Initializes a new <see cref="SettingsProAudioController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsProAudioController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    AndroidAudioOutput AudioOutput => ui.AudioOutput;
    AudioDeviceProfileManager AudioDeviceProfileManager => ui.AudioDeviceProfileManager;
    UsbProAudioDeviceManager UsbProAudioManager => ui.UsbProAudioManager;
    PlaybackStateManager PlaybackStateManager => ui.PlaybackStateManager;
    AndroidStrings S => ui.S;

    SettingsVocalChainController VocalChainCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsVocalChainController(ui));

    SettingsScarlettController ScarlettCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsScarlettController(ui));

    /// <summary>Builds and registers the Pro-Audio Full-Duplex USB Engine settings card.</summary>
    public void BuildSettingsProAudioCards() {
        ProAudioMicSource savedMicSrc = (ProAudioMicSource)Math.Clamp(Store.ProAudioMicSource, 0, 2);
        if (AudioDeviceProfileManager != null) {
            AudioDeviceProfileManager.PreferredMicSource = savedMicSrc;
        }
        UsbProAudioManager?.UpdateMicSource(savedMicSrc);

        // Pro-Audio Full-Duplex USB Engine (Path B libusb UAC2 + Path A AAudio Exclusive + Scarlett 2i2)
        LinearLayout proAudioCard = ui.Shell.Helpers.Card(S["ProAudioCardTitle"], OneUiIconType.Sliders, OneUiTheme.IconSpatial);
        ui.SettingsRefs.proAudioEnabledSwitch = ui.Sound.PlayerTab.AddSwitchRow(proAudioCard, S["ProAudioEnableTitle"], Store.ProAudioEnabled, v => {
            Store.ProAudioEnabled = v;
            ApplyAndRefreshProAudio();
        }, helpBody: S["TipProAudioEngine"]);

        ui.SettingsRefs.proAudioStatusText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextPrimary);
        ui.SettingsRefs.proAudioStatusText.SetSingleLine(true);
        ui.SettingsRefs.proAudioStatusText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        proAudioCard.AddView(ui.SettingsRefs.proAudioStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(2)
        });

        ui.SettingsRefs.proAudioTelemetryText = ui.Shell.Helpers.Label("", 10.8f, OneUiTheme.TextMuted);
        ui.SettingsRefs.proAudioTelemetryText.SetSingleLine(false);
        ui.SettingsRefs.proAudioTelemetryText.SetMaxLines(2);
        ui.SettingsRefs.proAudioTelemetryText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        proAudioCard.AddView(ui.SettingsRefs.proAudioTelemetryText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        proAudioDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = Store.ProAudioEnabled ? ViewStates.Visible : ViewStates.Gone
        };
        ui.SettingsRefs.proAudioPathSelector = new OneUiInlineSelector(ui.Activity, S["ProAudioPathTitle"]);
        string[] proAudioPathLabels = [
            S["ProAudioPathAuto"],
            S["ProAudioPathB"],
            S["ProAudioPathA"],
            S["ProAudioPathLegacy"]
        ];
        ui.SettingsRefs.proAudioPathSelector.SetItems(proAudioPathLabels, Math.Clamp(Store.ProAudioPreferredPathIndex, 0, proAudioPathLabels.Length - 1));
        ui.SettingsRefs.proAudioPathSelector.SelectionChanged += pos => {
            Store.ProAudioPreferredPathIndex = pos;
            ApplyAndRefreshProAudio();
        };
        proAudioDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.proAudioPathSelector, S["ProAudioPathTitle"].TrimEnd(':'), S["TipProAudioPath"], bottomMarginDp: 8));

        ui.SettingsRefs.proAudioBufferSelector = new OneUiInlineSelector(ui.Activity, S["ProAudioBufferTitle"]);
        string[] proAudioBufLabels = [S["ProAudioBuf64"], S["ProAudioBuf128"], S["ProAudioBuf256"]];
        int initialBufIdx = Store.ProAudioBufferFrames <= 64 ? 0 : (Store.ProAudioBufferFrames <= 128 ? 1 : 2);
        ui.SettingsRefs.proAudioBufferSelector.SetItems(proAudioBufLabels, initialBufIdx);
        ui.SettingsRefs.proAudioBufferSelector.SelectionChanged += pos => {
            Store.ProAudioBufferFrames = pos == 0 ? 64 : (pos == 1 ? 128 : 256);
            ApplyAndRefreshProAudio();
        };
        proAudioDetailsSection.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.SettingsRefs.proAudioBufferSelector, S["ProAudioBufferTitle"].TrimEnd(':'), S["TipProAudioBuffer"], bottomMarginDp: 8));

        ui.SettingsRefs.proAudioSrSelector = new OneUiInlineSelector(ui.Activity, S["ProAudioSampleRateTitle"]);
        string[] proAudioSrLabels = [S["ProAudioSrAuto"], "44.1 kHz", "48 kHz", "96 kHz", "192 kHz"];
        int initialSrIdx = Array.IndexOf(CavernizeAndroid.Ui.SettingsPresetConstants.ProAudioSampleRateValues, Store.ProAudioLockedSampleRate);
        ui.SettingsRefs.proAudioSrSelector.SetItems(proAudioSrLabels, initialSrIdx >= 0 ? initialSrIdx : 0);
        ui.SettingsRefs.proAudioSrSelector.SelectionChanged += pos => {
            Store.ProAudioLockedSampleRate = CavernizeAndroid.Ui.SettingsPresetConstants.ProAudioSampleRateValues[Math.Clamp(pos, 0, CavernizeAndroid.Ui.SettingsPresetConstants.ProAudioSampleRateValues.Length - 1)];
            ApplyAndRefreshProAudio();
        };
        proAudioDetailsSection.AddView(ui.SettingsRefs.proAudioSrSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Shell.Helpers.AddDivider(proAudioDetailsSection);
        ui.SettingsRefs.proAudioLiveMicSwitch = ui.Sound.PlayerTab.AddSwitchRow(proAudioDetailsSection, S["ProAudioLiveMicTitle"], Store.LiveMicEnabled, v => {
            Store.LiveMicEnabled = v;
            if (v) {
                ui.Shell.Permissions.RequestRecordAudioPermissionIfNeeded();
                if (!Store.ProAudioEnabled) {
                    Store.ProAudioEnabled = true;
                }
            }
            ApplyAndRefreshProAudio();
        }, helpBody: S["TipProAudioLiveMic"]);

        proAudioLiveMicDetailsSection = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = (Store.ProAudioEnabled && Store.LiveMicEnabled) ? ViewStates.Visible : ViewStates.Gone
        };

        proAudioMicSourceSelector = new OneUiInlineSelector(ui.Activity, S["ProAudioMicSourceTitle"]);
        string[] micSourceLabels = [
            S["ProAudioMicSrcPhone"],
            S["ProAudioMicSrcUsb"],
            S["ProAudioMicSrcAuto"]
        ];
        proAudioMicSourceSelector.SetItems(micSourceLabels, Math.Clamp(Store.ProAudioMicSource, 0, micSourceLabels.Length - 1));
        proAudioMicSourceSelector.SelectionChanged += pos => {
            ApplyMicSourceSelection((ProAudioMicSource)Math.Clamp(pos, 0, 2));
        };
        proAudioLiveMicDetailsSection.AddView(proAudioMicSourceSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        ui.SettingsRefs.proAudioMicRouteSelector = new OneUiInlineSelector(ui.Activity, S["ProAudioMicRouteTitle"]);
        string[] micRouteLabels = [
            S["ProAudioMicOff"],
            S["ProAudioMicCh1"],
            S["ProAudioMicCh2"],
            S["ProAudioMicStereo"]
        ];
        ui.SettingsRefs.proAudioMicRouteSelector.SetItems(micRouteLabels, Math.Clamp(Store.LiveMicRoutingIndex, 0, micRouteLabels.Length - 1));
        ui.SettingsRefs.proAudioMicRouteSelector.SelectionChanged += pos => {
            Store.LiveMicRoutingIndex = pos;
            ApplyAndRefreshProAudio();
        };
        proAudioLiveMicDetailsSection.AddView(ui.SettingsRefs.proAudioMicRouteSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        (ui.SettingsRefs.proAudioMicGainBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            proAudioLiveMicDetailsSection,
            S["ProAudioMicGainTitle"],
            -18,
            24,
            Math.Clamp((int)MathF.Round(Store.LiveMicInputGainDb), -18, 24),
            v => {
                Store.LiveMicInputGainDb = v;
                ApplyAndRefreshProAudio();
            },
            " dB",
            defaultValue: 0);

        (ui.SettingsRefs.proAudioMicMonitorBar, _) = ui.Sound.PlayerTab.AddSliderRow(
            proAudioLiveMicDetailsSection,
            S["ProAudioMicMonitorTitle"],
            0,
            125,
            Math.Clamp((int)MathF.Round(Store.LiveMicMonitorLevel * 100f), 0, 125),
            v => {
                Store.LiveMicMonitorLevel = v * 0.01f;
                ApplyAndRefreshProAudio();
            },
            "%",
            defaultValue: 85);

        LinearLayout proAudioRow1 = ui.Shell.Helpers.HRow();
        ui.SettingsRefs.proAudioGrantUsbBtn = ui.Shell.Helpers.PillButton(S["ProAudioGrantUsbBtn"], () => {
            if (UsbProAudioManager != null && UsbProAudioManager.RequestUsbPermission()) {
                ui.Shell.Explorer.ShowToast(S["ProAudioUsbRequestedToast"]);
            } else {
                ui.Shell.Explorer.ShowToast(S["ProAudioUsbNoDeviceToast"]);
            }
            RefreshProAudioUi();
        }, active: true);
        Button calibrateRttBtn = ui.Shell.Helpers.PillButton(S["ProAudioCalibrateRttBtn"], ShowCalibrateRttModal);
        proAudioRow1.AddView(ui.SettingsRefs.proAudioGrantUsbBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.05f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        proAudioRow1.AddView(calibrateRttBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.95f));
        proAudioLiveMicDetailsSection.AddView(proAudioRow1, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        LinearLayout proAudioRow2 = ui.Shell.Helpers.HRow();
        ui.SettingsRefs.proAudioScarlettBtn = ui.Shell.Helpers.PillButton(S["ScarlettControlsBtn"], ScarlettCtrl.ShowScarlett2i2ControlsModal);
        ui.SettingsRefs.proAudioVocalChainBtn = ui.Shell.Helpers.PillButton(S["ProAudioVocalChainBtn"], VocalChainCtrl.ShowAutoVocalMixMatchModal, active: true);
        proAudioRow2.AddView(ui.SettingsRefs.proAudioScarlettBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        proAudioRow2.AddView(ui.SettingsRefs.proAudioVocalChainBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        proAudioLiveMicDetailsSection.AddView(proAudioRow2, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        LinearLayout proAudioRow3 = ui.Shell.Helpers.HRow();
        Button proAudioCreditsBtn = ui.Shell.Helpers.PillButton(S["ProAudioCreditsBtn"], ShowProAudioCreditsModal);
        proAudioRow3.AddView(proAudioCreditsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        proAudioLiveMicDetailsSection.AddView(proAudioRow3, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        proAudioDetailsSection.AddView(proAudioLiveMicDetailsSection);
        proAudioCard.AddView(proAudioDetailsSection);
        ui.Settings.HubNav.RegisterSettingsCard(proAudioCard, categoryIndex: 3, isProOnly: true, "pro audio usb aaudio libusb uac2 microphone live mic vocal mix match focusrite scarlett 2i2 4i4 rtt");
    }

    /// <summary>Updates the preferred microphone source and refreshes Pro-Audio routing.</summary>
    public void ApplyMicSourceSelection(ProAudioMicSource src, bool showFeedbackToast = false) {
        if (Store == null) {
            return;
        }
        int clamped = Math.Clamp((int)src, 0, 2);
        ProAudioMicSource clean = (ProAudioMicSource)clamped;
        Store.ProAudioMicSource = clamped;
        if (AudioDeviceProfileManager != null) {
            AudioDeviceProfileManager.PreferredMicSource = clean;
            if (AudioDeviceProfileManager.CurrentDevice != null) {
                AudioOutput?.UpdateOutputRoute(AudioDeviceProfileManager.CurrentDevice);
            }
        }
        UsbProAudioManager?.UpdateMicSource(clean);
        ApplyAndRefreshProAudio();
        if (showFeedbackToast) {
            string label = clean switch {
                ProAudioMicSource.UsbInterfaceMic => S["ProAudioMicSrcUsb"],
                ProAudioMicSource.Auto => S["ProAudioMicSrcAuto"],
                _ => S["ProAudioMicSrcPhone"]
            };
            ui.Shell.Explorer.ShowToast(string.Format(S["ProAudioMicSrcSwitchedToast"], label));
        }
    }

    /// <summary>Applies current Pro-Audio duplex configuration and syncs all Pro-Audio widgets.</summary>
    public void ApplyAndRefreshProAudio() {
        if (Store == null) {
            return;
        }
        ProAudioDuplexConfig cfg = Store.BuildProAudioConfig();
        AudioOutput?.ApplyProAudioConfig(cfg);
        if (cfg.Enabled && cfg.LiveMicEnabled && AudioOutput != null) {
            AudioOutput.Start();
        }
        bool liveMicActive = (cfg.Enabled && cfg.LiveMicEnabled && cfg.MicRouting != LiveMicRoutingMode.Off) ||
                             (PlayerEngine?.IsLiveMonitoringOrCalibrating ?? false);
        PlaybackStateManager?.NotifyLiveMicActive(liveMicActive);
        RefreshProAudioUi();
    }

    /// <summary>Synchronizes Pro-Audio card controls, status line, telemetry, and Sing Dock widgets.</summary>
    public void RefreshProAudioUi() {
        if (proAudioDetailsSection != null && Store != null) {
            proAudioDetailsSection.Visibility = Store.ProAudioEnabled ? ViewStates.Visible : ViewStates.Gone;
        }
        if (proAudioLiveMicDetailsSection != null && Store != null) {
            proAudioLiveMicDetailsSection.Visibility = (Store.ProAudioEnabled && Store.LiveMicEnabled) ? ViewStates.Visible : ViewStates.Gone;
        }
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        if (ui.SettingsRefs.proAudioEnabledSwitch != null && ui.SettingsRefs.proAudioEnabledSwitch.Checked != Store.ProAudioEnabled) {
            ui.SettingsRefs.proAudioEnabledSwitch.Checked = Store.ProAudioEnabled;
        }
        if (ui.SettingsRefs.proAudioLiveMicSwitch != null && ui.SettingsRefs.proAudioLiveMicSwitch.Checked != Store.LiveMicEnabled) {
            ui.SettingsRefs.proAudioLiveMicSwitch.Checked = Store.LiveMicEnabled;
        }
        if (ui.SettingsRefs.proAudioPathSelector != null) {
            int pIdx = Math.Clamp(Store.ProAudioPreferredPathIndex, 0, 3);
            if (ui.SettingsRefs.proAudioPathSelector.SelectedIndex != pIdx) {
                ui.SettingsRefs.proAudioPathSelector.SetSelection(pIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.proAudioBufferSelector != null) {
            int bIdx = Store.ProAudioBufferFrames <= 64 ? 0 : (Store.ProAudioBufferFrames <= 128 ? 1 : 2);
            if (ui.SettingsRefs.proAudioBufferSelector.SelectedIndex != bIdx) {
                ui.SettingsRefs.proAudioBufferSelector.SetSelection(bIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.proAudioSrSelector != null) {
            int srIdx = Array.IndexOf(CavernizeAndroid.Ui.SettingsPresetConstants.ProAudioSampleRateValues, Store.ProAudioLockedSampleRate);
            int safeSrIdx = srIdx >= 0 ? srIdx : 0;
            if (ui.SettingsRefs.proAudioSrSelector.SelectedIndex != safeSrIdx) {
                ui.SettingsRefs.proAudioSrSelector.SetSelection(safeSrIdx, notify: false);
            }
        }
        if (proAudioMicSourceSelector != null) {
            int srcIdx = Math.Clamp(Store.ProAudioMicSource, 0, 2);
            if (proAudioMicSourceSelector.SelectedIndex != srcIdx) {
                proAudioMicSourceSelector.SetSelection(srcIdx, notify: false);
            }
        }
        if (ui.SettingsRefs.proAudioMicRouteSelector != null) {
            int mIdx = Math.Clamp(Store.LiveMicRoutingIndex, 0, 3);
            if (ui.SettingsRefs.proAudioMicRouteSelector.SelectedIndex != mIdx) {
                ui.SettingsRefs.proAudioMicRouteSelector.SetSelection(mIdx, notify: false);
            }
        }
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.proAudioMicGainBar, (int)MathF.Round(Store.LiveMicInputGainDb), -18, 24, " dB");
        CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(ui.SettingsRefs.proAudioMicMonitorBar, (int)MathF.Round(Store.LiveMicMonitorLevel * 100f), 0, 125, "%");

        ProAudioDuplexDiagnostics diag =
            AudioOutput?.ProAudioDiagnostics ?? ProAudioDuplexDiagnostics.Default;
        UsbProAudioDeviceSnapshot usbSnap = UsbProAudioManager?.CurrentSnapshot;

        if (ui.SettingsRefs.proAudioStatusText != null) {
            string backendLabel = diag.ActiveBackend switch {
                ActiveProAudioBackendKind.LibUsbUac2Direct => S["ProAudioBackendPathB"],
                ActiveProAudioBackendKind.AAudioOboeFullDuplex => S["ProAudioBackendPathA"],
                _ => S["ProAudioBackendLegacy"]
            };
            string calTag = diag.IsLatencyCalibrated ? S["ProAudioCalibratedTag"] : string.Empty;
            string nextStatus = string.Format(
                S["ProAudioStatusFormat"],
                backendLabel,
                diag.SampleRate / 1000.0,
                diag.BitDepth,
                diag.BufferFrames,
                diag.RoundTripLatencyMs,
                calTag);
            if (!string.Equals(ui.SettingsRefs.proAudioStatusText.Text, nextStatus, StringComparison.Ordinal)) {
                ui.SettingsRefs.proAudioStatusText.Text = nextStatus;
                ui.SettingsRefs.proAudioStatusText.SetTextColor(
                    diag.ActiveBackend == ActiveProAudioBackendKind.LibUsbUac2Direct
                        ? OneUiTheme.IconSystemInfo
                        : (diag.ActiveBackend == ActiveProAudioBackendKind.AAudioOboeFullDuplex
                            ? OneUiTheme.Primary
                            : OneUiTheme.TextSub));
            }
        }

        if (ui.SettingsRefs.proAudioTelemetryText != null) {
            string nextTel;
            Color nextCol;
            if (usbSnap != null && usbSnap.IsAttached && !usbSnap.HasPermission) {
                nextTel = string.Format(S["ProAudioUsbWaitingPerm"], usbSnap.DisplayName);
                nextCol = OneUiTheme.PeachText;
            } else if (!Store.ProAudioEnabled && (usbSnap == null || !usbSnap.IsAttached)) {
                nextTel = S["ProAudioNoUsbAttached"];
                nextCol = OneUiTheme.TextMuted;
            } else {
                string syncMode = string.IsNullOrEmpty(diag.ClockSyncMode) ? "-" : diag.ClockSyncMode;
                string baseTel = string.Format(
                    S["ProAudioTelemetryFormat"],
                    syncMode,
                    diag.AsyncClockDriftPpm,
                    diag.OutputXRuns,
                    diag.InputXRuns,
                    diag.MicPeakDbfs);
                string inSrc = string.IsNullOrEmpty(diag.ActiveInputSource) ? S["SingDockMicSrcPhoneChip"] : diag.ActiveInputSource;
                string outMode = string.IsNullOrEmpty(diag.HeadphoneOutputMode) ? "-" : diag.HeadphoneOutputMode;
                nextTel = $"{baseTel}\n{string.Format(S["ProAudioRouteTelemetryFmt"], inSrc, outMode)}";
                nextCol = OneUiTheme.TextMuted;
            }
            if (!string.Equals(ui.SettingsRefs.proAudioTelemetryText.Text, nextTel, StringComparison.Ordinal)) {
                ui.SettingsRefs.proAudioTelemetryText.Text = nextTel;
                ui.SettingsRefs.proAudioTelemetryText.SetTextColor(nextCol);
            }
        }
        ui.Music.LyricsSing.RefreshLyricsSingDockUi();
    }

    /// <summary>Opens the round-trip duplex latency calibration dialog.</summary>
    public void ShowCalibrateRttModal() {
        OneUiModalDialog.Show(
            ui.Activity,
            S["ProAudioCalibrateModalTitle"],
            S["ProAudioCalibrateModalBody"],
            icon: OneUiIconType.Bolt,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["ProAudioCalibrateStartBtn"],
            onPositive: () => {
                ui.Shell.Permissions.RequestRecordAudioPermissionIfNeeded();
                if (!Store.ProAudioEnabled) {
                    Store.ProAudioEnabled = true;
                }
                AudioOutput?.ApplyProAudioConfig(Store.BuildProAudioConfig());
                AudioOutput?.Start();
                PlaybackStateManager?.NotifyLiveMicActive(true);
                ui.Shell.Explorer.ShowToast(S["ProAudioCalibrateRunningToast"]);
                PlayerEngine?.StartRoundTripLatencyCalibration(result => {
                    PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine?.IsLiveMonitoringOrCalibrating == true);
                    Host.RunOnUiThread(() => {
                        if (ui.ShellState.uiDestroyed) {
                            return;
                        }
                        PlaybackStateManager?.NotifyLiveMicActive(PlayerEngine?.IsLiveMonitoringOrCalibrating ?? false);
                        if (result.IsValid) {
                            Store.CalibratedRoundTripSamples = (float)result.LatencySamples;
                            Store.CalibratedRoundTripMs = (float)result.LatencyMs;
                            ApplyAndRefreshProAudio();
                            ui.Shell.Explorer.ShowToast(string.Format(
                                S["ProAudioCalibrateSuccessToast"],
                                result.LatencyMs,
                                result.LatencySamples,
                                result.ConfidenceSnr));
                        } else {
                            ui.Shell.Explorer.ShowToast(string.Format(S["ProAudioCalibrateFailedToast"], result.ConfidenceSnr));
                        }
                    });
                });
            },
            negativeText: S["CancelBtn"]);
    }

    /// <summary>Opens the Pro-Audio library attribution and licensing notice dialog.</summary>
    public void ShowProAudioCreditsModal() {
        OneUiModalDialog.Show(
            ui.Activity,
            S["ProAudioCreditsTitle"],
            ProAudioDuplexDiagnostics.BuildAttributionNotice(),
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"]);
    }
}
