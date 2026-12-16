#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Cavernize.Logic.Media;

namespace Cavernize.Logic.Capabilities;

/// <summary>Base contract for prioritized, availability-aware capability providers.</summary>
public interface ICapabilityProvider {
    /// <summary>Unique stable identifier for this provider.</summary>
    string Id { get; }

    /// <summary>Human-readable provider name.</summary>
    string DisplayName { get; }

    /// <summary>Resolution priority (higher values are tried first).</summary>
    int Priority { get; }

    /// <summary>Whether this provider is currently usable in the active runtime environment.</summary>
    bool IsAvailable { get; }
}

/// <summary>Describes a discoverable audio source entry exposed by an <see cref="IMusicSourceProvider"/>.</summary>
/// <param name="Uri">Canonical source URI or path.</param>
/// <param name="FileName">Display or leaf file name.</param>
/// <param name="SizeBytes">File size in bytes, or 0 if unknown.</param>
/// <param name="LastModifiedUtcMs">Last modified timestamp in UTC milliseconds, or 0 if unknown.</param>
/// <param name="MimeType">Optional MIME type hint.</param>
public sealed record MediaSourceDescriptor(
    string Uri,
    string FileName,
    long SizeBytes,
    long LastModifiedUtcMs,
    string? MimeType = null);

/// <summary>Enumerates audio tracks under a given root URI or location.</summary>
public interface IMusicSourceProvider : ICapabilityProvider {
    /// <summary>Returns true when this provider can enumerate the supplied <paramref name="uri"/>.</summary>
    bool CanHandleUri(string uri);

    /// <summary>Asynchronously enumerates track descriptors under <paramref name="rootUri"/>.</summary>
    IAsyncEnumerable<MediaSourceDescriptor> EnumerateTracksAsync(
        string rootUri,
        CancellationToken cancellationToken = default);
}

/// <summary>Opened stream handle resolved for a track URI.</summary>
/// <param name="Uri">Resolved track URI.</param>
/// <param name="Stream">Readable audio stream.</param>
/// <param name="MimeType">Optional MIME type.</param>
/// <param name="ContentLength">Optional stream byte length.</param>
public sealed record ResolvedAudioStream(
    string Uri,
    Stream Stream,
    string? MimeType,
    long? ContentLength);

/// <summary>Resolves a track URI into a readable <see cref="ResolvedAudioStream"/>.</summary>
public interface IAudioStreamResolver : ICapabilityProvider {
    /// <summary>Attempts to open a readable audio stream for <paramref name="trackUri"/>.</summary>
    Task<ResolvedAudioStream?> ResolveStreamAsync(
        string trackUri,
        CancellationToken cancellationToken = default);
}

/// <summary>Fetches parsed lyrics documents for a track query.</summary>
public interface ILyricsProvider : ICapabilityProvider {
    /// <summary>Fetches lyrics matching <paramref name="query"/>, or null when unavailable.</summary>
    Task<LyricsDocument?> FetchLyricsAsync(
        LyricsQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>Fetches cover artwork assets for a track or album query.</summary>
public interface IArtworkProvider : ICapabilityProvider {
    /// <summary>Fetches artwork matching <paramref name="query"/>, or null when unavailable.</summary>
    Task<ArtworkAsset?> FetchArtworkAsync(
        ArtworkQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>Describes an external or embedded subtitle track associated with a media file.</summary>
/// <param name="Id">Unique subtitle track identifier.</param>
/// <param name="Title">Display title.</param>
/// <param name="LanguageCode">Optional ISO language code.</param>
/// <param name="Format">Optional subtitle format (e.g. srt, vtt, ass).</param>
/// <param name="IsEmbedded">True when muxed inside the media container.</param>
/// <param name="PathOrUri">Optional external file path or URI.</param>
public sealed record SubtitleTrackDescriptor(
    string Id,
    string Title,
    string? LanguageCode,
    string? Format,
    bool IsEmbedded,
    string? PathOrUri = null);

/// <summary>Discovers subtitle tracks associated with a media path or URI.</summary>
public interface ISubtitleProvider : ICapabilityProvider {
    /// <summary>Finds available subtitle tracks for <paramref name="mediaPath"/>.</summary>
    Task<IReadOnlyList<SubtitleTrackDescriptor>> FindSubtitlesAsync(
        string mediaPath,
        CancellationToken cancellationToken = default);
}
