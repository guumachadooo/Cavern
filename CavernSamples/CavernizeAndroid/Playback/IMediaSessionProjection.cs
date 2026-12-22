#nullable enable

using Android.Graphics;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Swappable media-session projection boundary (<c>MediaSession</c> or future AndroidX <c>Media3</c>)
/// owned by <see cref="CavernizePlaybackService"/> / <see cref="PlaybackStateManager"/>.
/// </summary>
public interface IMediaSessionProjection : IDisposable {
    event Action? PlayRequested;
    event Action? PauseRequested;
    event Action? PlayPauseRequested;
    event Action? StopRequested;
    event Action? SkipPreviousRequested;
    event Action? SkipNextRequested;
    event Action? Rewind10Requested;
    event Action? Forward10Requested;
    event Action<long>? SeekRequestedMs;

    void UpdateMetadata(string title, string artist, string album, double durationSeconds, Bitmap? artwork = null);
    void UpdatePlaybackState(bool isPlaying, double positionSeconds, bool showNotification);
    void CancelNotification();
}
