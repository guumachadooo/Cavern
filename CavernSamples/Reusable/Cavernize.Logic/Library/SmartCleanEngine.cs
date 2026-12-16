#nullable enable

namespace Cavernize.Logic.Library;

/// <summary>
/// Deterministic library filtering engine enforcing allowlist overrides, excluded folder prefix rules,
/// minimum short-clip duration thresholds, and exact-URI deduplication.
/// </summary>
public static class SmartCleanEngine {
    public const string ReasonDuplicateUri = "DuplicateUri";
    public const string ReasonExcludedFolder = "ExcludedFolder";
    public const string ReasonShortClip = "ShortClip";

    /// <summary>
    /// Evaluates <paramref name="tracks"/> against <paramref name="rule"/> deterministically,
    /// returning kept tracks and filtered tracks paired with their rejection reason.
    /// </summary>
    public static SmartCleanReport Evaluate(IEnumerable<LibraryTrackRecord> tracks, SmartCleanRule? rule = null) {
        ArgumentNullException.ThrowIfNull(tracks);

        SmartCleanRule effectiveRule = rule ?? new SmartCleanRule();
        HashSet<string> seenUris = new(StringComparer.Ordinal);
        List<string> normalizedExcludedFolders = NormalizeFolders(effectiveRule.ExcludedFolders);

        List<LibraryTrackRecord> kept = new();
        List<(LibraryTrackRecord Track, string Reason)> filtered = new();

        foreach (LibraryTrackRecord? track in tracks) {
            if (track is null) {
                continue;
            }

            // 1. Exact-URI deduplication always applies, even for allowlisted URIs
            if (!seenUris.Add(track.Uri)) {
                filtered.Add((track, ReasonDuplicateUri));
                continue;
            }

            // 2. Allowlist overrides excluded folder and short-clip rules
            if (effectiveRule.AllowlistedUris is not null && effectiveRule.AllowlistedUris.Contains(track.Uri)) {
                kept.Add(track);
                continue;
            }

            // 3. Excluded folder prefix check
            if (normalizedExcludedFolders.Count > 0 && IsInExcludedFolder(track, normalizedExcludedFolders)) {
                filtered.Add((track, ReasonExcludedFolder));
                continue;
            }

            // 4. Short-clip duration check (only when duration is known > 0)
            if (effectiveRule.HideShortClipsUnderSecondsEnabled
                && effectiveRule.MinDurationSeconds > 0
                && track.DurationSeconds > 0
                && track.DurationSeconds < effectiveRule.MinDurationSeconds) {
                filtered.Add((track, ReasonShortClip));
                continue;
            }

            kept.Add(track);
        }

        return new SmartCleanReport(kept.AsReadOnly(), filtered.AsReadOnly());
    }

    static List<string> NormalizeFolders(IReadOnlySet<string>? excludedFolders) {
        List<string> result = new();
        if (excludedFolders is null || excludedFolders.Count == 0) {
            return result;
        }
        foreach (string folder in excludedFolders) {
            string norm = NormalizeFolder(folder);
            if (!string.IsNullOrEmpty(norm)) {
                result.Add(norm);
            }
        }
        return result;
    }

    static bool IsInExcludedFolder(LibraryTrackRecord track, List<string> excludedFolders) {
        string candidateFolder = !string.IsNullOrWhiteSpace(track.FolderPath)
            ? NormalizeFolder(track.FolderPath)
            : ExtractFolderFromUri(track.Uri);

        if (string.IsNullOrEmpty(candidateFolder)) {
            return false;
        }

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        for (int i = 0; i < excludedFolders.Count; i++) {
            string ex = excludedFolders[i];
            if (string.Equals(candidateFolder, ex, comparison)
                || (ex == "/"
                    ? candidateFolder.StartsWith("/", comparison)
                    : candidateFolder.StartsWith(ex + "/", comparison))) {
                return true;
            }
        }

        return false;
    }

    static string ExtractFolderFromUri(string uri) {
        if (string.IsNullOrWhiteSpace(uri)) {
            return string.Empty;
        }
        string normalized = NormalizePath(uri);
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0) {
            return string.Empty;
        }
        if (lastSlash == 0) {
            return "/";
        }
        return NormalizeFolder(normalized.Substring(0, lastSlash));
    }

    static string NormalizeFolder(string? path) {
        string norm = NormalizePath(path);
        if (norm.Length > 1) {
            norm = norm.TrimEnd('/');
            if (norm.Length == 0) {
                norm = "/";
            }
        }
        return norm;
    }

    static string NormalizePath(string? path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return string.Empty;
        }
        string trimmed = path.Trim();
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && uri.IsFile) {
                trimmed = uri.LocalPath;
            } else {
                trimmed = trimmed.Substring("file://".Length);
            }
        }
        return trimmed.Replace('\\', '/');
    }
}
