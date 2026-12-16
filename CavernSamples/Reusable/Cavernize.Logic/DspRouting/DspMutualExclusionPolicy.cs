#nullable enable

namespace Cavernize.Logic.DspRouting;

/// <summary>
/// Immutable DSP routing configuration submitted to <see cref="DspMutualExclusionPolicy"/>.
/// </summary>
public sealed record DspRoutingInput {
    public bool HeadphoneVirtualizer { get; init; } = true;
    public bool VirtualRoomAmbienceEnabled { get; init; }
    public bool SpeakerXtcEnabled { get; init; }
    public bool BitExactBypass { get; init; }
    public bool MatrixUpmixing { get; init; }
    public bool CavernizeUpmix { get; init; }
    public bool AtmosAwareUpmix { get; init; } = true;
    public bool EqEnabled { get; init; }
    public bool AutoEqEnabled { get; init; }
    public bool ManualOrCloudPresetActive { get; init; }
    public string? BinauralProfileId { get; init; }
    public string? AutoEqProfileId { get; init; }
    public string? PresetId { get; init; }
}

/// <summary>
/// Result of evaluating <see cref="DspRoutingInput"/> through <see cref="DspMutualExclusionPolicy"/>,
/// containing the sanitized configuration, global bypass state, and explicit override reasons.
/// </summary>
public sealed record DspRoutingResolution(
    DspRoutingInput ResolvedConfig,
    bool IsProcessingBypassed,
    IReadOnlyList<string> OverrideReasons,
    bool WasBundleBlocked = false) {
    public bool HeadphoneVirtualizer => ResolvedConfig.HeadphoneVirtualizer;
    public bool VirtualRoomAmbienceEnabled => ResolvedConfig.VirtualRoomAmbienceEnabled;
    public bool SpeakerXtcEnabled => ResolvedConfig.SpeakerXtcEnabled;
    public bool MatrixUpmixing => ResolvedConfig.MatrixUpmixing;
    public bool CavernizeUpmix => ResolvedConfig.CavernizeUpmix;
    public bool AtmosAwareUpmix => ResolvedConfig.AtmosAwareUpmix;
    public bool EqEnabled => ResolvedConfig.EqEnabled;
    public bool AutoEqEnabled => ResolvedConfig.AutoEqEnabled;
}

/// <summary>
/// Pure anti-conflict policy engine enforcing Rule 15 DSP mutual-exclusion and authority invariants.
/// </summary>
public static class DspMutualExclusionPolicy {
    public const string ReasonSpeakerXtcBypassesAmbience = "SpeakerXtcBypassesAmbience";
    public const string ReasonSpeakerXtcBypassesHeadphoneVirtualizer = "SpeakerXtcBypassesHeadphoneVirtualizer";
    public const string ReasonBitExactBypassActive = "BitExactBypassActive";
    public const string ReasonBundleBlockedByManualOrCloudAuthority = "BundleBlockedByManualOrCloudAuthority";

    /// <summary>
    /// Enforces mutual-exclusion invariants on <paramref name="input"/> and returns a pure <see cref="DspRoutingResolution"/>.
    /// </summary>
    public static DspRoutingResolution Resolve(DspRoutingInput input) {
        ArgumentNullException.ThrowIfNull(input);

        List<string> reasons = new();
        DspRoutingInput resolved = input;
        bool isProcessingBypassed = false;

        if (resolved.BitExactBypass) {
            resolved = resolved with {
                HeadphoneVirtualizer = false,
                VirtualRoomAmbienceEnabled = false,
                SpeakerXtcEnabled = false,
                MatrixUpmixing = false,
                CavernizeUpmix = false,
                AtmosAwareUpmix = false,
                EqEnabled = false,
                AutoEqEnabled = false
            };
            isProcessingBypassed = true;
            reasons.Add(ReasonBitExactBypassActive);
        } else if (resolved.SpeakerXtcEnabled) {
            resolved = resolved with {
                VirtualRoomAmbienceEnabled = false,
                HeadphoneVirtualizer = false
            };
            reasons.Add(ReasonSpeakerXtcBypassesAmbience);
            reasons.Add(ReasonSpeakerXtcBypassesHeadphoneVirtualizer);
        }

        return new DspRoutingResolution(
            ResolvedConfig: resolved,
            IsProcessingBypassed: isProcessingBypassed,
            OverrideReasons: reasons.AsReadOnly());
    }

    /// <summary>
    /// Evaluates applying a preset bundle against <paramref name="current"/>.
    /// Preserves active manual or cloud preset authority unless <paramref name="forceOverrideBundle"/> is <c>true</c>.
    /// </summary>
    public static DspRoutingResolution ApplyBundle(
        DspRoutingInput current,
        DspRoutingInput bundle,
        bool forceOverrideBundle = false) {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(bundle);

        if (current.ManualOrCloudPresetActive && !forceOverrideBundle) {
            DspRoutingResolution preserved = Resolve(current);
            List<string> combinedReasons = new(preserved.OverrideReasons.Count + 1);
            combinedReasons.AddRange(preserved.OverrideReasons);
            combinedReasons.Add(ReasonBundleBlockedByManualOrCloudAuthority);
            return preserved with {
                OverrideReasons = combinedReasons.AsReadOnly(),
                WasBundleBlocked = true
            };
        }

        DspRoutingInput nextInput = bundle with { ManualOrCloudPresetActive = false };
        return Resolve(nextInput);
    }
}
