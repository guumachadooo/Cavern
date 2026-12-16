#nullable enable

using System.Globalization;
using System.Text;
using System.Text.Json;

using Cavern.Filters;

using Cavernize.Logic.Spatial;

namespace Cavernize.Logic.DspRouting;

/// <summary>
/// Pure searchable catalog and device-matching engine for AutoEq headphone compensation profiles.
/// Zero platform/UI dependencies — accepts <see cref="AutoEqCatalogEntry"/> collections, streams, or TSV/JSON/APO text.
/// </summary>
public sealed class AutoEqCatalog {
    static readonly HashSet<string> GenericDeviceStopWords = new(StringComparer.OrdinalIgnoreCase) {
        "audio", "bluetooth", "bt", "device", "earbuds", "earphone", "earphones",
        "headphone", "headphones", "headset", "hands", "free", "handsfree", "le",
        "phone", "speaker", "speakers", "stereo", "usb", "usbc", "wired", "wireless",
        "adapter", "dongle", "dac", "amp", "android", "samsung", "pixel", "builtin", "my"
    };

    readonly List<AutoEqCatalogEntry> entries;
    readonly Dictionary<string, AutoEqCatalogEntry> catalogById;
    readonly Dictionary<string, AutoEqHeadphoneProfile> bundledById;

    /// <summary>
    /// Creates an empty <see cref="AutoEqCatalog"/>.
    /// </summary>
    public AutoEqCatalog()
        : this(Array.Empty<AutoEqCatalogEntry>(), Array.Empty<AutoEqHeadphoneProfile>()) { }

    /// <summary>
    /// Creates an <see cref="AutoEqCatalog"/> from <paramref name="entries"/> and optional pre-parsed <paramref name="bundledProfiles"/>.
    /// </summary>
    public AutoEqCatalog(
        IEnumerable<AutoEqCatalogEntry> entries,
        IEnumerable<AutoEqHeadphoneProfile>? bundledProfiles = null) {
        ArgumentNullException.ThrowIfNull(entries);

        this.entries = new List<AutoEqCatalogEntry>();
        catalogById = new Dictionary<string, AutoEqCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        bundledById = new Dictionary<string, AutoEqHeadphoneProfile>(StringComparer.OrdinalIgnoreCase);

        foreach (AutoEqCatalogEntry? entry in entries) {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id)) {
                continue;
            }
            if (!catalogById.ContainsKey(entry.Id)) {
                this.entries.Add(entry);
                catalogById[entry.Id] = entry;
            }
        }

        if (bundledProfiles is not null) {
            foreach (AutoEqHeadphoneProfile? profile in bundledProfiles) {
                if (profile is null || string.IsNullOrWhiteSpace(profile.Id)) {
                    continue;
                }
                bundledById[profile.Id] = profile;
            }
        }
    }

    /// <summary>
    /// All indexed catalog entries.
    /// </summary>
    public IReadOnlyList<AutoEqCatalogEntry> Entries => entries;

    /// <summary>
    /// Total number of indexed AutoEq models.
    /// </summary>
    public int Count => entries.Count;

    /// <summary>
    /// Looks up a catalog entry by <paramref name="id"/> (case-insensitive), or returns <c>null</c>.
    /// </summary>
    public AutoEqCatalogEntry? FindById(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return null;
        }
        return catalogById.TryGetValue(id.Trim(), out AutoEqCatalogEntry? found) ? found : null;
    }

    /// <summary>
    /// Returns a pre-loaded bundled offline <see cref="AutoEqHeadphoneProfile"/> by <paramref name="id"/>, or <c>null</c>.
    /// </summary>
    public AutoEqHeadphoneProfile? TryGetBundledProfile(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return null;
        }
        return bundledById.TryGetValue(id.Trim(), out AutoEqHeadphoneProfile? found) ? found : null;
    }

    /// <summary>
    /// Searches the catalog using multi-token fuzzy matching and optional form-factor / bundled-only filtering.
    /// </summary>
    public IReadOnlyList<AutoEqCatalogEntry> Search(
        string? query = null,
        HeadphoneFormFactor? formFactor = null,
        bool bundledOnly = false,
        int maxResults = 60) {
        if (maxResults <= 0 || entries.Count == 0) {
            return Array.Empty<AutoEqCatalogEntry>();
        }

        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0) {
            List<AutoEqCatalogEntry> defaults = new();
            for (int i = 0; i < entries.Count; i++) {
                AutoEqCatalogEntry e = entries[i];
                if (formFactor.HasValue && e.FormFactor != formFactor.Value) {
                    continue;
                }
                if (bundledOnly && !e.IsBundledOffline) {
                    continue;
                }
                if (!bundledOnly && !e.IsBundledOffline && entries.Count > maxResults) {
                    continue;
                }
                defaults.Add(e);
            }
            if (defaults.Count == 0 && !bundledOnly) {
                for (int i = 0; i < entries.Count; i++) {
                    if (!formFactor.HasValue || entries[i].FormFactor == formFactor.Value) {
                        defaults.Add(entries[i]);
                    }
                }
            }
            defaults.Sort(static (a, b) => {
                int rankCmp = b.SourceRank.CompareTo(a.SourceRank);
                return rankCmp != 0 ? rankCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return defaults.Take(maxResults).ToArray();
        }

        string normalizedQuery = NormalizeSearchText(trimmed);
        string[] queryTokens = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (queryTokens.Length == 0) {
            return Array.Empty<AutoEqCatalogEntry>();
        }

        List<(AutoEqCatalogEntry Entry, int Score)> scored = new(Math.Min(128, entries.Count));
        for (int i = 0; i < entries.Count; i++) {
            AutoEqCatalogEntry entry = entries[i];
            if (formFactor.HasValue && entry.FormFactor != formFactor.Value) {
                continue;
            }
            if (bundledOnly && !entry.IsBundledOffline) {
                continue;
            }

            string normName = NormalizeSearchText(entry.Name);
            string normRig = NormalizeSearchText(entry.MeasurementRig);

            bool allTokensFound = true;
            int tokenHits = 0;
            for (int t = 0; t < queryTokens.Length; t++) {
                string tok = queryTokens[t];
                if (normName.Contains(tok, StringComparison.Ordinal)) {
                    tokenHits++;
                } else if (normRig.Contains(tok, StringComparison.Ordinal)) {
                    tokenHits++;
                } else {
                    allTokensFound = false;
                    break;
                }
            }
            if (!allTokensFound) {
                continue;
            }

            int score = entry.SourceRank;
            if (entry.IsBundledOffline) {
                score += 65;
            }
            if (normName.Equals(normalizedQuery, StringComparison.Ordinal)) {
                score += 500;
            } else if (normName.StartsWith(normalizedQuery, StringComparison.Ordinal)) {
                score += 240;
            } else if (normName.Contains(normalizedQuery, StringComparison.Ordinal)) {
                score += 140;
            }
            score += tokenHits * 25;
            score -= Math.Min(45, normName.Length / 2);

            scored.Add((entry, score));
        }

        scored.Sort(static (a, b) => {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase);
        });

        int take = Math.Min(maxResults, scored.Count);
        List<AutoEqCatalogEntry> results = new(take);
        for (int i = 0; i < take; i++) {
            results.Add(scored[i].Entry);
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Attempts high-confidence automatic matching of a Bluetooth/USB product name
    /// (e.g., <c>"Galaxy Buds2 Pro (A4B1)"</c>) to an AutoEq catalog entry, rejecting generic labels.
    /// </summary>
    public AutoEqCatalogEntry? MatchDeviceName(string? productName) {
        if (string.IsNullOrWhiteSpace(productName) || entries.Count == 0) {
            return null;
        }

        string cleaned = StripDeviceNoise(productName);
        string normDev = NormalizeSearchText(cleaned);
        if (normDev.Length < 3) {
            return null;
        }

        string[] devTokens = normDev
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !GenericDeviceStopWords.Contains(t))
            .ToArray();

        if (devTokens.Length == 0) {
            return null;
        }

        bool hasDistinctive = false;
        for (int i = 0; i < devTokens.Length; i++) {
            if (devTokens[i].Length >= 3 || devTokens[i].Any(char.IsDigit)) {
                hasDistinctive = true;
                break;
            }
        }
        if (!hasDistinctive) {
            return null;
        }

        AutoEqCatalogEntry? bestEntry = null;
        int bestScore = 0;

        for (int i = 0; i < entries.Count; i++) {
            AutoEqCatalogEntry entry = entries[i];
            string normModel = NormalizeSearchText(entry.Name);
            string[] modelTokens = normModel.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (modelTokens.Length == 0) {
                continue;
            }

            int score;
            if (normModel.Equals(normDev, StringComparison.Ordinal)) {
                score = 1000;
            } else if (normModel.EndsWith(" " + normDev, StringComparison.Ordinal)
                       || normDev.EndsWith(" " + normModel, StringComparison.Ordinal)) {
                score = 860;
            } else {
                int matchedDev = 0;
                for (int d = 0; d < devTokens.Length; d++) {
                    for (int m = 0; m < modelTokens.Length; m++) {
                        if (devTokens[d].Equals(modelTokens[m], StringComparison.Ordinal)) {
                            matchedDev++;
                            break;
                        }
                    }
                }
                if (matchedDev == 0) {
                    continue;
                }

                double devCoverage = matchedDev / (double)devTokens.Length;
                int nonBrandModelTokens = Math.Max(1, modelTokens.Length - 1);
                double modelCoverage = matchedDev / (double)nonBrandModelTokens;

                if (devCoverage >= 0.99 && modelCoverage >= 0.75) {
                    score = (int)(650 + modelCoverage * 150);
                    int extraTokens = Math.Abs(modelTokens.Length - devTokens.Length);
                    score -= extraTokens * 35;
                } else {
                    continue;
                }
            }

            score += entry.SourceRank;
            if (entry.IsBundledOffline) {
                score += 60;
            }

            if (score > bestScore) {
                bestScore = score;
                bestEntry = entry;
            }
        }

        return bestScore >= 720 ? bestEntry : null;
    }

    /// <summary>
    /// Parses catalog entries from an uncompressed TSV stream (<c>id\tname\trig\tff\trank\tbundled\tremotePath</c>).
    /// </summary>
    public static IReadOnlyList<AutoEqCatalogEntry> ParseCatalogTsv(Stream stream) {
        ArgumentNullException.ThrowIfNull(stream);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return ParseCatalogTsv(reader.ReadToEnd());
    }

    /// <summary>
    /// Parses catalog entries from TSV text (<c>id\tname\trig\tff\trank\tbundled\tremotePath</c>).
    /// </summary>
    public static IReadOnlyList<AutoEqCatalogEntry> ParseCatalogTsv(string tsvText) {
        if (string.IsNullOrWhiteSpace(tsvText)) {
            return Array.Empty<AutoEqCatalogEntry>();
        }

        List<AutoEqCatalogEntry> results = new();
        using StringReader sr = new(tsvText);
        string? line;
        while ((line = sr.ReadLine()) is not null) {
            if (line.Length == 0) {
                continue;
            }
            string[] cols = line.Split('\t');
            if (cols.Length < 7 || string.IsNullOrWhiteSpace(cols[0])) {
                continue;
            }
            results.Add(new AutoEqCatalogEntry {
                Id = cols[0],
                Name = cols[1],
                MeasurementRig = cols[2],
                FormFactor = ParseFormFactor(cols[3]),
                SourceRank = int.TryParse(cols[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : 50,
                IsBundledOffline = cols[5] == "1",
                RemoteRelativePath = cols[6]
            });
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Parses bundled offline profiles from a JSON stream.
    /// </summary>
    public static IReadOnlyList<AutoEqHeadphoneProfile> ParseBundledProfilesJson(Stream stream) {
        ArgumentNullException.ThrowIfNull(stream);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return ParseBundledProfilesJson(reader.ReadToEnd());
    }

    /// <summary>
    /// Parses bundled offline profiles from JSON text.
    /// </summary>
    public static IReadOnlyList<AutoEqHeadphoneProfile> ParseBundledProfilesJson(string jsonText) {
        if (string.IsNullOrWhiteSpace(jsonText)) {
            return Array.Empty<AutoEqHeadphoneProfile>();
        }

        using JsonDocument doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) {
            return Array.Empty<AutoEqHeadphoneProfile>();
        }

        List<AutoEqHeadphoneProfile> results = new();
        foreach (JsonElement item in doc.RootElement.EnumerateArray()) {
            string id = item.GetProperty("id").GetString() ?? string.Empty;
            string name = item.GetProperty("name").GetString() ?? string.Empty;
            string rig = item.GetProperty("rig").GetString() ?? string.Empty;
            string ffCode = item.GetProperty("ff").GetString() ?? "OE";
            double preamp = item.GetProperty("preamp").GetDouble();

            List<ParametricBand> bands = new();
            foreach (JsonElement b in item.GetProperty("bands").EnumerateArray()) {
                string ft = b[0].GetString() ?? "PK";
                double fc = b[1].GetDouble();
                double gn = b[2].GetDouble();
                double q = b[3].GetDouble();
                bands.Add(new ParametricBand(ParseFilterType(ft), fc, gn, q, true));
            }

            HeadphoneFormFactor ff = ParseFormFactor(ffCode);
            results.Add(new AutoEqHeadphoneProfile {
                Id = id,
                Name = name,
                MeasurementRig = rig,
                FormFactor = ff,
                SourceTarget = ff == HeadphoneFormFactor.InEar || ff == HeadphoneFormFactor.Earbud
                    ? AutoEqSourceTarget.AutoEqInEar
                    : AutoEqSourceTarget.HarmanOverEar2018,
                ExplicitPreampDb = preamp,
                HasExplicitPreamp = true,
                Bands = bands.ToArray(),
                IsBundledOffline = true
            });
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Parses an Equalizer APO / AutoEq parametric text payload into an <see cref="AutoEqHeadphoneProfile"/>.
    /// </summary>
    public static AutoEqHeadphoneProfile? ParseEqualizerApoProfile(
        string id,
        string name,
        string measurementRig,
        HeadphoneFormFactor formFactor,
        AutoEqSourceTarget sourceTarget,
        string apoText,
        bool isBundled = false) {
        if (string.IsNullOrWhiteSpace(apoText)) {
            return null;
        }
        ParsedParametricEq parsed = ParametricEqualizer.ParseEqualizerApo(apoText);
        if (parsed.Bands is null || parsed.Bands.Length == 0) {
            return null;
        }
        return new AutoEqHeadphoneProfile {
            Id = id,
            Name = name,
            MeasurementRig = measurementRig,
            FormFactor = formFactor,
            SourceTarget = sourceTarget,
            ExplicitPreampDb = parsed.PreampDb,
            HasExplicitPreamp = parsed.HasExplicitPreamp,
            Bands = parsed.Bands,
            IsBundledOffline = isBundled
        };
    }

    static ParametricFilterType ParseFilterType(string code) => code switch {
        "LS" or "LSC" => ParametricFilterType.LowShelf,
        "HS" or "HSC" => ParametricFilterType.HighShelf,
        "LP" or "LPQ" => ParametricFilterType.LowPass,
        "HP" or "HPQ" => ParametricFilterType.HighPass,
        "NO" => ParametricFilterType.Notch,
        "BP" => ParametricFilterType.BandPass,
        "AP" => ParametricFilterType.AllPass,
        _ => ParametricFilterType.Peaking
    };

    static HeadphoneFormFactor ParseFormFactor(string code) => code switch {
        "IE" => HeadphoneFormFactor.InEar,
        "ON" => HeadphoneFormFactor.OnEar,
        "EB" => HeadphoneFormFactor.Earbud,
        _ => HeadphoneFormFactor.OverEar
    };

    static string StripDeviceNoise(string raw) {
        string s = raw.Trim();
        int apos = s.IndexOf("'s ", StringComparison.OrdinalIgnoreCase);
        if (apos > 0 && apos < s.Length - 3) {
            s = s.Substring(apos + 3);
        }
        if (s.StartsWith("LE-", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("LE_", StringComparison.OrdinalIgnoreCase)) {
            s = s.Substring(3);
        }
        int paren = s.LastIndexOf('(');
        if (paren > 2 && s.EndsWith(')')) {
            string inside = s.Substring(paren + 1, s.Length - paren - 2).Trim();
            if (inside.Length >= 4 && inside.All(c => char.IsLetterOrDigit(c) || c == ':')) {
                s = s.Substring(0, paren).Trim();
            }
        }
        return s;
    }

    static string NormalizeSearchText(string input) {
        if (string.IsNullOrEmpty(input)) {
            return string.Empty;
        }
        StringBuilder sb = new(input.Length);
        bool prevSpace = true;
        for (int i = 0; i < input.Length; i++) {
            char c = char.ToLowerInvariant(input[i]);
            if (char.IsLetterOrDigit(c)) {
                sb.Append(c);
                prevSpace = false;
            } else if (!prevSpace) {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }
}
