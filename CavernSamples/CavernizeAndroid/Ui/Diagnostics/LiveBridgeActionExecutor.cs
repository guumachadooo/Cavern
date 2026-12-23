using System.Diagnostics;
using System.Text.Json;

using Android.App;
using Android.OS;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Services;
using CavernizeAndroid.Views;

using File = System.IO.File;
using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Diagnostics;

/// <summary>
/// Universal UI interaction, tab switching, playback control, file opening, view search,
/// and action dispatch controller for Live Bridge commands.
/// </summary>
public sealed class LiveBridgeActionExecutor {
    readonly MainUiContext ui;

    public LiveBridgeActionExecutor(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    LiveBridgeUiInspector Inspector => ui.Controllers.GetOrCreate(() => new LiveBridgeUiInspector(ui));
    LiveBridgeUiProbes Probes => ui.Controllers.GetOrCreate(() => new LiveBridgeUiProbes(ui));

    public Task<(bool ok, string message)> SwitchTabAsync(int tabIndex, string tabName) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            MainActivity host = ui.Host;
            int target = tabIndex;
            if (target < 0 && !string.IsNullOrWhiteSpace(tabName)) {
                target = tabName.Trim().ToLowerInvariant() switch {
                    "library" or "player" or "music" or "play" => 0,
                    "sound" or "settings" or "config" or "room" or "3d" => 1,
                    "export" or "studio" or "estudio" or "convert" or "stems" or "tracks" => 2,
                    _ => -1
                };
            }
            int maxTab = LiveDiagnosticBridgeService.MaxTabIndex;
            if (target < 0 || target > maxTab) {
                return (false, $"Invalid tab index/name (valid: 0..{maxTab} or {string.Join("/", LiveDiagnosticBridgeService.CanonicalTabNames)}).");
            }
            ui.Shell.Navigation.SwitchTab(target);
            Inspector?.SettleActiveUiAnimationsForAudit(target);
            Inspector?.EnsureTabLaidOut(target);
            return (true, $"Switched to tab {target}.");
        });

    public Task<(bool ok, string message)> PlaybackControlAsync(string action, double? value) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            MainActivity host = ui.Host;
            string act = (action ?? "").Trim().ToLowerInvariant();
            switch (act) {
                case "play":
                    if (!(ui.ShellState.playerEngine?.IsPlaying ?? false)) {
                        ui.Sound.Transport.TogglePlayPause();
                    }
                    return (true, $"Playback play requested (isPlaying={ui.ShellState.playerEngine?.IsPlaying ?? false}).");
                case "pause":
                    if (ui.ShellState.playerEngine?.IsPlaying ?? false) {
                        ui.Sound.Transport.TogglePlayPause();
                    }
                    return (true, $"Playback pause requested (isPlaying={ui.ShellState.playerEngine?.IsPlaying ?? false}).");
                case "toggle":
                    ui.Sound.Transport.TogglePlayPause();
                    return (true, $"Playback toggled (isPlaying={ui.ShellState.playerEngine?.IsPlaying ?? false}).");
                case "stop":
                    ui.Sound.Transport.StopPlayback();
                    return (true, "Playback stopped.");
                case "next":
                    ui.Music.Queue.PlayLibraryQueueStep(+1);
                    return (true, "Skipped to next track in queue.");
                case "prev":
                case "previous":
                    ui.Music.Queue.PlayLibraryQueueStep(-1);
                    return (true, "Skipped to previous track in queue.");
                case "seek":
                    if (!value.HasValue) {
                        return (false, "seek requires {value: seconds}.");
                    }
                    ui.Sound.Transport.SeekAbsoluteSeconds(value.Value);
                    return (true, $"Seeked to {value.Value:0.0}s.");
                case "seek_rel":
                    ui.Sound.Transport.SeekRelative(value ?? 10.0);
                    return (true, $"Seeked relative {(value ?? 10.0):+0.0;-0.0}s.");
                case "loop":
                    ui.Sound.Transport.ToggleLoopMode();
                    return (true, $"Loop mode now: {ui.ShellState.playerEngine?.Loop ?? false}.");
                default:
                    return (false, $"Unknown playback action '{act}'.");
            }
        });

    public async Task<(bool ok, string message)> OpenFileAsync(string path, bool autoPlay, int? switchToTab) {
        MainActivity host = ui.Host;
        bool exists = !string.IsNullOrWhiteSpace(path) &&
            await Task.Run(() => File.Exists(path)).ConfigureAwait(false);
        if (!exists) {
            return (false, $"File not found: '{path}'");
        }
        Task<(bool ok, string message)> openTask = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(
            ui,
            () => ui.Media.Loader.OpenLocalPathWithFallbackTaskAsync(path, switchToTab: switchToTab, autoPlay: autoPlay, bypassBusyGuard: true),
            timeoutMs: 6000).ConfigureAwait(false);
        (bool ok, string msg) = await LiveBridgeHostController.WaitWithTimeoutAsync(openTask, timeoutMs: 25_000).ConfigureAwait(false);
        if (!ok) {
            return (false, msg);
        }
        // Barrier: wait until off-UI track bind & metadata settlement finish (isOperationRunning==false && loadedFile synced)
        Stopwatch settleSw = Stopwatch.StartNew();
        while (settleSw.ElapsedMilliseconds < 8000 && !ui.ShellState.uiDestroyed) {
            (bool settled, string loadedPath) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(
                ui,
                () => (!ui.ShellState.isOperationRunning && !ui.ShellState.isPreparingTrueHD && host.LoadedFile != null, host.LoadedFile?.Path ?? ""),
                timeoutMs: 3000).ConfigureAwait(false);
            if (settled && !string.IsNullOrEmpty(loadedPath)) {
                return (true, $"{msg} [barrier=settled, loaded='{Path.GetFileName(loadedPath)}']");
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return (true, $"{msg} [barrier=timeout_soft]");
    }

    public Task<(bool ok, string message)> ExecuteUiActionAsync(string action, string message) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            MainActivity host = ui.Host;
            switch ((action ?? "").Trim().ToLowerInvariant()) {
                case "refresh_ui":
                    ui.Shell.Helpers.RefreshAllUiState();
                    ui.Settings.Diagnostics.RefreshLogSummaryLabel();
                    return (true, "Refreshed all UI state.");
                case "rescan_library":
                    ui.Music.Library.RefreshLibraryScanAsync(force: true);
                    return (true, "Triggered forced local media library rescan.");
                case "check_updates":
                    _ = ui.Shell.Helpers.CheckForUpdatesAsync(silent: false);
                    return (true, "Triggered GitHub Releases update check.");
                case "reset_head_pose":
                    ui.ShellState.headTrackingManager?.Recenter();
                    return (true, "Recentered head-tracking forward reference.");
                case "dismiss_dialogs":
                    int dismissed = OneUiModalDialog.DismissAllActiveDialogs();
                    return (true, $"Dismissed {dismissed} active modal dialog(s).");
                case "toast":
                    Toast.MakeText(host, string.IsNullOrWhiteSpace(message) ? "Cavernize Live Bridge" : message, ToastLength.Short).Show();
                    return (true, "Displayed toast on screen.");
                default:
                    return (false, $"Unknown ui_action '{action}'.");
            }
        });

    public Task<(bool ok, string message)> ClickUiElementAsync(string textQuery, int index) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            if (string.IsNullOrWhiteSpace(textQuery)) {
                return (false, "ui_click requires {text: string}.");
            }
            List<View> matches = FindViews(textQuery, typeFilter: "", clickableOnly: true, includeDialogs: true);
            if (matches.Count == 0) {
                return (false, $"No visible clickable View found matching '{textQuery}'.");
            }
            int pick = Math.Clamp(index, 0, matches.Count - 1);
            bool clicked = matches[pick].PerformClick();
            return (clicked, clicked ? $"Clicked match #{pick} of {matches.Count} for '{textQuery}'." : $"PerformClick returned false for '{textQuery}'.");
        });

    public async Task<(bool ok, string json)> UiInteractAsync(JsonElement argsEl) {
        string topAction = ReadJsonStr(argsEl, "action", "find").Trim().ToLowerInvariant();
        if (topAction == "rage_click") {
            return Probes is { } probes
                ? await probes.ExecuteRageClickAsync(argsEl).ConfigureAwait(false)
                : (false, "MainActivity is destroyed or finishing.");
        }
        if (topAction == "drag_sweep") {
            return Probes is { } probes
                ? await probes.ExecuteDragSweepAsync(argsEl).ConfigureAwait(false)
                : (false, "MainActivity is destroyed or finishing.");
        }
        return await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            MainActivity host = ui.Host;
            string action = topAction;
            string query = ReadJsonStr(argsEl, "query", ReadJsonStr(argsEl, "text", ""));
            string typeFilter = ReadJsonStr(argsEl, "type", "");
            int index = ReadJsonInt(argsEl, "index", 0, 0, 200);
            bool includeDialogs = ReadJsonBool(argsEl, "includeDialogs", true);

            switch (action) {
                case "reflow_probe":
                    return Probes is { } probes
                        ? probes.ExecuteReflowProbeOnUiThread(argsEl)
                        : (false, "MainActivity is destroyed or finishing.");
                case "dismiss_dialogs": {
                    int count = OneUiModalDialog.DismissAllActiveDialogs();
                    return (true, JsonSerializer.Serialize(new { action, dismissed = count }));
                }
                case "dump_dialogs": {
                    IReadOnlyList<Dialog> dlgs = OneUiModalDialog.GetActiveDialogs();
                    return (true, JsonSerializer.Serialize(new {
                        activeDialogs = dlgs.Count,
                        showing = dlgs.Select((d, i) => new { index = i, isShowing = d.IsShowing, hasWindow = d.Window != null }).ToList()
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case "back": {
                    IReadOnlyList<Dialog> dlgs = OneUiModalDialog.GetActiveDialogs();
                    if (dlgs.Count > 0) {
                        dlgs[^1].Dismiss();
                        return (true, JsonSerializer.Serialize(new { action, result = "dismissed top dialog" }));
                    }
                    if (ui.ShellState.activeTab == 1 && ui.Settings.HubNav.ActiveSettingsCategory >= 0) {
                        ui.Settings.HubNav.OpenSettingsCategory(-1);
                        return (true, JsonSerializer.Serialize(new { action, result = "returned to Settings Hub" }));
                    }
                    if (ui.Shell.InsetsBack.HandleInternalBackStep()) {
                        return (true, JsonSerializer.Serialize(new { action, result = "handled internal back step" }));
                    }
                    host.MoveTaskToBack(true);
                    return (true, JsonSerializer.Serialize(new { action, result = "moved task to back" }));
                }
                case "find": {
                    List<View> found = FindViews(query, typeFilter, clickableOnly: false, includeDialogs);
                    var summary = found.Take(80).Select((v, i) => {
                        int[] loc = new int[2];
                        v.GetLocationOnScreen(loc);
                        return new {
                            index = i,
                            type = v.GetType().Name,
                            text = v is TextView tv ? (tv.Text ?? "") : "",
                            desc = v.ContentDescription ?? "",
                            clickable = v.Clickable && v.Enabled,
                            @checked = v is CompoundButton cb ? (bool?)cb.Checked : null,
                            progress = v is SeekBar sb ? (int?)sb.Progress : (v is OneUiWaveMediaSeekBar osb ? (int?)osb.Progress : null),
                            selectedIdx = v is OneUiInlineSelector sel ? (int?)sel.SelectedIndex : null,
                            x = loc[0],
                            y = loc[1],
                            w = v.Width,
                            h = v.Height
                        };
                    }).ToList();
                    return (true, JsonSerializer.Serialize(new { total = found.Count, returned = summary.Count, views = summary }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case "click":
                case "long_click": {
                    List<View> matches = FindViews(query, typeFilter, clickableOnly: true, includeDialogs);
                    if (matches.Count == 0) {
                        matches = FindViews(query, typeFilter, clickableOnly: false, includeDialogs);
                    }
                    if (matches.Count == 0) {
                        return (false, $"No visible View found matching query='{query}' type='{typeFilter}'.");
                    }
                    View target = matches[Math.Clamp(index, 0, matches.Count - 1)];
                    bool ok = action == "long_click" ? target.PerformLongClick() : target.PerformClick();
                    return (ok, JsonSerializer.Serialize(new { action, ok, matched = matches.Count, type = target.GetType().Name }));
                }
                case "set_text": {
                    string value = ReadJsonStr(argsEl, "value", "");
                    List<View> matches = FindViews(query, string.IsNullOrEmpty(typeFilter) ? "EditText" : typeFilter, clickableOnly: false, includeDialogs);
                    if (matches.Count == 0 || matches[Math.Clamp(index, 0, matches.Count - 1)] is not EditText et) {
                        return (false, $"No visible EditText found matching '{query}'.");
                    }
                    et.Text = value;
                    return (true, JsonSerializer.Serialize(new { action, ok = true, length = value.Length }));
                }
                case "set_checked": {
                    bool val = ReadJsonBool(argsEl, "value", true);
                    List<View> matches = FindViews(query, typeFilter, clickableOnly: false, includeDialogs)
                        .Where(v => v is CompoundButton)
                        .ToList();
                    if (matches.Count == 0) {
                        return (false, $"No visible Switch/CheckBox found matching '{query}'.");
                    }
                    CompoundButton cb = (CompoundButton)matches[Math.Clamp(index, 0, matches.Count - 1)];
                    cb.Checked = val;
                    return (true, JsonSerializer.Serialize(new { action, ok = true, @checked = cb.Checked }));
                }
                case "set_progress": {
                    int val = ReadJsonInt(argsEl, "value", 0, 0, 100000);
                    List<View> matches = FindViews(query, typeFilter, clickableOnly: false, includeDialogs)
                        .Where(v => v is SeekBar or OneUiWaveMediaSeekBar)
                        .ToList();
                    if (matches.Count == 0) {
                        return (false, $"No visible SeekBar/OneUiWaveMediaSeekBar found matching '{query}'.");
                    }
                    View target = matches[Math.Clamp(index, 0, matches.Count - 1)];
                    if (target is OneUiWaveMediaSeekBar osb) {
                        osb.Progress = val;
                    } else if (target is SeekBar sb) {
                        sb.Progress = val;
                    }
                    return (true, JsonSerializer.Serialize(new { action, ok = true, value = val, type = target.GetType().Name }));
                }
                case "select_item": {
                    int itemIndex = ReadJsonInt(argsEl, "value", 0, 0, 500);
                    List<View> matches = FindViews(query, typeFilter, clickableOnly: false, includeDialogs)
                        .Where(v => v is OneUiInlineSelector)
                        .ToList();
                    if (matches.Count == 0) {
                        return (false, $"No visible OneUiInlineSelector found matching '{query}'.");
                    }
                    OneUiInlineSelector sel = (OneUiInlineSelector)matches[Math.Clamp(index, 0, matches.Count - 1)];
                    sel.SetSelection(itemIndex, notify: true);
                    return (true, JsonSerializer.Serialize(new { action, ok = true, selectedIndex = sel.SelectedIndex, itemCount = sel.ItemCount }));
                }
                case "scroll_by": {
                    int dy = ReadJsonInt(argsEl, "dy", 400, -10000, 10000);
                    List<View> scrollers = FindViews(query, typeFilter, clickableOnly: false, includeDialogs)
                        .Where(v => v is ScrollView or HorizontalScrollView)
                        .ToList();
                    if (scrollers.Count == 0) {
                        return (false, "No visible ScrollView found.");
                    }
                    View sv = scrollers[Math.Clamp(index, 0, scrollers.Count - 1)];
                    sv.ScrollBy(0, dy);
                    return (true, JsonSerializer.Serialize(new { action, ok = true, scrollY = sv.ScrollY }));
                }
                case "tap_xy": {
                    float x = (float)ReadJsonDouble(argsEl, "x", 0);
                    float y = (float)ReadJsonDouble(argsEl, "y", 0);
                    if (!float.IsFinite(x) || !float.IsFinite(y)) {
                        return (false, "invalid coordinates");
                    }
                    View target = Inspector?.GetInspectableUiRoots(includeDialogs).FirstOrDefault();
                    if (target == null) {
                        return (false, "No window available for tap_xy.");
                    }
                    long now = SystemClock.UptimeMillis();
                    using MotionEvent down = MotionEvent.Obtain(now, now, MotionEventActions.Down, x, y, 0);
                    using MotionEvent up = MotionEvent.Obtain(now, now + 45, MotionEventActions.Up, x, y, 0);
                    bool d1 = target.DispatchTouchEvent(down);
                    bool d2 = target.DispatchTouchEvent(up);
                    return (d1 || d2, JsonSerializer.Serialize(new { action, x, y, dispatched = d1 || d2 }, LiveBridgeHostController.BridgeJsonOpts));
                }
                case "swipe_xy": {
                    float x1 = (float)ReadJsonDouble(argsEl, "x1", 0);
                    float y1 = (float)ReadJsonDouble(argsEl, "y1", 0);
                    float x2 = (float)ReadJsonDouble(argsEl, "x2", x1);
                    float y2 = (float)ReadJsonDouble(argsEl, "y2", y1);
                    if (!float.IsFinite(x1) || !float.IsFinite(y1) || !float.IsFinite(x2) || !float.IsFinite(y2)) {
                        return (false, "invalid coordinates");
                    }
                    View target = Inspector?.GetInspectableUiRoots(includeDialogs).FirstOrDefault();
                    if (target == null) {
                        return (false, "No window available for swipe_xy.");
                    }
                    long now = SystemClock.UptimeMillis();
                    using MotionEvent down = MotionEvent.Obtain(now, now, MotionEventActions.Down, x1, y1, 0);
                    target.DispatchTouchEvent(down);
                    for (int s = 1; s <= 6; s++) {
                        float t = s / 6f;
                        using MotionEvent mv = MotionEvent.Obtain(now, now + s * 20, MotionEventActions.Move, x1 + (x2 - x1) * t, y1 + (y2 - y1) * t, 0);
                        target.DispatchTouchEvent(mv);
                    }
                    using MotionEvent up = MotionEvent.Obtain(now, now + 150, MotionEventActions.Up, x2, y2, 0);
                    bool end = target.DispatchTouchEvent(up);
                    return (true, JsonSerializer.Serialize(new { action, x1, y1, x2, y2, end }, LiveBridgeHostController.BridgeJsonOpts));
                }
                default:
                    return (false, $"Unknown ui_interact action '{action}'. Valid: find, click, long_click, rage_click, drag_sweep, reflow_probe, set_text, set_checked, set_progress, select_item, scroll_by, tap_xy, swipe_xy, back, dismiss_dialogs, dump_dialogs.");
            }
        }).ConfigureAwait(false);
    }

    internal List<View> FindViews(string textQuery, string typeFilter, bool clickableOnly, bool includeDialogs) {
        List<View> matches = [];
        void Collect(View v) {
            if (v == null || v.Visibility != ViewStates.Visible) {
                return;
            }
            string txt = v is TextView tv ? (tv.Text ?? "") : "";
            string cd = v.ContentDescription ?? "";
            string typeName = v.GetType().Name;
            bool textOk = string.IsNullOrWhiteSpace(textQuery) ||
                          txt.Contains(textQuery, StringComparison.OrdinalIgnoreCase) ||
                          cd.Contains(textQuery, StringComparison.OrdinalIgnoreCase);
            bool typeOk = string.IsNullOrWhiteSpace(typeFilter) ||
                          typeName.Contains(typeFilter, StringComparison.OrdinalIgnoreCase);
            bool clickOk = !clickableOnly || (v.Clickable && v.Enabled);
            if (textOk && typeOk && clickOk) {
                matches.Add(v);
            }
            if (v is ViewGroup vg) {
                for (int i = 0; i < vg.ChildCount; i++) {
                    Collect(vg.GetChildAt(i));
                }
            }
        }
        if (Inspector is { } inspector) {
            foreach (View r in inspector.GetInspectableUiRoots(includeDialogs)) {
                Collect(r);
            }
        }
        return matches;
    }

    internal static string ReadJsonStr(JsonElement el, string key, string fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? (p.GetString() ?? fallback)
            : fallback;

    internal static int ReadJsonInt(JsonElement el, string key, int fallback, int min, int max) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out JsonElement p) && p.TryGetInt32(out int v)
            ? Math.Clamp(v, min, max)
            : Math.Clamp(fallback, min, max);

    internal static bool ReadJsonBool(JsonElement el, string key, bool fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out JsonElement p) &&
        (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)
            ? p.GetBoolean()
            : fallback;

    internal static double ReadJsonDouble(JsonElement el, string key, double fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out JsonElement p) && p.TryGetDouble(out double v)
            ? v
            : fallback;
}
