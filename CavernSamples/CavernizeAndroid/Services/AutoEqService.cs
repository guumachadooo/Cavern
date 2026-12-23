using System.IO.Compression;
using System.Net.Http;
using System.Text;

using Android.Content;

using Cavern.Filters;

using Cavernize.Logic.DspRouting;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;

using Path = System.IO.Path;

namespace CavernizeAndroid.Services;

/// <summary>
/// Manages the official offline-bundled &amp; 8,850-model searchable <c>jaakkopasanen/AutoEq</c> (MIT) headphone database,
/// persistent local cache for on-demand downloads, custom Equalizer APO / Wavelet imports, smart Bluetooth/USB
/// device-name matching, and Slot 6A wiring with automatic Zero Double-EQ Guard.
/// </summary>
public static class AutoEqService {
    public const string CustomProfileId = "custom_autoeq";

    const string BundledAssetPath = "autoeq/bundled_profiles.aeqz";
    const string CatalogAssetPath = "autoeq/catalog_index.aeqz";
    const string LicenseAssetPath = "autoeq/LICENSES.txt";
    const string AutoEqRawBaseUrl = "https://raw.githubusercontent.com/jaakkopasanen/AutoEq/master/results/";

    static readonly object loadLock = new();
    static readonly HttpClient httpClient = CreateHttpClient();
    static AutoEqCatalog catalog;
    static IReadOnlyList<AutoEqHeadphoneProfile> bundledList;
    static volatile bool assetsLoaded;

    /// <summary>True once the bundled and 8,850-model AutoEq databases have finished warming up off-UI.</summary>
    public static bool IsLoaded => assetsLoaded;

    /// <summary>Non-blocking count of indexed AutoEq headphone models (falls back to 8,850 until warmup completes).</summary>
    public static int CachedCatalogCount => catalog?.Count ?? 8850;

    static HttpClient CreateHttpClient() {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CavernizeAndroid-AutoEq/3.0");
        return client;
    }

    /// <summary>
    /// Ensures both the offline bundled profiles (127 popular models) and the full 8,850-model AutoEq catalog index
    /// are loaded into memory. Safe to call repeatedly from any thread.
    /// </summary>
    public static void EnsureLoaded(Context ctx) {
        if (assetsLoaded || ctx == null) {
            return;
        }
        lock (loadLock) {
            if (assetsLoaded) {
                return;
            }
            IReadOnlyList<AutoEqHeadphoneProfile> bundled = LoadBundledProfilesLocked(ctx);
            IReadOnlyList<AutoEqCatalogEntry> entries = LoadCatalogIndexLocked(ctx);
            bundledList = bundled;
            catalog = new AutoEqCatalog(entries, bundled);
            assetsLoaded = true;
            AppLogger.Info($"AutoEq database ready: {bundledList.Count} offline bundled profiles, {catalog.Count} total catalog models.");
        }
    }

    /// <summary>
    /// Total number of searchable official AutoEq headphone/IEM models in the embedded catalog index.
    /// </summary>
    public static int GetTotalCatalogCount(Context ctx) {
        EnsureLoaded(ctx);
        return catalog?.Count ?? 0;
    }

    /// <summary>
    /// Returns all bundled offline popular headphone/IEM profiles sorted alphabetically.
    /// </summary>
    public static IReadOnlyList<AutoEqHeadphoneProfile> GetBundledProfiles(Context ctx) {
        EnsureLoaded(ctx);
        return bundledList ?? Array.Empty<AutoEqHeadphoneProfile>();
    }

    /// <summary>
    /// Searches all 8,850+ official AutoEq models using multi-token fuzzy matching, preferring bundled offline
    /// profiles and top laboratory measurement rigs (oratory1990 &gt; B&amp;K 5128/GRAS &gt; 711 &gt; Rtings).
    /// </summary>
    public static List<AutoEqCatalogEntry> SearchCatalog(Context ctx, string query, int maxResults = 60) {
        EnsureLoaded(ctx);
        if (catalog == null || catalog.Count == 0) {
            return [];
        }
        bool emptyQuery = string.IsNullOrWhiteSpace(query);
        return [.. catalog.Search(query, bundledOnly: emptyQuery, maxResults: maxResults)];
    }

    /// <summary>
    /// Attempts high-confidence automatic matching of an Android Bluetooth/USB <c>AudioDeviceInfo.ProductName</c>
    /// (e.g. "Galaxy Buds2 Pro (A4B1)", "WH-1000XM5", "AirPods Pro", "HD 650") to an official AutoEq catalog entry.
    /// Returns null for generic device labels ("Bluetooth", "USB-C DAC", "Speaker") to prevent false matches.
    /// </summary>
    public static AutoEqCatalogEntry MatchDeviceName(Context ctx, string productName) {
        EnsureLoaded(ctx);
        return catalog?.MatchDeviceName(productName);
    }

    /// <summary>
    /// Synchronously resolves a profile if it is bundled offline, custom local, or already cached on disk.
    /// Returns null if an online download is required (call <see cref="ResolveProfileAsync"/> in that case).
    /// </summary>
    public static AutoEqHeadphoneProfile TryResolveOffline(Context ctx, AppSettingsStore store, string profileId) {
        if (string.IsNullOrWhiteSpace(profileId)) {
            return null;
        }
        EnsureLoaded(ctx);

        if (string.Equals(profileId, CustomProfileId, StringComparison.OrdinalIgnoreCase)) {
            if (store != null && !string.IsNullOrEmpty(store.AutoEqCustomPath) && File.Exists(store.AutoEqCustomPath)) {
                return ParseCustomFile(store.AutoEqCustomPath);
            }
            return null;
        }

        AutoEqHeadphoneProfile bundled = catalog?.TryGetBundledProfile(profileId);
        if (bundled != null) {
            return bundled;
        }

        // Check persistent local cache for previously downloaded AutoEq catalog profiles
        string cacheFile = GetCacheFilePath(ctx, profileId);
        AutoEqCatalogEntry entry = catalog?.FindById(profileId);
        if (!string.IsNullOrEmpty(cacheFile) && File.Exists(cacheFile) && entry != null) {
            try {
                string txt = File.ReadAllText(cacheFile, Encoding.UTF8);
                return BuildProfileFromText(entry, txt, isBundled: false);
            } catch (Exception ex) {
                AppLogger.Warn($"Failed reading cached AutoEq '{profileId}': {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves any of the 8,850+ AutoEq profiles: returns instantly if bundled offline or cached,
    /// otherwise fetches the official <c>ParametricEQ.txt</c> from <c>jaakkopasanen/AutoEq</c> and caches it locally.
    /// </summary>
    public static async Task<AutoEqHeadphoneProfile> ResolveProfileAsync(
        Context ctx,
        AppSettingsStore store,
        string profileId,
        CancellationToken ct = default) {
        AutoEqHeadphoneProfile offline = TryResolveOffline(ctx, store, profileId);
        if (offline != null) {
            return offline;
        }

        EnsureLoaded(ctx);
        AutoEqCatalogEntry entry = catalog?.FindById(profileId);
        if (entry == null) {
            return null;
        }

        string decodedRel = Uri.UnescapeDataString(entry.RemoteRelativePath);
        int slash = decodedRel.LastIndexOf('/');
        string leafName = slash >= 0 ? decodedRel.Substring(slash + 1) : decodedRel;
        string url = AutoEqRawBaseUrl + entry.RemoteRelativePath + "/" + Uri.EscapeDataString(leafName + " ParametricEQ.txt");

        using HttpResponseMessage resp = await httpClient.GetAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        AutoEqHeadphoneProfile profile = BuildProfileFromText(entry, txt, isBundled: false);
        if (profile == null || profile.Bands.Length == 0) {
            throw new InvalidDataException($"No parametric EQ bands parsed for '{entry.Name}'.");
        }

        try {
            string cachePath = GetCacheFilePath(ctx, profileId);
            if (!string.IsNullOrEmpty(cachePath)) {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                await File.WriteAllTextAsync(cachePath, txt, Encoding.UTF8, ct).ConfigureAwait(false);
            }
        } catch (Exception ex) {
            AppLogger.Warn($"Could not cache AutoEq file for '{profileId}': {ex.Message}");
        }

        return profile;
    }

    /// <summary>
    /// Imports a user-selected Equalizer APO, AutoEq, oratory1990, or Wavelet <c>.txt</c> file into private storage.
    /// </summary>
    public static bool ImportCustomEqFile(
        Context ctx,
        AppSettingsStore store,
        string sourcePath,
        out AutoEqHeadphoneProfile profile,
        out string errorMessage) {
        profile = null;
        errorMessage = null;
        try {
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath)) {
                errorMessage = AndroidStrings.Active["AutoEqFileNotFound"];
                return false;
            }
            string text = File.ReadAllText(sourcePath, Encoding.UTF8);
            ParsedParametricEq parsed = ParametricEqualizer.ParseEqualizerApo(text);
            if (parsed.Bands == null || parsed.Bands.Length == 0) {
                errorMessage = AndroidStrings.Active["AutoEqNoValidFilters"];
                return false;
            }

            string customDir = Path.Combine(ctx.FilesDir.AbsolutePath, "custom_autoeq");
            Directory.CreateDirectory(customDir);
            string fileName = Path.GetFileName(sourcePath);
            if (string.IsNullOrWhiteSpace(fileName)) {
                fileName = "custom_autoeq.txt";
            }
            string destPath = Path.Combine(customDir, fileName);
            if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase)) {
                File.Copy(sourcePath, destPath, overwrite: true);
            }

            store.AutoEqCustomPath = destPath;
            store.AutoEqProfileId = CustomProfileId;
            store.AutoEqProfileName = Path.GetFileNameWithoutExtension(fileName);
            store.AutoEqEnabled = true;

            profile = ParseCustomFile(destPath);
            AppLogger.Info($"Imported custom AutoEq/APO file '{destPath}' ({profile.Bands.Length} bands, preamp={profile.ExplicitPreampDb:0.0} dB).");
            return true;
        } catch (Exception ex) {
            AppLogger.Error("AutoEqService.ImportCustomEqFile", ex);
            errorMessage = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Applies the saved AutoEq profile, neutral target curve, and automatic Zero Double-EQ Guard to
    /// <see cref="RealtimePlayerEngine.AutoEqStage"/> and mirrors state into Slot 3 (<see cref="SpatialSceneHub"/>).
    /// </summary>
    public static void ApplySavedToEngine(Context ctx, AppSettingsStore store, RealtimePlayerEngine engine) {
        if (ctx == null || store == null || engine == null) {
            return;
        }
        AutoEqHeadphoneProfile profile = store.AutoEqEnabled
            ? TryResolveOffline(ctx, store, store.AutoEqProfileId)
            : null;
        ApplyProfileToEngine(store, engine, profile);
    }

    /// <summary>
    /// Applies a resolved <see cref="AutoEqHeadphoneProfile"/> (or null to bypass) to Slot 6A with exact
    /// Zero Double-EQ Guard synchronization against the active binaural HRIR profile.
    /// </summary>
    public static void ApplyProfileToEngine(AppSettingsStore store, RealtimePlayerEngine engine, AutoEqHeadphoneProfile profile) {
        if (store == null || engine == null) {
            return;
        }

        BinauralCompensationMode compMode = BinauralProfileService.GetActiveCompensationMode(store);
        AutoEqNeutralTarget target = (AutoEqNeutralTarget)Math.Clamp(
            store.AutoEqTargetIndex,
            (int)AutoEqNeutralTarget.DiffuseFieldNeutral,
            (int)AutoEqNeutralTarget.NativeAutoEqProfile);

        bool shouldEnable = store.AutoEqEnabled && profile != null && profile.Bands != null && profile.Bands.Length > 0;
        engine.RequestSmoothTransition();
        if (shouldEnable) {
            engine.AutoEqStage.ApplyConfiguration(profile, target, compMode, store.AutoEqDoubleEqGuard);
            engine.AutoEqStage.UserEnabled = true;
            engine.SceneHub.ActiveAutoEqProfileId = profile.Id;
            engine.SceneHub.ActiveAutoEqProfileName = profile.Name;
            AppLogger.Info(
                $"Slot 6A AutoEq active: '{profile.Name}' (target={target}, hrirMode={compMode}, " +
                $"guard={engine.AutoEqStage.DoubleEqGuardActive}, sections={engine.AutoEqStage.ActiveSectionCount}, " +
                $"preamp={engine.AutoEqStage.EffectivePreampDb:0.00} dB)");
        } else {
            engine.AutoEqStage.UserEnabled = false;
            engine.AutoEqStage.ClearProfile();
            engine.SceneHub.ActiveAutoEqProfileId = string.Empty;
            engine.SceneHub.ActiveAutoEqProfileName = string.Empty;
        }
        engine.SceneHub.ActiveBinauralCompensationMode = compMode;
    }

    /// <summary>
    /// Immediately updates the Zero Double-EQ Guard in Slot 6A whenever the user switches Binaural HRIR / BRIR / Direct 2.0.
    /// </summary>
    public static void SyncBinauralModeToEngine(AppSettingsStore store, RealtimePlayerEngine engine) {
        if (store == null || engine == null) {
            return;
        }
        BinauralCompensationMode compMode = BinauralProfileService.GetActiveCompensationMode(store);
        engine.SceneHub.ActiveBinauralCompensationMode = compMode;
        engine.AutoEqStage.UpdateBinauralMode(compMode);
    }

    /// <summary>
    /// Reads official MIT license attribution for <c>jaakkopasanen/AutoEq</c> from bundled assets.
    /// </summary>
    public static string ReadLicenseCredits(Context ctx) {
        try {
            using Stream s = ctx.Assets.Open(LicenseAssetPath);
            using StreamReader sr = new(s, Encoding.UTF8);
            return sr.ReadToEnd();
        } catch {
            return "AutoEq Headphone Equalization Database — Jaakko Pasanen (MIT License)\n" +
                   "Measurement Contributors: oratory1990, crinacle, Rtings, Innerfidelity, Super Review.";
        }
    }

    static IReadOnlyList<AutoEqHeadphoneProfile> LoadBundledProfilesLocked(Context ctx) {
        try {
            using Stream raw = ctx.Assets.Open(BundledAssetPath);
            using GZipStream gz = new(raw, CompressionMode.Decompress);
            return AutoEqCatalog.ParseBundledProfilesJson(gz);
        } catch (Exception ex) {
            AppLogger.Error("AutoEqService.LoadBundledProfiles", ex);
            return Array.Empty<AutoEqHeadphoneProfile>();
        }
    }

    static IReadOnlyList<AutoEqCatalogEntry> LoadCatalogIndexLocked(Context ctx) {
        try {
            using Stream raw = ctx.Assets.Open(CatalogAssetPath);
            using GZipStream gz = new(raw, CompressionMode.Decompress);
            return AutoEqCatalog.ParseCatalogTsv(gz);
        } catch (Exception ex) {
            AppLogger.Error("AutoEqService.LoadCatalogIndex", ex);
            return Array.Empty<AutoEqCatalogEntry>();
        }
    }

    static AutoEqHeadphoneProfile BuildProfileFromText(AutoEqCatalogEntry entry, string txt, bool isBundled) =>
        AutoEqCatalog.ParseEqualizerApoProfile(
            entry.Id,
            entry.Name,
            entry.MeasurementRig,
            entry.FormFactor,
            entry.InferSourceTarget(),
            txt,
            isBundled);

    static AutoEqHeadphoneProfile ParseCustomFile(string path) {
        string txt = File.ReadAllText(path, Encoding.UTF8);
        AutoEqHeadphoneProfile parsed = AutoEqCatalog.ParseEqualizerApoProfile(
            CustomProfileId,
            Path.GetFileNameWithoutExtension(path),
            "Custom Equalizer APO / AutoEq",
            HeadphoneFormFactor.OverEar,
            AutoEqSourceTarget.AlreadyNeutral,
            txt,
            isBundled: true);
        if (parsed != null) {
            parsed.CustomFilePath = path;
            return parsed;
        }
        return new AutoEqHeadphoneProfile {
            Id = CustomProfileId,
            Name = Path.GetFileNameWithoutExtension(path),
            MeasurementRig = "Custom Equalizer APO / AutoEq",
            FormFactor = HeadphoneFormFactor.OverEar,
            SourceTarget = AutoEqSourceTarget.AlreadyNeutral,
            IsBundledOffline = true,
            CustomFilePath = path
        };
    }

    static string GetCacheFilePath(Context ctx, string profileId) {
        if (ctx?.FilesDir == null || string.IsNullOrWhiteSpace(profileId)) {
            return string.Empty;
        }
        StringBuilder safe = new(profileId.Length);
        for (int i = 0; i < profileId.Length; i++) {
            char c = profileId[i];
            safe.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        }
        return Path.Combine(ctx.FilesDir.AbsolutePath, "autoeq_cache", safe + ".txt");
    }
}
