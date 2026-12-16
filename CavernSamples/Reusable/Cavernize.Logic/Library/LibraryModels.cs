#nullable enable

namespace Cavernize.Logic.Library;

/// <summary>
/// Canonical immutable library track record persisted by <see cref="ILibraryIndexStore"/>
/// and consumed by variant merging, smart clean filtering, and playback queuing.
/// </summary>
public sealed record LibraryTrackRecord(
    string Id,
    string Uri,
    string Title,
    string? Artist,
    string? Album,
    string Codec,
    int SampleRate,
    int BitsPerSample,
    int Channels,
    double DurationSeconds,
    long SizeBytes,
    long LastModifiedUtcMs,
    bool IsVideo = false,
    bool HasAtmos = false,
    bool IsLossless = false,
    string? VariantGroupKey = null,
    string? FolderPath = null);

/// <summary>
/// Merged logical track grouping multiple format/quality variants (e.g., Atmos + Hi-Res FLAC + MP3)
/// together with the deterministic preferred variant.
/// </summary>
public sealed record VariantGroup(
    string GroupKey,
    string DisplayTitle,
    string? Artist,
    IReadOnlyList<LibraryTrackRecord> Variants,
    LibraryTrackRecord PreferredVariant);

/// <summary>
/// Deterministic filtering configuration evaluated by <see cref="SmartCleanEngine"/>.
/// </summary>
public sealed record SmartCleanRule(
    bool HideShortClipsUnderSecondsEnabled = false,
    double MinDurationSeconds = 5.0,
    IReadOnlySet<string>? ExcludedFolders = null,
    IReadOnlySet<string>? AllowlistedUris = null);

/// <summary>
/// Output of <see cref="SmartCleanEngine"/> partitioning tracks into kept items and filtered items with reasons.
/// </summary>
public sealed record SmartCleanReport(
    IReadOnlyList<LibraryTrackRecord> KeptTracks,
    IReadOnlyList<(LibraryTrackRecord Track, string Reason)> FilteredTracks);

/// <summary>
/// Playback queue repeat behavior.
/// </summary>
public enum RepeatMode {
    Off = 0,
    All = 1,
    One = 2
}

/// <summary>
/// Incremental progress snapshot emitted by <see cref="LibraryIndexer"/> during library scans.
/// </summary>
public sealed record LibraryIndexProgress(
    int ScannedCount,
    int UpsertedCount,
    int FailedCount,
    string? CurrentUri);

/// <summary>
/// Summary returned upon completion of a <see cref="LibraryIndexer"/> pass.
/// </summary>
public sealed record LibraryIndexSummary(
    int ScannedCount,
    int UpsertedCount,
    int FailedCount);
