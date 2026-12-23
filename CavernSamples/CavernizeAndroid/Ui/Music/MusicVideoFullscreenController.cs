using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages fullscreen video stage transitions, cutout/system-bar inset HUD padding,
/// and orientation restoration on exit.
/// </summary>
public sealed class MusicVideoFullscreenController {
    readonly MainUiContext ui;

    public MusicVideoFullscreenController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public static View FindFullscreenVideoHudOverlay(SyncedVideoStageView stage) {
        if (stage == null) {
            return null;
        }
        for (int i = 0; i < stage.ChildCount; i++) {
            if (stage.GetChildAt(i) is FrameLayout fl) {
                return fl;
            }
        }
        return null;
    }

    public void ToggleVideoFullscreen() {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.fullscreenVideoDlg != null) {
            ExitVideoFullscreenIfNeeded();
            return;
        }
        if (ui.Music.Core.MusicVideoStage == null) {
            return;
        }

        double curSec = ui.PlayerEngine?.CurrentSeconds ?? 0;
        ui.Music.Core.MusicVideoStage.PrepareSurfaceTransferSeek(curSec);
        (ui.Music.Core.MusicVideoStage.Parent as ViewGroup)?.RemoveView(ui.Music.Core.MusicVideoStage);

        FrameLayout fsRoot = new(ui.Activity);
        fsRoot.SetBackgroundColor(Color.Black);
        fsRoot.AddView(ui.Music.Core.MusicVideoStage, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));

        Dialog dlg = new(ui.Activity);
        dlg.RequestWindowFeature((int)WindowFeatures.NoTitle);
        dlg.SetContentView(fsRoot);
        dlg.SetCancelable(true);
        if (dlg.Window != null) {
            dlg.Window.SetBackgroundDrawable(new Android.Graphics.Drawables.ColorDrawable(Color.Black));
            dlg.Window.SetLayout(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
                if (!OperatingSystem.IsAndroidVersionAtLeast(35)) {
#pragma warning disable CS0618, CA1422
                    dlg.Window.SetDecorFitsSystemWindows(false);
#pragma warning restore CS0618, CA1422
                }
                if (dlg.Window.Attributes != null) {
                    dlg.Window.Attributes.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
                    dlg.Window.Attributes = dlg.Window.Attributes;
                }
                View hudOverlay = FindFullscreenVideoHudOverlay(ui.Music.Core.MusicVideoStage);
                fsRoot.SetOnApplyWindowInsetsListener(new CavernizeAndroid.Ui.Shell.MainInsetsAndBackController.RootInsetsListener(insets => {
                    if (insets == null || hudOverlay == null || !OperatingSystem.IsAndroidVersionAtLeast(30)) {
                        return;
                    }
                    Insets safe = insets.GetInsets(
                        WindowInsets.Type.DisplayCutout() | WindowInsets.Type.SystemBars());
                    hudOverlay.SetPadding(safe.Left, safe.Top, safe.Right, safe.Bottom);
                }));
            } else {
#pragma warning disable CS0618, CA1422
                dlg.Window.AddFlags(WindowManagerFlags.Fullscreen);
#pragma warning restore CS0618, CA1422
            }
        }
        dlg.DismissEvent += (_, _) => ExitVideoFullscreenIfNeeded();

        ui.MusicRefs.fullscreenVideoDlg = dlg;
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
        ui.Activity.RequestedOrientation = ScreenOrientation.SensorLandscape;
        dlg.Show();
        dlg.Window?.SetLayout(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) {
            IWindowInsetsController ctrl = dlg.Window?.InsetsController;
            if (ctrl != null) {
                ctrl.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                ctrl.Hide(WindowInsets.Type.SystemBars());
            }
            fsRoot.RequestApplyInsets();
        }
        ui.Music.Core.MusicVideoStage.SetFullscreenMode(true);
    }

    public void ExitVideoFullscreenIfNeeded() {
        MainActivity host = ui.Host;
        Dialog dlg = ui.MusicRefs.fullscreenVideoDlg;
        if (dlg == null) {
            return;
        }
        ui.MusicRefs.fullscreenVideoDlg = null;
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();

        try {
            double curSec = ui.PlayerEngine?.CurrentSeconds ?? 0;
            ui.Music.Core.MusicVideoStage?.PrepareSurfaceTransferSeek(curSec);
            FindFullscreenVideoHudOverlay(ui.Music.Core.MusicVideoStage)?.SetPadding(0, 0, 0, 0);
            if (ui.Music.Core.MusicVideoStage?.Parent is ViewGroup parent) {
                parent.RemoveView(ui.Music.Core.MusicVideoStage);
            }
            if (ui.Music.Core.MusicVideoSlot != null && ui.Music.Core.MusicVideoStage != null) {
                ui.Music.Core.MusicVideoSlot.AddView(ui.Music.Core.MusicVideoStage, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent,
                    ViewGroup.LayoutParams.MatchParent));
                ui.Music.Core.MusicVideoStage.SetFullscreenMode(false);
            }
        } catch {
            // Ignore view hierarchy cleanup races
        }

        try {
            if (dlg.IsShowing) {
                dlg.Dismiss();
            }
            dlg.Dispose();
        } catch {
            // Ignore
        }

        // Automatically rotate back to Portrait on fullscreen exit, then release sensor lock cleanly
        ui.Activity.RequestedOrientation = ScreenOrientation.Portrait;
        ui.ShellState.uiHandler?.PostDelayed(() => {
            if (!ui.ShellState.uiDestroyed && ui.MusicRefs.fullscreenVideoDlg == null) {
                ui.Activity.RequestedOrientation = ScreenOrientation.Unspecified;
            }
        }, 1400);
    }
}
