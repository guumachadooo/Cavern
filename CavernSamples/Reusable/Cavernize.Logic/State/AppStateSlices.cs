#nullable enable

namespace Cavernize.Logic.State;

/// <summary>Immutable playback transport and session state slice.</summary>
public sealed record PlaybackStateSlice(
    bool IsPlaying,
    bool IsBuffering,
    string? ActiveTrackUri,
    string? ActiveTrackTitle,
    double PositionSeconds,
    double DurationSeconds,
    string AudioRoute,
    int SampleRate,
    bool HasActiveSession);

/// <summary>Immutable playback queue state slice.</summary>
public sealed record QueueStateSlice(
    IReadOnlyList<string> TrackUris,
    int ActiveIndex,
    bool ShuffleEnabled,
    int RepeatMode);

/// <summary>Immutable media library indexing and variant grouping state slice.</summary>
public sealed record LibraryStateSlice(
    int TotalTracks,
    int VariantGroupsCount,
    bool IsIndexing,
    double IndexProgress,
    string? LastScanError);

/// <summary>Immutable spatial rendering and DSP topology state slice.</summary>
public sealed record SpatialDspStateSlice(
    int RenderTargetIndex,
    bool HeadphoneVirtualizer,
    bool SpeakerVirtualizer,
    bool SpeakerXtcEnabled,
    bool VirtualRoomAmbienceEnabled,
    bool BitExactBypass,
    bool MatrixUpmixing,
    bool CavernizeUpmix,
    bool AtmosAwareUpmix,
    string? ActiveSofaProfileId,
    string? ActiveAutoEqProfileId,
    long Generation);

/// <summary>Immutable neural worker session and memory telemetry state slice.</summary>
public sealed record NeuralStateSlice(
    string ExecutionProvider,
    bool IsSessionActive,
    string? ActiveModelId,
    double EstimatedPeakPssMb,
    int WorkerStatusCode);

/// <summary>Immutable offline batch/stem export job state slice.</summary>
public sealed record ExportStateSlice(
    bool IsExporting,
    double Progress,
    string? ActiveJobId,
    string? OutputPath,
    string? LastError);

/// <summary>Immutable user preferences and global output gain state slice.</summary>
public sealed record SettingsStateSlice(
    string LanguageCode,
    bool ProMode,
    bool Force24Bit,
    bool SurroundSwap,
    float GainDb,
    float LfeVolume);

/// <summary>
/// Atomic root snapshot aggregating all reactive application state slices at a given <see cref="StateEpoch"/>.
/// </summary>
public sealed record AppStateSnapshot(
    StateEpoch Epoch,
    PlaybackStateSlice Playback,
    QueueStateSlice Queue,
    LibraryStateSlice Library,
    SpatialDspStateSlice SpatialDsp,
    NeuralStateSlice Neural,
    ExportStateSlice Export,
    SettingsStateSlice Settings) {
    /// <summary>Default initial snapshot at <see cref="StateEpoch.Zero"/>.</summary>
    public static AppStateSnapshot Initial { get; } = new(
        StateEpoch.Zero,
        new PlaybackStateSlice(false, false, null, null, 0d, 0d, "Speaker", 48000, false),
        new QueueStateSlice(Array.Empty<string>(), -1, false, 0),
        new LibraryStateSlice(0, 0, false, 0d, null),
        new SpatialDspStateSlice(0, false, false, false, false, false, false, false, false, null, null, 0L),
        new NeuralStateSlice("CPU", false, null, 0d, 0),
        new ExportStateSlice(false, 0d, null, null, null),
        new SettingsStateSlice("en", false, false, false, 0f, 1f));
}
