using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern.ProAudio;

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
/// Manages Focusrite Scarlett Gen 2/3/4 USB control handshake, phantom power,
/// Air/Instrument modes, Direct Monitor, Gen 4 hardware Auto Gain, Clip Safe, and NVRAM persistence.
/// </summary>
public sealed class SettingsScarlettController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsScarlettController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsScarlettController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    UsbProAudioDeviceManager UsbProAudioManager => ui.UsbProAudioManager;
    AndroidStrings S => ui.S;

    SettingsProAudioController ProAudioCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsProAudioController(ui));

    /// <summary>Runs a Focusrite Scarlett USB hardware operation on a background thread and invokes UI callback.</summary>
    public void RunScarlettUsbAsync(Action usbOp, Action onDoneUi = null) {
        if (usbOp == null) {
            return;
        }
        _ = Task.Run(() => {
            try {
                usbOp();
            } catch (Exception ex) {
                AppLogger.Warn($"Scarlett USB async op: {ex.Message}");
            }
            if (onDoneUi != null && !ui.ShellState.uiDestroyed) {
                Host.RunOnUiThread(() => {
                    if (!ui.ShellState.uiDestroyed) {
                        onDoneUi();
                    }
                });
            }
        });
    }

    /// <summary>Scans attached USB devices off the UI thread and displays the Scarlett controls modal.</summary>
    public void ShowScarlett2i2ControlsModal() {
        if (UsbProAudioManager == null) {
            return;
        }
        // Offload USB scan + Scarlett handshake + initial register read off UI main thread (prevents ANR/jank)
        _ = Task.Run(() => {
            UsbProAudioDeviceSnapshot snap = UsbProAudioManager.ScanAttachedDevices(autoOpenIfPermitted: true);
            ScarlettHardwareState st = UsbProAudioManager.ScarlettState;
            if (snap != null && snap.IsAttached && snap.HasPermission && st != null &&
                (st.Generation == ScarlettGeneration.Gen3 || st.Generation == ScarlettGeneration.Gen4)) {
                UsbProAudioManager.TryInitializeScarlettControl(exitMsdMode: false);
                st = UsbProAudioManager.ScarlettState;
                if (st.Generation == ScarlettGeneration.Gen3 || st.IsGen4FcpControlTableVerified) {
                    UsbProAudioManager.ReadScarlettHardwareState();
                    st = UsbProAudioManager.ScarlettState;
                }
            }
            Host.RunOnUiThread(() => {
                if (!ui.ShellState.uiDestroyed) {
                    ShowScarlett2i2ControlsModalLoaded(snap, st);
                }
            });
        });
    }

    /// <summary>Displays the Scarlett controls dialog after USB scan and state read complete.</summary>
    public void ShowScarlett2i2ControlsModalLoaded(UsbProAudioDeviceSnapshot snap, ScarlettHardwareState st) {
        Action showScarlettHelp = () => ui.Settings.Core.ShowModalGuidedHelp(S["ScarlettHelpTitle"], S["ScarlettHelpBody"], OneUiIconType.Sliders);

        if (snap == null || !snap.IsAttached || !snap.HasPermission || st == null || st.Generation == ScarlettGeneration.None) {
            OneUiModalDialog.Show(
                ui.Activity,
                S["ScarlettModalTitle"],
                S["ScarlettNotConnectedMsg"],
                icon: OneUiIconType.Sliders,
                iconBadgeColor: OneUiTheme.IconSpatial,
                positiveText: S["ProAudioGrantUsbBtn"],
                onPositive: () => {
                    UsbProAudioManager?.RequestUsbPermission();
                    ProAudioCtrl.RefreshProAudioUi();
                },
                negativeText: S["CloseBtn"],
                onHelp: showScarlettHelp,
                helpContentDesc: S["ScarlettHelpTitle"]);
            return;
        }

        if (st.Generation == ScarlettGeneration.Gen2) {
            OneUiModalDialog.Show(
                ui.Activity,
                st.ModelName,
                S["ScarlettGen2Notice"],
                icon: OneUiIconType.Sliders,
                iconBadgeColor: OneUiTheme.IconSpatial,
                positiveText: S["CloseBtn"],
                onHelp: showScarlettHelp,
                helpContentDesc: S["ScarlettHelpTitle"]);
            return;
        }

        if (st.Generation == ScarlettGeneration.Gen4 && !st.IsGen4FcpControlTableVerified) {
            LinearLayout gen4Content = new(ui.Activity) { Orientation = Orientation.Vertical };
            string hdrText = st.FirmwareVersion > 0
                ? $"{st.ModelName} (PID 0x{st.ProductId:X4} · FW {st.FirmwareVersion})"
                : $"{st.ModelName} (PID 0x{st.ProductId:X4})";
            TextView gen4Hdr = ui.Shell.Helpers.Label(hdrText, 13f, OneUiTheme.Primary);
            gen4Hdr.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
            gen4Content.AddView(gen4Hdr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });

            TextView fcpNotice = ui.Shell.Helpers.Label(S["ScarlettGen4FcpNotice"], 11.6f, OneUiTheme.TextSub);
            gen4Content.AddView(fcpNotice, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(10)
            });

            float livePeak = PlayerEngine?.LiveMicBridge?.PeakDbfs ?? -120f;
            TextView assistReadout = ui.Shell.Helpers.Label(
                string.Format(S["ScarlettMetersFormat"], livePeak, livePeak),
                11.4f,
                OneUiTheme.TextSub);
            gen4Content.AddView(assistReadout, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });

            LinearLayout gen4BtnRow = ui.Shell.Helpers.HRow();
            Button gainAssistBtn = ui.Shell.Helpers.PillButton(S["ScarlettGainAssistBtn"], () => {
                float curPeak = PlayerEngine?.LiveMicBridge?.PeakDbfs ?? -120f;
                if (curPeak <= -115f) {
                    ui.Shell.Explorer.ShowToast(S["ScarlettGainAssistNoSignalToast"]);
                    return;
                }
                float rec1 = UsbProAudioManager.ComputeRecommendedSoftwareAutoGainDb(0, curPeak);
                float rec2 = UsbProAudioManager.ComputeRecommendedSoftwareAutoGainDb(1, curPeak);
                assistReadout.Text = string.Format(S["ScarlettGainAssistFormat"], rec1, rec2);
            }, active: true);
            gen4BtnRow.AddView(gainAssistBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            gen4Content.AddView(gen4BtnRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            OneUiModalDialog.Show(
                ui.Activity,
                S["ScarlettModalTitle"],
                customContent: gen4Content,
                icon: OneUiIconType.Sliders,
                iconBadgeColor: OneUiTheme.IconSpatial,
                positiveText: S["CloseBtn"],
                onHelp: showScarlettHelp,
                helpContentDesc: S["ScarlettHelpTitle"]);
            return;
        }

        bool hasCh2Preamp = st.ProductId != Scarlett2Protocol.PidScarlettSoloGen4;
        bool hasDirectMonitor = st.ProductId != Scarlett2Protocol.PidScarlett4i4Gen4;

        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };
        string verifiedHeader = st.FirmwareVersion > 0
            ? $"{st.ModelName} (PID 0x{st.ProductId:X4} · FW {st.FirmwareVersion})"
            : $"{st.ModelName} (PID 0x{st.ProductId:X4})";
        TextView modelHdr = ui.Shell.Helpers.Label(verifiedHeader, 13f, OneUiTheme.Primary);
        modelHdr.Typeface = OneUiTheme.GetAppleFontBold(ui.Activity);
        content.AddView(modelHdr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(2)
        });

        if (st.Generation == ScarlettGeneration.Gen4 && st.IsGen4FcpControlTableVerified) {
            TextView fcpBadge = ui.Shell.Helpers.Label(
                string.Format(S["ScarlettGen4VerifiedBadgeFmt"], st.FirmwareVersion),
                11.0f,
                OneUiTheme.FunctionalGreen);
            content.AddView(fcpBadge, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(4)
            });
        }

        TextView safetyNote = ui.Shell.Helpers.Label(S["Scarlett48vSafetyNote"], 11.2f, OneUiTheme.PeachText);
        content.AddView(safetyNote, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        bool linked = st.InputsLinked;
        if (st.SupportsStereoLink) {
            ui.Sound.PlayerTab.AddSwitchRow(content, S["ScarlettLinkTitle"], linked, v => {
                linked = v;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettGen4InputLink(v));
            });
            ui.Shell.Helpers.AddDivider(content);
        }

        bool ch1Phantom = st.PhantomPowerCh1;
        bool ch2Phantom = st.PhantomPowerCh2;
        ui.Sound.PlayerTab.AddSwitchRow(content, S["Scarlett48vCh1Title"], ch1Phantom, v => {
            ch1Phantom = v;
            if (!st.SupportsIndependentPreampGain || !hasCh2Preamp || linked) {
                ch2Phantom = v;
            }
            bool p1 = ch1Phantom;
            bool p2 = ch2Phantom;
            RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettPhantomPower(p1, p2));
        });

        if (st.SupportsIndependentPreampGain && hasCh2Preamp) {
            ui.Shell.Helpers.AddDivider(content);
            ui.Sound.PlayerTab.AddSwitchRow(content, S["Scarlett48vCh2Title"], ch2Phantom, v => {
                ch2Phantom = v;
                if (linked) {
                    ch1Phantom = v;
                }
                bool p1 = ch1Phantom;
                bool p2 = ch2Phantom;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettPhantomPower(p1, p2));
            });
        }

        ui.Shell.Helpers.AddDivider(content);
        ScarlettAirMode air1 = st.AirCh1;
        ScarlettAirMode air2 = st.AirCh2;
        string[] airLabels = st.Generation == ScarlettGeneration.Gen4
            ? [S["ScarlettAirOff"], S["ScarlettAirPresence"], S["ScarlettAirDrive"]]
            : [S["ScarlettAirOff"], S["ScarlettAirPresence"]];

        OneUiInlineSelector air1Sel = new(ui.Activity, S["ScarlettAirCh1Title"]);
        air1Sel.SetItems(airLabels, Math.Clamp((int)air1, 0, airLabels.Length - 1));
        air1Sel.SelectionChanged += pos => {
            air1 = (ScarlettAirMode)pos;
            if (!hasCh2Preamp || linked) {
                air2 = air1;
            }
            ScarlettAirMode a1 = air1;
            ScarlettAirMode a2 = air2;
            RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettAirMode(a1, a2));
        };
        content.AddView(air1Sel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        if (hasCh2Preamp) {
            OneUiInlineSelector air2Sel = new(ui.Activity, S["ScarlettAirCh2Title"]);
            air2Sel.SetItems(airLabels, Math.Clamp((int)air2, 0, airLabels.Length - 1));
            air2Sel.SelectionChanged += pos => {
                air2 = (ScarlettAirMode)pos;
                if (linked) {
                    air1 = air2;
                }
                ScarlettAirMode a1 = air1;
                ScarlettAirMode a2 = air2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettAirMode(a1, a2));
            };
            content.AddView(air2Sel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });
        }

        bool inst1 = st.InstrumentModeCh1;
        bool inst2 = st.InstrumentModeCh2;
        ui.Sound.PlayerTab.AddSwitchRow(content, S["ScarlettInstCh1Title"], inst1, v => {
            inst1 = v;
            if (!hasCh2Preamp || linked) {
                inst2 = v;
            }
            bool i1 = inst1;
            bool i2 = inst2;
            RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettInstrumentMode(i1, i2));
        });
        if (hasCh2Preamp) {
            ui.Shell.Helpers.AddDivider(content);
            ui.Sound.PlayerTab.AddSwitchRow(content, S["ScarlettInstCh2Title"], inst2, v => {
                inst2 = v;
                if (linked) {
                    inst1 = v;
                }
                bool i1 = inst1;
                bool i2 = inst2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettInstrumentMode(i1, i2));
            });
        }

        if (hasDirectMonitor) {
            ui.Shell.Helpers.AddDivider(content);
            OneUiInlineSelector dmSel = new(ui.Activity, S["ScarlettDirectMonTitle"]);
            string[] dmLabels = [S["ScarlettDirectMonOff"], S["ScarlettDirectMonMono"], S["ScarlettDirectMonStereo"]];
            dmSel.SetItems(dmLabels, Math.Clamp((int)st.DirectMonitor, 0, dmLabels.Length - 1));
            dmSel.SelectionChanged += pos => {
                ScarlettDirectMonitorMode dm = (ScarlettDirectMonitorMode)pos;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettDirectMonitor(dm));
            };
            content.AddView(dmSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                TopMargin = ui.Shell.Helpers.Dp(4),
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });

            if (st.Generation == ScarlettGeneration.Gen4) {
                ui.Sound.PlayerTab.AddSliderRow(content, S["ScarlettDirectMonMixTitle"], 0, 100, st.DirectMonitorMixPct, v => {
                    RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettDirectMonitorMix(v));
                }, "%", defaultValue: 50);
            }
        }

        OneUiSeekBar gainBar1 = null;
        OneUiSeekBar gainBar2 = null;
        TextView autoGainStatusLabel = null;
        if (st.SupportsIndependentPreampGain && hasCh2Preamp) {
            float g1 = st.InputGainCh1Db;
            float g2 = st.InputGainCh2Db;
            bool safe1 = st.ClipSafeCh1;
            bool safe2 = st.ClipSafeCh2;

            ui.Shell.Helpers.AddDivider(content);
            (gainBar1, _) = ui.Sound.PlayerTab.AddSliderRow(content, S["ScarlettGainCh1Title"], 0, 69, (int)MathF.Round(g1), v => {
                g1 = v;
                if (linked) {
                    g2 = v;
                }
                float c1 = g1;
                float c2 = g2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettGen4PreampGain(c1, c2));
            }, " dB", defaultValue: 24);
            (gainBar2, _) = ui.Sound.PlayerTab.AddSliderRow(content, S["ScarlettGainCh2Title"], 0, 69, (int)MathF.Round(g2), v => {
                g2 = v;
                if (linked) {
                    g1 = v;
                }
                float c1 = g1;
                float c2 = g2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettGen4PreampGain(c1, c2));
            }, " dB", defaultValue: 24);

            // Gen 4 Hardware Auto Gain controls (Ch 1, Ch 2, Cancel + live status)
            autoGainStatusLabel = ui.Shell.Helpers.Label(
                string.Format(S["ScarlettAutoGainStatusFormat"], st.AutoGainStatusCh1, st.AutoGainStatusCh2),
                11.2f,
                OneUiTheme.TextSub);
            content.AddView(autoGainStatusLabel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                TopMargin = ui.Shell.Helpers.Dp(4),
                BottomMargin = ui.Shell.Helpers.Dp(4)
            });

            LinearLayout autoRow = ui.Shell.Helpers.HRow();
            Button auto1Btn = ui.Shell.Helpers.PillButton(S["ScarlettAutoGainCh1Btn"], () => {
                int targetCh = linked ? -1 : 0;
                bool ok = false;
                RunScarlettUsbAsync(() => ok = UsbProAudioManager.StartScarlettGen4AutoGain(targetCh), () => {
                    if (ok) {
                        ScarlettHardwareState latest = UsbProAudioManager.ScarlettState;
                        autoGainStatusLabel.Text = string.Format(S["ScarlettAutoGainStatusFormat"],
                            latest.AutoGainStatusCh1,
                            latest.AutoGainStatusCh2);
                        ui.Shell.Explorer.ShowToast(S["ScarlettAutoGainRunningToast"]);
                    }
                });
            }, active: true);
            Button auto2Btn = ui.Shell.Helpers.PillButton(S["ScarlettAutoGainCh2Btn"], () => {
                int targetCh = linked ? -1 : 1;
                bool ok = false;
                RunScarlettUsbAsync(() => ok = UsbProAudioManager.StartScarlettGen4AutoGain(targetCh), () => {
                    if (ok) {
                        ScarlettHardwareState latest = UsbProAudioManager.ScarlettState;
                        autoGainStatusLabel.Text = string.Format(S["ScarlettAutoGainStatusFormat"],
                            latest.AutoGainStatusCh1,
                            latest.AutoGainStatusCh2);
                        ui.Shell.Explorer.ShowToast(S["ScarlettAutoGainRunningToast"]);
                    }
                });
            });
            Button autoStopBtn = ui.Shell.Helpers.PillButton(S["ScarlettAutoGainCancelBtn"], () => {
                ScarlettAutoGainStatus s1 = default;
                ScarlettAutoGainStatus s2 = default;
                RunScarlettUsbAsync(() => {
                    UsbProAudioManager.CancelScarlettGen4AutoGain();
                    UsbProAudioManager.PollScarlettGen4AutoGainStatus(out s1, out s2);
                }, () => {
                    autoGainStatusLabel.Text = string.Format(S["ScarlettAutoGainStatusFormat"], s1, s2);
                });
            });
            autoRow.AddView(auto1Btn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
            autoRow.AddView(auto2Btn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
            autoRow.AddView(autoStopBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.85f));
            content.AddView(autoRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });

            ui.Sound.PlayerTab.AddSwitchRow(content, S["ScarlettClipSafeCh1Title"], safe1, v => {
                safe1 = v;
                if (linked) {
                    safe2 = v;
                }
                bool cs1 = safe1;
                bool cs2 = safe2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettGen4ClipSafe(cs1, cs2));
            });
            ui.Shell.Helpers.AddDivider(content);
            ui.Sound.PlayerTab.AddSwitchRow(content, S["ScarlettClipSafeCh2Title"], safe2, v => {
                safe2 = v;
                if (linked) {
                    safe1 = v;
                }
                bool cs1 = safe1;
                bool cs2 = safe2;
                RunScarlettUsbAsync(() => UsbProAudioManager.SetScarlettGen4ClipSafe(cs1, cs2));
            });
        }

        TextView meterLabel = ui.Shell.Helpers.Label(
            string.Format(S["ScarlettMetersFormat"], st.InputMeterCh1Dbfs, st.InputMeterCh2Dbfs),
            11.4f,
            OneUiTheme.TextSub);
        content.AddView(meterLabel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(6),
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        TextView gainAssistLabel = ui.Shell.Helpers.Label(string.Empty, 11.2f, OneUiTheme.Primary);
        gainAssistLabel.Visibility = ViewStates.Gone;
        content.AddView(gainAssistLabel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        LinearLayout actionRow = ui.Shell.Helpers.HRow();
        Button metersBtn = ui.Shell.Helpers.PillButton(S["ScarlettReadMetersBtn"], () => {
            bool ok = false;
            float m1 = -120f;
            float m2 = -120f;
            RunScarlettUsbAsync(() => ok = UsbProAudioManager.PollScarlettHardwareMeters(out m1, out m2), () => {
                if (ok) {
                    meterLabel.Text = string.Format(S["ScarlettMetersFormat"], m1, m2);
                }
            });
        }, active: true);
        Button assistBtn = ui.Shell.Helpers.PillButton(S["ScarlettGainAssistBtn"], () => {
            float fallbackPeak = PlayerEngine?.LiveMicBridge?.PeakDbfs ?? -120f;
            RunScarlettUsbAsync(() => UsbProAudioManager.PollScarlettHardwareMeters(out _, out _), () => {
                ScarlettHardwareState latest = UsbProAudioManager.ScarlettState;
                if (latest.InputMeterCh1Dbfs <= -115f && latest.InputMeterCh2Dbfs <= -115f && fallbackPeak <= -115f) {
                    ui.Shell.Explorer.ShowToast(S["ScarlettGainAssistNoSignalToast"]);
                    return;
                }
                float rec1 = UsbProAudioManager.ComputeRecommendedSoftwareAutoGainDb(0, fallbackPeak);
                float rec2 = UsbProAudioManager.ComputeRecommendedSoftwareAutoGainDb(1, fallbackPeak);
                gainAssistLabel.Text = string.Format(S["ScarlettGainAssistFormat"], rec1, rec2);
                gainAssistLabel.Visibility = ViewStates.Visible;
            });
        });
        actionRow.AddView(metersBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actionRow.AddView(assistBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        content.AddView(actionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        LinearLayout nvramRow = ui.Shell.Helpers.HRow();
        Button saveBtn = ui.Shell.Helpers.PillButton(S["ScarlettSaveNvramBtn"], () => {
            bool ok = false;
            RunScarlettUsbAsync(() => ok = UsbProAudioManager.SaveScarlettConfigToNvram(), () => {
                if (ok) {
                    ui.Shell.Explorer.ShowToast(S["ScarlettSaveNvramDoneToast"]);
                }
            });
        });
        Button msdBtn = ui.Shell.Helpers.PillButton(S["ScarlettExitMsdBtn"], () => {
            bool ok = false;
            RunScarlettUsbAsync(() => ok = UsbProAudioManager.TryInitializeScarlettControl(exitMsdMode: true), () => {
                if (ok) {
                    ui.Shell.Explorer.ShowToast(S["ScarlettExitMsdDoneToast"]);
                }
            });
        });
        nvramRow.AddView(saveBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        nvramRow.AddView(msdBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        content.AddView(nvramRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        bool modalClosed = false;
        int pollInFlight = 0;
        Dialog dlg = OneUiModalDialog.Show(
            ui.Activity,
            S["ScarlettModalTitle"],
            customContent: content,
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconSpatial,
            positiveText: S["CloseBtn"],
            onHelp: showScarlettHelp,
            helpContentDesc: S["ScarlettHelpTitle"]);

        Handler handler = ui.UiHandler ?? ui.ShellState.uiHandler;
        if (dlg != null) {
            Java.Lang.Runnable scarlettPoll = null;
            scarlettPoll = new Java.Lang.Runnable(() => {
                if (modalClosed || ui.ShellState.uiDestroyed || UsbProAudioManager == null) {
                    return;
                }
                ScarlettHardwareState cur = UsbProAudioManager.ScarlettState;
                if (autoGainStatusLabel != null &&
                    (cur.AutoGainStatusCh1 == ScarlettAutoGainStatus.Running ||
                     cur.AutoGainStatusCh2 == ScarlettAutoGainStatus.Running) &&
                    Interlocked.CompareExchange(ref pollInFlight, 1, 0) == 0) {
                    bool ok = false;
                    ScarlettAutoGainStatus s1 = default;
                    ScarlettAutoGainStatus s2 = default;
                    RunScarlettUsbAsync(() => {
                        try {
                            ok = UsbProAudioManager.PollScarlettGen4AutoGainStatus(out s1, out s2);
                        } finally {
                            Interlocked.Exchange(ref pollInFlight, 0);
                        }
                    }, () => {
                        if (!modalClosed && ok) {
                            autoGainStatusLabel.Text = string.Format(S["ScarlettAutoGainStatusFormat"], s1, s2);
                            ScarlettHardwareState updated = UsbProAudioManager.ScarlettState;
                            CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(gainBar1, (int)MathF.Round(updated.InputGainCh1Db), 0, 69, " dB");
                            CavernizeAndroid.Ui.Settings.SettingsCoreController.SyncSlider(gainBar2, (int)MathF.Round(updated.InputGainCh2Db), 0, 69, " dB");
                        }
                    });
                }
                handler?.PostDelayed(scarlettPoll, 750);
            });
            handler?.PostDelayed(scarlettPoll, 750);
            dlg.DismissEvent += (_, _) => {
                modalClosed = true;
                if (scarlettPoll != null) {
                    handler?.RemoveCallbacks(scarlettPoll);
                }
            };
        } else {
            modalClosed = true;
        }
    }
}
