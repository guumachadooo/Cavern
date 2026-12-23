using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages edge-to-edge window configuration, system bar/cutout/IME inset propagation,
/// and internal/predictive back navigation for the main shell activity.
/// </summary>
public sealed class MainInsetsAndBackController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MainInsetsAndBackController"/> bound to <paramref name="ui"/>.</summary>
    public MainInsetsAndBackController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    Color ColBg => ui.ColBg;

    /// <summary>Forwards applied root <see cref="WindowInsets"/> and consumes them on API 30+.</summary>
    public sealed class RootInsetsListener(Action<WindowInsets> onApply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets) {
            onApply?.Invoke(insets);
            return OperatingSystem.IsAndroidVersionAtLeast(30) ? WindowInsets.Consumed : insets;
        }
    }

    /// <summary>Predictive back callback bridging Android 13+ system back events to internal navigation.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    public sealed class InternalBackInvokedCallback(Action onBack) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback {
        public void OnBackInvoked() => onBack?.Invoke();
    }

    /// <summary>Configures edge-to-edge window flags, cutout mode, and dark system bar appearance.</summary>
    public void ConfigureEdgeToEdgeWindow(Window win) {
        if (win == null) {
            return;
        }
        win.DecorView?.SetBackgroundColor(ColBg);
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35)) {
#pragma warning disable CS0618, CA1422
                win.SetDecorFitsSystemWindows(false);
#pragma warning restore CS0618, CA1422
            }
            if (win.Attributes != null) {
                win.Attributes.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
                win.Attributes = win.Attributes;
            }
            IWindowInsetsController ctrl = win.InsetsController;
            if (ctrl != null) {
                ctrl.SetSystemBarsAppearance(
                    0,
                    (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars));
            }
        }
    }

    /// <summary>Extracts system bars, display cutout, and IME insets and re-applies shell padding.</summary>
    public void ApplyWindowInsets(WindowInsets insets) {
        MainActivity host = Host;
        if (insets == null || ui.ShellState.uiDestroyed) {
            return;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
            Android.Graphics.Insets bars = insets.GetInsets(
                WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            Android.Graphics.Insets ime = insets.GetInsets(WindowInsets.Type.Ime());
            ui.ShellState.insetLeftPx = bars.Left;
            ui.ShellState.insetTopPx = bars.Top;
            ui.ShellState.insetRightPx = bars.Right;
            ui.ShellState.insetBarsBottomPx = bars.Bottom;
            ui.ShellState.insetImeBottomPx = ime.Bottom;
        } else {
#pragma warning disable CS0618, CA1422
            ui.ShellState.insetLeftPx = insets.SystemWindowInsetLeft;
            ui.ShellState.insetTopPx = insets.SystemWindowInsetTop;
            ui.ShellState.insetRightPx = insets.SystemWindowInsetRight;
            ui.ShellState.insetBarsBottomPx = insets.SystemWindowInsetBottom;
            ui.ShellState.insetImeBottomPx = 0;
#pragma warning restore CS0618, CA1422
        }
        ApplyCurrentWindowInsetsPadding();
    }

    /// <summary>Applies cached system/IME inset margins and padding across root chrome, tabs, mini-player, and overlays.</summary>
    public void ApplyCurrentWindowInsetsPadding() {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        ui.ShellState.rootLayoutHost?.SetPadding(ui.ShellState.insetLeftPx, ui.ShellState.insetTopPx, ui.ShellState.insetRightPx, 0);

        int scrollBottom = Math.Max(ui.ShellState.insetBarsBottomPx, ui.ShellState.insetImeBottomPx);
        bool imeOpen = ui.ShellState.insetImeBottomPx > ui.ShellState.insetBarsBottomPx + ui.Shell.Helpers.Dp(48);
        if (ui.Music.Core.MusicTabRootPage != null) {
            ui.Music.Core.MusicTabRootPage.SetPadding(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(16), 0);
        }
        if (ui.Music.NowPlayingSheet.NowPlayingSheetHost != null) {
            ui.Music.NowPlayingSheet.NowPlayingSheetHost.SetPadding(ui.ShellState.insetLeftPx, ui.ShellState.insetTopPx, ui.ShellState.insetRightPx, ui.ShellState.insetBarsBottomPx);
            if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen && ui.Music.NowPlayingSheet.ActiveNowPlayingSubView != 2) {
                ui.Music.Core.UpdatePlayTabSpacingForViewport(force: true);
            }
        }
        if (ui.Music.Core.MusicLibraryScrollView != null) {
            ui.Music.Core.MusicLibraryScrollView.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(162) + scrollBottom);
        }
        if (ui.ShellState.workspaceChromeHost != null) {
            int cutoutL = 0;
            int cutoutR = 0;
            if (OperatingSystem.IsAndroidVersionAtLeast(28)) {
                var cutout = host.Window?.DecorView?.RootWindowInsets?.DisplayCutout;
                if (cutout != null) {
                    cutoutL = Math.Max(0, cutout.SafeInsetLeft - ui.ShellState.insetLeftPx);
                    cutoutR = Math.Max(0, cutout.SafeInsetRight - ui.ShellState.insetRightPx);
                }
            }
            ui.ShellState.workspaceChromeHost.SetPadding(ui.Shell.Helpers.Dp(14) + cutoutL, ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(14) + cutoutR, ui.Shell.Helpers.Dp(4));
        }
        if (ui.ShellState.tabPages != null) {
            for (int i = 1; i < ui.ShellState.tabPages.Length; i++) {
                LinearLayout page = ui.ShellState.tabPages[i];
                if (page == null) {
                    continue;
                }
                int topDp = 4;
                page.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(topDp), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(166) + scrollBottom);
            }
        }
        if (ui.ShellState.bottomScrimView?.LayoutParameters is FrameLayout.LayoutParams scrimLp) {
            int targetH = ui.Shell.Helpers.Dp(98) + scrollBottom;
            if (scrimLp.Height != targetH) {
                scrimLp.Height = targetH;
                ui.ShellState.bottomScrimView.LayoutParameters = scrimLp;
            }
        }
        if (ui.Music.MiniPlayer.MiniPlayerBarHost?.LayoutParameters is FrameLayout.LayoutParams mpLp) {
            int mpLeft = ui.Shell.Helpers.Dp(14) + ui.ShellState.insetLeftPx;
            int mpRight = ui.Shell.Helpers.Dp(14) + ui.ShellState.insetRightPx;
            int mpBottom = ui.Shell.Helpers.Dp(76) + scrollBottom;
            if (mpLp.LeftMargin != mpLeft || mpLp.RightMargin != mpRight || mpLp.BottomMargin != mpBottom) {
                mpLp.LeftMargin = mpLeft;
                mpLp.RightMargin = mpRight;
                mpLp.BottomMargin = mpBottom;
                ui.Music.MiniPlayer.MiniPlayerBarHost.LayoutParameters = mpLp;
            }
        }
        if (ui.Music.MiniPlayer.MiniPlayerBarHost != null) {
            bool showMini = ui.ShellState.isBottomNavVisible && !ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen && !imeOpen;
            ViewStates mpTarget = showMini ? ViewStates.Visible : ViewStates.Gone;
            if (ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility != mpTarget) {
                ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility = mpTarget;
                ui.Music.MiniPlayer.MiniPlayerBarHost.Alpha = showMini ? 1f : 0f;
            }
        }
        if (ui.ShellState.navFrostedHost?.LayoutParameters is FrameLayout.LayoutParams navLp) {
            int targetLeft = ui.Shell.Helpers.Dp(14) + ui.ShellState.insetLeftPx;
            int targetRight = ui.Shell.Helpers.Dp(14) + ui.ShellState.insetRightPx;
            int targetBottom = ui.Shell.Helpers.Dp(12) + scrollBottom;
            if (navLp.LeftMargin != targetLeft || navLp.RightMargin != targetRight || navLp.BottomMargin != targetBottom) {
                navLp.LeftMargin = targetLeft;
                navLp.RightMargin = targetRight;
                navLp.BottomMargin = targetBottom;
                ui.ShellState.navFrostedHost.LayoutParameters = navLp;
                if (!imeOpen) {
                    ui.ShellState.navFrostedHost.Post(() => {
                        if (!ui.IsUiAlive) {
                            return;
                        }
                        ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(180);
                    });
                }
            }
        }
        if (ui.ShellState.navFrostedHost != null) {
            bool shouldShowNav = ui.ShellState.isBottomNavVisible && !imeOpen;
            ViewStates targetVis = shouldShowNav ? ViewStates.Visible : ViewStates.Gone;
            if (ui.ShellState.navFrostedHost.Visibility != targetVis) {
                ui.ShellState.navFrostedHost.Animate()?.Cancel();
                ui.ShellState.navFrostedHost.Visibility = targetVis;
                ui.ShellState.navFrostedHost.Alpha = shouldShowNav ? 1f : 0f;
                ui.ShellState.navFrostedHost.TranslationY = shouldShowNav ? 0f : ui.Shell.Helpers.Dp(34);
                ui.ShellState.navFrostedHost.ScaleX = shouldShowNav ? 1f : 0.94f;
                ui.ShellState.navFrostedHost.ScaleY = shouldShowNav ? 1f : 0.94f;
                if (ui.ShellState.bottomScrimView != null) {
                    ui.ShellState.bottomScrimView.Animate()?.Cancel();
                    ui.ShellState.bottomScrimView.Visibility = targetVis;
                    ui.ShellState.bottomScrimView.Alpha = shouldShowNav ? 1f : 0f;
                }
                if (shouldShowNav) {
                    ui.ShellState.navFrostedHost.Post(() => {
                        if (!ui.IsUiAlive) {
                            return;
                        }
                        ui.Controllers.Get<NavigationShellController>()?.PositionTabIndicator(animate: false);
                        ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(180);
                    });
                }
            }
        }
        ui.ShellState.floatingRecorderOverlay?.UpdateInsets(ui.ShellState.insetLeftPx, ui.ShellState.insetTopPx, ui.ShellState.insetRightPx, scrollBottom);
    }

    /// <summary>Returns true when an internal overlay, search, filter, or non-root tab can intercept back navigation.</summary>
    public bool HasInternalBackStep() {
        MainActivity host = Host;
        return ui.MusicRefs.fullscreenVideoDlg != null ||
            ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen ||
            (ui.ShellState.activeTab == 1 && ui.Settings.HubNav.HasSettingsInternalBackStep()) ||
            (ui.ShellState.activeTab == 0 && (
                !string.IsNullOrEmpty(ui.MusicRefs.librarySearchQuery) ||
                ui.MusicRefs.selectedLibraryAlbum != null ||
                ui.MusicRefs.selectedLibraryFolder != null ||
                !string.IsNullOrEmpty(ui.MusicRefs.selectedLibraryArtist))) ||
            ui.ShellState.activeTab != 0;
    }

    /// <summary>Attempts to handle an internal back step; returns false when system back should proceed.</summary>
    public bool TryHandleInternalBack() => HandleInternalBackStep();

    /// <summary>Executes the highest-priority internal back step (video, now-playing, settings, library filter, tab).</summary>
    public bool HandleInternalBackStep() {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed) {
            return false;
        }
        if (ui.MusicRefs.fullscreenVideoDlg != null) {
            ui.Music.ExitVideoFullscreenIfNeededSafe();
            return true;
        }
        if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
            if (ui.Music.NowPlayingSheet.ActiveNowPlayingSubView != 0) {
                ui.Music.NowPlayingSheet.SelectNowPlayingSubView(0);
            } else {
                ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
            }
            return true;
        }
        if (ui.ShellState.activeTab == 1 && ui.Settings.HubNav.TryHandleSettingsBackStep()) {
            SyncPredictiveBackRegistration();
            return true;
        }
        if (ui.ShellState.activeTab == 0) {
            if (!string.IsNullOrEmpty(ui.MusicRefs.librarySearchQuery)) {
                ui.MusicRefs.librarySearchQuery = "";
                ui.MusicRefs.libraryRenderLimit = 72;
                if (ui.MusicRefs.librarySearchInput != null) {
                    ui.MusicRefs.librarySearchInput.Text = "";
                } else {
                    ui.Music.LibraryViews.RenderLibraryView();
                }
                SyncPredictiveBackRegistration();
                return true;
            }
            if (ui.MusicRefs.selectedLibraryAlbum != null || ui.MusicRefs.selectedLibraryFolder != null || !string.IsNullOrEmpty(ui.MusicRefs.selectedLibraryArtist)) {
                ui.MusicRefs.selectedLibraryAlbum = null;
                ui.MusicRefs.selectedLibraryFolder = null;
                ui.MusicRefs.selectedLibraryArtist = null;
                ui.Music.LibraryViews.RenderLibraryView();
                SyncPredictiveBackRegistration();
                return true;
            }
        }
        if (ui.ShellState.activeTab != 0) {
            ui.Shell.Navigation.SwitchTab(0);
            return true;
        }
        return false;
    }

    /// <summary>Registers or unregisters the Android 13+ predictive back callback according to internal back state.</summary>
    public void SyncPredictiveBackRegistration() {
        MainActivity host = Host;
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || ui.ShellState.uiDestroyed) {
            return;
        }
        bool shouldRegister = HasInternalBackStep();
        if (shouldRegister == ui.ShellState.isPredictiveBackRegistered) {
            return;
        }
        try {
            Android.Window.IOnBackInvokedDispatcher dispatcher = host.OnBackInvokedDispatcher;
            if (dispatcher == null) {
                return;
            }
            if (shouldRegister) {
                ui.ShellState.predictiveBackCallback ??= new InternalBackInvokedCallback(() => HandleInternalBackStep());
                dispatcher.RegisterOnBackInvokedCallback(0, ui.ShellState.predictiveBackCallback);
                ui.ShellState.isPredictiveBackRegistered = true;
            } else if (ui.ShellState.predictiveBackCallback != null) {
                dispatcher.UnregisterOnBackInvokedCallback(ui.ShellState.predictiveBackCallback);
                ui.ShellState.isPredictiveBackRegistered = false;
            }
        } catch (Exception ex) {
            AppLogger.Warn($"SyncPredictiveBackRegistration: {ex.Message}");
        }
    }
}
