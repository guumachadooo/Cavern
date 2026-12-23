using Android.Animation;
using Android.Graphics;
using Android.Views;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages top-level shell navigation: tab switching strip animations, workspace chrome visibility,
/// floating bottom navigation bar animations, tab indicator pill positioning, and settings OTA badge state.
/// </summary>
public sealed class NavigationShellController {
    readonly MainUiContext ui;

    internal ValueAnimator TabStripAnimator;

    /// <summary>Initializes a new <see cref="NavigationShellController"/> bound to <paramref name="ui"/>.</summary>
    public NavigationShellController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    Color ColText => ui.ColText;

    internal static Android.Views.Animations.PathInterpolator CreateOneUiEase() =>
        new(0.22f, 1f, 0.36f, 1f);

    public bool ShouldShowSettingsDot() =>
        ui.ShellState.latestUpdateInfo?.IsUpdateAvailable == true;

    public void ClearAllTabMotionBlur() {
        MainActivity host = Host;
        if (ui.ShellState.tabContainers == null) {
            return;
        }
        for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
            if (ui.ShellState.tabContainers[i] != null) {
                OneUiMotionBlur.ClearMotionBlur(ui.ShellState.tabContainers[i]);
            }
        }
    }

    internal void CancelActiveSwipeSnap() {
        View[] containers = ui.ShellState.tabContainers;
        if (containers == null) {
            return;
        }
        for (int i = 0; i < containers.Length; i++) {
            if (containers[i] != null) {
                NavigationShellSwipeHost.CancelActiveSnapFor(containers[i]);
                return;
            }
        }
    }

    public void SwitchTab(int idx) => SwitchTabInternal(idx, startOffsetPx: 0f);

    public void SwitchTabInternal(int idx, float startOffsetPx) {
        MainActivity host = Host;
        if (ui.ShellState.tabContainers == null || idx < 0 || idx >= ui.ShellState.tabContainers.Length) {
            return;
        }
        int prevTab = ui.ShellState.activeTab;
        ui.ShellState.activeTab = idx;
        CancelActiveSwipeSnap();
        if (DiagnosticFlightRecorderService.IsRecording && prevTab != idx) {
            DiagnosticFlightRecorderService.RecordEvent(
                "tab_switch",
                "NAV",
                $"tab {prevTab} -> {idx} (startOffsetPx={startOffsetPx:0.0})");
        }
        if (idx != 0) {
            ui.Music.Core.MusicVideoStage?.PauseVideoDecoderOnly();
        } else {
            if (ui.MusicRefs.librarySnapshot == null && !ui.MusicRefs.isLibraryScanning && !ui.MusicRefs.isLibraryIndexBuilding) {
                ui.Music.Library.ScheduleLibraryLoadAndRenderAsync(loadCacheFromDisk: true);
            }
            if (ui.Music.Core.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Video && !ui.Music.Core.IsLibrarySectionOpen) {
                ui.Music.Core.MusicVideoStage?.SyncPlaybackState(ui.ShellState.playerEngine?.IsPlaying == true, ui.ShellState.playerEngine?.CurrentSeconds ?? 0);
            } else if (ui.Music.Core.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics && !ui.Music.Core.IsLibrarySectionOpen) {
                ui.Music.Sections.MusicLyricsView?.UpdatePlayback(ui.ShellState.playerEngine?.CurrentSeconds ?? 0, ui.ShellState.playerEngine?.IsPlaying == true);
            }
        }

        int myGen = ++ui.ShellState.tabSwitchAnimGen;
        ValueAnimator prevAnim = TabStripAnimator;
        TabStripAnimator = null;
        if (prevAnim != null) {
            try { prevAnim.Cancel(); } catch { }
            try { prevAnim.Dispose(); } catch { }
        }
        ClearAllTabMotionBlur();

        if (prevTab != idx) {
            float viewportW = ui.ShellState.tabContainers[idx]?.Parent is View pv && pv.Width > 0
                ? pv.Width
                : (host.Resources?.DisplayMetrics?.WidthPixels ?? 1080);
            float dir = idx > prevTab ? 1f : -1f;
            float outStart = startOffsetPx;
            float outEnd = -dir * viewportW;
            float inStart = dir * viewportW + startOffsetPx;

            View outView = prevTab >= 0 && prevTab < ui.ShellState.tabContainers.Length ? ui.ShellState.tabContainers[prevTab] : null;
            View inView = ui.ShellState.tabContainers[idx];

            // Keep strictly the outgoing and incoming tabs visible (max 2 GPU layers, ZERO unmeasured intermediate tabs)
            for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
                View container = ui.ShellState.tabContainers[i];
                if (container == null) {
                    continue;
                }
                container.Animate()?.Cancel();
                container.Alpha = 1f;
                container.ScaleX = 1f;
                container.ScaleY = 1f;
                if (i == prevTab) {
                    container.Visibility = ViewStates.Visible;
                    container.TranslationX = outStart;
                } else if (i == idx) {
                    container.Visibility = ViewStates.Visible;
                    container.TranslationX = inStart;
                } else {
                    container.Visibility = ViewStates.Gone;
                    container.TranslationX = 0f;
                }
            }

            ui.Music.NowPlayingSheet.SetBackgroundShellHiddenForNowPlaying(false);
            if (ui.ShellState.navFrostedHost != null) {
                ui.ShellState.navFrostedHost.IsSuspendedForTransition = true;
            }
            if (ui.Music.MiniPlayer.MiniPlayerBarHost != null) {
                ui.Music.MiniPlayer.MiniPlayerBarHost.IsSuspendedForTransition = true;
            }
            if (outView != null) {
                OneUiMotionBlur.ClearHardwareLayer(outView);
                outView.Alpha = 1f;
            }
            if (inView != null) {
                OneUiMotionBlur.ClearHardwareLayer(inView);
                inView.Alpha = 1f;
            }

            const long FixedStripDurationMs = 240L;
            ValueAnimator anim = ValueAnimator.OfFloat(0f, 1f);
            anim.SetDuration(FixedStripDurationMs);
            anim.SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f));
            anim.Update += (_, e) => {
                if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.tabSwitchAnimGen) {
                    return;
                }
                float progress = Math.Clamp((float)(e.Animation?.AnimatedValue ?? 1f), 0f, 1f);
                float arch = 4f * progress * (1f - progress);

                // Keep Alpha=1 and LayerType.None on 1440x2797 full-screen tab containers:
                // avoids 18 MB dmabuf FBO allocation & implicit HWUI saveLayer() GPU stall at 120 Hz.
                if (outView != null) {
                    outView.TranslationX = outStart + (outEnd - outStart) * progress;
                    float outSc = 1f - 0.014f * arch;
                    outView.ScaleX = outSc;
                    outView.ScaleY = outSc;
                }
                if (inView != null) {
                    inView.TranslationX = inStart * (1f - progress);
                    float inSc = 1f - 0.012f * (1f - progress);
                    inView.ScaleX = inSc;
                    inView.ScaleY = inSc;
                }
            };
            void FinalizeStrip() {
                if (!ui.IsUiAlive || myGen != ui.ShellState.tabSwitchAnimGen) {
                    return;
                }
                for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
                    View c = ui.ShellState.tabContainers[i];
                    if (c == null) {
                        continue;
                    }
                    OneUiMotionBlur.ClearMotionBlur(c);
                    OneUiMotionBlur.ClearHardwareLayer(c);
                    c.Alpha = 1f;
                    c.ScaleX = 1f;
                    c.ScaleY = 1f;
                    c.TranslationX = 0f;
                    c.Visibility = i == idx ? ViewStates.Visible : ViewStates.Gone;
                }
                if (TabStripAnimator == anim) {
                    TabStripAnimator = null;
                    ui.ShellState.uiHandler?.Post(() => { try { anim.Dispose(); } catch { } });
                }
                CavernizeAndroid.Ui.Music.MusicPlayerCoreController musicCore = ui.Controllers.Get<CavernizeAndroid.Ui.Music.MusicPlayerCoreController>();
                if (idx == 0 && musicCore != null && !musicCore.IsLibrarySectionOpen) {
                    musicCore.MusicTabRootPage?.Post(() => {
                        if (!ui.IsUiAlive) {
                            return;
                        }
                        ui.Controllers.Get<CavernizeAndroid.Ui.Music.MusicPlayerCoreController>()?.UpdatePlayTabSpacingForViewport(force: true);
                    });
                }
                if (ui.ShellState.navFrostedHost != null) {
                    ui.ShellState.navFrostedHost.IsSuspendedForTransition = false;
                    ui.ShellState.navFrostedHost.ScheduleDeferredBlur(140);
                }
                CavernizeAndroid.Ui.Music.MiniPlayerBarController miniPlayer = ui.Controllers.Get<CavernizeAndroid.Ui.Music.MiniPlayerBarController>();
                if (miniPlayer?.MiniPlayerBarHost != null) {
                    miniPlayer.MiniPlayerBarHost.IsSuspendedForTransition = false;
                    miniPlayer.MiniPlayerBarHost.ScheduleDeferredBlur(140);
                }
            }
            anim.AnimationEnd += (_, _) => FinalizeStrip();
            anim.AnimationCancel += (_, _) => {
                if (TabStripAnimator == anim) {
                    TabStripAnimator = null;
                }
                if (!ui.IsUiAlive) {
                    return;
                }
                ClearAllTabMotionBlur();
                for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
                    View c = ui.ShellState.tabContainers[i];
                    if (c != null) {
                        OneUiMotionBlur.ClearHardwareLayer(c);
                        c.ScaleX = 1f;
                        c.ScaleY = 1f;
                        c.Alpha = 1f;
                        c.TranslationX = 0f;
                        c.Visibility = i == ui.ShellState.activeTab ? ViewStates.Visible : ViewStates.Gone;
                    }
                }
                if (ui.ShellState.navFrostedHost != null) {
                    ui.ShellState.navFrostedHost.IsSuspendedForTransition = false;
                }
                CavernizeAndroid.Ui.Music.MiniPlayerBarController miniPlayer = ui.Controllers.Get<CavernizeAndroid.Ui.Music.MiniPlayerBarController>();
                if (miniPlayer?.MiniPlayerBarHost != null) {
                    miniPlayer.MiniPlayerBarHost.IsSuspendedForTransition = false;
                }
            };
            TabStripAnimator = anim;
            anim.Start();
        } else if (ui.ShellState.tabContainers[idx] is View svCur) {
            ui.Music.NowPlayingSheet.SetBackgroundShellHiddenForNowPlaying(false);
            svCur.Animate()?.Cancel();
            OneUiMotionBlur.ClearMotionBlur(svCur);
            OneUiMotionBlur.ClearHardwareLayer(svCur);
            svCur.Visibility = ViewStates.Visible;
            svCur.Alpha = 1f;
            svCur.ScaleX = 1f;
            svCur.ScaleY = 1f;
            svCur.TranslationX = 0f;
        }
        if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
            ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
        }
        UpdateTabButtonStyles(animate: true);
        ui.Music.MiniPlayer.UpdateTopShellHeaderTitle();
        SetBottomNavBarVisible(!ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen, animate: false);
        if (idx == 0) {
            if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
                ui.Music.NowPlaying.RefreshMusicPlayerUi();
            } else {
                ui.Music.MiniPlayer.RefreshMiniPlayerUi();
            }
        } else if (idx == 1) {
            if (prevTab == 1) {
                ui.Settings.HubNav.OpenSettingsCategory(-1);
            } else {
                ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
            }
            ui.Sound.Hub.RefreshSoundHubCardsUi();
        } else if (idx == 2) {
            ui.Export.Tab.SyncUnifiedExportQueueUi();
        }
        if (TabStripAnimator == null) {
            ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(160);
            ui.Music.MiniPlayer.MiniPlayerBarHost?.ScheduleDeferredBlur(160);
        }
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
    }

    /// <summary>
    /// Smart Chrome-Aware Top Bar Transition (One UI 9 Motion):
    /// Stays 100% stationary across non-Play tabs (3D Room / Studio / Stems / Settings) and
    /// animates strictly when crossing the Play tab boundary (0 &lt;-&gt; 1..4).
    /// </summary>
    public void UpdateWorkspaceChromeVisibility(bool show, bool animate) {
        MainActivity host = Host;
        if (ui.ShellState.workspaceChromeHost == null) {
            return;
        }
        bool currentlyVisible = ui.ShellState.workspaceChromeHost.Visibility == ViewStates.Visible && ui.ShellState.workspaceChromeHost.Alpha > 0.98f;
        if (currentlyVisible == show && !animate) {
            return;
        }
        int myGen = ++ui.ShellState.workspaceChromeAnimGen;
        ui.ShellState.workspaceChromeHost.Animate()?.Cancel();

        if (!animate) {
            ui.ShellState.workspaceChromeHost.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            ui.ShellState.workspaceChromeHost.Alpha = show ? 1f : 0f;
            ui.ShellState.workspaceChromeHost.TranslationY = 0f;
            return;
        }

        if (show) {
            if (ui.ShellState.workspaceChromeHost.Visibility != ViewStates.Visible) {
                ui.ShellState.workspaceChromeHost.Visibility = ViewStates.Visible;
                ui.ShellState.workspaceChromeHost.Alpha = 0f;
                ui.ShellState.workspaceChromeHost.TranslationY = -ui.Shell.Helpers.Dp(12);
            }
            ui.ShellState.workspaceChromeHost.Animate()
                .Alpha(1f)
                .TranslationY(0f)
                .SetDuration(260)
                .SetInterpolator(CreateOneUiEase())
                .WithEndAction(new Java.Lang.Runnable(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.workspaceChromeAnimGen) return;
                    ui.ShellState.workspaceChromeHost.Alpha = 1f;
                    ui.ShellState.workspaceChromeHost.TranslationY = 0f;
                }))
                .Start();
        } else {
            ui.ShellState.workspaceChromeHost.Animate()
                .Alpha(0f)
                .TranslationY(-ui.Shell.Helpers.Dp(10))
                .SetDuration(185)
                .SetInterpolator(new Android.Views.Animations.AccelerateInterpolator(1.25f))
                .WithEndAction(new Java.Lang.Runnable(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.workspaceChromeAnimGen) return;
                    ui.ShellState.workspaceChromeHost.Visibility = ViewStates.Gone;
                    ui.ShellState.workspaceChromeHost.Alpha = 1f;
                    ui.ShellState.workspaceChromeHost.TranslationY = 0f;
                }))
                .Start();
        }
    }

    public void SetBottomNavBarVisible(bool visible, bool animate) {
        MainActivity host = Host;
        if (ui.ShellState.navFrostedHost == null) {
            return;
        }
        ui.ShellState.isBottomNavVisible = visible;
        bool imeOpen = ui.ShellState.insetImeBottomPx > ui.ShellState.insetBarsBottomPx + ui.Shell.Helpers.Dp(48);
        if (visible && imeOpen) {
            ui.ShellState.navFrostedHost.Animate()?.Cancel();
            ui.ShellState.navFrostedHost.Visibility = ViewStates.Gone;
            if (ui.Music.MiniPlayer.MiniPlayerBarHost != null) {
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()?.Cancel();
                ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility = ViewStates.Gone;
            }
            if (ui.ShellState.bottomScrimView != null) {
                ui.ShellState.bottomScrimView.Animate()?.Cancel();
                ui.ShellState.bottomScrimView.Visibility = ViewStates.Gone;
            }
            return;
        }
        int myGen = ++ui.ShellState.navVisAnimGen;
        ui.ShellState.navFrostedHost.Animate()?.Cancel();
        ui.ShellState.bottomScrimView?.Animate()?.Cancel();

        if (!animate) {
            ui.ShellState.navFrostedHost.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
            ui.ShellState.navFrostedHost.Alpha = visible ? 1f : 0f;
            ui.ShellState.navFrostedHost.TranslationY = visible ? 0f : ui.Shell.Helpers.Dp(34);
            ui.ShellState.navFrostedHost.ScaleX = visible ? 1f : 0.94f;
            ui.ShellState.navFrostedHost.ScaleY = visible ? 1f : 0.94f;
            if (ui.Music.MiniPlayer.MiniPlayerBarHost != null) {
                bool showMini = visible && !ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen;
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()?.Cancel();
                ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility = showMini ? ViewStates.Visible : ViewStates.Gone;
                ui.Music.MiniPlayer.MiniPlayerBarHost.Alpha = showMini ? 1f : 0f;
                ui.Music.MiniPlayer.MiniPlayerBarHost.TranslationY = showMini ? 0f : ui.Shell.Helpers.Dp(24);
            }
            if (ui.ShellState.bottomScrimView != null) {
                ui.ShellState.bottomScrimView.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
                ui.ShellState.bottomScrimView.Alpha = visible ? 1f : 0f;
            }
            if (visible) {
                ui.ShellState.navFrostedHost.Post(() => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    PositionTabIndicator(animate: false);
                    ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(140);
                });
            }
            return;
        }

        if (visible) {
            if (ui.ShellState.navFrostedHost.Visibility != ViewStates.Visible) {
                ui.ShellState.navFrostedHost.Visibility = ViewStates.Visible;
                ui.ShellState.navFrostedHost.Alpha = 0f;
                ui.ShellState.navFrostedHost.TranslationY = ui.Shell.Helpers.Dp(28);
                ui.ShellState.navFrostedHost.ScaleX = 0.95f;
                ui.ShellState.navFrostedHost.ScaleY = 0.95f;
            }
            ui.ShellState.navFrostedHost.Animate()
                .Alpha(1f)
                .TranslationY(0f)
                .ScaleX(1f)
                .ScaleY(1f)
                .SetDuration(250)
                .SetInterpolator(CreateOneUiEase())
                .WithEndAction(new Java.Lang.Runnable(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.navVisAnimGen) return;
                    PositionTabIndicator(animate: false);
                    ui.ShellState.navFrostedHost?.ScheduleDeferredBlur(140);
                }))
                .Start();
            if (ui.Music.MiniPlayer.MiniPlayerBarHost != null && !ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
                ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility = ViewStates.Visible;
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()?.Cancel();
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()
                    .Alpha(1f)
                    .TranslationY(0f)
                    .SetDuration(240)
                    .SetInterpolator(CreateOneUiEase())
                    .Start();
            }
            if (ui.ShellState.bottomScrimView != null) {
                ui.ShellState.bottomScrimView.Visibility = ViewStates.Visible;
                ui.ShellState.bottomScrimView.Animate()
                    .Alpha(1f)
                    .SetDuration(250)
                    .SetInterpolator(CreateOneUiEase())
                    .Start();
            }
        } else {
            ui.ShellState.navFrostedHost.Animate()
                .Alpha(0f)
                .TranslationY(ui.Shell.Helpers.Dp(34))
                .ScaleX(0.94f)
                .ScaleY(0.94f)
                .SetDuration(220)
                .SetInterpolator(new Android.Views.Animations.AccelerateInterpolator(1.3f))
                .WithEndAction(new Java.Lang.Runnable(() => {
                    if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.navVisAnimGen) return;
                    ui.ShellState.navFrostedHost.Visibility = ViewStates.Gone;
                }))
                .Start();
            if (ui.Music.MiniPlayer.MiniPlayerBarHost != null) {
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()?.Cancel();
                ui.Music.MiniPlayer.MiniPlayerBarHost.Animate()
                    .Alpha(0f)
                    .TranslationY(ui.Shell.Helpers.Dp(24))
                    .SetDuration(200)
                    .WithEndAction(new Java.Lang.Runnable(() => {
                        if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.navVisAnimGen) return;
                        ui.Music.MiniPlayer.MiniPlayerBarHost.Visibility = ViewStates.Gone;
                    }))
                    .Start();
            }
            if (ui.ShellState.bottomScrimView != null) {
                ui.ShellState.bottomScrimView.Animate()
                    .Alpha(0f)
                    .SetDuration(200)
                    .WithEndAction(new Java.Lang.Runnable(() => {
                        if (ui.ShellState.uiDestroyed || myGen != ui.ShellState.navVisAnimGen) return;
                        ui.ShellState.bottomScrimView.Visibility = ViewStates.Gone;
                    }))
                    .Start();
            }
        }
    }

    public void UpdateTabButtonStyles(bool animate = true) {
        MainActivity host = Host;
        if (ui.ShellState.tabCells == null || ui.ShellState.tabCells.Length == 0) {
            return;
        }
        for (int i = 0; i < ui.ShellState.tabCells.Length; i++) {
            bool active = i == ui.ShellState.activeTab;
            if (ui.ShellState.tabIcons != null && i < ui.ShellState.tabIcons.Length && ui.ShellState.tabIcons[i] != null) {
                ui.ShellState.tabIcons[i].IsTabSelected = active;
            }
            if (ui.ShellState.tabLabels != null && i < ui.ShellState.tabLabels.Length && ui.ShellState.tabLabels[i] != null) {
                ui.ShellState.tabLabels[i].SetTextColor(active ? ColText : Color.Argb(184, 210, 212, 220));
                ui.ShellState.tabLabels[i].Typeface = active ? OneUiTheme.GetAppleFontBold(host) : OneUiTheme.GetAppleFontRegular(host);
            }
        }
        PositionTabIndicator(animate);
    }

    public void PositionTabIndicator(bool animate) => PositionTabIndicator(animate, retriesLeft: 2);

    public void PositionTabIndicator(bool animate, int retriesLeft) {
        if (!ui.IsUiAlive || ui.ShellState.navFrostedHost?.Visibility != ViewStates.Visible) {
            return;
        }
        if (ui.ShellState.tabIndicatorPill == null || ui.ShellState.tabCells == null || ui.ShellState.activeTab < 0 || ui.ShellState.activeTab >= ui.ShellState.tabCells.Length) {
            return;
        }
        View targetHost = ui.ShellState.tabCells[ui.ShellState.activeTab];
        if (targetHost == null) {
            return;
        }
        int targetW = targetHost.Width;
        int targetH = targetHost.Height;
        if (targetW <= 0 || targetH <= 0) {
            if (retriesLeft > 0) {
                targetHost.Post(() => {
                    if (ui.IsUiAlive) {
                        PositionTabIndicator(animate: false, retriesLeft: retriesLeft - 1);
                    }
                });
            }
            return;
        }

        float startX = ui.ShellState.tabIndicatorPill.TranslationX;
        float endX = targetHost.Left;
        float currentRenderedW = (ui.ShellState.tabIndicatorPill.Width > 0 ? ui.ShellState.tabIndicatorPill.Width : targetW) * ui.ShellState.tabIndicatorPill.ScaleX;

        var lp = ui.ShellState.tabIndicatorPill.LayoutParameters;
        bool layoutChanged = false;
        if (lp != null) {
            if (lp.Height != targetH) {
                lp.Height = targetH;
                layoutChanged = true;
            }
            if (lp.Width != targetW) {
                lp.Width = targetW;
                layoutChanged = true;
            }
            if (layoutChanged) {
                ui.ShellState.tabIndicatorPill.LayoutParameters = lp;
            }
        }

        ui.ShellState.tabIndicatorPill.Animate()?.Cancel();
        OneUiMotionBlur.ClearMotionBlur(ui.ShellState.tabIndicatorPill);
        ui.ShellState.tabIndicatorPill.PivotX = 0f;
        if (!animate || targetW <= 0) {
            ui.ShellState.tabIndicatorPill.TranslationX = endX;
            ui.ShellState.tabIndicatorPill.ScaleX = 1f;
            return;
        }

        // Pure GPU TranslationX + ScaleX animation (ZERO requestLayout / LayoutParameters mutations per frame)
        float startScaleX = Math.Clamp(currentRenderedW / Math.Max(1f, targetW), 0.5f, 2f);
        ui.ShellState.tabIndicatorPill.TranslationX = startX;
        ui.ShellState.tabIndicatorPill.ScaleX = startScaleX;
        ui.ShellState.tabIndicatorPill.Animate()
            .TranslationX(endX)
            .ScaleX(1f)
            .SetDuration(250)
            .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
            .Start();
    }
}
