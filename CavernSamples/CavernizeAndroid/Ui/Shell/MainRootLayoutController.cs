using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Builds the top-level One UI 9 root layout hierarchy (backdrop, header, 3-tab swipe host,
/// bottom scrim, floating frosted capsule nav bar, persistent mini-player, now-playing overlay,
/// and floating recorder pill) and manages workspace source file header bars.
/// </summary>
public sealed class MainRootLayoutController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MainRootLayoutController"/> bound to <paramref name="ui"/>.</summary>
    public MainRootLayoutController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColBg => ui.ColBg;
    Color ColAccent => ui.ColAccent;
    Color ColText => ui.ColText;
    MainInsetsAndBackController InsetsAndBack =>
        ui.Controllers.GetOrCreate(() => new MainInsetsAndBackController(ui));

    /// <summary>Constructs and attaches the root One UI 9 shell view hierarchy on the host activity.</summary>
    public void BuildRootUi() {
        MainActivity host = Host;
        OneUiTheme.Initialize(host);
        ui.Shell.SpatialCoord.InitializeUiCoordinator();

        FrameLayout rootFrame = new(host);
        ui.ShellState.rootFrameHost = rootFrame;
        rootFrame.SetBackgroundColor(ColBg);

        // Layer 0: Atmospheric blurred One UI 9 depth backdrop (also breathes with loaded album art palette)
        ui.ShellState.backdropView = new OneUiBackdropView(host);
        rootFrame.AddView(
            ui.ShellState.backdropView,
            new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Layer 1: Main content column (Edge-to-Edge WindowInsets applied dynamically)
        LinearLayout root = new(host) {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.Transparent);
        ui.ShellState.rootLayoutHost = root;

        ui.ShellState.workspaceSourceBars.Clear();
        ui.ShellState.currentHeaderStatusText = S["SelectFilePill"];
        ui.ShellState.currentTrackSummaryText = "";

        // W55.4.1: Removed global workspaceChromeHost (Source File bar now lives locally inside Export tab only).
        ui.ShellState.workspaceChromeHost = null;

        // Compact One UI 9 Top Shell Header (active tab title + top-right Settings Gear with OTA badge)
        root.AddView(
            ui.Music.MiniPlayer.BuildTopShellHeader(),
            new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 3-Tab content frame with horizontal swipe across Library | Sound | Export
        CavernizeAndroid.Ui.TabSwipeHostLayout contentFrame = new(
            host,
            () => ui.ShellState.activeTab,
            () => ui.ShellState.tabContainers?.Length ?? 0,
            idx => (ui.ShellState.tabContainers != null && idx >= 0 && idx < ui.ShellState.tabContainers.Length) ? ui.ShellState.tabContainers[idx] : null,
            ui.Shell.Navigation.SwitchTabInternal,
            () => !ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen);
        LinearLayout libraryTab = ui.Music.Core.BuildMusicPlayerTab();
        LinearLayout stage3dTab = ui.Sound.PlayerTab.BuildPlayerTab();
        LinearLayout soundTab = ui.Sound.Hub.BuildSoundHubTab();
        LinearLayout exportTab = ui.Export.Tab.BuildUnifiedExportTab();
        ui.ShellState.tabPages = [libraryTab, soundTab, exportTab];
        ui.ShellState.tabContainers = new View[ui.ShellState.tabPages.Length];

        for (int i = 0; i < ui.ShellState.tabPages.Length; i++) {
            if (i == 0) {
                // Play tab manages its own zero-scroll Now Playing viewport and internal scrollable Library
                ui.ShellState.tabPages[i].Visibility = i == ui.ShellState.activeTab ? ViewStates.Visible : ViewStates.Gone;
                ui.ShellState.tabContainers[i] = ui.ShellState.tabPages[i];
                contentFrame.AddView(
                    ui.ShellState.tabPages[i],
                    new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            } else {
                ScrollView sv = new(host) {
                    FillViewport = true,
                    VerticalScrollBarEnabled = true
                };
                sv.SetClipToPadding(false);
                sv.SetBackgroundColor(Color.Transparent);
                sv.ScrollChange += (_, ev) => {
                    ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(180);
                    ui.Music.MiniPlayer.UpdateTopShellHeaderScroll(ev.ScrollY);
                };
                sv.AddView(ui.ShellState.tabPages[i]);
                sv.Visibility = i == ui.ShellState.activeTab ? ViewStates.Visible : ViewStates.Gone;
                ui.ShellState.tabContainers[i] = sv;
                contentFrame.AddView(
                    sv,
                    new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            }
        }
        root.AddView(contentFrame, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        rootFrame.AddView(
            root,
            new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // Bottom edge fade scrim so scrolled cards recede smoothly behind the frosted capsule
        View bottomScrim = new(host) {
            Background = new Android.Graphics.Drawables.GradientDrawable(
                Android.Graphics.Drawables.GradientDrawable.Orientation.TopBottom,
                [Color.Transparent.ToArgb(), Color.Argb(205, ColBg.R, ColBg.G, ColBg.B).ToArgb()])
        };
        ui.ShellState.bottomScrimView = bottomScrim;
        rootFrame.AddView(bottomScrim, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(98)) {
            Gravity = GravityFlags.Bottom
        });

        // Layer 2: Samsung Gallery Floating Capsule Bottom Navigation Bar (hidden on Play Now Playing so integrated '+' pill saves 100% vertical space)
        ui.ShellState.navFrostedHost = new OneUiFrostedCapsuleView(host) {
            CornerRadiusDp = 999f,
            GlazeTopColor = OneUiTheme.SurfaceFloatingBar,
            GlazeBottomColor = OneUiTheme.SurfaceFloatingBar,
            BehindViewsProvider = () => [ui.ShellState.backdropView],
            Elevation = ui.Shell.Helpers.Dp(6)
        };
        ui.ShellState.navFrostedHost.SetPadding(ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(4));

        ui.ShellState.navLayer = new FrameLayout(host);
        ui.ShellState.tabIndicatorPill = new View(host) {
            Background = OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SelectedTabPill, OneUiTheme.PillCornerDp)
        };
        ui.ShellState.navLayer.AddView(ui.ShellState.tabIndicatorPill, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(58), ui.Shell.Helpers.Dp(48)) {
            Gravity = GravityFlags.CenterVertical | GravityFlags.Start
        });

        LinearLayout navRow = ui.Shell.Helpers.HRow();
        string[] tabTitles = [S["TabLibrary"], S["TabSound"], S["TabExport"]];
        OneUiTabKind[] tabKinds = [
            OneUiTabKind.Player,
            OneUiTabKind.Room3D,
            OneUiTabKind.Studio
        ];
        ui.ShellState.tabCells = new LinearLayout[3];
        ui.ShellState.tabIcons = new OneUiTabIconView[3];
        ui.ShellState.tabLabels = new TextView[3];
        for (int i = 0; i < 3; i++) {
            int idx = i;
            LinearLayout cell = new(host) { Orientation = Orientation.Vertical };
            cell.SetGravity(GravityFlags.Center);
            cell.SetMinimumHeight(ui.Shell.Helpers.Dp(48));
            cell.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4));
            cell.Background = OneUiTheme.CreateRippleRoundedDrawable(host, Color.Transparent, OneUiTheme.PillCornerDp);
            OneUiTheme.AttachRecoil(cell, 0.94f);

            OneUiTabIconView iconView = new(host, tabKinds[i]);
            cell.AddView(iconView, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(22), ui.Shell.Helpers.Dp(22)));

            TextView labelTv = new(host) {
                Text = tabTitles[i],
                TextSize = 11f,
                Gravity = GravityFlags.Center
            };
            labelTv.SetIncludeFontPadding(false);
            labelTv.Typeface = OneUiTheme.GetAppleFontRegular(host);
            labelTv.SetSingleLine(true);
            labelTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            cell.AddView(labelTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                TopMargin = ui.Shell.Helpers.Dp(2)
            });

            cell.Click += (_, _) => ui.Shell.Navigation.SwitchTab(idx);
            ui.ShellState.tabCells[i] = cell;
            ui.ShellState.tabIcons[i] = iconView;
            ui.ShellState.tabLabels[i] = labelTv;
            navRow.AddView(cell, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }
        ui.ShellState.navLayer.AddView(navRow, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        ui.ShellState.navFrostedHost.AddView(ui.ShellState.navLayer, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Persistent Frosted Mini-Player docked cleanly above the 3-tab capsule
        FrameLayout.LayoutParams miniPlayerLp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            LeftMargin = ui.Shell.Helpers.Dp(14),
            RightMargin = ui.Shell.Helpers.Dp(14),
            BottomMargin = ui.Shell.Helpers.Dp(76)
        };
        rootFrame.AddView(ui.Music.MiniPlayer.BuildPersistentMiniPlayerBar(contentFrame), miniPlayerLp);

        FrameLayout.LayoutParams floatingNavLp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            Gravity = GravityFlags.Bottom | GravityFlags.CenterHorizontal,
            LeftMargin = ui.Shell.Helpers.Dp(14),
            RightMargin = ui.Shell.Helpers.Dp(14),
            BottomMargin = ui.Shell.Helpers.Dp(12)
        };
        rootFrame.AddView(ui.ShellState.navFrostedHost, floatingNavLp);

        // Full-Screen Now Playing Sheet Overlay (Cover | Lyrics | 3D Stage) above all main chrome
        rootFrame.AddView(ui.Music.NowPlayingSheet.BuildNowPlayingSheetOverlay(stage3dTab), new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        host.SetContentView(rootFrame);
        InsetsAndBack.ConfigureEdgeToEdgeWindow(host.Window);
        rootFrame.SetOnApplyWindowInsetsListener(new MainInsetsAndBackController.RootInsetsListener(InsetsAndBack.ApplyWindowInsets));
        InsetsAndBack.ApplyCurrentWindowInsetsPadding();
        rootFrame.RequestApplyInsets();
        ui.Shell.Navigation.UpdateTabButtonStyles(animate: false);
        ui.Music.MiniPlayer.UpdateTopShellHeaderTitle();
        ui.Shell.Navigation.SetBottomNavBarVisible(true, animate: false);
        ui.Music.MiniPlayer.RefreshMiniPlayerUi();
        InsetsAndBack.SyncPredictiveBackRegistration();
        ui.ShellState.navFrostedHost.Post(() => {
            if (!ui.IsUiAlive) {
                return;
            }
            ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(220);
        });
        ui.Shell.Helpers.RefreshAllUiState();
        ui.Sound.FilterStudio.SyncFilterStudioAndToolsFromStore();

        // W64.2: Zero-permission draggable floating diagnostic flight-recorder pill (opt-in via Settings -> Diagnostics)
        ui.ShellState.floatingRecorderOverlay?.Dispose();
        ui.ShellState.floatingRecorderOverlay = new FloatingRecorderController(
            host,
            rootFrame,
            ui.ShellState.store,
            ui.ShellState.uiHandler,
            () => new FlightRecorderStartOptions {
                IncludeDuplexInput = ui.ShellState.store?.FloatingRecorderIncludeDuplexInput == true,
                IncludeVoiceNarration = ui.ShellState.store?.FloatingRecorderIncludeVoiceNarration == true,
                CompressAudioToFlac = true,
                SettingsStore = ui.ShellState.store,
                AudioOutput = ui.ShellState.audioOutput,
                InitialScreen = ui.Shell.Touch.DescribeCurrentUiScreen()
            },
            ui.Shell.Helpers.ConfirmDestructiveAction,
            () => {
                if (!ui.IsUiAlive) {
                    return;
                }
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    ui.Controllers.Get<CavernizeAndroid.Ui.Settings.SettingsFlightRecorderCardController>()?.RefreshFlightRecorderUi();
                });
            },
            ui.Shell.Permissions.EnsureVoiceNarrationMicPermissionFromOverlay);
        ui.Controllers.FloatingRecorder = ui.ShellState.floatingRecorderOverlay;
        ui.ShellState.floatingRecorderOverlay.UpdateInsets(ui.ShellState.insetLeftPx, ui.ShellState.insetTopPx, ui.ShellState.insetRightPx, ui.ShellState.insetBarsBottomPx);
        ui.ShellState.floatingRecorderOverlay.SetEnabled(ui.ShellState.store.FloatingRecorderEnabled);
    }

    /// <summary>Creates and registers a One UI 9 source-file selector pill with expandable track drawer.</summary>
    public LinearLayout CreateWorkspaceSourceBar() {
        MainActivity host = Host;
        LinearLayout barWrap = new(host) { Orientation = Orientation.Vertical };

        LinearLayout row = ui.Shell.Helpers.HRow();
        LinearLayout pillBtn = ui.Shell.Helpers.HRow();
        pillBtn.Background = OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceElevated, OneUiTheme.PillCornerDp);
        pillBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
        OneUiTheme.AttachRecoil(pillBtn, 0.98f);

        OneUiIconView fileNoteIcon = new(host, OneUiIconType.MusicFile, OneUiTheme.IconSliderMedia);
        TextView fileTv = new(host) {
            Text = string.IsNullOrEmpty(ui.ShellState.currentHeaderStatusText) ? S["SelectFilePill"] : ui.ShellState.currentHeaderStatusText,
            TextSize = 12.5f
        };
        fileTv.SetIncludeFontPadding(false);
        fileTv.SetTextColor(OneUiTheme.TextSecondary);
        fileTv.Typeface = OneUiTheme.GetAppleFontMedium(host);
        fileTv.SetSingleLine(true);
        fileTv.Ellipsize = Android.Text.TextUtils.TruncateAt.Middle;

        LinearLayout badge = ui.Shell.Helpers.HRow();
        badge.Visibility = ViewStates.Gone;
        badge.Background = OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.WithAlpha(ColAccent, 195), OneUiTheme.PillCornerDp);
        badge.SetPadding(ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(2));
        TextView badgeTv = ui.Shell.Helpers.Label("", 10.5f, ColText);
        badgeTv.SetIncludeFontPadding(false);
        badgeTv.Typeface = OneUiTheme.GetAppleFontBold(host);
        badge.AddView(badgeTv);

        OneUiIconView chev = new(host, OneUiIconType.ChevronDown, OneUiTheme.TextSub) {
            Visibility = ViewStates.Gone
        };

        pillBtn.AddView(fileNoteIcon, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(15), ui.Shell.Helpers.Dp(15)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        pillBtn.AddView(fileTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        pillBtn.AddView(badge, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
        pillBtn.AddView(chev, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(13)));
        pillBtn.Click += (_, _) => {
            if (host.LoadedFile == null) {
                ui.Shell.Explorer.OpenMediaWithExplorer();
            } else {
                ui.ShellState.fileDetailsExpanded = !ui.ShellState.fileDetailsExpanded;
                ui.Shell.Explorer.UpdateInlineTrackListVisibility();
            }
        };
        row.AddView(pillBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

        LinearLayout openBtn = OneUiPillFactory.CreateIconActionPill(
            host, OneUiIconType.Folder, S["OpenShort"],
            () => ui.Shell.Explorer.OpenMediaWithExplorer(),
            primary: true);
        openBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(9));
        row.AddView(openBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        barWrap.AddView(row);

        LinearLayout drawer = new(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        drawer.Background = OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceCard, 20f);
        drawer.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(10));

        TextView sumTv = ui.Shell.Helpers.Label(ui.ShellState.currentTrackSummaryText, 11.5f, OneUiTheme.TextSub);
        drawer.AddView(sumTv);

        LinearLayout trackList = new(host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        trackList.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, 0);
        drawer.AddView(trackList);

        barWrap.AddView(drawer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = ui.Shell.Helpers.Dp(6) });

        CavernizeAndroid.Ui.WorkspaceSourceBar ws = new() {
            Root = barWrap,
            FilePillBtn = pillBtn,
            FileText = fileTv,
            TrackBadge = badge,
            TrackBadgeLabel = badgeTv,
            Chevron = chev,
            DetailsDrawer = drawer,
            SummaryText = sumTv,
            InlineTrackList = trackList
        };
        ui.ShellState.workspaceSourceBars.Add(ws);
        return barWrap;
    }

    /// <summary>Updates the displayed file status text across all registered workspace source bars.</summary>
    public void SetWorkspaceHeaderText(string text) {
        MainActivity host = Host;
        ui.ShellState.currentHeaderStatusText = text ?? "";
        foreach (CavernizeAndroid.Ui.WorkspaceSourceBar ws in ui.ShellState.workspaceSourceBars) {
            if (ws?.FileText != null) {
                ws.FileText.Text = ui.ShellState.currentHeaderStatusText;
            }
        }
    }

    /// <summary>Updates the expandable track summary text across all registered workspace source bars.</summary>
    public void SetWorkspaceSummaryText(string text) {
        MainActivity host = Host;
        ui.ShellState.currentTrackSummaryText = text ?? "";
        foreach (CavernizeAndroid.Ui.WorkspaceSourceBar ws in ui.ShellState.workspaceSourceBars) {
            if (ws?.SummaryText != null) {
                ws.SummaryText.Text = ui.ShellState.currentTrackSummaryText;
            }
        }
    }
}
