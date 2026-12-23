using System.Diagnostics;
using System.Text.Json;

using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Diagnostics;

/// <summary>
/// Interactive UI stress and responsive reflow probes (<c>rage_click</c>, <c>drag_sweep</c>,
/// and reversible <c>reflow_probe</c> for 1.3x font scale + landscape geometry).
/// </summary>
public sealed class LiveBridgeUiProbes {
    readonly MainUiContext ui;

    public LiveBridgeUiProbes(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    LiveBridgeUiInspector Inspector => ui.Controllers.GetOrCreate(() => new LiveBridgeUiInspector(ui));
    LiveBridgeActionExecutor Actions => ui.Controllers.GetOrCreate(() => new LiveBridgeActionExecutor(ui));

    public async Task<(bool ok, string json)> ExecuteRageClickAsync(JsonElement argsEl) {
        MainActivity host = ui.Host;
        string query = LiveBridgeActionExecutor.ReadJsonStr(argsEl, "query", LiveBridgeActionExecutor.ReadJsonStr(argsEl, "text", ""));
        string typeFilter = LiveBridgeActionExecutor.ReadJsonStr(argsEl, "type", "");
        int index = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "index", 0, 0, 200);
        int count = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "count", 8, 2, 16);
        int intervalMs = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "intervalMs", 25, 8, 150);
        bool includeDialogs = LiveBridgeActionExecutor.ReadJsonBool(argsEl, "includeDialogs", true);

        int succeeded = 0;
        int failed = 0;
        double maxBlockMs = 0.0;
        List<string> exceptions = [];
        string targetType = "";
        Stopwatch totalSw = Stopwatch.StartNew();

        for (int i = 0; i < count; i++) {
            (bool clicked, double blockMs, string tType, string err) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                Stopwatch sw = Stopwatch.StartNew();
                try {
                    LiveBridgeActionExecutor actions = Actions;
                    if (actions == null) {
                        sw.Stop();
                        return (false, sw.Elapsed.TotalMilliseconds, "", "MainActivity is destroyed or finishing.");
                    }
                    List<View> matches = actions.FindViews(query, typeFilter, clickableOnly: true, includeDialogs);
                    if (matches.Count == 0) {
                        matches = actions.FindViews(query, typeFilter, clickableOnly: false, includeDialogs);
                    }
                    if (matches.Count == 0) {
                        sw.Stop();
                        return (false, sw.Elapsed.TotalMilliseconds, "", $"No visible View found matching query='{query}' type='{typeFilter}'.");
                    }
                    View target = matches[Math.Clamp(index, 0, matches.Count - 1)];
                    bool ok = target.PerformClick();
                    sw.Stop();
                    return (ok, sw.Elapsed.TotalMilliseconds, target.GetType().Name, "");
                } catch (Exception ex) {
                    sw.Stop();
                    return (false, sw.Elapsed.TotalMilliseconds, "", $"{ex.GetType().Name}: {ex.Message}");
                }
            }, 6000).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(tType)) {
                targetType = tType;
            }
            if (blockMs > maxBlockMs) {
                maxBlockMs = blockMs;
            }
            if (!string.IsNullOrEmpty(err)) {
                failed++;
                if (exceptions.Count < 5) {
                    exceptions.Add(err);
                }
            } else if (clicked) {
                succeeded++;
            } else {
                failed++;
            }
            if (i + 1 < count) {
                await Task.Delay(intervalMs).ConfigureAwait(false);
            }
        }
        totalSw.Stop();

        (int activeDlgs, bool opRunning) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(
            ui,
            () => (OneUiModalDialog.GetActiveDialogs().Count, ui.ShellState.isOperationRunning),
            4000).ConfigureAwait(false);

        bool overallOk = succeeded > 0 && exceptions.Count == 0;
        return (overallOk, JsonSerializer.Serialize(new {
            action = "rage_click",
            ok = overallOk,
            query,
            type = targetType,
            requested = count,
            intervalMs,
            succeeded,
            failed,
            maxBlockMs = Math.Round(maxBlockMs, 2),
            totalMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 1),
            activeDialogsAfter = activeDlgs,
            isOperationRunningAfter = opRunning,
            exceptions
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public async Task<(bool ok, string json)> ExecuteDragSweepAsync(JsonElement argsEl) {
        string query = LiveBridgeActionExecutor.ReadJsonStr(argsEl, "query", LiveBridgeActionExecutor.ReadJsonStr(argsEl, "text", ""));
        string typeFilter = LiveBridgeActionExecutor.ReadJsonStr(argsEl, "type", "");
        int index = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "index", 0, 0, 200);
        int steps = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "steps", 24, 6, 60);
        int stepMs = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "stepMs", 14, 8, 40);
        float fromRatio = Math.Clamp((float)LiveBridgeActionExecutor.ReadJsonDouble(argsEl, "fromRatio", 0.12), 0.02f, 0.98f);
        float toRatio = Math.Clamp((float)LiveBridgeActionExecutor.ReadJsonDouble(argsEl, "toRatio", 0.88), 0.02f, 0.98f);
        bool restoreProgress = LiveBridgeActionExecutor.ReadJsonBool(argsEl, "restoreProgress", true);
        bool includeDialogs = LiveBridgeActionExecutor.ReadJsonBool(argsEl, "includeDialogs", true);

        (bool found, View target, string targetType, int startProg, int width, int height) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            LiveBridgeActionExecutor actions = Actions;
            if (actions == null) {
                return (false, (View)null, "", 0, 0, 0);
            }
            List<View> matches = actions.FindViews(query, typeFilter, clickableOnly: false, includeDialogs)
                .Where(v => v is SeekBar or OneUiWaveMediaSeekBar)
                .ToList();
            if (matches.Count == 0) {
                return (false, (View)null, "", 0, 0, 0);
            }
            View v = matches[Math.Clamp(index, 0, matches.Count - 1)];
            int prog = v is OneUiWaveMediaSeekBar osb ? osb.Progress : (v is SeekBar sb ? sb.Progress : 0);
            return (true, v, v.GetType().Name, prog, v.Width, v.Height);
        }, 5000).ConfigureAwait(false);

        if (!found || target == null || width <= 4 || height <= 2) {
            return (false, JsonSerializer.Serialize(new {
                action = "drag_sweep",
                ok = false,
                error = $"No visible SeekBar/OneUiWaveMediaSeekBar found matching query='{query}' type='{typeFilter}'."
            }));
        }

        long downTime = SystemClock.UptimeMillis();
        float yMid = height * 0.5f;
        float xStart = width * fromRatio;
        float xEnd = width * toRatio;
        double maxStepBlockMs = 0.0;
        int dispatched = 0;
        string sweepErr = "";
        int endProg = startProg;

        try {
            double downBlock = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                Stopwatch sw = Stopwatch.StartNew();
                using MotionEvent down = MotionEvent.Obtain(downTime, SystemClock.UptimeMillis(), MotionEventActions.Down, xStart, yMid, 0);
                target.DispatchTouchEvent(down);
                sw.Stop();
                return sw.Elapsed.TotalMilliseconds;
            }, 4000).ConfigureAwait(false);
            maxStepBlockMs = Math.Max(maxStepBlockMs, downBlock);
            dispatched++;

            for (int s = 1; s <= steps; s++) {
                await Task.Delay(stepMs).ConfigureAwait(false);
                float t = s / (float)steps;
                // Sweep forward then halfway back so both increase & decrease paths get stressed
                float x = t <= 0.65f
                    ? xStart + (xEnd - xStart) * (t / 0.65f)
                    : xEnd - (xEnd - xStart) * ((t - 0.65f) / 0.35f) * 0.5f;
                double blk = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                    Stopwatch sw = Stopwatch.StartNew();
                    using MotionEvent mv = MotionEvent.Obtain(downTime, SystemClock.UptimeMillis(), MotionEventActions.Move, x, yMid, 0);
                    target.DispatchTouchEvent(mv);
                    sw.Stop();
                    return sw.Elapsed.TotalMilliseconds;
                }, 4000).ConfigureAwait(false);
                if (blk > maxStepBlockMs) {
                    maxStepBlockMs = blk;
                }
                dispatched++;
            }

            (double upBlock, int curProg) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                Stopwatch sw = Stopwatch.StartNew();
                float xFinal = xStart + (xEnd - xStart) * 0.5f;
                using MotionEvent up = MotionEvent.Obtain(downTime, SystemClock.UptimeMillis(), MotionEventActions.Up, xFinal, yMid, 0);
                target.DispatchTouchEvent(up);
                sw.Stop();
                int p = target is OneUiWaveMediaSeekBar osb ? osb.Progress : (target is SeekBar sb ? sb.Progress : 0);
                return (sw.Elapsed.TotalMilliseconds, p);
            }, 4000).ConfigureAwait(false);
            maxStepBlockMs = Math.Max(maxStepBlockMs, upBlock);
            endProg = curProg;
            dispatched++;
        } catch (Exception ex) {
            sweepErr = $"{ex.GetType().Name}: {ex.Message}";
        } finally {
            if (restoreProgress) {
                try {
                    await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
                        if (target is OneUiWaveMediaSeekBar osb) {
                            osb.Progress = startProg;
                        } else if (target is SeekBar sb) {
                            sb.Progress = startProg;
                        }
                        return true;
                    }, 3000).ConfigureAwait(false);
                } catch {
                    // Best effort restore
                }
            }
        }

        bool ok = string.IsNullOrEmpty(sweepErr) && dispatched >= steps;
        return (ok, JsonSerializer.Serialize(new {
            action = "drag_sweep",
            ok,
            type = targetType,
            stepsRequested = steps,
            stepsDispatched = dispatched,
            stepMs,
            startProgress = startProg,
            endProgress = endProg,
            restoredProgress = restoreProgress,
            maxStepUiBlockMs = Math.Round(maxStepBlockMs, 2),
            error = sweepErr
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public (bool ok, string json) ExecuteReflowProbeOnUiThread(JsonElement argsEl) {
        MainActivity host = ui.Host;
        string mode = LiveBridgeActionExecutor.ReadJsonStr(argsEl, "mode", "both").Trim().ToLowerInvariant();
        float fontScale = Math.Clamp((float)LiveBridgeActionExecutor.ReadJsonDouble(argsEl, "fontScale", 1.3), 1.05f, 2.0f);
        int maxDepth = LiveBridgeActionExecutor.ReadJsonInt(argsEl, "maxDepth", 12, 4, 16);

        LiveBridgeUiInspector inspector = Inspector;
        if (inspector == null) {
            return (false, "MainActivity is destroyed or finishing.");
        }
        inspector.EnsureTabLaidOut(ui.ShellState.activeTab);
        View targetRoot = (ui.ShellState.tabContainers != null && ui.ShellState.activeTab >= 0 && ui.ShellState.activeTab < ui.ShellState.tabContainers.Length && ui.ShellState.tabContainers[ui.ShellState.activeTab] != null)
            ? ui.ShellState.tabContainers[ui.ShellState.activeTab]
            : (ui.ShellState.rootFrameHost ?? host.Window?.DecorView);
        if (targetRoot == null || targetRoot.Width <= 0 || targetRoot.Height <= 0) {
            return (false, "Active tab root is not laid out for reflow_probe.");
        }

        int origW = targetRoot.Width;
        int origH = targetRoot.Height;
        int origLeft = targetRoot.Left;
        int origTop = targetRoot.Top;
        int origRight = targetRoot.Right;
        int origBottom = targetRoot.Bottom;
        int[] rootLoc = new int[2];
        targetRoot.GetLocationOnScreen(rootLoc);
        float baseFontScale = Math.Max(0.5f, host.Resources?.Configuration?.FontScale ?? 1f);

        object fontTree = null;
        object landTree = null;
        int scaledViews = 0;

        // 1. Reversible 1.3x font-scale reflow audit
        if (mode is "font_130" or "font" or "both") {
            List<(TextView tv, float origPx)> savedSizes = [];
            void CollectTextViews(View v) {
                if (v == null || v.Visibility != ViewStates.Visible) {
                    return;
                }
                if (v is TextView tv && !string.IsNullOrEmpty(tv.Text)) {
                    savedSizes.Add((tv, tv.TextSize));
                }
                if (v is ViewGroup vg) {
                    for (int i = 0; i < vg.ChildCount; i++) {
                        CollectTextViews(vg.GetChildAt(i));
                    }
                }
            }
            CollectTextViews(targetRoot);
            scaledViews = savedSizes.Count;
            try {
                foreach ((TextView tv, float origPx) in savedSizes) {
                    tv.SetTextSize(Android.Util.ComplexUnitType.Px, origPx * fontScale);
                }
                int wSpec = View.MeasureSpec.MakeMeasureSpec(origW, MeasureSpecMode.Exactly);
                int hSpec = View.MeasureSpec.MakeMeasureSpec(origH, MeasureSpecMode.Exactly);
                targetRoot.Measure(wSpec, hSpec);
                targetRoot.Layout(origLeft, origTop, origRight, origBottom);
                fontTree = inspector.BuildUiTreeSnapshotObject(
                    maxDepth,
                    includeGeometry: true,
                    rootOverride: targetRoot,
                    overrideDispX: rootLoc[0],
                    overrideDispY: rootLoc[1],
                    overrideDispW: origW,
                    overrideDispH: origH,
                    overrideFontScale: baseFontScale * fontScale,
                    includeDialogs: false);
            } finally {
                foreach ((TextView tv, float origPx) in savedSizes) {
                    tv.SetTextSize(Android.Util.ComplexUnitType.Px, origPx);
                }
                int wSpec = View.MeasureSpec.MakeMeasureSpec(origW, MeasureSpecMode.Exactly);
                int hSpec = View.MeasureSpec.MakeMeasureSpec(origH, MeasureSpecMode.Exactly);
                targetRoot.Measure(wSpec, hSpec);
                targetRoot.Layout(origLeft, origTop, origRight, origBottom);
            }
        }

        // 2. Reversible landscape orientation reflow audit (swapped viewport aspect ratio)
        int landW = Math.Max(origW, origH);
        int landH = Math.Min(origW, origH);
        if (mode is "landscape" or "orientation" or "both") {
            try {
                int wSpec = View.MeasureSpec.MakeMeasureSpec(landW, MeasureSpecMode.Exactly);
                int hSpec = View.MeasureSpec.MakeMeasureSpec(landH, MeasureSpecMode.Exactly);
                targetRoot.Measure(wSpec, hSpec);
                targetRoot.Layout(origLeft, origTop, origLeft + landW, origTop + landH);
                int[] landLoc = new int[2];
                targetRoot.GetLocationOnScreen(landLoc);
                landTree = inspector.BuildUiTreeSnapshotObject(
                    maxDepth,
                    includeGeometry: true,
                    rootOverride: targetRoot,
                    overrideDispX: landLoc[0],
                    overrideDispY: landLoc[1],
                    overrideDispW: landW,
                    overrideDispH: landH,
                    overrideFontScale: baseFontScale,
                    includeDialogs: false);
            } finally {
                int wSpec = View.MeasureSpec.MakeMeasureSpec(origW, MeasureSpecMode.Exactly);
                int hSpec = View.MeasureSpec.MakeMeasureSpec(origH, MeasureSpecMode.Exactly);
                targetRoot.Measure(wSpec, hSpec);
                targetRoot.Layout(origLeft, origTop, origRight, origBottom);
            }
        }

        return (true, JsonSerializer.Serialize(new {
            action = "reflow_probe",
            ok = true,
            mode,
            activeTab = ui.ShellState.activeTab,
            fontScale,
            scaledTextViews = scaledViews,
            portraitBounds = new { w = origW, h = origH },
            landscapeBounds = new { w = landW, h = landH },
            restored = true,
            font_130 = fontTree,
            landscape = landTree
        }, new JsonSerializerOptions {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        }));
    }
}
