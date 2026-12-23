#nullable enable

using System;
using System.Collections.Generic;

namespace Cavernize.Logic.Media;

/// <summary>Supported parsed lyrics formats.</summary>
public enum LyricsFormat {
    /// <summary>No lyrics available.</summary>
    None,
    /// <summary>Unsynchronized plain text lyrics.</summary>
    Plain,
    /// <summary>Line-synchronized LRC lyrics.</summary>
    Lrc,
    /// <summary>Word/syllable-synchronized enhanced LRC lyrics.</summary>
    EnhancedLrc,
    /// <summary>Timed Text Markup Language XML lyrics.</summary>
    Ttml,
    /// <summary>SubRip or WebVTT timed subtitle/lyrics cues.</summary>
    Srt
}

/// <summary>Metadata and technical stream properties extracted from an audio container.</summary>
public sealed record AudioContainerTags {
    /// <summary>Track title.</summary>
    public string? Title { get; init; }

    /// <summary>Primary artist.</summary>
    public string? Artist { get; init; }

    /// <summary>Album artist.</summary>
    public string? AlbumArtist { get; init; }

    /// <summary>Album title.</summary>
    public string? Album { get; init; }

    /// <summary>1-based track number, or 0 if absent.</summary>
    public int TrackNumber { get; init; }

    /// <summary>Total track count on the disc or album, or 0 if absent.</summary>
    public int TrackTotal { get; init; }

    /// <summary>1-based disc number, or 0 if absent.</summary>
    public int DiscNumber { get; init; }

    /// <summary>Release year or date string.</summary>
    public string? Year { get; init; }

    /// <summary>Genre label.</summary>
    public string? Genre { get; init; }

    /// <summary>Embedded comment or description text.</summary>
    public string? Comment { get; init; }

    /// <summary>Detected audio codec label.</summary>
    public string? Codec { get; init; }

    /// <summary>Audio sample rate in Hz, or 0 if unknown.</summary>
    public int SampleRate { get; init; }

    /// <summary>Declared bits per sample, or 0 if unknown.</summary>
    public int BitsPerSample { get; init; }

    /// <summary>Channel count, or 0 if unknown.</summary>
    public int Channels { get; init; }

    /// <summary>Container-reported duration in seconds, or 0 if unknown.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>True when embedded cover artwork is present in the container.</summary>
    public bool HasEmbeddedArtwork { get; init; }

    /// <summary>Embedded plain or synchronized lyrics text, if present.</summary>
    public string? EmbeddedLyrics { get; init; }

    /// <summary>Embedded track integrated loudness in LUFS (ReplayGain / EBU R128 / Apple iTunNORM), or null if absent.</summary>
    public float? TrackIntegratedLufs { get; init; }
}

/// <summary>Signal-level PCM integrity, dynamic range, effective bit depth, and hi-res spectral verification report.</summary>
public sealed record PcmQualityReport {
    /// <summary>Analyzed sample rate in Hz.</summary>
    public int SampleRate { get; init; }

    /// <summary>Analyzed channel count.</summary>
    public int Channels { get; init; }

    /// <summary>Declared container bit depth.</summary>
    public int DeclaredBitDepth { get; init; }

    /// <summary>Measured effective bit depth from active quantization bits.</summary>
    public int EffectiveBitDepth { get; init; }

    /// <summary>Peak sample level in dBFS.</summary>
    public double PeakDbFs { get; init; }

    /// <summary>Root-mean-square level in dBFS.</summary>
    public double RmsDbFs { get; init; }

    /// <summary>Peak-to-RMS dynamic range (crest factor) in dB.</summary>
    public double TrueDynamicRangeDb { get; init; }

    /// <summary>Ratio of spectral energy above 20 kHz to energy in 10–20 kHz.</summary>
    public double NyquistExtensionRatio { get; init; }

    /// <summary>True when a hi-res (&gt;= 88.2 kHz) stream exhibits negligible ultrasonic content above 20 kHz.</summary>
    public bool IsUpsampledSuspect { get; init; }

    /// <summary>Human-readable quality verdict.</summary>
    public string Verdict { get; init; } = string.Empty;
}

/// <summary>Single word or syllable timing inside a synchronized lyrics line.</summary>
/// <param name="Timestamp">Word start timestamp.</param>
/// <param name="Text">Word or syllable text.</param>
/// <param name="EndTimestamp">Optional word end timestamp.</param>
public sealed record LyricsWordTiming(
    TimeSpan Timestamp,
    string Text,
    TimeSpan? EndTimestamp = null);

/// <summary>Single line inside a parsed <see cref="LyricsDocument"/>.</summary>
/// <param name="Timestamp">Line start timestamp.</param>
/// <param name="EndTimestamp">Optional line end timestamp.</param>
/// <param name="Text">Rendered line text.</param>
/// <param name="WordTimings">Optional word-level timings for enhanced/TTML lyrics.</param>
public sealed record LyricsLine(
    TimeSpan Timestamp,
    TimeSpan? EndTimestamp,
    string Text,
    IReadOnlyList<LyricsWordTiming>? WordTimings = null);

/// <summary>Parsed lyrics container holding format, lines, and synchronization state.</summary>
/// <param name="Format">Detected lyrics format.</param>
/// <param name="Lines">Ordered lyric lines.</param>
/// <param name="RawText">Original raw text.</param>
/// <param name="IsSynced">True when lines carry meaningful timestamps.</param>
public sealed record LyricsDocument(
    LyricsFormat Format,
    IReadOnlyList<LyricsLine> Lines,
    string? RawText = null,
    bool IsSynced = false);

/// <summary>Query parameters for resolving track lyrics.</summary>
/// <param name="Title">Track title.</param>
/// <param name="Artist">Optional artist name.</param>
/// <param name="Album">Optional album title.</param>
/// <param name="DurationSeconds">Optional track duration in seconds.</param>
public sealed record LyricsQuery(
    string Title,
    string? Artist = null,
    string? Album = null,
    double? DurationSeconds = null);

/// <summary>Query parameters for resolving cover artwork.</summary>
/// <param name="Title">Track or release title.</param>
/// <param name="Artist">Optional artist name.</param>
/// <param name="Album">Optional album title.</param>
public sealed record ArtworkQuery(
    string Title,
    string? Artist = null,
    string? Album = null);

/// <summary>Resolved cover artwork image payload.</summary>
/// <param name="ImageBytes">Encoded image bytes.</param>
/// <param name="MimeType">Image MIME type (e.g. image/jpeg, image/png).</param>
/// <param name="SourceUrl">Optional originating URL.</param>
public sealed record ArtworkAsset(
    byte[] ImageBytes,
    string MimeType,
    string? SourceUrl = null);

/// <summary>Metadata describing a candidate track for lossless twin matching.</summary>
/// <param name="Uri">Candidate file path or URI.</param>
/// <param name="Title">Track title.</param>
/// <param name="Artist">Optional artist name.</param>
/// <param name="Album">Optional album title.</param>
/// <param name="DurationSeconds">Track duration in seconds.</param>
/// <param name="SampleRate">Sample rate in Hz.</param>
/// <param name="BitsPerSample">Bit depth per sample.</param>
/// <param name="Channels">Audio channel count.</param>
/// <param name="Codec">Codec identifier.</param>
/// <param name="IsLossless">True when candidate uses a lossless codec.</param>
public sealed record LosslessTwinCandidate(
    string Uri,
    string Title,
    string? Artist,
    string? Album,
    double DurationSeconds,
    int SampleRate,
    int BitsPerSample,
    int Channels,
    string Codec,
    bool IsLossless);

/// <summary>Scored match result returned by <see cref="LosslessTwinResolver"/>.</summary>
/// <param name="Candidate">Winning lossless candidate.</param>
/// <param name="ConfidenceScore">Normalized match confidence in [0, 1].</param>
/// <param name="Reason">Human-readable breakdown of the match.</param>
public sealed record LosslessTwinMatch(
    LosslessTwinCandidate Candidate,
    double ConfidenceScore,
    string Reason);
