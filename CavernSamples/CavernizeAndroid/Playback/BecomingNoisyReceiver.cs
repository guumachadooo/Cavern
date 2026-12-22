#nullable enable

using Android.Content;
using Android.Media;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Listens for <see cref="AudioManager.ActionAudioBecomingNoisy"/> and triggers synchronous pre-reroute pause
/// before Android routes playback from disconnected headphones/USB/BT to the phone speaker.
/// </summary>
public sealed class BecomingNoisyReceiver : IDisposable {
    readonly Context appContext;
    readonly Action onBecomingNoisy;
    readonly NoisyBroadcastReceiver receiver;
    readonly object sync = new();

    bool registered;
    bool disposed;

    public BecomingNoisyReceiver(Context context, Action onBecomingNoisy) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        appContext = context.ApplicationContext ?? context;
        this.onBecomingNoisy = onBecomingNoisy ?? throw new ArgumentNullException(nameof(onBecomingNoisy));
        receiver = new NoisyBroadcastReceiver(this);
    }

    /// <summary>Registers the receiver idempotently on the application context.</summary>
    public void Register() {
        lock (sync) {
            if (disposed || registered) {
                return;
            }
            try {
                IntentFilter filter = new(AudioManager.ActionAudioBecomingNoisy);
                if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
                    appContext.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
                } else {
                    appContext.RegisterReceiver(receiver, filter);
                }
                registered = true;
            } catch (Exception ex) {
                AppLogger.Warn("AUDIO", $"BecomingNoisyReceiver.Register failed: {ex.Message}");
            }
        }
    }

    /// <summary>Unregisters the receiver idempotently.</summary>
    public void Unregister() {
        lock (sync) {
            if (!registered) {
                return;
            }
            registered = false;
            try {
                appContext.UnregisterReceiver(receiver);
            } catch {
                // Ignore if already unregistered
            }
        }
    }

    void HandleBroadcast(Intent? intent) {
        if (disposed || intent == null) {
            return;
        }
        if (string.Equals(intent.Action, AudioManager.ActionAudioBecomingNoisy, StringComparison.Ordinal)) {
            AppLogger.Info("AUDIO", "ACTION_AUDIO_BECOMING_NOISY received -> synchronous pre-reroute pause.");
            onBecomingNoisy();
        }
    }

    public void Dispose() {
        lock (sync) {
            if (disposed) {
                return;
            }
            disposed = true;
        }
        Unregister();
        try {
            receiver.Dispose();
        } catch {
            // Ignore
        }
    }

    sealed class NoisyBroadcastReceiver(BecomingNoisyReceiver owner) : BroadcastReceiver {
        public override void OnReceive(Context? context, Intent? intent) => owner.HandleBroadcast(intent);
    }
}
