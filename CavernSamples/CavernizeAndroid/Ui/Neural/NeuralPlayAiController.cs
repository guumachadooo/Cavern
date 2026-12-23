using Android.App;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;
using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Manages Play/Sing AI mode checks and toggles, the unified AI extraction sheet,
/// pure-instrumental Sing Dock toggle, and background cache-first stem auto-binding.
/// </summary>
public sealed class NeuralPlayAiController : IDisposable {
    readonly MainUiContext ui;
    CancellationTokenSource neuralAutoBindCts;

    /// <summary>Initializes a new <see cref="NeuralPlayAiController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralPlayAiController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    NeuralTwinAndAlignmentController Twin => ui.Controllers.GetOrCreate(() => new NeuralTwinAndAlignmentController(ui));
    NeuralMvsepController Mvsep => ui.Controllers.GetOrCreate(() => new NeuralMvsepController(ui));
    NeuralVocalDnaController VocalDna => ui.Controllers.GetOrCreate(() => new NeuralVocalDnaController(ui));
    NeuralCacheInspectorController CacheInspector => ui.Controllers.GetOrCreate(() => new NeuralCacheInspectorController(ui));
    NeuralPrepController Prep => ui.Controllers.GetOrCreate(() => new NeuralPrepController(ui));

    /// <summary>Cancels any in-flight background auto-bind operation.</summary>
    public void CancelPendingAutoBind() {
        CancellationTokenSource prevAutoCts = Interlocked.Exchange(ref neuralAutoBindCts, null);
        try { prevAutoCts?.Cancel(); } catch { }
    }

    /// <summary>Returns whether the currently active track is multichannel or Dolby Atmos/TrueHD/E-AC-3.</summary>
    public bool IsActiveTrackMultichannelOrAtmos() {
        CavernizeTrack track = ui.Media.Binding.GetActiveTrack();
        if (track == null) {
            return false;
        }
        return (track.Renderer != null && (track.Renderer.HasObjects || track.Renderer.Objects.Count > 2)) ||
               (track.Reader != null && track.Reader.ChannelCount > 2) ||
               track.Codec == Codec.EnhancedAC3 ||
               track.Codec == Codec.TrueHD ||
               track.SourceCodec == Codec.TrueHD;
    }

    /// <summary>Returns whether Play-tab AI processing is active for the current track type.</summary>
    public bool IsPlayTabAiActive() {
        if (ui.Store == null) {
            return false;
        }
        if (IsActiveTrackMultichannelOrAtmos()) {
            return ui.Store.PlayTabAtmosAiEnhancementEnabled;
        }
        return ui.Store.NeuralSpatialUpmixModeIndex != (int)NeuralSpatialUpmixMode.Off;
    }

    /// <summary>Toggles Play-tab AI enhancement (Atmos-safe LGSR or stereo AI Spatial Upmix).</summary>
    public void TogglePlayTabAiProcessing() {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        if (activeTrack == null || !activeTrack.Supported || activeTrack.Codec == Codec.TrueHD) {
            Toast.MakeText(ui.Host, ui.S["NeuralPrepNoTrackToast"], ToastLength.Short).Show();
            return;
        }

        // Dolby Atmos / Multichannel path: Atmos-safe AI enhancement without ever collapsing dynamic objects
        if (IsActiveTrackMultichannelOrAtmos()) {
            bool nextOn = !ui.Store.PlayTabAtmosAiEnhancementEnabled;
            ui.Store.PlayTabAtmosAiEnhancementEnabled = nextOn;
            if (nextOn) {
                ui.Store.AtmosAwareUpmix = true;
                ui.UpmixingSettings.AtmosAware = true;
                _ = ui.PlayerEngine?.ApplyUpmixingSettingsAsync(ui.UpmixingSettings);
                if (!ui.Store.LgsrEnabled) {
                    ui.Store.LgsrEnabled = true;
                }
                if (ui.PlayerEngine != null) {
                    ui.PlayerEngine.LgsrBypassed = false;
                    ui.PlayerEngine.ApplyLgsrConfig(ui.Store.BuildLgsrConfig());
                }
                Twin.StartLosslessTwinDiscoveryAsync(activeTrack);
                Toast.MakeText(ui.Host, ui.S["PlayTabAiAtmosOnToast"], ToastLength.Short).Show();
            } else {
                if (ui.PlayerEngine != null) {
                    ui.PlayerEngine.LgsrBypassed = true;
                }
                Toast.MakeText(ui.Host, ui.S["PlayTabAiOffToast"], ToastLength.Short).Show();
            }
            ui.Settings.NeuralCache.RefreshLgsrUi(); ui.Settings.NeuralCache.RefreshNeuralAudioUi(); ui.Sound.Room3D.RefreshNeuralPrepUi();
            ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi(); ui.Music.NowPlaying.RefreshBottomActionBarVisuals();
            return;
        }

        // Stereo / Mono path: Independent AI Spatial Upmix (never requires Karaoke)
        if (ui.ShellState.isNeuralPrepRunning && ui.ShellState.activeNeuralPrepGoal == NeuralPipelineGoal.StemSeparation) {
            Prep.CancelNeuralTrackPrep(silent: false);
            return;
        }

        bool currentlyOn = ui.Store.NeuralSpatialUpmixModeIndex != (int)NeuralSpatialUpmixMode.Off;
        if (currentlyOn) {
            ui.Store.NeuralSpatialUpmixModeIndex = (int)NeuralSpatialUpmixMode.Off;
            _ = ui.PlayerEngine?.ApplyNeuralConfigAsync(ui.Store.BuildNeuralAudioConfig());
            ui.Settings.NeuralCache.RefreshNeuralAudioUi(); ui.Sound.Room3D.RefreshNeuralPrepUi();
            ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi(); ui.Music.NowPlaying.RefreshBottomActionBarVisuals();
            Toast.MakeText(ui.Host, ui.S["PlayTabAiOffToast"], ToastLength.Short).Show();
            return;
        }

        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        NeuralExecutionPlan plan = ui.NeuralOrchestrator?.BuildPlan(NeuralPipelineGoal.StemSeparation, cfg);
        bool runtimeReady = ui.NeuralRuntime != null && ui.NeuralRuntime.IsAvailable;
        bool localReady = runtimeReady && plan != null && plan.IsRunnable;
        bool cloudReady = Mvsep.CanUseMvsepCloud(cfg);
        if (!localReady && !cloudReady) {
            ShowPlayTabAiModeDialog();
            Toast.MakeText(ui.Host, ui.S["NeuralPrepNeedModelsToast"], ToastLength.Long).Show();
            return;
        }

        int targetMode = ui.Store.LastActiveNeuralSpatialUpmixModeIndex;
        ui.Store.NeuralSpatialUpmixModeIndex = targetMode;
        _ = ui.PlayerEngine?.ApplyNeuralConfigAsync(ui.Store.BuildNeuralAudioConfig());
        ui.Settings.NeuralCache.RefreshNeuralAudioUi(); ui.Sound.Room3D.RefreshNeuralPrepUi();
        ui.Sound.Room3D.RefreshSpatialChoreoClarifierUi(); ui.Music.NowPlaying.RefreshBottomActionBarVisuals();

        if (!(ui.PlayerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems ?? false)) {
            Prep.PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.StemSeparation);
        } else {
            string modeName = targetMode == (int)NeuralSpatialUpmixMode.HybridNeuralDirAc
                ? ui.S["PlayTabAiModeHybrid714"]
                : ui.S["PlayTabAiModeStems3D"];
            Toast.MakeText(ui.Host, string.Format(ui.S["PlayTabAiOnToastFmt"], modeName), ToastLength.Short).Show();
        }
    }

    /// <summary>Opens the unified AI extraction sheet for Play-tab Stem Separation.</summary>
    public void ShowPlayTabAiModeDialog() =>
        ShowUnifiedAiExtractionSheet(NeuralPipelineGoal.StemSeparation);

    /// <summary>Opens the unified AI extraction sheet for Sing-tab Spatial Karaoke.</summary>
    public void ShowKaraokeCacheInspectorDialog() =>
        ShowUnifiedAiExtractionSheet(NeuralPipelineGoal.SpatialKaraoke);

    /// <summary>
    /// W53.2 (Wave B): Context-aware unified Play &amp; Sing AI Extraction &amp; Multi-Variant Cache Sheet.
    /// Consolidates AI mode controls, Karaoke backing-vocal preference, incremental Stage-1 vocal reuse notice,
    /// multi-variant non-destructive cache switcher, and lossless storage compaction into one sheet.
    /// </summary>
    public void ShowUnifiedAiExtractionSheet(NeuralPipelineGoal contextGoal) {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        bool isKaraokeContext = contextGoal == NeuralPipelineGoal.SpatialKaraoke;
        bool isAtmos = IsActiveTrackMultichannelOrAtmos();
        LinearLayout content = new(ui.Host) { Orientation = Orientation.Vertical };

        if (isKaraokeContext) {
            Switch backingSwitch = ui.Sound.PlayerTab.AddSwitchRow(
                content,
                ui.S["KaraokePreserveBackingTitle"],
                ui.Store.KaraokePreserveBackingVocals,
                preserveBacking => {
                    ui.Store.KaraokePreserveBackingVocals = preserveBacking;
                    ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Playback | UiStateDomain.StudioExport, immediate: true);
                });
            backingSwitch.Tag = "karaokeBackingSwitch";
        } else if (isAtmos) {
            TextView desc = ui.Shell.Helpers.Label(ui.S["PlayTabAiAtmosDialogDesc"], 12.6f, OneUiTheme.TextSecondary);
            desc.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
            content.AddView(desc);

            Switch atmosSwitch = ui.Sound.PlayerTab.AddSwitchRow(
                content,
                ui.S["PlayTabAiAtmosEnhanceTitle"],
                ui.Store.PlayTabAtmosAiEnhancementEnabled,
                on => {
                    ui.Store.PlayTabAtmosAiEnhancementEnabled = on;
                    if (on) {
                        ui.Store.AtmosAwareUpmix = true;
                        ui.UpmixingSettings.AtmosAware = true;
                        _ = ui.PlayerEngine?.ApplyUpmixingSettingsAsync(ui.UpmixingSettings);
                        ui.Store.LgsrEnabled = true;
                        if (ui.PlayerEngine != null) {
                            ui.PlayerEngine.LgsrBypassed = false;
                            ui.PlayerEngine.ApplyLgsrConfig(ui.Store.BuildLgsrConfig());
                        }
                        if (ui.Media.Binding.GetActiveTrack() != null) {
                            Twin.StartLosslessTwinDiscoveryAsync(ui.Media.Binding.GetActiveTrack());
                        }
                    } else if (ui.PlayerEngine != null) {
                        ui.PlayerEngine.LgsrBypassed = true;
                    }
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Upmix | UiStateDomain.Playback, immediate: true);
                },
                helpBody: ui.S["TipSlot2CLgsr"]);
            atmosSwitch.Tag = "playTabAtmosSwitch";
        } else {
            TextView desc = ui.Shell.Helpers.Label(ui.S["PlayTabAiStereoDialogDesc"], 12.4f, OneUiTheme.TextSecondary);
            desc.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
            content.AddView(desc);

            OneUiInlineSelector modeSel = new(ui.Host, ui.S["PlayTabAiModeTitle"]);
            modeSel.SetItems(new[] {
                ui.S["PlayTabAiModeOff"],
                ui.S["PlayTabAiModeStems3D"],
                ui.S["PlayTabAiModeHybrid714"]
            }, Math.Clamp(ui.Store.NeuralSpatialUpmixModeIndex, 0, 2));
            modeSel.SelectionChanged += idx => ui.Shell.RoomSignal.SetNeuralSpatialUpmixMode(idx);
            content.AddView(ui.Shell.Helpers.WrapControlWithHelp(modeSel, ui.S["PlayTabAiModeTitle"], ui.S["TipNeuralUpmix"], bottomMarginDp: 6));

            Button pickerBtn = null;
            pickerBtn = ui.Shell.Helpers.PillButton(string.Format(ui.S["AiPickerActiveModelFmt"], ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText()), () =>
                ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog(() => {
                    if (pickerBtn != null) pickerBtn.Text = string.Format(ui.S["AiPickerActiveModelFmt"], ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText());
                }));
            pickerBtn.TextSize = 11.4f;
            pickerBtn.SetSingleLine(true); pickerBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            content.AddView(pickerBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(4) });
        }

        Dialog activeDialog = null;
        CacheInspector.AddSongAiCacheInspectorSection(
            content,
            contextGoal,
            () => activeDialog?.Dismiss());

        activeDialog = OneUiModalDialog.Show(
            ui.Host,
            isKaraokeContext ? ui.S["KaraokeCacheDialogTitle"] : ui.S["PlayTabAiDialogTitle"],
            null,
            customContent: content,
            icon: isKaraokeContext ? OneUiIconType.Microphone : OneUiIconType.Sparkles,
            iconBadgeColor: isKaraokeContext ? OneUiTheme.Primary : OneUiTheme.IconSliderMedia,
            positiveText: ui.S["OpenAiSettingsBtn"],
            onPositive: () => ui.Settings.HubNav.JumpToSettingsCategory(2),
            negativeText: ui.S["CloseBtn"],
            onHelp: CacheInspector.ShowPlayTabSpatialHierarchyHelpDialog,
            helpContentDesc: ui.S["PlayTabSpatialGuideTitle"]);
    }

    /// <summary>Toggles pure instrumental mode via zero-alloc DSP update without triggering ONNX extraction.</summary>
    public void TogglePureInstrumentalMode(bool fromSingDock = false) {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        bool nextPreserveBacking = !ui.Store.KaraokePreserveBackingVocals;
        ui.Store.KaraokePreserveBackingVocals = nextPreserveBacking;
        if (!nextPreserveBacking && !ui.Store.SpatialKaraokeEnabled && fromSingDock) {
            // Turning on Pure Instrumental from Sing Dock smoothly engages karaoke attenuation
            ui.Store.SpatialKaraokeEnabled = true;
            if (ui.Store.KaraokeVocalLevel >= 0.99f) {
                ui.Store.KaraokeVocalLevel = 0.0f;
            }
        }
        // Apply instantly via zero-alloc DSP update (NEVER auto-spawn a heavy 2.3 GB ONNX separation pass on toggle,
        // which caused overlapping native allocations and Android LMKD LOW_MEMORY kills). Users can explicitly
        // re-extract with updated settings via the Play / Karaoke Cache Status & Diff panel.
        ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
        ui.Music.LyricsSing.RefreshLyricsSingDockUi();
        ui.Export.ConverterTab.RefreshStudioW12ContextUi();

        string toastText = nextPreserveBacking
            ? ui.S["KaraokeBackingKeptToast"]
            : ui.S["KaraokePureInstrumentalToast"];
        Toast.MakeText(ui.Host, toastText, ToastLength.Short).Show();
    }

    /// <summary>Asynchronously auto-binds cached neural stems and Vocal DNA for <paramref name="activeTrack"/>.</summary>
    public void TryAutoBindCachedNeuralStemsAsync(CavernizeTrack activeTrack, int startupDelayMs = 0) {
        if (ui.ShellState.uiDestroyed || activeTrack == null || ui.NeuralOrchestrator == null || ui.NeuralTrackCache == null || ui.PlayerEngine == null) {
            return;
        }
        string sourceKey = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        if (string.IsNullOrEmpty(sourceKey)) {
            return;
        }
        int gen = ui.ShellState.neuralPrepGeneration;
        CancellationTokenSource myAutoCts = new();
        CancellationTokenSource prevAutoCts = Interlocked.Exchange(ref neuralAutoBindCts, myAutoCts);
        try { prevAutoCts?.Cancel(); } catch { }
        CancellationToken autoCt = myAutoCts.Token;
        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        int sr = activeTrack.SampleRate >= 8000 ? activeTrack.SampleRate : 48000;
        string summaryTitle = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileNameWithoutExtension(sourceKey);
        string summaryArtist = (ui.ShellState.currentMediaMeta?.Artist ?? "").Trim();
        bool cloudEnabled = Mvsep.CanUseMvsepCloud(cfg);
        string cloudSpatialSig = cloudEnabled
            ? NeuralMvsepController.BuildMvsepPlanSignature(Mvsep.ResolveMvsepPresetForGoal(NeuralPipelineGoal.StemSeparation, cfg), cfg)
            : null;
        string cloudKaraSig = cloudEnabled
            ? NeuralMvsepController.BuildMvsepPlanSignature(Mvsep.ResolveMvsepPresetForGoal(NeuralPipelineGoal.SpatialKaraoke, cfg), cfg)
            : null;

        _ = Task.Run(async () => {
            try {
                try { Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background); } catch { }
                if (startupDelayMs > 0) {
                    await Task.Delay(startupDelayMs, autoCt).ConfigureAwait(false);
                }
                autoCt.ThrowIfCancellationRequested();
                if (ui.ShellState.uiDestroyed || gen != ui.ShellState.neuralPrepGeneration || !File.Exists(sourceKey)) {
                    return;
                }
                if (ui.NeuralTrackCache is NeuralTrackCacheService diskCache &&
                    (!Directory.Exists(diskCache.CacheDirectoryPath) ||
                     !Directory.EnumerateFiles(diskCache.CacheDirectoryPath, "*.ntc").Any())) {
                    return;
                }
                FileInfo fi = new(sourceKey);
                NeuralSeparatedTrack spatialUpmixTrack = null;
                NeuralSeparatedTrack karaokeTrack = null;
                NeuralSeparatedTrack dnaTrack = null;
                string loadedSpatialKey = null;
                string loadedKaraokeKey = null;

                // W48 + BUG-TB1: Cache-first auto-bind with single-load deduplication (never decode same .ntc twice into LOH)
                NeuralExecutionPlan spatialPlan = ui.NeuralOrchestrator.BuildPlan(NeuralPipelineGoal.StemSeparation, cfg);
                if (cloudEnabled && !string.IsNullOrEmpty(cloudSpatialSig)) {
                    string cloudSpatialKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        sourceKey, fi.Length, fi.LastWriteTimeUtc.Ticks, sr, cloudSpatialSig);
                    if (ui.NeuralTrackCache.TryLoad(cloudSpatialKey, out NeuralSeparatedTrack cachedCloudSpatial, autoCt)) {
                        spatialUpmixTrack = cachedCloudSpatial;
                        loadedSpatialKey = cloudSpatialKey;
                    }
                }
                if (spatialUpmixTrack == null && spatialPlan.IsRunnable) {
                    string cacheKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        sourceKey, fi.Length, fi.LastWriteTimeUtc.Ticks, sr, spatialPlan.PlanSignature);
                    if (ui.NeuralTrackCache.TryLoad(cacheKey, out NeuralSeparatedTrack cachedSpatial, autoCt)) {
                        spatialUpmixTrack = cachedSpatial;
                        loadedSpatialKey = cacheKey;
                    }
                }
                if (spatialUpmixTrack == null) {
                    IReadOnlyList<NeuralTrackCacheEntryInfo> spEntries =
                        ui.NeuralTrackCache.FindEntriesForTrack(sourceKey, summaryTitle, summaryArtist, NeuralPipelineGoal.StemSeparation);
                    if (spEntries != null && spEntries.Count > 0) {
                        string bestSpKey = spEntries[0].CacheKey;
                        if (ui.NeuralTrackCache.TryLoad(bestSpKey, out NeuralSeparatedTrack fallbackSpatial, autoCt)) {
                            spatialUpmixTrack = fallbackSpatial;
                            loadedSpatialKey = bestSpKey;
                        }
                    }
                }

                autoCt.ThrowIfCancellationRequested();
                NeuralExecutionPlan karaokePlan = ui.NeuralOrchestrator.BuildPlan(NeuralPipelineGoal.SpatialKaraoke, cfg);
                if (cloudEnabled && !string.IsNullOrEmpty(cloudKaraSig)) {
                    string cloudKaraKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        sourceKey, fi.Length, fi.LastWriteTimeUtc.Ticks, sr, cloudKaraSig);
                    if (!string.Equals(cloudKaraKey, loadedSpatialKey, StringComparison.OrdinalIgnoreCase) &&
                        ui.NeuralTrackCache.TryLoad(cloudKaraKey, out NeuralSeparatedTrack cachedCloudKara, autoCt)) {
                        karaokeTrack = cachedCloudKara;
                        loadedKaraokeKey = cloudKaraKey;
                    }
                }
                if (karaokeTrack == null && karaokePlan.IsRunnable) {
                    string cacheKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        sourceKey, fi.Length, fi.LastWriteTimeUtc.Ticks, sr, karaokePlan.PlanSignature);
                    if (!string.Equals(cacheKey, loadedSpatialKey, StringComparison.OrdinalIgnoreCase) &&
                        ui.NeuralTrackCache.TryLoad(cacheKey, out NeuralSeparatedTrack cachedKaraoke, autoCt)) {
                        karaokeTrack = cachedKaraoke;
                        loadedKaraokeKey = cacheKey;
                    }
                }
                if (karaokeTrack == null) {
                    IReadOnlyList<NeuralTrackCacheEntryInfo> krEntries =
                        ui.NeuralTrackCache.FindEntriesForTrack(sourceKey, summaryTitle, summaryArtist, NeuralPipelineGoal.SpatialKaraoke);
                    if (krEntries != null && krEntries.Count > 0) {
                        string bestKrKey = krEntries[0].CacheKey;
                        bool spatialAlreadyHasVocals = spatialUpmixTrack != null &&
                            (spatialUpmixTrack.MonoLeadVocalRef != null ||
                             spatialUpmixTrack.FindStem("lead_vocal") != null ||
                             spatialUpmixTrack.FindStem("vocals") != null);
                        // Reuse in-memory spatialUpmixTrack whenever top karaoke entry IS the same bundle (or shares CacheKey)
                        if (!string.Equals(bestKrKey, loadedSpatialKey, StringComparison.OrdinalIgnoreCase) &&
                            (!spatialAlreadyHasVocals || krEntries[0].StemCount <= 4)) {
                            if (ui.NeuralTrackCache.TryLoad(bestKrKey, out NeuralSeparatedTrack fallbackKaraoke, autoCt)) {
                                karaokeTrack = fallbackKaraoke;
                                loadedKaraokeKey = bestKrKey;
                            }
                        }
                    }
                }

                // Also check dedicated Slot 7A VocalMixDna cache (skip if already loaded above)
                NeuralExecutionPlan dnaPlan = ui.NeuralOrchestrator.BuildPlan(NeuralPipelineGoal.VocalMixDna, cfg);
                if (dnaPlan.IsRunnable) {
                    string dnaCacheKey = NeuralPipelineOrchestrator.ComputeTrackCacheKey(
                        sourceKey, fi.Length, fi.LastWriteTimeUtc.Ticks, sr, dnaPlan.PlanSignature);
                    if (!string.Equals(dnaCacheKey, loadedSpatialKey, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(dnaCacheKey, loadedKaraokeKey, StringComparison.OrdinalIgnoreCase) &&
                        ui.NeuralTrackCache.TryLoad(dnaCacheKey, out NeuralSeparatedTrack cachedDnaTrack, autoCt)) {
                        dnaTrack = cachedDnaTrack;
                    }
                }

                // B3: GCC-PHAT cross-variant alignment for cached FLAC <-> Atmos stems on cold start or variant load.
                // Never applies an unaligned cross-variant karaoke stem at offset 0; rejects incompatible studio masters cleanly.
                NeuralSeparatedTrack crossRef = karaokeTrack ?? spatialUpmixTrack;
                if (crossRef != null &&
                    !Twin.EnsureCrossVariantAlignmentForCachedTrack(activeTrack, sourceKey, summaryTitle, sr, ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null, crossRef, autoCt)) {
                    karaokeTrack = null;
                }

                NeuralSeparatedTrack dnaSource = dnaTrack ?? karaokeTrack ?? spatialUpmixTrack;
                VocalMixDnaProfile extractedDna = dnaSource != null
                    ? VocalMixMatchStageProcessor.ExtractSongVocalDna(dnaSource, summaryTitle)
                    : null;
                if (extractedDna != null && extractedDna.IsExtractedFromSong) {
                    VocalDna.SaveCachedSongVocalDna(activeTrack, extractedDna);
                }

                autoCt.ThrowIfCancellationRequested();
                if (spatialUpmixTrack != null || karaokeTrack != null || extractedDna != null) {
                    if (spatialUpmixTrack != null && !ui.ShellState.uiDestroyed && gen == ui.ShellState.neuralPrepGeneration && ui.Media.Binding.GetActiveTrack() == activeTrack) {
                        await ui.PlayerEngine.BindSpatialUpmixTrackAsync(spatialUpmixTrack, autoCt).ConfigureAwait(false);
                    }
                    if (karaokeTrack != null && !ui.ShellState.uiDestroyed && gen == ui.ShellState.neuralPrepGeneration && ui.Media.Binding.GetActiveTrack() == activeTrack) {
                        ui.PlayerEngine.BindKaraokeReferenceTrack(karaokeTrack);
                    }
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive || gen != ui.ShellState.neuralPrepGeneration || ui.Media.Binding.GetActiveTrack() != activeTrack) return;
                        Twin.SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                        VocalDna.ApplyExtractedSongDnaOnUiThread(extractedDna);
                        ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Playback | UiStateDomain.Upmix, immediate: true);
                    });
                }
            } catch (System.OperationCanceledException) {
                // Superseded by newer track load
            } catch (Exception ex) {
                AppLogger.Warn($"W18/W19.b/W48 TryAutoBindCachedNeuralStemsAsync: {ex.Message}");
            } finally {
                try { myAutoCts.Dispose(); } catch { }
            }
        });
    }

    /// <inheritdoc />
    public void Dispose() {
        CancelPendingAutoBind();
    }
}
