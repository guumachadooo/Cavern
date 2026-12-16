using Cavernize.Logic.Spatial;

namespace CavernizeAndroid.Audio;

/// <summary>
/// Immutable lock-free snapshot of the active audio output backend and hardware/DSP timing parameters
/// published under <c>lifecycleLock</c> via <see cref="Volatile.Write{T}"/> and consumed lock-free
/// by the RT audio thread and telemetry readers.
/// </summary>
internal sealed class AudioBackendSnapshot {
    /// <summary>Default idle legacy snapshot.</summary>
    public static readonly AudioBackendSnapshot Default = new(
        ActiveProAudioBackendKind.LegacyAudioTrack,
        hwSampleRate: 48000,
        activeSampleRate: 48000,
        dspSampleRate: 48000,
        framesPerWrite: 256,
        halBurstFrames: 128,
        legacyBufferFrames: 0,
        isFloat32: true,
        isLowLatency: false,
        routeEpoch: 0);

    /// <summary>Active output backend kind.</summary>
    public ActiveProAudioBackendKind Backend { get; }

    /// <summary>Actual hardware stream sample rate in Hz.</summary>
    public int HwSampleRate { get; }

    /// <summary>Active configured hardware sample rate in Hz.</summary>
    public int ActiveSampleRate { get; }

    /// <summary>Current upstream Cavern DSP sample rate in Hz.</summary>
    public int DspSampleRate { get; }

    /// <summary>Configured frames per audio loop write burst.</summary>
    public int FramesPerWrite { get; }

    /// <summary>Reported HAL hardware burst size in frames.</summary>
    public int HalBurstFrames { get; }

    /// <summary>Allocated legacy AudioTrack buffer size in frames.</summary>
    public int LegacyBufferFrames { get; }

    /// <summary>True when Float32 output encoding is active.</summary>
    public bool IsFloat32 { get; }

    /// <summary>True when low-latency performance mode is active.</summary>
    public bool IsLowLatency { get; }

    /// <summary>Monotonic route epoch associated with this backend snapshot.</summary>
    public long RouteEpoch { get; }

    public AudioBackendSnapshot(
        ActiveProAudioBackendKind backend,
        int hwSampleRate,
        int activeSampleRate,
        int dspSampleRate,
        int framesPerWrite,
        int halBurstFrames,
        int legacyBufferFrames,
        bool isFloat32,
        bool isLowLatency,
        long routeEpoch) {
        Backend = backend;
        HwSampleRate = hwSampleRate;
        ActiveSampleRate = activeSampleRate;
        DspSampleRate = dspSampleRate;
        FramesPerWrite = framesPerWrite;
        HalBurstFrames = halBurstFrames;
        LegacyBufferFrames = legacyBufferFrames;
        IsFloat32 = isFloat32;
        IsLowLatency = isLowLatency;
        RouteEpoch = routeEpoch;
    }

    /// <summary>Returns true if all snapshot fields match the given state.</summary>
    public bool Matches(
        ActiveProAudioBackendKind backend,
        int hwSampleRate,
        int activeSampleRate,
        int dspSampleRate,
        int framesPerWrite,
        int halBurstFrames,
        int legacyBufferFrames,
        bool isFloat32,
        bool isLowLatency,
        long routeEpoch) =>
        Backend == backend &&
        HwSampleRate == hwSampleRate &&
        ActiveSampleRate == activeSampleRate &&
        DspSampleRate == dspSampleRate &&
        FramesPerWrite == framesPerWrite &&
        HalBurstFrames == halBurstFrames &&
        LegacyBufferFrames == legacyBufferFrames &&
        IsFloat32 == isFloat32 &&
        IsLowLatency == isLowLatency &&
        RouteEpoch == routeEpoch;
}
