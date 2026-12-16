#nullable enable

namespace Cavernize.Logic.DspRouting;

/// <summary>
/// Authority source that produced the active DSP routing configuration.
/// </summary>
public enum PresetSource {
    Default = 0,
    Manual = 1,
    Cloud = 2,
    Bundle = 3
}

/// <summary>
/// Immutable atomic snapshot of the resolved DSP routing graph and its monotonic generation counter.
/// </summary>
public sealed record DspGraphSnapshot(
    long Generation,
    DspRoutingInput ResolvedConfig,
    IReadOnlyList<string> OverrideReasons,
    PresetSource ActivePresetSource = PresetSource.Default,
    bool IsProcessingBypassed = false);

/// <summary>
/// Thread-safe session router coordinating preset authority (<see cref="PresetSource"/>),
/// <see cref="DspMutualExclusionPolicy"/> enforcement, and monotonic <see cref="Generation"/> snapshots.
/// </summary>
public sealed class DspPresetSessionRouter {
    readonly object syncLock = new();
    long generation;
    PresetSource activePresetSource;
    DspGraphSnapshot currentSnapshot;

    /// <summary>
    /// Initializes a new <see cref="DspPresetSessionRouter"/> with an optional initial routing state.
    /// </summary>
    public DspPresetSessionRouter(DspRoutingInput? initialConfig = null) {
        DspRoutingResolution initial = DspMutualExclusionPolicy.Resolve(initialConfig ?? new DspRoutingInput());
        generation = 1;
        activePresetSource = PresetSource.Default;
        currentSnapshot = new DspGraphSnapshot(
            Generation: generation,
            ResolvedConfig: initial.ResolvedConfig,
            OverrideReasons: initial.OverrideReasons,
            ActivePresetSource: activePresetSource,
            IsProcessingBypassed: initial.IsProcessingBypassed);
    }

    /// <summary>
    /// Monotonically increasing generation counter incremented on each snapshot transition.
    /// </summary>
    public long Generation {
        get {
            lock (syncLock) {
                return generation;
            }
        }
    }

    /// <summary>
    /// Authority source currently owning the active preset state.
    /// </summary>
    public PresetSource ActivePresetSource {
        get {
            lock (syncLock) {
                return activePresetSource;
            }
        }
    }

    /// <summary>
    /// Latest resolved immutable <see cref="DspGraphSnapshot"/>.
    /// </summary>
    public DspGraphSnapshot CurrentSnapshot {
        get {
            lock (syncLock) {
                return currentSnapshot;
            }
        }
    }

    /// <summary>
    /// Applies a user-authored manual configuration with authoritative <see cref="PresetSource.Manual"/> priority.
    /// </summary>
    public DspGraphSnapshot ApplyManual(DspRoutingInput config) {
        ArgumentNullException.ThrowIfNull(config);
        return CommitResolved(config with { ManualOrCloudPresetActive = true }, PresetSource.Manual);
    }

    /// <summary>
    /// Applies a cloud-synced configuration with authoritative <see cref="PresetSource.Cloud"/> priority.
    /// </summary>
    public DspGraphSnapshot ApplyCloud(DspRoutingInput config) {
        ArgumentNullException.ThrowIfNull(config);
        return CommitResolved(config with { ManualOrCloudPresetActive = true }, PresetSource.Cloud);
    }

    /// <summary>
    /// Attempts to apply a preset bundle. Blocked when <see cref="PresetSource.Manual"/> or <see cref="PresetSource.Cloud"/>
    /// is active unless <paramref name="forceOverrideBundle"/> is <c>true</c>.
    /// </summary>
    public DspGraphSnapshot ApplyBundle(DspRoutingInput bundleConfig, bool forceOverrideBundle = false) {
        ArgumentNullException.ThrowIfNull(bundleConfig);

        lock (syncLock) {
            DspRoutingInput currentWithAuthority = currentSnapshot.ResolvedConfig with {
                ManualOrCloudPresetActive = activePresetSource is PresetSource.Manual or PresetSource.Cloud
                    || currentSnapshot.ResolvedConfig.ManualOrCloudPresetActive
            };

            DspRoutingResolution resolution = DspMutualExclusionPolicy.ApplyBundle(
                currentWithAuthority,
                bundleConfig,
                forceOverrideBundle);

            if (!resolution.WasBundleBlocked) {
                activePresetSource = PresetSource.Bundle;
            }

            generation++;
            currentSnapshot = new DspGraphSnapshot(
                Generation: generation,
                ResolvedConfig: resolution.ResolvedConfig,
                OverrideReasons: resolution.OverrideReasons,
                ActivePresetSource: activePresetSource,
                IsProcessingBypassed: resolution.IsProcessingBypassed);
            return currentSnapshot;
        }
    }

    /// <summary>
    /// Resets routing back to <see cref="PresetSource.Default"/>.
    /// </summary>
    public DspGraphSnapshot ResetToDefault(DspRoutingInput? defaultConfig = null) {
        DspRoutingInput next = (defaultConfig ?? new DspRoutingInput()) with {
            ManualOrCloudPresetActive = false
        };
        return CommitResolved(next, PresetSource.Default);
    }

    DspGraphSnapshot CommitResolved(DspRoutingInput input, PresetSource source) {
        DspRoutingResolution resolution = DspMutualExclusionPolicy.Resolve(input);

        lock (syncLock) {
            activePresetSource = source;
            generation++;
            currentSnapshot = new DspGraphSnapshot(
                Generation: generation,
                ResolvedConfig: resolution.ResolvedConfig,
                OverrideReasons: resolution.OverrideReasons,
                ActivePresetSource: activePresetSource,
                IsProcessingBypassed: resolution.IsProcessingBypassed);
            return currentSnapshot;
        }
    }
}
