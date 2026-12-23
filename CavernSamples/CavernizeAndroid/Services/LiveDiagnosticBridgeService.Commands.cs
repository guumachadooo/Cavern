using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Security.Keystore;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Theme;

using Java.Security;

using Javax.Crypto;
using Javax.Crypto.Spec;

using File = System.IO.File;
using Directory = System.IO.Directory;
using Path = System.IO.Path;

namespace CavernizeAndroid.Services;

public static partial class LiveDiagnosticBridgeService {
    static readonly JsonSerializerOptions BridgeJsonOpts = new() { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
    static async Task<(bool ok, string output)> ExecuteSingleCommandAsync(
        Context context,
        AppSettingsStore store,
        int maxTier,
        string rawCmd,
        JsonElement argsEl,
        int legacyLines,
        bool legacyErrorsOnly,
        CancellationToken ct,
        int depth) {
        string cmd = (rawCmd ?? "").Trim().ToLowerInvariant();
        if (!CapabilitiesByName.TryGetValue(cmd, out CommandDescriptor desc)) {
            return (false, $"Unknown command '{cmd}'. Call 'capabilities' to discover all supported commands.");
        }
        if (desc.Tier > maxTier) {
            return (false, $"Command '{cmd}' requires Tier {desc.Tier} (active session is Tier {maxTier}). Reconnect or approve a Tier {desc.Tier} wake session.");
        }

        ILiveBridgeAppHost host = TryGetHost();
        try {
            switch (desc.Opcode) {
                case BridgeCommandOpcode.Ping: {
                    (string ver, long build) = AppUpdateService.GetInstalledVersion(context);
                    return (true, JsonSerializer.Serialize(new {
                        status = "online",
                        pid = Android.OS.Process.MyPid(),
                        processStartUtc = AndroidRuntimeTelemetry.ProcessStartUtc.ToString("O", CultureInfo.InvariantCulture),
                        bridgeVersion = 3,
                        schemaHash = BridgeCommandSchemaHash,
                        supportsDynamicExecution = true,
                        supportsTelemetry = true,
                        activeTier = maxTier,
                        biometricVerified = ActiveBiometricVerified,
                        uiHostAttached = host != null,
                        standbyWakeActive = LiveBridgeWakeService.IsRunning,
                        sessionId = AppLogger.SessionId,
                        appVersion = ver,
                        appBuild = build,
                        device = $"{Build.Manufacturer} {Build.Model}".Trim(),
                        android = $"{Build.VERSION.Release} (SDK {(int)Build.VERSION.SdkInt})",
                        counts = new {
                            info = AppLogger.SessionInfoCount,
                            warn = AppLogger.SessionWarnCount,
                            error = AppLogger.SessionErrorCount,
                            fatal = AppLogger.SessionFatalCount
                        },
                        utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.Capabilities:
                case BridgeCommandOpcode.Help: {
                    return (true, JsonSerializer.Serialize(new {
                        bridgeVersion = 3,
                        schemaHash = BridgeCommandSchemaHash,
                        supportsDynamicExecution = true,
                        activeTier = maxTier,
                        uiHostAttached = host != null,
                        commands = CapabilitiesCatalog.Select(c => new {
                            opcode = (ushort)c.Opcode,
                            cmd = c.Name,
                            tier = c.Tier,
                            allowedInSession = c.Tier <= maxTier,
                            summary = c.Summary,
                            args = c.ArgsSchema
                        })
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.GetDesignTokens: {
                    OneUiTheme.Initialize(context);
                    return (true, OneUiTheme.ExportDesignTokensJson("cavernize-ipc"));
                }
                case BridgeCommandOpcode.QuickCheck: {
                    SelfCheckReport rep = await SelfDiagnosticEngine.RunAsync(context, store, SelfCheckMode.Quick, ct: ct).ConfigureAwait(false);
                    store.LastSelfCheckUtc = rep.ExecutedAtUtc;
                    store.LastSelfCheckSummary = rep.CompactSummary;
                    return (true, rep.ToMarkdown());
                }
                case BridgeCommandOpcode.FullCheck: {
                    SelfCheckReport rep = await SelfDiagnosticEngine.RunAsync(context, store, SelfCheckMode.Full, ct: ct).ConfigureAwait(false);
                    store.LastSelfCheckUtc = rep.ExecutedAtUtc;
                    store.LastSelfCheckSummary = rep.CompactSummary;
                    return (true, rep.ToMarkdown());
                }
                case BridgeCommandOpcode.UltraCheck: {
                    SelfCheckReport rep = await SelfDiagnosticEngine.RunAsync(context, store, SelfCheckMode.Ultra, ct: ct).ConfigureAwait(false);
                    store.LastSelfCheckUtc = rep.ExecutedAtUtc;
                    store.LastSelfCheckSummary = rep.CompactSummary;
                    return (true, rep.ToMarkdown());
                }
                case BridgeCommandOpcode.LogcatTail: {
                    int lines = GetArgInt(argsEl, "lines", 150, 10, 800);
                    string minLevel = GetArgString(argsEl, "minLevel", "W");
                    string buffer = GetArgString(argsEl, "buffer", "main");
                    return await LiveChaosBugHunter.ReadOwnLogcatAsync(lines, minLevel, buffer, ct).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.Anomalies: {
                    int limit = GetArgInt(argsEl, "limit", 80, 1, 160);
                    bool clear = GetArgBool(argsEl, "clear", false);
                    return (true, LiveChaosBugHunter.GetAnomaliesJson(limit, clear));
                }
                case BridgeCommandOpcode.ChaosHunt: {
                    int rounds = GetArgInt(argsEl, "rounds", 6, 1, 20);
                    return await LiveChaosBugHunter.RunChaosHuntAsync(context, store, rounds, ct).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.AcousticAudit: {
                    bool quick = GetArgBool(argsEl, "quick", false);
                    string fmt = GetArgString(argsEl, "format", "json").Trim().ToLowerInvariant();
                    AcousticAuditReport rep = await Task.Run(() => AcousticAuditEngine.RunSuite(context, store, quick, ct), ct).ConfigureAwait(false);
                    return (rep.FailCount == 0, fmt == "markdown" || fmt == "md" ? rep.ToMarkdownTable() : rep.ToJson());
                }
                case BridgeCommandOpcode.AcousticProbe: {
                    AcousticCustomProbeRequest req = new() {
                        ProfileId = GetArgString(argsEl, "profileId", BinauralProfileService.DefaultProfileId),
                        MinimumPhase = GetArgBool(argsEl, "minPhase", false),
                        MagLsOrder = GetArgInt(argsEl, "magLsOrder", 0, 0, 3),
                        BiometricItdEnabled = GetArgBool(argsEl, "bioItd", false),
                        HeadWidthCm = (float)(GetArgNullableDouble(argsEl, "headWidthCm") ?? Cavern.Virtualizer.BiometricItdScaler.ReferenceHeadWidthCm),
                        ManualItdOffsetUs = (float)(GetArgNullableDouble(argsEl, "manualItdUs") ?? 0.0),
                        IsmRoomEnabled = GetArgBool(argsEl, "ismRoom", false),
                        IsmPresetIndex = GetArgInt(argsEl, "ismPreset", 0, 0, 4),
                        IsmReflectionLevel = (float)(GetArgNullableDouble(argsEl, "ismLevel") ?? 1.0),
                        NearFieldEnabled = GetArgBool(argsEl, "nearField", false),
                        NearFieldDistanceM = (float)(GetArgNullableDouble(argsEl, "nearFieldDistM") ?? 3.0),
                        ListenerYawDeg = (float)(GetArgNullableDouble(argsEl, "yawDeg") ?? 0.0),
                        ListenerPitchDeg = (float)(GetArgNullableDouble(argsEl, "pitchDeg") ?? 0.0),
                        SourceAzimuthDeg = (float)(GetArgNullableDouble(argsEl, "sourceAzDeg") ?? 0.0),
                        SourceElevationDeg = (float)(GetArgNullableDouble(argsEl, "sourceElDeg") ?? 0.0),
                        SampleRate = GetArgInt(argsEl, "sampleRate", 48000, 8000, 192000),
                        UseParametricUpmix = GetArgBool(argsEl, "upmix", false),
                        UseLgsrRestore = GetArgBool(argsEl, "lgsr", false),
                        CompareAgainstDirect = GetArgBool(argsEl, "compareDirect", true),
                        SignalType = GetArgString(argsEl, "signal", "white")
                    };
                    string json = await Task.Run(() => AcousticAuditEngine.RunCustomProbeJson(context, req), ct).ConfigureAwait(false);
                    return (true, json);
                }
                case BridgeCommandOpcode.UiAudit: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    (List<SelfCheckItem> items, List<UiPerfSample> perfSamples) = await host.RunLiveUiSelfAuditAsync(null, ct).ConfigureAwait(false);
                    return (items.All(i => i.Status != SelfCheckStatus.Fail),
                        JsonSerializer.Serialize(new {
                            pass = items.Count(i => i.Status == SelfCheckStatus.Pass),
                            warn = items.Count(i => i.Status == SelfCheckStatus.Warn),
                            fail = items.Count(i => i.Status == SelfCheckStatus.Fail),
                            checks = items,
                            uiPerfSlowest = perfSamples.OrderByDescending(p => p.FirstFrameMs).Take(12).ToList()
                        }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.UiPerfAudit: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    (List<SelfCheckItem> items, List<UiPerfSample> perfSamples) = await host.RunLiveUiSelfAuditAsync(null, ct).ConfigureAwait(false);
                    SelfCheckItem perfSummary = items.FirstOrDefault(i => i.Id == "ui.perf_latency_jank");
                    List<UiPerfSample> ranked = perfSamples.OrderByDescending(p => p.FirstFrameMs).ToList();
                    return (perfSummary == null || perfSummary.Status != SelfCheckStatus.Fail,
                        JsonSerializer.Serialize(new {
                            verdict = perfSummary?.Status.ToString() ?? "OK",
                            summary = perfSummary?.Details ?? "",
                            stalls = ranked.Count(p => p.Status == "STALL"),
                            slows = ranked.Count(p => p.Status == "SLOW"),
                            totalDroppedFrames = ranked.Sum(p => p.DroppedFrames),
                            targets = ranked
                        }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.Summary:
                    return (true, AppLogger.BuildDiagnosticSummaryJson(context, store));
                case BridgeCommandOpcode.LogTail: {
                    int lines = GetArgInt(argsEl, "lines", legacyLines, 20, 1000);
                    bool errorsOnly = GetArgBool(argsEl, "errorsOnly", legacyErrorsOnly);
                    string rawTail = AppLogger.ReadRecentLines(lines);
                    if (errorsOnly) {
                        string[] filtered = rawTail
                            .Split('\n')
                            .Where(ln =>
                                ln.Contains("[WARN]", StringComparison.Ordinal) ||
                                ln.Contains("[ERROR]", StringComparison.Ordinal) ||
                                ln.Contains("[FATAL]", StringComparison.Ordinal) ||
                                ln.Contains("=== Session started", StringComparison.Ordinal) ||
                                ln.Contains("Exception", StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        return (true, filtered.Length > 0 ? string.Join("\n", filtered) : "(No WARN/ERROR/FATAL lines in recent log tail)");
                    }
                    return (true, rawTail);
                }
                case BridgeCommandOpcode.LogSearch: {
                    string query = GetArgString(argsEl, "query", "");
                    if (string.IsNullOrWhiteSpace(query)) {
                        return (false, "log_search requires {query: string}.");
                    }
                    int maxMatches = GetArgInt(argsEl, "maxMatches", 80, 1, 200);
                    string rawTail = AppLogger.ReadRecentLines(2000);
                    string[] hits = rawTail.Split('\n')
                        .Where(ln => ln.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .TakeLast(maxMatches)
                        .ToArray();
                    return (true, hits.Length > 0 ? string.Join("\n", hits) : $"(No log lines matching '{query}')");
                }
                case BridgeCommandOpcode.AudioRoutes:
                    return (true, BuildAudioRoutesSnapshot(context));
                case BridgeCommandOpcode.Memory:
                    return (true, BuildMemoryJson(context));
                case BridgeCommandOpcode.RuntimeTelemetry: {
                    if (GetArgBool(argsEl, "resetFrameMetrics", false)) {
                        AndroidRuntimeTelemetry.ResetFrameMetricsWindow();
                    }
                    if (GetArgBool(argsEl, "clearStrictMode", false)) {
                        AndroidRuntimeTelemetry.ClearStrictModeViolations();
                    }
                    int maxExits = GetArgInt(argsEl, "maxExitReasons", 8, 1, 10);
                    return host != null
                        ? (true, await host.GetRuntimeTelemetryJsonAsync().ConfigureAwait(false))
                        : (true, AndroidRuntimeTelemetry.BuildRuntimeTelemetryJson(context, null, maxExits));
                }
                case BridgeCommandOpcode.SoakSnapshot: {
                    bool forceGc = GetArgBool(argsEl, "forceGc", false);
                    return host != null
                        ? (true, await host.GetSoakSnapshotJsonAsync(forceGc).ConfigureAwait(false))
                        : (true, AndroidRuntimeTelemetry.BuildSoakSnapshotJson(context, forceGc));
                }
                case BridgeCommandOpcode.CortexProfiles: {
                    int sr = GetArgInt(argsEl, "sampleRate", 48000, 16000, 192000);
                    string json = await Task.Run(() => {
                        var reg = Cavern.Spatial.ComponentBehaviorProfiler.BuildCavernDefaultRegistry(sr);
                        var snap = reg.GetSnapshot();
                        var plan = Cavern.Spatial.ComponentConflictGovernor.EvaluateChain(snap, -18.0f, 12.0f, null, false);
                        return $"{{\"registry\":{reg.ToCompactManifestJson()},\"defaultChainGovernance\":{plan.ToCompactJson()}}}";
                    }, ct).ConfigureAwait(false);
                    return (true, json);
                }
                case BridgeCommandOpcode.MutexSnapshot: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    return (true, await host.GetMutualExclusionSnapshotJsonAsync().ConfigureAwait(false));
                }
                case BridgeCommandOpcode.NativeStatus:
                    return (true, BuildNativeLibsStatusJson(context));
                case BridgeCommandOpcode.AppState:
                    return host != null
                        ? (true, await host.GetAppStateJsonAsync().ConfigureAwait(false))
                        : (true, JsonSerializer.Serialize(new { uiHostAttached = false, mode = "background_standby", standbyRunning = LiveBridgeWakeService.IsRunning }));
                case BridgeCommandOpcode.DspTelemetry:
                    return host != null
                        ? (true, await host.GetDspTelemetryJsonAsync().ConfigureAwait(false))
                        : (false, "MainActivity UI/DSP host is currently closed (background standby mode). Call ui_action {action:'bring_to_front'} first.");
                case BridgeCommandOpcode.LibraryQuery: {
                    string query = GetArgString(argsEl, "query", "");
                    int limit = GetArgInt(argsEl, "limit", 40, 1, 100);
                    bool musicOnly = GetArgBool(argsEl, "musicOnly", false);
                    if (host != null) {
                        return (true, await host.QueryLibraryJsonAsync(query, limit, musicOnly).ConfigureAwait(false));
                    }
                    MediaLibrarySnapshot snap = MediaLibraryService.CachedSnapshot ?? MediaLibraryService.TryLoadCachedSnapshot(context);
                    IEnumerable<LibraryTrackItem> source = snap?.Tracks ?? [];
                    if (musicOnly) {
                        source = source.Where(t => !t.HasNoAudioTrack && !t.IsVideo && !t.IsLikelyNonMusic);
                    }
                    var matched = source.Where(t =>
                        string.IsNullOrWhiteSpace(query) ||
                        (t.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (t.Artist?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (t.Album?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (t.FilePath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
                    if (string.IsNullOrWhiteSpace(query)) {
                        matched = matched.OrderByDescending(t => !string.IsNullOrWhiteSpace(t.Album) && !t.IsVideo && !t.IsLikelyNonMusic)
                            .ThenByDescending(t => t.DurationMs > 0);
                    }
                    var tracks = matched
                        .Take(limit)
                        .Select(t => new { t.Title, t.Artist, t.Album, t.DurationMs, t.FilePath })
                        .ToList();
                    return (true, JsonSerializer.Serialize(new { totalCached = snap?.Tracks?.Count ?? 0, returned = tracks.Count, musicOnly, tracks }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.UiTree: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    int maxDepth = GetArgInt(argsEl, "maxDepth", 10, 1, 16);
                    bool includeGeometry = GetArgBool(argsEl, "geometry", true);
                    return (true, await host.DumpUiTreeJsonAsync(maxDepth, includeGeometry).ConfigureAwait(false));
                }
                case BridgeCommandOpcode.SettingsGet:
                    return ExecuteSettingsGet(store, argsEl);
                case BridgeCommandOpcode.SettingsSet: {
                    (bool setOk, string setMsg) = ExecuteSettingsSet(store, argsEl);
                    if (setOk && host != null) {
                        await host.ApplySettingsChangedAsync().ConfigureAwait(false);
                    }
                    return (setOk, setMsg);
                }
                case BridgeCommandOpcode.SettingsReset: {
                    string key = GetArgString(argsEl, "key", "");
                    if (string.IsNullOrWhiteSpace(key)) {
                        return (false, "settings_reset requires {key: string}.");
                    }
                    if (!store.TryResetSetting(key, out string canonicalName, out string defaultDisplay, out string resetErr)) {
                        return (false, resetErr);
                    }
                    if (host != null) {
                        await host.ApplySettingsChangedAsync().ConfigureAwait(false);
                    }
                    return (true, $"Reset '{canonicalName}' to default ({defaultDisplay}).");
                }
                case BridgeCommandOpcode.FilesList:
                    return ExecuteFilesList(context, argsEl);
                case BridgeCommandOpcode.FileRead:
                    return ExecuteFileRead(context, argsEl);
                case BridgeCommandOpcode.FileDelete:
                    return ExecuteFileDelete(context, argsEl);
                case BridgeCommandOpcode.TabSwitch: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    int idx = GetArgInt(argsEl, "index", -1, -1, MaxTabIndex);
                    string name = GetArgString(argsEl, "name", "");
                    return await host.SwitchTabAsync(idx, name).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.PlaybackControl: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    string action = GetArgString(argsEl, "action", "");
                    double? val = GetArgNullableDouble(argsEl, "value");
                    return await host.PlaybackControlAsync(action, val).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.OpenFile: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    string path = GetArgString(argsEl, "path", "");
                    bool autoPlay = GetArgBool(argsEl, "autoPlay", false);
                    int tab = GetArgInt(argsEl, "tab", -1, -1, MaxTabIndex);
                    return await host.OpenFileAsync(path, autoPlay, tab >= 0 ? tab : null).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.UiAction: {
                    string action = GetArgString(argsEl, "action", "").Trim().ToLowerInvariant();
                    string msg = GetArgString(argsEl, "message", "");
                    if (action == "bring_to_front") {
                        Intent launch = new(context, typeof(MainActivity));
                        launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.ReorderToFront | ActivityFlags.SingleTop);
                        context.StartActivity(launch);
                        return (true, "Launched MainActivity to foreground.");
                    }
                    if (action == "sync_logs_cloud") {
                        CloudLogSyncResult syncRes = await CloudLogSyncService.UploadLogsAsync(context, store, "live_bridge", ct).ConfigureAwait(false);
                        return (syncRes.Success, syncRes.Message);
                    }
                    if (host == null) {
                        return (false, $"UI action '{action}' requires MainActivity open. Call ui_action {{action:'bring_to_front'}} first.");
                    }
                    return await host.ExecuteUiActionAsync(action, msg).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.UiClick: {
                    if (host == null) {
                        return (false, "MainActivity is not open.");
                    }
                    string text = GetArgString(argsEl, "text", "");
                    int idx = GetArgInt(argsEl, "index", 0, 0, 50);
                    return await host.ClickUiElementAsync(text, idx).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.CacheClear: {
                    string scope = GetArgString(argsEl, "scope", "cache").ToLowerInvariant();
                    int deleted = 0;
                    if (scope == "logs") {
                        AppLogger.Clear(context);
                        return (true, "Cleared Cavernize log file.");
                    }
                    string cachePath = context.CacheDir?.AbsolutePath;
                    if (!string.IsNullOrEmpty(cachePath) && Directory.Exists(cachePath)) {
                        foreach (string f in Directory.EnumerateFiles(cachePath, "*", SearchOption.AllDirectories)) {
                            try {
                                File.Delete(f);
                                deleted++;
                            } catch {
                                // Skip active lock
                            }
                        }
                    }
                    return (true, $"Cleared {deleted} temporary cache file(s).");
                }
                case BridgeCommandOpcode.AudioProbe: {
                    string path = GetArgString(argsEl, "path", "");
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
                        return (false, "File not found.");
                    }
                    FileInfo fi = new(path);
                    LibraryTrackItem item = new() {
                        Title = Path.GetFileNameWithoutExtension(path),
                        FilePath = path,
                        FileSizeBytes = fi.Length
                    };
                    AudioQualityReport rep = AudioQualityAnalyzer.EvaluateFast(item, context, allowIo: true);
                    return (true, JsonSerializer.Serialize(new {
                        path,
                        sizeBytes = fi.Length,
                        category = rep.Category.ToString(),
                        codecFamily = rep.CodecFamily,
                        isLossless = rep.IsLossless,
                        score = rep.Score,
                        sampleRateHz = rep.SampleRateHz,
                        declaredBitDepth = rep.DeclaredBitDepth,
                        effectiveBitDepth = rep.EffectiveBitDepth,
                        channels = rep.Channels,
                        bitrateKbps = rep.BitrateKbps
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.ScreenshotUi: {
                    if (host == null) {
                        return (false, "MainActivity is not open.");
                    }
                    int maxWidth = GetArgInt(argsEl, "maxWidth", 720, 360, 1080);
                    int quality = GetArgInt(argsEl, "quality", 72, 40, 90);
                    return (true, await host.CaptureUiScreenshotJsonAsync(maxWidth, quality).ConfigureAwait(false));
                }
                case BridgeCommandOpcode.StrictMode: {
                    bool enable = GetArgBool(argsEl, "enable", true);
                    bool detectDisk = GetArgBool(argsEl, "detectDisk", true);
                    bool detectNetwork = GetArgBool(argsEl, "detectNetwork", true);
                    bool detectLeaks = GetArgBool(argsEl, "detectLeaks", false);
                    bool clear = GetArgBool(argsEl, "clear", false);
                    return await AndroidRuntimeTelemetry.ConfigureQaStrictModeAsync(
                        enable, detectDisk, detectNetwork, detectLeaks, clear).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.NativeToolExec:
                    return await ExecuteNativeToolProbeAsync(context, argsEl, ct).ConfigureAwait(false);
                case BridgeCommandOpcode.UiInteract: {
                    if (host == null) {
                        return (false, "MainActivity is not open. Call ui_action {action:'bring_to_front'} first.");
                    }
                    return await host.UiInteractAsync(argsEl).ConfigureAwait(false);
                }
                case BridgeCommandOpcode.ReflectTypes:
                    return ExecuteReflectTypes(argsEl);
                case BridgeCommandOpcode.ReflectMembers:
                    return await ExecuteReflectMembersAsync(host, store, argsEl).ConfigureAwait(false);
                case BridgeCommandOpcode.ReflectGet:
                    return await ExecuteReflectGetAsync(host, store, argsEl).ConfigureAwait(false);
                case BridgeCommandOpcode.ReflectSet:
                    return await ExecuteReflectSetAsync(context, host, store, argsEl).ConfigureAwait(false);
                case BridgeCommandOpcode.ReflectInvoke:
                    return await ExecuteReflectInvokeAsync(context, host, store, argsEl, ct).ConfigureAwait(false);
                case BridgeCommandOpcode.ShellExec:
                    return await ExecuteSandboxedShellAsync(context, argsEl, ct).ConfigureAwait(false);
                case BridgeCommandOpcode.HotProbeStatus:
                    return (true, LiveHotPatchHost.GetStatusJson(store));
                case BridgeCommandOpcode.HotExec:
                    return await LiveHotPatchHost.ExecuteSignedProbeAsync(context, store, host, argsEl, ct).ConfigureAwait(false);
                case BridgeCommandOpcode.Pipeline: {
                    if (depth > 0) {
                        return (false, "Nested pipeline commands are not allowed.");
                    }
                    if (argsEl.ValueKind != JsonValueKind.Object ||
                        !argsEl.TryGetProperty("steps", out JsonElement stepsEl) ||
                        stepsEl.ValueKind != JsonValueKind.Array) {
                        return (false, "pipeline requires {steps: [{cmd, args?}], stopOnError?:bool}");
                    }
                    bool stopOnError = GetArgBool(argsEl, "stopOnError", true);
                    List<object> results = [];
                    string prevOut = "";
                    int count = 0;
                    bool allOk = true;
                    foreach (JsonElement step in stepsEl.EnumerateArray()) {
                        if (++count > 30) {
                            break;
                        }
                        string subCmd = step.TryGetProperty("cmd", out JsonElement scEl) ? (scEl.GetString() ?? "") : "";
                        JsonElement subArgs = default;
                        if (step.TryGetProperty("args", out JsonElement saEl) && saEl.ValueKind == JsonValueKind.Object) {
                            string rawJson = saEl.GetRawText();
                            if (rawJson.Contains("$prev", StringComparison.Ordinal)) {
                                string safePrev = JsonEncodedText.Encode(Truncate(prevOut, 4000)).ToString();
                                using JsonDocument patched = JsonDocument.Parse(rawJson.Replace("$prev", safePrev, StringComparison.Ordinal));
                                subArgs = patched.RootElement.Clone();
                            } else {
                                subArgs = saEl.Clone();
                            }
                        }
                        (bool subOk, string subOut) = await ExecuteSingleCommandAsync(
                            context, store, maxTier, subCmd, subArgs, legacyLines, legacyErrorsOnly, ct, depth + 1).ConfigureAwait(false);
                        prevOut = subOut ?? "";
                        results.Add(new { step = count, cmd = subCmd, ok = subOk, body = TruncateForCommand(subCmd, subArgs, prevOut, 24_000) });
                        if (!subOk) {
                            allOk = false;
                            if (stopOnError) {
                                break;
                            }
                        }
                    }
                    return (allOk, JsonSerializer.Serialize(new { count = results.Count, allOk, results }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.Batch: {
                    if (depth > 0) {
                        return (false, "Nested batch commands are not allowed.");
                    }
                    if (argsEl.ValueKind != JsonValueKind.Object ||
                        !argsEl.TryGetProperty("commands", out JsonElement cmdsEl) ||
                        cmdsEl.ValueKind != JsonValueKind.Array) {
                        return (false, "batch requires {commands: [{cmd, args?}]}");
                    }
                    List<object> results = [];
                    int count = 0;
                    foreach (JsonElement step in cmdsEl.EnumerateArray()) {
                        if (++count > MaxBatchCommands) {
                            break;
                        }
                        string subCmd = step.TryGetProperty("cmd", out JsonElement scEl) ? (scEl.GetString() ?? "") : "";
                        JsonElement subArgs = step.TryGetProperty("args", out JsonElement saEl) && saEl.ValueKind == JsonValueKind.Object
                            ? saEl
                            : default;
                        (bool subOk, string subOut) = await ExecuteSingleCommandAsync(
                            context, store, maxTier, subCmd, subArgs, legacyLines, legacyErrorsOnly, ct, depth + 1).ConfigureAwait(false);
                        results.Add(new { cmd = subCmd, ok = subOk, body = TruncateForCommand(subCmd, subArgs, subOut, 24_000) });
                    }
                    return (true, JsonSerializer.Serialize(new { count = results.Count, results }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.RecordingsList: {
                    List<FlightRecordingManifest> list = await Task.Run(() => DiagnosticFlightRecorderService.ListRecordings(context), ct).ConfigureAwait(false);
                    FlightRecorderLiveStatus live = DiagnosticFlightRecorderService.GetLiveStatus();
                    return (true, JsonSerializer.Serialize(new {
                        count = list.Count,
                        live = new {
                            state = live.State.ToString(),
                            activeRecordingId = live.ActiveRecordingId,
                            elapsedSeconds = live.ElapsedSeconds,
                            eventCount = live.EventCount,
                            bookmarkCount = live.BookmarkCount,
                            jankCount = live.JankCount,
                            glitchCount = live.GlitchCount,
                            errorCount = live.ErrorCount,
                            estimatedBytes = live.EstimatedBytes
                        },
                        recordings = list
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                case BridgeCommandOpcode.RecordingGet: {
                    return await ExecuteRecordingGetAsync(context, store, argsEl, ct).ConfigureAwait(false);
                }
                default:
                    return (false, $"Command '{cmd}' is not implemented.");
            }
        } catch (Exception ex) {
            AppLogger.Error("CLOUD", $"Live Bridge v3 command '{cmd}' error", ex);
            return (false, $"Command '{cmd}' failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ==================== DYNAMIC SETTINGS REFLECTION (SECRET-FILTERED) ====================

    static bool IsSecretSettingName(string name) =>
        SecretSettingTokens.Any(tok => name.Contains(tok, StringComparison.OrdinalIgnoreCase));

    static (bool ok, string output) ExecuteSettingsGet(AppSettingsStore store, JsonElement argsEl) {
        string key = GetArgString(argsEl, "key", "");
        string filter = GetArgString(argsEl, "filter", "");
        PropertyInfo[] props = typeof(AppSettingsStore).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Dictionary<string, object> map = new(StringComparer.Ordinal);

        foreach (PropertyInfo p in props) {
            if (!p.CanRead || p.GetIndexParameters().Length > 0 || IsSecretSettingName(p.Name)) {
                continue;
            }
            if (!string.IsNullOrEmpty(key) && !p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!string.IsNullOrEmpty(filter) && !p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!IsSimpleSettingType(p.PropertyType)) {
                continue;
            }
            try {
                map[p.Name] = p.GetValue(store);
            } catch {
                // Skip
            }
        }
        if (!string.IsNullOrEmpty(key) && map.Count == 0) {
            return (false, $"Setting '{key}' not found or protected.");
        }
        return (true, JsonSerializer.Serialize(map, BridgeJsonOpts));
    }

    static (bool ok, string output) ExecuteSettingsSet(AppSettingsStore store, JsonElement argsEl) {
        Dictionary<string, JsonElement> updates = new(StringComparer.OrdinalIgnoreCase);
        if (argsEl.ValueKind == JsonValueKind.Object) {
            if (argsEl.TryGetProperty("values", out JsonElement valsEl) && valsEl.ValueKind == JsonValueKind.Object) {
                foreach (JsonProperty jp in valsEl.EnumerateObject()) {
                    updates[jp.Name] = jp.Value;
                }
            } else if (argsEl.TryGetProperty("key", out JsonElement kEl) && argsEl.TryGetProperty("value", out JsonElement vEl)) {
                string k = kEl.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(k)) {
                    updates[k] = vEl;
                }
            }
        }
        if (updates.Count == 0) {
            return (false, "settings_set requires {key, value} or {values: {k: v}}.");
        }

        List<string> applied = [];
        List<string> rejected = [];
        foreach (KeyValuePair<string, JsonElement> kv in updates) {
            if (IsSecretSettingName(kv.Key)) {
                rejected.Add($"{kv.Key}: protected secret");
                continue;
            }
            PropertyInfo prop = typeof(AppSettingsStore).GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop == null || !prop.CanWrite || !IsSimpleSettingType(prop.PropertyType)) {
                rejected.Add($"{kv.Key}: not a writable primitive setting");
                continue;
            }
            try {
                object converted = ConvertJsonToType(kv.Value, prop.PropertyType);
                prop.SetValue(store, converted);
                applied.Add($"{prop.Name}={converted}");
            } catch (Exception ex) {
                rejected.Add($"{kv.Key}: {ex.Message}");
            }
        }

        if (applied.Count > 0) {
            store.ApplyGlobals();
        }
        return (applied.Count > 0 && rejected.Count == 0,
            JsonSerializer.Serialize(new { applied, rejected }, BridgeJsonOpts));
    }

    static bool IsSimpleSettingType(Type t) =>
        t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(float) || t == typeof(double) || t == typeof(string);

    static object ConvertJsonToType(JsonElement el, Type target) {
        if (target == typeof(bool)) return el.ValueKind == JsonValueKind.String ? bool.Parse(el.GetString()!) : el.GetBoolean();
        if (target == typeof(int)) return el.ValueKind == JsonValueKind.String ? int.Parse(el.GetString()!, CultureInfo.InvariantCulture) : el.GetInt32();
        if (target == typeof(long)) return el.ValueKind == JsonValueKind.String ? long.Parse(el.GetString()!, CultureInfo.InvariantCulture) : el.GetInt64();
        if (target == typeof(float)) {
            float fv = el.ValueKind == JsonValueKind.String ? float.Parse(el.GetString()!, CultureInfo.InvariantCulture) : el.GetSingle();
            return float.IsFinite(fv) ? fv : throw new ArgumentOutOfRangeException(nameof(el), "Non-finite float value rejected.");
        }
        if (target == typeof(double)) {
            double dv = el.ValueKind == JsonValueKind.String ? double.Parse(el.GetString()!, CultureInfo.InvariantCulture) : el.GetDouble();
            return double.IsFinite(dv) ? dv : throw new ArgumentOutOfRangeException(nameof(el), "Non-finite double value rejected.");
        }
        return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString();
    }

    // ==================== CONFINED FILE SYSTEM & BUNDLED NATIVE TOOL PROBING ====================

    static List<string> GetAllowedReadRoots(Context context) {
        List<string> roots = [];
        void AddIfSet(string p) {
            if (!string.IsNullOrWhiteSpace(p)) {
                try {
                    roots.Add(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
                } catch {
                    // Skip
                }
            }
        }
        AddIfSet(context.FilesDir?.AbsolutePath);
        AddIfSet(context.CacheDir?.AbsolutePath);
        AddIfSet(context.ApplicationInfo?.NativeLibraryDir);
        AddIfSet("/sdcard/Download/Cavernize");
        if (!string.IsNullOrEmpty(AppLogger.SharedLogPath)) {
            AddIfSet(Path.GetDirectoryName(AppLogger.SharedLogPath));
        }
        return roots;
    }

    static bool IsPathUnderRoots(string candidate, IEnumerable<string> roots, out string fullPath) {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(candidate)) {
            return false;
        }
        try {
            string norm = Path.GetFullPath(candidate);
            string normDir = norm.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string root in roots) {
                if (normDir.StartsWith(root, StringComparison.Ordinal)) {
                    fullPath = norm;
                    return true;
                }
            }
        } catch {
            // Invalid path
        }
        return false;
    }

    static (bool ok, string output) ExecuteFilesList(Context context, JsonElement argsEl) {
        string scope = GetArgString(argsEl, "scope", "logs").ToLowerInvariant();
        string subdir = GetArgString(argsEl, "subdir", "");
        string resolvedLogsDir = !string.IsNullOrEmpty(AppLogger.SharedLogPath)
            ? Path.GetDirectoryName(AppLogger.SharedLogPath)
            : Path.Combine(context.FilesDir?.AbsolutePath ?? "", "logs");
        string baseDir = scope switch {
            "files" => context.FilesDir?.AbsolutePath,
            "cache" => context.CacheDir?.AbsolutePath,
            "native" => context.ApplicationInfo?.NativeLibraryDir,
            "downloads" => "/sdcard/Download/Cavernize",
            _ => resolvedLogsDir
        };
        if (string.IsNullOrWhiteSpace(baseDir)) {
            return (false, "Scope root unavailable.");
        }
        string target = string.IsNullOrWhiteSpace(subdir) ? baseDir : Path.Combine(baseDir, subdir);
        if (!IsPathUnderRoots(target, GetAllowedReadRoots(context), out string safeDir)) {
            return (false, "Path traversal outside allowed app directories rejected.");
        }
        if (!Directory.Exists(safeDir)) {
            return (true, JsonSerializer.Serialize(new { directory = safeDir, exists = false, entries = Array.Empty<object>() }));
        }
        var entries = Directory.EnumerateFileSystemEntries(safeDir)
            .Take(200)
            .Select(p => {
                bool isDir = Directory.Exists(p);
                long size = isDir ? 0 : (File.Exists(p) ? new FileInfo(p).Length : 0);
                return new { name = Path.GetFileName(p), isDir, sizeBytes = size, path = p };
            })
            .ToList();
        return (true, JsonSerializer.Serialize(new { directory = safeDir, count = entries.Count, entries }, new JsonSerializerOptions { WriteIndented = true }));
    }

    static (bool ok, string output) ExecuteFileRead(Context context, JsonElement argsEl) {
        string path = GetArgString(argsEl, "path", "");
        if (!IsPathUnderRoots(path, GetAllowedReadRoots(context), out string safePath)) {
            return (false, "Path outside allowed app/log directories rejected.");
        }
        if (!File.Exists(safePath)) {
            return (false, "File not found.");
        }
        if (Path.GetFileName(safePath).Contains("prefs", StringComparison.OrdinalIgnoreCase) && safePath.Contains("shared_prefs", StringComparison.OrdinalIgnoreCase)) {
            return (false, "Reading raw shared_prefs XML is blocked for secret safety; use settings_get.");
        }
        int maxChars = GetArgInt(argsEl, "maxChars", 24_000, 100, 60_000);
        bool tail = GetArgBool(argsEl, "tail", true);
        return (true, ReadBoundedUtf8Text(safePath, maxChars, tail, annotate: true));
    }

    static string ReadBoundedUtf8Text(string safePath, int maxChars, bool tail, bool annotate) {
        using FileStream fs = new(safePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        maxChars = Math.Max(0, maxChars);
        long fileLen = fs.Length;
        long maxBytes = Math.Min(fileLen, (long)maxChars * 4L);
        bool trunc = fileLen > maxBytes;
        if (tail && trunc) fs.Seek(Math.Max(0L, fileLen - maxBytes), SeekOrigin.Begin);
        byte[] buf = new byte[(int)maxBytes];
        int got = 0, off = 0, n;
        while (got < buf.Length && (n = fs.Read(buf, got, buf.Length - got)) > 0) got += n;
        if (tail && trunc) while (off < got && off < 3 && (buf[off] & 0xC0) == 0x80) off++;
        string txt = System.Text.Encoding.UTF8.GetString(buf, off, got - off);
        if (txt.Length <= maxChars && !trunc) return txt;
        string slice = txt.Length > maxChars ? (tail ? txt[^maxChars..] : txt[..maxChars]) : txt;
        return !annotate ? slice : (tail ? "...[head truncated]\n" + slice : slice + "\n...[tail truncated]");
    }

    static (bool ok, string output) ExecuteFileDelete(Context context, JsonElement argsEl) {
        string path = GetArgString(argsEl, "path", "");
        List<string> deletableRoots = [];
        if (!string.IsNullOrEmpty(context.CacheDir?.AbsolutePath)) {
            deletableRoots.Add(Path.GetFullPath(context.CacheDir.AbsolutePath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
        }
        if (!string.IsNullOrEmpty(context.FilesDir?.AbsolutePath)) {
            deletableRoots.Add(Path.GetFullPath(Path.Combine(context.FilesDir.AbsolutePath, "Logs")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
        }
        if (!IsPathUnderRoots(path, deletableRoots, out string safePath)) {
            return (false, "file_delete is strictly confined to CacheDir and Logs directories.");
        }
        if (!File.Exists(safePath)) {
            return (false, "File not found.");
        }
        File.Delete(safePath);
        return (true, $"Deleted '{safePath}'.");
    }

    static async Task<(bool ok, string output)> ExecuteNativeToolProbeAsync(Context context, JsonElement argsEl, CancellationToken ct) {
        string tool = GetArgString(argsEl, "tool", "").Trim().ToLowerInvariant();
        string nativeDir = context.ApplicationInfo?.NativeLibraryDir ?? "";
        string binName = tool switch {
            "ffmpeg" => "libffmpeg.so",
            "truehdd" => "libtruehdd.so",
            _ => ""
        };
        if (string.IsNullOrEmpty(binName) || string.IsNullOrEmpty(nativeDir)) {
            return (false, "Only bundled NativeLibraryDir 'ffmpeg' or 'truehdd' tools are allowed.");
        }
        string exePath = Path.Combine(nativeDir, binName);
        if (!File.Exists(exePath)) {
            return (false, $"Bundled binary not found: {exePath}");
        }

        List<string> argList = [];
        if (argsEl.ValueKind == JsonValueKind.Object && argsEl.TryGetProperty("args", out JsonElement arrEl) && arrEl.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement a in arrEl.EnumerateArray()) {
                string s = a.GetString() ?? "";
                if (s.Length > 512) {
                    return (false, "Argument exceeds 512 chars.");
                }
                argList.Add(s);
            }
        }
        if (argList.Count == 0) {
            argList.Add(tool == "ffmpeg" ? "-version" : "--version");
        }
        if (argList.Count > 24) {
            return (false, "Too many arguments (max 24).");
        }

        ProcessStartInfo psi = new() {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in argList) {
            psi.ArgumentList.Add(a);
        }

        using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi);
        if (proc == null) {
            return (false, "Failed to start native binary.");
        }
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        Task<string> outTask = LiveBridgeReflectionHelper.ReadBoundedAsync(proc.StandardOutput, 36_000, timeoutCts.Token);
        Task<string> errTask = LiveBridgeReflectionHelper.ReadBoundedAsync(proc.StandardError, 20_000, timeoutCts.Token);
        string stdout, stderr;
        try {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            stdout = await outTask.ConfigureAwait(false);
            stderr = await errTask.ConfigureAwait(false);
        } catch (System.OperationCanceledException) {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(250)).ConfigureAwait(false); } catch { }
            _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return (false, ct.IsCancellationRequested ? "Native tool cancelled." : "Native tool timed out after 20s.");
        }
        return (proc.ExitCode == 0, JsonSerializer.Serialize(new {
            tool,
            exitCode = proc.ExitCode,
            stdout = Truncate(stdout, 32_000),
            stderr = Truncate(stderr, 16_000)
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    static string BuildNativeLibsStatusJson(Context context) {
        string nativeDir = context.ApplicationInfo?.NativeLibraryDir ?? "";
        string[] expected = AppUpdateService.RequiredNativeLibs;
        var libs = expected.Select(name => {
            string p = string.IsNullOrEmpty(nativeDir) ? "" : Path.Combine(nativeDir, name);
            bool exists = !string.IsNullOrEmpty(p) && File.Exists(p);
            long size = exists ? new FileInfo(p).Length : 0;
            return new { name, exists, sizeBytes = size };
        }).ToList();
        return JsonSerializer.Serialize(new {
            nativeLibraryDir = nativeDir,
            abiList = Build.SupportedAbis ?? [],
            proAudioBridgeAvailable = NativeProAudioBridge.IsAvailable,
            libs
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    static string BuildAudioRoutesSnapshot(Context context) {
        StringBuilder sb = new();
        sb.AppendLine($"ProAudio NDK Bridge: available={NativeProAudioBridge.IsAvailable}, ABI={NativeProAudioBridge.AbiVersion}, PathA={NativeProAudioBridge.SupportsPathAAudio}, PathB={NativeProAudioBridge.SupportsPathBLibUsb}");
        if (context?.GetSystemService(Context.AudioService) is AudioManager am) {
            PackageManager pm = context.PackageManager;
            sb.AppendLine($"OS Audio: sampleRate={am.GetProperty(AudioManager.PropertyOutputSampleRate)} Hz, framesPerBuf={am.GetProperty(AudioManager.PropertyOutputFramesPerBuffer)}, lowLatency={pm?.HasSystemFeature(PackageManager.FeatureAudioLowLatency)}, proAudio={pm?.HasSystemFeature(PackageManager.FeatureAudioPro)}");
            AudioDeviceInfo[] outs = am.GetDevices(GetDevicesTargets.Outputs) ?? [];
            sb.AppendLine($"Outputs ({outs.Length}):");
            foreach (AudioDeviceInfo d in outs) {
                int[] srs = d.GetSampleRates() ?? [];
                sb.AppendLine($"  - [{d.Id}] {d.Type} '{d.ProductName}' sr=[{string.Join(",", srs)}]");
            }
            AudioDeviceInfo[] ins = am.GetDevices(GetDevicesTargets.Inputs) ?? [];
            sb.AppendLine($"Inputs ({ins.Length}):");
            foreach (AudioDeviceInfo d in ins) {
                int[] srs = d.GetSampleRates() ?? [];
                sb.AppendLine($"  - [{d.Id}] {d.Type} '{d.ProductName}' sr=[{string.Join(",", srs)}]");
            }
        }
        return sb.ToString();
    }

    static string BuildMemoryJson(Context context) {
        long gcMb = GC.GetTotalMemory(false) / (1024 * 1024);
        long availMb = -1, totalMb = -1, threshMb = -1;
        bool lowMem = false;
        if (context?.GetSystemService(Context.ActivityService) is ActivityManager am) {
            ActivityManager.MemoryInfo mi = new();
            am.GetMemoryInfo(mi);
            availMb = mi.AvailMem / (1024 * 1024);
            totalMb = mi.TotalMem / (1024 * 1024);
            threshMb = mi.Threshold / (1024 * 1024);
            lowMem = mi.LowMemory;
        }
        int thermalCode = AndroidRuntimeTelemetry.GetThermalStatusCode(context);
        (double totalPssMb, _, _, _, double nativeHeapAllocMb) = AndroidRuntimeTelemetry.ReadProcessMemoryBreakdownMb();
        return JsonSerializer.Serialize(new {
            availRamMb = availMb,
            totalRamMb = totalMb,
            thresholdMb = threshMb,
            lowMemory = lowMem,
            managedGcMb = gcMb,
            nativePssMb = totalPssMb,
            nativeHeapAllocMb,
            openFdCount = AndroidRuntimeTelemetry.ReadOpenFdCount(),
            threadCount = AndroidRuntimeTelemetry.ReadThreadCount(),
            thermalStatus = AndroidRuntimeTelemetry.DescribeThermalStatus(thermalCode),
            frameMetrics = AndroidRuntimeTelemetry.BuildFrameMetricsObject(),
            exitReasons = AndroidRuntimeTelemetry.ReadHistoricalExitReasons(context, 3),
            utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    static async Task<(bool ok, string output)> ExecuteRecordingGetAsync(
        Context context,
        AppSettingsStore store,
        JsonElement argsEl,
        CancellationToken ct) {
        string reqId = GetArgString(argsEl, "id", "").Trim();
        string reqName = GetArgString(argsEl, "name", "").Trim();
        bool includeSummary = GetArgBool(argsEl, "includeSummary", true);
        string includeFile = GetArgString(argsEl, "includeFile", "").Trim();
        bool uploadAudioBlob = GetArgBool(argsEl, "uploadAudioBlob", false);
        bool includeInputAudio = GetArgBool(argsEl, "includeInputAudio", false);
        bool includeNarrationAudio = GetArgBool(argsEl, "includeNarrationAudio", uploadAudioBlob);
        int maxChars = GetArgInt(argsEl, "maxChars", 48_000, 200, 90_000);

        List<FlightRecordingManifest> all = await Task.Run(() => DiagnosticFlightRecorderService.ListRecordings(context), ct).ConfigureAwait(false);
        if (all.Count == 0) {
            return (false, "No saved bug recordings found on device.");
        }

        FlightRecordingManifest target = null;
        if (!string.IsNullOrEmpty(reqId) && !string.Equals(reqId, "latest", StringComparison.OrdinalIgnoreCase)) {
            target = all.FirstOrDefault(r => string.Equals(r.Id, reqId, StringComparison.OrdinalIgnoreCase));
        }
        if (target == null && !string.IsNullOrEmpty(reqName)) {
            target = all.FirstOrDefault(r => !string.IsNullOrEmpty(r.Name) && r.Name.Contains(reqName, StringComparison.OrdinalIgnoreCase));
        }
        if (target == null && !string.IsNullOrEmpty(reqId) && !string.Equals(reqId, "latest", StringComparison.OrdinalIgnoreCase)) {
            // Also allow fuzzy match on name when caller passes a descriptive name in `id`
            target = all.FirstOrDefault(r => !string.IsNullOrEmpty(r.Name) && r.Name.Contains(reqId, StringComparison.OrdinalIgnoreCase));
        }
        if (target == null && (string.IsNullOrEmpty(reqId) || string.Equals(reqId, "latest", StringComparison.OrdinalIgnoreCase)) && string.IsNullOrEmpty(reqName)) {
            target = all[0];
        }
        if (target == null) {
            return (false, $"Bug recording not found for id='{reqId}' name='{reqName}'. Call 'recordings_list' to list saved recordings.");
        }

        string summaryText = "";
        if (includeSummary) {
            summaryText = await Task.Run(
                () => DiagnosticFlightRecorderService.BuildRecordingSummaryText(target.Id, maxChars, context),
                ct).ConfigureAwait(false);
        }

        string fileContent = null;
        string fileError = null;
        if (!string.IsNullOrEmpty(includeFile)) {
            if (!DiagnosticFlightRecorderService.TryGetBundleFilePath(target.Id, includeFile, out string safePath, context)) {
                fileError = $"Requested file '{includeFile}' not found or outside confined bundle.";
            } else {
                string ext = Path.GetExtension(safePath).ToLowerInvariant();
                if (ext is ".wav" or ".flac" or ".ogg" or ".m4a" or ".opus" or ".zip") {
                    fileError = $"File '{includeFile}' is binary; pass uploadAudioBlob=true to fetch audio via Cloudflare /v1/blob/*.";
                } else {
                    fileContent = await Task.Run(() => DiagnosticRecorderSecurity.SanitizeText(ReadBoundedUtf8Text(safePath, maxChars, true, false)), ct).ConfigureAwait(false);
                }
            }
        }

        object audioBlobResult = null;
        object inputAudioBlobResult = null;
        object narrationAudioBlobResult = null;
        if (uploadAudioBlob) {
            if (!string.IsNullOrEmpty(target.AudioOutputFile) &&
                DiagnosticFlightRecorderService.TryGetBundleFilePath(target.Id, target.AudioOutputFile, out string outAudioPath, context)) {
                audioBlobResult = await UploadBinaryFileToCloudflareBlobAsync(store, target.Id, target.AudioOutputFile, outAudioPath, ct).ConfigureAwait(false);
            }
            if (includeInputAudio &&
                !string.IsNullOrEmpty(target.AudioInputFile) &&
                DiagnosticFlightRecorderService.TryGetBundleFilePath(target.Id, target.AudioInputFile, out string inAudioPath, context)) {
                inputAudioBlobResult = await UploadBinaryFileToCloudflareBlobAsync(store, target.Id, target.AudioInputFile, inAudioPath, ct).ConfigureAwait(false);
            }
            if (includeNarrationAudio &&
                !string.IsNullOrEmpty(target.VoiceNarrationFile) &&
                DiagnosticFlightRecorderService.TryGetBundleFilePath(target.Id, target.VoiceNarrationFile, out string narrationAudioPath, context)) {
                narrationAudioBlobResult = await UploadBinaryFileToCloudflareBlobAsync(store, target.Id, target.VoiceNarrationFile, narrationAudioPath, ct).ConfigureAwait(false);
            }
        }

        return (true, JsonSerializer.Serialize(new {
            manifest = target,
            summary = includeSummary ? summaryText : null,
            requestedFile = string.IsNullOrEmpty(includeFile) ? null : includeFile,
            fileContent,
            fileError,
            audioBlob = audioBlobResult,
            inputAudioBlob = inputAudioBlobResult,
            narrationAudioBlob = narrationAudioBlobResult
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    static async Task<object> UploadBinaryFileToCloudflareBlobAsync(
        AppSettingsStore store,
        string recordingId,
        string fileName,
        string fullPath,
        CancellationToken ct) {
        try {
            if (store == null || !TryNormalizeRelayUrl(store.LiveRelayUrl, out string relayUrl)) {
                return new { ok = false, fileName, error = "Cloudflare relay URL not configured." };
            }
            string pairSecret = GetPairSecretHexForInternalAuth(store);
            if (string.IsNullOrWhiteSpace(pairSecret)) {
                return new { ok = false, fileName, error = "Live Bridge pairing secret not configured." };
            }
            FileInfo fi = new(fullPath);
            if (!fi.Exists || fi.Length <= 0) {
                return new { ok = false, fileName, error = "Audio file is empty or missing." };
            }

            const int RawChunkBytes = 320 * 1024; // ~437 KB base64 per chunk (<1 MB Worker body cap; <=64 chunks = ~20.4 MB)
            const int MaxBlobChunks = 64;
            int totalChunks = (int)((fi.Length + RawChunkBytes - 1) / RawChunkBytes);
            if (totalChunks < 1 || totalChunks > MaxBlobChunks) {
                return new {
                    ok = false,
                    fileName,
                    bytes = fi.Length,
                    error = $"Audio file ({fi.Length / (1024 * 1024.0):0.0} MB) exceeds Cloudflare 64-chunk blob limit (~20 MB)."
                };
            }

            string devHash = ComputeDeviceHash(pairSecret);
            string agentKey = ComputeAgentKey(pairSecret);
            string randHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            string blobId = $"fr_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}_{randHex}";

            byte[] buf = new byte[RawChunkBytes];
            using IncrementalHash rawHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using IncrementalHash b64Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using FileStream fs = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            for (int idx = 0; idx < totalChunks; idx++) {
                int toRead = (int)Math.Min(RawChunkBytes, fi.Length - fs.Position);
                int readTotal = 0;
                while (readTotal < toRead) {
                    int n = await fs.ReadAsync(buf.AsMemory(readTotal, toRead - readTotal), ct).ConfigureAwait(false);
                    if (n <= 0) {
                        break;
                    }
                    readTotal += n;
                }
                rawHasher.AppendData(buf, 0, readTotal);
                string b64 = Convert.ToBase64String(buf, 0, readTotal);
                byte[] b64Utf8 = System.Text.Encoding.ASCII.GetBytes(b64);
                b64Hasher.AppendData(b64Utf8);

                string chunkJson = JsonSerializer.Serialize(new { blobId, index = idx, data = b64 });
                using HttpRequestMessage req = new(HttpMethod.Post, $"{relayUrl}/v1/blob/chunk");
                req.Headers.Add("X-Device-Hash", devHash);
                req.Headers.Add("X-Agent-Key", agentKey);
                req.Content = new StringContent(chunkJson, System.Text.Encoding.UTF8, "application/json");
                using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) {
                    string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    return new { ok = false, fileName, error = $"Blob chunk {idx} HTTP {(int)resp.StatusCode}: {Truncate(errBody, 240)}" };
                }
            }

            string sha256Raw = Convert.ToHexString(rawHasher.GetHashAndReset()).ToLowerInvariant();
            string sha256B64 = Convert.ToHexString(b64Hasher.GetHashAndReset()).ToLowerInvariant();
            string commitJson = JsonSerializer.Serialize(new {
                blobId,
                totalChunks,
                sha256 = sha256B64,
                bytes = fi.Length,
                meta = new {
                    kind = "flight_recording_audio",
                    encoding = "base64",
                    recordingId,
                    fileName,
                    sha256Raw
                }
            });
            using HttpRequestMessage commitReq = new(HttpMethod.Post, $"{relayUrl}/v1/blob/commit");
            commitReq.Headers.Add("X-Device-Hash", devHash);
            commitReq.Headers.Add("X-Agent-Key", agentKey);
            commitReq.Content = new StringContent(commitJson, System.Text.Encoding.UTF8, "application/json");
            using HttpResponseMessage commitResp = await http.SendAsync(commitReq, ct).ConfigureAwait(false);
            if (!commitResp.IsSuccessStatusCode) {
                string errBody = await commitResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return new { ok = false, fileName, error = $"Blob commit HTTP {(int)commitResp.StatusCode}: {Truncate(errBody, 240)}" };
            }

            return new {
                ok = true,
                blobId,
                fileName,
                totalChunks,
                bytes = fi.Length,
                sha256Raw,
                encoding = "base64"
            };
        } catch (Exception ex) {
            return new { ok = false, fileName, error = $"Audio blob upload failed: {ex.Message}" };
        }
    }

}
