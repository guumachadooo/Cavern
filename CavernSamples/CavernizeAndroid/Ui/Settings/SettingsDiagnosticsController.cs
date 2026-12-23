using System.Globalization;

using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Category 5 Diagnostics &amp; Shared Logs card, Self-Check runner and report modal,
/// OmniAgent app launcher, and summary status synchronization.
/// </summary>
public sealed class SettingsDiagnosticsController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsDiagnosticsController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsDiagnosticsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;
    Color ColDanger => ui.ColDanger;

    SettingsDiagnosticsCloudController CloudCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsDiagnosticsCloudController(ui));

    SettingsFlightRecorderCardController FlightRecCardCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsFlightRecorderCardController(ui));

    /// <summary>Builds and registers the Category 5 Diagnostics &amp; Shared Logs card.</summary>
    public void BuildSettingsDiagnosticsCard() {
        if (!ui.IsUiAlive) {
            return;
        }
        // Diagnostics & Shared Logs
        LinearLayout logCard = ui.Shell.Helpers.Card(S["DiagnosticsTitle"], OneUiIconType.Logs, OneUiTheme.IconSystemInfo);
        ui.SettingsRefs.logPathInfoText = ui.Shell.Helpers.Label("", 11.5f, ColMuted);
        ui.SettingsRefs.logPathInfoText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        logCard.AddView(ui.SettingsRefs.logPathInfoText);

        LinearLayout logBtns = ui.Shell.Helpers.HRow();
        Button viewLogBtn = ui.Shell.Helpers.PillButton(S["ViewLogBtn"], () => {
            ui.Shell.Helpers.ShowMessageDialog(S["DiagnosticsTitle"], AppLogger.ReadRecentLines(450), OneUiIconType.Logs, monospace: true);
        }, active: true);
        Button exportLogBtn = ui.Shell.Helpers.PillButton(S["ExportLogBtn"], () => {
            string logPath = AppLogger.SharedLogPath;
            if (string.IsNullOrEmpty(logPath)) {
                Toast.MakeText(ui.Activity, S["LogFileNotAvailableToast"], ToastLength.Short).Show();
                return;
            }
            _ = Task.Run(() => {
                bool exists = File.Exists(logPath);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    if (exists) {
                        ui.Export.JobRunner.ShareLocalFile(logPath);
                    } else {
                        Toast.MakeText(ui.Activity, S["LogFileNotAvailableToast"], ToastLength.Short).Show();
                    }
                });
            });
        });
        Button clearLogBtn = ui.Shell.Helpers.PillButton(S["ClearLogBtn"], () => {
            ui.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                $"{S["ClearLogBtn"]} ({S["DiagnosticsTitle"]})?",
                () => {
                    AppLogger.Clear(ui.Activity);
                    RefreshLogSummaryLabel();
                    Toast.MakeText(ui.Activity, S["LogClearedMsg"], ToastLength.Short).Show();
                },
                confirmButtonText: S["ClearLogBtn"]);
        });
        logBtns.AddView(viewLogBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        logBtns.AddView(exportLogBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        logBtns.AddView(clearLogBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        logCard.AddView(logBtns);

        ui.Shell.Helpers.AddDivider(logCard);
        LinearLayout selfCheckHeader = ui.Shell.Helpers.HRow();
        TextView selfCheckTitle = ui.Shell.Helpers.Label(S["SelfCheckSectionTitle"], 13f, ColText);
        selfCheckTitle.SetTypeface(null, TypefaceStyle.Bold);
        selfCheckHeader.AddView(selfCheckTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        selfCheckHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["SelfCheckHelpTitle"], S["SelfCheckHelpBody"]));
        logCard.AddView(selfCheckHeader);

        ui.SettingsRefs.selfCheckStatusText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        ui.SettingsRefs.selfCheckStatusText.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));
        logCard.AddView(ui.SettingsRefs.selfCheckStatusText);

        LinearLayout selfCheckBtns = ui.Shell.Helpers.HRow();
        ui.SettingsRefs.selfCheckQuickBtn = ui.Shell.Helpers.PillButton(S["SelfCheckQuickBtn"], () => _ = RunSelfCheckAsync(SelfCheckMode.Quick));
        ui.SettingsRefs.selfCheckFullBtn = ui.Shell.Helpers.PillButton(S["SelfCheckFullBtn"], () => _ = RunSelfCheckAsync(SelfCheckMode.Full));
        ui.SettingsRefs.selfCheckUltraBtn = ui.Shell.Helpers.PillButton(S["SelfCheckUltraBtn"], () => _ = RunSelfCheckAsync(SelfCheckMode.Ultra), active: true);
        selfCheckBtns.AddView(ui.SettingsRefs.selfCheckQuickBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
        selfCheckBtns.AddView(ui.SettingsRefs.selfCheckFullBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
        selfCheckBtns.AddView(ui.SettingsRefs.selfCheckUltraBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.1f));
        logCard.AddView(selfCheckBtns);

        ui.Sound.PlayerTab.AddSwitchRow(logCard, S["SelfCheckAutoAfterUpdateSwitch"], Store.AutoSelfCheckAfterUpdate, v => Store.AutoSelfCheckAfterUpdate = v);

        ui.Shell.Helpers.AddDivider(logCard);
        LinearLayout omniHeader = ui.Shell.Helpers.HRow();
        TextView omniTitle = ui.Shell.Helpers.Label(S["OmniBridgeSectionTitle"], 13f, ColText);
        omniTitle.SetTypeface(null, TypefaceStyle.Bold);
        omniHeader.AddView(omniTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        omniHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["OmniBridgeHelpTitle"], S["OmniBridgeHelpBody"]));
        logCard.AddView(omniHeader);

        ui.SettingsRefs.omniBridgeStatusText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        ui.SettingsRefs.omniBridgeStatusText.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(10));
        logCard.AddView(ui.SettingsRefs.omniBridgeStatusText);

        LinearLayout omniBtns = ui.Shell.Helpers.HRow();
        ui.SettingsRefs.omniBridgeOpenBtn = ui.Shell.Helpers.PillButton(S["OmniBridgeOpenBtn"], OpenOmniAgentOrDownload, active: true);
        Button omniAdvancedBtn = ui.Shell.Helpers.PillButton(S["OmniBridgeAdvancedBtn"], () => {
            if (ui.IsUiAlive) CloudCtrl?.ShowCloudLogSyncModal();
        });
        omniBtns.AddView(ui.SettingsRefs.omniBridgeOpenBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.25f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        omniBtns.AddView(omniAdvancedBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        logCard.AddView(omniBtns);

        ui.Shell.Helpers.AddDivider(logCard);
        LinearLayout recHeader = ui.Shell.Helpers.HRow();
        TextView recTitle = ui.Shell.Helpers.Label(S["FlightRecSectionTitle"], 13f, ColText);
        recTitle.SetTypeface(null, TypefaceStyle.Bold);
        recHeader.AddView(recTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        recHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["FlightRecHelpTitle"], S["FlightRecHelpBody"]));
        logCard.AddView(recHeader);

        ui.SettingsRefs.floatingRecorderStatusText = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        ui.SettingsRefs.floatingRecorderStatusText.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        logCard.AddView(ui.SettingsRefs.floatingRecorderStatusText);

        ui.SettingsRefs.floatingRecorderEnableSwitch = ui.Sound.PlayerTab.AddSwitchRow(
            logCard,
            S["FlightRecEnableSwitch"],
            Store.FloatingRecorderEnabled,
            v => {
                if (!ui.IsUiAlive) return;
                Store.FloatingRecorderEnabled = v;
                ui.ShellState.floatingRecorderOverlay?.SetEnabled(v);
                FlightRecCardCtrl?.RefreshFlightRecorderUi();
            });
        ui.SettingsRefs.floatingRecorderDuplexSwitch = ui.Sound.PlayerTab.AddSwitchRow(
            logCard,
            S["FlightRecIncludeDuplexSwitch"],
            Store.FloatingRecorderIncludeDuplexInput,
            v => { if (ui.IsUiAlive) Store.FloatingRecorderIncludeDuplexInput = v; });
        Switch voiceNarrationSwitch = ui.Sound.PlayerTab.AddSwitchRow(
            logCard,
            S["FlightRecIncludeVoiceSwitch"],
            Store.FloatingRecorderIncludeVoiceNarration,
            v => {
                if (!ui.IsUiAlive) return;
                Store.FloatingRecorderIncludeVoiceNarration = v;
                ui.ShellState.floatingRecorderOverlay?.RefreshVoiceToggleVisuals();
                if (v) {
                    ui.Shell.Permissions?.RequestRecordAudioPermissionIfNeeded();
                }
            });
        if (FlightRecCardCtrl is { } flightRecCtrl) {
            flightRecCtrl.floatingRecorderVoiceNarrationSwitch = voiceNarrationSwitch;
        }

        LinearLayout recBtns = ui.Shell.Helpers.HRow();
        recBtns.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, 0);
        ui.SettingsRefs.floatingRecorderManageBtn = ui.Shell.Helpers.PillButton(
            S["FlightRecManageBtn"],
            () => { if (ui.IsUiAlive) FlightRecCardCtrl?.ShowSavedRecordingsManagerModal(); },
            active: true);
        recBtns.AddView(ui.SettingsRefs.floatingRecorderManageBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        logCard.AddView(recBtns);

        RefreshLogSummaryLabel();
        if (ui.Sound.Hub is { } soundHub) soundHub.DiagnosticsDeveloperCardRef = logCard;
        ui.Settings.HubNav?.RegisterSettingsCard(logCard, categoryIndex: 5, isProOnly: true, "diagnostics logs error debug export clear cloud github upload sync crash checkup selfcheck ultra audit ui test pairwise bridge live cloudflare relay hub telemetry biometric fingerprint wake standby omniagent ipc recorder bug flight floating pill capture audio timeline bookmark");
    }

    /// <summary>Updates log summary, cloud sync, self-check, live bridge, and OmniBridge status labels.</summary>
    public void RefreshLogSummaryLabel() {
        if (!ui.IsUiAlive) {
            return;
        }
        if (ui.SettingsRefs.logPathInfoText != null) {
            long bytes = AppLogger.GetLogSizeBytes();
            ui.SettingsRefs.logPathInfoText.Text = string.Format(
                S["LogSummaryHealthFmt"],
                AppLogger.SharedLogPath,
                bytes / 1024.0,
                AppLogger.SessionFatalCount,
                AppLogger.SessionErrorCount,
                AppLogger.SessionWarnCount);
        }
        FlightRecCardCtrl?.RefreshFlightRecorderUi();
        if (ui.SettingsRefs.cloudLogStatusText != null && Store != null) {
            bool useCf = CloudLogSyncService.ShouldUseCloudflare(Store);
            bool ready = CloudLogSyncService.IsUploadReady(Store);
            if (!ready) {
                ui.SettingsRefs.cloudLogStatusText.Text = S["CloudLogStatusNotConfigured"];
                ui.SettingsRefs.cloudLogStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                string lastSync = S["CloudLogNeverSynced"];
                if (!string.IsNullOrWhiteSpace(Store.CloudLogLastSyncUtc) &&
                    DateTime.TryParse(Store.CloudLogLastSyncUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsedUtc)) {
                    string localTime = parsedUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                    string st = string.IsNullOrWhiteSpace(Store.CloudLogLastSyncStatus) ? "OK" : Store.CloudLogLastSyncStatus;
                    lastSync = $"{localTime} ({st})";
                } else if (!string.IsNullOrWhiteSpace(Store.CloudLogLastSyncStatus)) {
                    lastSync = Store.CloudLogLastSyncStatus;
                }
                if (useCf && LiveDiagnosticBridgeService.TryNormalizeRelayUrl(Store.LiveRelayUrl, out string cfUrl)) {
                    string cfHost = new Uri(cfUrl).Host;
                    ui.SettingsRefs.cloudLogStatusText.Text = string.Format(S["CloudLogCloudflareReadyFmt"], cfHost, lastSync);
                } else {
                    (string branch, _, _) = CloudLogSyncService.ResolveTarget(Store);
                    ui.SettingsRefs.cloudLogStatusText.Text = string.Format(S["CloudLogStatusReadyFmt"], Store.CloudLogRepo, branch, lastSync);
                }
                ui.SettingsRefs.cloudLogStatusText.SetTextColor(
                    (Store.CloudLogLastSyncStatus ?? "").StartsWith("ERR:", StringComparison.OrdinalIgnoreCase)
                        ? OneUiTheme.FunctionalAmber
                        : OneUiTheme.FunctionalGreen);
            }
        }
        if (ui.SettingsRefs.cloudLogUploadBtn != null) {
            ui.SettingsRefs.cloudLogUploadBtn.Enabled = !ui.SettingsRefs.isCloudLogUploading;
        }
        if (ui.SettingsRefs.selfCheckStatusText != null && Store != null && !ui.SettingsRefs.isSelfCheckRunning) {
            if (string.IsNullOrWhiteSpace(Store.LastSelfCheckSummary)) {
                ui.SettingsRefs.selfCheckStatusText.Text = S["SelfCheckNeverRun"];
                ui.SettingsRefs.selfCheckStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                string when = "";
                if (!string.IsNullOrWhiteSpace(Store.LastSelfCheckUtc) &&
                    DateTime.TryParse(Store.LastSelfCheckUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime scUtc)) {
                    when = scUtc.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                }
                ui.SettingsRefs.selfCheckStatusText.Text = string.Format(S["SelfCheckLastRunFmt"], string.IsNullOrEmpty(when) ? "-" : when, Store.LastSelfCheckSummary);
                if (Store.LastSelfCheckSummary.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase)) {
                    ui.SettingsRefs.selfCheckStatusText.SetTextColor(ColDanger);
                } else if (Store.LastSelfCheckSummary.StartsWith("WARN", StringComparison.OrdinalIgnoreCase)) {
                    ui.SettingsRefs.selfCheckStatusText.SetTextColor(OneUiTheme.FunctionalAmber);
                } else {
                    ui.SettingsRefs.selfCheckStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
                }
            }
        }
        if (ui.SettingsRefs.selfCheckQuickBtn != null) {
            ui.SettingsRefs.selfCheckQuickBtn.Enabled = !ui.SettingsRefs.isSelfCheckRunning;
        }
        if (ui.SettingsRefs.selfCheckFullBtn != null) {
            ui.SettingsRefs.selfCheckFullBtn.Enabled = !ui.SettingsRefs.isSelfCheckRunning;
        }
        if (ui.SettingsRefs.selfCheckUltraBtn != null) {
            ui.SettingsRefs.selfCheckUltraBtn.Enabled = !ui.SettingsRefs.isSelfCheckRunning;
        }
        if (ui.SettingsRefs.liveBridgeStatusText != null && Store != null) {
            bool active = LiveDiagnosticBridgeService.IsActive;
            bool hasUrl = LiveDiagnosticBridgeService.TryNormalizeRelayUrl(Store.LiveRelayUrl, out string normUrl);
            if (active) {
                int rem = LiveDiagnosticBridgeService.RemainingSeconds;
                string mmss = $"{rem / 60:00}:{rem % 60:00}";
                ui.SettingsRefs.liveBridgeStatusText.Text = string.Format(
                    S["LiveBridgeActiveFmt"],
                    mmss,
                    LiveDiagnosticBridgeService.ActiveMaxTier,
                    LiveDiagnosticBridgeService.CommandsHandled,
                    LiveDiagnosticBridgeService.ActiveSessionCode,
                    LiveDiagnosticBridgeService.LastEventText);
                ui.SettingsRefs.liveBridgeStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else if (hasUrl && Store.LiveBridgeStandbyEnabled && LiveDiagnosticBridgeService.HasPairedSecret(Store)) {
                string host = new Uri(normUrl).Host;
                ui.SettingsRefs.liveBridgeStatusText.Text = string.Format(S["LiveBridgeStandbyActiveFmt"], host, Store.LiveBridgeDefaultTier);
                ui.SettingsRefs.liveBridgeStatusText.SetTextColor(OneUiTheme.PrimaryHigh);
            } else if (hasUrl) {
                string host = new Uri(normUrl).Host;
                ui.SettingsRefs.liveBridgeStatusText.Text = string.Format(S["LiveBridgeIdleFmt"], host, Store.LiveBridgeDefaultTier);
                ui.SettingsRefs.liveBridgeStatusText.SetTextColor(OneUiTheme.TextSub);
            } else {
                ui.SettingsRefs.liveBridgeStatusText.Text = S["LiveBridgeNotConfigured"];
                ui.SettingsRefs.liveBridgeStatusText.SetTextColor(OneUiTheme.TextSub);
            }
            if (ui.SettingsRefs.liveBridgeStandbySwitch != null && ui.SettingsRefs.liveBridgeStandbySwitch.Checked != Store.LiveBridgeStandbyEnabled) {
                ui.SettingsRefs.liveBridgeStandbySwitch.Checked = Store.LiveBridgeStandbyEnabled;
            }
            if (ui.SettingsRefs.liveBridgeToggleBtn != null) {
                ui.SettingsRefs.liveBridgeToggleBtn.Text = active ? S["LiveBridgeStopBtn"] : S["LiveBridgeStartBtn"];
                ui.SettingsRefs.liveBridgeToggleBtn.Enabled = !ui.SettingsRefs.isLiveBridgeBusy;
            }
            if (ui.SettingsRefs.liveBridgeCopyBtn != null) {
                ui.SettingsRefs.liveBridgeCopyBtn.Visibility = active ? ViewStates.Visible : ViewStates.Gone;
            }
        }
        if (ui.SettingsRefs.omniBridgeStatusText != null && Store != null) {
            bool installed = OmniBridgeIpcReceiver.IsOmniAgentInstalledWithMatchingSignature(ui.Activity);
            if (installed) {
                ui.SettingsRefs.omniBridgeStatusText.Text = string.Format(S["OmniBridgeStatusConnectedFmt"], LiveDiagnosticBridgeService.CommandsHandled);
                ui.SettingsRefs.omniBridgeStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else {
                ui.SettingsRefs.omniBridgeStatusText.Text = S["OmniBridgeStatusNotInstalled"];
                ui.SettingsRefs.omniBridgeStatusText.SetTextColor(OneUiTheme.TextSub);
            }
            if (ui.SettingsRefs.omniBridgeOpenBtn != null) {
                ui.SettingsRefs.omniBridgeOpenBtn.Text = installed ? S["OmniBridgeOpenBtn"] : S["OmniBridgeInstallBtn"];
            }
        }
    }

    /// <summary>Launches the installed OmniAgent companion app or opens its GitHub Releases page.</summary>
    public void OpenOmniAgentOrDownload() {
        try {
            Intent launch = ui.Activity.PackageManager?.GetLaunchIntentForPackage(OmniBridgeIpcReceiver.OmniAgentPackage);
            if (launch != null) {
                launch.AddFlags(ActivityFlags.NewTask);
                ui.Activity.StartActivity(launch);
                return;
            }
            Intent browser = new(Intent.ActionView, Android.Net.Uri.Parse("https://github.com/guumachadooo/OmniAgent/releases/latest"));
            ui.Activity.StartActivity(browser);
        } catch (Exception ex) {
            Toast.MakeText(ui.Activity, ex.Message, ToastLength.Short).Show();
        }
    }

    /// <summary>Runs the Self-Check diagnostic suite in Quick or Full mode.</summary>
    public Task RunSelfCheckAsync(bool fullSuite) =>
        RunSelfCheckAsync(fullSuite ? SelfCheckMode.Full : SelfCheckMode.Quick);

    /// <summary>Runs the Self-Check diagnostic suite in the specified <paramref name="mode"/>.</summary>
    public async Task RunSelfCheckAsync(SelfCheckMode mode) {
        if (!ui.IsUiAlive || ui.SettingsRefs.isSelfCheckRunning || Store == null) {
            return;
        }
        ui.SettingsRefs.isSelfCheckRunning = true;
        if (ui.SettingsRefs.selfCheckQuickBtn != null) ui.SettingsRefs.selfCheckQuickBtn.Enabled = false;
        if (ui.SettingsRefs.selfCheckFullBtn != null) ui.SettingsRefs.selfCheckFullBtn.Enabled = false;
        if (ui.SettingsRefs.selfCheckUltraBtn != null) ui.SettingsRefs.selfCheckUltraBtn.Enabled = false;
        string modeLabel = mode switch {
            SelfCheckMode.Ultra => S["SelfCheckUltraBtn"],
            SelfCheckMode.Full => S["SelfCheckFullBtn"],
            _ => S["SelfCheckQuickBtn"]
        };
        if (ui.SettingsRefs.selfCheckStatusText != null) {
            ui.SettingsRefs.selfCheckStatusText.Text = string.Format(S["SelfCheckRunningFmt"], modeLabel);
            ui.SettingsRefs.selfCheckStatusText.SetTextColor(OneUiTheme.PrimaryHigh);
        }

        try {
            SelfCheckReport report = await SelfDiagnosticEngine.RunAsync(
                ui.Activity,
                Store,
                mode,
                stepName => {
                    if (ui.IsUiAlive && ui.SettingsRefs.selfCheckStatusText != null) {
                        ui.RunOnUiThreadSafe(() => {
                            if (!ui.IsUiAlive || ui.SettingsRefs.selfCheckStatusText == null) return;
                            ui.SettingsRefs.selfCheckStatusText.Text = string.Format(S["SelfCheckRunningFmt"], stepName);
                        });
                    }
                });

            (_, long installedBuild) = AppUpdateService.GetInstalledVersion(ui.Activity);
            if (installedBuild > 0) {
                Store.LastSelfCheckBuildCode = installedBuild;
            }
            Store.LastSelfCheckUtc = report.ExecutedAtUtc;
            Store.LastSelfCheckSummary = report.CompactSummary;

            bool autoSynced = false;
            if (CloudLogSyncService.IsConfigured(Store)) {
                string reason = mode switch {
                    SelfCheckMode.Ultra => "manual_ultra",
                    SelfCheckMode.Full => "manual_full",
                    _ => "manual_quick"
                };
                CloudLogSyncResult syncRes = await CloudLogSyncService.UploadSelfCheckReportAsync(ui.Activity, Store, report, reason);
                autoSynced = syncRes.Success;
            }

            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                RefreshLogSummaryLabel();
                Toast.MakeText(
                    ui.Activity,
                    autoSynced ? S["SelfCheckAutoSyncedToast"] : string.Format(S["SelfCheckCompletedToastFmt"], report.CompactSummary),
                    ToastLength.Long).Show();
                ShowSelfCheckReportModal(report, autoSynced);
            });
        } catch (Exception ex) {
            AppLogger.Error("SYS", "RunSelfCheckAsync failed", ex);
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                Toast.MakeText(ui.Activity, $"Self-Check error: {ex.Message}", ToastLength.Long).Show();
            });
        } finally {
            ui.SettingsRefs.isSelfCheckRunning = false;
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                RefreshLogSummaryLabel();
            });
        }
    }

    /// <summary>Displays the interactive Self-Check report modal with Copy and Cloud Upload actions.</summary>
    public void ShowSelfCheckReportModal(SelfCheckReport report, bool alreadySynced) {
        if (!ui.IsUiAlive || report == null) {
            return;
        }
        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        body.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));

        TextView summaryLbl = ui.Shell.Helpers.Label(
            string.Format(
                S["SelfCheckModalSummaryFmt"],
                report.Mode.ToUpperInvariant(),
                report.PassCount,
                report.WarnCount,
                report.FailCount,
                report.SkipCount,
                report.TotalElapsedMs),
            12.5f,
            report.FailCount > 0 ? ColDanger : (report.WarnCount > 0 ? OneUiTheme.FunctionalAmber : OneUiTheme.FunctionalGreen));
        summaryLbl.SetTypeface(null, TypefaceStyle.Bold);
        summaryLbl.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        body.AddView(summaryLbl);

        foreach (SelfCheckItem item in report.Checks) {
            LinearLayout row = new(ui.Activity) { Orientation = Orientation.Vertical };
            row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
            row.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 12f, OneUiTheme.BorderSubtle, 1f);

            string badge = item.Status switch {
                SelfCheckStatus.Pass => "PASS",
                SelfCheckStatus.Warn => "WARN",
                SelfCheckStatus.Fail => "FAIL",
                _ => "SKIP"
            };
            Color badgeCol = item.Status switch {
                SelfCheckStatus.Pass => OneUiTheme.FunctionalGreen,
                SelfCheckStatus.Warn => OneUiTheme.FunctionalAmber,
                SelfCheckStatus.Fail => ColDanger,
                _ => ColMuted
            };

            TextView titleLine = ui.Shell.Helpers.Label($"[{badge}] {item.Layer} · {item.Name} ({item.ElapsedMs}ms)", 12f, badgeCol);
            titleLine.SetTypeface(null, TypefaceStyle.Bold);
            row.AddView(titleLine);

            if (!string.IsNullOrWhiteSpace(item.Details)) {
                TextView detLine = ui.Shell.Helpers.Label(item.Details, 11f, ColMuted);
                detLine.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, 0);
                row.AddView(detLine);
            }

            body.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });
        }

        LinearLayout actionsRow = ui.Shell.Helpers.HRow();
        Button copyBtn = ui.Shell.Helpers.PillButton(S["SelfCheckCopyReportBtn"], () => {
            try {
                if (ui.Activity.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
                    cm.PrimaryClip = ClipData.NewPlainText("Cavernize Self-Check", report.ToMarkdown());
                    Toast.MakeText(ui.Activity, S["SelfCheckCopiedToast"], ToastLength.Short).Show();
                }
            } catch {
                // Best effort
            }
        });
        actionsRow.AddView(copyBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });

        Button uploadBtn = ui.Shell.Helpers.PillButton(S["SelfCheckUploadReportBtn"], () => {
            if (!ui.IsUiAlive) return;
            if (!CloudLogSyncService.IsUploadReady(Store)) {
                if (CloudLogSyncService.ShouldUseCloudflare(Store)) {
                    Toast.MakeText(ui.Activity, S["CloudLogCloudflareNeedBridgeToast"], ToastLength.Long).Show();
                    CloudCtrl?.ShowLiveBridgeConfigModal();
                } else {
                    Toast.MakeText(ui.Activity, S["CloudLogNeedTokenToast"], ToastLength.Short).Show();
                    CloudCtrl?.ShowCloudLogSyncModal();
                }
                return;
            }
            _ = Task.Run(async () => {
                CloudLogSyncResult r = await CloudLogSyncService.UploadSelfCheckReportAsync(ui.Activity, Store, report, "manual_modal");
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    RefreshLogSummaryLabel();
                    Toast.MakeText(ui.Activity, r.Message, ToastLength.Long).Show();
                });
            });
        }, active: !alreadySynced);
        actionsRow.AddView(uploadBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        body.AddView(actionsRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(4) });

        OneUiModalDialog.Show(
            ui.Activity,
            string.Format(S["SelfCheckModalTitleFmt"], report.OverallVerdict),
            customContent: body,
            icon: OneUiIconType.Logs,
            iconBadgeColor: report.FailCount > 0 ? ColDanger : OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"],
            onHelp: () => { if (ui.IsUiAlive) ui.Settings.Core?.ShowModalGuidedHelp(S["SelfCheckHelpTitle"], S["SelfCheckHelpBody"], OneUiIconType.Logs); });
    }
}
