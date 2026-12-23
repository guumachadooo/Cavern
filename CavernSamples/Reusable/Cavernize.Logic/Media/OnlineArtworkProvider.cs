#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cavernize.Logic.Capabilities;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Media;

/// <summary>
/// Online album artwork provider backed by the iTunes Search API via injected <see cref="IHttpTransport"/>.
/// </summary>
public sealed class OnlineArtworkProvider : IArtworkProvider {
    /// <summary>Default maximum number of iTunes search results to inspect.</summary>
    public const int DefaultSearchLimit = 8;

    readonly IHttpTransport http;
    readonly int searchLimit;

    /// <inheritdoc />
    public string Id => "itunes-artwork";

    /// <inheritdoc />
    public string DisplayName => "iTunes Artwork";

    /// <inheritdoc />
    public int Priority => 100;

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <summary>Creates a new <see cref="OnlineArtworkProvider"/> using <paramref name="http"/>.</summary>
    /// <param name="http">Portable HTTP transport abstraction.</param>
    /// <param name="searchLimit">Maximum number of iTunes search results to inspect (clamped to 1..50; default 8).</param>
    public OnlineArtworkProvider(IHttpTransport http, int searchLimit = DefaultSearchLimit) {
        ArgumentNullException.ThrowIfNull(http);
        this.http = http;
        this.searchLimit = Math.Clamp(searchLimit, 1, 50);
    }

    /// <inheritdoc />
    public async Task<ArtworkAsset?> FetchArtworkAsync(
        ArtworkQuery query,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(query);

        string term = BuildSearchTerm(query);
        if (string.IsNullOrWhiteSpace(term)) {
            return null;
        }

        string entity = string.IsNullOrWhiteSpace(query.Title) && !string.IsNullOrWhiteSpace(query.Album)
            ? "album"
            : "song";

        string searchUrl =
            $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&media=music&entity={entity}&limit={searchLimit}";

        string? json = await http.GetStringAsync(searchUrl, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) {
            return null;
        }

        string? bestArtworkUrl = SelectBestArtworkUrl(json, query);
        if (string.IsNullOrWhiteSpace(bestArtworkUrl)) {
            return null;
        }

        byte[]? imageBytes = await http.GetBytesAsync(bestArtworkUrl, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (imageBytes == null || imageBytes.Length == 0) {
            return null;
        }

        string mimeType = DetectMimeType(imageBytes, bestArtworkUrl);
        return new ArtworkAsset(imageBytes, mimeType, bestArtworkUrl);
    }

    static string BuildSearchTerm(ArtworkQuery query) {
        List<string> parts = new(3);
        if (!string.IsNullOrWhiteSpace(query.Artist)) {
            parts.Add(query.Artist.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Album)) {
            parts.Add(query.Album.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Title)) {
            parts.Add(query.Title.Trim());
        }
        return string.Join(" ", parts);
    }

    static string? SelectBestArtworkUrl(string json, ArtworkQuery query) {
        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out JsonElement results) ||
                results.ValueKind != JsonValueKind.Array) {
                return null;
            }

            string? bestUrl = null;
            int bestScore = int.MinValue;

            foreach (JsonElement item in results.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    continue;
                }

                string? rawUrl = GetStringProperty(item, "artworkUrl100") ?? GetStringProperty(item, "artworkUrl60");
                if (string.IsNullOrWhiteSpace(rawUrl)) {
                    continue;
                }

                int score = ScoreResult(item, query);
                if (score > bestScore) {
                    bestScore = score;
                    bestUrl = UpgradeArtworkResolution(rawUrl);
                }
            }

            return bestUrl;
        } catch (JsonException) {
            return null;
        }
    }

    static int ScoreResult(JsonElement item, ArtworkQuery query) {
        int score = 0;
        string? trackName = GetStringProperty(item, "trackName");
        string? collectionName = GetStringProperty(item, "collectionName");
        string? artistName = GetStringProperty(item, "artistName");

        if (!string.IsNullOrWhiteSpace(query.Title) && !string.IsNullOrWhiteSpace(trackName)) {
            if (trackName.Equals(query.Title.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 40;
            } else if (trackName.Contains(query.Title.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 20;
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Artist) && !string.IsNullOrWhiteSpace(artistName)) {
            if (artistName.Equals(query.Artist.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 35;
            } else if (artistName.Contains(query.Artist.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 18;
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Album) && !string.IsNullOrWhiteSpace(collectionName)) {
            if (collectionName.Equals(query.Album.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 25;
            } else if (collectionName.Contains(query.Album.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 12;
            }
        }

        return score;
    }

    static string UpgradeArtworkResolution(string rawUrl) {
        if (rawUrl.Contains("100x100bb", StringComparison.Ordinal)) {
            return rawUrl.Replace("100x100bb", "1000x1000bb", StringComparison.Ordinal);
        }
        if (rawUrl.Contains("60x60bb", StringComparison.Ordinal)) {
            return rawUrl.Replace("60x60bb", "1000x1000bb", StringComparison.Ordinal);
        }
        return rawUrl;
    }

    static string? GetStringProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    static string DetectMimeType(byte[] bytes, string url) {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) {
            return "image/png";
        }
        if (bytes.Length >= 12 &&
            bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') {
            return "image/webp";
        }
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) {
            return "image/jpeg";
        }

        if (url.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) {
            return "image/png";
        }
        if (url.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) {
            return "image/webp";
        }
        return "image/jpeg";
    }
}
