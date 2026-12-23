using Android.Graphics;
using Android.OS;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Shell;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Media;

/// <summary>
/// Coordinates seamless background format-variant hot-swaps (e.g., Atmos &lt;-&gt; FLAC) with sub-sample alignment,
/// loudness pre-scan, atomic engine handle transfer, and detached-activity cleanup.
/// </summary>
public sealed class MediaVariantSwitchController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MediaVariantSwitchController"/> bound to <paramref name="ui"/>.</summary>
    public MediaVariantSwitchController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MediaLoaderController Loader => ui.Controllers.GetOrCreate(() => new MediaLoaderController(ui));
    MediaTrackBindingController TrackBinding => ui.Controllers.GetOrCreate(() => new MediaTrackBindingController(ui));
    MediaTrueHdFallbackController TrueHdFallback => ui.Controllers.GetOrCreate(() => new MediaTrueHdFallbackController(ui));
    bool IsActiveOwnerDirect() => ui.IsUiAlive && (ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken));
    bool OwnsSessionDirect() => ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken);

    /// <summary>Initiates a seamless background format-variant switch toward <paramref name="targetVariant"/>.</summary>
    public void SwitchActiveTrackVariant(LibraryTrackItem targetVariant, IReadOnlyList<LibraryTrackItem> allVariants) {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        if (targetVariant == null || string.IsNullOrEmpty(targetVariant.FilePath)) {
            return;
        }
        if (host.LoadedFile != null && string.Equals(host.LoadedFile.Path, targetVariant.FilePath, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        MediaTrackBindingController bindingSnap = TrackBinding;
        MediaTrueHdFallbackController trueHdSnap = TrueHdFallback;
        CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController twinSnap = ui.Neural.Twin;
        MediaLoaderController loaderSnap = Loader;
        twinSnap?.CancelPendingLosslessTwinDiscovery();
        int myGen = Interlocked.Increment(ref ui.ShellState.variantSwitchGeneration);
        long expectedTrackLoadEpoch = ui.PlaybackStateManager?.TrackLoadEpoch ?? 0L;
        bool wasPlaying = playerEngine?.IsPlaying ?? false;
        double baseSec = (playerEngine != null && playerEngine.TotalSeconds > 0) ? playerEngine.CurrentSeconds : 0;
        long startElapsedMs = SystemClock.ElapsedRealtime();
        ui.ShellState.preferredAudioCategory = AudioQualityAnalyzer.ClassifyCategory(targetVariant);
        ui.ShellState.preferredFormatVariantKey = MediaLibraryService.GetDistinctVariantLabel(targetVariant, allVariants);

        if (ui.MusicRefs.activeLibraryQueueIndex >= 0 && ui.MusicRefs.activeLibraryQueueIndex < ui.MusicRefs.activeLibraryQueue.Count) {
            ui.MusicRefs.activeLibraryQueue[ui.MusicRefs.activeLibraryQueueIndex] = targetVariant;
        }

        CavernizeTrack prevTrackSnap = bindingSnap.GetActiveTrack();
        CancellationTokenSource swapCts = CancellationTokenSource.CreateLinkedTokenSource(ui.ShellState.uiTeardownCts.Token);
        CancellationTokenSource prevSwapCts = Interlocked.Exchange(ref ui.ShellState.activeVariantSwapCts, swapCts);
        if (prevSwapCts != null) {
            try { prevSwapCts.Cancel(); } catch { }
        }

        VariantSwapState swap = new() {
            TargetVariant = targetVariant, TargetPath = targetVariant.FilePath, Generation = myGen,
            WasPlaying = wasPlaying, BaseSec = baseSec, StartElapsedMs = startElapsedMs, ExpectedTrackLoadEpoch = expectedTrackLoadEpoch,
            PrevTitle = ui.ShellState.currentMediaMeta?.Title, PrevMetaSnap = ui.ShellState.currentMediaMeta,
            PrevTrackSnap = prevTrackSnap, ActiveTwinSnap = ui.ShellState.activeLosslessTwin,
            PrevPathSnap = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile?.Path ?? prevTrackSnap?.Path ?? "",
            FfLocSnap = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null, SwapCt = swapCts.Token
        };

        // Keep current track playing seamlessly in the background while loading, decoding & sub-sample aligning the target variant
        _ = Task.Run(async () => {
            try {
                if (await TryHotSwapVariantOnBackgroundAsync(swap, bindingSnap, trueHdSnap, twinSnap, loaderSnap).ConfigureAwait(false)) {
                    try {
                        host.RunOnUiThread(() => ApplyVariantSwapResultOnUi(swap, bindingSnap, trueHdSnap, twinSnap));
                    } catch {
                        try { HandleDetachedVariantSwapOnUi(swap, bindingSnap, trueHdSnap, twinSnap); } catch { }
                    }
                }
            } catch (Exception ex) {
                if (!swap.Swapped) {
                    MediaLoaderController.DisposeBitmapSafe(swap.Meta);
                    swap.Meta = null;
                    twinSnap?.ReleasePinnedLosslessTwin(swap.PreboundTwin, disposeIfUnused: true);
                    swap.PreboundTwin = null;
                    try { trueHdSnap?.OffloadBackgroundCleanup(oldFile: swap.NewFile, oldDecoded: swap.NewDecodedTrueHD, oldDir1: swap.NewTrueHDSession, oldDir2: swap.NewFallbackDir); } catch { }
                }
                if (!(ex is System.OperationCanceledException || ex is ObjectDisposedException)) {
                    AppLogger.Error("SwitchActiveTrackVariant", ex);
                    ui.RunOnUiThreadSafe(() => {
                        if (IsActiveOwnerDirect() && swap.Generation == Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) {
                            ui.Controllers.Get<MediaLoaderController>()?.ShowLoadFailureDialog(ex);
                        }
                    });
                }
            } finally {
                Interlocked.CompareExchange(ref ui.ShellState.activeVariantSwapCts, null, swapCts);
                try { swapCts.Dispose(); } catch { }
            }
        });
    }

    /// <summary>Decodes, aligns, pre-scans loudness, and hot-swaps <paramref name="swap"/> off the UI thread.</summary>
    public async Task<bool> TryHotSwapVariantOnBackgroundAsync(
        VariantSwapState swap,
        MediaTrackBindingController bindingSnap = null,
        MediaTrueHdFallbackController trueHdSnap = null,
        CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController twinSnap = null,
        MediaLoaderController loaderSnap = null) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        bindingSnap ??= TrackBinding;
        trueHdSnap ??= TrueHdFallback;
        twinSnap ??= ui.Controllers.Get<CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController>();
        loaderSnap ??= ui.Controllers.Get<MediaLoaderController>();
        bool IsStale() => swap.SwapCt.IsCancellationRequested || ui.ShellState.uiDestroyed || !OwnsSessionDirect() ||
            swap.Generation != Volatile.Read(ref ui.ShellState.variantSwitchGeneration) ||
            (ui.PlaybackStateManager != null && (!ReferenceEquals(ui.PlaybackStateManager.Engine, playerEngine) || ui.PlaybackStateManager.TrackLoadEpoch != swap.ExpectedTrackLoadEpoch));
        bool AbortUncommittedSwap() {
            MediaLoaderController.DisposeBitmapSafe(swap.Meta);
            swap.Meta = null;
            twinSnap?.ReleasePinnedLosslessTwin(swap.PreboundTwin, disposeIfUnused: true);
            swap.PreboundTwin = null;
            trueHdSnap?.OffloadBackgroundCleanup(oldFile: swap.NewFile, oldDecoded: swap.NewDecodedTrueHD, oldDir1: swap.NewTrueHDSession, oldDir2: swap.NewFallbackDir);
            swap.NewFile = null; swap.NewDecodedTrueHD = null; swap.NewTrueHDSession = null; swap.NewFallbackDir = null;
            return false;
        }

        if (IsStale() || trueHdSnap == null) return false;
        swap.Meta = MediaMetadataHelper.Extract(host, null, swap.TargetPath, Path.GetFileName(swap.TargetPath));
        if (IsStale()) return AbortUncommittedSwap();

        swap.NewFile = trueHdSnap.OpenAudioFileResilient(swap.TargetPath, out string newFallbackDir);
        swap.NewFallbackDir = newFallbackDir;
        if (IsStale()) return AbortUncommittedSwap();
        if (swap.NewFile == null || swap.NewFile.Tracks.Count == 0) {
            throw new InvalidOperationException("No playable audio tracks in selected variant.");
        }
        swap.BestTrack = swap.NewFile.Tracks
            .Where(x => x.Codec != Codec.Unknown && x.Supported)
            .OrderBy(x => x.Codec)
            .FirstOrDefault() ?? swap.NewFile.Tracks[0];

        swap.ReadyTrack = swap.BestTrack;
        if (swap.BestTrack.Codec == Codec.TrueHD) {
            string truehddPath = TruehddInstallerService.ResolveExistingTruehddPath(host, store);
            if (string.IsNullOrEmpty(truehddPath) || !File.Exists(truehddPath) || !store.TruehddLicenceAccepted) {
                // Needs interactive truehdd download/licence modal -> fall back cleanly with elapsed-time compensation
                MediaLoaderController.DisposeBitmapSafe(swap.Meta);
                swap.Meta = null;
                swap.NewFile.Dispose();
                swap.NewFile = null;
                if (!string.IsNullOrEmpty(swap.NewFallbackDir)) {
                    TrueHDDecoderService.CleanupWorkDirectory(swap.NewFallbackDir);
                    swap.NewFallbackDir = null;
                }
                ui.RunOnUiThreadSafe(() => {
                    if (IsStale() || !IsActiveOwnerDirect()) return;
                    double modalLiveSec = (swap.WasPlaying && playerEngine.IsPlaying)
                        ? playerEngine.CurrentSeconds
                        : (swap.WasPlaying ? swap.BaseSec + (SystemClock.ElapsedRealtime() - swap.StartElapsedMs) / 1000.0 : swap.BaseSec);
                    ui.ShellState.pendingSeekAfterLoadSeconds = modalLiveSec > 0.25 ? modalLiveSec : -1;
                    ui.Controllers.Get<FileExplorerLauncherController>()?.ShowToast(string.Format(ui.S["FormatSwitchedToast"], ui.ShellState.preferredFormatVariantKey));
                    ui.Controllers.Get<MediaLoaderController>()?.OpenLocalPathWithFallbackAsync(swap.TargetPath, switchToTab: null, autoPlay: swap.WasPlaying, bypassBusyGuard: true);
                });
                return false;
            }

            int? forcedPres = store.MlpPresentation >= 0 ? store.MlpPresentation : null;
            TrueHDDecodeResult decRes = TrueHDDecoderService.DecodeTrack(
                host, swap.BestTrack, swap.NewFile.Path, swap.FfLocSnap, truehddPath, forcedPres, null, swap.SwapCt);
            swap.NewDecodedTrueHD = decRes.DecodedTrack;
            swap.NewTrueHDSession = decRes.SessionDirectory;
            swap.ReadyTrack = swap.NewDecodedTrueHD;
        }

        swap.TargetResolvedPath = swap.Meta?.SourceMediaPath ?? swap.TargetPath;
        swap.SameSong = swap.PrevMetaSnap != null &&
            (string.Equals(swap.PrevTitle, swap.Meta?.Title, StringComparison.OrdinalIgnoreCase) ||
             string.IsNullOrWhiteSpace(swap.Meta?.Title) ||
             string.Equals(
                 CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.ResolveCanonicalSongKey(swap.PrevTitle, swap.PrevPathSnap),
                 CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.ResolveCanonicalSongKey(swap.Meta?.Title, swap.TargetResolvedPath),
                 StringComparison.OrdinalIgnoreCase));

        // W62.1: Resolve exact sub-sample Atmos <-> Lossless master offset & ppm drift so swaps never jump or lose beat sync
        double timelineOffsetSamples = 0.0, timelineDriftPpm = 0.0;
        int timelineOffsetSr = 0;
        bool invertTimelineMapping = false;
        if (swap.SameSong && swap.PrevTrackSnap != null) {
            bool prevIsAtmos = CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.IsTrackMultichannelOrAtmos(swap.PrevTrackSnap, swap.PrevPathSnap);
            bool targetIsAtmos = CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.IsTrackMultichannelOrAtmos(swap.ReadyTrack, swap.TargetResolvedPath);
            if (prevIsAtmos != targetIsAtmos) {
                invertTimelineMapping = !prevIsAtmos && targetIsAtmos;
                string canonKey = CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.ResolveCanonicalSongKey(
                    !string.IsNullOrWhiteSpace(swap.Meta?.Title) ? swap.Meta.Title : swap.PrevTitle, swap.TargetResolvedPath);
                bool hasSync = false;
                if (swap.ActiveTwinSnap != null && swap.ActiveTwinSnap.HasSyncedLosslessTwin) {
                    timelineOffsetSamples = swap.ActiveTwinSnap.SyncResult.BaseOffsetSamples;
                    timelineDriftPpm = swap.ActiveTwinSnap.SyncResult.DriftPpm;
                    timelineOffsetSr = swap.ActiveTwinSnap.SampleRate >= 8000 ? swap.ActiveTwinSnap.SampleRate : 48000;
                    hasSync = true;
                    twinSnap?.CacheCrossVariantAlignment(canonKey, timelineOffsetSamples, timelineDriftPpm, timelineOffsetSr, swap.ActiveTwinSnap.SyncResult.Confidence);
                } else if (twinSnap != null && twinSnap.TryGetCachedCrossVariantAlignment(canonKey, out double cOff, out double cDrift, out int cSr, out _)) {
                    timelineOffsetSamples = cOff;
                    timelineDriftPpm = cDrift;
                    timelineOffsetSr = cSr;
                    hasSync = true;
                }
                if (!hasSync && !IsStale()) {
                    CavernizeTrack atmosTr = prevIsAtmos ? swap.PrevTrackSnap : swap.ReadyTrack;
                    string atmosP = prevIsAtmos ? swap.PrevPathSnap : swap.TargetResolvedPath;
                    CavernizeTrack lossTr = prevIsAtmos ? swap.ReadyTrack : swap.PrevTrackSnap;
                    string lossP = prevIsAtmos ? swap.TargetResolvedPath : swap.PrevPathSnap;
                    if (LosslessTwinDiscoveryService.TryComputeCrossVariantSync(
                        host, atmosTr, atmosP, lossTr, lossP, swap.FfLocSnap, swap.SwapCt,
                        out Cavern.Restoration.SubSampleSyncResult syncRes, out int syncSr)) {
                        timelineOffsetSamples = syncRes.BaseOffsetSamples;
                        timelineDriftPpm = syncRes.DriftPpm;
                        timelineOffsetSr = syncSr;
                        twinSnap?.CacheCrossVariantAlignment(canonKey, timelineOffsetSamples, timelineDriftPpm, timelineOffsetSr, syncRes.Confidence);
                        AppLogger.Info(
                            $"W62.1 HotSwap sync ({(invertTimelineMapping ? "FLAC->Atmos" : "Atmos->FLAC")}): " +
                            $"offset={timelineOffsetSamples:0.00} smp ({timelineOffsetSamples * 1000.0 / Math.Max(1, timelineOffsetSr):0.00} ms), " +
                            $"drift={timelineDriftPpm:+0.00;-0.00;0.00} ppm, conf={syncRes.Confidence:0.00}");
                    }
                }
            }
        }

        // W62.6: Retain current synced FLAC twin & resolve target session twin + target LUFS BEFORE HotSwapTrackSeamless
        LgsrConfig lgsrCfgSnap = store.BuildLgsrConfig();
        swap.LgsrCfgHash = CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController.ComputeLgsrConfigHash(lgsrCfgSnap);
        if (swap.ActiveTwinSnap != null && swap.ActiveTwinSnap.HasSyncedLosslessTwin && !string.IsNullOrEmpty(swap.PrevPathSnap)) {
            twinSnap?.RetainSessionLosslessTwin(swap.PrevPathSnap, ui.ShellState.lastLgsrSyncedConfigHash, swap.ActiveTwinSnap);
        }
        bool targetAlreadyLossless = LosslessTwinDiscoveryService.IsTrackAlreadyLossless(swap.ReadyTrack, swap.TargetResolvedPath);
        bool targetNeedsTwin = lgsrCfgSnap.Enabled && lgsrCfgSnap.AutoDiscoverTwin && !(lgsrCfgSnap.BypassOnAlreadyLossless && targetAlreadyLossless);
        if (targetNeedsTwin && twinSnap != null) {
            twinSnap.TryCheckoutSessionLosslessTwin(swap.TargetResolvedPath, swap.LgsrCfgHash, out swap.PreboundTwin, pinInFlight: true);
        }
        bool armStandby = targetNeedsTwin && swap.PreboundTwin == null;

        float targetPrimedLufs = float.NaN;
        if (swap.Meta?.TrackIntegratedLufs is float tagLufs && float.IsFinite(tagLufs)) {
            targetPrimedLufs = tagLufs;
            if (!string.IsNullOrEmpty(swap.TargetResolvedPath)) {
                AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(ui.AppContext, swap.TargetResolvedPath, tagLufs);
            }
        } else if (!string.IsNullOrEmpty(swap.TargetResolvedPath) &&
            AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(ui.AppContext, swap.TargetResolvedPath, out float cachedTargetLufs)) {
            targetPrimedLufs = cachedTargetLufs;
        } else if (store.LoudnessNormModeIndex > 0 && !string.IsNullOrEmpty(swap.TargetResolvedPath) && File.Exists(swap.TargetResolvedPath) && !IsStale()) {
            try {
                float? scanned = await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                    ui.AppContext, swap.TargetResolvedPath, swap.FfLocSnap, startupDelayMs: 0, swap.SwapCt)
                    .ConfigureAwait(false);
                if (scanned.HasValue && float.IsFinite(scanned.Value)) {
                    targetPrimedLufs = scanned.Value;
                }
            } catch (System.OperationCanceledException) {
                // Variant swap cancelled before loudness pre-scan finished
            } catch (ObjectDisposedException) {
                // Linked CTS disposed during teardown/reset
            } catch {
                // Best-effort loudness pre-scan before swap
            }
        }

        swap.LiveSec = (swap.WasPlaying && playerEngine.IsPlaying)
            ? playerEngine.CurrentSeconds
            : (swap.WasPlaying ? swap.BaseSec + (SystemClock.ElapsedRealtime() - swap.StartElapsedMs) / 1000.0 : swap.BaseSec);

        if (IsStale()) return AbortUncommittedSwap();
        if (swap.ReadyTrack.Supported && swap.ReadyTrack.Codec != Codec.TrueHD) {
            // Serialize HotSwapTrackSeamless + engine ownership transfer on background threads only (NEVER wait variantSwapLock on UI thread)
            bool lockAcquired = false;
            bool engineSwapped = false;
            try {
                await ui.ShellState.variantSwapLock.WaitAsync(swap.SwapCt).ConfigureAwait(false);
                lockAcquired = true;
                if (!IsStale() && swap.ReadyTrack.Supported && swap.ReadyTrack.Codec != Codec.TrueHD) {
                    swap.LiveSec = (swap.WasPlaying && playerEngine.IsPlaying)
                        ? playerEngine.CurrentSeconds
                        : (swap.WasPlaying ? swap.BaseSec + (SystemClock.ElapsedRealtime() - swap.StartElapsedMs) / 1000.0 : swap.BaseSec);
                    try {
                        loaderSnap?.RecordActiveTrackMeasuredLoudnessIfValid();
                        double crossDriftPpm = 0;
                        double crossOffset = twinSnap != null
                            ? twinSnap.ComputeCrossVariantNeuralOffsetSamples(swap.ReadyTrack, swap.TargetResolvedPath, out crossDriftPpm)
                            : 0;
                        if (swap.PreboundTwin != null && !swap.PreboundTwin.HasSyncedLosslessTwin) {
                            twinSnap?.ReleasePinnedLosslessTwin(swap.PreboundTwin, disposeIfUnused: true);
                            swap.PreboundTwin = null;
                            armStandby = targetNeedsTwin;
                        }
                        playerEngine.HotSwapTrackSeamless(
                            swap.ReadyTrack, swap.LiveSec, ui.UpmixingSettings, ui.RenderingSettings,
                            preserveNeuralStems: swap.SameSong, neuralReferenceOffset: crossOffset, neuralReferenceDriftPpm: crossDriftPpm,
                            useLiveCursor: swap.SameSong && playerEngine.TotalSeconds > 0,
                            timelineOffsetSamples: timelineOffsetSamples, timelineDriftPpm: timelineDriftPpm,
                            timelineOffsetSampleRate: timelineOffsetSr, invertTimelineMapping: invertTimelineMapping,
                            primedTrackLufs: targetPrimedLufs, preboundLosslessTwin: swap.PreboundTwin,
                            updateLosslessReference: true, armLgsrStandbyDelay: armStandby);
                        engineSwapped = true;
                        swap.Swapped = true;
                    } catch (Exception swapEx) {
                        if (!engineSwapped) {
                            AppLogger.Warn($"HotSwapTrackSeamless fallback: {swapEx.Message}");
                            if (DiagnosticFlightRecorderService.IsRecording) {
                                try {
                                    DiagnosticFlightRecorderService.RecordEvent(
                                        "variant_hotswap", "AUDIO",
                                        $"ok=false codec={swap.ReadyTrack.Codec} sr={swap.ReadyTrack.SampleRate} err={DiagnosticRecorderSecurity.SanitizeText(swapEx.Message)}");
                                } catch { }
                            }
                            swap.Swapped = false;
                        } else {
                            AppLogger.Warn($"Post-hotswap resource transfer warning: {swapEx.Message}");
                        }
                    }

                    if (engineSwapped) {
                        RetainedMediaSessionState committedState = new(
                            swap.NewFile, swap.BestTrack, swap.NewDecodedTrueHD, swap.NewTrueHDSession, swap.NewFallbackDir,
                            swap.PreboundTwin, swap.Meta, swap.TargetVariant.ContentUri);
                        swap.CommittedRetainedState = committedState;
                        UniversalLosslessTwinProvider twinToReleaseAfterEngine = swap.PreboundTwin;
                        Action postEngineTwinCleanup = (twinToReleaseAfterEngine != null && twinSnap != null)
                            ? () => twinSnap.ReleasePinnedLosslessTwin(twinToReleaseAfterEngine, disposeIfUnused: true)
                            : null;
                        bool deferredToEngineTeardown = false;
                        try {
                            swap.CommittedToRetained = ui.PlaybackStateManager == null ||
                                ui.PlaybackStateManager.CommitHotSwapStateLocked(
                                    playerEngine, committedState, swap.ExpectedTrackLoadEpoch,
                                    out swap.CommittedEpoch, out swap.PreviousRetainedSnap,
                                    postEngineTwinCleanup, out deferredToEngineTeardown);
                        } catch (Exception commitEx) {
                            AppLogger.Warn($"CommitHotSwapStateLocked post-swap warning: {commitEx.Message}");
                            swap.CommittedToRetained = false;
                        }
                        if (deferredToEngineTeardown && postEngineTwinCleanup != null) {
                            swap.PreboundTwin = null;
                        }
                        if (swap.CommittedToRetained && (ui.PlaybackStateManager == null || ui.PlaybackStateManager.TrackLoadEpoch == swap.ExpectedTrackLoadEpoch)) {
                            (swap.SwappedOldFile, swap.SwappedOldDecoded, swap.SwappedOldFallback, swap.SwappedOldTrueHDSession) =
                                (bindingSnap ?? TrackBinding).SwapEngineOwnedResources(
                                    swap.NewFile, swap.NewDecodedTrueHD, swap.NewFallbackDir, swap.NewTrueHDSession, swap.ExpectedTrackLoadEpoch);
                            ui.ShellState.lastLoudnessMeasuredPath = swap.TargetResolvedPath ?? "";
                        }
                        bool engineRetained = swap.CommittedToRetained && ui.PlaybackStateManager != null && ReferenceEquals(ui.PlaybackStateManager.Engine, playerEngine);
                        bool isDetachingNow;
                        try {
                            isDetachingNow = ui.ShellState.uiDestroyed || host.IsFinishing || host.IsDestroyed;
                        } catch {
                            isDetachingNow = true;
                        }
                        bool canBypassUiDestroyed = engineRetained && (isDetachingNow || !OwnsSessionDirect());
                        bool genStale = swap.Generation != Volatile.Read(ref ui.ShellState.variantSwitchGeneration);
                        bool postSwapStale = !swap.CommittedToRetained || genStale || (!canBypassUiDestroyed && (swap.SwapCt.IsCancellationRequested || isDetachingNow));
                        if (postSwapStale) {
                            if (!swap.CommittedToRetained || (!canBypassUiDestroyed && isDetachingNow)) {
                                try { if (playerEngine != null) playerEngine.IsPlaying = false; } catch { }
                            }
                            swap.StaleAfterEngineBind = true;
                        }
                        if (!postSwapStale && DiagnosticFlightRecorderService.IsRecording) {
                            try {
                                DiagnosticFlightRecorderService.RecordEvent(
                                    "variant_hotswap", "AUDIO",
                                    $"ok=true codec={swap.ReadyTrack.Codec} sr={swap.ReadyTrack.SampleRate} sameSong={swap.SameSong} liveSec={swap.LiveSec:0.00} offsetSamples={timelineOffsetSamples:0.0} driftPpm={timelineDriftPpm:0.0} primedLufs={targetPrimedLufs:0.0} twin={(swap.PreboundTwin != null)} standby={armStandby}");
                            } catch { }
                        }
                    }
                }
            } catch (Exception ex) when (ex is System.OperationCanceledException || ex is ObjectDisposedException) {
                if (!engineSwapped && !swap.Swapped) {
                    return AbortUncommittedSwap();
                }
                swap.StaleAfterEngineBind = true;
            } finally {
                if (lockAcquired) {
                    try { ui.ShellState.variantSwapLock.Release(); } catch { }
                }
            }
        }
        return (!swap.Swapped && IsStale()) ? AbortUncommittedSwap() : true;
    }

    /// <summary>Commits or rolls back a background variant swap when the activity was detached or superseded.</summary>
    public void HandleDetachedVariantSwapOnUi(VariantSwapState swap, MediaTrackBindingController bindingSnap = null, MediaTrueHdFallbackController trueHdSnap = null, CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController twinSnap = null) =>
        MediaVariantSwapCleanupHelper.HandleDetachedVariantSwapOnUi(ui, swap, bindingSnap, trueHdSnap, twinSnap);

    /// <summary>Applies a completed background variant swap onto UI widgets, notification, neural/LGSR state, and cleans old handles.</summary>
    public void ApplyVariantSwapResultOnUi(VariantSwapState swap, MediaTrackBindingController bindingSnap = null, MediaTrueHdFallbackController trueHdSnap = null, CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController twinSnap = null) {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        PlaybackStateManager playbackStateManager = ui.PlaybackStateManager;
        bool epochStale = swap.Swapped && playbackStateManager != null && (!ReferenceEquals(playbackStateManager.Engine, playerEngine) || playbackStateManager.EngineMediaEpoch != swap.CommittedEpoch);
        if (swap.StaleAfterEngineBind || epochStale || !IsActiveOwnerDirect() || swap.Generation != Volatile.Read(ref ui.ShellState.variantSwitchGeneration) || swap.ReadyTrack == null) {
            HandleDetachedVariantSwapOnUi(swap, bindingSnap, trueHdSnap, twinSnap);
            return;
        }
        MediaTrackBindingController binding = bindingSnap ?? TrackBinding;
        MediaTrueHdFallbackController trueHd = trueHdSnap ?? TrueHdFallback;
        twinSnap ??= ui.Controllers.Get<CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController>();
        try {

        // Preserve high-res artwork & synced lyrics from current song to prevent visual flash
        if (swap.Meta != null && swap.SameSong) {
            if (!swap.Meta.HasEmbeddedArtwork && swap.PrevMetaSnap != null && CavernizeAndroid.Ui.Music.MusicNowPlayingController.IsBitmapUsable(swap.PrevMetaSnap.ArtworkBitmap)) {
                Bitmap unusedProcedural = swap.Meta.ArtworkBitmap;
                swap.Meta.ArtworkBitmap = swap.PrevMetaSnap.ArtworkBitmap;
                if (unusedProcedural != null && !ReferenceEquals(unusedProcedural, swap.Meta.ArtworkBitmap)) {
                    try {
                        if (unusedProcedural.Handle != IntPtr.Zero && !unusedProcedural.IsRecycled) unusedProcedural.Dispose();
                    } catch { }
                }
                swap.Meta.HasEmbeddedArtwork = swap.PrevMetaSnap.HasEmbeddedArtwork;
                swap.Meta.PrimaryAccent = swap.PrevMetaSnap.PrimaryAccent;
                swap.Meta.SecondaryAccent = swap.PrevMetaSnap.SecondaryAccent;
            }
            if ((swap.Meta.Lyrics == null || !swap.Meta.Lyrics.HasLyrics) && swap.PrevMetaSnap?.Lyrics?.HasLyrics == true) {
                swap.Meta.Lyrics = swap.PrevMetaSnap.Lyrics;
            }
            if (string.IsNullOrWhiteSpace(swap.Meta.Title)) swap.Meta.Title = swap.PrevMetaSnap?.Title;
            if (string.IsNullOrWhiteSpace(swap.Meta.Artist)) swap.Meta.Artist = swap.PrevMetaSnap?.Artist;
            if (string.IsNullOrWhiteSpace(swap.Meta.Album)) swap.Meta.Album = swap.PrevMetaSnap?.Album;
        }

        if (!swap.Swapped) {
            // Safe fallback if seamless swap couldn't initialize
            trueHd?.OffloadBackgroundCleanup(oldDecoded: swap.NewDecodedTrueHD, oldDir1: swap.NewTrueHDSession);
            ui.ShellState.pendingSeekAfterLoadSeconds = swap.LiveSec > 0.25 ? swap.LiveSec : -1;
            ui.ShellState.pendingAutoPlayAfterLoad = swap.WasPlaying;
            ui.ShellState.activeFallbackSessionDir = swap.NewFallbackDir;
            binding.OpenContent(swap.NewFile, swap.Meta);
            ui.ShellState.pendingAutoPlayAfterLoad = false;
            return;
        }

        MediaArtworkMetadata oldMeta = ui.ShellState.currentMediaMeta;
        AudioFile oldFile = host.LoadedFile;
        ExternalDecodedTrack oldDecoded = ui.ShellState.decodedTrueHDTrack;
        string oldTrueHDSession = ui.ShellState.activeTrueHDSessionDir;
        string oldFallback = ui.ShellState.activeFallbackSessionDir;

        UniversalLosslessTwinProvider oldTwin = ui.ShellState.activeLosslessTwin;
        bool hasPreboundTwin = swap.PreboundTwin != null && swap.PreboundTwin.HasSyncedLosslessTwin;

        // Update active references without stopping AudioTrack or tearing down playback
        ui.ShellState.lastSyncedMediaEpoch = swap.CommittedEpoch;
        ui.SetLoadedFile(swap.NewFile);
        ui.ShellState.selectedTrack = swap.BestTrack;
        ui.ShellState.decodedTrueHDTrack = swap.NewDecodedTrueHD;
        ui.ShellState.activeTrueHDSessionDir = swap.NewTrueHDSession;
        ui.ShellState.activeFallbackSessionDir = swap.NewFallbackDir;
        ui.ShellState.activeLosslessTwin = hasPreboundTwin ? swap.PreboundTwin : null;
        ui.ShellState.currentMediaMeta = swap.Meta;
        ui.ShellState.currentMediaUri = swap.TargetVariant.ContentUri;
        ui.Sound.SpatialV42.SyncTrackLyricsMoodToEngine();
        ui.SetLiveTrackSourceItems();
        ui.Shell.Events.SyncRetainedMediaStateToService();
        bool engineLive = playbackStateManager == null || ReferenceEquals(playbackStateManager.Engine, playerEngine);
        if (oldTwin != null && !ReferenceEquals(oldTwin, ui.ShellState.activeLosslessTwin) &&
            !(engineLive && ReferenceEquals(oldTwin, playerEngine?.SceneHub?.ActiveLosslessReference)) &&
            twinSnap?.IsTwinRetainedOrPinned(oldTwin) != true) {
            try { oldTwin.Dispose(); } catch { }
        }

        // Keep current stage mode (Cover or Lyrics) intact without flashing
        if (swap.SameSong && swap.Meta?.HasVideo != true && ui.Music.Core.MusicStageMode != CavernizeAndroid.Ui.PlayerStageMode.Video) {
            ui.MusicRefs.lastStageBoundPath = swap.Meta?.SourceMediaPath ?? swap.NewFile.Path ?? "";
        }

        if (swap.WasPlaying && !playerEngine.IsPlaying) {
            bool focusOk = playbackStateManager == null || playbackStateManager.PrepareForPlaybackStart(
                playerEngine.CurrentSeconds, playerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? host.LoadedFile?.Path, ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName, ui.AudioOutput?.Diagnostics.SampleRate ?? 48000);
            if (focusOk) {
                playerEngine.IsPlaying = true;
                ui.AudioOutput.Start();
            } else {
                AppLogger.Warn("AUDIO", "SwitchActiveTrackVariant: audio focus denied by system.");
            }
        } else if (playerEngine.IsPlaying) {
            playbackStateManager?.NotifyPlaybackStateChanged(
                true, playerEngine.CurrentSeconds, playerEngine.TotalSeconds,
                ui.ShellState.currentMediaUri?.ToString() ?? host.LoadedFile?.Path, ui.ShellState.currentMediaMeta?.Title,
                ui.AudioDeviceProfileManager?.CurrentDevice?.DisplayName, ui.AudioOutput?.Diagnostics.SampleRate ?? 48000, hasSession: true);
        }
        if (swap.Meta?.HasVideo == true) {
            ui.Music.Core.MusicVideoStage?.SeekTo(swap.LiveSec);
        }

        binding.EnsureActiveQueueForCurrentFile(swap.TargetPath);
        ui.Shell.RootLayout.SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(swap.Meta?.Title) ? swap.Meta.Title : Path.GetFileName(swap.NewFile.Path));
        string details = string.Join(" | ", swap.ReadyTrack.Details.Select(d => $"{d.property}: {d.value}"));
        ui.Shell.RootLayout.SetWorkspaceSummaryText($"{swap.ReadyTrack.FormatHeader}\n{details}");

        ui.MediaNotification?.UpdateMetadata(
            !string.IsNullOrWhiteSpace(swap.Meta?.Title) ? swap.Meta.Title : Path.GetFileNameWithoutExtension(swap.NewFile.Path),
            !string.IsNullOrWhiteSpace(swap.Meta?.Artist) ? swap.Meta.Artist : $"Cavernize 3D • {swap.ReadyTrack.FormatHeader}",
            !string.IsNullOrWhiteSpace(swap.Meta?.Album) ? swap.Meta.Album : swap.ReadyTrack.FormatHeader,
            playerEngine.TotalSeconds, swap.Meta?.ArtworkBitmap);
        if (swap.WasPlaying || playerEngine.IsPlaying) {
            ui.MediaNotification?.UpdatePlaybackState(playerEngine.IsPlaying, playerEngine.CurrentSeconds, showNotification: true);
        }

        ui.Shell.Explorer.RebuildInlineTrackList();
        ui.Export.ConverterTrackInfo.RefreshConverterTrackInfo();
        ui.Export.ConverterTrackInfo.RefreshContainerOptions();
        ui.Sound.Transport.SyncPlaybackUi(playerEngine.IsPlaying, playerEngine.CurrentSeconds, playerEngine.TotalSeconds);
        ui.Neural.Twin.SyncNeuralReferenceOffsetForActiveTrack(swap.ReadyTrack);
        if (!(playerEngine?.NeuralStage?.HasPlayableSeparatedStems ?? false)) {
            ui.Neural.PlayAi.TryAutoBindCachedNeuralStemsAsync(swap.ReadyTrack, startupDelayMs: swap.WasPlaying ? 1500 : 0);
        }
        if (hasPreboundTwin) {
            twinSnap?.CancelPendingLosslessTwinDiscovery();
            ui.ShellState.activeLosslessTwin = swap.PreboundTwin;
            ui.ShellState.lastLgsrSyncedPath = swap.TargetResolvedPath;
            ui.ShellState.lastLgsrSyncedConfigHash = swap.LgsrCfgHash;
            playerEngine.LgsrStage.SetActiveTrackLosslessStatus(false);
            ui.Settings.NeuralCache.RefreshLgsrUi();
        } else {
            ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(swap.ReadyTrack, startupDelayMs: swap.WasPlaying ? 4500 : 1200);
        }
        Loader.ScheduleNextTrackLoudnessPreScan(swap.TargetResolvedPath);
        ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.Neural | UiStateDomain.Playback, immediate: true);
        ui.Music.NowPlaying.RefreshMusicPlayerUi();
        ui.Shell.Explorer.ShowToast(string.Format(ui.S["FormatSwitchedToast"], ui.ShellState.preferredFormatVariantKey));

        // Dispose superseded artwork ONLY AFTER committing currentMediaMeta & refreshing UI
        Bitmap oldBmp = oldMeta?.ArtworkBitmap;
        if (oldBmp != null && !ReferenceEquals(oldBmp, ui.ShellState.currentMediaMeta?.ArtworkBitmap)) {
            try {
                if (oldBmp.Handle != IntPtr.Zero && !oldBmp.IsRecycled) oldBmp.Dispose();
            } catch { }
            oldMeta.ArtworkBitmap = null;
        }

        // Clean up previous file/session resources off-UI AFTER engine has atomically switched
        MediaVariantSwapCleanupHelper.OffloadDetachedHandles(ui, trueHd, swap, oldFile, oldDecoded, oldTrueHDSession, oldFallback, null, null, null, null);
        MediaVariantSwapCleanupHelper.OffloadDetachedHandles(ui, trueHd, swap, swap.SwappedOldFile, swap.SwappedOldDecoded, swap.SwappedOldTrueHDSession, swap.SwappedOldFallback, oldFile, oldDecoded, oldTrueHDSession, oldFallback);
        } finally {
            twinSnap?.ReleasePinnedLosslessTwin(swap.PreboundTwin, disposeIfUnused: true);
        }
    }

    /// <summary>Increments the swap generation and signals cancellation on any active variant swap token without disposing it on the UI thread.</summary>
    public void CancelPendingVariantSwaps() {
        Interlocked.Increment(ref ui.ShellState.variantSwitchGeneration);
        if (OwnsSessionDirect() && ui.PlaybackStateManager != null) {
            long newEpoch = ui.PlaybackStateManager.AdvanceTrackLoadEpoch(out long prevMediaEpoch);
            if (ui.ShellState.lastSyncedMediaEpoch == prevMediaEpoch) {
                ui.ShellState.lastSyncedMediaEpoch = newEpoch;
            }
        }
        CancellationTokenSource prev = Interlocked.Exchange(ref ui.ShellState.activeVariantSwapCts, null);
        if (prev != null) {
            try { prev.Cancel(); } catch { }
        }
        ui.Controllers.Get<CavernizeAndroid.Ui.Neural.NeuralTwinAndAlignmentController>()?.CancelPendingLosslessTwinDiscovery();
    }
}
