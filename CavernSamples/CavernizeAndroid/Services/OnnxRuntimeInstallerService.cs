using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

using Android.Content;
using Android.OS;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;

using Path = System.IO.Path;

namespace CavernizeAndroid.Services;

/// <summary>
/// Status snapshot returned by <see cref="OnnxRuntimeInstallerService.CheckStatusAsync"/>.
/// </summary>
public sealed class OnnxRuntimeStatusResult {
    public bool IsInstalled { get; init; }
    public string LocalLibPath { get; init; } = "";
    public string HeaderPath { get; init; } = "";
    public string InstalledVersion { get; init; } = "";
    public string RemoteVersion { get; init; } = "";
    public bool IsUpdateAvailable { get; init; }
    public bool IsQnnPackageInstalled { get; init; }
    public bool IsQualcommDevice { get; init; }
    public string DownloadUrl { get; init; } = "";
    public string ArtifactId { get; init; } = "onnxruntime-android";
}

/// <summary>
/// Resolves the W^X-compliant native ARM64 ONNX Runtime shared libraries bundled inside
/// <see cref="Android.Content.PM.ApplicationInfo.NativeLibraryDir"/> (<c>libonnxruntime.so</c> + optional companion
/// <c>.so</c>s), reads the matching bundled C API header (<c>Assets/onnxruntime/onnxruntime_c_api.h</c>), and manages
/// on-demand download, registration, and storage hygiene for ONNX audio models (<c>FilesDir/neural_models/</c>)
/// and temporary inference cache (<c>CacheDir/neural_work/</c>).
/// </summary>
public static class OnnxRuntimeInstallerService {
    const string StandardArtifactId = "onnxruntime-android";
    const string QnnArtifactId = "onnxruntime-android-qnn";
    const string BundledHeaderAssetPath = "onnxruntime/onnxruntime_c_api.h";
    const string BundledVersionAssetPath = "onnxruntime/version.txt";
    const string CustomMetaSuffix = ".meta.json";

    sealed class CustomOnnxModelMetadata {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string FileName { get; set; } = "";
        public int Task { get; set; } = (int)NeuralModelTask.StemSeparation4;
        public int ExpectedSampleRate { get; set; } = 44100;
        public int DefaultChunkSamples { get; set; } = 262144;
        public string[] OutputStemNames { get; set; } = Array.Empty<string>();
    }

    static readonly string appUserAgentVersion = ResolveAppUserAgentVersion();
    static readonly HttpClient http = CreateHttpClient();

    static string ResolveAppUserAgentVersion() {
        try {
            Assembly asm = typeof(OnnxRuntimeInstallerService).Assembly;
            string infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer)) {
                int plus = infoVer.IndexOf('+');
                string clean = (plus > 0 ? infoVer[..plus] : infoVer).Trim();
                if (!string.IsNullOrEmpty(clean)) {
                    return clean;
                }
            }
            Version v = asm.GetName().Version;
            if (v != null && (v.Major > 0 || v.Minor > 0)) {
                return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
            }
        } catch { }
        return "2.8";
    }

    static HttpClient CreateHttpClient(TimeSpan? timeout = null) {
        HttpClient client = new() { Timeout = timeout ?? TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CavernizeAndroid", appUserAgentVersion));
        return client;
    }

    public static string GetNativeLibraryDir(Context context) =>
        context?.ApplicationInfo?.NativeLibraryDir
        ?? Android.App.Application.Context?.ApplicationInfo?.NativeLibraryDir
        ?? "";

    public static string GetRuntimeDir(Context context) =>
        GetNativeLibraryDir(context);

    public static string GetModelsDir(Context context) {
        string dir = Path.Combine(context.FilesDir.AbsolutePath, "neural_models");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetTempWorkDir(Context context) {
        string dir = Path.Combine(context.CacheDir.AbsolutePath, "neural_work");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetPidScopedTempWorkDir(Context context) {
        string dir = Path.Combine(GetTempWorkDir(context), $"p{System.Environment.ProcessId}_work");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetManagedLibraryPath(Context context) {
        string dir = GetRuntimeDir(context);
        return string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, "libonnxruntime.so");
    }

    public static string GetManagedHeaderPath(Context context) =>
        BundledHeaderAssetPath;

    public static string GetManagedQnnHtpPath(Context context) {
        string dir = GetRuntimeDir(context);
        return string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, "libQnnHtp.so");
    }

    public static string ReadHeaderText(Context context) =>
        ReadAssetText(context, BundledHeaderAssetPath);

    public static string ReadBundledVersionText(Context context) =>
        ReadAssetText(context, BundledVersionAssetPath).Trim();

    public sealed class OnnxModelCatalogSnapshot {
        public static readonly OnnxModelCatalogSnapshot Empty = new(
            Array.AsReadOnly(Array.Empty<NeuralModelCatalogEntry>()),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public IReadOnlyList<NeuralModelCatalogEntry> RegisteredModels { get; }
        public IReadOnlyList<NeuralModelCatalogEntry> InstalledModels { get; }
        public HashSet<string> InstalledModelIds { get; }
        public IReadOnlyDictionary<string, string> InstalledModelPaths { get; }
        public int InstalledModelCount => InstalledModelIds.Count;

        public OnnxModelCatalogSnapshot(
            IReadOnlyList<NeuralModelCatalogEntry> registeredModels,
            HashSet<string> installedModelIds,
            IReadOnlyDictionary<string, string> installedModelPaths) {
            RegisteredModels = registeredModels ?? Array.AsReadOnly(Array.Empty<NeuralModelCatalogEntry>());
            InstalledModelIds = installedModelIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            InstalledModelPaths = installedModelPaths ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<NeuralModelCatalogEntry> installed = [];
            for (int i = 0; i < RegisteredModels.Count; i++) {
                if (InstalledModelIds.Contains(RegisteredModels[i].Id)) {
                    installed.Add(RegisteredModels[i]);
                }
            }
            InstalledModels = installed.AsReadOnly();
        }

        public bool IsInstalled(string modelId) =>
            !string.IsNullOrWhiteSpace(modelId) && InstalledModelIds.Contains(modelId);

        public string ResolvePath(string modelId) =>
            !string.IsNullOrWhiteSpace(modelId) && InstalledModelPaths.TryGetValue(modelId, out string p) ? p : "";
    }

    static readonly object cacheStateLock = new();
    static volatile int cachedRuntimeInstalled = -1; // -1 unknown, 0 false, 1 true
    static volatile int cachedInstalledModelCount = -1;
    static volatile OnnxModelCatalogSnapshot cachedCatalogSnapshot;
    static volatile Context lastKnownAppContext;
    static int cacheGeneration;
    static int prewarmInFlight;

    public static event Action ModelCatalogCacheWarmed;

    public static bool IsRuntimeInstalled(Context context) {
        if (context != null) {
            lastKnownAppContext = context.ApplicationContext ?? context;
        }
        int cached = cachedRuntimeInstalled;
        if (cached >= 0) {
            return cached == 1;
        }
        string lib = GetManagedLibraryPath(context);
        bool ok = !string.IsNullOrEmpty(lib) && File.Exists(lib) && new FileInfo(lib).Length > 100_000;
        cachedRuntimeInstalled = ok ? 1 : 0;
        return ok;
    }

    /// <summary>
    /// Returns cached ONNX Runtime install state without synchronous disk I/O.
    /// Triggers background prewarm and returns false when the cache is still cold.
    /// </summary>
    public static bool IsRuntimeInstalledCached(Context context) {
        if (context != null) {
            lastKnownAppContext = context.ApplicationContext ?? context;
        }
        int cached = cachedRuntimeInstalled;
        if (cached >= 0) {
            return cached == 1;
        }
        PrewarmStatusCacheAsync(context);
        return false;
    }

    public static int GetCachedInstalledModelCount(Context context) {
        if (context != null) {
            lastKnownAppContext = context.ApplicationContext ?? context;
        }
        int cached = cachedInstalledModelCount;
        if (cached >= 0) {
            return cached;
        }
        PrewarmStatusCacheAsync(context);
        return 0;
    }

    /// <summary>
    /// Returns the latest cached ONNX catalog &amp; install-state snapshot without performing synchronous disk I/O.
    /// If the cache is cold, triggers <see cref="PrewarmStatusCacheAsync"/> and returns curated catalog metadata immediately.
    /// </summary>
    public static OnnxModelCatalogSnapshot GetCachedCatalogSnapshot(Context context) {
        if (context != null) {
            lastKnownAppContext = context.ApplicationContext ?? context;
        }
        OnnxModelCatalogSnapshot snap = cachedCatalogSnapshot;
        if (snap != null) {
            return snap;
        }
        PrewarmStatusCacheAsync(context);
        return new OnnxModelCatalogSnapshot(
            NeuralModelCatalog.Entries,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Scans ONNX models off the UI thread and atomically refreshes the cached catalog snapshot.
    /// </summary>
    public static OnnxModelCatalogSnapshot BuildCatalogSnapshot(Context context) {
        if (context == null) {
            return OnnxModelCatalogSnapshot.Empty;
        }
        Context appCtx = context.ApplicationContext ?? context;
        int gen;
        lock (cacheStateLock) {
            lastKnownAppContext = appCtx;
            gen = cacheGeneration;
        }
        OnnxModelCatalogSnapshot snap = ScanCatalogSnapshot(appCtx);
        bool notify = false;
        lock (cacheStateLock) {
            if (cacheGeneration == gen) {
                bool changed = cachedCatalogSnapshot == null || cachedInstalledModelCount != snap.InstalledModelCount;
                cachedCatalogSnapshot = snap;
                cachedInstalledModelCount = snap.InstalledModelCount;
                notify = changed;
            }
        }
        if (notify) {
            NotifyCacheWarmed();
        }
        return snap;
    }

    public static void InvalidateModelCountCache() {
        Context appCtx;
        lock (cacheStateLock) {
            cacheGeneration++;
            cachedInstalledModelCount = -1;
            cachedCatalogSnapshot = null;
            appCtx = lastKnownAppContext;
        }
        if (appCtx != null) {
            PrewarmStatusCacheAsync(appCtx);
        }
    }

    public static void PrewarmStatusCacheAsync(Context context) {
        if (context == null) {
            return;
        }
        Context appCtx = context.ApplicationContext ?? context;
        lock (cacheStateLock) {
            lastKnownAppContext = appCtx;
            if (prewarmInFlight != 0) {
                return;
            }
            prewarmInFlight = 1;
        }
        _ = Task.Run(() => {
            while (true) {
                int gen;
                Context scanCtx;
                lock (cacheStateLock) {
                    gen = cacheGeneration;
                    scanCtx = lastKnownAppContext ?? appCtx;
                }
                bool notify = false;
                bool retry = false;
                try {
                    _ = IsRuntimeInstalled(scanCtx);
                    OnnxModelCatalogSnapshot snap = ScanCatalogSnapshot(scanCtx);
                    lock (cacheStateLock) {
                        if (cacheGeneration == gen) {
                            cachedCatalogSnapshot = snap;
                            cachedInstalledModelCount = snap.InstalledModelCount;
                            prewarmInFlight = 0;
                            notify = true;
                        } else {
                            retry = true;
                        }
                    }
                } catch {
                    lock (cacheStateLock) {
                        if (cacheGeneration != gen) {
                            retry = true;
                        } else {
                            prewarmInFlight = 0;
                        }
                    }
                }
                if (notify) {
                    NotifyCacheWarmed();
                }
                if (!retry) {
                    return;
                }
            }
        });
    }

    static OnnxModelCatalogSnapshot ScanCatalogSnapshot(Context appCtx) {
        List<NeuralModelCatalogEntry> registered = GetAllRegisteredModels(appCtx);
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < registered.Count; i++) {
            string id = registered[i].Id;
            string p = ResolveModelPath(appCtx, id);
            if (!string.IsNullOrEmpty(p)) {
                ids.Add(id);
                paths[id] = p;
            }
        }
        return new OnnxModelCatalogSnapshot(registered.AsReadOnly(), ids, paths);
    }

    static void NotifyCacheWarmed() {
        try {
            ModelCatalogCacheWarmed?.Invoke();
        } catch {
            // Listener failure must never crash background cache warm-up
        }
    }

    public static bool IsQnnAvailableOnDisk(Context context) {
        string qnn = GetManagedQnnHtpPath(context);
        return !string.IsNullOrEmpty(qnn) && File.Exists(qnn) && new FileInfo(qnn).Length > 100_000;
    }

    /// <summary>
    /// Detects Qualcomm Snapdragon SoCs where the QNN HTP NPU execution provider can accelerate inference.
    /// </summary>
    public static bool IsQualcommSnapdragonDevice() {
        try {
            string hw = (Build.Hardware ?? "").ToLowerInvariant();
            string board = (Build.Board ?? "").ToLowerInvariant();
            string soc = OperatingSystem.IsAndroidVersionAtLeast(31)
                ? (Build.SocManufacturer ?? "").ToLowerInvariant() + " " + (Build.SocModel ?? "").ToLowerInvariant()
                : "";
            return hw.Contains("qcom") || hw.Contains("snapdragon") ||
                   board.Contains("kalama") || board.Contains("pineapple") || board.Contains("taro") ||
                   board.Contains("lahaina") || board.Contains("sun") ||
                   soc.Contains("qualcomm") || soc.Contains("qti") || soc.Contains("sm8");
        } catch {
            return false;
        }
    }

    public static string GetPrimaryAndroidAbi() {
        IList<string> abis = Build.SupportedAbis;
        if (abis != null && abis.Count > 0) {
            if (abis.Any(a => a.Equals("arm64-v8a", StringComparison.OrdinalIgnoreCase))) {
                return "arm64-v8a";
            }
            if (abis.Any(a => a.Equals("x86_64", StringComparison.OrdinalIgnoreCase))) {
                return "x86_64";
            }
            if (abis.Any(a => a.Equals("armeabi-v7a", StringComparison.OrdinalIgnoreCase))) {
                return "armeabi-v7a";
            }
        }
        return "arm64-v8a";
    }

    public static Task<OnnxRuntimeStatusResult> CheckStatusAsync(
        Context context,
        AppSettingsStore store,
        bool preferQnn = false,
        CancellationToken token = default) {
        token.ThrowIfCancellationRequested();
        CleanupLegacyRuntimeDir(context);

        bool installed = IsRuntimeInstalled(context);
        bool qnnOnDisk = IsQnnAvailableOnDisk(context);
        bool isQcom = IsQualcommSnapdragonDevice();
        string bundledVer = ReadBundledVersionText(context);
        string installedVer = !string.IsNullOrWhiteSpace(bundledVer)
            ? bundledVer
            : (store?.InstalledOnnxRuntimeVersion ?? "");
        if (installed && store != null) {
            if (!string.IsNullOrWhiteSpace(installedVer)) {
                store.InstalledOnnxRuntimeVersion = installedVer;
            }
            store.OnnxRuntimeQnnInstalled = qnnOnDisk;
        }

        string headerText = ReadHeaderText(context);
        return Task.FromResult(new OnnxRuntimeStatusResult {
            IsInstalled = installed,
            LocalLibPath = installed ? GetManagedLibraryPath(context) : "",
            HeaderPath = !string.IsNullOrWhiteSpace(headerText) ? BundledHeaderAssetPath : "",
            InstalledVersion = installedVer,
            RemoteVersion = installedVer,
            IsUpdateAvailable = false,
            IsQnnPackageInstalled = qnnOnDisk,
            IsQualcommDevice = isQcom,
            DownloadUrl = "",
            ArtifactId = (preferQnn && qnnOnDisk) ? QnnArtifactId : StandardArtifactId
        });
    }

    public static Task<string> DownloadAndInstallRuntimeAsync(
        Context context,
        AppSettingsStore store,
        OnnxRuntimeStatusResult status,
        bool preferQnn,
        Action<double, string> onProgress,
        CancellationToken token = default) {
        token.ThrowIfCancellationRequested();
        CleanupLegacyRuntimeDir(context);

        if (IsRuntimeInstalled(context)) {
            string ver = ReadBundledVersionText(context);
            if (store != null) {
                if (!string.IsNullOrWhiteSpace(ver)) {
                    store.InstalledOnnxRuntimeVersion = ver;
                }
                store.OnnxRuntimeQnnInstalled = IsQnnAvailableOnDisk(context);
            }
            onProgress?.Invoke(1.0, string.IsNullOrEmpty(ver) ? "ONNX Runtime Ready" : $"ONNX Runtime v{ver} Ready");
            return Task.FromResult(GetManagedLibraryPath(context));
        }

        throw new PlatformNotSupportedException(
            "ONNX Runtime is bundled inside APK NativeLibraryDir (W^X enforced on Android 10+). Runtime native library downloads to FilesDir/bin are disabled.");
    }

    /// <summary>
    /// Returns all registered ONNX models: the curated <see cref="NeuralModelCatalog"/> plus any user-imported
    /// standalone custom <c>.onnx</c> checkpoints in <c>FilesDir/neural_models/</c>.
    /// </summary>
    public static List<NeuralModelCatalogEntry> GetAllRegisteredModels(Context context) {
        List<NeuralModelCatalogEntry> result = new(NeuralModelCatalog.Entries.Count + 4);
        HashSet<string> curatedFileNames = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < NeuralModelCatalog.Entries.Count; i++) {
            NeuralModelCatalogEntry entry = NeuralModelCatalog.Entries[i];
            result.Add(entry);
            curatedFileNames.Add(entry.FileName);
            seenIds.Add(entry.Id);
        }

        if (context == null) {
            return result;
        }

        try {
            string modelsDir = GetModelsDir(context);
            foreach (string onnxPath in Directory.GetFiles(modelsDir, "*.onnx")) {
                string fileName = Path.GetFileName(onnxPath);
                if (string.IsNullOrEmpty(fileName) || curatedFileNames.Contains(fileName)) {
                    continue;
                }
                FileInfo fi = new(onnxPath);
                if (fi.Length <= 1024) {
                    continue;
                }
                NeuralModelCatalogEntry custom = LoadCustomEntry(onnxPath, fi.Length);
                if (custom != null && seenIds.Add(custom.Id)) {
                    result.Add(custom);
                }
            }
        } catch (Exception ex) {
            AppLogger.Warn($"Custom ONNX model scan warning: {ex.Message}");
        }

        return result;
    }

    /// <summary>Returns all currently installed models (curated catalog + standalone custom <c>.onnx</c>).</summary>
    public static List<NeuralModelCatalogEntry> GetInstalledModelEntries(Context context) {
        List<NeuralModelCatalogEntry> installed = [];
        if (context == null) {
            return installed;
        }
        List<NeuralModelCatalogEntry> all = GetAllRegisteredModels(context);
        for (int i = 0; i < all.Count; i++) {
            if (!string.IsNullOrEmpty(ResolveModelPath(context, all[i].Id))) {
                installed.Add(all[i]);
            }
        }
        return installed;
    }

    /// <summary>Resolves the local path of a curated or custom ONNX model if installed on disk.</summary>
    public static string ResolveModelPath(Context context, string modelId) {
        if (context == null || string.IsNullOrWhiteSpace(modelId)) {
            return "";
        }
        string modelsDir = GetModelsDir(context);
        NeuralModelCatalogEntry entry = NeuralModelCatalog.FindById(modelId);
        if (entry != null) {
            string curatedPath = Path.Combine(modelsDir, entry.FileName);
            return File.Exists(curatedPath) && new FileInfo(curatedPath).Length > 1024 ? curatedPath : "";
        }

        string directName = modelId.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
            ? SanitizeId(modelId)
            : $"{SanitizeId(modelId)}.onnx";
        string directPath = Path.Combine(modelsDir, directName);
        if (File.Exists(directPath) && new FileInfo(directPath).Length > 1024) {
            return directPath;
        }

        // Fallback: check custom .meta.json sidecars whose Id matches modelId
        try {
            foreach (string metaPath in Directory.GetFiles(modelsDir, "*" + CustomMetaSuffix)) {
                CustomOnnxModelMetadata meta = ReadCustomMeta(metaPath);
                if (meta != null && string.Equals(meta.Id, modelId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(meta.FileName)) {
                    string p = Path.Combine(modelsDir, meta.FileName);
                    if (File.Exists(p) && new FileInfo(p).Length > 1024) {
                        return p;
                    }
                }
            }
        } catch { }

        return "";
    }

    public static bool IsModelInstalled(Context context, string modelId) =>
        !string.IsNullOrEmpty(ResolveModelPath(context, modelId));

    /// <summary>Returns the IDs of all installed ONNX models on disk, including both curated catalog entries and custom imported checkpoints.</summary>
    public static List<string> GetInstalledModelIds(Context context) {
        List<string> ids = [];
        if (context == null) {
            return ids;
        }
        List<NeuralModelCatalogEntry> installed = GetInstalledModelEntries(context);
        for (int i = 0; i < installed.Count; i++) {
            ids.Add(installed[i].Id);
        }
        return ids;
    }

    public static async Task<string> DownloadModelAsync(
        Context context,
        NeuralModelCatalogEntry entry,
        Action<double, string> onProgress,
        CancellationToken token = default) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);

        List<string> candidateUrls = [];
        if (!string.IsNullOrWhiteSpace(entry.DownloadUrl)) {
            candidateUrls.Add(entry.DownloadUrl.Trim());
        }
        if (entry.FallbackDownloadUrls != null) {
            for (int i = 0; i < entry.FallbackDownloadUrls.Length; i++) {
                string fb = entry.FallbackDownloadUrls[i]?.Trim();
                if (!string.IsNullOrWhiteSpace(fb) && !candidateUrls.Exists(u => string.Equals(u, fb, StringComparison.OrdinalIgnoreCase))) {
                    candidateUrls.Add(fb);
                }
            }
        }
        if (candidateUrls.Count == 0) {
            throw new InvalidOperationException(
                string.Format(AndroidStrings.Active["NeuralModelDownloadFallbackErr"], entry.DisplayName, entry.DownloadUrl ?? ""));
        }

        string destPath = Path.Combine(GetModelsDir(context), entry.FileName);
        string partPath = destPath + ".part";
        Exception lastError = null;

        using HttpClient dlClient = CreateHttpClient(TimeSpan.FromMinutes(15));
        for (int u = 0; u < candidateUrls.Count; u++) {
            token.ThrowIfCancellationRequested();
            string url = candidateUrls[u];
            try {
                if (File.Exists(partPath)) {
                    File.Delete(partPath);
                }
                using HttpResponseMessage resp = await dlClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
                    mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase)) {
                    throw new InvalidDataException($"Unexpected content type '{mediaType}' instead of binary ONNX model.");
                }

                long totalBytes = resp.Content.Headers.ContentLength ?? (long)Math.Round(entry.ApproxSizeMb * 1024.0 * 1024.0);
                long received = 0;
                bool inspectedMagic = false;
                await using (Stream netStream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (FileStream outStream = File.Create(partPath)) {
                    byte[] buf = new byte[131072];
                    long nextUi = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buf, token).ConfigureAwait(false)) > 0) {
                        if (!inspectedMagic) {
                            inspectedMagic = true;
                            int firstNonWs = 0;
                            while (firstNonWs < read && buf[firstNonWs] <= (byte)' ') {
                                firstNonWs++;
                            }
                            if (firstNonWs < read && (buf[firstNonWs] == (byte)'<' || buf[firstNonWs] == (byte)'{')) {
                                throw new InvalidDataException("Mirror returned HTML/JSON error payload instead of binary ONNX weights.");
                            }
                        }
                        await outStream.WriteAsync(buf.AsMemory(0, read), token).ConfigureAwait(false);
                        received += read;
                        if (received >= nextUi || (totalBytes > 0 && received >= totalBytes)) {
                            double frac = totalBytes > 0 ? Math.Clamp(received / (double)totalBytes, 0, 0.99) : 0.4;
                            double rxMb = received / (1024.0 * 1024.0);
                            double totMb = totalBytes / (1024.0 * 1024.0);
                            string msg = totalBytes > 0
                                ? $"{entry.DisplayName}: {rxMb:0.0} / {totMb:0.0} MB ({frac:0%})"
                                : $"{entry.DisplayName}: {rxMb:0.0} MB";
                            onProgress?.Invoke(frac, msg);
                            nextUi = received + 262_144;
                        }
                    }
                }

                if (received < 65536) {
                    throw new InvalidDataException($"Downloaded ONNX file is too small ({received} bytes); mirror may have returned an error page.");
                }

                if (File.Exists(destPath)) {
                    File.Delete(destPath);
                }
                File.Move(partPath, destPath);
                InvalidateModelCountCache();
                AppLogger.Info($"Downloaded neural model '{entry.Id}' from mirror #{u + 1} to {destPath}");
                onProgress?.Invoke(1.0, $"{entry.DisplayName} Ready");
                return destPath;
            } catch (System.OperationCanceledException) {
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                throw;
            } catch (Exception ex) {
                lastError = ex;
                AppLogger.Warn($"Neural model '{entry.Id}' mirror #{u + 1} failed ({url}): {ex.Message}");
                try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            }
        }

        string friendly = string.Format(AndroidStrings.Active["NeuralModelDownloadFallbackErr"], entry.DisplayName, entry.DownloadUrl ?? "");
        throw new InvalidOperationException(
            lastError != null ? $"{friendly}\n\n({lastError.Message})" : friendly,
            lastError);
    }

    /// <summary>
    /// Imports a user-supplied local <c>.onnx</c> checkpoint into managed storage either into an existing curated
    /// catalog slot (<paramref name="targetModelId"/> matches a catalog entry) or as a first-class standalone
    /// custom model with a persistent <c>.meta.json</c> descriptor so the Slot 7A orchestrator can use it.
    /// </summary>
    public static NeuralModelCatalogEntry ImportCustomOnnxModel(
        Context context,
        string sourceFilePath,
        string targetModelId,
        NeuralModelTask? customTask = null,
        string customDisplayName = null,
        int expectedSampleRate = 44100) {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrEmpty(sourceFilePath) || !File.Exists(sourceFilePath)) {
            throw new FileNotFoundException("ONNX model file not found.", sourceFilePath);
        }
        long srcLen = new FileInfo(sourceFilePath).Length;
        if (srcLen < 64) {
            throw new InvalidDataException($"ONNX model file is too small ({srcLen} bytes) or corrupted.");
        }
        using (FileStream probeFs = File.OpenRead(sourceFilePath)) {
            byte[] head = new byte[Math.Min(64, (int)srcLen)];
            int nRead = probeFs.Read(head, 0, head.Length);
            int firstNonWs = 0;
            while (firstNonWs < nRead && head[firstNonWs] <= (byte)' ') {
                firstNonWs++;
            }
            if (firstNonWs < nRead && (head[firstNonWs] == (byte)'<' || head[firstNonWs] == (byte)'{')) {
                throw new InvalidDataException("Selected file appears to be HTML/JSON text rather than a binary ONNX model.");
            }
        }

        string modelsDir = GetModelsDir(context);
        NeuralModelCatalogEntry catalogEntry = !string.IsNullOrWhiteSpace(targetModelId)
            ? NeuralModelCatalog.FindById(targetModelId)
            : null;
        if (catalogEntry != null) {
            string destPath = Path.Combine(modelsDir, catalogEntry.FileName);
            File.Copy(sourceFilePath, destPath, overwrite: true);
            InvalidateModelCountCache();
            AppLogger.Info($"Imported local ONNX model '{Path.GetFileName(sourceFilePath)}' into catalog slot '{catalogEntry.Id}'");
            return catalogEntry;
        }

        string rawBaseName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string safeId = !string.IsNullOrWhiteSpace(targetModelId)
            ? SanitizeId(targetModelId)
            : $"custom_{SanitizeId(rawBaseName)}";
        if (string.IsNullOrWhiteSpace(safeId)) {
            safeId = $"custom_{DateTime.UtcNow:yyyyMMddHHmmss}";
        }
        // Avoid colliding with any curated catalog ID or filename
        if (NeuralModelCatalog.FindById(safeId) != null) {
            safeId = "custom_" + safeId;
        }

        string destFileName = safeId.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ? safeId : $"{safeId}.onnx";
        string customDestPath = Path.Combine(modelsDir, destFileName);
        File.Copy(sourceFilePath, customDestPath, overwrite: true);

        NeuralModelTask task = customTask ?? InferTaskFromFileName(rawBaseName);
        int sr = expectedSampleRate >= 8000 ? expectedSampleRate : 44100;
        string displayName = !string.IsNullOrWhiteSpace(customDisplayName)
            ? customDisplayName.Trim()
            : rawBaseName.Replace('_', ' ').Trim();
        if (string.IsNullOrEmpty(displayName)) {
            displayName = safeId;
        }

        IReadOnlyList<string> defaultStems = NeuralModelCatalog.GetDefaultOutputStemNames(task);
        CustomOnnxModelMetadata meta = new() {
            Id = safeId,
            DisplayName = displayName,
            FileName = destFileName,
            Task = (int)task,
            ExpectedSampleRate = sr,
            DefaultChunkSamples = task == NeuralModelTask.CodecRestoreApollo || task == NeuralModelTask.BandwidthExtension ? 131072 : 262144,
            OutputStemNames = defaultStems.ToArray()
        };
        string metaPath = customDestPath + CustomMetaSuffix;
        File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        InvalidateModelCountCache();

        long fileBytes = new FileInfo(customDestPath).Length;
        AppLogger.Info($"Registered custom ONNX model '{safeId}' (Task={task}, SR={sr} Hz, {fileBytes / (1024.0 * 1024.0):0.0} MB)");
        return NeuralModelCatalog.CreateCustomEntry(
            safeId,
            displayName,
            task,
            destFileName,
            sr,
            meta.DefaultChunkSamples,
            meta.OutputStemNames,
            fileBytes / (1024f * 1024f));
    }

    public static bool DeleteModel(Context context, string modelId) {
        string path = ResolveModelPath(context, modelId);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
            return false;
        }
        File.Delete(path);
        string metaPath = path + CustomMetaSuffix;
        try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch { }
        InvalidateModelCountCache();
        return true;
    }

    public static long GetModelsAndRuntimeSizeBytes(Context context) {
        if (context == null) {
            return 0;
        }
        long runtimeBytes = 0;
        try {
            string libPath = GetManagedLibraryPath(context);
            if (!string.IsNullOrEmpty(libPath) && File.Exists(libPath)) {
                runtimeBytes = new FileInfo(libPath).Length;
            }
        } catch { }
        return runtimeBytes + SumDirBytes(GetModelsDir(context)) + SumDirBytes(GetTempWorkDir(context));
    }

    public static void CleanupTempCache(Context context) {
        if (context == null) {
            return;
        }
        try {
            string dir = Path.Combine(context.CacheDir.AbsolutePath, "neural_work");
            if (Directory.Exists(dir)) {
                DateTime nowUtc = DateTime.UtcNow;
                foreach (string f in Directory.GetFiles(dir)) {
                    try {
                        if (nowUtc - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(10)) {
                            File.Delete(f);
                        }
                    } catch { }
                }
                foreach (string sub in Directory.GetDirectories(dir)) {
                    if (IsOtherLivePidWorkDir(Path.GetFileName(sub))) {
                        continue;
                    }
                    try { Directory.Delete(sub, true); } catch { }
                }
            }
        } catch {
            // Best-effort cleanup
        }
    }

    static bool IsOtherLivePidWorkDir(string dirName) {
        if (string.IsNullOrEmpty(dirName) || !dirName.StartsWith("p", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }
        int sep = dirName.IndexOf('_');
        if (sep <= 1) {
            return false;
        }
        if (!int.TryParse(
                dirName.AsSpan(1, sep - 1),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out int otherPid) ||
            otherPid <= 0 ||
            otherPid == System.Environment.ProcessId) {
            return false;
        }
        try {
            return Directory.Exists($"/proc/{otherPid}");
        } catch {
            return false;
        }
    }

    public static void ClearAllModelsAndCache(Context context) {
        CleanupTempCache(context);
        if (context == null) {
            return;
        }
        try {
            string dir = GetModelsDir(context);
            if (Directory.Exists(dir)) {
                foreach (string f in Directory.GetFiles(dir)) {
                    try { File.Delete(f); } catch { }
                }
            }
        } catch {
            // Best-effort cleanup
        } finally {
            InvalidateModelCountCache();
        }
    }

    static NeuralModelCatalogEntry LoadCustomEntry(string onnxPath, long fileBytes) {
        string fileName = Path.GetFileName(onnxPath);
        string metaPath = onnxPath + CustomMetaSuffix;
        CustomOnnxModelMetadata meta = ReadCustomMeta(metaPath);
        if (meta != null && !string.IsNullOrWhiteSpace(meta.Id)) {
            NeuralModelTask task = Enum.IsDefined(typeof(NeuralModelTask), meta.Task)
                ? (NeuralModelTask)meta.Task
                : InferTaskFromFileName(fileName);
            int sr = meta.ExpectedSampleRate >= 8000 ? meta.ExpectedSampleRate : 44100;
            IReadOnlyList<string> stems = meta.OutputStemNames != null && meta.OutputStemNames.Length > 0
                ? meta.OutputStemNames
                : NeuralModelCatalog.GetDefaultOutputStemNames(task);
            return NeuralModelCatalog.CreateCustomEntry(
                meta.Id,
                string.IsNullOrWhiteSpace(meta.DisplayName) ? Path.GetFileNameWithoutExtension(fileName) : meta.DisplayName,
                task,
                fileName,
                sr,
                meta.DefaultChunkSamples > 0 ? meta.DefaultChunkSamples : 131072,
                stems.ToArray(),
                fileBytes / (1024f * 1024f));
        }

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        NeuralModelTask inferred = InferTaskFromFileName(baseName);
        return NeuralModelCatalog.CreateCustomEntry(
            SanitizeId(baseName),
            baseName.Replace('_', ' '),
            inferred,
            fileName,
            expectedSampleRate: 44100,
            outputStemNames: NeuralModelCatalog.GetDefaultOutputStemNames(inferred),
            approxSizeMb: fileBytes / (1024f * 1024f));
    }

    static CustomOnnxModelMetadata ReadCustomMeta(string metaPath) {
        try {
            if (!File.Exists(metaPath)) {
                return null;
            }
            return JsonSerializer.Deserialize<CustomOnnxModelMetadata>(File.ReadAllText(metaPath));
        } catch {
            return null;
        }
    }

    static NeuralModelTask InferTaskFromFileName(string name) {
        string lower = (name ?? "").ToLowerInvariant();
        if (lower.Contains("karaoke") || lower.Contains("kara_") || lower.Contains("lead_back") || lower.Contains("backing")) {
            return NeuralModelTask.KaraokeLeadBacking;
        }
        if (lower.Contains("dereverb") || lower.Contains("echo") || lower.Contains("reverb")) {
            return NeuralModelTask.Dereverb;
        }
        if (lower.Contains("debleed") || lower.Contains("denoise") || lower.Contains("bleed") || lower.Contains("crowd")) {
            return NeuralModelTask.DebleedDenoise;
        }
        if (lower.Contains("apollo") || lower.Contains("restore")) {
            return NeuralModelTask.CodecRestoreApollo;
        }
        if (lower.Contains("bwe") || lower.Contains("flashsr") || lower.Contains("bandwidth") || lower.Contains("superres")) {
            return NeuralModelTask.BandwidthExtension;
        }
        if (lower.Contains("6stem") || lower.Contains("6s") || lower.Contains("6_stem") || lower.Contains("htdemucs_6")) {
            return NeuralModelTask.StemSeparation6;
        }
        if (lower.Contains("vocal") || lower.Contains("viperx") || lower.Contains("kim_vocal")) {
            return NeuralModelTask.VocalSeparation;
        }
        return NeuralModelTask.StemSeparation4;
    }

    static void CleanupLegacyRuntimeDir(Context context) {
        try {
            string filesDir = context?.FilesDir?.AbsolutePath;
            if (string.IsNullOrEmpty(filesDir)) {
                return;
            }
            string legacyOrtDir = Path.Combine(filesDir, "bin", "onnxruntime");
            if (Directory.Exists(legacyOrtDir)) {
                Directory.Delete(legacyOrtDir, recursive: true);
            }
        } catch {
            // Best-effort legacy cleanup
        }
    }

    static string ReadAssetText(Context context, string assetPath) {
        try {
            var assets = context?.Assets ?? Android.App.Application.Context?.Assets;
            if (assets == null) {
                return "";
            }
            using Stream s = assets.Open(assetPath);
            using StreamReader sr = new(s);
            return sr.ReadToEnd();
        } catch {
            return "";
        }
    }

    static long SumDirBytes(string dir) {
        try {
            if (!Directory.Exists(dir)) {
                return 0;
            }
            long total = 0;
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return total;
        } catch {
            return 0;
        }
    }

    static string SanitizeId(string id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return "";
        }
        string clean = id;
        foreach (char c in Path.GetInvalidFileNameChars()) {
            clean = clean.Replace(c, '_');
        }
        clean = clean.Replace('/', '_').Replace('\\', '_').Replace(' ', '_').Trim();
        while (clean.Contains("..", StringComparison.Ordinal)) {
            clean = clean.Replace("..", "_", StringComparison.Ordinal);
        }
        return clean.Trim('.');
    }
}
