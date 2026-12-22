#nullable enable

using Android.Content;
using Android.Graphics;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Platform <see cref="Android.Media.Session.MediaSession"/> projection backed by
/// <see cref="MediaPlaybackNotificationManager"/> with zero external NuGet dependencies.
/// </summary>
public sealed class PlatformMediaSessionProjection : IMediaSessionProjection {
    readonly MediaPlaybackNotificationManager inner;
    bool disposed;

    public MediaPlaybackNotificationManager InnerManager => inner;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? PlayPauseRequested;
    public event Action? StopRequested;
    public event Action? SkipPreviousRequested;
    public event Action? SkipNextRequested;
    public event Action? Rewind10Requested;
    public event Action? Forward10Requested;
    public event Action<long>? SeekRequestedMs;

    public PlatformMediaSessionProjection(Context context) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        inner = new MediaPlaybackNotificationManager(context.ApplicationContext ?? context);
        inner.PlayRequested += () => PlayRequested?.Invoke();
        inner.PauseRequested += () => PauseRequested?.Invoke();
        inner.PlayPauseRequested += () => PlayPauseRequested?.Invoke();
        inner.StopRequested += () => StopRequested?.Invoke();
        inner.SkipPreviousRequested += () => SkipPreviousRequested?.Invoke();
        inner.SkipNextRequested += () => SkipNextRequested?.Invoke();
        inner.Rewind10Requested += () => Rewind10Requested?.Invoke();
        inner.Forward10Requested += () => Forward10Requested?.Invoke();
        inner.SeekRequestedMs += ms => SeekRequestedMs?.Invoke(ms);
    }

    public void UpdateMetadata(string title, string artist, string album, double durationSeconds, Bitmap? artwork = null) =>
        inner.UpdateMetadata(title, artist, album, durationSeconds, artwork);

    public void UpdatePlaybackState(bool isPlaying, double positionSeconds, bool showNotification) =>
        inner.UpdatePlaybackState(isPlaying, positionSeconds, showNotification);

    public void CancelNotification() => inner.CancelNotification();

    public void Dispose() {
        if (disposed) {
            return;
        }
        disposed = true;
        inner.Dispose();
    }
}
