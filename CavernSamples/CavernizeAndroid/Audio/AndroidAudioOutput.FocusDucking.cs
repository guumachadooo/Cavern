namespace CavernizeAndroid.Audio;

public sealed partial class AndroidAudioOutput {
    float targetDuckGain = 1.0f;
    float currentDuckGain = 1.0f;

    /// <summary>Target audio-focus ducking gain scalar in [0, 1].</summary>
    public float DuckGain => Volatile.Read(ref targetDuckGain);

    /// <summary>Updates the target ducking gain lock-free from the audio-focus thread.</summary>
    public void SetDuckGain(float gain) {
        float clamped = float.IsFinite(gain) ? Math.Clamp(gain, 0f, 1f) : 1.0f;
        Volatile.Write(ref targetDuckGain, clamped);
    }

    /// <summary>
    /// Applies a zero-allocation, lock-free 40 ms linear ducking gain ramp directly on the interleaved stereo hardware buffer.
    /// </summary>
    internal void ApplyDuckGainRamp(float[] interleavedBuffer, int frames, int sampleRate) {
        if (interleavedBuffer == null || frames <= 0) {
            return;
        }
        int maxFrames = Math.Min(frames, interleavedBuffer.Length >> 1);
        if (maxFrames <= 0) {
            return;
        }

        float target = Volatile.Read(ref targetDuckGain);
        float current = currentDuckGain;

        if (MathF.Abs(current - target) <= 1e-5f) {
            currentDuckGain = target;
            if (MathF.Abs(target - 1.0f) <= 1e-5f) {
                return;
            }
            int sampleCount = maxFrames << 1;
            for (int i = 0; i < sampleCount; i++) {
                interleavedBuffer[i] *= target;
            }
            return;
        }

        int safeSr = Math.Max(8000, sampleRate);
        float maxStepPerFrame = 1.0f / Math.Max(1f, safeSr * 0.040f);
        for (int f = 0; f < maxFrames; f++) {
            float delta = target - current;
            if (MathF.Abs(delta) <= maxStepPerFrame) {
                current = target;
            } else {
                current += delta > 0f ? maxStepPerFrame : -maxStepPerFrame;
            }
            int idx = f << 1;
            interleavedBuffer[idx] *= current;
            interleavedBuffer[idx + 1] *= current;
        }
        currentDuckGain = current;
    }
}
