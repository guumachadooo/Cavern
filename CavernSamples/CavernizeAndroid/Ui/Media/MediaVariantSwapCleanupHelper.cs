using Android.Graphics;

using Cavern.Format;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Neural;

namespace CavernizeAndroid.Ui.Media;

/// <summary>
/// Handles detached/superseded variant-swap commit, epoch-checked external handoff,
/// and off-UI cleanup of superseded file, decoder, temp-session, artwork, and twin handles.
/// </summary>
internal static class MediaVariantSwapCleanupHelper {
    internal static void HandleDetachedVariantSwapOnUi(
        MainUiContext ui,
        VariantSwapState swap,
        MediaTrackBindingController bindingSnap,
        MediaTrueHdFallbackController trueHdSnap,
        NeuralTwinAndAlignmentController twinSnap) {
        MainActivity host = ui.Host;
        PlaybackStateManager playbackStateManager = ui.PlaybackStateManager;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        bool isDetaching = ui.ShellState.uiDestroyed || host.IsFinishing || host.IsDestroyed;
        MediaTrueHdFallbackController trueHd = trueHdSnap ?? (isDetaching ? null : ui.Controllers.GetOrCreate(() => new MediaTrueHdFallbackController(ui)));
        twinSnap ??= ui.Controllers.Get<NeuralTwinAndAlignmentController>();
        bool ownsSession = playbackStateManager == null || playbackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken);
        bool releasePinDisposeIfUnused = true;

        bool IsEngineLive() => playbackStateManager == null ||
            ReferenceEquals(playbackStateManager.Engine, playerEngine) ||
            playbackStateManager.HasPendingEngineTeardown;
        void DisposeUnusedTwin(UniversalLosslessTwinProvider t, UniversalLosslessTwinProvider keep) {
            if (t != null && !ReferenceEquals(t, keep) &&
                !(IsEngineLive() && ReferenceEquals(t, playerEngine?.SceneHub?.ActiveLosslessReference)) &&
                twinSnap?.IsTwinRetainedOrPinned(t) != true) {
                try { t.Dispose(); } catch { }
            }
        }
        void CommitLocal(MediaArtworkMetadata m, UniversalLosslessTwinProvider t) {
            ui.SetLoadedFile(swap.NewFile);
            ui.ShellState.selectedTrack = swap.BestTrack;
            ui.ShellState.decodedTrueHDTrack = swap.NewDecodedTrueHD;
            ui.ShellState.activeTrueHDSessionDir = swap.NewTrueHDSession;
            ui.ShellState.activeFallbackSessionDir = swap.NewFallbackDir;
            ui.ShellState.activeLosslessTwin = t;
            ui.ShellState.currentMediaMeta = m;
            ui.ShellState.currentMediaUri = swap.TargetVariant.ContentUri;
        }

        try {
            if (!swap.Swapped) {
                DisposeBitmapIfNotProtected(swap.Meta, ui.ShellState.currentMediaMeta?.ArtworkBitmap, null);
                trueHd?.OffloadBackgroundCleanup(oldFile: swap.NewFile, oldDecoded: swap.NewDecodedTrueHD, oldDir1: swap.NewTrueHDSession, oldDir2: swap.NewFallbackDir);
                return;
            }
            if (!swap.CommittedToRetained) {
                // PlaybackStateManager.deferredTeardownMedia owns disposing swap.New*/twin after DisposeSafe(eng); dispose unprotected swap.Meta here
                releasePinDisposeIfUnused = false;
                RetainedMediaSessionState liveNow = null;
                playbackStateManager?.TryGetRetainedMediaState(out liveNow);
                DisposeBitmapIfNotProtected(swap.Meta, liveNow?.CurrentMediaMeta?.ArtworkBitmap, ui.ShellState.currentMediaMeta?.ArtworkBitmap);
                RetainedMediaSessionState skip = liveNow ?? swap.PreviousRetainedSnap;
                OffloadDetachedHandles(ui, trueHd, swap, swap.SwappedOldFile, swap.SwappedOldDecoded, swap.SwappedOldTrueHDSession, swap.SwappedOldFallback,
                    skip?.LoadedFile, skip?.DecodedTrueHDTrack, skip?.ActiveTrueHDSessionDir, skip?.ActiveFallbackSessionDir);
                return;
            }

            // swap.CommittedToRetained == true -> swap.New* is owned by playerEngine/retainedMediaState unless superseded (!epochCurrent)
            RetainedMediaSessionState liveRetainedNow = null;
            playbackStateManager?.TryGetRetainedMediaState(out liveRetainedNow);
            bool engineAlive = playbackStateManager == null || ReferenceEquals(playbackStateManager.Engine, playerEngine);
            bool hasPendingTeardown = !engineAlive && playbackStateManager.HasPendingEngineTeardown;
            bool trackEpochCurrent = playbackStateManager == null || playbackStateManager.TrackLoadEpoch == swap.ExpectedTrackLoadEpoch;
            bool epochCurrent = playbackStateManager == null || (engineAlive && trackEpochCurrent && playbackStateManager.EngineMediaEpoch == swap.CommittedEpoch);
            UniversalLosslessTwinProvider nextTwin = swap.PreboundTwin;
            MediaArtworkMetadata nextMeta = swap.CommittedRetainedState?.CurrentMediaMeta ?? swap.Meta ?? ui.ShellState.currentMediaMeta;
            RetainedMediaSessionState prevRetained = swap.PreviousRetainedSnap;

            RetainedMediaSessionState protect = engineAlive ? liveRetainedNow : null;
            Bitmap protectBmpA = protect?.CurrentMediaMeta?.ArtworkBitmap;
            Bitmap protectBmpB = ownsSession ? ui.ShellState.currentMediaMeta?.ArtworkBitmap : null;
            bool notifiedUi = false;

            if (epochCurrent) {
                if (ownsSession) {
                    ui.ShellState.lastSyncedMediaEpoch = swap.CommittedEpoch;
                    DisposeSupersededBitmaps(nextMeta?.ArtworkBitmap, protectBmpA, swap.PrevMetaSnap, prevRetained?.CurrentMediaMeta);
                    DisposeUnusedTwin(prevRetained?.ActiveLosslessTwin, nextTwin);
                    CommitLocal(nextMeta, nextTwin);
                } else if (playbackStateManager != null && swap.CommittedRetainedState != null) {
                    notifiedUi = playbackStateManager.NotifyExternalMediaSwapped(swap.CommittedRetainedState, prevRetained, swap.CommittedEpoch);
                    if (!notifiedUi) {
                        DisposeSupersededBitmaps(nextMeta?.ArtworkBitmap, protectBmpA, swap.PrevMetaSnap, prevRetained?.CurrentMediaMeta);
                        DisposeUnusedTwin(prevRetained?.ActiveLosslessTwin, nextTwin);
                        CommitLocal(nextMeta, nextTwin);
                    } else {
                        // Active UI owner accepted handoff and owns PreboundTwin + superseded cleanup against its live RenderQueue.
                        releasePinDisposeIfUnused = false;
                    }
                }
            } else {
                // Stale epoch or post-bind cancellation: dispose superseded bitmaps/twins not active in Track 2 or retained/pinned.
                DisposeSupersededBitmaps(protectBmpA ?? protectBmpB, protectBmpB, swap.PrevMetaSnap, prevRetained?.CurrentMediaMeta, swap.Meta, swap.CommittedRetainedState?.CurrentMediaMeta);
                UniversalLosslessTwinProvider keepTwin = protect?.ActiveLosslessTwin ?? (ownsSession ? ui.ShellState.activeLosslessTwin : null);
                DisposeUnusedTwin(prevRetained?.ActiveLosslessTwin, keepTwin);
                DisposeUnusedTwin(swap.ActiveTwinSnap, keepTwin);
                if (ReferenceEquals(swap.PreboundTwin, keepTwin) || ((engineAlive || hasPendingTeardown) && ReferenceEquals(swap.PreboundTwin, playerEngine?.SceneHub?.ActiveLosslessReference))) {
                    releasePinDisposeIfUnused = false;
                }
            }

            if (!notifiedUi) {
                bool activeUiOwnsPrevRetained = !ownsSession && !epochCurrent && prevRetained != null;
                AudioFile skipOldF = activeUiOwnsPrevRetained ? prevRetained.LoadedFile : protect?.LoadedFile;
                ExternalDecodedTrack skipOldD = activeUiOwnsPrevRetained ? prevRetained.DecodedTrueHDTrack : protect?.DecodedTrueHDTrack;
                string skipOldT = activeUiOwnsPrevRetained ? prevRetained.ActiveTrueHDSessionDir : protect?.ActiveTrueHDSessionDir;
                string skipOldFb = activeUiOwnsPrevRetained ? prevRetained.ActiveFallbackSessionDir : protect?.ActiveFallbackSessionDir;
                OffloadDetachedHandles(ui, trueHd, swap, swap.SwappedOldFile, swap.SwappedOldDecoded, swap.SwappedOldTrueHDSession, swap.SwappedOldFallback,
                    skipOldF, skipOldD, skipOldT, skipOldFb);
                if (!activeUiOwnsPrevRetained && prevRetained != null && !ReferenceEquals(prevRetained, protect)) {
                    AudioFile prevF = ReferenceEquals(prevRetained.LoadedFile, protect?.LoadedFile) ? null : prevRetained.LoadedFile;
                    ExternalDecodedTrack prevD = ReferenceEquals(prevRetained.DecodedTrueHDTrack, protect?.DecodedTrueHDTrack) ? null : prevRetained.DecodedTrueHDTrack;
                    string prevT = string.Equals(prevRetained.ActiveTrueHDSessionDir, protect?.ActiveTrueHDSessionDir, StringComparison.Ordinal) ? null : prevRetained.ActiveTrueHDSessionDir;
                    string prevFb = string.Equals(prevRetained.ActiveFallbackSessionDir, protect?.ActiveFallbackSessionDir, StringComparison.Ordinal) ? null : prevRetained.ActiveFallbackSessionDir;
                    OffloadDetachedHandles(ui, trueHd, swap, prevF, prevD, prevT, prevFb,
                        swap.SwappedOldFile, swap.SwappedOldDecoded, swap.SwappedOldTrueHDSession, swap.SwappedOldFallback);
                }
                if (!epochCurrent && playbackStateManager != null) {
                    bool deferBehindTeardown = hasPendingTeardown ||
                        (!ReferenceEquals(playbackStateManager.Engine, playerEngine) && playbackStateManager.HasPendingEngineTeardown);
                    if (deferBehindTeardown) {
                        releasePinDisposeIfUnused = false;
                        UniversalLosslessTwinProvider deferredTwin = swap.PreboundTwin;
                        Action postTwinCleanup = null;
                        if (deferredTwin != null && twinSnap != null) {
                            swap.PreboundTwin = null;
                            postTwinCleanup = () => twinSnap.ReleasePinnedLosslessTwin(deferredTwin, disposeIfUnused: true);
                        }
                        AudioFile defFile = (swap.NewFile != null && ui.RenderQueue?.Jobs.FirstOrDefault(x => x.IsUsingFile(swap.NewFile)) == null) ? swap.NewFile : null;
                        ExternalDecodedTrack defDecoded = (swap.NewDecodedTrueHD != null && trueHd?.IsSessionProtectedByQueue(swap.NewTrueHDSession) != true) ? swap.NewDecodedTrueHD : null;
                        string defTrueHd = (!string.IsNullOrEmpty(swap.NewTrueHDSession) && trueHd?.IsSessionProtectedByQueue(swap.NewTrueHDSession) != true) ? swap.NewTrueHDSession : null;
                        string defFallback = (!string.IsNullOrEmpty(swap.NewFallbackDir) && trueHd?.IsSessionProtectedByQueue(swap.NewFallbackDir) != true) ? swap.NewFallbackDir : null;
                        RetainedMediaSessionState deferredState = new(
                            defFile, swap.BestTrack, defDecoded, defTrueHd, defFallback,
                            ActiveLosslessTwin: twinSnap == null ? deferredTwin : null,
                            CurrentMediaMeta: null,
                            CurrentMediaUri: swap.TargetVariant?.ContentUri);
                        playbackStateManager.EnqueueDeferredMediaCleanup(playerEngine, deferredState, postTwinCleanup);
                    } else {
                        OffloadDetachedHandles(ui, trueHd, swap, swap.NewFile, swap.NewDecodedTrueHD, swap.NewTrueHDSession, swap.NewFallbackDir,
                            protect?.LoadedFile, protect?.DecodedTrueHDTrack, protect?.ActiveTrueHDSessionDir, protect?.ActiveFallbackSessionDir,
                            protectNew: false);
                    }
                }
            }
        } finally {
            twinSnap?.ReleasePinnedLosslessTwin(swap.PreboundTwin, disposeIfUnused: releasePinDisposeIfUnused);
        }
    }

    internal static void OffloadDetachedHandles(
        MainUiContext ui,
        MediaTrueHdFallbackController trueHd,
        VariantSwapState swap,
        AudioFile f,
        ExternalDecodedTrack d,
        string tDir,
        string fDir,
        AudioFile skipF,
        ExternalDecodedTrack skipD,
        string skipT,
        string skipFDir,
        bool protectNew = true) {
        if (trueHd == null) {
            return;
        }
        AudioFile cleanFile = (f != null && !ReferenceEquals(f, skipF) && !ReferenceEquals(f, ui.Host.LoadedFile) &&
            (!protectNew || !ReferenceEquals(f, swap.NewFile)) && ui.RenderQueue?.Jobs.FirstOrDefault(x => x.IsUsingFile(f)) == null) ? f : null;
        ExternalDecodedTrack cleanDecoded = (d != null && !ReferenceEquals(d, skipD) && !ReferenceEquals(d, ui.ShellState.decodedTrueHDTrack) &&
            (!protectNew || !ReferenceEquals(d, swap.NewDecodedTrueHD)) && !trueHd.IsSessionProtectedByQueue(tDir)) ? d : null;
        string cleanTrueHd = (!string.IsNullOrEmpty(tDir) && !string.Equals(tDir, skipT, StringComparison.Ordinal) &&
            !string.Equals(tDir, ui.ShellState.activeTrueHDSessionDir, StringComparison.Ordinal) &&
            (!protectNew || !string.Equals(tDir, swap.NewTrueHDSession, StringComparison.Ordinal)) && !trueHd.IsSessionProtectedByQueue(tDir)) ? tDir : null;
        string cleanFallback = (!string.IsNullOrEmpty(fDir) && !string.Equals(fDir, skipFDir, StringComparison.Ordinal) &&
            !string.Equals(fDir, ui.ShellState.activeFallbackSessionDir, StringComparison.Ordinal) &&
            (!protectNew || !string.Equals(fDir, swap.NewFallbackDir, StringComparison.Ordinal)) && !trueHd.IsSessionProtectedByQueue(fDir)) ? fDir : null;
        trueHd.OffloadBackgroundCleanup(oldFile: cleanFile, oldDecoded: cleanDecoded, oldDir1: cleanTrueHd, oldDir2: cleanFallback);
    }

    static void DisposeBitmapIfNotProtected(MediaArtworkMetadata meta, Bitmap keepA, Bitmap keepB) {
        Bitmap bmp = meta?.ArtworkBitmap;
        if (bmp != null && !ReferenceEquals(bmp, keepA) && !ReferenceEquals(bmp, keepB)) {
            try {
                if (bmp.Handle != IntPtr.Zero && !bmp.IsRecycled) bmp.Dispose();
            } catch { }
            meta.ArtworkBitmap = null;
        }
    }

    static void DisposeSupersededBitmaps(Bitmap keepA, Bitmap keepB, params MediaArtworkMetadata[] candidates) {
        foreach (MediaArtworkMetadata meta in candidates) {
            DisposeBitmapIfNotProtected(meta, keepA, keepB);
        }
    }
}
