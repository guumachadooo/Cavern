using System.Diagnostics;
using System.Globalization;

using Android.App;
using Android.Views;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Diagnostics;

/// <summary>
/// Live UI, Modal, Interactive Control &amp; Choreographer Latency/Frame-Jank Self-Audit Engine
/// (Layers L8, L9, L10, L12 of <see cref="SelfDiagnosticEngine"/>). Walks all 3 tabs, 4 Sound categories,
/// NowPlaying sheet sub-views, 27 real modals, and live interactive controls on the Android UI thread while sampling real Android
/// <see cref="Choreographer"/> vsync frames to catch main-thread stalls, slow screen opens, dropped frames,
/// text/NaN leaks, and layout defects, then cleanly restores the user's exact navigation state.
/// </summary>
public sealed class SelfAuditController {
    readonly MainUiContext ui;

    public SelfAuditController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    LiveBridgeUiInspector Inspector => ui.Controllers.GetOrCreate(() => new LiveBridgeUiInspector(ui));
    SelfAuditVisualChecks VisualChecks => ui.Controllers.GetOrCreate(() => new SelfAuditVisualChecks(ui));

    public async Task<(List<SelfCheckItem> Checks, List<UiPerfSample> PerfSamples)> RunLiveUiSelfAuditInternalAsync(
        Action<string> onProgress, CancellationToken ct) {
        MainActivity host = ui.Host;
        List<SelfCheckItem> results = [];
        List<UiPerfSample> perfSamples = [];
        if (!ui.IsUiAlive || VisualChecks == null) {
            results.Add(new SelfCheckItem {
                Id = "ui.host_attached",
                Layer = "L8-LiveUI",
                Name = "Live UI Audit",
                Status = SelfCheckStatus.Skip,
                ElapsedMs = 0,
                Details = "MainActivity is not attached or finishing."
            });
            return (results, perfSamples);
        }

        // Snapshot user navigation state so everything restores identically in finally
        (int savedTab, int savedCat, bool savedPro, string savedSearch, bool savedNowPlaying, int savedNowPlayingSub,
         bool savedAdvExpanded, bool savedNeuralProExpanded, int[] auditCategories) =
            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => (
                ui.ShellState.activeTab,
                ui.Settings.HubNav.ActiveSettingsCategory,
                ui.Settings.SearchPro.IsSettingsProMode,
                ui.Settings.SearchPro.SettingsSearchQuery ?? "",
                ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen,
                ui.Music.NowPlayingSheet.ActiveNowPlayingSubView,
                ui.Settings.Core.IsAdvancedExpanded,
                ui.Settings.Neural.IsNeuralProExpanded,
                ui.Settings.HubNav.SettingsCardsRegistry
                    .Where(e => e != null && e.CategoryIndex >= 0)
                    .Select(e => e.CategoryIndex)
                    .Concat(Enumerable.Range(0, ui.Settings.HubNav.SettingsCatSubtitleViews.Length))
                    .Distinct()
                    .OrderBy(c => c)
                    .ToArray()), 4000).ConfigureAwait(false);

        ui.ShellState.isRunningUiSelfAudit = true;
        int vsyncSampledCount = 0;
        try {
            // ==================== L8: 3 TABS + DYNAMIC SOUND/SETTINGS CATEGORIES + NOW PLAYING SHEET GEOMETRY, TEXT & LATENCY AUDIT ====================
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke($"L8/L12: Auditing 3 Tabs & {auditCategories.Length} Sound Categories + Choreographer Latency");
            Stopwatch swL8 = Stopwatch.StartNew();
            UiAuditAccumulator accL8 = new();

            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
                ui.Music.NowPlayingSheet.SetBackgroundShellHiddenForNowPlaying(false);
                if (ui.Music.NowPlayingSheet.NowPlayingSheetHost != null) {
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Animate()?.Cancel();
                    OneUiMotionBlur.ClearMotionBlur(ui.Music.NowPlayingSheet.NowPlayingSheetHost);
                    OneUiMotionBlur.ClearHardwareLayer(ui.Music.NowPlayingSheet.NowPlayingSheetHost);
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Visibility = ViewStates.Gone;
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.TranslationY = 0f;
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Alpha = 1f;
                }
                return true;
            }, 4000).ConfigureAwait(false);
            // W61.4 (D6): Start FrameMetrics window cleanly after initial NowPlaying settle so stale cold-start
            // or prior chaos frames cannot pollute this audit's 120 Hz headroom summary.
            AndroidRuntimeTelemetry.ResetFrameMetricsWindow();
            await Task.Delay(16, ct).ConfigureAwait(false);

            string[] tabLabels = ["Tab0:Library", "Tab1:Sound", "Tab2:Export"];
            for (int t = 0; t < tabLabels.Length; t++) {
                ct.ThrowIfCancellationRequested();
                SelfAuditVisualChecks vc = VisualChecks;
                if (vc == null || !ui.IsUiAlive) break;
                int tabIdx = t;
                (UiPerfSample perf, bool vsyncOk) = await vc.MeasureUiTransitionAsync(tabLabels[tabIdx], () => {
                    ui.Shell.Navigation.SwitchTab(tabIdx);
                    if (tabIdx == 1) {
                        ui.Settings.SearchPro.ClearSettingsSearch();
                        ui.Settings.HubNav.OpenSettingsCategory(-1);
                    }
                }, ct).ConfigureAwait(false);
                if (vsyncOk) vsyncSampledCount++;
                perfSamples.Add(perf);

                await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                    Inspector?.SettleActiveUiAnimationsForAudit(tabIdx);
                    Inspector?.EnsureTabLaidOut(tabIdx);
                    VisualChecks?.AuditViewTree(ui.ShellState.rootFrameHost ?? host.Window?.DecorView, tabLabels[tabIdx], accL8, checkZeroSize: true);
                    return true;
                }, 4000).ConfigureAwait(false);
            }

            // Walk all dynamic Sound/Settings categories in Pro mode so every hidden/pro card is audited too
            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                ui.Shell.Navigation.SwitchTab(1);
                ui.Settings.SearchPro.SetSettingsProModeForAudit(true);
                ui.Settings.SearchPro.ClearSettingsSearch();
                return true;
            }, 4000).ConfigureAwait(false);

            foreach (int catIdx in auditCategories) {
                ct.ThrowIfCancellationRequested();
                SelfAuditVisualChecks vc = VisualChecks;
                if (vc == null || !ui.IsUiAlive) break;
                string catLabel = $"SettingsCat{catIdx}";
                (UiPerfSample perf, bool vsyncOk) = await vc.MeasureUiTransitionAsync(catLabel, () => {
                    ui.Settings.HubNav.OpenSettingsCategory(catIdx);
                }, ct).ConfigureAwait(false);
                if (vsyncOk) vsyncSampledCount++;
                perfSamples.Add(perf);

                await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                    Inspector?.EnsureTabLaidOut(1);
                    VisualChecks?.AuditViewTree((View)ui.Settings.HubNav.SettingsCardsContainer ?? ui.ShellState.rootFrameHost, catLabel, accL8, checkZeroSize: true);
                    return true;
                }, 4000).ConfigureAwait(false);
            }

            string[] nowPlayingSubLabels = ["NowPlaying:Cover", "NowPlaying:Lyrics", "NowPlaying:3DStage"];
            for (int sub = 0; sub < nowPlayingSubLabels.Length; sub++) {
                ct.ThrowIfCancellationRequested();
                SelfAuditVisualChecks vc = VisualChecks;
                if (vc == null || !ui.IsUiAlive) break;
                int subIdx = sub;
                (UiPerfSample perf, bool vsyncOk) = await vc.MeasureUiTransitionAsync(nowPlayingSubLabels[subIdx], () => {
                    ui.Music.NowPlayingSheet.OpenNowPlayingSheet(subIdx);
                }, ct).ConfigureAwait(false);
                if (vsyncOk) vsyncSampledCount++;
                perfSamples.Add(perf);

                await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                    if (ui.Music.NowPlayingSheet.NowPlayingSheetHost != null) {
                        LiveBridgeUiInspector.SettleViewSubtreeAnimations(ui.Music.NowPlayingSheet.NowPlayingSheetHost, 0);
                        ui.Music.NowPlayingSheet.NowPlayingSheetHost.TranslationY = 0f;
                        Inspector?.EnsureRootLaidOut();
                        if (ui.Music.NowPlayingSheet.NowPlayingSheetHost.Width <= 0 || ui.Music.NowPlayingSheet.NowPlayingSheetHost.Height <= 0 || ui.Music.NowPlayingSheet.NowPlayingSheetHost.IsLayoutRequested) {
                            int w = ui.ShellState.rootFrameHost?.Width ?? (host.Resources?.DisplayMetrics?.WidthPixels ?? 1080);
                            int h = ui.ShellState.rootFrameHost?.Height ?? (host.Resources?.DisplayMetrics?.HeightPixels ?? 2400);
                            if (w > 0 && h > 0) {
                                ui.Music.NowPlayingSheet.NowPlayingSheetHost.Measure(
                                    View.MeasureSpec.MakeMeasureSpec(w, MeasureSpecMode.Exactly),
                                    View.MeasureSpec.MakeMeasureSpec(h, MeasureSpecMode.Exactly));
                                ui.Music.NowPlayingSheet.NowPlayingSheetHost.Layout(0, 0, w, h);
                            }
                        }
                        VisualChecks?.AuditViewTree(ui.Music.NowPlayingSheet.NowPlayingSheetHost, nowPlayingSubLabels[subIdx], accL8, checkZeroSize: true);
                    }
                    return true;
                }, 4000).ConfigureAwait(false);
            }

            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
                ui.Music.NowPlayingSheet.SetBackgroundShellHiddenForNowPlaying(false);
                if (ui.Music.NowPlayingSheet.NowPlayingSheetHost != null) {
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Animate()?.Cancel();
                    OneUiMotionBlur.ClearMotionBlur(ui.Music.NowPlayingSheet.NowPlayingSheetHost);
                    OneUiMotionBlur.ClearHardwareLayer(ui.Music.NowPlayingSheet.NowPlayingSheetHost);
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Visibility = ViewStates.Gone;
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.TranslationY = 0f;
                    ui.Music.NowPlayingSheet.NowPlayingSheetHost.Alpha = 1f;
                }
                return true;
            }, 4000).ConfigureAwait(false);
            swL8.Stop();

            SelfCheckStatus stL8 = accL8.Failures.Count > 0
                ? SelfCheckStatus.Fail
                : (accL8.Warnings.Count > 0 ? SelfCheckStatus.Warn : SelfCheckStatus.Pass);
            string detL8 = accL8.Failures.Count > 0
                ? $"{accL8.Failures.Count} UI defect(s), {accL8.Warnings.Count} warn(s) across {accL8.ViewsInspected} views: {string.Join("; ", accL8.Failures.Take(8))}"
                : (accL8.Warnings.Count > 0
                    ? $"0 fatal UI defects, {accL8.Warnings.Count} layout/click warn(s) across {accL8.ViewsInspected} views: {string.Join("; ", accL8.Warnings.Take(8))}"
                    : $"All 3 tabs + {auditCategories.Length} Sound categories clean ({accL8.ViewsInspected} views, {accL8.ButtonsInspected} buttons, {accL8.SelectorsInspected} selectors, 0 NaN/leaks/clipping)");
            results.Add(new SelfCheckItem {
                Id = "ui.tabs_and_settings",
                Layer = "L8-LiveUI",
                Name = $"3 Tabs & {auditCategories.Length} Sound Categories Audit",
                Status = stL8,
                ElapsedMs = swL8.ElapsedMilliseconds,
                Details = detL8
            });

            // ==================== L9: EXHAUSTIVE LIVE MODAL SMOKE + OPEN-LATENCY PROFILING ====================
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke("L9/L12: Live Modal Smoke & Open-Latency Audit (27 Modals)");
            Stopwatch swL9 = Stopwatch.StartNew();
            UiAuditAccumulator accL9 = new();

            (string name, Action opener)[] modals = [
                ("BinauralProfileSelector", ui.Settings.Binaural.ShowBinauralProfileSelectorDialog),
                ("BinauralCredits", ui.Settings.Binaural.ShowBinauralLicenseCreditsDialog),
                ("AutoEqProfileSelector", ui.Settings.AutoEq.ShowAutoEqProfileSelectorDialog),
                ("AutoEqCredits", ui.Settings.AutoEq.ShowAutoEqLicenseCreditsDialog),
                ("PerceptualHrtfWizard", ui.Settings.SpatialWizard.ShowPerceptualHrtfWizardDialog),
                ("OscPort", ui.Settings.Headphones.ShowOscPortModal),
                ("NeuralModels", ui.Settings.NeuralModals.ShowNeuralModelsModal),
                ("ImportCustomOnnx", ui.Settings.OnnxImport.ShowImportCustomOnnxDialog),
                ("LgsrLicenses", ui.Settings.NeuralModals.ShowLgsrLicensesModal),
                ("AutoVocalMixMatch", ui.Settings.VocalChain.ShowAutoVocalMixMatchModal),
                ("CalibrateRtt", ui.Settings.ProAudio.ShowCalibrateRttModal),
                ("Scarlett2i2Controls", ui.Settings.Scarlett.ShowScarlett2i2ControlsModal),
                ("ProAudioCredits", ui.Settings.ProAudio.ShowProAudioCreditsModal),
                ("LiveBridgeConfig", ui.Settings.DiagnosticsCloud.ShowLiveBridgeConfigModal),
                ("CloudLogSync", ui.Settings.DiagnosticsCloud.ShowCloudLogSyncModal),
                ("RenderTarget", ui.Export.ConverterClassic.ShowRenderTargetDialog),
                ("Metadata", ui.Export.ConverterClassic.ShowMetadataDialog),
                ("StudioBatch", ui.Export.ConverterTab.ShowStudioW12BatchDialog),
                ("AudioSpec", ui.Music.Modals.ShowAudioSpecDialog),
                ("LibraryQualityFilter", ui.Music.LibraryFilter.ShowLibraryQualityFilterDialog),
                ("LibrarySort", ui.Music.LibraryFilter.ShowLibrarySortDialog),
                ("SmartCleanInspector", ui.Music.LibraryFilter.ShowSmartCleanInspectorModal),
                ("LibraryFolderFilter", ui.Music.LibraryFilter.ShowLibraryFolderFilterDialog),
                ("OnlineMetadata", ui.Music.OnlineModals.ShowOnlineMetadataDialog),
                ("Subtitles", ui.Music.VolumeSub.ShowSubtitlesDialog),
                ("TrackSelector", ui.Music.Modals.ShowTrackSelectorDialog),
                ("TechnicalStream", ui.Shell.Explorer.ShowTechnicalStreamDialog),
                ("PresetsAndPortability", ui.Sound.Presets.ShowPresetsAndPortabilityModal),
                ("QuickEqCalibration", ui.Sound.QuickEq.ShowQuickEqCalibrationDialog)
            ];

            int openedCount = 0;
            foreach ((string modalName, Action opener) in modals) {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke($"L9/L12 Modal: {modalName}");
                try {
                    SelfAuditVisualChecks vc = VisualChecks;
                    if (vc == null || !ui.IsUiAlive) break;
                    (UiPerfSample perf, bool vsyncOk) = await vc.MeasureUiTransitionAsync($"Modal:{modalName}", () => {
                        OneUiModalDialog.DismissAllActiveDialogs();
                        opener();
                    }, ct).ConfigureAwait(false);
                    if (vsyncOk) vsyncSampledCount++;
                    perfSamples.Add(perf);

                    await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                        IReadOnlyList<Dialog> liveDlgs = OneUiModalDialog.GetActiveDialogs();
                        if (liveDlgs.Count > 0) {
                            openedCount++;
                            for (int i = 0; i < liveDlgs.Count; i++) {
                                View decor = liveDlgs[i]?.Window?.DecorView;
                                if (decor != null) {
                                    LiveBridgeUiInspector.SettleViewSubtreeAnimations(decor, 0);
                                    VisualChecks?.AuditViewTree(decor, $"Modal:{modalName}", accL9, checkZeroSize: decor.Width > 0 && decor.Height > 0);
                                }
                            }
                        }
                        OneUiModalDialog.DismissAllActiveDialogs();
                        return true;
                    }, 4000).ConfigureAwait(false);
                    // W61.4 (D6): Allow SurfaceFlinger/RenderThread a clean vsync breather to retire dialog surfaces
                    // instead of piling 29 consecutive window attach/detach queues into a single frame spike.
                    await Task.Delay(24, ct).ConfigureAwait(false);
                } catch (System.OperationCanceledException) {
                    throw;
                } catch (Exception ex) {
                    accL9.Failures.Add($"{modalName} threw {ex.GetType().Name}: {ex.Message}");
                    try {
                        await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                            OneUiModalDialog.DismissAllActiveDialogs();
                            return true;
                        }, 2000).ConfigureAwait(false);
                    } catch {
                        // Best effort cleanup
                    }
                }
            }
            swL9.Stop();

            SelfCheckStatus stL9 = accL9.Failures.Count > 0
                ? SelfCheckStatus.Fail
                : (accL9.Warnings.Count > 0 ? SelfCheckStatus.Warn : SelfCheckStatus.Pass);
            string detL9 = accL9.Failures.Count > 0
                ? $"{accL9.Failures.Count} modal crash/defect(s) ({openedCount}/{modals.Length} opened): {string.Join("; ", accL9.Failures.Take(8))}"
                : (accL9.Warnings.Count > 0
                    ? $"{openedCount}/{modals.Length} modals clean-open, {accL9.Warnings.Count} warn(s): {string.Join("; ", accL9.Warnings.Take(8))}"
                    : $"All {modals.Length} modals probed cleanly ({openedCount} OneUiModalDialog rendered, {accL9.ViewsInspected} views, 0 crashes/NaN/leaks)");
            results.Add(new SelfCheckItem {
                Id = "ui.modals_smoke",
                Layer = "L9-Modals",
                Name = $"Live Modal Smoke Test ({modals.Length} Dialogs)",
                Status = stL9,
                ElapsedMs = swL9.ElapsedMilliseconds,
                Details = detL9
            });

            // ==================== L10: INTERACTIVE CONTROLS & STATE-TRANSITION STRESS ====================
            ct.ThrowIfCancellationRequested();
            onProgress?.Invoke("L10: Testing Interactive Controls & State Refresh");
            Stopwatch swL10 = Stopwatch.StartNew();
            List<string> ctrlFails = [];
            List<string> ctrlWarns = [];
            int selectorChecks = 0;

            // W61.4 (D6): Execute the 4 L10 interactive checks in separate UI frames with a 1-frame breather
            // so search + Pro toggle + full view-tree selector walk + full refresh never fuse into an artificial mega-frame.
            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                ui.Shell.Navigation.SwitchTab(1);
                ui.Settings.HubNav.OpenSettingsCategory(-1);

                // 1. Settings search filter -> verify non-empty matches -> clear
                if (ui.Settings.SearchPro.SettingsSearchInput != null) {
                    ui.Settings.SearchPro.SettingsSearchInput.Text = "binaural";
                    int visibleMatches = ui.Settings.HubNav.SettingsCardsRegistry.Count(e => e.Card != null && e.Card.Visibility == ViewStates.Visible);
                    if (visibleMatches == 0) {
                        ctrlFails.Add("Settings search 'binaural' matched 0 cards");
                    }
                    ui.Settings.SearchPro.ClearSettingsSearch();
                    if (!string.IsNullOrEmpty(ui.Settings.SearchPro.SettingsSearchQuery)) {
                        ctrlFails.Add("ClearSettingsSearch did not clear query");
                    }
                } else {
                    ctrlWarns.Add("settingsSearchInput null");
                }
                return true;
            }, 4000).ConfigureAwait(false);
            await Task.Delay(16, ct).ConfigureAwait(false);

            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                // 2. Pro mode toggle round-trip (memory-only, skip SharedPreferences write)
                bool beforePro = ui.Settings.SearchPro.IsSettingsProMode;
                ui.Settings.SearchPro.SetSettingsProModeForAudit(!beforePro);
                if (ui.Settings.SearchPro.IsSettingsProMode == beforePro) {
                    ctrlFails.Add("SetSettingsProModeForAudit failed to toggle state");
                }
                ui.Settings.SearchPro.SetSettingsProModeForAudit(beforePro);
                return true;
            }, 4000).ConfigureAwait(false);
            await Task.Delay(16, ct).ConfigureAwait(false);

            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                // 3. Verify all OneUiInlineSelector controls in settings tree have valid items & selection
                void InspectSelectors(View v) {
                    if (v == null) return;
                    if (v is OneUiInlineSelector sel) {
                        selectorChecks++;
                        if (sel.ItemCount <= 0) {
                            ctrlWarns.Add("OneUiInlineSelector has 0 items");
                        } else if (sel.SelectedIndex < 0 || sel.SelectedIndex >= sel.ItemCount) {
                            ctrlFails.Add($"OneUiInlineSelector out-of-range index {sel.SelectedIndex}/{sel.ItemCount}");
                        }
                    }
                    if (v is ViewGroup vg) {
                        for (int i = 0; i < vg.ChildCount; i++) {
                            InspectSelectors(vg.GetChildAt(i));
                        }
                    }
                }
                InspectSelectors(ui.ShellState.rootFrameHost);
                return true;
            }, 4000).ConfigureAwait(false);
            await Task.Delay(16, ct).ConfigureAwait(false);

            await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                // 4. Full UI refresh stress (must never throw)
                ui.Shell.Helpers.RefreshAllUiState();
                ui.Settings.Audio.RefreshSettingsTabButtons();
                ui.Settings.Diagnostics.RefreshLogSummaryLabel();
                return true;
            }, 4000).ConfigureAwait(false);
            swL10.Stop();

            SelfCheckStatus stL10 = ctrlFails.Count > 0
                ? SelfCheckStatus.Fail
                : (ctrlWarns.Count > 0 ? SelfCheckStatus.Warn : SelfCheckStatus.Pass);
            string detL10 = ctrlFails.Count > 0
                ? $"Control failures: {string.Join("; ", ctrlFails)}"
                : (ctrlWarns.Count > 0
                    ? $"Controls OK with warns: {string.Join("; ", ctrlWarns)}"
                    : $"Settings search, Pro Mode toggle, {selectorChecks} inline selectors & full RefreshAllUiState passed");
            results.Add(new SelfCheckItem {
                Id = "ui.interactive_controls",
                Layer = "L10-Controls",
                Name = "Interactive Controls & Refresh Audit",
                Status = stL10,
                ElapsedMs = swL10.ElapsedMilliseconds,
                Details = detL10
            });

            // ==================== L12: UI LATENCY & CHOREOGRAPHER FRAME-JANK SUMMARY ====================
            List<UiPerfSample> stalls = perfSamples.Where(p => p.Status == "STALL").OrderByDescending(p => p.FirstFrameMs).ToList();
            List<UiPerfSample> slows = perfSamples.Where(p => p.Status == "SLOW").OrderByDescending(p => p.FirstFrameMs).ToList();
            long[] sortedMs = perfSamples.Select(p => p.FirstFrameMs).OrderBy(x => x).ToArray();
            long p50 = sortedMs.Length > 0 ? sortedMs[sortedMs.Length / 2] : 0;
            long p95 = sortedMs.Length > 0 ? sortedMs[(int)Math.Min(sortedMs.Length - 1, Math.Ceiling(sortedMs.Length * 0.95) - 1)] : 0;
            int totalDrops = perfSamples.Sum(p => p.DroppedFrames);
            UiPerfSample worst = perfSamples.OrderByDescending(p => p.FirstFrameMs).FirstOrDefault();

            SelfCheckStatus stL12 = stalls.Count > 0
                ? SelfCheckStatus.Fail
                : (slows.Count > 0 ? SelfCheckStatus.Warn : SelfCheckStatus.Pass);
            string detL12;
            string modeTag = vsyncSampledCount == 0
                ? " [background UI-block mode]"
                : (vsyncSampledCount < perfSamples.Count ? $" [{vsyncSampledCount}/{perfSamples.Count} vsync]" : "");
            if (stalls.Count > 0) {
                string topStalls = string.Join(", ", stalls.Take(5).Select(s => $"{s.Target}(ui={s.UiThreadBlockMs}ms,1st={s.FirstFrameMs}ms,budget={s.BudgetMs}ms,drops={s.DroppedFrames})"));
                detL12 = $"{stalls.Count} UI stall(s), {slows.Count} slow ({perfSamples.Count} targets, P50={p50}ms, P95={p95}ms, drops={totalDrops}){modeTag}: {topStalls}";
            } else if (slows.Count > 0) {
                string topSlows = string.Join(", ", slows.Take(5).Select(s => $"{s.Target}(ui={s.UiThreadBlockMs}ms,1st={s.FirstFrameMs}ms,budget={s.BudgetMs}ms,drops={s.DroppedFrames})"));
                detL12 = $"0 stalls, {slows.Count} slower-than-budget target(s) ({perfSamples.Count} profiled, P50={p50}ms, P95={p95}ms, drops={totalDrops}){modeTag}: {topSlows}";
            } else {
                string worstDesc = worst != null ? $"{worst.Target}={worst.FirstFrameMs}ms" : "n/a";
                detL12 = string.Format(
                    CultureInfo.InvariantCulture,
                    "All {0} screens/modals within latency budget (P50={1}ms, P95={2}ms, max={3}, drops={4}){5}",
                    perfSamples.Count, p50, p95, worstDesc, totalDrops, modeTag);
            }
            results.Add(new SelfCheckItem {
                Id = "ui.perf_latency_jank",
                Layer = "L12-PerfJank",
                Name = "UI Open Latency & Choreographer Frame-Jank Profiler",
                Status = stL12,
                ElapsedMs = perfSamples.Sum(p => p.FirstFrameMs),
                Details = detL12
            });

            // W60.1 Strict 50% 120Hz FrameMetrics Headroom Gate (totalFrames >= 15 prevents silent low-sample pass)
            (long fmTotal, double fmCpuP95, double fmTotalP95, long fmFrozen, double fmJank120Pct) =
                AndroidRuntimeTelemetry.GetFrameMetricsHeadroomSummary();
            long maxSimpleMs = perfSamples.Where(p => p.Complexity == "Simple").Select(p => p.FirstFrameMs).DefaultIfEmpty(0).Max();
            long maxHeavyMs = perfSamples.Where(p => p.Complexity == "Heavy").Select(p => p.FirstFrameMs).DefaultIfEmpty(0).Max();
            List<string> headroomFaults = [];
            if (vsyncSampledCount > 0 && fmTotal < 15) {
                headroomFaults.Add($"FrameMetrics totalFrames={fmTotal} < 15");
            }
            if (fmTotal >= 15 && fmCpuP95 > 4.16) {
                headroomFaults.Add($"cpuP95={fmCpuP95:0.00}ms > 4.16ms");
            }
            if (fmTotal >= 15 && fmTotalP95 > 8.33) {
                headroomFaults.Add($"totalP95={fmTotalP95:0.00}ms > 8.33ms");
            }
            if (fmFrozen > 0) {
                headroomFaults.Add($"frozenFrames={fmFrozen}");
            }
            SelfCheckStatus stHeadroom = headroomFaults.Count > 0
                ? SelfCheckStatus.Fail
                : ((maxSimpleMs > 25 || maxHeavyMs > 80) ? SelfCheckStatus.Warn : SelfCheckStatus.Pass);
            string detHeadroom = headroomFaults.Count > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "50% UI headroom FAIL ({0}) [frames={1}, cpuP95={2:0.00}ms, totalP95={3:0.00}ms, simpleMax={4}ms, heavyMax={5}ms]",
                    string.Join("; ", headroomFaults), fmTotal, fmCpuP95, fmTotalP95, maxSimpleMs, maxHeavyMs)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "50% UI headroom {0} (frames={1}, cpuP95={2:0.00}ms<=4.16ms, totalP95={3:0.00}ms<=8.33ms, jank120={4:0.0}%, simpleMax={5}ms, heavyMax={6}ms)",
                    stHeadroom == SelfCheckStatus.Warn ? "WARN" : "PASS",
                    fmTotal, fmCpuP95, fmTotalP95, fmJank120Pct, maxSimpleMs, maxHeavyMs);
            results.Add(new SelfCheckItem {
                Id = "ui.headroom_50pct",
                Layer = "L12-PerfJank",
                Name = "120Hz 50% UI Headroom Gate (totalFrames>=15, cpuP95<=4.16ms)",
                Status = stHeadroom,
                ElapsedMs = 0,
                Details = detHeadroom
            });
        } finally {
            ui.ShellState.isRunningUiSelfAudit = false;
            // Guaranteed restore of the user's exact screen state
            try {
                if (!ui.ShellState.uiDestroyed) {
                    await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                        if (!ui.ShellState.uiDestroyed) {
                            OneUiModalDialog.DismissAllActiveDialogs();
                        }
                        ui.Settings.Core.IsAdvancedExpanded = savedAdvExpanded;
                        if (ui.Settings.Core.AdvContentContainer != null) {
                            ui.Settings.Core.AdvContentContainer.Visibility = savedAdvExpanded ? ViewStates.Visible : ViewStates.Gone;
                        }
                        if (ui.Settings.Core.AdvChevron != null) {
                            ui.Settings.Core.AdvChevron.IconType = savedAdvExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
                        }
                        ui.Settings.Neural.IsNeuralProExpanded = savedNeuralProExpanded;
                        if (ui.Settings.Neural.NeuralProSection != null) {
                            ui.Settings.Neural.NeuralProSection.Visibility = (savedNeuralProExpanded || savedPro) ? ViewStates.Visible : ViewStates.Gone;
                        }
                        if (ui.Settings.Neural.NeuralProChevron != null) {
                            ui.Settings.Neural.NeuralProChevron.IconType = (savedNeuralProExpanded || savedPro) ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
                        }
                        ui.Settings.SearchPro.ApplySettingsProMode(savedPro, persistPreference: false, refreshHub: false);
                        ui.Settings.SearchPro.SuppressSettingsSearchTextChanged = true;
                        try {
                            ui.Settings.SearchPro.SettingsSearchQuery = savedSearch;
                            if (ui.Settings.SearchPro.SettingsSearchInput != null && !string.Equals(ui.Settings.SearchPro.SettingsSearchInput.Text ?? "", savedSearch, StringComparison.Ordinal)) {
                                ui.Settings.SearchPro.SettingsSearchInput.Text = savedSearch;
                            }
                            if (ui.Settings.SearchPro.SettingsSearchClearBtn != null) {
                                ui.Settings.SearchPro.SettingsSearchClearBtn.Visibility = string.IsNullOrEmpty(savedSearch) ? ViewStates.Gone : ViewStates.Visible;
                            }
                        } finally {
                            ui.Settings.SearchPro.SuppressSettingsSearchTextChanged = false;
                        }
                        ui.Settings.HubNav.ActiveSettingsCategory = savedCat;
                        ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
                        ui.Settings.HubNav.RefreshSettingsHubVisibility();
                        ui.Sound.Hub.RefreshSoundHubCardsUi();
                        ui.Sound.XRay.Refresh3DStageProVisibility();
                        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
                        ui.Shell.Navigation.SwitchTab(savedTab);
                        if (savedNowPlaying) {
                            ui.Music.NowPlayingSheet.OpenNowPlayingSheet(savedNowPlayingSub);
                        } else {
                            ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
                        }
                        ui.Settings.Diagnostics.RefreshLogSummaryLabel();
                        return true;
                    }, 4000).ConfigureAwait(false);
                }
            } catch {
                ui.RunOnUiThreadSafe(() => {
                    if (ui.IsUiAlive) {
                        OneUiModalDialog.DismissAllActiveDialogs();
                    }
                });
            }
        }

        return (results, perfSamples);
    }
}
