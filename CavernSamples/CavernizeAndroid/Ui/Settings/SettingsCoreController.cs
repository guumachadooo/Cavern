using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern;
using Cavern.Format;
using Cavern.Utilities;

using Cavernize.Logic.Language;
using Cavernize.Logic.Models;
using Cavernize.Logic.Platform;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using VoidX.WPF.Language;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Settings core system/engine cards (Advanced CLI, FFmpeg, truehdd),
/// About/Language/OTA updater card, and shared settings UI helpers.
/// </summary>
public sealed class SettingsCoreController {
    readonly MainUiContext ui;

    internal TextView ffmpegStatusText;
    internal Button ffmpegCheckBtn;
    internal TextView truehddStatusText;
    internal Button truehddCheckBtn;
    internal TextView updateCurrentVerLabel, updateSettingsStatusText;
    internal ProgressBar updateSettingsProgressBar;
    internal Button checkUpdatesBtn, downloadInstallBtn;
    internal Switch autoCheckUpdatesSwitch;

    internal LinearLayout advContentContainer;
    internal OneUiIconView advChevron;
    internal bool isAdvancedExpanded;

    internal Switch muteBedSwitch, muteGroundSwitch, force24Switch, surroundSwapSwitch, wavSkipSwitch, reportModeSwitch, gradingSwitch;
    internal Switch pedanticSwitch, unsafeSwitch, keepTempSwitch;

    /// <summary>Initializes a new <see cref="SettingsCoreController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsCoreController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;
    Color ColDanger => ui.ColDanger;

    SettingsHubNavigationController HubNav =>
        ui.Controllers.GetOrCreate(() => new SettingsHubNavigationController(ui));

    public LinearLayout AdvContentContainer {
        get => advContentContainer;
        set => advContentContainer = value;
    }

    public OneUiIconView AdvChevron {
        get => advChevron;
        set => advChevron = value;
    }

    public bool IsAdvancedExpanded {
        get => isAdvancedExpanded;
        set => isAdvancedExpanded = value;
    }

    public void BuildSettingsSystemCards() {
        // Collapsible Advanced Rendering & CLI Options
        LinearLayout advCard = ui.Shell.Helpers.Card();
        LinearLayout advHeader = ui.Shell.Helpers.HRow();
        OneUiTheme.AttachRecoil(advHeader, 0.98f);
        advHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Wrench, OneUiTheme.IconStudioExport, 32));
        TextView advTitleTv = ui.Shell.Helpers.SectionTitle(S["AdvancedTitle"]);
        advTitleTv.SetPadding(ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(8), 0);
        advHeader.AddView(advTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        advChevron = new OneUiIconView(ui.Activity, isAdvancedExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown, OneUiTheme.PeachText);
        advHeader.AddView(advChevron, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)));
        advCard.AddView(advHeader);

        advContentContainer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = isAdvancedExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        advContentContainer.SetPadding(0, ui.Shell.Helpers.Dp(12), 0, 0);
        advHeader.Click += (_, _) => {
            isAdvancedExpanded = !isAdvancedExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(advContentContainer, isAdvancedExpanded);
            advChevron.IconType = isAdvancedExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
        };

        muteBedSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["MuteBed"], Store.MuteBed, v => {
            Store.MuteBed = v;
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.MuteBed = v;
            }
            ui.Sound.PlayerTab.RefreshBentoTilesUi?.Invoke();
        }, helpBody: S["TipMuteBed"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        muteGroundSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["MuteGround"], Store.MuteGround, v => {
            Store.MuteGround = v;
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.MuteGround = v;
            }
            ui.Sound.PlayerTab.RefreshBentoTilesUi?.Invoke();
        }, helpBody: S["TipMuteGround"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        force24Switch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["Force24Bit"], Store.Force24Bit, v => Store.Force24Bit = v, helpBody: S["TipForce24Bit"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        surroundSwapSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["SurroundSwap"], Store.SurroundSwap, v => Store.SurroundSwap = v, helpBody: S["TipSurroundSwap"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        wavSkipSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["WavSkip"], Store.WavChannelSkip, v => Store.WavChannelSkip = v, helpBody: S["TipWavSkip"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        reportModeSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["ReportMode"], Store.ReportOnlyMode, v => Store.ReportOnlyMode = v, helpBody: S["TipReportMode"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        gradingSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["QualityGrading"], Store.QualityGrading, v => Store.QualityGrading = v, helpBody: S["TipQualityGrading"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);

        ui.Sound.PlayerTab.AddSliderRow(advContentContainer, S["MlpPres"], -1, 4, Store.MlpPresentation, v => {
            Store.MlpPresentation = v;
            Store.ApplyGlobals();
            if (ui.ShellState.decodedTrueHDTrack != null && !ui.ShellState.isPreparingTrueHD) {
                ui.Media.TrueHd.ClearDecodedTrueHDState();
                ui.Media.Binding.BindActiveTrackToUiAndPlayer(ui.ShellState.selectedTrack);
            }
        }, "", useBlue: true, defaultValue: -1, helpBody: S["TipMlpPres"]);

        OneUiInlineSelector qualSelector = new(ui.Activity, S["AudioQuality"]);
        string[] qualNames = Enum.GetNames(typeof(QualityModes));
        qualSelector.SetItems(qualNames, Math.Clamp(Store.AudioQualityIndex, 0, qualNames.Length - 1));
        qualSelector.SelectionChanged += pos => {
            Store.AudioQualityIndex = pos;
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.AudioQuality = (QualityModes)pos;
            }
            HubNav.RefreshSettingsCategorySubtitles();
        };
        advContentContainer.AddView(qualSelector);

        ui.Shell.Helpers.AddDivider(advContentContainer);
        pedanticSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["Pedantic"], Store.Pedantic, v => { Store.Pedantic = v; Store.ApplyGlobals(); }, helpBody: S["TipPedantic"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        unsafeSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["Unsafe"], Store.Unsafe, v => { Store.Unsafe = v; Store.ApplyGlobals(); }, helpBody: S["TipUnsafe"]);
        ui.Shell.Helpers.AddDivider(advContentContainer);
        keepTempSwitch = ui.Sound.PlayerTab.AddSwitchRow(advContentContainer, S["KeepTemp"], Store.KeepTempFiles, v => { Store.KeepTempFiles = v; Store.ApplyGlobals(); });

        if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
            Button permBtn = ui.Shell.Helpers.PillButton(S["StoragePermBtn"], RequestAllFilesAccess);
            advContentContainer.AddView(permBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(8) });
        }

        advCard.AddView(advContentContainer);
        HubNav.RegisterSettingsCard(advCard, categoryIndex: 4, isProOnly: true, "advanced cli render mute bed ground 24-bit surround swap wav report grading mlp quality pedantic unsafe temp storage permission");

        // FFmpeg Audio Engine (Bundled W^X NDK in NativeLibraryDir)
        LinearLayout ffCard = ui.Shell.Helpers.Card(S["FFmpegCardTitle"], OneUiIconType.Gear, OneUiTheme.IconSliderMedia);
        ffmpegStatusText = ui.Shell.Helpers.Label(S["FFmpegNotInstalled"], 12.5f, OneUiTheme.TextSub);
        ffmpegStatusText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        ffCard.AddView(ffmpegStatusText);

        ffmpegCheckBtn = ui.Shell.Helpers.PillButton(S["FFmpegCheckBtn"], () => _ = ui.Shell.Helpers.CheckFFmpegUpdateAsync(silent: false));
        ffCard.AddView(ffmpegCheckBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        ui.Shell.Helpers.AddDivider(ffCard);
        ffCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(ui.Shell.Helpers.Label(S["FFmpegArgsLabel"], 12f, ColMuted), S["FFmpegCardTitle"], S["TipFFmpegArgs"], bottomMarginDp: 2));
        EditText ffArgsBox = new(ui.Activity) { Text = Store.FFmpegExtraArgs, TextSize = 12.5f };
        ffArgsBox.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
        ffArgsBox.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
        ffArgsBox.SetTextColor(ColText);
        ffArgsBox.TextChanged += (_, _) => {
            Store.FFmpegExtraArgs = ffArgsBox.Text;
            ParseFFmpegExtraArgs(ffArgsBox.Text);
        };
        ffCard.AddView(ffArgsBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(4) });
        HubNav.RegisterSettingsCard(ffCard, categoryIndex: 4, isProOnly: false, "ffmpeg engine audio transcode container args");

        // truehdd Dolby TrueHD Engine (Bundled W^X NativeLibraryDir)
        LinearLayout thdCard = ui.Shell.Helpers.Card();
        LinearLayout thdHeader = ui.Shell.Helpers.HRow();
        thdHeader.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        thdHeader.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Sparkles, OneUiTheme.IconAtmosUpmix));
        TextView thdTitleTv = ui.Shell.Helpers.SectionTitle(S["TruehddCardTitle"]);
        thdTitleTv.SetPadding(ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(8), 0);
        thdHeader.AddView(thdTitleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        thdHeader.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["TruehddCardTitle"], S["TipTruehdd"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ui.Shell.Helpers.Dp(26)));
        thdCard.AddView(thdHeader);

        truehddStatusText = ui.Shell.Helpers.Label(S["TruehddNotInstalled"], 12.5f, OneUiTheme.TextSub);
        truehddStatusText.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        thdCard.AddView(truehddStatusText);

        truehddCheckBtn = ui.Shell.Helpers.PillButton(S["TruehddCheckBtn"], () => _ = ui.Shell.Helpers.CheckTruehddUpdateAsync(silent: false));
        thdCard.AddView(truehddCheckBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        HubNav.RegisterSettingsCard(thdCard, categoryIndex: 4, isProOnly: false, "truehdd dolby truehd atmos mlp decoder engine");
    }

    public void BuildSettingsAboutCard() {
        // Language, About & App Version Updater
        LinearLayout helpCard = ui.Shell.Helpers.Card(S["AboutVerSection"], OneUiIconType.Info, OneUiTheme.IconSystemInfo);
        OneUiInlineSelector langSelector = new(ui.Activity, S["LanguageLabel"]);
        string[] langLabels = [S["LangAutoSystem"], S["LangPtBr"], S["LangEnUs"], S["LangHuHu"], S["LangZhCn"]];
        string[] langCodes = ["", "pt-BR", "en-US", "hu-HU", "zh-CN"];
        int curLangIdx = Array.IndexOf(langCodes, Store.LanguageCode ?? "");
        langSelector.SetItems(langLabels, Math.Max(0, curLangIdx));
        langSelector.SelectionChanged += pos => {
            string chosen = langCodes[pos];
            if (!string.Equals(Store.LanguageCode ?? "", chosen, StringComparison.Ordinal)) {
                ApplyLanguage(chosen);
            }
        };
        helpCard.AddView(langSelector);

        LinearLayout helpBtns = ui.Shell.Helpers.HRow();
        helpBtns.SetPadding(0, ui.Shell.Helpers.Dp(10), 0, ui.Shell.Helpers.Dp(4));
        Button guideBtn = ui.Shell.Helpers.PillButton(S["UserGuideBtn"], () => {
            Intent browser = new(Intent.ActionView, Android.Net.Uri.Parse("https://cavern.sbence.hu/cavern/doc.php?p=Cavernize"));
            ui.Activity.StartActivity(browser);
        });
        Button aboutBtn = ui.Shell.Helpers.PillButton(S["AboutBtn"], () => {
            (string verName, long verCode) = AppUpdateService.GetInstalledVersion(ui.Activity);
            string themeLine = OneUiTheme.IsDynamicWallpaperActive ? S["AboutThemeDynamicWallpaper"] : S["AboutThemeOneUiBlue"];
            string engineLine = CavernAmp.Available ? S["AboutEngineCavernAmpActive"] : S["AboutEngineManagedArm64"];
            string msg = string.Format(S["AboutDialogBodyFmt"], Listener.Info, verName, verCode, themeLine, engineLine);
            ui.Shell.Helpers.ShowMessageDialog(S["AboutBtn"], msg, OneUiIconType.Info);
        });
        helpBtns.AddView(guideBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        helpBtns.AddView(aboutBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        helpCard.AddView(helpBtns);

        ui.Shell.Helpers.AddDivider(helpCard);
        (string curVer, long buildNo) = AppUpdateService.GetInstalledVersion(ui.Activity);
        updateCurrentVerLabel = ui.Shell.Helpers.Label(string.Format(S["CurrentVersionLabel"], $"{curVer} (build {buildNo})"), 13f, ColText);
        updateCurrentVerLabel.SetTypeface(null, TypefaceStyle.Bold);
        helpCard.AddView(updateCurrentVerLabel);

        updateSettingsStatusText = ui.Shell.Helpers.Label(S["Ready"], 12f, OneUiTheme.IconSystemInfo);
        updateSettingsStatusText.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        helpCard.AddView(updateSettingsStatusText);

        updateSettingsProgressBar = new ProgressBar(ui.Activity, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000,
            Progress = 0,
            Visibility = ViewStates.Gone
        };
        OneUiTheme.StyleProgressBar(ui.Activity, updateSettingsProgressBar);
        helpCard.AddView(updateSettingsProgressBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(14)) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        LinearLayout updBtns = ui.Shell.Helpers.HRow();
        checkUpdatesBtn = ui.Shell.Helpers.PillButton(S["CheckUpdateBtn"], () => _ = ui.Shell.Helpers.CheckForUpdatesAsync(silent: false));
        downloadInstallBtn = ui.Shell.Helpers.PrimaryButton(S["DownloadInstallBtn"], ui.Shell.Helpers.StartUpdateDownloadAndInstall);
        downloadInstallBtn.Visibility = ViewStates.Gone;
        updBtns.AddView(checkUpdatesBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        updBtns.AddView(downloadInstallBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.2f) { LeftMargin = ui.Shell.Helpers.Dp(8) });
        helpCard.AddView(updBtns);

        ui.Shell.Helpers.AddDivider(helpCard);
        autoCheckUpdatesSwitch = ui.Sound.PlayerTab.AddSwitchRow(helpCard, S["AutoCheckSwitch"], Store.AutoCheckUpdates, v => Store.AutoCheckUpdates = v);
        HubNav.RegisterSettingsCard(helpCard, categoryIndex: 5, isProOnly: false, "language about version ota update guide credits");
        HubNav.RegisterSettingsCard(ui.Shell.Modular.BuildSettingsModularLayoutCard(), categoryIndex: 5, isProOnly: false, "modular layout quick panel reorder customize play room oneui9 blocks");
    }

    public void SetFFmpegStatus(string msg, double _) {
        if (ffmpegStatusText != null) {
            ffmpegStatusText.Text = msg ?? "";
        }
    }

    public void RefreshFFmpegCardUi() {
        if (ffmpegStatusText == null) {
            return;
        }
        bool hasLocal = ui.Ffmpeg.Found || ui.ShellState.latestFFmpegStatus?.IsInstalled == true;
        bool working = ui.ShellState.latestFFmpegStatus != null ? ui.ShellState.latestFFmpegStatus.IsWorking : hasLocal;
        if (hasLocal && working) {
            string ver = !string.IsNullOrEmpty(ui.ShellState.latestFFmpegStatus?.InstalledVersion)
                ? ui.ShellState.latestFFmpegStatus.InstalledVersion
                : (!string.IsNullOrEmpty(Store.InstalledFFmpegVersion) ? Store.InstalledFFmpegVersion : "OK");
            ffmpegStatusText.Text = string.Format(S["FFmpegInstalledVer"], ver);
            ffmpegStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
        } else {
            ffmpegStatusText.Text = S["FFmpegNotInstalled"];
            ffmpegStatusText.SetTextColor(hasLocal ? ColDanger : OneUiTheme.TextSub);
        }
    }

    public void SetTruehddStatus(string msg, double _) {
        if (truehddStatusText != null) {
            truehddStatusText.Text = msg ?? "";
        }
    }

    public void RefreshTruehddCardUi() {
        if (truehddStatusText == null) {
            return;
        }
        bool hasLocal = ui.ShellState.latestTruehddStatus?.IsInstalled == true || !string.IsNullOrEmpty(Store.InstalledTruehddVersion);
        if (hasLocal) {
            string ver = !string.IsNullOrEmpty(ui.ShellState.latestTruehddStatus?.InstalledVersion)
                ? ui.ShellState.latestTruehddStatus.InstalledVersion
                : (!string.IsNullOrEmpty(Store.InstalledTruehddVersion) ? Store.InstalledTruehddVersion : "OK");
            truehddStatusText.Text = string.Format(S["TruehddInstalledVer"], ver);
            truehddStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
        } else {
            truehddStatusText.Text = S["TruehddNotInstalled"];
            truehddStatusText.SetTextColor(OneUiTheme.TextSub);
        }
    }

    public void SetSettingsUpdateStatus(string msg, double progress) {
        if (updateSettingsStatusText != null) {
            updateSettingsStatusText.Text = msg ?? "";
        }
        if (updateSettingsProgressBar != null) {
            if (progress < 0) {
                updateSettingsProgressBar.Visibility = ViewStates.Visible;
                updateSettingsProgressBar.Indeterminate = true;
            } else if (progress > 0 && ui.ShellState.isUpdateDownloading) {
                updateSettingsProgressBar.Visibility = ViewStates.Visible;
                updateSettingsProgressBar.Indeterminate = false;
                updateSettingsProgressBar.Progress = Math.Clamp((int)Math.Round(progress * 1000.0), 0, 1000);
            } else {
                updateSettingsProgressBar.Indeterminate = false;
                updateSettingsProgressBar.Visibility = ViewStates.Gone;
            }
        }
    }

    public void RefreshSettingsUpdateUi() {
        if (downloadInstallBtn == null || updateSettingsStatusText == null) {
            return;
        }
        if (ui.ShellState.latestUpdateInfo?.IsUpdateAvailable == true) {
            double sizeMb = ui.ShellState.latestUpdateInfo.AssetSizeBytes > 0 ? ui.ShellState.latestUpdateInfo.AssetSizeBytes / (1024.0 * 1024.0) : 70.0;
            updateSettingsStatusText.Text = string.Format(S["UpdateAvailableBanner"], ui.ShellState.latestUpdateInfo.RemoteVersion) + $" ({sizeMb:0.0} MB)";
            updateSettingsStatusText.SetTextColor(OneUiTheme.FunctionalOrange);
            downloadInstallBtn.Visibility = ViewStates.Visible;
            downloadInstallBtn.Text = !string.IsNullOrEmpty(ui.ShellState.downloadedUpdateApkPath)
                ? S["InstallReadyBtn"]
                : S["DownloadInstallBtn"];
        } else if (ui.ShellState.latestUpdateInfo != null) {
            updateSettingsStatusText.Text = S["UpToDateMsg"];
            updateSettingsStatusText.SetTextColor(OneUiTheme.FunctionalGreen);
            downloadInstallBtn.Visibility = ViewStates.Gone;
        }
        if (updateSettingsProgressBar != null && !ui.ShellState.isUpdateDownloading) {
            updateSettingsProgressBar.Indeterminate = false;
            updateSettingsProgressBar.Visibility = ViewStates.Gone;
        }
    }

    public EditText NumBox(string value) {
        EditText et = new(ui.Activity) {
            Text = value,
            TextSize = 13f,
            InputType = Android.Text.InputTypes.ClassNumber | Android.Text.InputTypes.NumberFlagDecimal
        };
        et.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 14f);
        et.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6));
        et.Gravity = GravityFlags.CenterHorizontal;
        et.SetTextColor(ColText);
        return et;
    }

    public void ApplyLanguage(string cultureCode) {
        Store.LanguageCode = cultureCode;
        LanguageSettings.CultureOverride = string.IsNullOrEmpty(cultureCode) ? null : cultureCode;
        LogicLocalizationSettings.CultureOverride = LanguageSettings.CultureOverride;
        ConversionStrings.Reload();
        ExternalConverterStrings.Reload();
        RenderReportStrings.Reload();
        TrackStrings.Reload();
        ExportFormat.ReloadFormats();
        AndroidStrings.Reload();

        CavernizeTrack savedTrack = ui.ShellState.selectedTrack;
        AudioFile savedFile = Host.LoadedFile;
        ui.Shell.RootLayout.BuildRootUi();
        if (savedFile != null) {
            Host.OpenContent(savedFile);
            if (savedTrack != null) {
                Host.SelectedTrack = savedTrack;
            }
        }
    }

    public void ReattachPlayerTrack() => ui.Sound.SpatialV42.ReattachPlayerTrackV42();

    public static void SyncSlider(OneUiSeekBar bar, int value, int min, int max, string suffix, string overrideValueText = null) {
        if (bar == null) {
            return;
        }
        int clamped = Math.Clamp(value, min, max);
        int targetProg = clamped - min;
        if (bar.Progress != targetProg) {
            bar.Progress = targetProg;
        }
        bar.ValueText = overrideValueText ?? $"{clamped}{suffix}";
        bar.Invalidate();
    }

    public void ShowModalGuidedHelp(string title, string body, OneUiIconType icon = OneUiIconType.Info) {
        OneUiModalDialog.Show(
            ui.Activity,
            title,
            body,
            icon: icon,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["OkBtn"]);
    }

    public void ParseFFmpegExtraArgs(string raw) {
        Host.RenderingSettings.MergeArguments.Clear();
        if (string.IsNullOrWhiteSpace(raw)) {
            return;
        }
        string[] tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++) {
            if (tokens[i].StartsWith('-') && i + 1 < tokens.Length && !tokens[i + 1].StartsWith('-')) {
                Host.RenderingSettings.MergeArguments.Add(new FFmpegArgument(tokens[i], tokens[i + 1]));
                i++;
            } else {
                Host.RenderingSettings.MergeArguments.Add(new FFmpegArgument(tokens[i], null));
            }
        }
    }

    public void RequestAllFilesAccess() {
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
            try {
                Intent intent = new(Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                    Android.Net.Uri.Parse("package:" + ui.Activity.PackageName));
                ui.Activity.StartActivity(intent);
            } catch {
                Intent intent = new(Android.Provider.Settings.ActionManageAllFilesAccessPermission);
                ui.Activity.StartActivity(intent);
            }
        }
    }
}
