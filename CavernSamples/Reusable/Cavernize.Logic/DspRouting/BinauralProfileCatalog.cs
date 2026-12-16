#nullable enable

using System.Text;
using System.Text.Json;

using Cavern.Filters;

namespace Cavernize.Logic.DspRouting;

/// <summary>
/// Categorization groups for laboratory-measured and standard binaural spatialization profiles.
/// </summary>
public enum BinauralProfileGroup {
    Standard = 0,
    SadieD1 = 1,
    ThKoln = 2,
    SadieD2 = 3,
    Custom = 4
}

/// <summary>
/// Pure platform-independent metadata descriptor for a binaural HRIR/BRIR profile.
/// </summary>
public sealed record BinauralProfileEntry(
    string Id,
    BinauralProfileGroup Group,
    string DisplayName,
    string ShortBadge,
    string? AssetFile = null,
    float ReferenceDistanceMeters = 1.20f,
    bool IsThKolnDistanceSeries = false,
    bool IsDirectStereo = false,
    bool IsClassic = false,
    bool IsCustom = false,
    bool IsBrir = false,
    bool IsRawUncompensated = false,
    string? TitleKey = null,
    string? SubtitleKey = null,
    string? License = null) {
    /// <summary>
    /// True when the backing asset is gzip-compressed (<c>.chrirz</c> or <c>.gz</c>).
    /// </summary>
    public bool IsGzipped => !string.IsNullOrEmpty(AssetFile)
        && (AssetFile.EndsWith(".chrirz", StringComparison.OrdinalIgnoreCase)
            || AssetFile.EndsWith(".gz", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Pure catalog, lookup, search, and acoustic mode resolution service for binaural HRIR/BRIR profiles.
/// </summary>
public sealed class BinauralProfileCatalog {
    public const string DefaultProfileId = "sadie_d1_dfc";
    public const string Direct20Id = "direct_20";
    public const string ClassicId = "cavern_classic";
    public const string CustomId = "custom";

    /// <summary>
    /// Official laboratory distance progression measured on the TH Köln Neumann KU100 DFC setup.
    /// </summary>
    public static readonly IReadOnlyList<(string ProfileId, float Meters, string ShortLabel)> ThKolnDistanceSeries = new (string, float, string)[] {
        ("thk_ku100_nf050", 0.50f, "0.50 m"),
        ("thk_ku100_nf075", 0.75f, "0.75 m"),
        ("thk_ku100_nf100", 1.00f, "1.00 m"),
        ("thk_ku100_nf150", 1.50f, "1.50 m"),
        ("thk_ku100_ff_dfc", 3.25f, "3.25 m")
    };

    /// <summary>
    /// Built-in official laboratory and standard binaural profile catalog.
    /// </summary>
    public static BinauralProfileCatalog BuiltIn { get; } = new(CreateBuiltInEntries());

    readonly List<BinauralProfileEntry> entries;
    readonly Dictionary<string, BinauralProfileEntry> byId;

    /// <summary>
    /// Creates a <see cref="BinauralProfileCatalog"/> initialized with <paramref name="entries"/>.
    /// </summary>
    public BinauralProfileCatalog(IEnumerable<BinauralProfileEntry> entries) {
        ArgumentNullException.ThrowIfNull(entries);
        this.entries = new List<BinauralProfileEntry>();
        byId = new Dictionary<string, BinauralProfileEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (BinauralProfileEntry? entry in entries) {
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
    /// All registered binaural profile entries.
    /// </summary>
    public IReadOnlyList<BinauralProfileEntry> Profiles => entries;

    /// <summary>
    /// Looks up a profile by <paramref name="id"/> (case-insensitive), returning <c>null</c> if absent.
    /// </summary>
    public BinauralProfileEntry? FindById(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return null;
        }
        return byId.TryGetValue(id.Trim(), out BinauralProfileEntry? found) ? found : null;
    }

    /// <summary>
    /// Returns all profiles belonging to <paramref name="group"/>.
    /// </summary>
    public IReadOnlyList<BinauralProfileEntry> FilterByGroup(BinauralProfileGroup group) {
        List<BinauralProfileEntry> results = new();
        for (int i = 0; i < entries.Count; i++) {
            if (entries[i].Group == group) {
                results.Add(entries[i]);
            }
        }
        return results.AsReadOnly();
    }

    /// <summary>
    /// Searches profiles by query string and optional acoustic characteristics.
    /// </summary>
    public IReadOnlyList<BinauralProfileEntry> Search(
        string? query = null,
        bool? isBrir = null,
        bool? isRawUncompensated = null,
        bool? isDirectStereo = null) {
        string[] tokens = string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        List<BinauralProfileEntry> matches = new();
        for (int i = 0; i < entries.Count; i++) {
            BinauralProfileEntry entry = entries[i];
            if (isBrir.HasValue && entry.IsBrir != isBrir.Value) {
                continue;
            }
            if (isRawUncompensated.HasValue && entry.IsRawUncompensated != isRawUncompensated.Value) {
                continue;
            }
            if (isDirectStereo.HasValue && entry.IsDirectStereo != isDirectStereo.Value) {
                continue;
            }

            if (tokens.Length > 0) {
                string haystack = $"{entry.Id} {entry.DisplayName} {entry.ShortBadge} {entry.Group}";
                bool matched = true;
                for (int t = 0; t < tokens.Length; t++) {
                    if (!haystack.Contains(tokens[t], StringComparison.OrdinalIgnoreCase)) {
                        matched = false;
                        break;
                    }
                }
                if (!matched) {
                    continue;
                }
            }

            matches.Add(entry);
        }

        return matches.AsReadOnly();
    }

    /// <summary>
    /// Resolves a stored profile ID, migrating legacy minimum-phase profile IDs cleanly.
    /// </summary>
    public (string ResolvedId, bool MigratedMinPhase) ResolveStoredProfileId(
        string? storedId,
        bool hasValidCustomFile = false) {
        if (!string.IsNullOrWhiteSpace(storedId)) {
            string trimmed = storedId.Trim();
            if (string.Equals(trimmed, "sadie_d1_minphase", StringComparison.OrdinalIgnoreCase)) {
                return ("sadie_d1_dfc", true);
            }
            if (string.Equals(trimmed, "sadie_d2_minphase", StringComparison.OrdinalIgnoreCase)) {
                return ("sadie_d2_dfc", true);
            }

            BinauralProfileEntry? found = FindById(trimmed);
            if (found is not null && !found.IsDirectStereo) {
                if (found.IsCustom && !hasValidCustomFile) {
                    return (DefaultProfileId, false);
                }
                return (found.Id, false);
            }
        }

        return hasValidCustomFile ? (CustomId, false) : (DefaultProfileId, false);
    }

    /// <summary>
    /// Computes the acoustic compensation mode for <paramref name="profileId"/> so AutoEq can engage Double-EQ protection when needed.
    /// </summary>
    public BinauralCompensationMode GetCompensationMode(string? profileId, bool headphoneVirtualizerEnabled) {
        if (!headphoneVirtualizerEnabled) {
            return BinauralCompensationMode.DirectStereo;
        }
        BinauralProfileEntry? info = FindById(profileId);
        if (info is null || info.IsDirectStereo) {
            return BinauralCompensationMode.DirectStereo;
        }
        return info.IsRawUncompensated
            ? BinauralCompensationMode.RawUncompensatedHrir
            : BinauralCompensationMode.DiffuseFieldCompensatedHrir;
    }

    /// <summary>
    /// Advances to the next TH Köln KU100 laboratory distance profile ID (wrapping around).
    /// </summary>
    public static string GetNextDistanceProfileId(string? currentId) {
        if (ThKolnDistanceSeries.Count == 0) {
            return DefaultProfileId;
        }
        if (!string.IsNullOrWhiteSpace(currentId)) {
            for (int i = 0; i < ThKolnDistanceSeries.Count; i++) {
                if (string.Equals(ThKolnDistanceSeries[i].ProfileId, currentId.Trim(), StringComparison.OrdinalIgnoreCase)) {
                    return ThKolnDistanceSeries[(i + 1) % ThKolnDistanceSeries.Count].ProfileId;
                }
            }
        }
        return ThKolnDistanceSeries[0].ProfileId;
    }

    /// <summary>
    /// Loads a <see cref="BinauralProfileCatalog"/> from a JSON stream.
    /// </summary>
    public static BinauralProfileCatalog FromStream(Stream stream) {
        ArgumentNullException.ThrowIfNull(stream);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return FromJson(reader.ReadToEnd());
    }

    /// <summary>
    /// Loads a <see cref="BinauralProfileCatalog"/> from a JSON array string.
    /// </summary>
    public static BinauralProfileCatalog FromJson(string json) {
        if (string.IsNullOrWhiteSpace(json)) {
            return new BinauralProfileCatalog(Array.Empty<BinauralProfileEntry>());
        }
        List<BinauralProfileEntry>? entries = JsonSerializer.Deserialize<List<BinauralProfileEntry>>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return entries is null
            ? new BinauralProfileCatalog(Array.Empty<BinauralProfileEntry>())
            : new BinauralProfileCatalog(entries);
    }

    static IReadOnlyList<BinauralProfileEntry> CreateBuiltInEntries() => new BinauralProfileEntry[] {
        new("sadie_d1_dfc", BinauralProfileGroup.SadieD1, "SADIE II D1 (KU100 DFC)", "KU100 DFC",
            AssetFile: "sadie_d1_dfc.chrir", ReferenceDistanceMeters: 1.20f,
            TitleKey: "ProfSadieD1Dfc", SubtitleKey: "ProfSadieD1DfcSub", License: "Apache-2.0"),
        new("sadie_d1_brir", BinauralProfileGroup.SadieD1, "SADIE II D1 (KU100 BRIR)", "KU100 BRIR",
            AssetFile: "sadie_d1_brir.chrirz", ReferenceDistanceMeters: 1.50f, IsBrir: true,
            TitleKey: "ProfSadieD1Brir", SubtitleKey: "ProfSadieD1BrirSub", License: "Apache-2.0"),
        new("thk_ku100_ff_dfc", BinauralProfileGroup.ThKoln, "TH Köln KU100 Far-Field DFC (3.25 m)", "THK 3.25m",
            AssetFile: "thk_ku100_ff_dfc.chrir", ReferenceDistanceMeters: 3.25f, IsThKolnDistanceSeries: true,
            TitleKey: "ProfThkFfDfc", SubtitleKey: "ProfThkFfDfcSub", License: "CC BY"),
        new("thk_ku100_nf150", BinauralProfileGroup.ThKoln, "TH Köln KU100 Near-Field (1.50 m)", "THK 1.50m",
            AssetFile: "thk_ku100_nf150.chrir", ReferenceDistanceMeters: 1.50f, IsThKolnDistanceSeries: true,
            TitleKey: "ProfThkNf150", SubtitleKey: "ProfThkNf150Sub", License: "CC BY"),
        new("thk_ku100_nf100", BinauralProfileGroup.ThKoln, "TH Köln KU100 Near-Field (1.00 m)", "THK 1.00m",
            AssetFile: "thk_ku100_nf100.chrir", ReferenceDistanceMeters: 1.00f, IsThKolnDistanceSeries: true,
            TitleKey: "ProfThkNf100", SubtitleKey: "ProfThkNf100Sub", License: "CC BY"),
        new("thk_ku100_nf075", BinauralProfileGroup.ThKoln, "TH Köln KU100 Near-Field (0.75 m)", "THK 0.75m",
            AssetFile: "thk_ku100_nf075.chrir", ReferenceDistanceMeters: 0.75f, IsThKolnDistanceSeries: true,
            TitleKey: "ProfThkNf075", SubtitleKey: "ProfThkNf075Sub", License: "CC BY"),
        new("thk_ku100_nf050", BinauralProfileGroup.ThKoln, "TH Köln KU100 Near-Field (0.50 m)", "THK 0.50m",
            AssetFile: "thk_ku100_nf050.chrir", ReferenceDistanceMeters: 0.50f, IsThKolnDistanceSeries: true,
            TitleKey: "ProfThkNf050", SubtitleKey: "ProfThkNf050Sub", License: "CC BY"),
        new("thk_ku100_ff_raw", BinauralProfileGroup.ThKoln, "TH Köln KU100 Far-Field Raw", "THK Raw",
            AssetFile: "thk_ku100_ff_raw.chrir", ReferenceDistanceMeters: 3.25f, IsRawUncompensated: true,
            TitleKey: "ProfThkFfRaw", SubtitleKey: "ProfThkFfRawSub", License: "CC BY"),
        new("sadie_d2_dfc", BinauralProfileGroup.SadieD2, "SADIE II D2 (KEMAR DFC)", "KEMAR DFC",
            AssetFile: "sadie_d2_dfc.chrir", ReferenceDistanceMeters: 1.20f,
            TitleKey: "ProfSadieD2Dfc", SubtitleKey: "ProfSadieD2DfcSub", License: "Apache-2.0"),
        new("sadie_d2_brir", BinauralProfileGroup.SadieD2, "SADIE II D2 (KEMAR BRIR)", "KEMAR BRIR",
            AssetFile: "sadie_d2_brir.chrirz", ReferenceDistanceMeters: 1.50f, IsBrir: true,
            TitleKey: "ProfSadieD2Brir", SubtitleKey: "ProfSadieD2BrirSub", License: "Apache-2.0"),
        new(ClassicId, BinauralProfileGroup.Standard, "Cavern Classic", "Classic",
            ReferenceDistanceMeters: 1.00f, IsClassic: true,
            TitleKey: "ProfCavernClassic", SubtitleKey: "ProfCavernClassicSub"),
        new(Direct20Id, BinauralProfileGroup.Standard, "Direct 2.0", "Direct 2.0",
            ReferenceDistanceMeters: 0f, IsDirectStereo: true,
            TitleKey: "ProfDirect20", SubtitleKey: "ProfDirect20Sub"),
        new(CustomId, BinauralProfileGroup.Custom, "Custom (.sofa / .wav)", "Custom",
            ReferenceDistanceMeters: 0f, IsCustom: true,
            TitleKey: "ProfCustom", SubtitleKey: "ProfCustomSub")
    };
}
