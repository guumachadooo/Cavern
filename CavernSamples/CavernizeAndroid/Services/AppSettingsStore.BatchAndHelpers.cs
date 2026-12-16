#nullable enable

using System.Numerics;

using Android.Content;

using Cavern;
using Cavern.CavernSettings;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.Library;
using Cavernize.Logic.Models.RenderTargets;

namespace CavernizeAndroid.Services;

internal sealed class BatchState {
    public readonly object Gate = new();
    public readonly ISharedPreferencesEditor? Editor;
    public readonly Dictionary<string, object?> Overlay = new(StringComparer.Ordinal);
    public readonly HashSet<string> RemovedKeys = new(StringComparer.Ordinal);
    public readonly HashSet<string> Keys = new(StringComparer.Ordinal);
    public List<Action>? DeferredPostCommitActions;
    public int Depth = 1;
    public bool RollbackRequested;

    public BatchState(ISharedPreferencesEditor? editor) {
        Editor = editor;
    }
}

#pragma warning disable CS8603, CS8604, CS8614, CS8767, CS8769
internal sealed class BatchAwareSharedPreferences : Java.Lang.Object, ISharedPreferences {
    readonly ISharedPreferences inner;
    readonly AsyncLocal<BatchState?> activeBatch;

    public BatchAwareSharedPreferences(ISharedPreferences inner, AsyncLocal<BatchState?> activeBatch) {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.activeBatch = activeBatch ?? throw new ArgumentNullException(nameof(activeBatch));
    }

    public IDictionary<string, object>? All {
        get {
            IDictionary<string, object>? baseAll = inner.All;
            if (activeBatch.Value is not BatchState state) {
                return baseAll;
            }
            string[] removed;
            KeyValuePair<string, object?>[] overlay;
            lock (state.Gate) {
                if (state.Depth <= 0) {
                    return baseAll;
                }
                removed = state.RemovedKeys.ToArray();
                overlay = state.Overlay.ToArray();
            }
            Dictionary<string, object> copy = baseAll != null
                ? new Dictionary<string, object>(baseAll, StringComparer.Ordinal)
                : new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i < removed.Length; i++) {
                copy.Remove(removed[i]);
            }
            for (int i = 0; i < overlay.Length; i++) {
                string key = overlay[i].Key;
                object? val = overlay[i].Value;
                if (val == null) {
                    copy.Remove(key);
                    continue;
                }
                object? boxed = val switch {
                    bool b => Java.Lang.Boolean.ValueOf(b),
                    int iv => Java.Lang.Integer.ValueOf(iv),
                    long lv => Java.Lang.Long.ValueOf(lv),
                    float fv => Java.Lang.Float.ValueOf(fv),
                    string sv => new Java.Lang.String(sv),
                    _ => val
                };
                if (boxed != null) {
                    copy[key] = boxed;
                } else {
                    copy.Remove(key);
                }
            }
            return copy;
        }
    }

    public bool Contains(string? key) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw != null;
        }
        return !removed && inner.Contains(key);
    }

    public ISharedPreferencesEditor? Edit() => inner.Edit();

    public bool GetBoolean(string? key, bool defValue) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is bool b ? b : defValue;
        }
        return removed ? defValue : inner.GetBoolean(key, defValue);
    }

    public float GetFloat(string? key, float defValue) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is float f ? f : defValue;
        }
        return removed ? defValue : inner.GetFloat(key, defValue);
    }

    public int GetInt(string? key, int defValue) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is int i ? i : defValue;
        }
        return removed ? defValue : inner.GetInt(key, defValue);
    }

    public long GetLong(string? key, long defValue) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is long l ? l : defValue;
        }
        return removed ? defValue : inner.GetLong(key, defValue);
    }

    public string? GetString(string? key, string? defValue) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is string s ? s : defValue;
        }
        return removed ? defValue : inner.GetString(key, defValue);
    }

    public ICollection<string>? GetStringSet(string? key, ICollection<string>? defValues) {
        if (TryGetOverlay(key, out object? raw, out bool removed)) {
            return raw is ICollection<string> set ? set : defValues;
        }
        return removed ? defValues : inner.GetStringSet(key, defValues);
    }

    public void RegisterOnSharedPreferenceChangeListener(ISharedPreferencesOnSharedPreferenceChangeListener? listener) =>
        inner.RegisterOnSharedPreferenceChangeListener(listener);

    public void UnregisterOnSharedPreferenceChangeListener(ISharedPreferencesOnSharedPreferenceChangeListener? listener) =>
        inner.UnregisterOnSharedPreferenceChangeListener(listener);

    bool TryGetOverlay(string? key, out object? raw, out bool removed) {
        if (key != null && activeBatch.Value is BatchState state) {
            lock (state.Gate) {
                if (state.Depth > 0) {
                    if (state.RemovedKeys.Contains(key)) {
                        raw = null;
                        removed = true;
                        return false;
                    }
                    if (state.Overlay.TryGetValue(key, out raw)) {
                        removed = false;
                        return true;
                    }
                }
            }
        }
        raw = null;
        removed = false;
        return false;
    }
}
#pragma warning restore CS8603, CS8604, CS8614, CS8767, CS8769

public sealed partial class AppSettingsStore {
    readonly CavernizeAndroid.Settings.SettingsChangedBus changedBus = new();
    readonly AsyncLocal<BatchState?> activeBatch = new();
    readonly SemaphoreSlim deviceProfileSyncGate = new(1, 1);
    readonly object deviceProfileSyncChainLock = new();
    Task deviceProfileSyncTail = Task.CompletedTask;
    ISharedPreferences? rawPrefs;
    ILibraryIndexStore? attachedLibraryStore;

    /// <summary>In-process event bus notifying listeners of settings key mutations.</summary>
    public CavernizeAndroid.Settings.SettingsChangedBus ChangedBus => changedBus;

    /// <summary>Attaches the SQLite library store used to mirror per-device audio profiles.</summary>
    public void AttachLibraryIndexStore(ILibraryIndexStore store) {
        ArgumentNullException.ThrowIfNull(store);
        attachedLibraryStore = store;
    }

    /// <summary>
    /// Begins an async-flow-safe re-entrant settings batch scope; the outermost <see cref="SettingsBatchScope.Dispose"/>
    /// commits a single <c>Apply()</c> (unless rolled back or empty) and publishes all mutated keys to <see cref="ChangedBus"/>.
    /// </summary>
    public SettingsBatchScope BeginBatch() {
        BatchState? existing = activeBatch.Value;
        if (existing != null) {
            lock (existing.Gate) {
                if (existing.Depth > 0) {
                    existing.Depth++;
                    return new SettingsBatchScope(this, existing);
                }
            }
        }
        ISharedPreferencesEditor? editor = (rawPrefs ?? prefs).Edit();
        BatchState created = new(editor);
        activeBatch.Value = created;
        return new SettingsBatchScope(this, created);
    }

    void EndBatchScope(BatchState state) {
        string[]? keysToPublish = null;
        List<Action>? postCommitActions = null;
        bool shouldCommit = false;
        lock (state.Gate) {
            if (state.Depth <= 0) {
                return;
            }
            state.Depth--;
            if (state.Depth > 0) {
                return;
            }
            if (ReferenceEquals(activeBatch.Value, state)) {
                activeBatch.Value = null;
            }
            shouldCommit = !state.RollbackRequested && state.Keys.Count > 0;
            if (shouldCommit) {
                keysToPublish = state.Keys.ToArray();
                postCommitActions = state.DeferredPostCommitActions;
            }
            state.DeferredPostCommitActions = null;
        }
        try {
            if (shouldCommit) {
                state.Editor?.Apply();
            }
        } finally {
            state.Editor?.Dispose();
        }
        if (keysToPublish != null) {
            if (postCommitActions != null) {
                for (int i = 0; i < postCommitActions.Count; i++) {
                    try {
                        postCommitActions[i]();
                    } catch {
                        // Best-effort deferred post-commit action must not block subsequent actions or bus publish
                    }
                }
            }
            changedBus.Publish(keysToPublish);
        }
    }

    /// <summary>Disposable scope returned by <see cref="BeginBatch"/>.</summary>
    public sealed class SettingsBatchScope : IDisposable {
        readonly AppSettingsStore owner;
        readonly BatchState state;
        int disposed;

        internal SettingsBatchScope(AppSettingsStore owner, BatchState state) {
            this.owner = owner;
            this.state = state;
        }

        /// <summary>Marks the active batch for rollback so <see cref="Dispose"/> discards pending edits without calling <c>Apply()</c>.</summary>
        public void Rollback() {
            lock (state.Gate) {
                state.RollbackRequested = true;
            }
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) == 0) {
                owner.EndBatchScope(state);
            }
        }
    }

    bool TryRecordBatchWrite(string key, object? value, Action<ISharedPreferencesEditor> applyToEditor, bool isRemove = false) {
        if (activeBatch.Value is BatchState state) {
            lock (state.Gate) {
                if (state.Depth > 0 && state.Editor != null) {
                    if (isRemove) {
                        state.Overlay.Remove(key);
                        state.RemovedKeys.Add(key);
                    } else {
                        state.RemovedKeys.Remove(key);
                        state.Overlay[key] = value;
                    }
                    applyToEditor(state.Editor);
                    state.Keys.Add(key);
                    return true;
                }
            }
        }
        return false;
    }

    void RecordDirectCommit(string key, object? value, bool publish = true) {
        if (activeBatch.Value is BatchState state) {
            lock (state.Gate) {
                if (state.Depth > 0) {
                    if (value is null) {
                        state.Overlay.Remove(key);
                        state.RemovedKeys.Add(key);
                        state.Editor?.Remove(key);
                    } else {
                        state.RemovedKeys.Remove(key);
                        state.Overlay[key] = value;
                        if (state.Editor != null) {
                            switch (value) {
                                case bool b:
                                    state.Editor.PutBoolean(key, b);
                                    break;
                                case int i:
                                    state.Editor.PutInt(key, i);
                                    break;
                                case long l:
                                    state.Editor.PutLong(key, l);
                                    break;
                                case float f:
                                    state.Editor.PutFloat(key, f);
                                    break;
                                case string s:
                                    state.Editor.PutString(key, s);
                                    break;
                            }
                        }
                    }
                }
            }
        }
        if (publish) {
            changedBus.Publish([key]);
        }
    }

    void PublishChangedKey(string key) {
        if (!string.IsNullOrEmpty(key)) {
            changedBus.Publish([key]);
        }
    }

    internal void RemovePref(string key) {
        if (string.IsNullOrEmpty(key)) {
            return;
        }
        if (TryRecordBatchWrite(key, null, ed => ed.Remove(key), isRemove: true)) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.Remove(key);
        ed.Apply();
        changedBus.Publish([key]);
    }

    void SetBool(string key, bool value) {
        if (TryRecordBatchWrite(key, value, ed => ed.PutBoolean(key, value))) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.PutBoolean(key, value);
        ed.Apply();
        changedBus.Publish([key]);
    }

    void SetInt(string key, int value) {
        if (TryRecordBatchWrite(key, value, ed => ed.PutInt(key, value))) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.PutInt(key, value);
        ed.Apply();
        changedBus.Publish([key]);
    }

    void SetLong(string key, long value) {
        if (TryRecordBatchWrite(key, value, ed => ed.PutLong(key, value))) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.PutLong(key, value);
        ed.Apply();
        changedBus.Publish([key]);
    }

    void SetFloat(string key, float value) {
        if (TryRecordBatchWrite(key, value, ed => ed.PutFloat(key, value))) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.PutFloat(key, value);
        ed.Apply();
        changedBus.Publish([key]);
    }

    void SetString(string key, string value) {
        if (TryRecordBatchWrite(key, value, ed => ed.PutString(key, value))) {
            return;
        }
        using ISharedPreferencesEditor ed = Edit();
        ed.PutString(key, value);
        ed.Apply();
        changedBus.Publish([key]);
    }

    Task EnqueueDeviceProfileSync(Func<CavernizeAndroid.Library.SqliteLibraryIndexStore, Task> work, bool swallowErrors = true) {
        if (attachedLibraryStore is not CavernizeAndroid.Library.SqliteLibraryIndexStore sqlStore) {
            return Task.CompletedTask;
        }
        lock (deviceProfileSyncChainLock) {
            AsyncFlowControl? flow = !ExecutionContext.IsFlowSuppressed() ? ExecutionContext.SuppressFlow() : null;
            try {
                Task next = deviceProfileSyncTail.ContinueWith(
                    async _ => {
                        await deviceProfileSyncGate.WaitAsync().ConfigureAwait(false);
                        try {
                            await work(sqlStore).ConfigureAwait(false);
                        } catch when (swallowErrors) {
                            // Best-effort async mirror to SQLite device_profiles
                        } finally {
                            deviceProfileSyncGate.Release();
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default).Unwrap();
                deviceProfileSyncTail = next;
                return next;
            } finally {
                flow?.Undo();
            }
        }
    }

    /// <summary>One-time idempotent migration of legacy SharedPreferences device profiles into SQLite <c>device_profiles</c>.</summary>
    public async Task MigrateLegacyDeviceProfilesIfNeededAsync(CancellationToken ct = default) {
        if (attachedLibraryStore is not CavernizeAndroid.Library.SqliteLibraryIndexStore ||
            prefs.GetBoolean("deviceProfilesMigratedSqlW3", false)) {
            return;
        }
        string rawJson = DeviceProfilesJson ?? string.Empty;
        List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> profiles = GetDeviceProfiles();
        await EnqueueDeviceProfileSync(async sqlStore => {
            ct.ThrowIfCancellationRequested();
            if (prefs.GetBoolean("deviceProfilesMigratedSqlW3", false)) {
                return;
            }
            if (!string.IsNullOrWhiteSpace(rawJson)) {
                await sqlStore.MigrateLegacyDeviceProfilesAsync(rawJson, ct).ConfigureAwait(false);
            }
            for (int i = 0; i < profiles.Count; i++) {
                ct.ThrowIfCancellationRequested();
                Cavernize.Logic.Spatial.AudioDeviceProfileBinding profile = profiles[i];
                if (string.IsNullOrWhiteSpace(profile.DeviceKey)) {
                    continue;
                }
                string? existing = await sqlStore.GetDeviceProfileJsonAsync(profile.DeviceKey, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(existing)) {
                    string json = System.Text.Json.JsonSerializer.Serialize(profile);
                    if (!string.IsNullOrWhiteSpace(json)) {
                        await sqlStore.SaveDeviceProfileJsonAsync(profile.DeviceKey, json, ct).ConfigureAwait(false);
                    }
                }
            }
            SetBool("deviceProfilesMigratedSqlW3", true);
        }, swallowErrors: false).ConfigureAwait(false);
    }

#nullable disable

    void MigrateLegacyAutoEqTargetDefault() {
        if (prefs.GetBoolean("autoEqTargetDefaultMigratedW51", false)) {
            return;
        }
        using (BeginBatch()) {
            int nativeIdx = (int)Cavern.Filters.AutoEqNeutralTarget.NativeAutoEqProfile;
            int legacyDfIdx = (int)Cavern.Filters.AutoEqNeutralTarget.DiffuseFieldNeutral;
            if (prefs.Contains("autoEqTargetIndex") && prefs.GetInt("autoEqTargetIndex", nativeIdx) == legacyDfIdx) {
                SetInt("autoEqTargetIndex", nativeIdx);
            }
            List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> profiles = GetDeviceProfiles();
            bool profilesChanged = false;
            for (int i = 0; i < profiles.Count; i++) {
                if (profiles[i].AutoEqTargetIndex == legacyDfIdx) {
                    profiles[i].AutoEqTargetIndex = nativeIdx;
                    profilesChanged = true;
                }
            }
            if (profilesChanged) {
                SetString("deviceProfilesV1", System.Text.Json.JsonSerializer.Serialize(profiles));
            }
            SetBool("autoEqTargetDefaultMigratedW51", true);
        }
    }

    public Cavernize.Logic.Spatial.PhysicalExternalizationConfig BuildExternalizationConfig() => new() {
        IsmRoomEnabled = IsmRoomEnabled,
        RoomPreset = (Cavern.Virtualizer.IsmRoomPreset)Math.Clamp(IsmRoomPresetIndex, 0, 4),
        WallMaterial = (Cavern.Virtualizer.IsmWallMaterial)Math.Clamp(IsmWallMaterialIndex, 0, 4),
        ReflectionOrder = IsmReflectionOrder <= 1 ? 1 : 2,
        ReflectionLevel = Math.Clamp(IsmReflectionLevel, 0f, 1.5f),
        NearFieldEnabled = NearFieldCompensationEnabled,
        AirAbsorptionEnabled = AirAbsorptionEnabled,
        AirTemperatureCelsius = Math.Clamp(AirTemperatureCelsius, 0f, 40f),
        AirRelativeHumidityPct = Math.Clamp(AirRelativeHumidityPct, 15f, 90f)
    };

    public Cavernize.Logic.Spatial.HrtfPersonalizationConfig BuildPersonalizationConfig() => new() {
        MagLsMode = (Cavernize.Logic.Spatial.MagLsDecodeMode)Math.Clamp(MagLsModeIndex, 0, 3),
        MagLsCutoffHz = MagLsCutoffHz,
        BiometricItdEnabled = BiometricItdEnabled,
        HeadWidthCm = Math.Clamp(HeadWidthCm,
            Cavern.Virtualizer.BiometricItdScaler.MinHeadWidthCm,
            Cavern.Virtualizer.BiometricItdScaler.MaxHeadWidthCm),
        ManualItdOffsetUs = Math.Clamp(ManualItdOffsetUs,
            -Cavern.Virtualizer.BiometricItdScaler.MaxManualOffsetUs,
            Cavern.Virtualizer.BiometricItdScaler.MaxManualOffsetUs),
        HptfNotchEnabled = HptfNotchEnabled,
        HptfNotchFreqHz = Math.Clamp(HptfNotchFreqHz,
            Cavern.Filters.HptfNotchFilter.MinFrequencyHz,
            Cavern.Filters.HptfNotchFilter.MaxFrequencyHz),
        HptfNotchGainDb = Math.Clamp(HptfNotchGainDb, Cavern.Filters.HptfNotchFilter.MaxCutDb, 0f),
        HptfNotchQ = Math.Clamp(HptfNotchQ,
            Cavern.Filters.HptfNotchFilter.MinQ,
            Cavern.Filters.HptfNotchFilter.MaxQ),
        PerceptualClusterId = PerceptualClusterId ?? ""
    };

    public float ResolveTruePeakCeilingDbtp() => TruePeakCeilingIndex switch {
        1 => -1.0f,
        2 => -2.0f,
        _ => Cavern.Filters.TruePeakLimiter.DefaultCeilingDbtp
    };

    public Cavernize.Logic.Spatial.PsychoacousticLoudnessConfig BuildLoudnessConfig() => new() {
        Iso226Enabled = Iso226Enabled,
        Iso226ReferenceSplPhon = Iso226ReferenceSplPhon,
        Iso226ListeningSplPhon = Iso226ListeningSplPhon,
        Iso226TrackVolume = Iso226TrackVolume,
        NormalizationMode = (Cavernize.Logic.Spatial.LoudnessNormalizationMode)Math.Clamp(LoudnessNormModeIndex, 0, 4),
        RespectDolbyDialnorm = RespectDolbyDialnorm,
        DialogEnhancementEnabled = DialogEnhancementEnabled,
        DialogEnhancementDb = DialogEnhancementDb,
        TruePeakLimiterEnabled = true,
        TruePeakCeilingDbtp = ResolveTruePeakCeilingDbtp()
    };

    public Cavernize.Logic.Spatial.MvsepCloudOptions BuildMvsepCloudOptions() => new() {
        ApiToken = MvsepApiToken,
        BaseUrl = MvsepServerBaseUrl,
        OutputFormat = (Cavernize.Logic.Spatial.MvsepOutputFormat)Math.Clamp(MvsepOutputFormatIndex, 0, 2)
    };

    public Dictionary<Cavernize.Logic.Spatial.NeuralModelTask, IReadOnlyList<string>> GetAllNeuralTaskModelSlots() {
        Dictionary<Cavernize.Logic.Spatial.NeuralModelTask, IReadOnlyList<string>> result = [];
        try {
            Dictionary<string, List<string>> raw =
                System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(NeuralTaskSlotsJson);
            if (raw != null) {
                foreach (KeyValuePair<string, List<string>> kv in raw) {
                    if (Enum.TryParse<Cavernize.Logic.Spatial.NeuralModelTask>(kv.Key, ignoreCase: true, out Cavernize.Logic.Spatial.NeuralModelTask task) &&
                        kv.Value != null) {
                        List<string> clean = kv.Value
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Select(s => s.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (clean.Count > 0) {
                            result[task] = clean;
                        }
                    }
                }
            }
        } catch {
            // Fall back to canonical active slot properties
        }
        return result;
    }

    public List<string> GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask task) {
        Dictionary<Cavernize.Logic.Spatial.NeuralModelTask, IReadOnlyList<string>> all = GetAllNeuralTaskModelSlots();
        if (all.TryGetValue(task, out IReadOnlyList<string> list) && list.Count > 0) {
            return list.ToList();
        }
        return [];
    }

    public void SetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask task, IEnumerable<string> modelIds) {
        Dictionary<string, List<string>> raw = LoadRawTaskSlots();
        List<string> clean = modelIds?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (clean.Count > 0) {
            raw[task.ToString()] = clean;
        } else {
            raw.Remove(task.ToString());
        }
        NeuralTaskSlotsJson = System.Text.Json.JsonSerializer.Serialize(raw);
    }

    public bool ToggleNeuralTaskModelId(Cavernize.Logic.Spatial.NeuralModelTask task, string modelId) {
        if (string.IsNullOrWhiteSpace(modelId)) {
            return false;
        }
        List<string> list = GetNeuralTaskModelIds(task);
        int existing = list.FindIndex(id => string.Equals(id, modelId, StringComparison.OrdinalIgnoreCase));
        bool added;
        if (existing >= 0) {
            list.RemoveAt(existing);
            added = false;
        } else {
            list.Add(modelId.Trim());
            added = true;
        }
        SetNeuralTaskModelIds(task, list);
        SyncPrimarySlotFromTaskSlots(task);
        return added;
    }

    /// <summary>
    /// Keeps legacy single-slot primary IDs synchronized with <see cref="NeuralTaskSlotsJson"/> without
    /// re-activating a model that was just toggled off in Custom Ensemble mode.
    /// </summary>
    public void SyncPrimarySlotFromTaskSlots(Cavernize.Logic.Spatial.NeuralModelTask task) {
        switch (task) {
            case Cavernize.Logic.Spatial.NeuralModelTask.StemSeparation6:
            case Cavernize.Logic.Spatial.NeuralModelTask.StemSeparation4:
            case Cavernize.Logic.Spatial.NeuralModelTask.VocalSeparation: {
                string next = GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask.StemSeparation6).FirstOrDefault()
                    ?? GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask.StemSeparation4).FirstOrDefault()
                    ?? GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask.VocalSeparation).FirstOrDefault()
                    ?? string.Empty;
                ActiveStemModelId = next;
                break;
            }
            case Cavernize.Logic.Spatial.NeuralModelTask.KaraokeLeadBacking:
                ActiveKaraokeModelId = GetNeuralTaskModelIds(task).FirstOrDefault() ?? string.Empty;
                break;
            case Cavernize.Logic.Spatial.NeuralModelTask.Dereverb:
                ActiveDereverbModelId = GetNeuralTaskModelIds(task).FirstOrDefault() ?? string.Empty;
                break;
            case Cavernize.Logic.Spatial.NeuralModelTask.DebleedDenoise:
                ActiveDebleedModelId = GetNeuralTaskModelIds(task).FirstOrDefault() ?? string.Empty;
                break;
            case Cavernize.Logic.Spatial.NeuralModelTask.CodecRestoreApollo:
            case Cavernize.Logic.Spatial.NeuralModelTask.BandwidthExtension:
                ActiveRestorerModelId = GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask.CodecRestoreApollo).FirstOrDefault()
                    ?? GetNeuralTaskModelIds(Cavernize.Logic.Spatial.NeuralModelTask.BandwidthExtension).FirstOrDefault()
                    ?? string.Empty;
                break;
        }
    }

    Dictionary<string, List<string>> LoadRawTaskSlots() {
        try {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(NeuralTaskSlotsJson)
                ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        } catch {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public Cavernize.Logic.Spatial.NeuralAudioConfig BuildNeuralAudioConfig() => new Cavernize.Logic.Spatial.NeuralAudioConfig {
        PreferredProvider = (Cavernize.Logic.Spatial.NeuralExecutionProvider)Math.Clamp(NeuralProviderIndex, 0, 4),
        OrchestrationMode = (Cavernize.Logic.Spatial.NeuralOrchestrationMode)Math.Clamp(NeuralOrchestrationModeIndex, 0, 1),
        OverlapFactor = Math.Clamp(NeuralOverlapFactor, 2, 8),
        EnableTta = NeuralTtaEnabled,
        EnsembleMode = (Cavern.Neural.MvsepEnsembleMethod)Math.Clamp(NeuralEnsembleModeIndex, 0, 2),
        EnablePhaseFix = NeuralPhaseFixEnabled,
        EnforceEnergyConservation = NeuralEnergyConservation,
        SpatialKaraokeEnabled = SpatialKaraokeEnabled,
        KaraokeVocalLevel = Math.Clamp(KaraokeVocalLevel, 0f, 1f),
        KaraokePreserveBackingVocals = KaraokePreserveBackingVocals,
        UseLosslessTwinForKaraoke = UseLosslessTwinForKaraoke,
        SpatialUpmixMode = (Cavernize.Logic.Spatial.NeuralSpatialUpmixMode)Math.Clamp(NeuralSpatialUpmixModeIndex, 0, 2),
        TrackCacheEnabled = NeuralTrackCacheEnabled,
        TrackCacheCompressionMode = (Cavernize.Logic.Spatial.NeuralTrackCacheCompressionMode)Math.Clamp(NeuralTrackCacheCompressionIndex, 0, 2),
        TrackCacheMaxSizeMb = Math.Clamp(NeuralTrackCacheMaxMb, 128, 4096),
        StudioBundlePreset = (Cavernize.Logic.Spatial.NeuralEnsembleBundlePreset)Math.Clamp(NeuralStudioBundleIndex, 0, 4),
        ExecutionBackend = (Cavernize.Logic.Spatial.NeuralExecutionBackend)Math.Clamp(NeuralExecutionBackendIndex, 0, 2),
        TaskModelSlots = GetAllNeuralTaskModelSlots(),
        ActiveStemModelId = ActiveStemModelId,
        ActiveKaraokeModelId = ActiveKaraokeModelId,
        ActiveDereverbModelId = ActiveDereverbModelId,
        ActiveDebleedModelId = ActiveDebleedModelId,
        ActiveRestorerModelId = ActiveRestorerModelId
    }.Sanitize();

    public Cavernize.Logic.Spatial.LgsrConfig BuildLgsrConfig() => new() {
        Enabled = LgsrEnabled,
        AutoDiscoverTwin = LgsrAutoDiscoverTwin,
        BypassOnAlreadyLossless = true,
        RejectFakeLosslessTwins = LgsrRejectFakeLossless,
        FusionStrength = Math.Clamp(LgsrFusionStrength, 0f, 1f),
        DynamicEnvelopeLock = LgsrDynamicEnvelopeLock,
        ClippingGuardEnabled = LgsrClippingGuard,
        UseBitstreamCouplingSpxGuide = LgsrBitstreamGuide,
        EnableTier3ResidualCleanup = LgsrTier3ResidualCleanup,
        MinSyncConfidence = 0.35f
    };

    public Cavernize.Logic.Spatial.ProAudioDuplexConfig BuildProAudioConfig() => new Cavernize.Logic.Spatial.ProAudioDuplexConfig {
        Enabled = ProAudioEnabled,
        PreferredPath = (Cavernize.Logic.Spatial.ProAudioEnginePath)Math.Clamp(ProAudioPreferredPathIndex, 0, 3),
        BufferFrames = ProAudioBufferFrames <= 64
            ? Cavernize.Logic.Spatial.ProAudioBufferPreset.Frames64
            : (ProAudioBufferFrames <= 128
                ? Cavernize.Logic.Spatial.ProAudioBufferPreset.Frames128
                : Cavernize.Logic.Spatial.ProAudioBufferPreset.Frames256),
        LockedSampleRateHz = ProAudioLockedSampleRate,
        LiveMicEnabled = LiveMicEnabled,
        MicRouting = (Cavernize.Logic.Spatial.LiveMicRoutingMode)Math.Clamp(LiveMicRoutingIndex, 0, 3),
        MicSource = (Cavernize.Logic.Spatial.ProAudioMicSource)Math.Clamp(ProAudioMicSource, 0, 2),
        MicInputGainDb = LiveMicInputGainDb,
        MicMonitorLevel = LiveMicMonitorLevel,
        CalibratedRoundTripSamples = CalibratedRoundTripSamples,
        CalibratedRoundTripMs = CalibratedRoundTripMs
    }.Sanitize();

    public Cavern.VocalChain.VocalMacroSettings BuildVocalMacroSettings() => new() {
        Enabled = VocalMixMatchEnabled,
        Bypass = false,
        MixMatchPct = Math.Clamp(VocalMixMatchPct, 0f, 100f),
        ReverbPct = Math.Clamp(VocalReverbPct, 0f, 150f),
        DynamicsPct = Math.Clamp(VocalDynamicsPct, 0f, 150f),
        WarmthPct = Math.Clamp(VocalWarmthPct, 0f, 100f),
        VocalLevelDb = Math.Clamp(VocalLevelDb, -18f, 12f),
        EnableSidechainPocketGlue = VocalSidechainPocketGlue,
        EnableNoiseGate = VocalNoiseGate,
        EnableDeEsser = VocalDeEsser
    };

    public float[] GetMicVoiceprintBands() {
        string csv = MicVoiceprintBandsCsv;
        if (string.IsNullOrWhiteSpace(csv)) {
            return null;
        }
        string[] parts = csv.Split(',');
        int expected = Cavern.VocalChain.VocalMixDnaProfile.AnalysisBandHz.Length;
        if (parts.Length != expected) {
            return null;
        }
        float[] bands = new float[expected];
        for (int i = 0; i < expected; i++) {
            if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float val) ||
                !float.IsFinite(val)) {
                return null;
            }
            bands[i] = Math.Clamp(val, -96f, 6f);
        }
        return bands;
    }

    public bool SaveMicVoiceprintBands(float[] bands) {
        int expected = Cavern.VocalChain.VocalMixDnaProfile.AnalysisBandHz.Length;
        if (bands == null || bands.Length < expected) {
            return false;
        }
        string[] tokens = new string[expected];
        for (int i = 0; i < expected; i++) {
            if (!float.IsFinite(bands[i])) {
                return false;
            }
            tokens[i] = Math.Clamp(bands[i], -96f, 6f).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        using (BeginBatch()) {
            SetString("micVoiceprintBandsV1", string.Join(",", tokens));
            SetLong("micVoiceprintUtcV1", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        return true;
    }

    public void ClearMicVoiceprint() {
        using (BeginBatch()) {
            RemovePref("micVoiceprintBandsV1");
            RemovePref("micVoiceprintUtcV1");
        }
    }

    public List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> GetDeviceProfiles() {
        try {
            List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> list =
                System.Text.Json.JsonSerializer.Deserialize<List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding>>(DeviceProfilesJson);
            return list?.Where(b => b != null && !string.IsNullOrWhiteSpace(b.DeviceKey)).ToList() ?? [];
        } catch {
            return [];
        }
    }

    public Cavernize.Logic.Spatial.AudioDeviceProfileBinding FindDeviceProfile(string deviceKey) {
        if (string.IsNullOrWhiteSpace(deviceKey)) {
            return null;
        }
        List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> all = GetDeviceProfiles();
        for (int i = 0; i < all.Count; i++) {
            if (string.Equals(all[i].DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase)) {
                return all[i];
            }
        }
        return null;
    }

    void ScheduleDeviceProfileMirror(Action enqueueAction) {
        if (activeBatch.Value is BatchState state) {
            lock (state.Gate) {
                if (state.Depth > 0) {
                    state.DeferredPostCommitActions ??= [];
                    state.DeferredPostCommitActions.Add(enqueueAction);
                    return;
                }
            }
        }
        enqueueAction();
    }

    public void UpsertDeviceProfile(Cavernize.Logic.Spatial.AudioDeviceProfileBinding binding) {
        if (binding == null || string.IsNullOrWhiteSpace(binding.DeviceKey)) {
            return;
        }
        List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> all = GetDeviceProfiles();
        bool replaced = false;
        for (int i = 0; i < all.Count; i++) {
            if (string.Equals(all[i].DeviceKey, binding.DeviceKey, StringComparison.OrdinalIgnoreCase)) {
                all[i] = binding;
                replaced = true;
                break;
            }
        }
        if (!replaced) {
            all.Add(binding);
        }
        DeviceProfilesJson = System.Text.Json.JsonSerializer.Serialize(all);
        string bindingJson = System.Text.Json.JsonSerializer.Serialize(binding);
        string key = binding.DeviceKey;
        ScheduleDeviceProfileMirror(() => _ = EnqueueDeviceProfileSync(sqlStore => sqlStore.SaveDeviceProfileJsonAsync(key, bindingJson)));
    }

    public bool RemoveDeviceProfile(string deviceKey) {
        if (string.IsNullOrWhiteSpace(deviceKey)) {
            return false;
        }
        List<Cavernize.Logic.Spatial.AudioDeviceProfileBinding> all = GetDeviceProfiles();
        int removed = all.RemoveAll(b => string.Equals(b.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) {
            DeviceProfilesJson = System.Text.Json.JsonSerializer.Serialize(all);
            string key = deviceKey;
            ScheduleDeviceProfileMirror(() => _ = EnqueueDeviceProfileSync(sqlStore => sqlStore.DeleteDeviceProfileAsync(key)));
            return true;
        }
        return false;
    }

    static string SanitizeBundledBinaryPath(string path) {
        if (string.IsNullOrWhiteSpace(path)) {
            return "";
        }
        string norm = path.Replace('\\', '/');
        if (norm.Contains("/files/bin/", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("/cache/", StringComparison.OrdinalIgnoreCase)) {
            return "";
        }
        return path;
    }

    public List<string> GetLibraryFilterFolders() =>
        ReadStringSetPref("libraryFilterFolders", trimTrailingSlash: true)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public void SetLibraryFilterFolders(IEnumerable<string> folders) =>
        WriteStringSetPref("libraryFilterFolders", folders, trimTrailingSlash: true);

    public void AllowSmartCleanPath(string path) =>
        ModifyStringSetPref("smartCleanAllowlistPaths", path, add: true, trimTrailingSlash: false);

    public void RemoveSmartCleanAllowPath(string path) =>
        ModifyStringSetPref("smartCleanAllowlistPaths", path, add: false, trimTrailingSlash: false);

    public void ClearSmartCleanAllowlist() =>
        WriteStringSetPref("smartCleanAllowlistPaths", [], trimTrailingSlash: false);

    public void HideLibraryFolder(string folderPath) =>
        ModifyStringSetPref("smartCleanHiddenFolders", folderPath, add: true, trimTrailingSlash: true);

    public void UnhideLibraryFolder(string folderPath) =>
        ModifyStringSetPref("smartCleanHiddenFolders", folderPath, add: false, trimTrailingSlash: true);

    public void ClearHiddenLibraryFolders() =>
        WriteStringSetPref("smartCleanHiddenFolders", [], trimTrailingSlash: true);

    /// <summary>
    /// Resets Smart Clean v2 rules back to defaults (and optionally clears user allowlist/hidden-folder overrides).
    /// </summary>
    public void ResetSmartCleanToDefaults(bool clearAllowlistAndHiddenFolders = false) {
        using (BeginBatch()) {
            SetBool("libraryHideNonMusic", true);
            SetBool("smartCleanHideSystemSfx", true);
            SetBool("smartCleanHideMessengers", true);
            SetBool("smartCleanHideCameraSocialVideo", true);
            SetBool("smartCleanHideStemsAndShort", true);
            SetInt("smartCleanMinDurationSec", 25);
            if (clearAllowlistAndHiddenFolders) {
                ClearSmartCleanAllowlist();
                ClearHiddenLibraryFolders();
            }
        }
    }

    /// <summary>
    /// Resets all Library IA filters, sort order, and Smart Clean v2 settings back to defaults.
    /// </summary>
    public void ResetLibraryPreferencesToDefaults(bool clearAllowlistAndHiddenFolders = false) {
        using (BeginBatch()) {
            ResetSmartCleanToDefaults(clearAllowlistAndHiddenFolders);
            SetInt("libraryFilterMode", 0);
            SetInt("libraryMediaTypeFilter", 0);
            SetInt("librarySortMode", 0);
            SetInt("libraryFolderFilterMode", 0);
            SetString("libraryFilterFolders", "[]");
        }
    }

    static string NormalizePrefPath(string path, bool trimTrailingSlash) {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        if (trimmed.StartsWith("content://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) {
            return trimmed;
        }
        string norm = trimmed.Replace('\\', '/');
        return trimTrailingSlash && norm.Length > 1 ? norm.TrimEnd('/') : norm;
    }

    HashSet<string> ReadStringSetPref(string prefKey, bool trimTrailingSlash) {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        try {
            string json = prefs.GetString(prefKey, "[]");
            List<string> list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
            if (list != null) {
                for (int i = 0; i < list.Count; i++) {
                    string norm = NormalizePrefPath(list[i], trimTrailingSlash);
                    if (!string.IsNullOrEmpty(norm)) set.Add(norm);
                }
            }
        } catch {
            // Fall back to empty set on malformed persisted JSON
        }
        return set;
    }

    void WriteStringSetPref(string prefKey, IEnumerable<string> values, bool trimTrailingSlash) {
        List<string> clean = values?
            .Select(v => NormalizePrefPath(v, trimTrailingSlash))
            .Where(v => !string.IsNullOrEmpty(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        SetString(prefKey, System.Text.Json.JsonSerializer.Serialize(clean));
    }

    void ModifyStringSetPref(string prefKey, string path, bool add, bool trimTrailingSlash) {
        string norm = NormalizePrefPath(path, trimTrailingSlash);
        if (string.IsNullOrEmpty(norm)) return;
        HashSet<string> set = ReadStringSetPref(prefKey, trimTrailingSlash);
        bool changed = add ? set.Add(norm) : set.Remove(norm);
        if (changed) {
            WriteStringSetPref(prefKey, set, trimTrailingSlash);
        }
    }

    public Cavernize.Logic.Spatial.TransauralXtcConfig BuildTransauralXtcConfig() => new Cavernize.Logic.Spatial.TransauralXtcConfig {
        Enabled = TransauralXtcEnabled,
        Preset = (Cavern.Virtualizer.TransauralSpeakerPreset)Math.Clamp(TransauralXtcPresetIndex, 0, 4),
        Strength = TransauralXtcStrength,
        AutoBypassOnHeadphones = TransauralXtcAutoBypassHeadphones
    }.Sanitize();

    public void ApplyGlobals() {
        Listener.EnvironmentType = (Environments)Math.Clamp(EnvironmentTypeIndex, 0, 3);
        Listener.EnvironmentSize = new Vector3(
            Math.Clamp(RoomSizeX, 1f, 50f),
            Math.Clamp(RoomSizeY, 1f, 50f),
            Math.Clamp(RoomSizeZ, 1f, 50f));
        RenderTarget.HeightSqueeze = Math.Clamp(HeightSqueezePercent, 0f, 100f) * 0.01f;
        Cavern.Format.Renderers.MeridianLosslessPackingRenderer.ForcedPresentation = MlpPresentation >= 0 ? MlpPresentation : null;
        Cavern.Format.Common.CavernFormatGlobal.Pedantic = Pedantic;
        Cavern.Format.Common.CavernFormatGlobal.Unsafe = Unsafe;
        RenderingSettings.KeepTempFiles = KeepTempFiles;
        AndroidRuntimeTelemetry.SetComputeBudgetTier(AiComputeBudgetTier);
        EnforceQaMvsepBootLeaseGuard();
    }
}
