#nullable enable

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cavernize.Logic.Library;

/// <summary>
/// Groups multi-format track variants by normalized <c>(Title, Artist)</c> (stripping codec/format markers)
/// and deterministically picks the preferred variant: Atmos &gt; lossless hi-res &gt; lossless &gt; lossy.
/// </summary>
public static partial class VariantGroupMerger {
    static readonly HashSet<string> LosslessCodecs = new(StringComparer.OrdinalIgnoreCase) {
        "FLAC", "ALAC", "WAV", "PCM", "PCM_S16LE", "PCM_S24LE", "PCM_S32LE", "PCM_F32LE",
        "AIFF", "WV", "WAVPACK", "APE", "CAF", "LAF", "TRUEHD", "MLP"
    };

    static readonly Regex SquareBracketTagRegexInstance = new(
        @"\[[^\[\]]*\]",
        RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    private static Regex SquareBracketTagRegex() => SquareBracketTagRegexInstance;

    static readonly Regex ParenthesizedFormatTagRegexInstance = new(
        @"\([^()]{0,120}(?:dolby\s*atmos|atmos|spatial(?:\s+audio)?|360\s*ra|360\s*reality\s*audio|lossless|hi-?res|flac|alac|truehd|mlp|e-?ac-?3|eac3|ac-?3|joc|adm|aac|mp3|opus|ogg|wav|pcm|dsd|mqa|binaural|\d{1,2}\s*-?\s*bit|\d{2,3}(?:\.\d)?\s*khz|apple\s+digital\s+master|remaster(?:ed)?(?:\s+\d{4})?|\d{4}\s+remaster(?:ed)?)[^()]{0,120}\)",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));

    private static Regex ParenthesizedFormatTagRegex() => ParenthesizedFormatTagRegexInstance;

    [GeneratedRegex(@"(?:^|\s)(?:-\s?)?(?:dolby\s?atmos|atmos|spatial\saudio|hi-?res(?:\slossless)?|lossless|flac|alac|truehd|eac3|e-?ac-?3|mp3|aac|opus|\d{1,2}\s?-?\s?bit|\d{2,3}(?:\.\d)?\s?khz)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TrailingFormatTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    /// <summary>
    /// Groups <paramref name="tracks"/> into <see cref="VariantGroup"/> instances while preserving first-seen group order.
    /// Variants inside each group are ordered from highest to lowest quality, with <see cref="VariantGroup.PreferredVariant"/>
    /// selected as the highest-ranked variant (Atmos &gt; lossless hi-res &gt; lossless &gt; lossy).
    /// </summary>
    public static IReadOnlyList<VariantGroup> Merge(IEnumerable<LibraryTrackRecord> tracks) {
        ArgumentNullException.ThrowIfNull(tracks);

        List<string> orderedKeys = new();
        Dictionary<string, List<LibraryTrackRecord>> buckets = new(StringComparer.OrdinalIgnoreCase);

        foreach (LibraryTrackRecord? track in tracks) {
            if (track is null) {
                continue;
            }
            string key = ComputeGroupKey(track);
            if (!buckets.TryGetValue(key, out List<LibraryTrackRecord>? list)) {
                list = new List<LibraryTrackRecord>();
                buckets[key] = list;
                orderedKeys.Add(key);
            }
            list.Add(track);
        }

        List<VariantGroup> result = new(orderedKeys.Count);
        for (int i = 0; i < orderedKeys.Count; i++) {
            string key = orderedKeys[i];
            List<LibraryTrackRecord> variants = buckets[key];
            variants.Sort(CompareVariantsDescending);
            LibraryTrackRecord preferred = variants[0];
            string displayTitle = StripFormatTags(preferred.Title);
            if (string.IsNullOrWhiteSpace(displayTitle)) {
                displayTitle = preferred.Title;
            }
            result.Add(new VariantGroup(
                GroupKey: key,
                DisplayTitle: displayTitle,
                Artist: preferred.Artist,
                Variants: variants.AsReadOnly(),
                PreferredVariant: preferred));
        }

        return result.AsReadOnly();
    }

    /// <summary>
    /// Computes the deterministic grouping key for <paramref name="track"/> based on explicit
    /// <see cref="LibraryTrackRecord.VariantGroupKey"/> or normalized <c>(Title, Artist)</c>.
    /// </summary>
    public static string ComputeGroupKey(LibraryTrackRecord track) {
        ArgumentNullException.ThrowIfNull(track);
        if (!string.IsNullOrWhiteSpace(track.VariantGroupKey)) {
            return track.VariantGroupKey.Trim();
        }

        string normTitle = NormalizeTitle(track.Title);
        if (string.IsNullOrEmpty(normTitle)) {
            return $"raw||{track.Uri}";
        }

        string normArtist = NormalizeArtist(track.Artist);
        string mediaKind = track.IsVideo ? "vid" : "aud";
        return $"{mediaKind}||{normArtist}||{normTitle}";
    }

    /// <summary>
    /// Strips codec/format tags (e.g., <c>(Atmos)</c>, <c>[FLAC]</c>, <c>24bit</c>) from <paramref name="title"/>
    /// while preserving readable casing for display.
    /// </summary>
    public static string StripFormatTags(string? title) {
        if (string.IsNullOrWhiteSpace(title)) {
            return string.Empty;
        }
        string cleaned = MultiSpaceRegex().Replace(title, " ");
        cleaned = SquareBracketTagRegex().Replace(cleaned, " ");
        cleaned = ParenthesizedFormatTagRegex().Replace(cleaned, " ");
        cleaned = TrailingFormatTokenRegex().Replace(cleaned, " ");
        cleaned = MultiSpaceRegex().Replace(cleaned, " ").Trim(' ', '-', '•', '_');
        return cleaned;
    }

    /// <summary>
    /// Normalizes a track title by stripping format/codec tags, folding diacritics, and collapsing punctuation.
    /// </summary>
    public static string NormalizeTitle(string? title) {
        string stripped = StripFormatTags(title);
        return NormalizeText(stripped);
    }

    /// <summary>
    /// Normalizes an artist name by folding diacritics, lowercasing, and collapsing whitespace/punctuation.
    /// </summary>
    public static string NormalizeArtist(string? artist) => NormalizeText(artist);

    /// <summary>
    /// Picks the highest-priority variant from <paramref name="variants"/>:
    /// Atmos &gt; lossless hi-res &gt; lossless &gt; lossy.
    /// </summary>
    public static LibraryTrackRecord PickPreferredVariant(IReadOnlyList<LibraryTrackRecord> variants) {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count == 0) {
            throw new ArgumentException("Variants collection cannot be empty.", nameof(variants));
        }

        LibraryTrackRecord best = variants[0];
        for (int i = 1; i < variants.Count; i++) {
            if (CompareVariantsDescending(variants[i], best) < 0) {
                best = variants[i];
            }
        }
        return best;
    }

    /// <summary>
    /// Returns the quality tier rank (higher is better):
    /// 4 = Atmos, 3 = Lossless Hi-Res (&gt;16-bit or &gt;48 kHz), 2 = Lossless, 1 = Lossy.
    /// </summary>
    public static int GetQualityTier(LibraryTrackRecord track) {
        ArgumentNullException.ThrowIfNull(track);
        bool isAtmos = IsAtmosTrack(track);
        if (isAtmos) {
            return 4;
        }
        bool isLossless = IsLosslessTrack(track);
        if (isLossless) {
            bool isHiRes = track.BitsPerSample > 16 || track.SampleRate > 48000;
            return isHiRes ? 3 : 2;
        }
        return 1;
    }

    /// <summary>
    /// Compares two variants in descending quality order (negative means <paramref name="left"/> is preferred over <paramref name="right"/>).
    /// </summary>
    public static int CompareVariantsDescending(LibraryTrackRecord left, LibraryTrackRecord right) {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        int tierCmp = GetQualityTier(right).CompareTo(GetQualityTier(left));
        if (tierCmp != 0) {
            return tierCmp;
        }

        // Within Atmos, prefer lossless TrueHD/MLP over lossy E-AC-3 JOC
        int losslessCmp = IsLosslessTrack(right).CompareTo(IsLosslessTrack(left));
        if (losslessCmp != 0) {
            return losslessCmp;
        }

        int channelCmp = right.Channels.CompareTo(left.Channels);
        if (channelCmp != 0) {
            return channelCmp;
        }

        int srCmp = right.SampleRate.CompareTo(left.SampleRate);
        if (srCmp != 0) {
            return srCmp;
        }

        int bitCmp = right.BitsPerSample.CompareTo(left.BitsPerSample);
        if (bitCmp != 0) {
            return bitCmp;
        }

        int sizeCmp = right.SizeBytes.CompareTo(left.SizeBytes);
        if (sizeCmp != 0) {
            return sizeCmp;
        }

        return string.Compare(left.Uri, right.Uri, StringComparison.Ordinal);
    }

    static bool IsAtmosTrack(LibraryTrackRecord track) {
        if (track.HasAtmos) {
            return true;
        }
        if (string.IsNullOrWhiteSpace(track.Codec)) {
            return false;
        }
        return track.Codec.Contains("atmos", StringComparison.OrdinalIgnoreCase)
            || track.Codec.Contains("joc", StringComparison.OrdinalIgnoreCase)
            || track.Codec.Contains("adm", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsLosslessTrack(LibraryTrackRecord track) {
        if (track.IsLossless) {
            return true;
        }
        if (string.IsNullOrWhiteSpace(track.Codec)) {
            return false;
        }
        string codec = track.Codec.Trim();
        if (LosslessCodecs.Contains(codec)) {
            return true;
        }
        return codec.Contains("flac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("alac", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("truehd", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("pcm", StringComparison.OrdinalIgnoreCase);
    }

    static string NormalizeText(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }
        string decomposed = raw.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(decomposed.Length);
        for (int i = 0; i < decomposed.Length; i++) {
            char c = decomposed[i];
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) {
                continue;
            }
            if (char.IsLetterOrDigit(c)) {
                sb.Append(char.ToLowerInvariant(c));
            } else if (sb.Length > 0 && sb[^1] != ' ') {
                sb.Append(' ');
            }
        }
        return sb.ToString().Trim();
    }
}
