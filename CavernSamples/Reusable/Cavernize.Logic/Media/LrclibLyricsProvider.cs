#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cavernize.Logic.Capabilities;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Media;

/// <summary>
/// Online lyrics provider backed by the LRCLIB API via injected <see cref="IHttpTransport"/>.
/// </summary>
public sealed class LrclibLyricsProvider : ILyricsProvider {
    readonly IHttpTransport http;

    /// <inheritdoc />
    public string Id => "lrclib";

    /// <inheritdoc />
    public string DisplayName => "LRCLIB";

    /// <inheritdoc />
    public int Priority => 100;

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <summary>Creates a new <see cref="LrclibLyricsProvider"/> using <paramref name="http"/>.</summary>
    /// <param name="http">Portable HTTP transport abstraction.</param>
    public LrclibLyricsProvider(IHttpTransport http) {
        ArgumentNullException.ThrowIfNull(http);
        this.http = http;
    }

    /// <inheritdoc />
    public async Task<LyricsDocument?> FetchLyricsAsync(
        LyricsQuery query,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Title)) {
            return null;
        }

        string title = query.Title.Trim();
        string? artist = string.IsNullOrWhiteSpace(query.Artist) ? null : query.Artist.Trim();
        string? album = string.IsNullOrWhiteSpace(query.Album) ? null : query.Album.Trim();

        if (artist != null) {
            string exactUrl = BuildGetUrl(title, artist, album, query.DurationSeconds);
            LyricsDocument? doc = await TryFetchFromGetEndpointAsync(exactUrl, cancellationToken).ConfigureAwait(false);
            if (doc != null) {
                return doc;
            }

            if (album != null || query.DurationSeconds is > 0) {
                string relaxedUrl = BuildGetUrl(title, artist, album: null, durationSeconds: null);
                doc = await TryFetchFromGetEndpointAsync(relaxedUrl, cancellationToken).ConfigureAwait(false);
                if (doc != null) {
                    return doc;
                }
            }
        }

        string searchTerm = artist != null ? $"{artist} {title}" : title;
        string searchUrl = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(searchTerm)}";
        return await TryFetchFromSearchEndpointAsync(searchUrl, cancellationToken).ConfigureAwait(false);
    }

    async Task<LyricsDocument?> TryFetchFromGetEndpointAsync(string url, CancellationToken cancellationToken) {
        string? json = await http.GetStringAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) {
            return null;
        }

        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) {
                return ParseCandidateObject(doc.RootElement);
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array) {
                return PickBestFromArray(doc.RootElement);
            }
        } catch (JsonException) {
            return null;
        }

        return null;
    }

    async Task<LyricsDocument?> TryFetchFromSearchEndpointAsync(string url, CancellationToken cancellationToken) {
        string? json = await http.GetStringAsync(url, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) {
            return null;
        }

        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array) {
                return PickBestFromArray(doc.RootElement);
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Object) {
                return ParseCandidateObject(doc.RootElement);
            }
        } catch (JsonException) {
            return null;
        }

        return null;
    }

    static LyricsDocument? PickBestFromArray(JsonElement array) {
        LyricsDocument? plainFallback = null;
        foreach (JsonElement item in array.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.Object) {
                continue;
            }

            LyricsDocument? parsed = ParseCandidateObject(item);
            if (parsed == null) {
                continue;
            }

            if (parsed.IsSynced) {
                return parsed;
            }

            plainFallback ??= parsed;
        }

        return plainFallback;
    }

    static LyricsDocument? ParseCandidateObject(JsonElement element) {
        if (element.TryGetProperty("instrumental", out JsonElement instEl) &&
            instEl.ValueKind == JsonValueKind.True) {
            return null;
        }

        string? synced = element.TryGetProperty("syncedLyrics", out JsonElement syncedEl) &&
                         syncedEl.ValueKind == JsonValueKind.String
            ? syncedEl.GetString()
            : null;

        if (!string.IsNullOrWhiteSpace(synced)) {
            LyricsDocument syncedDoc = MultiFormatLyricsParser.Parse(synced, "lrc");
            if (syncedDoc.Format != LyricsFormat.None && syncedDoc.Lines.Count > 0) {
                return syncedDoc;
            }
        }

        string? plain = element.TryGetProperty("plainLyrics", out JsonElement plainEl) &&
                        plainEl.ValueKind == JsonValueKind.String
            ? plainEl.GetString()
            : null;

        if (!string.IsNullOrWhiteSpace(plain)) {
            LyricsDocument plainDoc = MultiFormatLyricsParser.Parse(plain, "plain");
            if (plainDoc.Format != LyricsFormat.None && plainDoc.Lines.Count > 0) {
                return plainDoc;
            }
        }

        return null;
    }

    static string BuildGetUrl(string title, string? artist, string? album, double? durationSeconds) {
        List<string> queryParts = new(4) {
            $"track_name={Uri.EscapeDataString(title)}"
        };

        if (!string.IsNullOrWhiteSpace(artist)) {
            queryParts.Add($"artist_name={Uri.EscapeDataString(artist)}");
        }
        if (!string.IsNullOrWhiteSpace(album)) {
            queryParts.Add($"album_name={Uri.EscapeDataString(album)}");
        }
        if (durationSeconds is > 0) {
            int roundedSec = (int)Math.Round(durationSeconds.Value);
            queryParts.Add($"duration={roundedSec.ToString(CultureInfo.InvariantCulture)}");
        }

        return "https://lrclib.net/api/get?" + string.Join("&", queryParts);
    }
}
