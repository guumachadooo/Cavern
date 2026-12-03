using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Cavern.Neural;
using Cavern.Restoration;

namespace Cavernize.Logic.Spatial;

/// <summary>
/// Output container format requested from the official MVSEP REST API (<c>output_format</c> field).
/// </summary>
public enum MvsepOutputFormat {
    /// <summary>MP3 320 kbps (<c>output_format=0</c>).</summary>
    Mp3_320 = 0,

    /// <summary>Lossless 16-bit PCM WAV (<c>output_format=1</c> — zero external decoder dependency).</summary>
    Wav16Bit = 1,

    /// <summary>Lossless 16-bit FLAC (<c>output_format=2</c> — smaller download; decoded via FFmpeg delegate or WAV fallback).</summary>
    Flac16Bit = 2
}

/// <summary>
/// Curated official MVSEP REST API algorithm preset verified against <c>GET https://mvsep.com/api/app/algorithms</c>.
/// </summary>
public sealed class MvsepAlgorithmPreset {
    /// <summary>Stable preset identifier stored in settings.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Human-readable label for UI selectors.</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Official MVSEP <c>sep_type</c> (<c>render_id</c>) value.</summary>
    public int SeparationType { get; init; }

    /// <summary>Optional MVSEP <c>add_opt1</c> sub-model selector (empty when unused).</summary>
    public string Opt1 { get; init; } = string.Empty;

    /// <summary>Optional MVSEP <c>add_opt2</c> overlap/mode selector (empty when unused).</summary>
    public string Opt2 { get; init; } = string.Empty;

    /// <summary>Optional MVSEP <c>add_opt3</c> selector (empty when unused).</summary>
    public string Opt3 { get; init; } = string.Empty;

    /// <summary>True when this preset returns multi-stem accompaniment (4/5/6+ stems) suitable for AI Spatial Upmix.</summary>
    public bool IsMultiStem { get; init; }

    /// <summary>True when this preset is an MVSEP Premium multi-model ensemble.</summary>
    public bool IsPremiumEnsemble { get; init; }

    /// <summary>
    /// True when this preset executes a custom 2-stage MVSEP API cascade:
    /// Stage 1 separates the full mix into high-SDR single stems, then Stage 2 runs Lead/Backing karaoke
    /// strictly on Stage 1's isolated <c>vocals</c> stem (<c>sep_type=49, add_opt2=0 "Use as is"</c>).
    /// </summary>
    public bool IsTwoStageCascade { get; init; }

    /// <summary>Stage 2 preset ID invoked when <see cref="IsTwoStageCascade"/> is true.</summary>
    public string Stage2PresetId { get; init; } = string.Empty;

    /// <summary>
    /// Dedicated Stage-2 vocals-only Lead/Backing Karaoke preset (<c>sep_type=49, add_opt1=8 [BS-RoFormer 124b SDR 10.77], add_opt2=0 ["Use as is"]</c>).
    /// Never re-extracts vocals from a full mix — operates exclusively on Stage 1's isolated <c>vocals</c> stem.
    /// </summary>
    public static MvsepAlgorithmPreset KaraokeVocalsOnlyStage2 { get; } = new() {
        Id = "mvsep_karaoke_vocals_only_stage2",
        DisplayName = "MVSEP Karaoke Lead/Back (Vocals-Only BS-RoFormer 124b)",
        SeparationType = 49,
        Opt1 = "8",
        Opt2 = "0",
        IsMultiStem = false
    };

    /// <summary>Curated verified MVSEP REST presets (probed live against <c>https://mvsep.com/api/app/algorithms</c>).</summary>
    public static IReadOnlyList<MvsepAlgorithmPreset> Presets { get; } = [
        new MvsepAlgorithmPreset {
            Id = "mvsep_bs_roformer_vocals",
            DisplayName = "BS-RoFormer 124b Vocals / Pure Instrumental (SDR 12.3)",
            SeparationType = 40,
            Opt1 = "171",
            Opt2 = "2",
            Opt3 = "0",
            IsMultiStem = false
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_cascade_roformer124_karaoke",
            DisplayName = "2-Stage Cascade: BS-RoFormer 124b → Lead/Back Karaoke (SOTA)",
            SeparationType = 40,
            Opt1 = "171",
            Opt2 = "2",
            Opt3 = "0",
            IsMultiStem = false,
            IsTwoStageCascade = true,
            Stage2PresetId = "mvsep_karaoke_vocals_only_stage2"
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_cascade_6stem_karaoke",
            DisplayName = "2-Stage Cascade: 6-Stem RoFormer → Lead/Back Karaoke (3D+Sing)",
            SeparationType = 63,
            Opt1 = "",
            Opt2 = "",
            IsMultiStem = true,
            IsTwoStageCascade = true,
            Stage2PresetId = "mvsep_karaoke_vocals_only_stage2"
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_melband_roformer_vocals",
            DisplayName = "Mel-Band RoFormer Deux Vocals / Instrumental (SDR 11.4)",
            SeparationType = 48,
            Opt1 = "11",
            Opt2 = "2",
            IsMultiStem = false
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_karaoke_lead_back",
            DisplayName = "MVSEP Karaoke Single-Call (BS-RoFormer 124b Lead + Backing)",
            SeparationType = 49,
            Opt1 = "8",
            Opt2 = "1",
            IsMultiStem = false
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_bs_roformer_6stem",
            DisplayName = "BS-RoFormer Multi 6-Stem (Vocals/Drums/Bass/Guitar/Piano/Other)",
            SeparationType = 63,
            Opt1 = "",
            Opt2 = "",
            IsMultiStem = true
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_scnet_xl_vocals",
            DisplayName = "SCNet XL IHF Vocals / Instrumental (SDR 11.1)",
            SeparationType = 46,
            Opt1 = "5",
            Opt2 = "",
            IsMultiStem = false
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_demucs4_6stem",
            DisplayName = "Demucs4 HT 6-Stem (Full Band)",
            SeparationType = 20,
            Opt1 = "2",
            Opt2 = "",
            IsMultiStem = true
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_ensemble_vocals",
            DisplayName = "MVSEP Ensemble Vocals (BS+Mel RoFormer, Premium)",
            SeparationType = 26,
            Opt1 = "0",
            Opt2 = "10",
            IsMultiStem = false,
            IsPremiumEnsemble = true
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_ensemble_5stem",
            DisplayName = "MVSEP Ensemble 5-Stem (Premium)",
            SeparationType = 28,
            Opt1 = "",
            Opt2 = "",
            IsMultiStem = true,
            IsPremiumEnsemble = true
        },
        new MvsepAlgorithmPreset {
            Id = "mvsep_ensemble_all_in",
            DisplayName = "MVSEP Ensemble All-In (Lead+Back+6-Stem, Premium)",
            SeparationType = 30,
            Opt1 = "",
            Opt2 = "12",
            IsMultiStem = true,
            IsPremiumEnsemble = true
        }
    ];

    /// <summary>Finds a curated preset by its stable <see cref="Id"/>, defaulting to BS-RoFormer Vocals.</summary>
    public static MvsepAlgorithmPreset FindOrDefault(string id) {
        if (!string.IsNullOrWhiteSpace(id)) {
            string trimmed = id.Trim();
            if (string.Equals(trimmed, KaraokeVocalsOnlyStage2.Id, StringComparison.OrdinalIgnoreCase)) {
                return KaraokeVocalsOnlyStage2;
            }
            for (int i = 0; i < Presets.Count; i++) {
                if (string.Equals(Presets[i].Id, trimmed, StringComparison.OrdinalIgnoreCase)) {
                    return Presets[i];
                }
            }
        }
        return Presets[0];
    }

    /// <summary>Resolves the Stage-2 vocals-only preset for a 2-stage cascade.</summary>
    public static MvsepAlgorithmPreset FindStage2OrDefault(string stage2PresetId) {
        if (!string.IsNullOrWhiteSpace(stage2PresetId) &&
            !string.Equals(stage2PresetId.Trim(), KaraokeVocalsOnlyStage2.Id, StringComparison.OrdinalIgnoreCase)) {
            MvsepAlgorithmPreset found = FindOrDefault(stage2PresetId);
            if (found != null && found.SeparationType == 49 && string.Equals(found.Opt2, "0", StringComparison.Ordinal)) {
                return found;
            }
        }
        return KaraokeVocalsOnlyStage2;
    }

    /// <summary>Selects the best MVSEP preset for a pipeline goal while strictly honoring explicit user preset choices.</summary>
    public static MvsepAlgorithmPreset ResolveForGoal(NeuralPipelineGoal goal, bool preserveBackingVocals, string preferredPresetId) {
        if (goal == NeuralPipelineGoal.SpatialKaraoke && preserveBackingVocals) {
            if (!string.IsNullOrWhiteSpace(preferredPresetId)) {
                MvsepAlgorithmPreset pref = FindOrDefault(preferredPresetId);
                if (pref.IsTwoStageCascade || pref.SeparationType == 49 || pref.SeparationType == 30) {
                    return pref;
                }
                return pref.IsMultiStem
                    ? FindOrDefault("mvsep_cascade_6stem_karaoke")
                    : FindOrDefault("mvsep_cascade_roformer124_karaoke");
            }
            return FindOrDefault("mvsep_cascade_6stem_karaoke");
        }
        if (!string.IsNullOrWhiteSpace(preferredPresetId)) {
            return FindOrDefault(preferredPresetId);
        }
        if (goal == NeuralPipelineGoal.StemSeparation) {
            return FindOrDefault("mvsep_bs_roformer_6stem");
        }
        if (goal == NeuralPipelineGoal.SpatialKaraoke) {
            return FindOrDefault("mvsep_bs_roformer_vocals");
        }
        return FindOrDefault(preferredPresetId);
    }

    /// <summary>Audits all curated MVSEP REST presets and 2-stage karaoke cascades for invariant compliance.</summary>
    public static MvsepRecipeAuditReport AuditCuratedRecipes() {
        List<string> issues = [];
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);
        int validCount = 0;

        if (KaraokeVocalsOnlyStage2 == null || string.IsNullOrWhiteSpace(KaraokeVocalsOnlyStage2.Id) ||
            KaraokeVocalsOnlyStage2.SeparationType != 49 || !string.Equals(KaraokeVocalsOnlyStage2.Opt2, "0", StringComparison.Ordinal)) {
            issues.Add("KaraokeVocalsOnlyStage2 must use sep_type=49 and add_opt2='0' ('Use as is').");
        }

        for (int i = 0; i < Presets.Count; i++) {
            MvsepAlgorithmPreset p = Presets[i];
            if (p == null) { issues.Add($"Preset index {i} is null."); continue; }
            bool ok = true;
            if (string.IsNullOrWhiteSpace(p.Id)) { issues.Add($"Preset index {i} has empty Id."); ok = false; }
            else if (!seenIds.Add(p.Id.Trim())) { issues.Add($"Duplicate preset Id '{p.Id}'."); ok = false; }
            else if (KaraokeVocalsOnlyStage2 != null && string.Equals(p.Id.Trim(), KaraokeVocalsOnlyStage2.Id, StringComparison.OrdinalIgnoreCase)) {
                issues.Add($"Preset Id '{p.Id}' collides with Stage-2 preset."); ok = false;
            }
            if (string.IsNullOrWhiteSpace(p.DisplayName)) { issues.Add($"Preset '{p.Id}' has empty DisplayName."); ok = false; }
            if (p.SeparationType <= 0) { issues.Add($"Preset '{p.Id}' has invalid SeparationType={p.SeparationType}."); ok = false; }
            if (p.IsTwoStageCascade) {
                MvsepAlgorithmPreset s2 = ResolveExactStage2(p.Stage2PresetId);
                if (s2 == null) { issues.Add($"2-stage preset '{p.Id}' references missing Stage2PresetId '{p.Stage2PresetId}'."); ok = false; }
                else if (s2.SeparationType != 49 || !string.Equals(s2.Opt2, "0", StringComparison.Ordinal)) {
                    issues.Add($"2-stage preset '{p.Id}' Stage2 '{s2.Id}' must use sep_type=49 & Opt2='0'."); ok = false;
                }
            }
            if (ok) validCount++;
        }

        return new MvsepRecipeAuditReport { TotalPresets = Presets.Count, ValidCount = validCount, Issues = issues };
    }

    static MvsepAlgorithmPreset ResolveExactStage2(string stage2Id) {
        if (string.IsNullOrWhiteSpace(stage2Id)) return null;
        string needle = stage2Id.Trim();
        if (KaraokeVocalsOnlyStage2 != null && string.Equals(KaraokeVocalsOnlyStage2.Id, needle, StringComparison.OrdinalIgnoreCase))
            return KaraokeVocalsOnlyStage2;
        for (int i = 0; i < Presets.Count; i++) {
            if (string.Equals(Presets[i]?.Id, needle, StringComparison.OrdinalIgnoreCase)) return Presets[i];
        }
        return null;
    }
}

/// <summary>Integrity report returned by <see cref="MvsepAlgorithmPreset.AuditCuratedRecipes"/>.</summary>
public sealed class MvsepRecipeAuditReport {
    /// <summary>Total number of curated presets inspected.</summary>
    public int TotalPresets { get; init; }
    /// <summary>Number of presets passing all structural and 2-stage cascade checks.</summary>
    public int ValidCount { get; init; }
    /// <summary>Human-readable audit failures (empty when all curated recipes are valid).</summary>
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
    /// <summary>True when zero issues were detected across all curated presets.</summary>
    public bool IsValid => Issues.Count == 0 && ValidCount == TotalPresets;
}

/// <summary>
/// Summary of a single algorithm returned by <c>GET /api/app/algorithms</c>.
/// </summary>
public sealed class MvsepRemoteAlgorithmInfo {
    /// <summary>MVSEP <c>render_id</c>.</summary>
    public int RenderId { get; init; }

    /// <summary>Algorithm display name.</summary>
    public string Name { get; init; } = string.Empty;
}

/// <summary>
/// Stem artifact link returned inside <c>GET /api/separation/get?hash=...</c>.
/// </summary>
public sealed class MvsepStemDownloadLink {
    /// <summary>Stem role/type string reported by MVSEP (e.g., <c>vocals-lead</c>, <c>instrum-only</c>, <c>drums</c>).</summary>
    public string StemType { get; init; } = string.Empty;

    /// <summary>HTTPS download URL for the separated stem file.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Optional download filename.</summary>
    public string FileName { get; init; } = string.Empty;
}

/// <summary>
/// Status snapshot returned by <c>GET /api/separation/get?hash=...</c>.
/// </summary>
public sealed class MvsepJobStatus {
    static readonly HashSet<string> FailedStatusSet = new(StringComparer.OrdinalIgnoreCase) {
        "failed", "error", "cancelled", "canceled", "aborted", "expired",
        "not_found", "deleted", "rejected", "invalid"
    };

    static readonly HashSet<string> ActiveStatusSet = new(StringComparer.OrdinalIgnoreCase) {
        "waiting", "queued", "processing", "in_queue", "running", "pending",
        "starting", "downloading", "encoding", "working", "distributing", "initializing"
    };

    /// <summary>Job hash.</summary>
    public string Hash { get; init; } = string.Empty;

    /// <summary>Optional root JSON <c>success</c> flag returned by MVSEP status queries.</summary>
    public bool? Success { get; init; }

    /// <summary>Raw status string (<c>waiting</c>, <c>queued</c>, <c>processing</c>, <c>done</c>, <c>failed</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Optional message or error string.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Optional server queue order (0 when active/done).</summary>
    public int QueueOrder { get; init; }

    /// <summary>Stem download links populated when <see cref="Status"/> is <c>done</c>.</summary>
    public IReadOnlyList<MvsepStemDownloadLink> Files { get; init; } = Array.Empty<MvsepStemDownloadLink>();

    /// <summary>True when the remote job completed successfully.</summary>
    public bool IsDone => string.Equals(Status?.Trim(), "done", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the remote job failed or returned an unrecoverable error.</summary>
    public bool IsFailed =>
        (!IsDone && Success == false) ||
        (!string.IsNullOrWhiteSpace(Status) && FailedStatusSet.Contains(Status.Trim()));

    /// <summary>True when the remote status is a recognized active/in-progress state.</summary>
    internal bool IsKnownActive =>
        !string.IsNullOrWhiteSpace(Status) && ActiveStatusSet.Contains(Status.Trim());
}

/// <summary>
/// Configuration for <see cref="MvsepCloudClient"/>. Never logs or exposes <see cref="ApiToken"/>.
/// </summary>
public sealed class MvsepCloudOptions {
    /// <summary>Official primary MVSEP API endpoint.</summary>
    public const string DefaultBaseUrl = "https://mvsep.com/api";

    /// <summary>Official European MVSEP API mirror endpoint.</summary>
    public const string MirrorBaseUrl = "https://de.mvsep.com/api";

    /// <summary>Selected MVSEP regional API mirror (validated against official HTTPS host allowlist).</summary>
    public string BaseUrl { get; init; } = DefaultBaseUrl;

    /// <summary>User-supplied MVSEP personal API token (stored locally in settings, never hardcoded or logged).</summary>
    public string ApiToken { get; init; } = string.Empty;

    /// <summary>Requested stem download format (default lossless 16-bit WAV for zero external decoder dependencies).</summary>
    public MvsepOutputFormat OutputFormat { get; init; } = MvsepOutputFormat.Wav16Bit;

    /// <summary>Initial polling interval in milliseconds (clamped to [50..10000] ms).</summary>
    public int PollIntervalMs { get; init; } = 2500;

    /// <summary>Maximum total wait duration for a remote job in seconds (default 900s = 15 min).</summary>
    public int MaxPollSeconds { get; init; } = 900;
}

/// <summary>
/// Exception thrown by <see cref="QaFailClosedHttpHandler"/> and <see cref="MvsepCloudClient"/>
/// whenever the QA/Chaos 0-credit fail-closed MVSEP block is armed.
/// </summary>
public sealed class MvsepQaCloudBlockedException : InvalidOperationException {
    /// <summary>Creates a new fail-closed QA MVSEP block exception.</summary>
    public MvsepQaCloudBlockedException(string message) : base(message) { }
}

/// <summary>
/// Exception thrown when an MVSEP HTTP endpoint returns a non-success status code,
/// distinguishing terminal 4xx client errors from transient server or rate-limit errors.
/// </summary>
public sealed class MvsepHttpStatusException : InvalidOperationException {
    /// <summary>HTTP status code returned by MVSEP.</summary>
    public int StatusCode { get; }

    /// <summary>True for terminal client errors (<c>400, 401, 403, 404, 410, 422</c>); false for transient errors (<c>408, 429, &gt;=500</c>).</summary>
    public bool IsTerminalClientError { get; }

    /// <summary>Creates a new <see cref="MvsepHttpStatusException"/>.</summary>
    public MvsepHttpStatusException(int statusCode, string message, Exception innerException = null)
        : base(message, innerException) {
        StatusCode = statusCode;
        IsTerminalClientError = statusCode == 400 || statusCode == 401 || statusCode == 403 ||
            statusCode == 404 || statusCode == 410 || statusCode == 422;
    }
}

/// <summary>
/// Pure deterministic evaluation result for crash-safe MVSEP QA boot-lease enforcement.
/// </summary>
public readonly struct MvsepQaBootGuardResult {
    /// <summary>True when the QA block must remain armed during this boot.</summary>
    public bool ShouldBlockCloud { get; init; }

    /// <summary>Safe <see cref="NeuralExecutionBackend"/> index to persist before network init.</summary>
    public int SafeBackendIndex { get; init; }

    /// <summary>True when backend index was reverted from MvsepCloud (1) to OnDevice (0).</summary>
    public bool BackendRevertedToOffline { get; init; }

    /// <summary>True when dirty-crash guard should be cleared (lease expired and backend is safe offline).</summary>
    public bool ShouldClearDirtyGuard { get; init; }
}

/// <summary>
/// Fail-closed <see cref="DelegatingHandler"/> that guarantees 0 HTTP requests ever leave the process
/// to MVSEP endpoints while <see cref="MvsepCloudClient.IsQaCloudBlockActive"/> is armed.
/// </summary>
public sealed class QaFailClosedHttpHandler : DelegatingHandler {
    readonly bool disposeInner;

    /// <summary>Creates a fail-closed QA handler wrapping <paramref name="innerHandler"/> (or a default <see cref="HttpClientHandler"/>).</summary>
    public QaFailClosedHttpHandler(HttpMessageHandler innerHandler = null, bool disposeInner = true)
        : base(innerHandler ?? new HttpClientHandler()) {
        this.disposeInner = innerHandler == null || disposeInner;
    }

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        if (MvsepCloudClient.IsQaCloudBlockActive) {
            MvsepCloudClient.RecordQaBlockedAttempt();
            string method = request?.Method?.Method ?? "HTTP";
            string host = request?.RequestUri?.Host ?? "mvsep.com";
            throw new MvsepQaCloudBlockedException(
                $"QA fail-closed MVSEP block active ({method} {host} blocked; 0 credits spent).");
        }
        return base.SendAsync(request, cancellationToken);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing) {
        if (disposing && !disposeInner) {
            // Avoid disposing caller-owned HttpMessageHandler used in unit tests
            return;
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Official MVSEP REST API v1 client (<c>https://mvsep.com/api</c>) with strict HTTPS host allowlisting,
/// token redaction, lossless WAV upload/download, optional external codec decoder hook, and canonical
/// <see cref="NeuralSeparatedTrack"/> mapping for seamless integration into Cavern Spatial Karaoke, 3D Upmix, and CNTC v3 cache.
/// </summary>
public sealed class MvsepCloudClient : IDisposable {
    static long qaBlockUntilUtcMs;
    static long qaBlockedRequestCount;

    /// <summary>UTC epoch milliseconds until which all MVSEP HTTP egress is fail-closed blocked (0 = disarmed).</summary>
    public static long QaBlockUntilUtcMs => Volatile.Read(ref qaBlockUntilUtcMs);

    /// <summary>True whenever the fail-closed QA MVSEP 0-credit block lease is currently active.</summary>
    public static bool IsQaCloudBlockActive =>
        Volatile.Read(ref qaBlockUntilUtcMs) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Total number of MVSEP cloud calls intercepted and blocked by the QA kill-switch in this process.</summary>
    public static long QaBlockedRequestCount => Volatile.Read(ref qaBlockedRequestCount);

    /// <summary>Arms (when <paramref name="utcMs"/> &gt; now) or disarms (when &lt;= 0) the process-wide QA MVSEP block.</summary>
    public static void ArmQaCloudBlockUntil(long utcMs) =>
        Volatile.Write(ref qaBlockUntilUtcMs, utcMs > 0 ? utcMs : 0L);

    /// <summary>Arms the process-wide QA MVSEP block for <paramref name="seconds"/> seconds from now.</summary>
    public static long ArmQaCloudBlockForSeconds(int seconds) {
        int clamped = Math.Clamp(seconds, 1, 86_400);
        long until = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (clamped * 1000L);
        ArmQaCloudBlockUntil(until);
        return until;
    }

    /// <summary>
    /// Refuses disarm while <paramref name="currentBackendIndex"/> is still <see cref="NeuralExecutionBackend.MvsepCloud"/> (1),
    /// returning <c>false</c> and recommending <see cref="NeuralExecutionBackend.OnDevice"/> (0).
    /// </summary>
    public static bool TryDisarmQaCloudBlock(int currentBackendIndex, out int safeBackendIndex) {
        if (currentBackendIndex == (int)NeuralExecutionBackend.MvsepCloud) {
            safeBackendIndex = (int)NeuralExecutionBackend.OnDevice;
            return false;
        }
        safeBackendIndex = currentBackendIndex;
        ArmQaCloudBlockUntil(0L);
        return true;
    }

    /// <summary>
    /// Pure boot-time crash-lease evaluator: prevents LMKD/crash relaunch from ever leaving
    /// <c>NeuralExecutionBackendIndex == 1</c> active without the QA block armed.
    /// </summary>
    public static MvsepQaBootGuardResult EvaluateBootLeaseGuard(
        long leaseUntilUtcMs,
        long nowUtcMs,
        int currentBackendIndex,
        bool dirtyCrashGuard) {
        bool leaseActive = leaseUntilUtcMs > nowUtcMs;
        bool isCloud = currentBackendIndex == (int)NeuralExecutionBackend.MvsepCloud;
        if (leaseActive) {
            return new MvsepQaBootGuardResult {
                ShouldBlockCloud = true,
                SafeBackendIndex = isCloud ? (int)NeuralExecutionBackend.OnDevice : currentBackendIndex,
                BackendRevertedToOffline = isCloud,
                ShouldClearDirtyGuard = false
            };
        }
        if (dirtyCrashGuard) {
            return new MvsepQaBootGuardResult {
                ShouldBlockCloud = false,
                SafeBackendIndex = isCloud ? (int)NeuralExecutionBackend.OnDevice : currentBackendIndex,
                BackendRevertedToOffline = isCloud,
                ShouldClearDirtyGuard = true
            };
        }
        return new MvsepQaBootGuardResult {
            ShouldBlockCloud = false,
            SafeBackendIndex = currentBackendIndex,
            BackendRevertedToOffline = false,
            ShouldClearDirtyGuard = false
        };
    }

    /// <summary>Resets the QA blocked-attempt counter (for deterministic unit/chaos runs).</summary>
    public static void ResetQaBlockedRequestCount() =>
        Volatile.Write(ref qaBlockedRequestCount, 0L);

    internal static void RecordQaBlockedAttempt() =>
        Interlocked.Increment(ref qaBlockedRequestCount);

    static void ThrowIfQaBlocked(string operation) {
        if (IsQaCloudBlockActive) {
            RecordQaBlockedAttempt();
            throw new MvsepQaCloudBlockedException(
                $"QA fail-closed MVSEP block active ({operation} blocked; 0 credits spent).");
        }
    }

    static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase) {
        "mvsep.com",
        "www.mvsep.com",
        "de.mvsep.com",
        "de2.mvsep.com",
        "sg.mvsep.com",
        "us.mvsep.com",
        "cdn.mvsep.com",
        "files.mvsep.com"
    };

    readonly HttpClient http;
    readonly bool ownsHttpClient;

    /// <summary>Creates a new MVSEP REST client wrapped in <see cref="QaFailClosedHttpHandler"/> with an optional injectable inner <see cref="HttpMessageHandler"/> for unit testing.</summary>
    public MvsepCloudClient(HttpMessageHandler handler = null) {
        ownsHttpClient = true;
        QaFailClosedHttpHandler guardHandler = handler == null
            ? new(new SocketsHttpHandler {
                MaxConnectionsPerServer = 8,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(20),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            }, disposeInner: true)
            : new(handler, disposeInner: false);
        http = new HttpClient(guardHandler, disposeHandler: true);
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CavernizeAndroid/3.0 (MVSEP-REST)");
    }

    /// <summary>
    /// Validates and normalizes an MVSEP API base URL against the official HTTPS host allowlist (SSRF protection).
    /// </summary>
    public static Uri ValidateOfficialBaseUri(string baseUrl) {
        string raw = string.IsNullOrWhiteSpace(baseUrl) ? MvsepCloudOptions.DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri uri)) {
            throw new ArgumentException("Invalid MVSEP API base URL.", nameof(baseUrl));
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException("MVSEP API requires HTTPS.", nameof(baseUrl));
        }
        if (!IsAllowedMvsepHost(uri.Host)) {
            throw new ArgumentException($"Host '{uri.Host}' is not an official allowlisted MVSEP endpoint.", nameof(baseUrl));
        }
        return uri;
    }

    /// <summary>Returns true when <paramref name="host"/> is an official MVSEP domain or subdomain.</summary>
    public static bool IsAllowedMvsepHost(string host) {
        if (string.IsNullOrWhiteSpace(host)) {
            return false;
        }
        string h = host.Trim().TrimEnd('.');
        return AllowedHosts.Contains(h) || h.EndsWith(".mvsep.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Masks an API token for safe display/logging (never reveals full credential).</summary>
    public static string MaskToken(string token) {
        if (string.IsNullOrWhiteSpace(token)) {
            return "(empty)";
        }
        string t = token.Trim();
        if (t.Length <= 6) {
            return "••••••";
        }
        return $"{t.Substring(0, 3)}••••{t.Substring(t.Length - 3)}";
    }

    /// <summary>Redacts any occurrence of <paramref name="token"/> from diagnostic text.</summary>
    public static string RedactSecrets(string message, string token) {
        if (string.IsNullOrEmpty(message) || string.IsNullOrWhiteSpace(token)) {
            return message ?? string.Empty;
        }
        return message.Replace(token.Trim(), "[REDACTED]", StringComparison.Ordinal);
    }

    /// <summary>
    /// Queries <c>GET /api/app/algorithms</c> to verify live MVSEP API reachability and return available separation algorithms.
    /// </summary>
    public async Task<IReadOnlyList<MvsepRemoteAlgorithmInfo>> FetchAlgorithmsAsync(
        string baseUrl = MvsepCloudOptions.DefaultBaseUrl,
        CancellationToken token = default) {
        ThrowIfQaBlocked("GET /app/algorithms");
        Uri root = ValidateOfficialBaseUri(baseUrl);
        string url = $"{root}/app/algorithms";
        using HttpResponseMessage resp = await http.GetAsync(url, token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        List<MvsepRemoteAlgorithmInfo> list = [];
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement rootEl = doc.RootElement;
        if (rootEl.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement item in rootEl.EnumerateArray()) {
                int id = item.TryGetProperty("render_id", out JsonElement idEl) && idEl.TryGetInt32(out int parsedId) ? parsedId : -1;
                string name = item.TryGetProperty("name", out JsonElement nameEl) ? (nameEl.GetString() ?? string.Empty) : string.Empty;
                if (id >= 0) {
                    list.Add(new MvsepRemoteAlgorithmInfo { RenderId = id, Name = name });
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Submits a separation job to <c>POST /api/separation/create</c> and returns the remote job hash.
    /// </summary>
    public async Task<string> CreateSeparationAsync(
        byte[] audioBytes,
        string fileName,
        MvsepAlgorithmPreset preset,
        MvsepCloudOptions options,
        CancellationToken token = default) {
        ThrowIfQaBlocked("POST /separation/create");
        ArgumentNullException.ThrowIfNull(audioBytes);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(options);

        string apiToken = (options.ApiToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(apiToken)) {
            throw new InvalidOperationException("MVSEP API token is required for Cloud Offload.");
        }
        Uri root = ValidateOfficialBaseUri(options.BaseUrl);
        string endpoint = $"{root}/separation/create";
        string safeFileName = string.IsNullOrWhiteSpace(fileName) ? "track.wav" : Path.GetFileName(fileName);

        try {
            using MultipartFormDataContent form = new();
            ByteArrayContent fileContent = new(audioBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(
                safeFileName.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ? "audio/flac" : "audio/wav");
            form.Add(fileContent, "audiofile", safeFileName);
            form.Add(new StringContent(apiToken), "api_token");
            form.Add(new StringContent(preset.SeparationType.ToString(CultureInfo.InvariantCulture)), "sep_type");
            form.Add(new StringContent(((int)options.OutputFormat).ToString(CultureInfo.InvariantCulture)), "output_format");
            if (!string.IsNullOrWhiteSpace(preset.Opt1)) {
                form.Add(new StringContent(preset.Opt1), "add_opt1");
            }
            if (!string.IsNullOrWhiteSpace(preset.Opt2)) {
                form.Add(new StringContent(preset.Opt2), "add_opt2");
            }
            if (!string.IsNullOrWhiteSpace(preset.Opt3)) {
                form.Add(new StringContent(preset.Opt3), "add_opt3");
            }

            using HttpResponseMessage resp = await http.PostAsync(endpoint, form, token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) {
                throw new InvalidOperationException(
                    $"MVSEP create failed (HTTP {(int)resp.StatusCode}): {RedactSecrets(Truncate(body, 220), apiToken)}");
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement rootEl = doc.RootElement;
            bool ok = !rootEl.TryGetProperty("success", out JsonElement okEl) || okEl.ValueKind != JsonValueKind.False;
            string hash = string.Empty;
            if (rootEl.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object) {
                if (dataEl.TryGetProperty("hash", out JsonElement hashEl)) {
                    hash = hashEl.GetString() ?? string.Empty;
                }
                if (!ok && dataEl.TryGetProperty("message", out JsonElement msgEl)) {
                    throw new InvalidOperationException($"MVSEP rejected request: {RedactSecrets(msgEl.GetString(), apiToken)}");
                }
            }
            if (string.IsNullOrWhiteSpace(hash)) {
                string errMsg = rootEl.TryGetProperty("message", out JsonElement topMsg) ? topMsg.GetString() : "Missing job hash";
                throw new InvalidOperationException($"MVSEP create failed: {RedactSecrets(errMsg, apiToken)}");
            }
            return hash;
        } catch (Exception ex) when (ex is not OperationCanceledException && ex is not MvsepQaCloudBlockedException) {
            throw new InvalidOperationException(RedactSecrets(ex.Message, apiToken), ex);
        }
    }

    /// <summary>
    /// Queries <c>GET /api/separation/get?hash=...</c> once and parses job status and stem download links.
    /// </summary>
    public async Task<MvsepJobStatus> GetSeparationStatusAsync(
        string hash,
        MvsepCloudOptions options,
        CancellationToken token = default) {
        ThrowIfQaBlocked("GET /separation/get");
        if (string.IsNullOrWhiteSpace(hash)) {
            throw new ArgumentException("Job hash is required.", nameof(hash));
        }
        ArgumentNullException.ThrowIfNull(options);

        Uri root = ValidateOfficialBaseUri(options.BaseUrl);
        string apiToken = (options.ApiToken ?? string.Empty).Trim();
        string url = $"{root}/separation/get?hash={Uri.EscapeDataString(hash.Trim())}";

        try {
            token.ThrowIfCancellationRequested();
            using CancellationTokenSource pollCts = CreateLinkedTokenSafe(token, TimeSpan.FromSeconds(20));
            CancellationToken pollToken = pollCts.Token;

            using HttpRequestMessage req = new(HttpMethod.Get, url);
            using HttpResponseMessage resp = await http.SendAsync(req, pollToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(pollToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) {
                int statusCode = (int)resp.StatusCode;
                throw new MvsepHttpStatusException(
                    statusCode,
                    $"MVSEP status query failed (HTTP {statusCode}): {RedactSecrets(Truncate(body, 200), apiToken)}");
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement rootEl = doc.RootElement;
            bool? success = null;
            if (rootEl.TryGetProperty("success", out JsonElement okEl)) {
                if (okEl.ValueKind == JsonValueKind.True) {
                    success = true;
                } else if (okEl.ValueKind == JsonValueKind.False) {
                    success = false;
                }
            }
            string status = rootEl.TryGetProperty("status", out JsonElement stEl) ? (stEl.GetString() ?? string.Empty) : string.Empty;
            string message = string.Empty;
            int queueOrder = 0;
            List<MvsepStemDownloadLink> files = [];

            if (rootEl.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object) {
                if (string.IsNullOrEmpty(status) && dataEl.TryGetProperty("status", out JsonElement dSt)) {
                    status = dSt.GetString() ?? string.Empty;
                }
                if (dataEl.TryGetProperty("message", out JsonElement dMsg)) {
                    message = dMsg.GetString() ?? string.Empty;
                }
                if (dataEl.TryGetProperty("current_order", out JsonElement ordEl) && ordEl.TryGetInt32(out int parsedOrd)) {
                    queueOrder = parsedOrd;
                }
                if (dataEl.TryGetProperty("files", out JsonElement filesEl) && filesEl.ValueKind == JsonValueKind.Array) {
                    foreach (JsonElement f in filesEl.EnumerateArray()) {
                        string fUrl = f.TryGetProperty("url", out JsonElement uEl) ? (uEl.GetString() ?? string.Empty) : string.Empty;
                        string fType = f.TryGetProperty("type", out JsonElement tEl) ? (tEl.GetString() ?? string.Empty) : string.Empty;
                        string fName = f.TryGetProperty("download", out JsonElement nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                        if (string.IsNullOrEmpty(fName) && !string.IsNullOrEmpty(fUrl) && Uri.TryCreate(fUrl, UriKind.Absolute, out Uri parsedUrl)) {
                            fName = Path.GetFileName(parsedUrl.AbsolutePath);
                        }
                        if (!string.IsNullOrWhiteSpace(fUrl)) {
                            files.Add(new MvsepStemDownloadLink {
                                StemType = fType,
                                Url = fUrl,
                                FileName = fName
                            });
                        }
                    }
                }
            }
            if (string.IsNullOrEmpty(message) && rootEl.TryGetProperty("message", out JsonElement rootMsgEl)) {
                message = rootMsgEl.GetString() ?? string.Empty;
            }

            return new MvsepJobStatus {
                Hash = hash.Trim(),
                Success = success,
                Status = status,
                Message = RedactSecrets(message, apiToken),
                QueueOrder = queueOrder,
                Files = files
            };
        } catch (Exception ex) when (
            ex is not OperationCanceledException &&
            ex is not MvsepQaCloudBlockedException &&
            ex is not MvsepHttpStatusException &&
            ex is not JsonException &&
            ex is not HttpRequestException) {
            throw new InvalidOperationException(RedactSecrets(ex.Message, apiToken), ex);
        }
    }

    /// <summary>
    /// Downloads a separated stem file from an allowlisted HTTPS MVSEP URL.
    /// </summary>
    public Task<byte[]> DownloadStemBytesAsync(string downloadUrl, CancellationToken token = default) =>
        DownloadStemBytesAsync(downloadUrl, null, token);

    /// <summary>
    /// Streams a separated stem file from an allowlisted HTTPS MVSEP URL with per-read idle stall detection
    /// and throttled byte progress callbacks.
    /// </summary>
    public async Task<byte[]> DownloadStemBytesAsync(
        string downloadUrl,
        Action<long, long> onBytesProgress,
        CancellationToken token = default,
        int idleReadTimeoutMs = 30000) {
        ThrowIfQaBlocked("GET stem download");
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !IsAllowedMvsepHost(uri.Host)) {
            throw new InvalidOperationException("Refused stem download from non-allowlisted or non-HTTPS host.");
        }

        int clampedIdleMs = Math.Clamp(idleReadTimeoutMs, 20, 300000);
        using CancellationTokenSource headerCts = CreateLinkedTokenSafe(token, TimeSpan.FromMilliseconds(clampedIdleMs));

        HttpResponseMessage resp;
        try {
            resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            throw new TimeoutException("MVSEP stem download headers stalled.");
        }

        using (resp) {
            if (!resp.IsSuccessStatusCode) {
                int statusCode = (int)resp.StatusCode;
                string body = string.Empty;
                try {
                    body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    throw;
                } catch {
                    // Best-effort error snippet read
                }
                throw new MvsepHttpStatusException(
                    statusCode,
                    $"MVSEP stem download failed (HTTP {statusCode}): {Truncate(body, 200)}");
            }

            long contentLength = resp.Content.Headers.ContentLength ?? -1L;
            using Stream stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using MemoryStream ms = contentLength is > 0 and <= 256L * 1024L * 1024L
                ? new MemoryStream((int)contentLength)
                : new MemoryStream();
            byte[] buffer = new byte[65536];
            long totalRead = 0;
            long lastReportedBytes = 0;
            System.Diagnostics.Stopwatch progressSw = System.Diagnostics.Stopwatch.StartNew();
            long lastReportedMs = 0;

            while (true) {
                token.ThrowIfCancellationRequested();
                using CancellationTokenSource readCts = CreateLinkedTokenSafe(token, TimeSpan.FromMilliseconds(clampedIdleMs));
                int bytesRead;
                try {
                    bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                    throw new TimeoutException("MVSEP stem download stalled (no bytes received).");
                }
                if (bytesRead <= 0) {
                    break;
                }
                ms.Write(buffer, 0, bytesRead);
                totalRead += bytesRead;
                if (onBytesProgress != null) {
                    long elapsedMs = progressSw.ElapsedMilliseconds;
                    if (totalRead - lastReportedBytes >= 131072 || elapsedMs - lastReportedMs >= 150) {
                        lastReportedBytes = totalRead;
                        lastReportedMs = elapsedMs;
                        onBytesProgress(totalRead, contentLength);
                    }
                }
            }

            if (onBytesProgress != null && totalRead > 0 && totalRead != lastReportedBytes) {
                onBytesProgress(totalRead, contentLength);
            }
            return ms.ToArray();
        }
    }

    /// <summary>
    /// Executes the full MVSEP Cloud Offload pipeline: encodes stereo PCM to lossless WAV, uploads to MVSEP,
    /// polls until completion with cancellation support, downloads all returned stems, decodes them into
    /// planar stereo buffers, and returns a canonical <see cref="NeuralSeparatedTrack"/> ready for playback &amp; CNTC v3 cache.
    /// </summary>
    public async Task<NeuralSeparatedTrack> SeparateTrackAsync(
        string sourceTrackKey,
        float[] mixLeft,
        float[] mixRight,
        int sampleRate,
        MvsepAlgorithmPreset preset,
        MvsepCloudOptions options,
        string displayTitle = "",
        string artistName = "",
        Func<byte[], string, (float[] Left, float[] Right, int SampleRate)> externalDecoder = null,
        Action<double, string> onProgress = null,
        CancellationToken token = default,
        string existingJobHash = null,
        Action<string> onJobCreated = null,
        Action<string> onJobTerminal = null) {
        ThrowIfQaBlocked("SeparateTrackAsync");
        ArgumentNullException.ThrowIfNull(mixLeft);
        ArgumentNullException.ThrowIfNull(mixRight);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(options);

        int sr = sampleRate >= 8000 ? sampleRate : 44100;
        string hash = string.Empty;
        MvsepJobStatus status = null;

        if (!string.IsNullOrWhiteSpace(existingJobHash)) {
            string candidateHash = existingJobHash.Trim();
            onProgress?.Invoke(0.18, $"MVSEP Cloud: Resuming active job ({preset.DisplayName})...");
            const int maxProbeTransientRetries = 2;
            for (int attempt = 0; ; attempt++) {
                token.ThrowIfCancellationRequested();
                try {
                    MvsepJobStatus probe = await GetSeparationStatusAsync(candidateHash, options, token).ConfigureAwait(false);
                    if (probe != null && !probe.IsFailed) {
                        hash = candidateHash;
                        status = probe;
                    } else {
                        onJobTerminal?.Invoke(candidateHash);
                    }
                    break;
                } catch (MvsepQaCloudBlockedException) {
                    throw;
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    throw;
                } catch (MvsepHttpStatusException httpEx) when (httpEx.IsTerminalClientError) {
                    onJobTerminal?.Invoke(candidateHash);
                    break;
                } catch (JsonException) {
                    onJobTerminal?.Invoke(candidateHash);
                    break;
                } catch (Exception ex) when (
                    (ex is MvsepHttpStatusException httpEx && !httpEx.IsTerminalClientError) ||
                    ex is HttpRequestException ||
                    (ex is OperationCanceledException && !token.IsCancellationRequested)) {
                    if (attempt >= maxProbeTransientRetries) {
                        throw new InvalidOperationException(
                            $"MVSEP Cloud resume probe failed after transient errors (pending job preserved): {RedactSecrets(ex.Message, options.ApiToken)}",
                            ex);
                    }
                    await Task.Delay(500 * (1 << attempt), token).ConfigureAwait(false);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(hash)) {
            onProgress?.Invoke(0.05, $"MVSEP Cloud: Encoding upload ({preset.DisplayName})...");
            byte[] wavPayload = EncodeStereoWav16(mixLeft, mixRight, sr);

            onProgress?.Invoke(0.15, $"MVSEP Cloud: Uploading ({wavPayload.Length / (1024.0 * 1024.0):0.0} MB)...");
            hash = await CreateSeparationAsync(wavPayload, "cavernize_input.wav", preset, options, token).ConfigureAwait(false);
            onJobCreated?.Invoke(hash);
        }

        int basePollMs = Math.Clamp(options.PollIntervalMs, 20, 10000);
        TimeSpan maxPollDuration = TimeSpan.FromSeconds(Math.Clamp(options.MaxPollSeconds, 5, 3600));
        System.Diagnostics.Stopwatch pollStopwatch = System.Diagnostics.Stopwatch.StartNew();
        int pollStep = 0;
        int consecutiveTransient = 0;
        int consecutiveUnknownPolls = 0;
        const int maxConsecutiveTransient = 5;
        const int maxConsecutiveUnknownPolls = 3;

        while (true) {
            token.ThrowIfCancellationRequested();
            if (status == null) {
                try {
                    status = await GetSeparationStatusAsync(hash, options, token).ConfigureAwait(false);
                    consecutiveTransient = 0;
                } catch (MvsepQaCloudBlockedException) {
                    throw;
                } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    throw;
                } catch (MvsepHttpStatusException httpEx) when (httpEx.IsTerminalClientError) {
                    onJobTerminal?.Invoke(hash);
                    throw;
                } catch (JsonException) {
                    onJobTerminal?.Invoke(hash);
                    throw;
                } catch (Exception ex) when (
                    (ex is MvsepHttpStatusException httpEx && !httpEx.IsTerminalClientError) ||
                    ex is HttpRequestException ||
                    (ex is OperationCanceledException && !token.IsCancellationRequested)) {
                    consecutiveTransient++;
                    if (consecutiveTransient > maxConsecutiveTransient) {
                        throw new InvalidOperationException(
                            $"MVSEP Cloud status polling failed after {maxConsecutiveTransient} consecutive transient errors: {RedactSecrets(ex.Message, options.ApiToken)}",
                            ex);
                    }
                    if (pollStopwatch.Elapsed >= maxPollDuration) {
                        onJobTerminal?.Invoke(hash);
                        throw new TimeoutException($"MVSEP Cloud job timed out after {options.MaxPollSeconds}s.");
                    }
                    int backoffMs = Math.Min(15000, basePollMs * (1 << Math.Min(consecutiveTransient - 1, 4)));
                    onProgress?.Invoke(
                        Math.Min(0.72, 0.22 + pollStep * 0.04),
                        $"MVSEP Cloud: Transient connection issue, retrying ({consecutiveTransient}/{maxConsecutiveTransient})...");
                    await Task.Delay(backoffMs, token).ConfigureAwait(false);
                    continue;
                }
            }
            if (status.IsDone) {
                break;
            }
            if (status.IsFailed) {
                onJobTerminal?.Invoke(hash);
                string err = string.IsNullOrWhiteSpace(status.Message) ? "Remote separation failed." : status.Message;
                throw new InvalidOperationException($"MVSEP Cloud failed: {err}");
            }
            if (status.IsKnownActive) {
                consecutiveUnknownPolls = 0;
            } else {
                consecutiveUnknownPolls++;
                if (consecutiveUnknownPolls >= maxConsecutiveUnknownPolls) {
                    onJobTerminal?.Invoke(hash);
                    throw new InvalidOperationException(
                        $"MVSEP Cloud returned unknown job status '{status.Status}' {consecutiveUnknownPolls} consecutive times.");
                }
            }
            if (pollStopwatch.Elapsed >= maxPollDuration) {
                onJobTerminal?.Invoke(hash);
                throw new TimeoutException($"MVSEP Cloud job timed out after {options.MaxPollSeconds}s.");
            }
            pollStep++;
            double pollProg = Math.Min(0.72, 0.22 + pollStep * 0.04);
            string qText = status.QueueOrder > 0 ? $" (queue #{status.QueueOrder})" : string.Empty;
            onProgress?.Invoke(pollProg, $"MVSEP Cloud: {status.Status}{qText}...");
            status = null;
            int delayMs = Math.Min(6000, basePollMs + Math.Min(pollStep, 6) * (basePollMs / 4));
            await Task.Delay(delayMs, token).ConfigureAwait(false);
        }

        if (status.Files == null || status.Files.Count == 0) {
            onJobTerminal?.Invoke(hash);
            throw new InvalidOperationException("MVSEP Cloud completed but returned zero stem files.");
        }

        List<(MvsepStemDownloadLink Link, string CanonicalName)> downloadItems = new(status.Files.Count);
        for (int i = 0; i < status.Files.Count; i++) {
            MvsepStemDownloadLink link = status.Files[i];
            string canonicalName = NormalizeMvsepStemName(link.StemType, link.FileName, i);
            // Skip redundant combined back+instrum stem when we already have vocals-lead, vocals-back, and instrum-only
            if (string.Equals(canonicalName, "back_instrumental", StringComparison.OrdinalIgnoreCase) &&
                status.Files.Count >= 4) {
                continue;
            }
            downloadItems.Add((link, canonicalName));
        }
        if (downloadItems.Count == 0) {
            onJobTerminal?.Invoke(hash);
            throw new InvalidOperationException("MVSEP Cloud completed but returned zero downloadable stem files.");
        }

        int terminalNotified = 0;
        void NotifyTerminalOnce() {
            if (onJobTerminal != null && Interlocked.CompareExchange(ref terminalNotified, 1, 0) == 0) {
                onJobTerminal(hash);
            }
        }

        onProgress?.Invoke(0.74, $"MVSEP Cloud: Downloading 0/{downloadItems.Count} stems...");

        byte[][] downloadedPayloads = new byte[downloadItems.Count][];
        long[] stemBytesRead = new long[downloadItems.Count];
        long[] stemContentLengths = new long[downloadItems.Count];
        bool[] stemCompleted = new bool[downloadItems.Count];
        int completedCount = 0;
        object progressLock = new();
        System.Diagnostics.Stopwatch dlSw = System.Diagnostics.Stopwatch.StartNew();
        long lastUiReportMs = -1000;

        void ReportDownloadProgress(int stemIdx, long bytesRead, long contentLength, bool markCompleted, bool forceEmit) {
            if (onProgress == null) {
                return;
            }
            double mappedProg;
            string msg;
            lock (progressLock) {
                stemBytesRead[stemIdx] = bytesRead;
                if (contentLength > 0) {
                    stemContentLengths[stemIdx] = contentLength;
                }
                if (markCompleted && !stemCompleted[stemIdx]) {
                    stemCompleted[stemIdx] = true;
                    completedCount++;
                }
                long elapsedMs = dlSw.ElapsedMilliseconds;
                if (!forceEmit && !markCompleted && elapsedMs - lastUiReportMs < 180) {
                    return;
                }
                lastUiReportMs = elapsedMs;

                long totalReadAll = 0, knownBytesRead = 0, knownBytesTotal = 0;
                int knownStemCount = 0, unknownStemCount = 0;
                double unknownFracSum = 0.0;
                for (int k = 0; k < downloadItems.Count; k++) {
                    totalReadAll += stemBytesRead[k];
                    long len = stemContentLengths[k];
                    if (len > 0) {
                        knownStemCount++;
                        knownBytesTotal += len;
                        knownBytesRead += stemCompleted[k] ? len : Math.Min(stemBytesRead[k], len);
                    } else {
                        unknownStemCount++;
                        unknownFracSum += stemCompleted[k] ? 1.0 : (stemBytesRead[k] > 0 ? 0.25 : 0.0);
                    }
                }
                double knownFrac = knownBytesTotal > 0 ? Math.Clamp(knownBytesRead / (double)knownBytesTotal, 0.0, 1.0) : 0.0;
                double unknownFrac = unknownStemCount > 0 ? Math.Clamp(unknownFracSum / unknownStemCount, 0.0, 1.0) : 0.0;
                double aggFrac = (knownStemCount * knownFrac + unknownStemCount * unknownFrac) / downloadItems.Count;
                double mb = totalReadAll / (1024.0 * 1024.0);
                double speed = mb / Math.Max(0.05, dlSw.Elapsed.TotalSeconds);
                mappedProg = Math.Clamp(0.74 + 0.22 * aggFrac, 0.74, 0.96);
                msg = $"MVSEP Cloud: Downloading {completedCount}/{downloadItems.Count} stems ({mb:0.0} MB, {speed:0.0} MB/s)...";
            }
            onProgress(mappedProg, msg);
        }

        using SemaphoreSlim dlGate = new(Math.Min(4, Math.Max(1, downloadItems.Count)));
        Task[] downloadTasks = new Task[downloadItems.Count];
        for (int idx = 0; idx < downloadItems.Count; idx++) {
            int stemIdx = idx;
            (MvsepStemDownloadLink link, string canonicalName) = downloadItems[stemIdx];
            downloadTasks[stemIdx] = Task.Run(async () => {
                await dlGate.WaitAsync(token).ConfigureAwait(false);
                try {
                    const int maxDownloadRetries = 2;
                    byte[] stemBytes;
                    for (int dlAttempt = 0; ; dlAttempt++) {
                        token.ThrowIfCancellationRequested();
                        try {
                            stemBytes = await DownloadStemBytesAsync(
                                link.Url,
                                (read, total) => ReportDownloadProgress(stemIdx, read, total, markCompleted: false, forceEmit: false),
                                token).ConfigureAwait(false);
                            break;
                        } catch (MvsepQaCloudBlockedException) {
                            throw;
                        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                            throw;
                        } catch (MvsepHttpStatusException httpEx) when (httpEx.IsTerminalClientError) {
                            NotifyTerminalOnce();
                            throw;
                        } catch (Exception ex) when (
                            (ex is MvsepHttpStatusException httpEx && !httpEx.IsTerminalClientError) ||
                            ex is HttpRequestException ||
                            ex is TimeoutException ||
                            (ex is OperationCanceledException && !token.IsCancellationRequested)) {
                            ReportDownloadProgress(stemIdx, 0, -1, markCompleted: false, forceEmit: false);
                            if (dlAttempt >= maxDownloadRetries) {
                                throw;
                            }
                            await Task.Delay(500 * (1 << dlAttempt), token).ConfigureAwait(false);
                        }
                    }
                    if (stemBytes == null || stemBytes.Length == 0) {
                        NotifyTerminalOnce();
                        throw new InvalidOperationException($"MVSEP Cloud returned empty stem payload for '{canonicalName}'.");
                    }
                    downloadedPayloads[stemIdx] = stemBytes;
                    ReportDownloadProgress(stemIdx, stemBytes.Length, stemBytes.Length, markCompleted: true, forceEmit: true);
                } finally {
                    dlGate.Release();
                }
            }, token);
        }
        await Task.WhenAll(downloadTasks).ConfigureAwait(false);

        List<StereoStemBuffer> stems = new(downloadItems.Count);
        int targetLen = Math.Min(mixLeft.Length, mixRight.Length);
        int outSr = sr;

        for (int k = 0; k < downloadItems.Count; k++) {
            token.ThrowIfCancellationRequested();
            (MvsepStemDownloadLink link, string canonicalName) = downloadItems[k];
            byte[] stemBytes = downloadedPayloads[k];
            onProgress?.Invoke(0.96 + 0.03 * (k / (double)downloadItems.Count), $"MVSEP Cloud: Decoding {canonicalName} ({k + 1}/{downloadItems.Count})...");
            float[] sL, sR;
            int decodedSr;
            try {
                if (TryDecodePcmWavStereo(stemBytes, out sL, out sR, out decodedSr)) {
                    outSr = decodedSr;
                } else if (externalDecoder != null) {
                    (sL, sR, decodedSr) = externalDecoder(stemBytes, link.FileName);
                    if (decodedSr >= 8000) {
                        outSr = decodedSr;
                    }
                } else {
                    throw new NotSupportedException($"MVSEP returned non-WAV stem '{link.FileName}' without an external audio decoder.");
                }
            } catch (NotSupportedException) {
                NotifyTerminalOnce();
                throw;
            }
            // Align length cleanly to mix length when same sample rate
            if (outSr == sr && sL.Length != targetLen) {
                float[] alignedL = new float[targetLen];
                float[] alignedR = new float[targetLen];
                int copy = Math.Min(targetLen, Math.Min(sL.Length, sR.Length));
                Array.Copy(sL, alignedL, copy);
                Array.Copy(sR, alignedR, copy);
                sL = alignedL;
                sR = alignedR;
            }
            stems.Add(new StereoStemBuffer(canonicalName, sL, sR));
        }

        // B2: Compensate any MP3 priming / server resampler padding delay on downloaded stems via GCC-PHAT
        if (outSr == sr && stems.Count > 0 && targetLen >= 8192) {
            AlignDownloadedStemsToReference(mixLeft, mixRight, stems, outSr);
        }

        // B2: Strip sub-50 Hz kick/sub-bass bleed from isolated vocal stems via zero-phase Butterworth high-pass
        // so SpatialKaraokeEngine never attempts low-sub subtraction on vocal references while preserving >=75 Hz vocal chest.
        for (int i = 0; i < stems.Count; i++) {
            StereoStemBuffer st = stems[i];
            if (string.Equals(st.Name, "vocals", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(st.Name, "lead_vocal", StringComparison.OrdinalIgnoreCase)) {
                ApplyZeroPhaseSubVocalHighPass(st.Left, outSr);
                ApplyZeroPhaseSubVocalHighPass(st.Right, outSr);
            }
        }

        // Do NOT append a synthetic combined "vocals" stem when lead_vocal + backing_vocals already exist:
        // NeuralStemStageProcessor.FindVocalTargetStemsZeroAlloc combines lead + backing zero-alloc on the fly for Pure Instrumental,
        // while keeping discrete lead_vocal + backing_vocals prevents +6 dB duplicate vocal objects in 3D rendering!
        bool hasSplitLead = stems.Any(s => string.Equals(s.Name, "lead_vocal", StringComparison.OrdinalIgnoreCase));
        if (hasSplitLead) {
            stems.RemoveAll(s => string.Equals(s.Name, "vocals", StringComparison.OrdinalIgnoreCase));
        }

        // Prune completely silent extra stems (e.g., empty piano/guitar stems from 6-stem models) so UI/3D room stays clean
        if (stems.Count > 2) {
            List<StereoStemBuffer> audibleStems = new(stems.Count);
            for (int i = 0; i < stems.Count; i++) {
                StereoStemBuffer st = stems[i];
                if (string.Equals(st.Name, "instrumental", StringComparison.OrdinalIgnoreCase) ||
                    IsStemAudible(st.Left, st.Right)) {
                    audibleStems.Add(st);
                }
            }
            if (audibleStems.Count > 0) {
                stems = audibleStems;
            }
        }

        string planSig = $"mvsep_s{preset.SeparationType}_o1{preset.Opt1}_o2{preset.Opt2}";
        NeuralSeparatedTrack separated = NeuralAudioOfflinePipeline.BuildSeparatedTrack(
            sourceTrackKey,
            outSr,
            stems.ToArray(),
            dereverb: null,
            derivedFromLosslessTwin: false,
            planSignature: planSig);
        separated.DisplayTitle = displayTitle ?? string.Empty;
        separated.ArtistName = artistName ?? string.Empty;
        separated.OriginTag = "MVSEP Cloud";
        separated.ModelSummary = preset.DisplayName;

        NotifyTerminalOnce();
        onProgress?.Invoke(1.0, $"MVSEP Cloud Ready ({preset.DisplayName})");
        return separated;
    }

    /// <summary>
    /// Executes the B4 2-Stage Custom MVSEP Cascade:
    /// <list type="number">
    ///   <item><b>Stage 1 (Full Mix → Single Stems):</b> Runs <paramref name="stage1Preset"/> (e.g., BS-RoFormer 124b or 6-Stem RoFormer), or reuses <paramref name="preExtractedStage1Track"/> at zero credit cost.</item>
    ///   <item><b>Stage 2 (Isolated Vocals ONLY → Lead + Backing):</b> Uploads strictly Stage 1's isolated <c>vocals</c> stem to <paramref name="stage2Preset"/> (<c>sep_type=49, add_opt1=8, add_opt2=0 "Use as is"</c>), never re-uploading the full mix.</item>
    ///   <item><b>Exact Vocal Energy Conservation:</b> Reconstructs <c>backing_vocals = stage1.vocals - stage2.lead_vocal</c> so <c>lead_vocal + backing_vocals == vocals</c> bit-accurately while keeping Stage 1's instrumental/multi-stems intact.</item>
    /// </list>
    /// Both stages maintain independent cancel-safe job hashes so cancelling mid-cascade never wastes paid MVSEP credits.
    /// </summary>
    public async Task<NeuralSeparatedTrack> SeparateTwoStageCascadeAsync(
        string sourceTrackKey,
        float[] mixLeft,
        float[] mixRight,
        int sampleRate,
        MvsepAlgorithmPreset stage1Preset,
        MvsepCloudOptions options,
        MvsepAlgorithmPreset stage2Preset = null,
        NeuralSeparatedTrack preExtractedStage1Track = null,
        string displayTitle = "",
        string artistName = "",
        Func<byte[], string, (float[] Left, float[] Right, int SampleRate)> externalDecoder = null,
        Action<double, string> onProgress = null,
        CancellationToken token = default,
        string existingStage1JobHash = null,
        Action<string> onStage1JobCreated = null,
        Action<string> onStage1JobTerminal = null,
        string existingStage2JobHash = null,
        Action<string> onStage2JobCreated = null,
        Action<string> onStage2JobTerminal = null) {
        ThrowIfQaBlocked("SeparateTwoStageCascadeAsync");
        ArgumentNullException.ThrowIfNull(mixLeft);
        ArgumentNullException.ThrowIfNull(mixRight);
        ArgumentNullException.ThrowIfNull(stage1Preset);
        ArgumentNullException.ThrowIfNull(options);

        MvsepAlgorithmPreset stage2 = stage2Preset ?? MvsepAlgorithmPreset.FindStage2OrDefault(stage1Preset.Stage2PresetId);
        NeuralSeparatedTrack stage1Track = preExtractedStage1Track;

        if (stage1Track == null || stage1Track.Stems == null || stage1Track.Stems.Count == 0) {
            stage1Track = await SeparateTrackAsync(
                sourceTrackKey: sourceTrackKey,
                mixLeft: mixLeft,
                mixRight: mixRight,
                sampleRate: sampleRate,
                preset: stage1Preset,
                options: options,
                displayTitle: displayTitle,
                artistName: artistName,
                externalDecoder: externalDecoder,
                onProgress: (p, msg) => onProgress?.Invoke(Math.Clamp(p * 0.55, 0.0, 0.55), $"[1/2] {msg}"),
                token: token,
                existingJobHash: existingStage1JobHash,
                onJobCreated: onStage1JobCreated,
                onJobTerminal: onStage1JobTerminal).ConfigureAwait(false);
        } else {
            onProgress?.Invoke(0.55, "[1/2] Reusing cached Stage-1 stems (0 credits)...");
        }

        StereoStemBuffer stage1Vocals = stage1Track.FindStem("vocals") ?? stage1Track.FindStem("lead_vocal");
        if (stage1Vocals == null || !IsStemAudible(stage1Vocals.Left, stage1Vocals.Right)) {
            onProgress?.Invoke(1.0, $"MVSEP 2-Stage Ready (instrumental track — Stage 2 skipped)");
            return stage1Track;
        }

        int sr = stage1Track.SampleRate >= 8000 ? stage1Track.SampleRate : (sampleRate >= 8000 ? sampleRate : 44100);
        int vocLen = stage1Vocals.Length;

        // Stage 2: Strictly upload ONLY the isolated Stage-1 vocals stem with add_opt2=0 ("Use as is")
        NeuralSeparatedTrack stage2Track = await SeparateTrackAsync(
            sourceTrackKey: $"{sourceTrackKey}|stage2_vocals",
            mixLeft: stage1Vocals.Left,
            mixRight: stage1Vocals.Right,
            sampleRate: sr,
            preset: stage2,
            options: options,
            displayTitle: displayTitle,
            artistName: artistName,
            externalDecoder: externalDecoder,
            onProgress: (p, msg) => onProgress?.Invoke(Math.Clamp(0.55 + p * 0.43, 0.55, 0.98), $"[2/2] {msg}"),
            token: token,
            existingJobHash: existingStage2JobHash,
            onJobCreated: onStage2JobCreated,
            onJobTerminal: onStage2JobTerminal).ConfigureAwait(false);

        StereoStemBuffer stage2Lead = stage2Track.FindStem("lead_vocal") ?? stage2Track.FindStem("vocals");
        if (stage2Lead == null || !IsStemAudible(stage2Lead.Left, stage2Lead.Right)) {
            return stage1Track;
        }

        // Exact length match + exact vocal energy conservation: backing = stage1_vocals - stage2_lead
        float[] leadL = new float[vocLen];
        float[] leadR = new float[vocLen];
        int copyLen = Math.Min(vocLen, stage2Lead.Length);
        Array.Copy(stage2Lead.Left, leadL, copyLen);
        Array.Copy(stage2Lead.Right, leadR, copyLen);

        float[] backL = new float[vocLen];
        float[] backR = new float[vocLen];
        for (int i = 0; i < vocLen; i++) {
            backL[i] = stage1Vocals.Left[i] - leadL[i];
            backR[i] = stage1Vocals.Right[i] - leadR[i];
        }

        List<StereoStemBuffer> merged = new(stage1Track.Stems.Count + 2);
        for (int i = 0; i < stage1Track.Stems.Count; i++) {
            StereoStemBuffer st = stage1Track.Stems[i];
            // Strip Stage-1 combined "vocals" along with prior split vocal stems so lead_vocal + backing_vocals
            // replace it cleanly with zero duplicate vocal objects!
            if (string.Equals(st.Name, "vocals", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(st.Name, "lead_vocal", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(st.Name, "backing_vocals", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            merged.Add(st);
        }
        merged.Add(new StereoStemBuffer("lead_vocal", leadL, leadR));
        if (IsStemAudible(backL, backR)) {
            merged.Add(new StereoStemBuffer("backing_vocals", backL, backR));
        }

        string cascadeSig = $"mvsep_cascade_s{stage1Preset.SeparationType}_to_s{stage2.SeparationType}_o1{stage2.Opt1}_o2{stage2.Opt2}";
        NeuralSeparatedTrack combined = NeuralAudioOfflinePipeline.BuildSeparatedTrack(
            sourceTrackKey,
            sr,
            merged.ToArray(),
            dereverb: null,
            derivedFromLosslessTwin: false,
            planSignature: cascadeSig);
        combined.DisplayTitle = displayTitle ?? string.Empty;
        combined.ArtistName = artistName ?? string.Empty;
        combined.OriginTag = "MVSEP Cloud (2-Stage)";
        combined.ModelSummary = $"{stage1Preset.DisplayName} -> {stage2.DisplayName}";

        onProgress?.Invoke(1.0, $"MVSEP 2-Stage Ready ({combined.Stems.Count} stems)");
        return combined;
    }

    /// <summary>
    /// B2: Applies a zero-phase (forward + backward) 2nd-order Butterworth high-pass filter (effective 4th-order 24 dB/oct,
    /// 0.0° phase shift) at <paramref name="cutoffHz"/> (default 50 Hz) to strip sub-sonic kick/sub-bass bleed from isolated
    /// vocal stems without altering vocal chest fundamentals (&gt;=75 Hz) or STFT phase lock.
    /// </summary>
    public static void ApplyZeroPhaseSubVocalHighPass(float[] buffer, int sampleRate, float cutoffHz = 50f) {
        if (buffer == null || buffer.Length < 64 || sampleRate < 8000 || cutoffHz <= 1f || cutoffHz >= sampleRate * 0.25f) {
            return;
        }
        double omega = 2.0 * Math.PI * cutoffHz / sampleRate;
        double cosW = Math.Cos(omega);
        double sinW = Math.Sin(omega);
        double alpha = sinW / Math.Sqrt(2.0); // Q = 1/sqrt(2) Butterworth
        double a0 = 1.0 + alpha;
        double b0 = ((1.0 + cosW) * 0.5) / a0;
        double b1 = -(1.0 + cosW) / a0;
        double b2 = ((1.0 + cosW) * 0.5) / a0;
        double a1 = (-2.0 * cosW) / a0;
        double a2 = (1.0 - alpha) / a0;

        // Forward pass
        double z1 = 0.0, z2 = 0.0;
        for (int i = 0; i < buffer.Length; i++) {
            double x = float.IsFinite(buffer[i]) ? buffer[i] : 0.0;
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            buffer[i] = (float)y;
        }

        // Backward pass (cancels phase shift identically -> 0.0 rad group delay across all frequencies)
        z1 = 0.0;
        z2 = 0.0;
        for (int i = buffer.Length - 1; i >= 0; i--) {
            double x = buffer[i];
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            buffer[i] = (float)y;
        }
    }

    /// <summary>
    /// B2: Estimates any constant server/codec priming delay (e.g., MP3 576/1105-sample padding or resampler latency)
    /// between downloaded MVSEP stems and the uploaded stereo mix via GCC-PHAT, and uniformly re-aligns all stems
    /// with 4-point Farrow Lagrange interpolation so STFT vocal cancellation remains 0-sample phase-locked.
    /// </summary>
    public static double AlignDownloadedStemsToReference(
        float[] refLeft,
        float[] refRight,
        List<StereoStemBuffer> stems,
        int sampleRate) {
        if (refLeft == null || refRight == null || stems == null || stems.Count == 0 || sampleRate < 8000) {
            return 0.0;
        }
        int targetLen = Math.Min(refLeft.Length, refRight.Length);
        if (targetLen < 8192) {
            return 0.0;
        }

        // Cap GCC-PHAT probe span to <= 20s for fast O(1) alignment (<15 ms on mobile)
        int probeLen = Math.Min(targetLen, sampleRate * 20);
        int probeStart = targetLen > probeLen ? (targetLen - probeLen) / 2 : 0;
        float[] refMono = new float[probeLen];
        float[] stemMono = new float[probeLen];
        for (int i = 0; i < probeLen; i++) {
            refMono[i] = 0.5f * (refLeft[probeStart + i] + refRight[probeStart + i]);
        }

        // Prefer summing all non-redundant stems (or instrumental+vocals) for maximum broadband transient sharpness
        bool hasAny = false;
        for (int s = 0; s < stems.Count; s++) {
            StereoStemBuffer st = stems[s];
            if (st == null || st.Length < probeStart + probeLen) {
                continue;
            }
            if (string.Equals(st.Name, "back_instrumental", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            for (int i = 0; i < probeLen; i++) {
                stemMono[i] += 0.5f * (st.Left[probeStart + i] + st.Right[probeStart + i]);
            }
            hasAny = true;
        }
        if (!hasAny) {
            return 0.0;
        }

        SubSampleSyncResult sync = SubSampleSyncEngine.Align(
            refMono,
            stemMono,
            sampleRate,
            maxMacroSearchSeconds: 0.5f,
            minConfidenceGate: 0.50f,
            windowCount: 6);
        if (!sync.IsSynced || sync.Confidence < 0.50f) {
            return 0.0;
        }
        double offset = sync.BaseOffsetSamples;
        if (!double.IsFinite(offset) || Math.Abs(offset) < 0.45 || Math.Abs(offset) > sampleRate * 0.5) {
            return 0.0;
        }

        // Shift every stem uniformly by reading at exactPos = offset + i (SubSampleSyncEngine: stemIdx = offset + refIdx)
        for (int s = 0; s < stems.Count; s++) {
            StereoStemBuffer st = stems[s];
            if (st == null || st.Length <= 0) {
                continue;
            }
            float[] shiftedL = new float[targetLen];
            float[] shiftedR = new float[targetLen];
            int srcLen = st.Length;
            for (int i = 0; i < targetLen; i++) {
                double pos = offset + i;
                shiftedL[i] = FarrowLagrangeDelay.SampleAt(st.Left, srcLen, pos);
                shiftedR[i] = FarrowLagrangeDelay.SampleAt(st.Right, srcLen, pos);
            }
            stems[s] = new StereoStemBuffer(st.Name, shiftedL, shiftedR);
        }
        return offset;
    }

    /// <summary>
    /// Returns true when a stereo stem contains audible signal above digital silence (<paramref name="peakThreshold"/> / <paramref name="rmsThreshold"/>).
    /// </summary>
    public static bool IsStemAudible(float[] left, float[] right, float peakThreshold = 1e-4f, float rmsThreshold = 3e-5f) {
        int len = Math.Min(left?.Length ?? 0, right?.Length ?? 0);
        if (len <= 0) {
            return false;
        }
        float peak = 0f;
        double sumSq = 0.0;
        for (int i = 0; i < len; i++) {
            float l = left[i];
            float r = right[i];
            if (float.IsFinite(l)) {
                float al = MathF.Abs(l);
                if (al > peak) peak = al;
                sumSq += l * (double)l;
            }
            if (float.IsFinite(r)) {
                float ar = MathF.Abs(r);
                if (ar > peak) peak = ar;
                sumSq += r * (double)r;
            }
        }
        double rms = Math.Sqrt(sumSq / (2.0 * len));
        return peak >= peakThreshold || rms >= rmsThreshold;
    }

    /// <summary>Maps MVSEP API stem labels and filenames into Cavern canonical stem names.</summary>
    public static string NormalizeMvsepStemName(string stemType, string fileName, int fallbackIndex) {
        string raw = (!string.IsNullOrWhiteSpace(stemType) ? stemType : Path.GetFileNameWithoutExtension(fileName ?? string.Empty))
            .Trim()
            .ToLowerInvariant();

        if (raw.Contains("vocals-lead") || raw.Contains("lead_vocal") || raw.Contains("lead vocal") || raw == "lead") {
            return "lead_vocal";
        }
        if (raw.Contains("vocals-back") || raw.Contains("backing_vocal") || raw.Contains("backing") || raw.Contains("back_vocal")) {
            return "backing_vocals";
        }
        if (raw.Contains("back-instrum") || raw.Contains("backing+instrum")) {
            return "back_instrumental";
        }
        if (raw.Contains("instrum-only") || raw.Contains("instrumental") || raw.Contains("instrum") || raw.Contains("no_vocals")) {
            return "instrumental";
        }
        if (raw.Contains("vocal")) {
            return "vocals";
        }
        if (raw.Contains("drum")) {
            return "drums";
        }
        if (raw.Contains("bass")) {
            return "bass";
        }
        if (raw.Contains("guitar")) {
            return "guitar";
        }
        if (raw.Contains("piano") || raw.Contains("key")) {
            return "piano";
        }
        if (raw.Contains("other")) {
            return "other";
        }
        return string.IsNullOrWhiteSpace(raw) ? $"stem_{fallbackIndex}" : raw;
    }

    /// <summary>Encodes planar stereo float32 audio into a standard RIFF PCM 16-bit WAV byte array.</summary>
    public static byte[] EncodeStereoWav16(float[] left, float[] right, int sampleRate) {
        int frames = Math.Min(left?.Length ?? 0, right?.Length ?? 0);
        int sr = sampleRate >= 8000 ? sampleRate : 44100;
        int dataBytes = frames * 2 * sizeof(short);
        byte[] wav = new byte[44 + dataBytes];

        Encoding.ASCII.GetBytes("RIFF", 0, 4, wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVE", 0, 4, wav, 8);
        Encoding.ASCII.GetBytes("fmt ", 0, 4, wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 2); // Stereo
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sr);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sr * 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data", 0, 4, wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);

        int offset = 44;
        for (int i = 0; i < frames; i++) {
            short l16 = FloatToInt16(left[i]);
            short r16 = FloatToInt16(right[i]);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset, 2), l16);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset + 2, 2), r16);
            offset += 4;
        }
        return wav;
    }

    /// <summary>Decodes an uncompressed RIFF WAV (16-bit, 24-bit, or 32-bit float; mono or stereo) into planar stereo float arrays.</summary>
    public static bool TryDecodePcmWavStereo(byte[] wavBytes, out float[] left, out float[] right, out int sampleRate) {
        left = null;
        right = null;
        sampleRate = 44100;
        if (wavBytes == null || wavBytes.Length < 44) {
            return false;
        }
        if (wavBytes[0] != 'R' || wavBytes[1] != 'I' || wavBytes[2] != 'F' || wavBytes[3] != 'F' ||
            wavBytes[8] != 'W' || wavBytes[9] != 'A' || wavBytes[10] != 'V' || wavBytes[11] != 'E') {
            return false;
        }

        int pos = 12;
        ushort audioFormat = 0;
        ushort channels = 0;
        ushort bitsPerSample = 0;
        int sr = 0;
        int dataOffset = -1;
        int dataLen = 0;

        while (pos + 8 <= wavBytes.Length) {
            string chunkId = Encoding.ASCII.GetString(wavBytes, pos, 4);
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
            pos += 8;
            if (chunkSize < 0 || pos + chunkSize > wavBytes.Length) {
                chunkSize = Math.Max(0, wavBytes.Length - pos);
            }
            if (chunkId == "fmt " && chunkSize >= 16) {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos + 2, 2));
                sr = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.AsSpan(pos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos + 14, 2));
                if (audioFormat == 0xFFFE && chunkSize >= 40) {
                    ushort subFmt = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.AsSpan(pos + 24, 2));
                    audioFormat = subFmt;
                }
            } else if (chunkId == "data") {
                dataOffset = pos;
                dataLen = chunkSize;
                break;
            }
            pos += chunkSize + (chunkSize & 1);
        }

        if (dataOffset < 0 || channels < 1 || channels > 2 || sr < 8000 || (audioFormat != 1 && audioFormat != 3)) {
            return false;
        }
        int bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample < 2 || bytesPerSample > 4) {
            return false;
        }
        int frameStride = bytesPerSample * channels;
        int frameCount = dataLen / frameStride;
        if (frameCount <= 0) {
            return false;
        }

        left = new float[frameCount];
        right = new float[frameCount];
        sampleRate = sr;

        for (int i = 0; i < frameCount; i++) {
            int fPos = dataOffset + i * frameStride;
            float l = ReadSample(wavBytes, fPos, audioFormat, bitsPerSample);
            float r = channels >= 2 ? ReadSample(wavBytes, fPos + bytesPerSample, audioFormat, bitsPerSample) : l;
            left[i] = l;
            right[i] = r;
        }
        return true;
    }

    static float ReadSample(byte[] buf, int pos, ushort audioFormat, ushort bitsPerSample) {
        if (audioFormat == 3 && bitsPerSample == 32) {
            float v = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4)));
            return float.IsFinite(v) ? v : 0f;
        }
        if (bitsPerSample == 16) {
            return BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos, 2)) / 32768f;
        }
        if (bitsPerSample == 24) {
            int v = buf[pos] | (buf[pos + 1] << 8) | ((sbyte)buf[pos + 2] << 16);
            return v / 8388608f;
        }
        if (bitsPerSample == 32) {
            return BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(pos, 4)) / 2147483648f;
        }
        return 0f;
    }

    static short FloatToInt16(float sample) {
        if (!float.IsFinite(sample)) {
            return 0;
        }
        float clamped = Math.Clamp(sample, -1f, 1f);
        int q = (int)MathF.Round(clamped * 32767f);
        return (short)Math.Clamp(q, short.MinValue, short.MaxValue);
    }

    static CancellationTokenSource CreateLinkedTokenSafe(CancellationToken token, TimeSpan timeout) {
        token.ThrowIfCancellationRequested();
        try {
            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            return linked;
        } catch (ObjectDisposedException) {
            throw new OperationCanceledException(token);
        }
    }

    static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s.Substring(0, max) + "...");

    /// <inheritdoc/>
    public void Dispose() {
        if (ownsHttpClient) {
            http.Dispose();
        }
    }
}
