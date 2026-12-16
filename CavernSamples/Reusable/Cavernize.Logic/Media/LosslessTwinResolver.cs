#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cavernize.Logic.Media;

/// <summary>
/// Deterministic metadata, duration, and hi-res lossless quality matcher for pairing a track
/// with its highest-fidelity lossless twin.
/// </summary>
public static partial class LosslessTwinResolver {
    const double StrongDurationDeltaSeconds = 3.0;
    const double MaxDurationDeltaSeconds = 8.0;
    const double MinTitleSimilarity = 0.55;
    const double MinArtistSimilarity = 0.35;
    const double MinConfidenceThreshold = 0.55;

    [GeneratedRegex(@"(?:\[[^\]]*\]|\([^\)]*\))", RegexOptions.Compiled)]
    private static partial Regex BracketContentRegex();

    [GeneratedRegex(@"\b(?:dolby\s*atmos|atmos|lossless|hi[- ]?res|flac|alac|wav|aac|eac3|e-ac-3|ac3|truehd|24[- ]?bit|16[- ]?bit|44\.?1\s*k?hz|48\s*k?hz|88\.?2\s*k?hz|96\s*k?hz|192\s*k?hz|spatial\s*audio)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CodecNoiseRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled)]
    private static partial Regex PunctuationRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    /// <summary>
    /// Evaluates <paramref name="candidates"/> against <paramref name="reference"/> and returns the highest-scoring
    /// lossless twin match, or null when no candidate meets matching and duration criteria.
    /// </summary>
    /// <param name="reference">Reference track (typically lossy spatial/Atmos or lower quality).</param>
    /// <param name="candidates">Available candidate tracks to evaluate.</param>
    public static LosslessTwinMatch? FindBestTwin(
        LosslessTwinCandidate reference,
        IEnumerable<LosslessTwinCandidate> candidates) {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidates);

        string refTitle = NormalizeText(reference.Title);
        if (string.IsNullOrEmpty(refTitle)) {
            return null;
        }

        string refArtist = NormalizeText(reference.Artist);
        string refAlbum = NormalizeText(reference.Album);

        LosslessTwinCandidate? bestCandidate = null;
        double bestScore = 0.0;
        string bestReason = string.Empty;

        foreach (LosslessTwinCandidate candidate in candidates) {
            if (candidate == null || !candidate.IsLossless) {
                continue;
            }

            if (!string.IsNullOrEmpty(reference.Uri) &&
                string.Equals(candidate.Uri, reference.Uri, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            double durationDelta = -1.0;
            if (reference.DurationSeconds > 0 && candidate.DurationSeconds > 0) {
                durationDelta = Math.Abs(candidate.DurationSeconds - reference.DurationSeconds);
                if (durationDelta > MaxDurationDeltaSeconds) {
                    continue;
                }
            }

            string candTitle = NormalizeText(candidate.Title);
            double titleSim = ComputeSimilarity(refTitle, candTitle);
            if (titleSim < MinTitleSimilarity) {
                continue;
            }

            string candArtist = NormalizeText(candidate.Artist);
            double artistScore;
            if (!string.IsNullOrEmpty(refArtist) && !string.IsNullOrEmpty(candArtist)) {
                double artistSim = ComputeSimilarity(refArtist, candArtist);
                if (artistSim < MinArtistSimilarity) {
                    continue;
                }
                artistScore = artistSim * 0.25;
            } else {
                artistScore = 0.10;
            }

            string candAlbum = NormalizeText(candidate.Album);
            double albumScore = (!string.IsNullOrEmpty(refAlbum) && !string.IsNullOrEmpty(candAlbum))
                ? ComputeSimilarity(refAlbum, candAlbum) * 0.10
                : 0.04;

            double durationScore;
            if (durationDelta < 0) {
                durationScore = 0.04;
            } else if (durationDelta <= StrongDurationDeltaSeconds) {
                durationScore = (1.0 - (durationDelta / StrongDurationDeltaSeconds) * 0.25) * 0.12;
            } else {
                double tail = (durationDelta - StrongDurationDeltaSeconds) / (MaxDurationDeltaSeconds - StrongDurationDeltaSeconds);
                durationScore = Math.Max(0.0, 1.0 - tail) * 0.06;
            }

            double upgradeBonus = 0.03; // Verified IsLossless base bonus
            if (candidate.BitsPerSample >= 24) {
                upgradeBonus += 0.025;
            } else if (candidate.BitsPerSample >= 20) {
                upgradeBonus += 0.015;
            }

            if (candidate.SampleRate >= 88200) {
                upgradeBonus += 0.025;
            } else if (candidate.SampleRate >= 48000) {
                upgradeBonus += 0.01;
            }

            double totalScore = Math.Clamp((titleSim * 0.45) + artistScore + albumScore + durationScore + upgradeBonus, 0.0, 1.0);
            if (totalScore < MinConfidenceThreshold) {
                continue;
            }

            if (totalScore > bestScore) {
                bestScore = totalScore;
                bestCandidate = candidate;
                bestReason = BuildReason(titleSim, durationDelta, candidate);
            }
        }

        if (bestCandidate == null) {
            return null;
        }

        return new LosslessTwinMatch(bestCandidate, Math.Round(bestScore, 4), bestReason);
    }

    static string BuildReason(double titleSim, double durationDelta, LosslessTwinCandidate candidate) {
        string titleLabel = titleSim >= 0.99 ? "Exact title" : $"Title {(titleSim * 100):0}%";
        string durLabel = durationDelta >= 0
            ? string.Format(CultureInfo.InvariantCulture, "duration Δ{0:0.0}s", durationDelta)
            : "duration n/a";
        string qualityLabel = candidate.SampleRate >= 88200 || candidate.BitsPerSample >= 24
            ? string.Format(CultureInfo.InvariantCulture, "Hi-Res {0} ({1}-bit/{2} Hz)", candidate.Codec, candidate.BitsPerSample, candidate.SampleRate)
            : string.Format(CultureInfo.InvariantCulture, "Lossless {0} ({1}-bit/{2} Hz)", candidate.Codec, candidate.BitsPerSample, candidate.SampleRate);
        return $"{titleLabel}, {durLabel}, {qualityLabel}";
    }

    static string NormalizeText(string? input) {
        if (string.IsNullOrWhiteSpace(input)) {
            return string.Empty;
        }

        string cleaned = BracketContentRegex().Replace(input, static m =>
            CodecNoiseRegex().IsMatch(m.Value) ? " " : $" {m.Value} ");
        cleaned = CodecNoiseRegex().Replace(cleaned, " ");
        cleaned = PunctuationRegex().Replace(cleaned, " ");
        cleaned = MultiSpaceRegex().Replace(cleaned, " ").Trim().ToLowerInvariant();
        return RemoveDiacritics(cleaned);
    }

    static string RemoveDiacritics(string text) {
        string formD = text.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(formD.Length);
        foreach (char c in formD) {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) {
                sb.Append(c);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    static double ComputeSimilarity(string a, string b) {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) {
            return 0.0;
        }
        if (string.Equals(a, b, StringComparison.Ordinal)) {
            return 1.0;
        }
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)) {
            int minLen = Math.Min(a.Length, b.Length);
            int maxLen = Math.Max(a.Length, b.Length);
            return 0.80 + 0.15 * (minLen / (double)maxLen);
        }

        string[] tokensA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] tokensB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokensA.Length == 0 || tokensB.Length == 0) {
            return 0.0;
        }

        HashSet<string> setA = new(tokensA, StringComparer.Ordinal);
        HashSet<string> setB = new(tokensB, StringComparer.Ordinal);
        int intersection = 0;
        foreach (string token in setA) {
            if (setB.Contains(token)) {
                intersection++;
            }
        }

        int union = setA.Count + setB.Count - intersection;
        return union > 0 ? intersection / (double)union : 0.0;
    }
}
