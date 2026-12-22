#nullable enable

using Android.Content;
using Android.Media;
using Android.OS;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Manages Android <see cref="AudioManager"/> audio focus lifecycle (<see cref="AudioFocusRequestClass"/> on API 26+),
/// enforcing transient loss 60 s resume guards and smooth ducking gain transitions with zero Activity references.
/// </summary>
public sealed class AudioFocusManager : IDisposable {
    const long TransientResumeGuardMs = 60_000L;

    readonly Context appContext;
    readonly AudioManager? audioManager;
    readonly Handler mainHandler;
    readonly FocusChangeListener listener;
    readonly Action<float>? onDuckGainChanged;
    readonly Action<bool>? onPlaybackPauseRequested;
    readonly Action? onPlaybackResumeRequested;
    readonly object sync = new();

    AudioFocusRequestClass? focusRequest;
    bool hasFocus;
    bool pausedByTransientLoss;
    long transientLossTickMs;
    float currentDuckGain = 1.0f;
    bool disposed;

    /// <summary>True while this manager currently holds system audio focus.</summary>
    public bool HasFocus {
        get {
            lock (sync) {
                return hasFocus;
            }
        }
    }

    /// <summary>Latest ducking scalar (<c>0.25</c> while ducked, <c>1.0</c> otherwise).</summary>
    public float CurrentDuckGain {
        get {
            lock (sync) {
                return currentDuckGain;
            }
        }
    }

    public AudioFocusManager(
        Context context,
        Action<float>? onDuckGainChanged = null,
        Action<bool>? onPlaybackPauseRequested = null,
        Action? onPlaybackResumeRequested = null) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        appContext = context.ApplicationContext ?? context;
        audioManager = appContext.GetSystemService(Context.AudioService) as AudioManager;
        mainHandler = new Handler(Looper.MainLooper!);
        this.onDuckGainChanged = onDuckGainChanged;
        this.onPlaybackPauseRequested = onPlaybackPauseRequested;
        this.onPlaybackResumeRequested = onPlaybackResumeRequested;
        listener = new FocusChangeListener(this);
    }

    /// <summary>Requests primary media audio focus before starting playback.</summary>
    public bool RequestFocus() {
        AudioManager? am = null;
        AudioFocusRequestClass? builtReq = null;
        bool alreadyHasFocus = false;
        bool emitGainAlreadyFocused = false;
        lock (sync) {
            if (disposed) {
                return false;
            }
            if (hasFocus) {
                alreadyHasFocus = true;
                pausedByTransientLoss = false;
                transientLossTickMs = 0L;
                UpdateDuckGainLocked(1.0f, out emitGainAlreadyFocused);
            } else {
                am = audioManager;
                if (am != null && OperatingSystem.IsAndroidVersionAtLeast(26)) {
                    if (focusRequest == null) {
                        AudioAttributes attrs = new AudioAttributes.Builder()
                            .SetUsage(AudioUsageKind.Media)!
                            .SetContentType(AudioContentType.Music)!
                            .Build()!;
                        focusRequest = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                            .SetAudioAttributes(attrs)!
                            .SetAcceptsDelayedFocusGain(false)!
                            .SetWillPauseWhenDucked(false)!
                            .SetOnAudioFocusChangeListener(listener, mainHandler)!
                            .Build();
                    }
                    builtReq = focusRequest;
                }
            }
        }
        if (alreadyHasFocus) {
            if (emitGainAlreadyFocused) {
                onDuckGainChanged?.Invoke(1.0f);
            }
            return true;
        }
        if (am == null) {
            return true;
        }

        try {
            AudioFocusRequest result;
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && builtReq != null) {
                result = am.RequestAudioFocus(builtReq);
            } else {
#pragma warning disable CS0618, CA1422
                result = am.RequestAudioFocus(listener, Android.Media.Stream.Music, AudioFocus.Gain);
#pragma warning restore CS0618, CA1422
            }
            bool granted = result == AudioFocusRequest.Granted;
            bool abandonAfterDispose = false;
            bool emitGain = false;
            lock (sync) {
                if (disposed) {
                    abandonAfterDispose = granted;
                } else if (granted) {
                    hasFocus = true;
                    pausedByTransientLoss = false;
                    transientLossTickMs = 0L;
                    UpdateDuckGainLocked(1.0f, out emitGain);
                }
            }
            if (abandonAfterDispose) {
                try {
                    if (OperatingSystem.IsAndroidVersionAtLeast(26) && builtReq != null) {
                        am.AbandonAudioFocusRequest(builtReq);
                    } else {
#pragma warning disable CS0618, CA1422
                        am.AbandonAudioFocus(listener);
#pragma warning restore CS0618, CA1422
                    }
                } catch {
                    // Best-effort abandon after concurrent Dispose
                }
                return false;
            }
            if (emitGain) {
                onDuckGainChanged?.Invoke(1.0f);
            }
            return granted;
        } catch (Exception ex) {
            AppLogger.Warn("AUDIO", $"AudioFocusManager.RequestFocus failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Abandons system audio focus when playback stops or is torn down.</summary>
    public void AbandonFocus() {
        AudioManager? am;
        AudioFocusRequestClass? req;
        bool emitGain;
        lock (sync) {
            am = audioManager;
            req = focusRequest;
            hasFocus = false;
            pausedByTransientLoss = false;
            transientLossTickMs = 0L;
            UpdateDuckGainLocked(1.0f, out emitGain);
        }
        if (emitGain) {
            onDuckGainChanged?.Invoke(1.0f);
        }
        if (am == null) {
            return;
        }
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && req != null) {
                am.AbandonAudioFocusRequest(req);
            } else {
#pragma warning disable CS0618, CA1422
                am.AbandonAudioFocus(listener);
#pragma warning restore CS0618, CA1422
            }
        } catch {
            // Best-effort abandon
        }
    }

    /// <summary>Clears pending transient-loss auto-resume when the user manually pauses or stops.</summary>
    public void NotifyUserPaused() {
        bool emitGain;
        lock (sync) {
            pausedByTransientLoss = false;
            transientLossTickMs = 0L;
            UpdateDuckGainLocked(1.0f, out emitGain);
        }
        if (emitGain) {
            onDuckGainChanged?.Invoke(1.0f);
        }
    }

    void HandleAudioFocusChange(AudioFocus focusChange) {
        bool emitGain = false;
        float gainValue = 1.0f;
        bool requestPause = false;
        bool isPermanentLoss = false;
        bool requestResume = false;

        lock (sync) {
            if (disposed) {
                return;
            }
            switch (focusChange) {
                case AudioFocus.Loss:
                    hasFocus = false;
                    pausedByTransientLoss = false;
                    transientLossTickMs = 0L;
                    UpdateDuckGainLocked(1.0f, out emitGain);
                    gainValue = 1.0f;
                    requestPause = true;
                    isPermanentLoss = true;
                    break;
                case AudioFocus.LossTransient:
                    hasFocus = false;
                    pausedByTransientLoss = true;
                    transientLossTickMs = System.Environment.TickCount64;
                    requestPause = true;
                    isPermanentLoss = false;
                    break;
                case AudioFocus.LossTransientCanDuck:
                    UpdateDuckGainLocked(0.25f, out emitGain);
                    gainValue = 0.25f;
                    break;
                case AudioFocus.Gain:
                    hasFocus = true;
                    UpdateDuckGainLocked(1.0f, out emitGain);
                    gainValue = 1.0f;
                    if (pausedByTransientLoss) {
                        long elapsedMs = System.Environment.TickCount64 - transientLossTickMs;
                        pausedByTransientLoss = false;
                        transientLossTickMs = 0L;
                        if (elapsedMs >= 0 && elapsedMs <= TransientResumeGuardMs) {
                            requestResume = true;
                        }
                    }
                    break;
            }
        }

        if (emitGain) {
            onDuckGainChanged?.Invoke(gainValue);
        }
        if (requestPause) {
            onPlaybackPauseRequested?.Invoke(isPermanentLoss);
        } else if (requestResume) {
            onPlaybackResumeRequested?.Invoke();
        }
    }

    void UpdateDuckGainLocked(float nextGain, out bool changed) {
        float clamped = Math.Clamp(nextGain, 0f, 1f);
        changed = MathF.Abs(currentDuckGain - clamped) > 1e-4f;
        currentDuckGain = clamped;
    }

    public void Dispose() {
        lock (sync) {
            if (disposed) {
                return;
            }
            disposed = true;
        }
        AbandonFocus();
        try {
            focusRequest?.Dispose();
        } catch {
            // Ignore
        }
        focusRequest = null;
        try {
            listener.Dispose();
        } catch {
            // Ignore
        }
    }

    sealed class FocusChangeListener(AudioFocusManager owner) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener {
        public void OnAudioFocusChange(AudioFocus focusChange) => owner.HandleAudioFocusChange(focusChange);
    }
}
