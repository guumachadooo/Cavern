using Android.Content;
using Android.Graphics;
using Android.OS;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Ui.Export;
using CavernizeAndroid.Ui.Shell;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Media;

/// <summary>
/// Orchestrates URI/path media loading, error reporting, session reset, activity-destroy media drainage,
/// and integrated LUFS loudness priming and pre-scanning across playback transitions.
/// </summary>
public sealed class MediaLoaderController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MediaLoaderController"/> bound to <paramref name="ui"/>.</summary>
    public MediaLoaderController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MediaTrackBindingController TrackBinding => ui.Controllers.GetOrCreate(() => new MediaTrackBindingController(ui));
    MediaTrueHdFallbackController TrueHdFallback => ui.Controllers.GetOrCreate(() => new MediaTrueHdFallbackController(ui));
    MediaVariantSwitchController VariantSwitch => ui.Controllers.GetOrCreate(() => new MediaVariantSwitchController(ui));
    bool IsActiveOwnerDirect() => ui.IsUiAlive && (ui.PlaybackStateManager == null || ui.PlaybackStateManager.IsCurrentOwner(ui.ShellState.playbackOwnerToken));

    void DispatchOpenedFileOnUi(
        AudioFile file, MediaArtworkMetadata meta, string newFallbackDir, string queueSeed, string resolvedOrPath, int myGen,
        MediaTrackBindingController bindingSnap, MediaTrueHdFallbackController trueHdSnap, bool collectOrphans,
        bool? autoPlay = null, Action afterCommit = null, TaskCompletionSource<(bool ok, string message)> tcs = null) {
        bool posted = false;
        try {
            ui.Host.RunOnUiThread(() => {
                if (!IsActiveOwnerDirect() || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) {
                    DisposeBitmapSafe(meta);
                    trueHdSnap?.OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackDir);
                    tcs?.TrySetResult((false, "ui_host_detached"));
                    return;
                }
                try {
                    if (autoPlay.HasValue) ui.ShellState.pendingAutoPlayAfterLoad = autoPlay.Value;
                    CommitOpenedFileOnUi(file, meta, newFallbackDir, queueSeed, resolvedOrPath, bindingSnap, trueHdSnap, collectOrphans);
                    if (autoPlay.HasValue) ui.ShellState.pendingAutoPlayAfterLoad = false;
                    afterCommit?.Invoke();
                } catch (Exception uiEx) {
                    if (autoPlay.HasValue) ui.ShellState.pendingAutoPlayAfterLoad = false;
                    tcs?.TrySetResult((false, uiEx.Message));
                }
            });
            posted = true;
        } catch {
            DisposeBitmapSafe(meta);
            try { trueHdSnap?.OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackDir); } catch { }
        }
        if (!posted) tcs?.TrySetResult((false, "ui_host_detached"));
    }

    void CommitOpenedFileOnUi(
        AudioFile file, MediaArtworkMetadata meta, string newFallbackDir, string queueSeed, string resolvedOrPath,
        MediaTrackBindingController bindingSnap, MediaTrueHdFallbackController trueHdSnap, bool collectOrphans) {
        bindingSnap.EnsureActiveQueueForCurrentFile(queueSeed);
        string oldFallback = ui.ShellState.activeFallbackSessionDir;
        ui.ShellState.activeFallbackSessionDir = newFallbackDir;
        bindingSnap.OpenContent(file, meta);
        string dirToClean = (!string.IsNullOrEmpty(oldFallback) &&
            !string.Equals(oldFallback, newFallbackDir, StringComparison.Ordinal) &&
            trueHdSnap?.IsSessionProtectedByQueue(oldFallback) != true) ? oldFallback : null;
        List<string> protectedSnap = collectOrphans ? trueHdSnap?.CollectActiveProtectedFiles(resolvedOrPath).ToList() : null;
        trueHdSnap?.OffloadBackgroundCleanup(oldDir1: dirToClean, orphanProtected: protectedSnap);
        ui.Controllers.Get<ExportTabController>()?.SetConvertStatus(ui.S["Ready"], 0);
    }

    void ReportLoadFailureOnUi(Exception ex, int myGen, TaskCompletionSource<(bool ok, string message)> tcs = null) {
        MainActivity host = ui.Host;
        bool posted = false;
        try {
            host.RunOnUiThread(() => {
                if (!IsActiveOwnerDirect() || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) {
                    tcs?.TrySetResult((false, "ui_host_detached"));
                    return;
                }
                try {
                    if (tcs != null) {
                        ui.ShellState.pendingSeekAfterLoadSeconds = -1;
                        ui.ShellState.pendingAutoPlayAfterLoad = false;
                    }
                    ui.Controllers.Get<MainRootLayoutController>()?.SetWorkspaceHeaderText(host.LoadedFile != null ? Path.GetFileName(host.LoadedFile.Path) : ui.S["SelectFilePill"]);
                    ui.Controllers.Get<ExportTabController>()?.SetConvertStatus(ex.Message, 0);
                    try { ShowLoadFailureDialog(ex); } catch { }
                } finally {
                    tcs?.TrySetResult((false, ex.Message));
                }
            });
            posted = true;
        } catch {
        } finally {
            if (!posted) tcs?.TrySetResult((false, ex.Message));
        }
    }

    (AudioFile file, ExternalDecodedTrack decoded, string fallbackDir, string trueHdSession) DrainEngineOwnedLocked(object trackLock) {
        lock (trackLock) {
            var snap = (ui.ShellState.engineOwnedFile, ui.ShellState.engineOwnedDecodedTrueHD, ui.ShellState.engineOwnedFallbackDir, ui.ShellState.engineOwnedTrueHDSession);
            ui.ShellState.engineOwnedFile = null; ui.ShellState.engineOwnedDecodedTrueHD = null;
            ui.ShellState.engineOwnedFallbackDir = null; ui.ShellState.engineOwnedTrueHDSession = null;
            return snap;
        }
    }

    /// <summary>Disposes the artwork bitmap on <paramref name="meta"/> if allocated and unrecycled.</summary>
    public static void DisposeBitmapSafe(MediaArtworkMetadata meta) {
        if (meta == null) return;
        Bitmap bmp = meta.ArtworkBitmap;
        meta.ArtworkBitmap = null;
        if (bmp == null) return;
        try {
            if (bmp.Handle != IntPtr.Zero && !bmp.IsRecycled) bmp.Dispose();
        } catch { }
    }

    /// <summary>Resolves and opens a picked content <paramref name="uri"/> asynchronously.</summary>
    public void LoadUriAsync(Android.Net.Uri uri) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD) {
            ui.Shell.Helpers.ShowError(s["OpRunning"]);
            return;
        }
        AppLogger.Info($"Loading URI: {uri}");
        ui.Media.Variant.CancelPendingVariantSwaps();
        // Stop active RT playback BEFORE background decode/metadata allocations so STW GC never hits live RT audio
        ui.Sound.Transport.StopPlayback();
        int myGen = Interlocked.Increment(ref ui.ShellState.variantSwitchGeneration);
        ui.ShellState.currentMediaUri = uri;
        ui.Export.Tab.SetConvertStatus(s["CopyingMedia"], -1);
        ui.Shell.RootLayout.SetWorkspaceHeaderText(s["CopyingMedia"]);
        MediaTrueHdFallbackController trueHdSnap = TrueHdFallback;
        MediaTrackBindingController bindingSnap = TrackBinding;
        Task.Run(() => {
            AudioFile file = null;
            string newFallbackSessionDir = null;
            MediaArtworkMetadata extractedMeta = null;
            try {
                string resolved = AndroidFileHelper.ResolveReadablePath(host, uri,
                    (p, name) => ui.RunOnUiThreadSafe(() => {
                        if (!IsActiveOwnerDirect() || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) return;
                        string msg = $"{s["CopyingMedia"]} ({name}: {p:0%})";
                        ui.Controllers.Get<MainRootLayoutController>()?.SetWorkspaceHeaderText(msg);
                        ui.Controllers.Get<ExportTabController>()?.SetConvertStatus(msg, p);
                    }));
                AppLogger.Info($"Resolved file path: '{resolved}'");
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) return;
                extractedMeta = MediaMetadataHelper.Extract(host, uri, resolved, Path.GetFileName(resolved));
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) { DisposeBitmapSafe(extractedMeta); return; }

                file = trueHdSnap.OpenAudioFileResilient(resolved, out newFallbackSessionDir);
                string queueSeed = !string.IsNullOrEmpty(extractedMeta?.SourceMediaPath) && File.Exists(extractedMeta.SourceMediaPath)
                    ? extractedMeta.SourceMediaPath : resolved;
                DispatchOpenedFileOnUi(file, extractedMeta, newFallbackSessionDir, queueSeed, resolved, myGen, bindingSnap, trueHdSnap, collectOrphans: true);
            } catch (Exception ex) {
                DisposeBitmapSafe(extractedMeta);
                trueHdSnap?.OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir);
                AppLogger.Error("LoadUriAsync", ex);
                ReportLoadFailureOnUi(ex, myGen);
            }
        });
    }

    /// <summary>Displays a load failure dialog with a shortcut to decoder tool settings when tools are missing.</summary>
    public void ShowLoadFailureDialog(Exception ex) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (ui.ShellState.uiDestroyed || host.IsFinishing || host.IsDestroyed) {
            return;
        }
        bool suggestSettings = !ui.Ffmpeg.Found || string.IsNullOrEmpty(TruehddInstallerService.ResolveExistingTruehddPath(host, ui.Store));
        if (suggestSettings) {
            ui.Modals.ShowModal(() => OneUiModalDialog.Show(
                host,
                s["ErrorTitle"],
                ex.Message,
                icon: OneUiIconType.Info,
                iconBadgeColor: ui.ColDanger,
                positiveText: s["OpenSettingsBtn"],
                onPositive: () => ui.Settings.HubNav.JumpToSettingsCategory(4),
                negativeText: s["DismissBtn"]));
        } else {
            ui.Shell.Helpers.ShowError(ex.Message);
        }
    }

    /// <summary>Opens a local media <paramref name="path"/> via <c>ICavernizeApp.OpenContent(string)</c>.</summary>
    public void OpenContent(string path) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        Reset();
        int myGen = Interlocked.Increment(ref ui.ShellState.variantSwitchGeneration);
        if (ui.ShellState.suppressAutoTrueHDPrepare) {
            ui.Ffmpeg.CheckFFmpeg();
            MediaArtworkMetadata meta = MediaMetadataHelper.Extract(host, null, path, Path.GetFileName(path));
            AudioFile file = TrueHdFallback.OpenAudioFileResilient(path, out string fallbackDir);
            if (!string.IsNullOrEmpty(fallbackDir)) {
                string fullFallback = Path.GetFullPath(fallbackDir);
                lock (ui.ShellState.protectedQueuePaths) ui.ShellState.protectedQueuePaths.Add(fullFallback);
            }
            TrackBinding.OpenContent(file, meta);
            return;
        }

        ui.Export.Tab.SetConvertStatus(s["CopyingMedia"], -1);
        ui.Shell.RootLayout.SetWorkspaceHeaderText(Path.GetFileName(path));
        MediaTrueHdFallbackController trueHdSnap = TrueHdFallback;
        MediaTrackBindingController bindingSnap = TrackBinding;
        _ = Task.Run(() => {
            AudioFile file = null;
            string fallbackDir = null;
            MediaArtworkMetadata meta = null;
            try {
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) return;
                ui.Ffmpeg.CheckFFmpeg();
                meta = MediaMetadataHelper.Extract(host, null, path, Path.GetFileName(path));
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) { DisposeBitmapSafe(meta); return; }
                file = trueHdSnap.OpenAudioFileResilient(path, out fallbackDir);
                string queueSeed = !string.IsNullOrEmpty(meta?.SourceMediaPath) && File.Exists(meta.SourceMediaPath)
                    ? meta.SourceMediaPath : path;
                DispatchOpenedFileOnUi(file, meta, fallbackDir, queueSeed, path, myGen, bindingSnap, trueHdSnap, collectOrphans: false);
            } catch (Exception ex) {
                DisposeBitmapSafe(meta);
                trueHdSnap?.OffloadBackgroundCleanup(oldFile: file, oldDir1: fallbackDir);
                AppLogger.Error("OpenContent(string)", ex);
                ReportLoadFailureOnUi(ex, myGen);
            }
        });
    }

    /// <summary>Fire-and-forget local file open with container/codec fallbacks and optional tab switch or autoplay.</summary>
    public void OpenLocalPathWithFallbackAsync(string path, int? switchToTab = null, bool autoPlay = false, bool bypassBusyGuard = false) =>
        _ = OpenLocalPathWithFallbackTaskAsync(path, switchToTab, autoPlay, bypassBusyGuard);

    /// <summary>Opens a local file asynchronously with fallbacks and returns completion status for bridge callers.</summary>
    public Task<(bool ok, string message)> OpenLocalPathWithFallbackTaskAsync(
        string path,
        int? switchToTab = null,
        bool autoPlay = false,
        bool bypassBusyGuard = false) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        if (!bypassBusyGuard && (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD)) {
            ui.Shell.Helpers.ShowError(s["OpRunning"]);
            return Task.FromResult((false, s["OpRunning"]));
        }
        TaskCompletionSource<(bool ok, string message)> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Media.Variant.CancelPendingVariantSwaps();
        // Stop active RT playback BEFORE background decode/metadata allocations so STW GC never hits live RT audio
        ui.Sound.Transport.StopPlayback();
        int myGen = Interlocked.Increment(ref ui.ShellState.variantSwitchGeneration);
        ui.ShellState.currentMediaUri = null;
        ui.Export.Tab.SetConvertStatus(s["CopyingMedia"], -1);
        ui.Shell.RootLayout.SetWorkspaceHeaderText(Path.GetFileName(path));
        MediaTrueHdFallbackController trueHdSnap = TrueHdFallback;
        MediaTrackBindingController bindingSnap = TrackBinding;
        _ = Task.Run(() => {
            AudioFile file = null;
            string newFallbackSessionDir = null;
            MediaArtworkMetadata meta = null;
            bool postedToUi = false;
            try {
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) {
                    tcs.TrySetResult((false, "ui_host_detached"));
                    return;
                }
                meta = MediaMetadataHelper.Extract(host, null, path, Path.GetFileName(path));
                if (ui.ShellState.uiDestroyed || myGen != Volatile.Read(ref ui.ShellState.variantSwitchGeneration)) {
                    DisposeBitmapSafe(meta);
                    tcs.TrySetResult((false, "ui_host_detached"));
                    return;
                }
                file = trueHdSnap.OpenAudioFileResilient(path, out newFallbackSessionDir);
                DispatchOpenedFileOnUi(file, meta, newFallbackSessionDir, path, path, myGen, bindingSnap, trueHdSnap, collectOrphans: false, autoPlay: autoPlay, afterCommit: () => {
                    if (switchToTab.HasValue) ui.Controllers.Get<NavigationShellController>()?.SwitchTab(switchToTab.Value);
                    tcs.TrySetResult((true, $"Opened '{Path.GetFileName(path)}' (codec={ui.ShellState.selectedTrack?.Codec}, autoPlay={autoPlay})."));
                }, tcs: tcs);
                postedToUi = true;
            } catch (Exception ex) {
                DisposeBitmapSafe(meta);
                try { trueHdSnap?.OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir); } catch { }
                bool isExpectedMediaReject = ex is InvalidOperationException &&
                    (string.Equals(ex.Message, s["VideoNoAudioTrack"], StringComparison.Ordinal) ||
                     string.Equals(ex.Message, s["MediaDecodeFailedCorrupt"], StringComparison.Ordinal));
                if (isExpectedMediaReject) AppLogger.Warn($"OpenLocalPathWithFallbackAsync rejected '{Path.GetFileName(path)}': {ex.Message}");
                else AppLogger.Error("OpenLocalPathWithFallbackAsync", ex);
                ReportLoadFailureOnUi(ex, myGen, tcs);
                postedToUi = true;
            } finally {
                if (!postedToUi) tcs.TrySetResult((false, "ui_host_detached"));
            }
        });
        return tcs.Task;
    }

    /// <summary>Cancels pending swaps and offloads engine, file, and temp-session disposal behind <c>variantSwapLock</c> on destroy.</summary>
    public void DrainAndDisposeMediaOnDestroy() {
        MainActivity host = ui.Host;
        ui.Media.Variant.CancelPendingVariantSwaps();
        RealtimePlayerEngine engineSnap = ui.PlayerEngine;
        engineSnap?.CancelMicVoiceprintCalibration();
        if (engineSnap != null) {
            try { engineSnap.IsPlaying = false; } catch { }
        }
        AudioFile loadedFileSnap = host.LoadedFile;
        ui.SetLoadedFile(null);
        ExternalDecodedTrack decodedTrueHdSnap = ui.ShellState.decodedTrueHDTrack;
        string activeTrueHdDirSnap = ui.ShellState.activeTrueHDSessionDir;
        string activeFallbackDirSnap = ui.ShellState.activeFallbackSessionDir;
        ui.ShellState.decodedTrueHDTrack = null;
        ui.ShellState.activeTrueHDSessionDir = null;
        ui.ShellState.activeFallbackSessionDir = null;
        SemaphoreSlim swapLock = ui.ShellState.variantSwapLock;
        object trackLock = ui.ShellState.trackResourceLock;
        string[] protectedSnapshot;
        lock (ui.ShellState.protectedQueuePaths) protectedSnapshot = [.. ui.ShellState.protectedQueuePaths];
        var leftover = DrainEngineOwnedLocked(trackLock);
        _ = Task.Run(() => {
            bool swapLockAcquired = false;
            try {
                swapLock.Wait();
                swapLockAcquired = true;
                var postDrain = DrainEngineOwnedLocked(trackLock);
                try { engineSnap?.Dispose(); } catch { }
                bool IsDirProtected(string dir) {
                    if (string.IsNullOrEmpty(dir) || protectedSnapshot.Length == 0) return false;
                    string full = Path.GetFullPath(dir);
                    return protectedSnapshot.Any(p => p.StartsWith(full, StringComparison.OrdinalIgnoreCase));
                }
                List<AudioFile> files = [];
                foreach (AudioFile f in new[] { leftover.file, loadedFileSnap, postDrain.file }) {
                    if (f != null && !files.Any(x => ReferenceEquals(x, f))) { files.Add(f); try { f.Dispose(); } catch { } }
                }
                List<ExternalDecodedTrack> decoded = [];
                foreach (ExternalDecodedTrack d in new[] { leftover.decoded, decodedTrueHdSnap, postDrain.decoded }) {
                    if (d != null && !decoded.Any(x => ReferenceEquals(x, d))) { decoded.Add(d); try { d.Dispose(); } catch { } }
                }
                HashSet<string> dirs = new(StringComparer.Ordinal);
                foreach (string dir in new[] { leftover.trueHdSession, leftover.fallbackDir, activeTrueHdDirSnap, activeFallbackDirSnap, postDrain.trueHdSession, postDrain.fallbackDir }) {
                    if (!string.IsNullOrEmpty(dir) && !IsDirProtected(dir) && dirs.Add(dir)) TrueHDDecoderService.CleanupWorkDirectory(dir);
                }
            } catch (Exception ex) {
                AppLogger.Warn($"DrainAndDisposeMediaOnDestroy: {ex.Message}");
            } finally {
                if (swapLockAcquired) {
                    try { swapLock.Release(); } catch { }
                }
            }
        });
    }

    /// <summary>Resets active media session state, disposes unqueued handles off-UI, and refreshes UI state.</summary>
    public void Reset() {
        MainActivity host = ui.Host;
        ui.Media.Variant.CancelPendingVariantSwaps();
        int resetGen = Volatile.Read(ref ui.ShellState.variantSwitchGeneration);
        Interlocked.Increment(ref ui.ShellState.queueResolveGeneration);
        ui.Sound.Transport.StopPlayback();
        ExternalDecodedTrack prevDecodedBeforeClear = ui.ShellState.decodedTrueHDTrack;
        string prevTrueHdBeforeClear = ui.ShellState.activeTrueHDSessionDir;
        TrueHdFallback.ClearDecodedTrueHDState();
        ui.Environment.Reset();
        var prevOwned = TrackBinding.TakeEngineOwnedResources();
        AudioFile disposeFile = null;
        if (host.LoadedFile != null && ui.RenderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(host.LoadedFile)) == null) {
            disposeFile = host.LoadedFile;
            ui.SetLoadedFile(null);
        }
        string cleanFallback = null;
        if (!string.IsNullOrEmpty(ui.ShellState.activeFallbackSessionDir) && !TrueHdFallback.IsSessionProtectedByQueue(ui.ShellState.activeFallbackSessionDir)) {
            cleanFallback = ui.ShellState.activeFallbackSessionDir;
            ui.ShellState.activeFallbackSessionDir = null;
        }
        TrueHdFallback.OffloadBackgroundCleanup(oldFile: disposeFile, oldDir1: cleanFallback);

        AudioFile ownedOldFile = (prevOwned.oldFile != null &&
            !ReferenceEquals(prevOwned.oldFile, disposeFile) &&
            !ReferenceEquals(prevOwned.oldFile, host.LoadedFile) &&
            ui.RenderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevOwned.oldFile)) == null)
            ? prevOwned.oldFile
            : null;
        ExternalDecodedTrack ownedOldDecoded = (prevOwned.oldDecoded != null &&
            !ReferenceEquals(prevOwned.oldDecoded, prevDecodedBeforeClear) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldDecoded
            : null;
        string ownedOldTrueHd = (!string.IsNullOrEmpty(prevOwned.oldTrueHdSession) &&
            !string.Equals(prevOwned.oldTrueHdSession, prevTrueHdBeforeClear, StringComparison.Ordinal) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldTrueHdSession
            : null;
        string ownedOldFallback = (!string.IsNullOrEmpty(prevOwned.oldFallbackDir) &&
            !string.Equals(prevOwned.oldFallbackDir, cleanFallback, StringComparison.Ordinal) &&
            !TrueHdFallback.IsSessionProtectedByQueue(prevOwned.oldFallbackDir))
            ? prevOwned.oldFallbackDir
            : null;
        TrueHdFallback.OffloadBackgroundCleanup(oldFile: ownedOldFile, oldDecoded: ownedOldDecoded, oldDir1: ownedOldTrueHd, oldDir2: ownedOldFallback);

        MediaArtworkMetadata oldMeta = ui.ShellState.currentMediaMeta;
        ui.ShellState.currentMediaMeta = null;
        ui.ShellState.currentMediaUri = null;
        ui.ShellState.discoveredSubtitles = [];
        ui.ShellState.activeSubtitleTrackId = null;
        ui.ShellState.activeSubtitleCues = [];
        ui.ShellState.selectedTrack = null;
        ui.SetFallbackTrackSourceItems(null);
        ui.ShellState.fileDetailsExpanded = false;
        ui.Shell.RootLayout.SetWorkspaceHeaderText(ui.S["SelectFilePill"]);
        ui.Shell.RootLayout.SetWorkspaceSummaryText("");
        ui.MediaNotification?.CancelNotification();
        ui.Shell.Events.SyncRetainedMediaStateToService();
        ui.Music.NowPlaying.RefreshMusicPlayerUi();
        if (oldMeta != null && !ReferenceEquals(oldMeta.ArtworkBitmap, ui.ShellState.currentMediaMeta?.ArtworkBitmap)) DisposeBitmapSafe(oldMeta);
        ui.Shell.Explorer.RebuildInlineTrackList();
        ui.ShellState.report = new PostRenderReport(ui.Environment.Listener);
        ui.Report = ui.ShellState.report;
        MediaTrackBindingController bindingSnap = TrackBinding;
        MediaTrueHdFallbackController trueHdSnap = TrueHdFallback;
        var queuedJobsSnap = ui.RenderQueue?.Jobs.ToArray();
        HashSet<string> protectedSnap;
        lock (ui.ShellState.protectedQueuePaths) protectedSnap = new(ui.ShellState.protectedQueuePaths, StringComparer.OrdinalIgnoreCase);
        CancellationToken teardownCt = ui.ShellState.uiTeardownCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () => {
            bool swapLockAcquired = false;
            try {
                await ui.ShellState.variantSwapLock.WaitAsync(teardownCt).ConfigureAwait(false);
                swapLockAcquired = true;
                if (!ui.ShellState.uiDestroyed &&
                    Volatile.Read(ref ui.ShellState.variantSwitchGeneration) == resetGen &&
                    host.LoadedFile == null) {
                    try {
                        bool IsDirProtectedSnap(string dir) {
                            if (string.IsNullOrEmpty(dir) || protectedSnap.Count == 0) return false;
                            string full = Path.GetFullPath(dir);
                            return protectedSnap.Any(p => p.StartsWith(full, StringComparison.OrdinalIgnoreCase));
                        }
                        var stale = bindingSnap.TakeEngineOwnedResources();
                        AudioFile staleFile = (stale.oldFile != null && queuedJobsSnap?.Any(x => x.IsUsingFile(stale.oldFile)) != true) ? stale.oldFile : null;
                        ExternalDecodedTrack staleDecoded = (stale.oldDecoded != null && !IsDirProtectedSnap(stale.oldTrueHdSession)) ? stale.oldDecoded : null;
                        string staleTrueHd = (!string.IsNullOrEmpty(stale.oldTrueHdSession) && !IsDirProtectedSnap(stale.oldTrueHdSession)) ? stale.oldTrueHdSession : null;
                        string staleFallback = (!string.IsNullOrEmpty(stale.oldFallbackDir) && !IsDirProtectedSnap(stale.oldFallbackDir)) ? stale.oldFallbackDir : null;
                        if (staleFile != null || staleDecoded != null || staleTrueHd != null || staleFallback != null) {
                            trueHdSnap.OffloadBackgroundCleanup(oldFile: staleFile, oldDecoded: staleDecoded, oldDir1: staleTrueHd, oldDir2: staleFallback);
                        }
                    } catch (Exception ex) {
                        AppLogger.Warn($"Reset cleanup: {ex.Message}");
                    }
                }
            } catch (System.OperationCanceledException) {
            } catch (ObjectDisposedException) {
            } finally {
                if (swapLockAcquired) {
                    try { ui.ShellState.variantSwapLock.Release(); } catch { }
                }
            }
        });
    }

    /// <summary>Persists measured integrated LUFS for the current track once at least 18 seconds have been analyzed.</summary>
    public void RecordActiveTrackMeasuredLoudnessIfValid() {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        try {
            if (string.IsNullOrWhiteSpace(ui.ShellState.lastLoudnessMeasuredPath) || playerEngine == null) {
                return;
            }
            // W63.2: Require >= 18 s of live analyzed playback before overwriting cached integrated LUFS
            // so skipping a track during a quiet intro never poisons the persistent loudness cache.
            if (playerEngine.LoudnessMeterStage.AnalyzedSeconds < 18.0) {
                return;
            }
            float integrated = playerEngine.LoudnessMeterStage.Snapshot.IntegratedLufs;
            if (float.IsFinite(integrated) && integrated >= -55f && integrated <= 3f) {
                AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(host.ApplicationContext, ui.ShellState.lastLoudnessMeasuredPath, integrated);
            }
        } catch {
            // Best-effort loudness caching
        }
    }

    /// <summary>Primes <see cref="RealtimePlayerEngine"/> loudness normalization from embedded tag or persistent cache.</summary>
    public void PrimeEngineLoudnessForPath(string trackPath, MediaArtworkMetadata meta) {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        ui.ShellState.lastLoudnessMeasuredPath = trackPath ?? "";
        if (playerEngine == null) {
            return;
        }
        if (meta?.TrackIntegratedLufs is float tagLufs && float.IsFinite(tagLufs)) {
            playerEngine.PrimeTrackLoudnessLufs(tagLufs);
            if (!string.IsNullOrEmpty(trackPath)) {
                AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(host.ApplicationContext, trackPath, tagLufs);
            }
            AppLogger.Info($"W51.6 Loudness primed from embedded tag: {tagLufs:F1} LUFS ({Path.GetFileName(trackPath ?? "")})");
            return;
        }
        if (!string.IsNullOrEmpty(trackPath) &&
            AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(host.ApplicationContext, trackPath, out float cachedLufs)) {
            playerEngine.PrimeTrackLoudnessLufs(cachedLufs);
            AppLogger.Info($"W51.6 Loudness primed from cache: {cachedLufs:F1} LUFS ({Path.GetFileName(trackPath)})");
        }
    }

    /// <summary>Pre-scans sibling format variants, the next queued track, and the active track for LUFS cache warmth.</summary>
    public void ScheduleNextTrackLoudnessPreScan(string currentTrackPath) {
        MainActivity host = ui.Host;
        try { ui.ShellState.nextTrackLoudnessCts?.Cancel(); } catch { }
        CancellationTokenSource cts = new();
        ui.ShellState.nextTrackLoudnessCts = cts;
        CancellationToken ct = cts.Token;

        string nextQueuePath = null;
        if (ui.MusicRefs.activeLibraryQueue != null && ui.MusicRefs.activeLibraryQueueIndex >= 0 && ui.MusicRefs.activeLibraryQueueIndex + 1 < ui.MusicRefs.activeLibraryQueue.Count) {
            nextQueuePath = ui.MusicRefs.activeLibraryQueue[ui.MusicRefs.activeLibraryQueueIndex + 1]?.FilePath;
        }
        // W62.6: Also collect sibling format variants of the current song (e.g., FLAC twin when Atmos plays)
        // so switching Atmos <-> FLAC always has exact cached LUFS ready before sample 0.
        List<string> siblingVariantPaths = [];
        try {
            MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
            if (snap != null && !string.IsNullOrEmpty(currentTrackPath)) {
                List<LibraryTrackItem> variants = MediaLibraryService.FindVariantsForTrack(
                    snap, currentTrackPath, ui.ShellState.currentMediaMeta?.Title, ui.ShellState.currentMediaMeta?.Artist, ui.ShellState.currentMediaMeta?.Album);
                for (int i = 0; i < variants.Count; i++) {
                    string vp = variants[i]?.FilePath;
                    if (!string.IsNullOrEmpty(vp) &&
                        !string.Equals(vp, currentTrackPath, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(vp)) {
                        siblingVariantPaths.Add(vp);
                    }
                }
            }
        } catch {
            // Best-effort sibling variant lookup
        }
        string ffmpegLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
        Context appCtx = host.ApplicationContext;

        _ = Task.Run(async () => {
            try {
                // 1. Pre-scan sibling format variants of the active song first (instant 0 dB FLAC<->Atmos switches!)
                for (int i = 0; i < siblingVariantPaths.Count; i++) {
                    string sibPath = siblingVariantPaths[i];
                    if (!AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(appCtx, sibPath, out _)) {
                        await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                            appCtx, sibPath, ffmpegLoc, startupDelayMs: i == 0 ? 3000 : 500, ct).ConfigureAwait(false);
                    }
                }
                // 2. Pre-scan next track in album/queue (eliminates loud next-track transition spikes!)
                if (!string.IsNullOrEmpty(nextQueuePath) && File.Exists(nextQueuePath)) {
                    float? nextLufs = await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                        appCtx, nextQueuePath, ffmpegLoc, startupDelayMs: 4500, ct).ConfigureAwait(false);
                    if (nextLufs.HasValue) {
                        AppLogger.Info($"W51.6 Pre-scanned next album track loudness: {nextLufs.Value:F1} LUFS ({Path.GetFileName(nextQueuePath)})");
                    }
                }
                // 3. Also pre-scan current track if uncached so future replays & cross-variant switches start at 0 dB error
                if (!string.IsNullOrEmpty(currentTrackPath) && File.Exists(currentTrackPath) &&
                    !AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(appCtx, currentTrackPath, out _)) {
                    await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                        appCtx, currentTrackPath, ffmpegLoc, startupDelayMs: 6000, ct).ConfigureAwait(false);
                }
            } catch (System.OperationCanceledException) {
                // Superseded by track change
            } catch (ObjectDisposedException) {
                // CTS already disposed during teardown
            } catch {
                // Best-effort background pre-scan
            } finally {
                try { cts.Dispose(); } catch { }
            }
        });
    }
}
