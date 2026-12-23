using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Manages lossless twin discovery, bounded session twin caching, LGSR config hashing,
/// and cross-variant sample-offset/drift alignment between Atmos and stereo lossless tracks.
/// </summary>
public sealed class NeuralTwinAndAlignmentController : IDisposable {
    const int MaxSessionLosslessTwins = 2;
    static readonly Lazy<Android.OS.Handler> MainLooperTwinHandler = new(() => new Android.OS.Handler(Android.OS.Looper.MainLooper!));

    readonly MainUiContext ui;
    readonly object crossVariantOffsetLock = new();
    readonly Dictionary<string, (double OffsetSamples, double DriftPpm, int SampleRate, float Confidence)> crossVariantOffsetByCanonicalSong =
        new(StringComparer.OrdinalIgnoreCase);
    readonly object sessionLosslessTwinLock = new();
    readonly List<(string AtmosPath, int ConfigHash, UniversalLosslessTwinProvider Twin)> sessionLosslessTwinCache = [];
    readonly Dictionary<UniversalLosslessTwinProvider, int> pinnedInFlightTwinCounts = new(ReferenceEqualityComparer.Instance);

    bool IsTwinPinnedLocked(UniversalLosslessTwinProvider twin) =>
        twin != null && pinnedInFlightTwinCounts.TryGetValue(twin, out int c) && c > 0;

    /// <summary>Initializes a new <see cref="NeuralTwinAndAlignmentController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralTwinAndAlignmentController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    /// <summary>Extracts a normalized canonical song key from track metadata or file path.</summary>
    public static string ResolveCanonicalSongKey(string title, string fallbackPath) {
        string raw = !string.IsNullOrWhiteSpace(title) ? title : fallbackPath;
        return NeuralTrackCacheService.ExtractCanonicalSongStem(raw);
    }

    /// <summary>Attempts to read a cached cross-variant alignment offset for <paramref name="canonKey"/>.</summary>
    public bool TryGetCachedCrossVariantAlignment(
        string canonKey,
        out double offsetSamples,
        out double driftPpm,
        out int sampleRate,
        out float confidence) {
        offsetSamples = 0.0;
        driftPpm = 0.0;
        sampleRate = 48000;
        confidence = 0f;
        if (string.IsNullOrEmpty(canonKey)) {
            return false;
        }
        lock (crossVariantOffsetLock) {
            if (crossVariantOffsetByCanonicalSong.TryGetValue(canonKey, out var cached)) {
                offsetSamples = cached.OffsetSamples;
                driftPpm = cached.DriftPpm;
                sampleRate = cached.SampleRate >= 8000 ? cached.SampleRate : 48000;
                confidence = cached.Confidence;
                return true;
            }
        }
        return false;
    }

    /// <summary>Caches a verified cross-variant alignment offset while guarding against low-confidence beat aliases.</summary>
    public void CacheCrossVariantAlignment(string canonKey, double offsetSamples, double driftPpm, int sampleRate, float confidence) {
        if (string.IsNullOrEmpty(canonKey) || !double.IsFinite(offsetSamples) || !double.IsFinite(driftPpm)) {
            return;
        }
        int safeSr = sampleRate >= 8000 ? sampleRate : 48000;
        // W62.5: Never poison session cross-variant cache with an implausible multi-second low-confidence beat alias
        if (Math.Abs(offsetSamples) > safeSr * 2.5 && confidence < 0.65f) {
            return;
        }
        lock (crossVariantOffsetLock) {
            if (crossVariantOffsetByCanonicalSong.TryGetValue(canonKey, out var existing) &&
                Math.Abs(existing.OffsetSamples) <= safeSr * 1.5 &&
                existing.Confidence >= 0.55f &&
                Math.Abs(offsetSamples) > safeSr * 2.0 &&
                confidence < existing.Confidence + 0.10f) {
                return;
            }
            crossVariantOffsetByCanonicalSong[canonKey] = (offsetSamples, driftPpm, safeSr, confidence);
        }
    }

    (double OffsetSamples, double DriftPpm, bool HasAlignment) ComputeCrossVariantNeuralAlignment(CavernizeTrack targetTrack, string targetPath) {
        if (targetTrack == null || ui.PlayerEngine?.NeuralStage == null) {
            return (0.0, 0.0, false);
        }
        NeuralSeparatedTrack activeSep =
            ui.PlayerEngine.NeuralStage.ActiveKaraokeTrack ?? ui.PlayerEngine.NeuralStage.ActiveSpatialUpmixTrack;
        if (activeSep == null) {
            return (0.0, 0.0, false);
        }
        bool targetIsAtmos = IsTrackMultichannelOrAtmos(targetTrack, targetPath);
        bool stemsOnAtmosTimeline = activeSep.DerivedFromLosslessTwin ||
            IsPathAtmosOrSpatialContainer(activeSep.SourceTrackKey);
        if (targetIsAtmos == stemsOnAtmosTimeline) {
            return (0.0, 0.0, true);
        }

        string canon = ResolveCanonicalSongKey(ui.ShellState.currentMediaMeta?.Title, targetPath);
        double baseOffset = 0.0;
        double baseDriftPpm = 0.0;
        int offsetSr = 48000;
        UniversalLosslessTwinProvider twin = ui.ShellState.activeLosslessTwin;
        if (twin != null && twin.HasSyncedLosslessTwin) {
            baseOffset = twin.SyncResult.BaseOffsetSamples;
            baseDriftPpm = twin.SyncResult.DriftPpm;
            offsetSr = twin.SampleRate >= 8000 ? twin.SampleRate : 48000;
        } else if (TryGetCachedCrossVariantAlignment(canon, out double cOff, out double cDrift, out int cSr, out _)) {
            baseOffset = cOff;
            baseDriftPpm = cDrift;
            offsetSr = cSr;
        } else {
            return (0.0, 0.0, false);
        }

        int outSr = ui.PlayerEngine.OutputSampleRate >= 8000 ? ui.PlayerEngine.OutputSampleRate : 48000;
        double scaledOffset = offsetSr == outSr ? baseOffset : baseOffset * (outSr / (double)offsetSr);
        // SubSampleSyncEngine: losslessIndex = BaseOffsetSamples + atmosIndex * (1 + DriftPpm*1e-6)
        // Atmos stems playing on FLAC -> stemIdx = losslessIdx * (1 - DriftPpm*1e-6) - BaseOffsetSamples
        // FLAC stems playing on Atmos -> stemIdx = atmosIdx * (1 + DriftPpm*1e-6) + BaseOffsetSamples
        bool invert = stemsOnAtmosTimeline && !targetIsAtmos;
        return (invert ? -scaledOffset : scaledOffset, invert ? -baseDriftPpm : baseDriftPpm, true);
    }

    /// <summary>Computes the sample offset needed to align active neural stems to <paramref name="targetTrack"/>.</summary>
    public double ComputeCrossVariantNeuralOffsetSamples(CavernizeTrack targetTrack, string targetPath) =>
        ComputeCrossVariantNeuralAlignment(targetTrack, targetPath).OffsetSamples;

    /// <summary>Computes both sample offset and clock drift ppm needed to align neural stems to <paramref name="targetTrack"/>.</summary>
    public double ComputeCrossVariantNeuralOffsetSamples(CavernizeTrack targetTrack, string targetPath, out double driftPpm) {
        var align = ComputeCrossVariantNeuralAlignment(targetTrack, targetPath);
        driftPpm = align.DriftPpm;
        return align.OffsetSamples;
    }

    /// <summary>Applies the current cross-variant neural reference offset and drift onto <see cref="MainUiContext.PlayerEngine"/>.</summary>
    public void SyncNeuralReferenceOffsetForActiveTrack(CavernizeTrack activeTrack) {
        if (activeTrack == null || ui.PlayerEngine?.NeuralStage == null) {
            return;
        }
        string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        var align = ComputeCrossVariantNeuralAlignment(activeTrack, activePath);
        ui.PlayerEngine.NeuralStage.ReferenceSampleOffset = align.OffsetSamples;
        ui.PlayerEngine.NeuralStage.ReferenceDriftPpm = align.DriftPpm;
    }

    /// <summary>Returns whether <paramref name="track"/> or <paramref name="path"/> represents multichannel/object/Atmos audio.</summary>
    public static bool IsTrackMultichannelOrAtmos(CavernizeTrack track, string path) {
        if (track != null) {
            if ((track.Renderer != null && (track.Renderer.HasObjects || track.Renderer.Objects.Count > 2)) ||
                (track.Reader != null && track.Reader.ChannelCount > 2) ||
                track.Codec == Codec.EnhancedAC3 ||
                track.Codec == Codec.TrueHD ||
                track.SourceCodec == Codec.TrueHD) {
                return true;
            }
        }
        return IsPathAtmosOrSpatialContainer(path);
    }

    /// <summary>Returns whether <paramref name="path"/> looks like an Atmos or spatial audio container.</summary>
    public static bool IsPathAtmosOrSpatialContainer(string path) {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string lower = path.ToLowerInvariant();
        return lower.EndsWith(".atmos", StringComparison.Ordinal) || lower.EndsWith(".ec3", StringComparison.Ordinal) ||
               lower.EndsWith(".eac3", StringComparison.Ordinal) || lower.EndsWith(".thd", StringComparison.Ordinal) ||
               lower.EndsWith(".mlp", StringComparison.Ordinal) || lower.EndsWith(".m4a.mp4", StringComparison.Ordinal) ||
               lower.Contains("atmos", StringComparison.Ordinal);
    }

    /// <summary>Computes a deterministic hash of <paramref name="lgsrCfg"/> for twin cache keying.</summary>
    public static int ComputeLgsrConfigHash(LgsrConfig lgsrCfg) => lgsrCfg == null ? 0 : HashCode.Combine(
        lgsrCfg.Enabled, lgsrCfg.AutoDiscoverTwin, lgsrCfg.BypassOnAlreadyLossless, lgsrCfg.RejectFakeLosslessTwins,
        lgsrCfg.FusionStrength, lgsrCfg.DynamicEnvelopeLock, lgsrCfg.ClippingGuardEnabled,
        HashCode.Combine(lgsrCfg.UseBitstreamCouplingSpxGuide, lgsrCfg.EnableTier3ResidualCleanup));

    /// <summary>Cancels any in-flight lossless twin discovery and advances generation so stale results are discarded.</summary>
    public void CancelPendingLosslessTwinDiscovery() {
        CancellationTokenSource prev = Interlocked.Exchange(ref ui.ShellState.losslessTwinCts, null);
        try { prev?.Cancel(); } catch { }
        Interlocked.Increment(ref ui.ShellState.losslessTwinGeneration);
    }

    bool IsEngineLiveOrTearingDown() =>
        ui.PlaybackStateManager == null ||
        ReferenceEquals(ui.PlaybackStateManager.Engine, ui.PlayerEngine) ||
        ui.PlaybackStateManager.HasPendingEngineTeardown;

    void DisposeEvictedTwinsOutsideLock(List<UniversalLosslessTwinProvider> evicted) {
        if (evicted == null || evicted.Count == 0) {
            return;
        }
        bool liveEngine = IsEngineLiveOrTearingDown();
        foreach (UniversalLosslessTwinProvider t in evicted) {
            if (t != null && !ReferenceEquals(t, ui.ShellState.activeLosslessTwin) &&
                !(liveEngine && ReferenceEquals(t, ui.PlayerEngine?.SceneHub?.ActiveLosslessReference)) &&
                !IsTwinRetainedOrPinned(t)) {
                try { t.Dispose(); } catch { }
            }
        }
    }

    /// <summary>Retains a synced lossless twin in the bounded LRU session cache for instant Atmos/FLAC switching.</summary>
    public void RetainSessionLosslessTwin(string atmosPath, int cfgHash, UniversalLosslessTwinProvider twin) {
        if (twin == null || !twin.HasSyncedLosslessTwin || string.IsNullOrWhiteSpace(atmosPath)) {
            return;
        }
        List<UniversalLosslessTwinProvider> evicted = null;
        lock (sessionLosslessTwinLock) {
            UniversalLosslessTwinProvider activeTwin = ui.ShellState.activeLosslessTwin;
            bool engineLive = IsEngineLiveOrTearingDown();
            ILosslessReferenceProvider engineTwin = engineLive ? ui.PlayerEngine?.SceneHub?.ActiveLosslessReference : null;
            for (int i = sessionLosslessTwinCache.Count - 1; i >= 0; i--) {
                var entry = sessionLosslessTwinCache[i];
                if (ReferenceEquals(entry.Twin, twin)) {
                    sessionLosslessTwinCache.RemoveAt(i);
                } else if (string.Equals(entry.AtmosPath, atmosPath, StringComparison.OrdinalIgnoreCase)) {
                    sessionLosslessTwinCache.RemoveAt(i);
                    if (entry.Twin != null && !ReferenceEquals(entry.Twin, activeTwin) && !ReferenceEquals(entry.Twin, engineTwin) && !IsTwinPinnedLocked(entry.Twin)) {
                        (evicted ??= []).Add(entry.Twin);
                    }
                }
            }
            sessionLosslessTwinCache.Add((atmosPath, cfgHash, twin));
            while (sessionLosslessTwinCache.Count > MaxSessionLosslessTwins) {
                var oldest = sessionLosslessTwinCache[0];
                sessionLosslessTwinCache.RemoveAt(0);
                if (oldest.Twin != null && !ReferenceEquals(oldest.Twin, activeTwin) && !ReferenceEquals(oldest.Twin, engineTwin) &&
                    !ReferenceEquals(oldest.Twin, twin) && !IsTwinPinnedLocked(oldest.Twin)) {
                    (evicted ??= []).Add(oldest.Twin);
                }
            }
        }
        DisposeEvictedTwinsOutsideLock(evicted);
    }

    /// <summary>Looks up a retained synced lossless twin matching <paramref name="atmosPath"/> and <paramref name="cfgHash"/>.</summary>
    public bool TryGetSessionLosslessTwin(string atmosPath, int cfgHash, out UniversalLosslessTwinProvider twin) =>
        TryCheckoutSessionLosslessTwin(atmosPath, cfgHash, out twin, pinInFlight: false);

    /// <summary>Atomically looks up and optionally pins a synced lossless twin so concurrent cache clears cannot dispose it mid-swap.</summary>
    public bool TryCheckoutSessionLosslessTwin(string atmosPath, int cfgHash, out UniversalLosslessTwinProvider twin, bool pinInFlight = true) {
        twin = null;
        if (string.IsNullOrWhiteSpace(atmosPath)) {
            return false;
        }
        lock (sessionLosslessTwinLock) {
            for (int i = sessionLosslessTwinCache.Count - 1; i >= 0; i--) {
                var entry = sessionLosslessTwinCache[i];
                if (string.Equals(entry.AtmosPath, atmosPath, StringComparison.OrdinalIgnoreCase) &&
                    entry.ConfigHash == cfgHash &&
                    entry.Twin != null &&
                    entry.Twin.HasSyncedLosslessTwin) {
                    sessionLosslessTwinCache.RemoveAt(i);
                    sessionLosslessTwinCache.Add(entry);
                    if (pinInFlight) {
                        pinnedInFlightTwinCounts[entry.Twin] = pinnedInFlightTwinCounts.TryGetValue(entry.Twin, out int c) ? c + 1 : 1;
                    }
                    twin = entry.Twin;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Releases an in-flight twin pin (refcounted) and optionally disposes the twin if it is no longer cached, pinned, or active.</summary>
    public void ReleasePinnedLosslessTwin(UniversalLosslessTwinProvider twin, bool disposeIfUnused = false) {
        if (twin == null) {
            return;
        }
        lock (sessionLosslessTwinLock) {
            bool stillPinned = false;
            if (pinnedInFlightTwinCounts.TryGetValue(twin, out int c)) {
                if (c > 1) {
                    pinnedInFlightTwinCounts[twin] = c - 1;
                    stillPinned = true;
                } else {
                    pinnedInFlightTwinCounts.Remove(twin);
                }
            }
            if (!disposeIfUnused || stillPinned) {
                return;
            }
            for (int i = 0; i < sessionLosslessTwinCache.Count; i++) {
                if (ReferenceEquals(sessionLosslessTwinCache[i].Twin, twin)) {
                    return;
                }
            }
            bool engineLive = IsEngineLiveOrTearingDown();
            bool liveEngineHoldsTwin = engineLive && ReferenceEquals(twin, ui.PlayerEngine?.SceneHub?.ActiveLosslessReference);
            if (!liveEngineHoldsTwin && !ReferenceEquals(twin, ui.ShellState.activeLosslessTwin)) {
                try { twin.Dispose(); } catch { }
            }
        }
    }

    /// <summary>Checks whether <paramref name="twin"/> is retained in session cache or pinned by an in-flight checkout/swap.</summary>
    public bool IsTwinRetainedOrPinned(UniversalLosslessTwinProvider twin) {
        if (twin == null) {
            return false;
        }
        lock (sessionLosslessTwinLock) {
            if (IsTwinPinnedLocked(twin)) {
                return true;
            }
            for (int i = 0; i < sessionLosslessTwinCache.Count; i++) {
                if (ReferenceEquals(sessionLosslessTwinCache[i].Twin, twin)) {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Checks whether <paramref name="twin"/> is currently retained in the session cache.</summary>
    public bool IsTwinRetainedInSessionCache(UniversalLosslessTwinProvider twin) {
        if (twin == null) {
            return false;
        }
        lock (sessionLosslessTwinLock) {
            for (int i = 0; i < sessionLosslessTwinCache.Count; i++) {
                if (ReferenceEquals(sessionLosslessTwinCache[i].Twin, twin)) {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Clears cached session lossless twins and optionally disposes the active twin.</summary>
    public void ClearSessionLosslessTwinCache(bool disposeActive = false) {
        List<UniversalLosslessTwinProvider> toDispose = [];
        lock (sessionLosslessTwinLock) {
            UniversalLosslessTwinProvider activeTwin = ui.ShellState.activeLosslessTwin;
            bool engineLive = IsEngineLiveOrTearingDown();
            ILosslessReferenceProvider engineTwin = engineLive ? ui.PlayerEngine?.SceneHub?.ActiveLosslessReference : null;
            bool IsProtectedLocked(UniversalLosslessTwinProvider t) =>
                IsTwinPinnedLocked(t) ||
                (engineTwin != null && ReferenceEquals(t, engineTwin)) ||
                (!disposeActive && ReferenceEquals(t, activeTwin));
            for (int i = 0; i < sessionLosslessTwinCache.Count; i++) {
                var entry = sessionLosslessTwinCache[i];
                if (entry.Twin != null && !IsProtectedLocked(entry.Twin)) {
                    toDispose.Add(entry.Twin);
                }
            }
            if (disposeActive) {
                sessionLosslessTwinCache.Clear();
                if (activeTwin != null && !IsTwinPinnedLocked(activeTwin) && !(engineTwin != null && ReferenceEquals(activeTwin, engineTwin)) && !toDispose.Contains(activeTwin)) {
                    toDispose.Add(activeTwin);
                }
                ui.ShellState.activeLosslessTwin = null;
            } else {
                sessionLosslessTwinCache.RemoveAll(e => !IsProtectedLocked(e.Twin));
            }
        }
        DisposeEvictedTwinsOutsideLock(toDispose);
        if (disposeActive && !ui.ShellState.uiDestroyed) {
            ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
        }
    }

    /// <summary>Starts asynchronous lossless twin discovery and sub-sample alignment for <paramref name="activeTrack"/>.</summary>
    public void StartLosslessTwinDiscoveryAsync(CavernizeTrack activeTrack, bool forceRescan = false, int startupDelayMs = 0) {
        if (ui.ShellState.uiDestroyed || activeTrack == null || ui.PlayerEngine == null) {
            return;
        }
        string activePath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        LgsrConfig lgsrCfg = ui.Store.BuildLgsrConfig();
        int cfgHash = ComputeLgsrConfigHash(lgsrCfg);

        if (!forceRescan &&
            lgsrCfg.Enabled &&
            ui.ShellState.activeLosslessTwin != null &&
            ui.ShellState.activeLosslessTwin.HasSyncedLosslessTwin &&
            string.Equals(ui.ShellState.lastLgsrSyncedPath, activePath, StringComparison.OrdinalIgnoreCase) &&
            ui.ShellState.lastLgsrSyncedConfigHash == cfgHash) {
            return;
        }

        CancellationTokenSource prevTwinCts = Interlocked.Exchange(ref ui.ShellState.losslessTwinCts, null);
        try {
            prevTwinCts?.Cancel();
        } catch { }
        int gen = Interlocked.Increment(ref ui.ShellState.losslessTwinGeneration);

        bool alreadyLossless = LosslessTwinDiscoveryService.IsTrackAlreadyLossless(activeTrack, activePath);
        ui.PlayerEngine.LgsrStage.SetActiveTrackLosslessStatus(alreadyLossless);

        // W62.6: Retain valid synced twin in bounded LRU cache for instant Atmos <-> FLAC switching.
        UniversalLosslessTwinProvider previous = ui.ShellState.activeLosslessTwin;
        string prevSyncedPath = ui.ShellState.lastLgsrSyncedPath;
        int prevSyncedHash = ui.ShellState.lastLgsrSyncedConfigHash;
        if (!forceRescan && previous != null && previous.HasSyncedLosslessTwin && !string.IsNullOrEmpty(prevSyncedPath)) {
            RetainSessionLosslessTwin(prevSyncedPath, prevSyncedHash, previous);
        }
        ui.ShellState.lastLgsrSyncedPath = "";
        ui.ShellState.activeLosslessTwin = null;

        bool needsTwin = lgsrCfg.Enabled && lgsrCfg.AutoDiscoverTwin && !(lgsrCfg.BypassOnAlreadyLossless && alreadyLossless);

        // W62.6: Instant 0 ms session-cache hit when returning to a previously synced Atmos track
        if (!forceRescan && needsTwin && TryCheckoutSessionLosslessTwin(activePath, cfgHash, out var cachedTwin, pinInFlight: true)) {
            bool bound = false;
            try {
                ui.PlayerEngine.ApplyLgsrConfig(lgsrCfg);
                ui.ShellState.activeLosslessTwin = cachedTwin;
                ui.ShellState.lastLgsrSyncedPath = activePath;
                ui.ShellState.lastLgsrSyncedConfigHash = cfgHash;
                ui.PlayerEngine.BindLosslessReference(cachedTwin);
                bound = true;
                ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
                SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                ui.Settings.NeuralCache.RefreshLgsrUi();
                if (previous != null && !ReferenceEquals(previous, cachedTwin) && !IsTwinRetainedOrPinned(previous)) {
                    try { previous.Dispose(); } catch { }
                }
                AppLogger.Info($"W62.6 LGSR instant session-cache hit: '{Path.GetFileName(activePath)}' -> '{cachedTwin.Metadata?.FileName}' (0 ms)");
                return;
            } finally {
                ReleasePinnedLosslessTwin(cachedTwin, disposeIfUnused: !bound);
            }
        }

        if (previous != null) {
            ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
        }
        if (previous != null || ui.PlayerEngine.LgsrStage.IsActivelyRestoring) {
            ui.PlayerEngine.BindLosslessReference(null);
        }
        if (previous != null && !IsTwinRetainedOrPinned(previous)) {
            try { previous.Dispose(); } catch { }
        }

        ui.PlayerEngine.ApplyLgsrConfig(lgsrCfg);
        // W62.6: Arm zero-FFT 512-sample COLA standby delay before discovery starts so mid-playback attach has 0 glitch
        ui.PlayerEngine.LgsrStage.SetAwaitingTwinDiscovery(needsTwin);
        ui.Settings.NeuralCache.RefreshLgsrUi();

        if (!needsTwin) {
            return;
        }

        CancellationTokenSource myTwinCts = new();
        ui.ShellState.losslessTwinCts = myTwinCts;
        CancellationToken ct = myTwinCts.Token;

        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        string title = ui.ShellState.currentMediaMeta?.Title ?? "";
        string artist = ui.ShellState.currentMediaMeta?.Artist ?? "";
        string album = ui.ShellState.currentMediaMeta?.Album ?? "";
        string ffLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
        Cavernize.Logic.Rendering.RealtimePlayerEngine expectedEngine = ui.PlayerEngine;
        long expectedEpoch = ui.PlaybackStateManager?.EngineMediaEpoch ?? 0L;

        _ = Task.Run(async () => {
            UniversalLosslessTwinProvider twin = null;
            bool postedToUi = false;
            try {
                try { Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background); } catch { }
                if (startupDelayMs > 0) {
                    await Task.Delay(startupDelayMs, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                twin = await LosslessTwinDiscoveryService.DiscoverAndSyncAsync(
                    ui.Host, snap, activeTrack, activePath, title, artist, album, lgsrCfg, ffLoc, ct).ConfigureAwait(false);

                void ApplyTwinOnUi() {
                    var mgr = ui.PlaybackStateManager;
                    bool sessionStillValid = mgr == null || (mgr.IsCurrentOwner(ui.ShellState.playbackOwnerToken) &&
                        ReferenceEquals(mgr.Engine, expectedEngine) && mgr.EngineMediaEpoch == expectedEpoch);
                    string curPath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? "";
                    if (ui.ShellState.uiDestroyed || !sessionStillValid || gen != Volatile.Read(ref ui.ShellState.losslessTwinGeneration) ||
                        !string.Equals(curPath, activePath, StringComparison.OrdinalIgnoreCase)) {
                        try { twin?.Dispose(); } catch { }
                        return;
                    }
                    ui.ShellState.activeLosslessTwin = twin;
                    ui.ShellState.lastLgsrSyncedPath = twin != null ? activePath : "";
                    ui.ShellState.lastLgsrSyncedConfigHash = cfgHash;
                    if (twin != null && twin.HasSyncedLosslessTwin) {
                        RetainSessionLosslessTwin(activePath, cfgHash, twin);
                        string canon = ResolveCanonicalSongKey(title, activePath);
                        CacheCrossVariantAlignment(
                            canon,
                            twin.SyncResult.BaseOffsetSamples,
                            twin.SyncResult.DriftPpm,
                            twin.SampleRate >= 8000 ? twin.SampleRate : 48000,
                            twin.SyncResult.Confidence);
                    } else {
                        ui.PlayerEngine.LgsrStage.SetAwaitingTwinDiscovery(false);
                    }
                    ui.PlayerEngine.BindLosslessReference(twin);
                    ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
                    SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                    ui.Settings.NeuralCache.RefreshLgsrUi();
                }

                if (!ui.ShellState.uiDestroyed && !ui.Host.IsFinishing && !ui.Host.IsDestroyed) {
                    postedToUi = MainLooperTwinHandler.Value.Post(ApplyTwinOnUi);
                }
                if (!postedToUi) {
                    try { twin?.Dispose(); } catch { }
                }
            } catch (System.OperationCanceledException) {
                if (!postedToUi) { try { twin?.Dispose(); } catch { } }
            } catch (ObjectDisposedException) when (ct.IsCancellationRequested || gen != Volatile.Read(ref ui.ShellState.losslessTwinGeneration)) {
                if (!postedToUi) { try { twin?.Dispose(); } catch { } }
            } catch (Exception ex) {
                if (!postedToUi) { try { twin?.Dispose(); } catch { } }
                AppLogger.Warn($"W09 StartLosslessTwinDiscoveryAsync: {ex.Message}");
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.ShellState.uiDestroyed && gen == Volatile.Read(ref ui.ShellState.losslessTwinGeneration)) {
                        ui.PlayerEngine?.LgsrStage?.SetAwaitingTwinDiscovery(false);
                    }
                });
            } finally {
                Interlocked.CompareExchange(ref ui.ShellState.losslessTwinCts, null, myTwinCts);
                try { myTwinCts.Dispose(); } catch { }
            }
        });
    }

    /// <summary>Verifies or computes cross-variant GCC-PHAT alignment when binding cached stems across Atmos and FLAC.</summary>
    public bool EnsureCrossVariantAlignmentForCachedTrack(
        CavernizeTrack activeTrack, string sourceKey, string summaryTitle, int sr,
        string ffLoc, NeuralSeparatedTrack crossRef, CancellationToken ct) {
        if (activeTrack == null || crossRef == null || string.IsNullOrWhiteSpace(sourceKey)) return true;
        bool targetIsAtmos = IsTrackMultichannelOrAtmos(activeTrack, sourceKey);
        bool stemsOnAtmosTimeline = crossRef.DerivedFromLosslessTwin ||
            IsPathAtmosOrSpatialContainer(crossRef.SourceTrackKey);
        if (targetIsAtmos == stemsOnAtmosTimeline) {
            return true;
        }
        string canonSong = NeuralTrackCacheService.ExtractCanonicalSongStem(
            !string.IsNullOrWhiteSpace(summaryTitle) ? summaryTitle : sourceKey);
        bool alreadyKnown;
        lock (crossVariantOffsetLock) {
            alreadyKnown = (ui.ShellState.activeLosslessTwin != null && ui.ShellState.activeLosslessTwin.HasSyncedLosslessTwin) ||
                (!string.IsNullOrEmpty(canonSong) && crossVariantOffsetByCanonicalSong.ContainsKey(canonSong));
        }
        if (alreadyKnown) {
            return true;
        }
        if (LosslessTwinDiscoveryService.TryDecodeTrackToStereoFloat(
            sourceKey, sr, ffLoc, ct, out float[] playL, out float[] playR, out int playSr) &&
            playL != null && playR != null && playL.Length >= 4096) {
            int mLen = Math.Min(playL.Length, playR.Length);
            float[] playMono = new float[mLen];
            for (int i = 0; i < mLen; i++) {
                playMono[i] = 0.5f * (playL[i] + playR[i]);
            }
            CrossVariantAlignmentResult cvAlign = CrossVariantVocalAligner.Align(playMono, playSr, crossRef);
            if (cvAlign.IsAligned) {
                bool invertToCanonical = stemsOnAtmosTimeline && !targetIsAtmos;
                double canonOffset = invertToCanonical ? -cvAlign.OffsetSamples : cvAlign.OffsetSamples;
                double canonDrift = invertToCanonical ? -cvAlign.DriftPpm : cvAlign.DriftPpm;
                if (!string.IsNullOrEmpty(canonSong)) {
                    lock (crossVariantOffsetLock) {
                        crossVariantOffsetByCanonicalSong[canonSong] = (canonOffset, canonDrift, playSr, cvAlign.Confidence);
                    }
                }
                AppLogger.Info($"B3 CrossVariantVocalAligner locked '{canonSong}' via {cvAlign.ProbeSource} (offset={cvAlign.OffsetSamples:0.00} smp, drift={cvAlign.DriftPpm:0.0} ppm, conf={cvAlign.Confidence:0.00}).");
                return true;
            }
            if (cvAlign.ShouldPreferSeparateExtraction) {
                AppLogger.Info($"B3 CrossVariantVocalAligner rejected mismatched cross-variant cache for '{canonSong}' (conf={cvAlign.Confidence:0.00}, probe={cvAlign.ProbeSource}); falling back to separate extraction.");
                return false;
            }
        }
        return true;
    }

    /// <inheritdoc />
    public void Dispose() {
        bool preserveAudio = ui.PlaybackStateManager != null && ui.PlaybackStateManager.ShouldPreserveEngineOnActivityDestroy;
        bool ownsSharedSession = ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken);
        ClearSessionLosslessTwinCache(disposeActive: !preserveAudio && ownsSharedSession);
    }
}
