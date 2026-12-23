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
/// Manages Cloudflare Live Diagnostic Bridge session &amp; configuration modal,
/// as well as Cloud Log Sync upload and configuration modal.
/// </summary>
public sealed class SettingsDiagnosticsCloudController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsDiagnosticsCloudController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsDiagnosticsCloudController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;
    Color ColDanger => ui.ColDanger;

    SettingsDiagnosticsController DiagCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsDiagnosticsController(ui));

    /// <summary>Copies the active Live Diagnostic Bridge session code to the system clipboard.</summary>
    public void CopyActiveLiveBridgeCode() {
        string code = LiveDiagnosticBridgeService.ActiveSessionCode;
        if (string.IsNullOrEmpty(code)) {
            return;
        }
        try {
            if (ui.Activity.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
                cm.PrimaryClip = ClipData.NewPlainText("Cavernize Live Code", code);
                Toast.MakeText(ui.Activity, S["LiveBridgeCodeCopiedToast"], ToastLength.Short).Show();
            }
        } catch {
            // Best effort
        }
    }

    /// <summary>Starts or stops the interactive Live Diagnostic Bridge session.</summary>
    public async Task ToggleLiveBridgeSessionAsync() {
        if (ui.SettingsRefs.isLiveBridgeBusy || Store == null) {
            return;
        }
        if (LiveDiagnosticBridgeService.IsActive) {
            ui.SettingsRefs.isLiveBridgeBusy = true;
            try {
                await LiveDiagnosticBridgeService.StopSessionAsync();
            } finally {
                ui.SettingsRefs.isLiveBridgeBusy = false;
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    DiagCtrl?.RefreshLogSummaryLabel();
                });
            }
            return;
        }

        if (!LiveDiagnosticBridgeService.TryNormalizeRelayUrl(Store.LiveRelayUrl, out _)) {
            Toast.MakeText(ui.Activity, S["LiveBridgeNeedUrlToast"], ToastLength.Short).Show();
            ShowLiveBridgeConfigModal();
            return;
        }

        ui.SettingsRefs.isLiveBridgeBusy = true;
        if (ui.SettingsRefs.liveBridgeToggleBtn != null) {
            ui.SettingsRefs.liveBridgeToggleBtn.Enabled = false;
        }
        try {
            (bool ok, string code, string msg) = await LiveDiagnosticBridgeService.StartSessionAsync(ui.Activity, Store);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                DiagCtrl?.RefreshLogSummaryLabel();
                if (ok && !string.IsNullOrEmpty(code)) {
                    CopyActiveLiveBridgeCode();
                } else {
                    Toast.MakeText(ui.Activity, msg, ToastLength.Long).Show();
                }
            });
        } finally {
            ui.SettingsRefs.isLiveBridgeBusy = false;
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                DiagCtrl?.RefreshLogSummaryLabel();
            });
        }
    }

    /// <summary>Opens the Live Diagnostic Bridge relay, pairing, and Smart Knock configuration modal.</summary>
    public void ShowLiveBridgeConfigModal() {
        if (Store == null) {
            return;
        }
        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        body.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));

        TextView urlLbl = ui.Shell.Helpers.Label(S["LiveBridgeUrlLabel"], 12f, OneUiTheme.TextSub);
        urlLbl.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
        body.AddView(urlLbl);

        EditText urlInput = new(ui.Activity) {
            Text = Store.LiveRelayUrl ?? "",
            Hint = "https://cavernize-diag-relay.your-name.workers.dev",
            TextSize = 13f,
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri
        };
        urlInput.SetSingleLine(true);
        urlInput.SetTextColor(ColText);
        urlInput.SetHintTextColor(ColMuted);
        urlInput.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        urlInput.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        body.AddView(urlInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        OneUiInlineSelector tierSel = new(ui.Activity, S["LiveBridgeTierLabel"]);
        tierSel.SetItems([S["LiveBridgeTier0Short"], S["LiveBridgeTier1Short"], S["LiveBridgeTier2Short"]], Store.LiveBridgeDefaultTier);
        int selectedTier = Store.LiveBridgeDefaultTier;
        tierSel.SelectionChanged += pos => selectedTier = pos;
        body.AddView(tierSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        int[] durations = [15, 30, 60];
        OneUiInlineSelector durSel = new(ui.Activity, S["LiveBridgeDurationLabel"]);
        int curDurIdx = Math.Max(0, Array.IndexOf(durations, Store.LiveBridgeSessionMinutes));
        durSel.SetItems(["15 min", "30 min", "60 min"], curDurIdx);
        int selectedMinutes = durations[curDurIdx];
        durSel.SelectionChanged += pos => selectedMinutes = durations[Math.Clamp(pos, 0, durations.Length - 1)];
        body.AddView(durSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        TextView pairStatus = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        pairStatus.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        body.AddView(pairStatus);

        void RefreshPairStatus() {
            bool paired = LiveDiagnosticBridgeService.HasPairedSecret(Store);
            pairStatus.Text = paired ? S["LiveBridgePairStatusPaired"] : S["LiveBridgePairStatusUnpaired"];
            pairStatus.SetTextColor(paired ? OneUiTheme.FunctionalGreen : OneUiTheme.TextSub);
        }
        RefreshPairStatus();

        LinearLayout pairRow = ui.Shell.Helpers.HRow();
        Button genPairBtn = ui.Shell.Helpers.PillButton(S["LiveBridgePairGenBtn"], () => {
            string copyable = LiveDiagnosticBridgeService.GenerateAndStorePairSecret(Store);
            RefreshPairStatus();
            if (!string.IsNullOrEmpty(copyable) && ui.Activity.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
                cm.PrimaryClip = ClipData.NewPlainText("Cavernize Bridge Pair Key", copyable);
                Toast.MakeText(ui.Activity, S["LiveBridgePairCopiedToast"], ToastLength.Long).Show();
            }
            DiagCtrl?.RefreshLogSummaryLabel();
        }, active: true);
        Button copyPairBtn = ui.Shell.Helpers.PillButton(S["LiveBridgePairCopyBtn"], () => {
            string copyable = LiveDiagnosticBridgeService.GetCopyablePairSecret(Store);
            if (string.IsNullOrEmpty(copyable)) {
                copyable = LiveDiagnosticBridgeService.GenerateAndStorePairSecret(Store);
                RefreshPairStatus();
            }
            if (!string.IsNullOrEmpty(copyable) && ui.Activity.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
                cm.PrimaryClip = ClipData.NewPlainText("Cavernize Bridge Pair Key", copyable);
                Toast.MakeText(ui.Activity, S["LiveBridgePairCopiedToast"], ToastLength.Long).Show();
            }
        });
        pairRow.AddView(genPairBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.25f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        pairRow.AddView(copyPairBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        body.AddView(pairRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        ui.Sound.PlayerTab.AddSwitchRow(body, S["LiveBridgeSmartKnockSwitch"], Store.LiveBridgeSmartKnockEnabled, v => {
            Store.LiveBridgeSmartKnockEnabled = v;
        });

        Button copyKnockIdBtn = ui.Shell.Helpers.PillButton(S["LiveBridgeCopyKnockIdBtn"], () => {
            string kid = LiveDiagnosticBridgeService.GetPublicKnockId(Store);
            if (string.IsNullOrEmpty(kid)) {
                LiveDiagnosticBridgeService.GenerateAndStorePairSecret(Store);
                RefreshPairStatus();
                kid = LiveDiagnosticBridgeService.GetPublicKnockId(Store);
            }
            if (!string.IsNullOrEmpty(kid) && ui.Activity.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
                cm.PrimaryClip = ClipData.NewPlainText("Cavernize Public Knock ID", kid);
                Toast.MakeText(ui.Activity, S["LiveBridgeKnockIdCopiedToast"], ToastLength.Long).Show();
            }
        });
        body.AddView(copyKnockIdBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(2), BottomMargin = ui.Shell.Helpers.Dp(6) });

        TextView testStatus = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        testStatus.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        body.AddView(testStatus);

        LinearLayout linksRow = ui.Shell.Helpers.HRow();
        Button openCfBtn = ui.Shell.Helpers.PillButton(S["LiveBridgeOpenCloudflareBtn"], () => {
            try {
                ui.Activity.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse("https://dash.cloudflare.com")));
            } catch {
                // Ignore if no browser available
            }
        });
        Button openWorkerCodeBtn = ui.Shell.Helpers.PillButton(S["LiveBridgeOpenWorkerCodeBtn"], () => {
            try {
                ui.Activity.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse("https://raw.githubusercontent.com/guumachadooo/Cavern/master/.agents/docs/cloudflare_live_relay_worker.js")));
            } catch {
                // Ignore if no browser available
            }
        });
        linksRow.AddView(openCfBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        linksRow.AddView(openWorkerCodeBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        body.AddView(linksRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });

        LinearLayout utilRow = ui.Shell.Helpers.HRow();
        Button testBtn = ui.Shell.Helpers.PillButton(S["LiveBridgeTestBtn"], () => {
            string candidate = urlInput.Text?.Trim() ?? "";
            testStatus.Text = S["LiveBridgeTesting"];
            testStatus.SetTextColor(OneUiTheme.PrimaryHigh);
            _ = Task.Run(async () => {
                (bool ok, string msg) = await LiveDiagnosticBridgeService.TestRelayHealthAsync(candidate);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    testStatus.Text = msg;
                    testStatus.SetTextColor(ok ? OneUiTheme.FunctionalGreen : ColDanger);
                });
            });
        });
        Button revokeBtn = ui.Shell.Helpers.PillButton(S["LiveBridgePairRevokeBtn"], () => {
            ui.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["LiveBridgePairRevokedToast"],
                () => {
                    LiveDiagnosticBridgeService.RevokePairSecret(Store);
                    LiveBridgeWakeService.SyncStandbyState(ui.Activity, Store);
                    RefreshPairStatus();
                    DiagCtrl?.RefreshLogSummaryLabel();
                    Toast.MakeText(ui.Activity, S["LiveBridgePairRevokedToast"], ToastLength.Short).Show();
                },
                confirmButtonText: S["LiveBridgePairRevokeBtn"]);
        });
        utilRow.AddView(testBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        utilRow.AddView(revokeBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.9f));
        body.AddView(utilRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        OneUiModalDialog.Show(
            ui.Activity,
            S["LiveBridgeModalTitle"],
            customContent: body,
            icon: OneUiIconType.Logs,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloudLogSaveBtn"],
            onPositive: () => {
                Store.LiveBridgeDefaultTier = selectedTier;
                Store.LiveBridgeSessionMinutes = selectedMinutes;
                string raw = urlInput.Text?.Trim() ?? "";
                if (string.IsNullOrEmpty(raw)) {
                    Store.LiveRelayUrl = "";
                    Store.LiveBridgeStandbyEnabled = false;
                    LiveBridgeWakeService.SyncStandbyState(ui.Activity, Store);
                    DiagCtrl?.RefreshLogSummaryLabel();
                    Toast.MakeText(ui.Activity, S["LiveBridgeSavedToast"], ToastLength.Short).Show();
                    return;
                }
                if (!LiveDiagnosticBridgeService.TryNormalizeRelayUrl(raw, out string clean)) {
                    Toast.MakeText(ui.Activity, S["LiveBridgeInvalidUrlToast"], ToastLength.Long).Show();
                    return;
                }
                Store.LiveRelayUrl = clean;
                if (LiveDiagnosticBridgeService.HasPairedSecret(Store) && !CloudLogSyncService.IsGitHubConfigured(Store)) {
                    Store.CloudLogProviderMode = 0;
                    Store.CloudLogSyncEnabled = true;
                }
                LiveBridgeWakeService.SyncStandbyState(ui.Activity, Store);
                DiagCtrl?.RefreshLogSummaryLabel();
                Toast.MakeText(ui.Activity, S["LiveBridgeSavedToast"], ToastLength.Short).Show();
            },
            negativeText: S["CancelBtn"],
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["LiveBridgeHelpTitle"], S["LiveBridgeHelpBody"], OneUiIconType.Logs));
    }

    /// <summary>Uploads diagnostic logs to the configured Cloudflare Hub or GitHub backend.</summary>
    public async Task UploadDiagnosticLogsToCloudAsync() {
        if (ui.SettingsRefs.isCloudLogUploading || Store == null) {
            return;
        }
        if (!CloudLogSyncService.IsUploadReady(Store)) {
            if (CloudLogSyncService.ShouldUseCloudflare(Store)) {
                Toast.MakeText(ui.Activity, S["CloudLogCloudflareNeedBridgeToast"], ToastLength.Long).Show();
                ShowLiveBridgeConfigModal();
            } else {
                Toast.MakeText(ui.Activity, S["CloudLogNeedTokenToast"], ToastLength.Short).Show();
                ShowCloudLogSyncModal();
            }
            return;
        }

        ui.SettingsRefs.isCloudLogUploading = true;
        if (ui.SettingsRefs.cloudLogUploadBtn != null) {
            ui.SettingsRefs.cloudLogUploadBtn.Enabled = false;
        }
        if (ui.SettingsRefs.cloudLogStatusText != null) {
            ui.SettingsRefs.cloudLogStatusText.Text = S["CloudLogUploading"];
            ui.SettingsRefs.cloudLogStatusText.SetTextColor(OneUiTheme.PrimaryHigh);
        }

        try {
            CloudLogSyncResult res = await CloudLogSyncService.UploadLogsAsync(ui.Activity, Store, "manual");
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                DiagCtrl?.RefreshLogSummaryLabel();
                Toast.MakeText(ui.Activity, res.Message, ToastLength.Long).Show();
            });
        } finally {
            ui.SettingsRefs.isCloudLogUploading = false;
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                DiagCtrl?.RefreshLogSummaryLabel();
            });
        }
    }

    /// <summary>Opens the Cloud Log Sync provider, repository/token, and auto-upload configuration modal.</summary>
    public void ShowCloudLogSyncModal() {
        if (Store == null) {
            return;
        }

        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        body.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));

        bool draftEnabled = Store.CloudLogSyncEnabled;
        int draftProvider = Math.Clamp(Store.CloudLogProviderMode, 0, 1);
        int draftBranchMode = Store.CloudLogBranchMode;
        bool draftAutoCrash = Store.CloudLogAutoOnCrash;
        bool draftAutoError = Store.CloudLogAutoOnError;

        Switch enableSw = ui.Sound.PlayerTab.AddSwitchRow(body, S["CloudLogEnableSwitch"], draftEnabled, v => draftEnabled = v);

        OneUiInlineSelector providerSelector = new(ui.Activity, S["CloudLogProviderLabel"]);
        providerSelector.SetItems([S["CloudLogProviderCloudflare"], S["CloudLogProviderGitHub"]], draftProvider);
        body.AddView(providerSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(6), BottomMargin = ui.Shell.Helpers.Dp(8) });

        // Cloudflare Unified Hub v3 section
        LinearLayout cfSection = new(ui.Activity) { Orientation = Orientation.Vertical };
        bool cfReady = CloudLogSyncService.IsCloudflareConfigured(Store);
        string cfInfoMsg = cfReady && LiveDiagnosticBridgeService.TryNormalizeRelayUrl(Store.LiveRelayUrl, out string cfRelayUrl)
            ? string.Format(S["CloudLogCloudflareReadyFmt"], new Uri(cfRelayUrl).Host, "v3")
            : S["CloudLogCloudflareNeedBridgeToast"];
        TextView cfInfoLbl = ui.Shell.Helpers.Label(cfInfoMsg, 12f, cfReady ? OneUiTheme.FunctionalGreen : OneUiTheme.FunctionalAmber);
        cfInfoLbl.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));
        cfSection.AddView(cfInfoLbl);

        Button openBridgeBtn = ui.Shell.Helpers.PillButton(S["CloudLogOpenBridgeBtn"], ShowLiveBridgeConfigModal);
        cfSection.AddView(openBridgeBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });
        body.AddView(cfSection);

        // Optional Legacy GitHub Repository section
        LinearLayout githubSection = new(ui.Activity) { Orientation = Orientation.Vertical };

        TextView repoLbl = ui.Shell.Helpers.Label(S["CloudLogRepoLabel"], 12f, OneUiTheme.TextSub);
        repoLbl.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
        githubSection.AddView(repoLbl);

        EditText repoInput = new(ui.Activity) {
            Text = string.IsNullOrWhiteSpace(Store.CloudLogRepo) ? CloudLogSyncService.DefaultRepo : Store.CloudLogRepo,
            Hint = CloudLogSyncService.DefaultRepo,
            TextSize = 13f,
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri
        };
        repoInput.SetSingleLine(true);
        repoInput.SetTextColor(ColText);
        repoInput.SetHintTextColor(ColMuted);
        repoInput.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        repoInput.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        githubSection.AddView(repoInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        OneUiInlineSelector branchSelector = new(ui.Activity, S["CloudLogBranchLabel"]);
        branchSelector.SetItems([S["CloudLogBranchDiagnostics"], S["CloudLogBranchMaster"]], Math.Clamp(draftBranchMode, 0, 1));
        branchSelector.SelectionChanged += pos => draftBranchMode = pos;
        githubSection.AddView(branchSelector, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        TextView tokenLbl = ui.Shell.Helpers.Label(S["CloudLogTokenLabel"], 12f, OneUiTheme.TextSub);
        tokenLbl.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        githubSection.AddView(tokenLbl);

        bool hasSaved = CloudLogSyncService.HasStoredToken(Store);
        EditText tokenInput = new(ui.Activity) {
            Text = "",
            Hint = hasSaved ? S["CloudLogTokenHintSaved"] : S["CloudLogTokenHintNew"],
            TextSize = 13f,
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword
        };
        tokenInput.SetSingleLine(true);
        tokenInput.SetTextColor(ColText);
        tokenInput.SetHintTextColor(ColMuted);
        tokenInput.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        tokenInput.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        githubSection.AddView(tokenInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        if (hasSaved) {
            Button clearTokBtn = ui.Shell.Helpers.PillButton(S["CloudLogClearTokenBtn"], () => {
                ui.ConfirmDestructiveAction(
                    S["ConfirmDeleteTitle"],
                    $"{S["CloudLogClearTokenBtn"]} ({S["CloudLogProviderGitHub"]})?",
                    () => {
                        CloudLogSyncService.ClearToken(Store);
                        tokenInput.Text = "";
                        tokenInput.Hint = S["CloudLogTokenHintNew"];
                        if (draftProvider == 1) {
                            enableSw.Checked = false;
                            draftEnabled = false;
                        }
                        DiagCtrl?.RefreshLogSummaryLabel();
                        Toast.MakeText(ui.Activity, S["CloudLogTokenClearedToast"], ToastLength.Short).Show();
                    },
                    confirmButtonText: S["CloudLogClearTokenBtn"]);
            });
            githubSection.AddView(clearTokBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(6) });
        }
        body.AddView(githubSection);

        ui.Sound.PlayerTab.AddSwitchRow(body, S["CloudLogAutoCrashSwitch"], draftAutoCrash, v => draftAutoCrash = v);
        ui.Sound.PlayerTab.AddSwitchRow(body, S["CloudLogAutoErrorSwitch"], draftAutoError, v => draftAutoError = v);

        TextView modalStatus = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        modalStatus.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(6));
        modalStatus.Visibility = ViewStates.Gone;
        body.AddView(modalStatus);

        LinearLayout actionRow = ui.Shell.Helpers.HRow();
        actionRow.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, 0);
        Button testBtn = ui.Shell.Helpers.PillButton(S["CloudLogTestBtn"], () => {
            modalStatus.Visibility = ViewStates.Visible;
            modalStatus.Text = S["CloudLogTesting"];
            modalStatus.SetTextColor(OneUiTheme.PrimaryHigh);
            int providerForTest = draftProvider;
            string testRepo = repoInput.Text?.Trim() ?? "";
            string testTok = tokenInput.Text?.Trim() ?? "";
            _ = Task.Run(async () => {
                CloudLogSyncResult r = providerForTest == 0
                    ? await CloudLogSyncService.TestCloudflareConnectionAsync(Store)
                    : await CloudLogSyncService.TestConnectionAsync(Store, testRepo, testTok);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    modalStatus.Visibility = ViewStates.Visible;
                    modalStatus.Text = r.Message;
                    modalStatus.SetTextColor(r.Success ? OneUiTheme.FunctionalGreen : ColDanger);
                });
            });
        });
        Button createTokBtn = ui.Shell.Helpers.PillButton(S["CloudLogCreateTokenBtn"], () => {
            try {
                ui.Activity.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(CloudLogSyncService.GitHubTokenCreateUrl)));
            } catch {
                // Ignore if no browser available
            }
        });
        actionRow.AddView(testBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actionRow.AddView(createTokBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        body.AddView(actionRow);

        void RefreshProviderVisibility() {
            bool useCf = draftProvider == 0;
            cfSection.Visibility = useCf ? ViewStates.Visible : ViewStates.Gone;
            githubSection.Visibility = useCf ? ViewStates.Gone : ViewStates.Visible;
            createTokBtn.Visibility = useCf ? ViewStates.Gone : ViewStates.Visible;
        }
        providerSelector.SelectionChanged += pos => {
            draftProvider = Math.Clamp(pos, 0, 1);
            RefreshProviderVisibility();
        };
        RefreshProviderVisibility();

        OneUiModalDialog.Show(
            ui.Activity,
            S["CloudLogModalTitle"],
            customContent: body,
            icon: OneUiIconType.Logs,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloudLogSaveBtn"],
            onPositive: () => {
                Store.CloudLogProviderMode = draftProvider;
                Store.CloudLogAutoOnCrash = draftAutoCrash;
                Store.CloudLogAutoOnError = draftAutoError;
                if (draftProvider == 0) {
                    Store.CloudLogSyncEnabled = draftEnabled && CloudLogSyncService.IsCloudflareConfigured(Store);
                    DiagCtrl?.RefreshLogSummaryLabel();
                    Toast.MakeText(ui.Activity, S["CloudLogSavedToast"], ToastLength.Short).Show();
                    return;
                }
                string repoVal = repoInput.Text?.Trim() ?? "";
                if (!CloudLogSyncService.TryParseRepo(repoVal, out string owner, out string repo)) {
                    Toast.MakeText(ui.Activity, S["CloudLogInvalidRepoToast"], ToastLength.Short).Show();
                    return;
                }
                string enteredToken = tokenInput.Text?.Trim() ?? "";
                if (!string.IsNullOrEmpty(enteredToken)) {
                    if (!CloudLogSyncService.SaveToken(Store, enteredToken)) {
                        Toast.MakeText(ui.Activity, S["CloudLogEncryptFailedToast"], ToastLength.Long).Show();
                        return;
                    }
                    draftEnabled = true;
                }
                Store.CloudLogRepo = $"{owner}/{repo}";
                Store.CloudLogBranchMode = draftBranchMode;
                Store.CloudLogSyncEnabled = draftEnabled && CloudLogSyncService.HasStoredToken(Store);
                DiagCtrl?.RefreshLogSummaryLabel();
                Toast.MakeText(ui.Activity, S["CloudLogSavedToast"], ToastLength.Short).Show();
            },
            negativeText: S["CancelBtn"],
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["CloudLogHelpTitle"], S["CloudLogHelpBody"], OneUiIconType.Logs));
    }
}
