#nullable enable

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cavernize.Logic.DspRouting;

/// <summary>
/// Pure metadata descriptor for an AES69 SOFA (HRIR/BRIR) spatialization dataset entry.
/// </summary>
public sealed record SofaCatalogEntry(
    string Id,
    string Name,
    string Dataset,
    int SampleRateHz = 48000,
    int TapCount = 256,
    float ReferenceDistanceMeters = 1.20f,
    bool IsBrir = false,
    bool IsDiffuseFieldCompensated = true,
    bool IsBundled = false,
    string? AssetOrRelativePath = null,
    string? License = null,
    IReadOnlyList<string>? Tags = null);

/// <summary>
/// Pure lookup, search, and filtering catalog for AES69 SOFA HRIR/BRIR entries.
/// Accepts in-memory entries, TSV text, JSON text, or streams with zero platform/UI dependencies.
/// </summary>
public sealed class SofaCatalogService {
    readonly List<SofaCatalogEntry> entries;
    readonly Dictionary<string, SofaCatalogEntry> byId;

    /// <summary>
    /// Creates an empty <see cref="SofaCatalogService"/>.
    /// </summary>
    public SofaCatalogService() : this(Array.Empty<SofaCatalogEntry>()) { }

    /// <summary>
    /// Creates a <see cref="SofaCatalogService"/> populated with <paramref name="entries"/>.
    /// </summary>
    public SofaCatalogService(IEnumerable<SofaCatalogEntry> entries) {
        ArgumentNullException.ThrowIfNull(entries);
        this.entries = new List<SofaCatalogEntry>();
        byId = new Dictionary<string, SofaCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (SofaCatalogEntry? entry in entries) {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id)) {
                continue;
            }
            if (!byId.ContainsKey(entry.Id)) {
                this.entries.Add(entry);
                byId[entry.Id] = entry;
            }
        }
    }

    /// <summary>
    /// All indexed SOFA catalog entries.
    /// </summary>
    public IReadOnlyList<SofaCatalogEntry> Entries => entries;

    /// <summary>
    /// Total count of indexed SOFA entries.
    /// </summary>
    public int Count => entries.Count;

    /// <summary>
    /// Looks up an entry by <paramref name="id"/> (case-insensitive), or returns <c>null</c> if absent.
    /// </summary>
    public SofaCatalogEntry? FindById(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return null;
        }
        return byId.TryGetValue(id.Trim(), out SofaCatalogEntry? found) ? found : null;
    }

    /// <summary>
    /// Filters entries belonging to a specific dataset (e.g., <c>"SADIE II"</c>, <c>"TH Köln"</c>, <c>"SONICOM"</c>).
    /// </summary>
    public IReadOnlyList<SofaCatalogEntry> FilterByDataset(string? dataset) {
        if (string.IsNullOrWhiteSpace(dataset)) {
            return entries.ToArray();
        }
        string needle = dataset.Trim();
        List<SofaCatalogEntry> matches = new();
        for (int i = 0; i < entries.Count; i++) {
            if (string.Equals(entries[i].Dataset, needle, StringComparison.OrdinalIgnoreCase)) {
                matches.Add(entries[i]);
            }
        }
        return matches.AsReadOnly();
    }

    /// <summary>
    /// Searches SOFA catalog entries by multi-token query and optional acoustic filters.
    /// </summary>
    public IReadOnlyList<SofaCatalogEntry> Search(
        string? query = null,
        bool? isBrir = null,
        bool? isDiffuseFieldCompensated = null,
        int? minSampleRateHz = null,
        int maxResults = 100) {
        if (maxResults <= 0 || entries.Count == 0) {
            return Array.Empty<SofaCatalogEntry>();
        }

        string[] tokens = Tokenize(query);
        List<(SofaCatalogEntry Entry, int Score)> scored = new();

        for (int i = 0; i < entries.Count; i++) {
            SofaCatalogEntry entry = entries[i];
            if (isBrir.HasValue && entry.IsBrir != isBrir.Value) {
                continue;
            }
            if (isDiffuseFieldCompensated.HasValue && entry.IsDiffuseFieldCompensated != isDiffuseFieldCompensated.Value) {
                continue;
            }
            if (minSampleRateHz.HasValue && entry.SampleRateHz < minSampleRateHz.Value) {
                continue;
            }

            if (tokens.Length == 0) {
                scored.Add((entry, entry.IsBundled ? 10 : 0));
                continue;
            }

            string searchable = BuildSearchBlob(entry);
            bool allMatched = true;
            for (int t = 0; t < tokens.Length; t++) {
                if (!searchable.Contains(tokens[t], StringComparison.OrdinalIgnoreCase)) {
                    allMatched = false;
                    break;
                }
            }
            if (!allMatched) {
                continue;
            }

            int score = entry.IsBundled ? 50 : 0;
            if (entry.Name.Contains(query!.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 100;
            }
            if (string.Equals(entry.Id, query.Trim(), StringComparison.OrdinalIgnoreCase)) {
                score += 250;
            }
            scored.Add((entry, score));
        }

        scored.Sort(static (a, b) => {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase);
        });

        int take = Math.Min(maxResults, scored.Count);
        List<SofaCatalogEntry> results = new(take);
        for (int i = 0; i < take; i++) {
            results.Add(scored[i].Entry);
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Parses a <see cref="SofaCatalogService"/> from a UTF-8 stream (auto-detecting JSON array vs TSV lines).
    /// </summary>
    public static SofaCatalogService FromStream(Stream stream) {
        ArgumentNullException.ThrowIfNull(stream);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return FromText(reader.ReadToEnd());
    }

    /// <summary>
    /// Parses a <see cref="SofaCatalogService"/> from JSON array or TSV text
    /// (<c>id\tname\tdataset\tsampleRateHz\ttapCount\tdistanceM\tisBrir\tisDfc\tisBundled\tpath\tlicense</c>).
    /// </summary>
    public static SofaCatalogService FromText(string text) {
        if (string.IsNullOrWhiteSpace(text)) {
            return new SofaCatalogService();
        }
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith('[')) {
            return FromJson(trimmed);
        }

        List<SofaCatalogEntry> parsed = new();
        using StringReader sr = new(text);
        string? line;
        while ((line = sr.ReadLine()) is not null) {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) {
                continue;
            }
            string[] cols = line.Split('\t');
            if (cols.Length < 3 || string.IsNullOrWhiteSpace(cols[0])) {
                continue;
            }

            int srHz = cols.Length > 3 && int.TryParse(cols[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : 48000;
            int taps = cols.Length > 4 && int.TryParse(cols[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) ? t : 256;
            float dist = cols.Length > 5 && float.TryParse(cols[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float d) ? d : 1.20f;
            bool brir = cols.Length > 6 && ParseBool(cols[6]);
            bool dfc = cols.Length <= 7 || ParseBool(cols[7], defaultValue: true);
            bool bundled = cols.Length > 8 && ParseBool(cols[8]);
            string? path = cols.Length > 9 && !string.IsNullOrWhiteSpace(cols[9]) ? cols[9].Trim() : null;
            string? license = cols.Length > 10 && !string.IsNullOrWhiteSpace(cols[10]) ? cols[10].Trim() : null;

            parsed.Add(new SofaCatalogEntry(
                Id: cols[0].Trim(),
                Name: cols[1].Trim(),
                Dataset: cols[2].Trim(),
                SampleRateHz: srHz,
                TapCount: taps,
                ReferenceDistanceMeters: dist,
                IsBrir: brir,
                IsDiffuseFieldCompensated: dfc,
                IsBundled: bundled,
                AssetOrRelativePath: path,
                License: license));
        }
        return new SofaCatalogService(parsed);
    }

    /// <summary>
    /// Parses a <see cref="SofaCatalogService"/> from a JSON array payload.
    /// </summary>
    public static SofaCatalogService FromJson(string json) {
        if (string.IsNullOrWhiteSpace(json)) {
            return new SofaCatalogService();
        }
        List<SofaCatalogEntry>? items = JsonSerializer.Deserialize<List<SofaCatalogEntry>>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return items is null ? new SofaCatalogService() : new SofaCatalogService(items);
    }

    static bool ParseBool(string raw, bool defaultValue = false) {
        string s = raw.Trim();
        if (s.Length == 0) {
            return defaultValue;
        }
        return s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
    }

    static string[] Tokenize(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

    static string BuildSearchBlob(SofaCatalogEntry entry) {
        StringBuilder sb = new();
        sb.Append(entry.Id).Append(' ')
            .Append(entry.Name).Append(' ')
            .Append(entry.Dataset);
        if (entry.Tags is not null) {
            for (int i = 0; i < entry.Tags.Count; i++) {
                sb.Append(' ').Append(entry.Tags[i]);
            }
        }
        return sb.ToString();
    }
}
