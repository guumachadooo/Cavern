using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages music queue skip-next, skip-previous, and smart category-preserving track stepping.
/// </summary>
public sealed class MusicQueueNavigationController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MusicQueueNavigationController"/> bound to <paramref name="ui"/>.</summary>
    public MusicQueueNavigationController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;

    public void HandleMusicSkipPrevious() {
        double cur = ui.PlayerEngine?.CurrentSeconds ?? 0;
        if (cur > 3.5) {
            ui.Sound.Transport.SeekAbsoluteSeconds(0);
            return;
        }
        string currentPath = Host.LoadedFile?.Path ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? "";
        if (ui.MusicRefs.activeLibraryQueue.Count <= 1 &&
            !ui.Media.Binding.TryEnsureActiveQueueFromMemory(currentPath) &&
            ui.MusicRefs.activeLibraryQueue.Count <= 1 &&
            !string.IsNullOrWhiteSpace(currentPath)) {
            ui.Media.Binding.EnsureActiveQueueForCurrentFileAsync(currentPath, () => {
                if (ui.ShellState.uiDestroyed) return;
                double liveCur = ui.PlayerEngine?.CurrentSeconds ?? 0;
                if (liveCur > 3.5 || ui.MusicRefs.activeLibraryQueue.Count <= 1) {
                    if (liveCur > 0.8) {
                        ui.Sound.Transport.SeekAbsoluteSeconds(0);
                    } else {
                        Toast.MakeText(Host, S["PlayerNoNextTrack"], ToastLength.Short).Show();
                    }
                    return;
                }
                PlayLibraryQueueStep(-1);
            });
            return;
        }
        if (ui.MusicRefs.activeLibraryQueue.Count <= 1) {
            if (cur > 0.8) {
                ui.Sound.Transport.SeekAbsoluteSeconds(0);
            } else {
                Toast.MakeText(Host, S["PlayerNoNextTrack"], ToastLength.Short).Show();
            }
            return;
        }
        PlayLibraryQueueStep(-1);
    }

    public void HandleMusicSkipNext() {
        string currentPath = Host.LoadedFile?.Path ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? "";
        if (ui.MusicRefs.activeLibraryQueue.Count <= 1 &&
            !ui.Media.Binding.TryEnsureActiveQueueFromMemory(currentPath) &&
            ui.MusicRefs.activeLibraryQueue.Count <= 1 &&
            !string.IsNullOrWhiteSpace(currentPath)) {
            ui.Media.Binding.EnsureActiveQueueForCurrentFileAsync(currentPath, () => {
                if (ui.ShellState.uiDestroyed) return;
                if (ui.MusicRefs.activeLibraryQueue.Count <= 1) {
                    Toast.MakeText(Host, S["PlayerNoNextTrack"], ToastLength.Short).Show();
                    return;
                }
                PlayLibraryQueueStep(+1);
            });
            return;
        }
        if (ui.MusicRefs.activeLibraryQueue.Count <= 1) {
            Toast.MakeText(Host, S["PlayerNoNextTrack"], ToastLength.Short).Show();
            return;
        }
        PlayLibraryQueueStep(+1);
    }

    public void PlayLibraryQueueStep(int delta) {
        if (ui.MusicRefs.activeLibraryQueue.Count == 0) return;
        LibraryTrackItem prevItem = ui.MusicRefs.activeLibraryQueueIndex >= 0 && ui.MusicRefs.activeLibraryQueueIndex < ui.MusicRefs.activeLibraryQueue.Count
            ? ui.MusicRefs.activeLibraryQueue[ui.MusicRefs.activeLibraryQueueIndex]
            : null;
        AudioTierCategory wantedCategory = ui.ShellState.preferredAudioCategory
            ?? (prevItem != null ? AudioQualityAnalyzer.ClassifyCategory(prevItem) : AudioTierCategory.Atmos);

        int nextIdx = ui.MusicRefs.activeLibraryQueueIndex + delta;
        if (nextIdx < 0) nextIdx = ui.MusicRefs.activeLibraryQueue.Count - 1;
        if (nextIdx >= ui.MusicRefs.activeLibraryQueue.Count) nextIdx = 0;
        ui.MusicRefs.activeLibraryQueueIndex = nextIdx;
        LibraryTrackItem item = ui.MusicRefs.activeLibraryQueue[nextIdx];

        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        if (snap != null) {
            List<LibraryTrackItem> variants = MediaLibraryService.FindVariantsForTrack(
                snap, item.FilePath, item.Title, item.EffectiveAlbumArtist, item.Album);
            if (variants.Count > 1) {
                // Smart Album Continuity: sticky category with scientific quality ranking & intelligent fallback
                // (Atmos -> Surround -> Stereo; Surround -> Atmos -> Stereo; Stereo -> Atmos -> Surround)
                LibraryTrackItem smartPick = AudioQualityAnalyzer.PickBestVariantForNextTrack(variants, wantedCategory, Host);
                if (smartPick != null) {
                    item = smartPick;
                    ui.MusicRefs.activeLibraryQueue[nextIdx] = smartPick;
                }
            }
        }
        ui.Music.LibraryViews.OpenLibraryTrack(item, ui.MusicRefs.activeLibraryQueue, autoPlay: true, preserveCategoryPreference: true);
    }
}
