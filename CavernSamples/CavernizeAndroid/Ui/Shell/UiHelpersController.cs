using Android.App;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Format;

using Cavernize.Logic.External;
using Cavernize.Logic.Platform;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Shared One UI 9 frosted view builders, modal/error/confirmation dialogs,
/// settings OTA dot synchronization, and FFmpeg/truehdd/APK update flows.
/// </summary>
public sealed class UiHelpersController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="UiHelpersController"/> bound to <paramref name="ui"/>.</summary>
    public UiHelpersController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;
    Color ColDanger => ui.ColDanger;
    SpatialCoordinatorController SpatialCoordinator =>
        ui.Controllers.GetOrCreate(() => new SpatialCoordinatorController(ui));

    public void RefreshAllUiState() {
        SpatialCoordinator.NotifyUiDomainChanged(UiStateDomain.All, immediate: true);
    }

    public void RefreshSettingsDot() {
        if (!ui.IsUiAlive) {
            return;
        }
        bool show = ui.Controllers.Get<NavigationShellController>()?.ShouldShowSettingsDot() ??
            (ui.ShellState.latestUpdateInfo?.IsUpdateAvailable == true);
        ViewStates vis = show ? ViewStates.Visible : ViewStates.Gone;
        ui.Controllers.Get<CavernizeAndroid.Ui.Sound.SoundHubController>()?.UpdateSettingsGearOtaBadge(show);
        if (ui.ShellState.settingsUpdateDot != null) {
            ui.ShellState.settingsUpdateDot.Visibility = vis;
        }
        if (ui.ShellState.settingsUpdateDotCollapsed != null) {
            ui.ShellState.settingsUpdateDotCollapsed.Visibility = vis;
        }
    }

    // Shared One UI 9 Frosted UI Helpers (zero emojis, non-clipping pills, contextual '?' help bubbles)
    public int Dp(int dp) => (int)Math.Round(dp * Host.Resources.DisplayMetrics.Density);

    public LinearLayout HRow() {
        LinearLayout row = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    public LinearLayout Card(string title = null, OneUiIconType? icon = null, Color? badgeColor = null) {
        MainActivity host = Host;
        LinearLayout card = new(host) { Orientation = Orientation.Vertical };
        card.Background = OneUiTheme.CreateGlassCardDrawable(host, null, OneUiTheme.CardCornerDp);
        card.Elevation = Dp(6);
        card.SetPadding(Dp(16), Dp(15), Dp(16), Dp(15));
        LinearLayout.LayoutParams lp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(14)
        };
        card.LayoutParameters = lp;
        if (!string.IsNullOrEmpty(title)) {
            LinearLayout hdr = HRow();
            hdr.SetPadding(0, 0, 0, Dp(10));
            if (icon.HasValue && badgeColor.HasValue) {
                hdr.AddView(OneUiTheme.CreateVectorIconBadge(host, icon.Value, badgeColor.Value));
            }
            TextView tv = SectionTitle(title);
            tv.SetPadding(icon.HasValue ? Dp(10) : 0, 0, Dp(8), 0);
            hdr.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            card.AddView(hdr);
        }
        return card;
    }

    public View CreateInlineHelpBtn(string optionTitle, string causeEffectHelp) {
        MainActivity host = Host;
        FrameLayout badge = new(host) {
            ContentDescription = optionTitle
        };
        badge.Background = OneUiTheme.CreateRoundedDrawable(
            host,
            OneUiTheme.SurfaceSubTile,
            99f,
            OneUiTheme.BorderSubtle,
            0.8f);
        OneUiTheme.AttachRecoil(badge, 0.88f);
        OneUiIconView ico = new(host, OneUiIconType.Info, OneUiTheme.TextSub);
        badge.AddView(ico, new FrameLayout.LayoutParams(Dp(14), Dp(14)) { Gravity = GravityFlags.Center });
        badge.Click += (_, _) => OneUiModalDialog.Show(
            host,
            optionTitle,
            causeEffectHelp,
            icon: OneUiIconType.Info,
            iconBadgeColor: ColAccent,
            positiveText: S["OkBtn"]);
        return badge;
    }

    public void ConfirmDestructiveAction(string title, string message, Action onConfirmed, string confirmButtonText = null) {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed || onConfirmed == null) {
            return;
        }
        if (ui.Modals != null) {
            ui.Modals.ConfirmDestructiveAction(title, message, onConfirmed, confirmButtonText);
            return;
        }
        OneUiModalDialog.Show(
            host,
            string.IsNullOrWhiteSpace(title) ? S["ConfirmDeleteTitle"] : title,
            message,
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.FunctionalRed,
            positiveText: string.IsNullOrWhiteSpace(confirmButtonText) ? S["ConfirmDeleteActionBtn"] : confirmButtonText,
            onPositive: onConfirmed,
            negativeText: S["CancelBtn"]);
    }

    public LinearLayout WrapControlWithHelp(View control, string helpTitle, string helpBody, int bottomMarginDp = 6) {
        LinearLayout row = HRow();
        row.AddView(control, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        if (!string.IsNullOrEmpty(helpBody)) {
            row.AddView(CreateInlineHelpBtn(helpTitle, helpBody), new LinearLayout.LayoutParams(Dp(26), Dp(26)) {
                LeftMargin = Dp(8)
            });
        }
        row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(bottomMarginDp)
        };
        return row;
    }

    public TextView SectionTitle(string text) {
        MainActivity host = Host;
        TextView tv = new(host) {
            Text = text,
            TextSize = 15.5f
        };
        tv.SetTextColor(ColText);
        tv.Typeface = OneUiTheme.GetAppleFontBold(host);
        tv.SetPadding(0, 0, 0, Dp(8));
        return tv;
    }

    public TextView Label(string text, float sizeSp = 13f, Color? color = null) {
        MainActivity host = Host;
        TextView tv = new(host) {
            Text = text,
            TextSize = sizeSp
        };
        tv.Typeface = OneUiTheme.GetAppleFontRegular(host);
        tv.SetTextColor(color ?? ColText);
        return tv;
    }

    public Button PrimaryButton(string text, Action onClick) {
        MainActivity host = Host;
        Button b = new(host) { Text = text, TextSize = 13f };
        b.SetAllCaps(false);
        b.SetSingleLine(true);
        b.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        b.SetIncludeFontPadding(false);
        b.Gravity = GravityFlags.Center;
        b.SetMinimumWidth(0);
        b.SetMinimumHeight(Dp(42));
        b.Background = OneUiTheme.CreateRippleRoundedDrawable(host, ColAccent, OneUiTheme.PillCornerDp);
        b.SetTextColor(OneUiTheme.OnPrimary);
        b.Typeface = OneUiTheme.GetAppleFontBold(host);
        b.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        OneUiTheme.AttachRecoil(b);
        b.Click += (_, _) => onClick?.Invoke();
        return b;
    }

    public Button SecondaryButton(string text, Action onClick) {
        MainActivity host = Host;
        Button b = new(host) { Text = text, TextSize = 12.5f };
        b.SetAllCaps(false);
        b.SetSingleLine(true);
        b.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        b.SetIncludeFontPadding(false);
        b.Gravity = GravityFlags.Center;
        b.SetMinimumWidth(0);
        b.SetMinimumHeight(Dp(40));
        b.Background = OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceSubTile, OneUiTheme.ButtonCornerDp);
        b.SetTextColor(ColText);
        b.Typeface = OneUiTheme.GetAppleFontMedium(host);
        b.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        OneUiTheme.AttachRecoil(b);
        b.Click += (_, _) => onClick?.Invoke();
        return b;
    }

    public Button PillButton(string text, Action onClick, bool active = false) {
        MainActivity host = Host;
        Button b = new(host) { Text = text, TextSize = 12f };
        b.SetAllCaps(false);
        b.SetSingleLine(true);
        b.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        b.SetIncludeFontPadding(false);
        b.Gravity = GravityFlags.Center;
        b.SetMinimumWidth(0);
        b.SetMinimumHeight(Dp(40));
        b.Background = active
            ? OneUiTheme.CreateRippleRoundedDrawable(host, ColAccent, OneUiTheme.PillCornerDp)
            : OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
        b.SetTextColor(active ? OneUiTheme.OnPrimary : ColText);
        b.Typeface = active ? OneUiTheme.GetAppleFontBold(host) : OneUiTheme.GetAppleFontMedium(host);
        b.SetPadding(Dp(11), Dp(8), Dp(11), Dp(8));
        OneUiTheme.AttachRecoil(b);
        b.Click += (_, _) => onClick?.Invoke();
        return b;
    }

    public void AddDivider(LinearLayout parent) {
        parent.AddView(OneUiTheme.CreateDivider(Host));
    }

    public async Task CheckFFmpegUpdateAsync(bool silent) {
        if (!ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        try {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.SetFFmpegStatus(S["CheckingUpdate"], -1);
            });
            FFmpegStatusResult status = await FFmpegInstallerService.CheckStatusAsync(host, ui.ShellState.store);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.ShellState.latestFFmpegStatus = status;
            AppLogger.Info($"FFmpeg status: installed={status.IsInstalled}, working={status.IsWorking}, local='{status.LocalPath}', ver='{status.InstalledVersion}'");

            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                if (!string.IsNullOrEmpty(status.LocalPath) && ui.ShellState.ffmpeg != null) {
                    ui.ShellState.ffmpeg.Location = status.LocalPath;
                }
                RefreshSettingsDot();
                ui.Settings.Audio?.RefreshSettingsTabButtons();
                ui.Settings.Core?.RefreshFFmpegCardUi();
                ui.Export.ConverterTrackInfo?.RefreshContainerOptions();
                if (status.IsInstalled && !status.IsWorking) {
                    AppLogger.Warn($"Bundled FFmpeg probe failed at '{status.LocalPath}' (ver={status.InstalledVersion}).");
                } else if (!silent && status.IsInstalled && status.IsWorking) {
                    string ver = string.IsNullOrEmpty(status.InstalledVersion) ? "OK" : status.InstalledVersion;
                    Toast.MakeText(host, string.Format(S["FFmpegUpToDate"], ver), ToastLength.Short).Show();
                } else if (!silent && !status.IsInstalled) {
                    ShowError(S["FFmpegNotInstalled"]);
                }
            });
        } catch (Exception ex) {
            AppLogger.Error("CheckFFmpegUpdateAsync", ex);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.RefreshFFmpegCardUi();
                if (!silent) {
                    ShowError(ex.Message);
                }
            });
        }
    }

    public async Task CheckTruehddUpdateAsync(bool silent) {
        if (!ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        try {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.SetTruehddStatus(S["CheckingUpdate"], -1);
            });
            TruehddStatusResult status = await TruehddInstallerService.CheckStatusAsync(host, ui.ShellState.store);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.ShellState.latestTruehddStatus = status;
            AppLogger.Info($"truehdd status: installed={status.IsInstalled}, local='{status.LocalPath}', ver='{status.InstalledVersion}'");

            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                if (!string.IsNullOrEmpty(status.LocalPath)) {
                    Truehdd.CustomExecutablePath = status.LocalPath;
                }
                RefreshSettingsDot();
                ui.Settings.Audio?.RefreshSettingsTabButtons();
                ui.Settings.Core?.RefreshTruehddCardUi();
                if (!silent && status.IsInstalled) {
                    string ver = string.IsNullOrEmpty(status.InstalledVersion) ? "OK" : status.InstalledVersion;
                    Toast.MakeText(host, string.Format(S["TruehddUpToDate"], ver), ToastLength.Short).Show();
                } else if (!silent && !status.IsInstalled) {
                    ShowError(S["TruehddNotInstalled"]);
                }
            });
        } catch (Exception ex) {
            AppLogger.Error("CheckTruehddUpdateAsync", ex);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.RefreshTruehddCardUi();
                if (!silent) {
                    ShowError(ex.Message);
                }
            });
        }
    }

    public async Task CheckForUpdatesAsync(bool silent) {
        if (!ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        try {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.SetSettingsUpdateStatus(S["CheckingUpdate"], -1);
            });
            UpdateCheckResult result = await AppUpdateService.CheckForUpdateAsync(host);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.ShellState.latestUpdateInfo = result;

            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                RefreshSettingsDot();
                ui.Settings.Core?.RefreshSettingsUpdateUi();
                if (!result.IsUpdateAvailable && !silent) {
                    Toast.MakeText(host, S["UpToDateMsg"], ToastLength.Short).Show();
                }
            });
        } catch (Exception ex) {
            AppLogger.Error("CheckForUpdatesAsync", ex);
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.Settings.Core?.SetSettingsUpdateStatus(ex.Message, 0);
                if (!silent) {
                    ShowError(ex.Message);
                }
            });
        }
    }

    public void StartUpdateDownloadAndInstall() {
        if (!ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        if (ui.ShellState.isUpdateDownloading) {
            return;
        }
        if (!string.IsNullOrEmpty(ui.ShellState.downloadedUpdateApkPath)) {
            if (File.Exists(ui.ShellState.downloadedUpdateApkPath)) {
                InstallDownloadedApk(ui.ShellState.downloadedUpdateApkPath);
                return;
            }
            ui.ShellState.downloadedUpdateApkPath = null;
        }
        if (ui.ShellState.latestUpdateInfo == null || string.IsNullOrEmpty(ui.ShellState.latestUpdateInfo.DownloadUrl)) {
            _ = CheckForUpdatesAsync(silent: false);
            return;
        }

        ui.ShellState.isUpdateDownloading = true;
        ui.RunOnUiThreadSafe(() => {
            if (!ui.IsUiAlive) {
                return;
            }
            ui.Settings.Core?.SetSettingsUpdateStatus(S["DownloadingUpdate"], 0);
        });

        string url = ui.ShellState.latestUpdateInfo.DownloadUrl;
        long expected = ui.ShellState.latestUpdateInfo.AssetSizeBytes;
        string remoteVer = ui.ShellState.latestUpdateInfo.RemoteVersion;
        _ = Task.Run(async () => {
            try {
                string apkPath = await AppUpdateService.DownloadUpdateAsync(host, url, expected, (frac, msg) => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) {
                            return;
                        }
                        ui.Settings.Core?.SetSettingsUpdateStatus(msg, frac);
                    });
                }, remoteVer);
                if (!ui.IsUiAlive) {
                    ui.ShellState.isUpdateDownloading = false;
                    return;
                }
                ui.ShellState.downloadedUpdateApkPath = apkPath;
                ui.RunOnUiThreadSafe(() => {
                    ui.ShellState.isUpdateDownloading = false;
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    ui.Settings.Core?.RefreshSettingsUpdateUi();
                    InstallDownloadedApk(apkPath);
                });
            } catch (Exception ex) {
                AppLogger.Error("StartUpdateDownloadAndInstall", ex);
                if (!ui.IsUiAlive) {
                    ui.ShellState.isUpdateDownloading = false;
                    return;
                }
                ui.RunOnUiThreadSafe(() => {
                    ui.ShellState.isUpdateDownloading = false;
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    ui.Settings.Core?.SetSettingsUpdateStatus(ex.Message, 0);
                    ShowError(ex.Message);
                });
            }
        });
    }

    public void InstallDownloadedApk(string apkPath) {
        if (!ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        if (string.IsNullOrEmpty(apkPath) || !File.Exists(apkPath)) {
            ui.ShellState.downloadedUpdateApkPath = null;
            ui.ShellState.pendingInstallApkPath = null;
            ui.Settings.Core?.RefreshSettingsUpdateUi();
            ShowError("Update APK file not found. Please download the update again.");
            return;
        }
        if (!AppUpdateService.CanInstallPackages(host)) {
            ui.ShellState.pendingInstallApkPath = apkPath;
            OneUiModalDialog.Show(
                host,
                S["UpdateCardTitle"],
                S["AllowUnknownSourcesMsg"],
                icon: OneUiIconType.Info,
                positiveText: "OK",
                onPositive: () => AppUpdateService.OpenUnknownSourcesSettings(host),
                negativeText: S["DismissBtn"]);
            return;
        }
        AppUpdateService.LaunchInstaller(host, apkPath);
    }

    public void ShowError(string msg) {
        MainActivity host = Host;
        if (ui.ShellState.isRunningUiSelfAudit) {
            AppLogger.Info("UI", $"[SelfAudit] Expected modal guard shown: {msg}");
        } else {
            AppLogger.Error($"UI Error shown: {msg}");
        }
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        if (ui.Modals != null) {
            ui.Modals.ShowMessage(
                S["ErrorTitle"],
                msg,
                icon: OneUiIconType.Info,
                iconBadgeColor: ColDanger);
            return;
        }
        OneUiModalDialog.Show(
            host,
            S["ErrorTitle"],
            msg,
            icon: OneUiIconType.Info,
            iconBadgeColor: ColDanger);
    }

    public Dialog ShowMessage(
        string title,
        string message,
        OneUiIconType? icon = null,
        Color? iconBadgeColor = null,
        string positiveText = null,
        Action onPositive = null,
        string negativeText = null,
        Action onNegative = null) {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed) {
            return null;
        }
        if (ui.Modals != null) {
            return ui.Modals.ShowMessage(
                title,
                message,
                icon,
                iconBadgeColor,
                positiveText,
                onPositive,
                negativeText,
                onNegative);
        }
        return OneUiModalDialog.Show(
            host,
            title,
            message,
            icon: icon ?? OneUiIconType.Info,
            iconBadgeColor: iconBadgeColor,
            positiveText: positiveText ?? S["OkBtn"],
            onPositive: onPositive,
            negativeText: negativeText,
            onNegative: onNegative);
    }

    public void ShowMessageDialog(string title, string msg, OneUiIconType icon = OneUiIconType.Info, bool monospace = false) {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        if (ui.Modals != null) {
            if (!monospace) {
                ui.Modals.ShowMessage(title, msg, icon: icon);
            } else {
                ui.Modals.ShowModal(() => OneUiModalDialog.Show(
                    host,
                    title,
                    msg,
                    icon: icon,
                    monospaceBody: true));
            }
            return;
        }
        OneUiModalDialog.Show(
            host,
            title,
            msg,
            icon: icon,
            monospaceBody: monospace);
    }
}
