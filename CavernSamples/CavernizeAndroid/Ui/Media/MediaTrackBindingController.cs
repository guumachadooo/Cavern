using Android.Content;
using Android.Graphics;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Music;
using CavernizeAndroid.Ui.Shell;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Media;

/// <summary>
/// Manages loaded <see cref="AudioFile"/> ownership, track selection, metadata/subtitle discovery,
/// playback queue resolution, and off-UI track binding to the player engine.
/// </summary>
public sealed class MediaTrackBindingController {
    static readonly Lazy<Android.OS.Handler> MainLooperMetaHandler = new(() => new Android.OS.Handler(Android.OS.Looper.MainLooper!));
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MediaTrackBindingController"/> bound to <paramref name="ui"/>.</summary>
    public MediaTrackBindingController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MediaTrueHdFallbackController TrueHdFallback => ui.Controllers.GetOrCreate(() => new MediaTrueHdFallbackController(ui));
    MediaVariantSwitchController VariantSwitch => ui.Controllers.GetOrCreate(() => new MediaVariantSwitchController(ui));
    bool IsActiveOwnerDirect() => ui.IsUiAlive && (ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken));

    /// <summary>Atomically swaps the engine-owned file, decoded TrueHD track, and temp directories under <c>trackResourceLock</c>.</summary>
    public (AudioFile oldFile, ExternalDecodedTrack oldDecoded, string oldFallbackDir, string oldTrueHdSession)
        SwapEngineOwnedResources(
            AudioFile newFile,
            ExternalDecodedTrack newDecoded,
            string newFallbackDir,
            string newTrueHdSession,
            long? expectedTrackLoadEpoch = null) {
        lock (ui.ShellState.trackResourceLock) {
            if (expectedTrackLoadEpoch.HasValue && ui.PlaybackStateManager != null &&
                ui.PlaybackStateManager.TrackLoadEpoch != expectedTrackLoadEpoch.Value) {
                return (null, null, null, null);
            }
            var prev = (ui.ShellState.engineOwnedFile, ui.ShellState.engineOwnedDecodedTrueHD, ui.ShellState.engineOwnedFallbackDir, ui.ShellState.engineOwnedTrueHDSession);
            ui.ShellState.engineOwnedFile = newFile;
            ui.ShellState.engineOwnedDecodedTrueHD = newDecoded;
            ui.ShellState.engineOwnedFallbackDir = newFallbackDir;
            ui.ShellState.engineOwnedTrueHDSession = newTrueHdSession;
            return prev;
        }
    }

    /// <summary>Atomically clears and returns the current engine-owned resources.</summary>
    public (AudioFile oldFile, ExternalDecodedTrack oldDecoded, string oldFallbackDir, string oldTrueHdSession)
        TakeEngineOwnedResources() => SwapEngineOwnedResources(null, null, null, null);

    /// <summary>Binds an already-opened <paramref name="file"/> without pre-extracted metadata.</summary>
    public void OpenContent(AudioFile file) => OpenContent(file, null);

    /// <summary>Binds an opened <paramref name="file"/> and optional <paramref name="meta"/>, cleaning up superseded resources off-UI.</summary>
    public void OpenContent(AudioFile file, MediaArtworkMetadata meta) {
        MainActivity host = ui.Host;
        ui.PlaybackStateManager?.AdvanceTrackLoadEpoch();
        ui.Media.Variant.CancelPendingVariantSwaps();
        AudioFile prevFile = host.LoadedFile;
        ExternalDecodedTrack prevDecoded = ui.ShellState.decodedTrueHDTrack;
        string prevTrueHDSession = ui.ShellState.activeTrueHDSessionDir;
        ui.Sound.Transport.StopPlayback();
        var prevOwned = TakeEngineOwnedResources();
        MediaArtworkMetadata prevMeta = ui.ShellState.currentMediaMeta;
        bool deferMetaExtract = meta == null && !string.IsNullOrEmpty(file?.Path);
        ui.ShellState.currentMediaMeta = meta ?? (deferMetaExtract
            ? new MediaArtworkMetadata {
                Title = Path.GetFileNameWithoutExtension(file.Path),
                SourceMediaPath = file.Path
            }
            : null);

        ui.SetLoadedFile(file);
        ui.Shell.RootLayout.SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileName(file.Path));
        AppLogger.Info($"Opened file: '{file.Path}', tracks={file.Tracks.Count}, embeddedArt={ui.ShellState.currentMediaMeta?.HasEmbeddedArtwork}");

        if (file.Tracks.Count > 0) {
            CavernizeTrack best = file.Tracks
                .Where(x => x.Codec != Codec.Unknown && x.Supported)
                .OrderBy(x => x.Codec)
                .FirstOrDefault() ?? file.Tracks[0];
            host.SelectedTrack = best;
        } else {
            host.SelectedTrack = null;
        }

        // Track current engine-owned handles AFTER StopPlayback & SelectedTrack binding
        SwapEngineOwnedResources(file, ui.ShellState.decodedTrueHDTrack, ui.ShellState.activeFallbackSessionDir, ui.ShellState.activeTrueHDSessionDir);
        ui.Shell.Events.SyncRetainedMediaStateToService();

        // D7: deterministically dispose superseded container/file handles off-UI AFTER playerEngine stopped/detached
        ExternalDecodedTrack supersededDecoded = (prevDecoded != null && !ReferenceEquals(prevDecoded, ui.ShellState.decodedTrueHDTrack) && !TrueHdFallback.IsSessionProtectedByQueue(prevTrueHDSession))
            ? prevDecoded
            : null;
        AudioFile supersededFile = (prevFile != null && !ReferenceEquals(prevFile, file) && ui.RenderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevFile)) == null)
            ? prevFile
            : null;
        TrueHdFallback.OffloadBackgroundCleanup(oldFile: supersededFile, oldDecoded: supersededDecoded);

        ExternalDecodedTrack ownedOldDecoded = (prevOwned.oldDecoded != null &&
            !ReferenceEquals(prevOwned.oldDecoded, prevDecoded) &&
            !ReferenceEquals(prevOwned.oldDecoded, ui.ShellState.decodedTrueHDTrack) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldDecoded
            : null;
        AudioFile ownedOldFile = (prevOwned.oldFile != null &&
            !ReferenceEquals(prevOwned.oldFile, prevFile) &&
            !ReferenceEquals(prevOwned.oldFile, file) &&
            ui.RenderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevOwned.oldFile)) == null)
            ? prevOwned.oldFile
            : null;
        string ownedOldTrueHd = (!string.IsNullOrEmpty(prevOwned.oldTrueHdSession) &&
            !string.Equals(prevOwned.oldTrueHdSession, prevTrueHDSession, StringComparison.Ordinal) &&
            !string.Equals(prevOwned.oldTrueHdSession, ui.ShellState.activeTrueHDSessionDir, StringComparison.Ordinal) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldTrueHdSession
            : null;
        string ownedOldFallback = (!string.IsNullOrEmpty(prevOwned.oldFallbackDir) &&
            !string.Equals(prevOwned.oldFallbackDir, ui.ShellState.activeFallbackSessionDir, StringComparison.Ordinal) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldFallbackDir))
            ? prevOwned.oldFallbackDir
            : null;
        TrueHdFallback.OffloadBackgroundCleanup(oldFile: ownedOldFile, oldDecoded: ownedOldDecoded, oldDir1: ownedOldTrueHd, oldDir2: ownedOldFallback);

        ui.ShellState.discoveredSubtitles = [];
        ui.ShellState.activeSubtitleTrackId = null;
        ui.ShellState.activeSubtitleCues = [];
        ui.Music.Core.MusicVideoStage?.SetSubtitles(ui.ShellState.activeSubtitleCues);
        if (deferMetaExtract) {
            string extractPath = file.Path;
            string extractName = Path.GetFileName(extractPath);
            AudioFile targetFile = file;
            long expectedEpoch = ui.ShellState.lastSyncedMediaEpoch;
            long expectedTrackEpoch = ui.PlaybackStateManager?.TrackLoadEpoch ?? 0L;
            _ = Task.Run(() => {
                MediaArtworkMetadata extracted = MediaMetadataHelper.Extract(host, null, extractPath, extractName);
                if (!ui.IsUiAlive) {
                    MediaLoaderController.DisposeBitmapSafe(extracted);
                    return;
                }
                bool postOk = false;
                try {
                    postOk = MainLooperMetaHandler.Value.Post(() => {
                        if (!IsActiveOwnerDirect() || !ReferenceEquals(host.LoadedFile, targetFile) ||
                            (ui.PlaybackStateManager != null &&
                                (ui.PlaybackStateManager.EngineMediaEpoch != expectedEpoch ||
                                 ui.PlaybackStateManager.TrackLoadEpoch != expectedTrackEpoch))) {
                            MediaLoaderController.DisposeBitmapSafe(extracted);
                            return;
                        }
                        MediaArtworkMetadata stale = ui.ShellState.currentMediaMeta;
                        ui.ShellState.currentMediaMeta = extracted;
                        ui.Shell.Events.SyncRetainedMediaStateToService(forceOverwrite: false);
                        ui.Controllers.Get<MainRootLayoutController>()?.SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(extracted?.Title)
                            ? extracted.Title
                            : Path.GetFileName(targetFile.Path));
                        if (extracted?.HasVideo == true) {
                            StartBackgroundSubtitleDiscovery(targetFile.Path);
                        }
                        ui.Controllers.Get<MusicModalsOnlineController>()?.StartBackgroundOnlineEnrichment(extracted);
                        ui.Controllers.Get<MusicNowPlayingController>()?.RefreshMusicPlayerUi();
                        Bitmap staleBmp = stale?.ArtworkBitmap;
                        if (stale != null && !ReferenceEquals(stale, extracted) &&
                            staleBmp != null && !ReferenceEquals(staleBmp, ui.ShellState.currentMediaMeta?.ArtworkBitmap)) {
                            try {
                                if (staleBmp.Handle != IntPtr.Zero && !staleBmp.IsRecycled) staleBmp.Dispose();
                            } catch { }
                            stale.ArtworkBitmap = null;
                        }
                    });
                } catch {
                    postOk = false;
                }
                if (!postOk) {
                    MediaLoaderController.DisposeBitmapSafe(extracted);
                }
            });
        } else {
            if (ui.ShellState.currentMediaMeta?.HasVideo == true) {
                StartBackgroundSubtitleDiscovery(file?.Path);
            }
            ui.Music.OnlineModals.StartBackgroundOnlineEnrichment(ui.ShellState.currentMediaMeta);
        }
        ui.Music.NowPlaying.RefreshMusicPlayerUi();
        Bitmap prevBmp = prevMeta?.ArtworkBitmap;
        if (prevMeta != null && !ReferenceEquals(prevMeta, ui.ShellState.currentMediaMeta) &&
            prevBmp != null && !ReferenceEquals(prevBmp, ui.ShellState.currentMediaMeta?.ArtworkBitmap)) {
            try {
                if (prevBmp.Handle != IntPtr.Zero && !prevBmp.IsRecycled) prevBmp.Dispose();
            } catch { }
            prevMeta.ArtworkBitmap = null;
        }
    }

    /// <summary>Discovers embedded and external subtitle tracks on a background worker for video content.</summary>
    public void StartBackgroundSubtitleDiscovery(string fallbackPath) {
        MainActivity host = ui.Host;
        AudioFile targetFile = host.LoadedFile;
        long expectedTrackEpoch = ui.PlaybackStateManager?.TrackLoadEpoch ?? 0L;
        string mediaPath = ui.ShellState.currentMediaMeta?.SourceMediaPath;
        if (string.IsNullOrEmpty(mediaPath)) mediaPath = fallbackPath;
        string title = ui.ShellState.currentMediaMeta?.Title ?? "";
        Android.Net.Uri uriSnap = ui.ShellState.currentMediaUri;
        Task.Run(() => {
            List<SubtitleTrackInfo> tracks = SubtitleService.DiscoverTracks(host, uriSnap, mediaPath, title, ui.Ffmpeg);
            ui.RunOnUiThreadSafe(() => {
                if (!IsActiveOwnerDirect() ||
                    !ReferenceEquals(host.LoadedFile, targetFile) ||
                    (ui.PlaybackStateManager != null && ui.PlaybackStateManager.TrackLoadEpoch != expectedTrackEpoch)) {
                    return;
                }
                ui.ShellState.discoveredSubtitles = tracks;
                // Auto-enable first external subtitle if found alongside video
                SubtitleTrackInfo autoExt = tracks.FirstOrDefault(t => !string.IsNullOrEmpty(t.ExternalFilePath));
                if (autoExt != null && string.IsNullOrEmpty(ui.ShellState.activeSubtitleTrackId)) {
                    ui.Controllers.Get<MusicVolumeAndSubtitleController>()?.SelectSubtitleTrack(autoExt);
                }
            });
        });
    }

    /// <summary>Returns the decoded TrueHD replacement track when available, otherwise the selected source track.</summary>
    public CavernizeTrack GetActiveTrack() => ui.ShellState.decodedTrueHDTrack ?? ui.ShellState.selectedTrack;

    /// <summary>Builds or updates an album/folder playback queue from a preloaded library <paramref name="snap"/>.</summary>
    public static bool TryBuildQueueFromSnapshot(
        MediaLibrarySnapshot snap,
        string targetPath,
        IReadOnlyList<LibraryTrackItem> existingQueue,
        int filterMode,
        bool hideNonMusic,
        int folderFilterMode,
        IReadOnlyList<string> selectedFolders,
        AudioTierCategory? preferredCategory,
        Context variantScoreCtx,
        out List<LibraryTrackItem> newQueue,
        out int newIndex,
        out int updatedExistingIdx,
        out LibraryTrackItem updatedExistingItem) {
        newQueue = null;
        newIndex = -1;
        updatedExistingIdx = -1;
        updatedExistingItem = null;
        if (snap == null || string.IsNullOrWhiteSpace(targetPath)) {
            return false;
        }
        LibraryTrackItem match = snap.Tracks.FirstOrDefault(t => string.Equals(t.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (match == null) {
            return false;
        }

        // Check if current activeLibraryQueue already contains another format variant of this exact song
        if (existingQueue != null && existingQueue.Count > 0) {
            List<LibraryTrackItem> matchVariants = MediaLibraryService.FindVariantsForTrack(
                snap, targetPath, match.Title, match.EffectiveAlbumArtist, match.Album);
            for (int i = 0; i < existingQueue.Count; i++) {
                if (matchVariants.Any(v => string.Equals(v.FilePath, existingQueue[i].FilePath, StringComparison.OrdinalIgnoreCase))) {
                    updatedExistingIdx = i;
                    updatedExistingItem = match;
                    return true;
                }
            }
        }

        LibraryAlbumGroup alb = snap.Albums.FirstOrDefault(a => a.Tracks.Contains(match));
        List<LibraryTrackItem> group = alb != null && alb.Tracks.Count > 1
            ? alb.Tracks
            : snap.Tracks.Where(t => string.Equals(t.FolderPath, match.FolderPath, StringComparison.OrdinalIgnoreCase)).ToList();

        List<LibraryTrackItem> filteredGroup = group
            .Where(t => MediaLibraryService.PassesAllFilters(
                t, filterMode, hideNonMusic, folderFilterMode, selectedFolders))
            .ToList();
        List<LibraryTrackItem> useList = filteredGroup.Contains(match) ? filteredGroup : group;
        List<LibraryMergedTrack> merged = MediaLibraryService.MergeAlbumTrackVariants(useList);
        List<LibraryTrackItem> built = new(merged.Count);
        foreach (LibraryMergedTrack m in merged) {
            LibraryTrackItem pick = m.Variants.Contains(match)
                ? match
                : (preferredCategory.HasValue
                    ? AudioQualityAnalyzer.PickBestVariantForNextTrack(m.Variants, preferredCategory.Value, variantScoreCtx)
                    : m.Primary);
            built.Add(pick ?? m.Primary);
        }
        int idx = built.IndexOf(match);
        if (built.Count > 0 && idx >= 0) {
            newQueue = built;
            newIndex = idx;
            return true;
        }
        return false;
    }

    /// <summary>Attempts to resolve or advance the active library queue strictly from in-memory snapshot data.</summary>
    public bool TryEnsureActiveQueueFromMemory(string targetPath) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        if (string.IsNullOrWhiteSpace(targetPath)) {
            return false;
        }
        int existingIdx = ui.MusicRefs.activeLibraryQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0) {
            ui.MusicRefs.activeLibraryQueueIndex = existingIdx;
            return true;
        }

        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        if (snap == null) {
            return false;
        }
        List<string> selectedFolders = store.GetLibraryFilterFolders();
        if (TryBuildQueueFromSnapshot(
            snap,
            targetPath,
            ui.MusicRefs.activeLibraryQueue,
            store.LibraryFilterMode,
            store.LibraryHideNonMusic,
            store.LibraryFolderFilterMode,
            selectedFolders,
            ui.ShellState.preferredAudioCategory,
            host,
            out List<LibraryTrackItem> newQueue,
            out int newIdx,
            out int updatedExistingIdx,
            out LibraryTrackItem updatedExistingItem)) {
            if (updatedExistingIdx >= 0) {
                ui.MusicRefs.activeLibraryQueue[updatedExistingIdx] = updatedExistingItem;
                ui.MusicRefs.activeLibraryQueueIndex = updatedExistingIdx;
                return true;
            }
            ui.MusicRefs.activeLibraryQueue.Clear();
            ui.MusicRefs.activeLibraryQueue.AddRange(newQueue);
            ui.MusicRefs.activeLibraryQueueIndex = newIdx;
            return true;
        }
        return false;
    }

    /// <summary>Resolves the active queue via in-memory fast path or off-UI snapshot/folder enumeration.</summary>
    public void EnsureActiveQueueForCurrentFileAsync(string targetPath, Action onResolved = null) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        if (TryEnsureActiveQueueFromMemory(targetPath)) {
            onResolved?.Invoke();
            return;
        }
        if (string.IsNullOrWhiteSpace(targetPath)) {
            onResolved?.Invoke();
            return;
        }

        int myGen = Interlocked.Increment(ref ui.ShellState.queueResolveGeneration);
        Context appCtx = host.ApplicationContext;
        string cacheRoot = host.CacheDir?.AbsolutePath ?? "";
        int filterMode = store.LibraryFilterMode;
        bool hideNonMusic = store.LibraryHideNonMusic;
        int folderFilterMode = store.LibraryFolderFilterMode;
        List<string> selectedFolders = store.GetLibraryFilterFolders();
        AudioTierCategory? prefCat = ui.ShellState.preferredAudioCategory;
        List<LibraryTrackItem> queueSnap = ui.MusicRefs.activeLibraryQueue.ToList();

        _ = Task.Run(() => {
            List<LibraryTrackItem> resolvedQueue = null;
            int resolvedIdx = -1;
            int updatedExistingIdx = -1;
            LibraryTrackItem updatedExistingItem = null;
            bool matchedFromSnapshot = false;

            try {
                MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot ?? MediaLibraryService.TryLoadCachedSnapshot(appCtx);
                if (snap != null && TryBuildQueueFromSnapshot(
                    snap,
                    targetPath,
                    queueSnap,
                    filterMode,
                    hideNonMusic,
                    folderFilterMode,
                    selectedFolders,
                    prefCat,
                    appCtx,
                    out resolvedQueue,
                    out resolvedIdx,
                    out updatedExistingIdx,
                    out updatedExistingItem)) {
                    matchedFromSnapshot = true;
                }

                if (!matchedFromSnapshot) {
                    // Fallback: enumerate sibling media files in the same folder outside app cache
                    string dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                        (string.IsNullOrEmpty(cacheRoot) || !dir.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase))) {
                        List<string> siblings = Directory.EnumerateFiles(dir)
                            .Where(f => MediaLibraryService.IsSupportedMediaExtension(Path.GetExtension(f)))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        resolvedQueue = new List<LibraryTrackItem>(siblings.Count);
                        foreach (string s in siblings) {
                            resolvedQueue.Add(new LibraryTrackItem {
                                FilePath = s,
                                Title = Path.GetFileNameWithoutExtension(s),
                                FolderPath = dir,
                                FolderName = Path.GetFileName(dir) ?? "",
                                FormatBadge = Path.GetExtension(s).TrimStart('.').ToUpperInvariant()
                            });
                        }
                        resolvedIdx = resolvedQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
                    }
                }
            } catch {
                // Keep queue empty on scoped folder error
            }

            ui.RunOnUiThreadSafe(() => {
                if (!IsActiveOwnerDirect() || myGen != Volatile.Read(ref ui.ShellState.queueResolveGeneration)) {
                    return;
                }
                string currentPath = host.LoadedFile?.Path ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? "";
                if (!string.IsNullOrEmpty(currentPath) &&
                    !string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                if (updatedExistingIdx >= 0 && updatedExistingIdx < ui.MusicRefs.activeLibraryQueue.Count && updatedExistingItem != null) {
                    ui.MusicRefs.activeLibraryQueue[updatedExistingIdx] = updatedExistingItem;
                    ui.MusicRefs.activeLibraryQueueIndex = updatedExistingIdx;
                } else if (resolvedQueue != null && resolvedQueue.Count > 0) {
                    ui.MusicRefs.activeLibraryQueue.Clear();
                    ui.MusicRefs.activeLibraryQueue.AddRange(resolvedQueue);
                    ui.MusicRefs.activeLibraryQueueIndex = resolvedIdx;
                } else if (ui.MusicRefs.activeLibraryQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase)) < 0) {
                    ui.MusicRefs.activeLibraryQueue.Clear();
                    ui.MusicRefs.activeLibraryQueueIndex = -1;
                }
                onResolved?.Invoke();
            });
        });
    }

    /// <summary>Ensures the active library queue contains <paramref name="targetPath"/> without blocking UI on disk I/O.</summary>
    public void EnsureActiveQueueForCurrentFile(string targetPath) {
        if (!TryEnsureActiveQueueFromMemory(targetPath)) {
            EnsureActiveQueueForCurrentFileAsync(targetPath);
        }
    }

    /// <summary>Handles <c>SelectedTrack</c> updates: resets playback/TrueHD state and initiates TrueHD prep or off-UI binding.</summary>
    public void OnSelectedTrackChanged() {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        ui.Sound.Transport.StopPlayback();
        ui.Neural.Prep.CancelNeuralTrackPrep(silent: true);
        TrueHdFallback.ClearDecodedTrueHDState();
        if (ui.ShellState.selectedTrack == null) {
            ui.ShellState.fileDetailsExpanded = false;
            ui.Shell.RootLayout.SetWorkspaceSummaryText("");
            ui.SetFallbackTrackSourceItems(null);
            playerEngine?.BindSeparatedNeuralTrack(null);
            playerEngine?.VocalMixMatchStage?.ApplySongDna(Cavern.VocalChain.VocalMixDnaProfile.CreateStudioDefault());
            ui.MediaNotification?.CancelNotification();
            ui.Sound.MixerRows.RefreshPlayerSourcesList();
            ui.Music.NowPlaying.RefreshMusicPlayerUi();
            ui.Export.ExtractorTab.RefreshExtractorChecklist();
            ui.Export.ConverterTrackInfo.RefreshConverterTrackInfo();
            ui.Shell.Explorer.RebuildInlineTrackList();
            ui.Sound.Room3D.RefreshNeuralPrepUi();
            ui.Shell.Events.SyncRetainedMediaStateToService();
            return;
        }

        bool shouldAutoPlay = ui.ShellState.pendingAutoPlayAfterLoad;
        ui.ShellState.pendingAutoPlayAfterLoad = false;
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "track_switch",
                "AUDIO",
                $"codec={ui.ShellState.selectedTrack.Codec} sr={ui.ShellState.selectedTrack.SampleRate} supported={ui.ShellState.selectedTrack.Supported} autoPlay={shouldAutoPlay} hdr='{DiagnosticRecorderSecurity.SanitizeText(ui.ShellState.selectedTrack.FormatHeader ?? "")}'");
        }

        if (ui.ShellState.selectedTrack.Codec == Codec.TrueHD) {
            AppLogger.Info($"Selected TrueHD track: {ui.ShellState.selectedTrack.FormatHeader}");
            ui.SetFallbackTrackSourceItems(null);
            ui.Shell.Explorer.RebuildInlineTrackList();
            ui.Export.ConverterTrackInfo.RefreshConverterTrackInfo();
            ui.Export.ConverterTrackInfo.RefreshContainerOptions();
            ui.Music.NowPlaying.RefreshMusicPlayerUi();
            ui.Shell.Events.SyncRetainedMediaStateToService();
            if (!ui.ShellState.suppressAutoTrueHDPrepare) {
                ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: shouldAutoPlay);
            }
            return;
        }

        // Bind track & offload HotSwapTrackSeamless off UI thread so Atmos/FLAC/Opus switching causes 0 freezes
        BindActiveTrackToUiAndPlayer(ui.ShellState.selectedTrack, autoPlayAfter: shouldAutoPlay && ui.ShellState.selectedTrack.Supported && !(playerEngine?.IsPlaying ?? false));
    }

    /// <summary>Forwards active track binding to the off-UI V42 engine binding pipeline.</summary>
    public void BindActiveTrackToUiAndPlayer(CavernizeTrack activeTrack, bool autoPlayAfter = false) {
        ui.Sound.SpatialV42.BindActiveTrackToUiAndPlayerOffUi(activeTrack, autoPlayAfter);
    }
}
