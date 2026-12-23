using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Neural;
using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Builds Studio Export options, metadata packages, <see cref="StudioBatchExportJob"/> instances,
/// neural readiness checks, and byte-size estimates for preflight storage validation.
/// </summary>
public sealed class StudioExportJobBuilder {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="StudioExportJobBuilder"/> bound to <paramref name="ui"/>.</summary>
    public StudioExportJobBuilder(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    StudioExportController ExportCtrl => ui.Controllers.GetOrCreate(() => new StudioExportController(ui));
    AndroidStrings S => ui.S;

    /// <summary>Resolves the active FFmpeg binary path from installed services or runner fallback.</summary>
    public string ResolveExportFfmpegPath() {
        string resolved = FFmpegInstallerService.ResolveExistingFFmpegPath(ui.Activity, ui.Store);
        if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved)) {
            return resolved;
        }
        string loc = ui.Ffmpeg?.Location;
        return !string.IsNullOrEmpty(loc) && File.Exists(loc) ? loc : string.Empty;
    }

    /// <summary>Returns the currently selected public export folder destination.</summary>
    public ExportStorageDestination GetSelectedExportDestination() =>
        (ui.Store?.StudioExportFolderIndex ?? 0) == 1
            ? ExportStorageDestination.DownloadsCavernize
            : ExportStorageDestination.MusicCavernize;

    /// <summary>Returns the currently selected Studio Dynamic Atmos Object Choreography mode.</summary>
    public SpatialChoreoMode GetSelectedStudioDynamicChoreoMode() =>
        (SpatialChoreoMode)Math.Clamp(ui.Store?.StudioDynamicChoreoModeIndex ?? 0, 0, 4);

    /// <summary>Returns the localized label for <paramref name="mode"/>.</summary>
    public string GetStudioDynamicChoreoLabel(SpatialChoreoMode mode) => mode switch {
        SpatialChoreoMode.Subtle => S["SpatialChoreoSubtle"],
        SpatialChoreoMode.Musical => S["SpatialChoreoMusical"],
        SpatialChoreoMode.Cinematic => S["SpatialChoreoCinematic"],
        SpatialChoreoMode.Orbit => S["SpatialChoreoOrbit"],
        _ => S["SpatialChoreoOff"]
    };

    /// <summary>Resolves or builds the <see cref="SpatialChoreoTrack"/> matching the selected export choreography mode.</summary>
    public SpatialChoreoTrack ResolveActiveChoreoTrackForExport(bool buildIfMissing = false) {
        SpatialChoreoMode mode = GetSelectedStudioDynamicChoreoMode();
        if (mode == SpatialChoreoMode.Off) {
            return null;
        }
        SpatialChoreoTrack existing = ui.PlayerEngine?.SceneHub?.ActiveChoreoTrack;
        if (existing != null && existing.Mode == mode) {
            return existing;
        }
        NeuralSeparatedTrack sep = ui.PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack;
        if (sep?.Stems == null || sep.Stems.Count == 0 || sep.IsProgressiveStreaming) {
            return null;
        }
        if (ui.NeuralTrackCache != null && ui.NeuralTrackCache.TryGetAttachedChoreoTrack(sep, out SpatialChoreoTrack cached) &&
            cached != null && cached.Mode == mode) {
            return cached;
        }
        if (!buildIfMissing) {
            return null;
        }
        MediaArtworkMetadata meta = ui.ShellState.currentMediaMeta;
        LyricMoodDigest[] moodDigests = meta?.Lyrics != null
            ? LyricsService.ExtractMoodDigest(meta.Lyrics)
            : null;
        int sr = sep.SampleRate >= 8000 ? sep.SampleRate : (ui.PlayerEngine?.OutputSampleRate >= 8000 ? ui.PlayerEngine.OutputSampleRate : 48000);
        SpatialChoreoTrack built = NeuralStemSpatializer.BuildAndSetChoreoTrack(sep.Stems, sr, mode, moodDigests);
        if (built != null) {
            ui.NeuralTrackCache?.AttachChoreoTrack(sep, built);
        }
        return built;
    }

    /// <summary>Collects tags, cover artwork, and lyrics into an <see cref="ExportMetadataPackage"/> for <paramref name="active"/>.</summary>
    public ExportMetadataPackage BuildExportMetadataPackageForActiveTrack(CavernizeTrack active) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        MediaArtworkMetadata meta = ui.ShellState.currentMediaMeta;
        string sourcePath = meta?.SourceMediaPath ?? host.LoadedFile?.Path ?? active?.OriginalSourcePath ?? active?.Path ?? "";
        ParsedAudioTags fileTags = !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath)
            ? AudioTagReader.TryReadTags(sourcePath)
            : null;

        string title = !string.IsNullOrWhiteSpace(meta?.Title) ? meta.Title : fileTags?.Title;
        string artist = !string.IsNullOrWhiteSpace(meta?.Artist) ? meta.Artist : fileTags?.Artist;
        string albumArtist = !string.IsNullOrWhiteSpace(meta?.AlbumArtist) ? meta.AlbumArtist : fileTags?.AlbumArtist;
        string album = !string.IsNullOrWhiteSpace(meta?.Album) ? meta.Album : fileTags?.Album;
        int trackNum = meta != null && meta.TrackNumber > 0 ? meta.TrackNumber : (fileTags?.TrackNumber ?? 0);
        int trackTotal = meta != null && meta.TrackTotal > 0 ? meta.TrackTotal : (fileTags?.TrackTotal ?? 0);
        int discNum = meta != null && meta.DiscNumber > 0 ? meta.DiscNumber : (fileTags?.DiscNumber ?? 0);
        string year = !string.IsNullOrWhiteSpace(meta?.Year) ? meta.Year : fileTags?.Year;
        string genre = !string.IsNullOrWhiteSpace(meta?.Genre) ? meta.Genre : fileTags?.Genre;
        string comment = !string.IsNullOrWhiteSpace(meta?.Comment) ? meta.Comment : fileTags?.Comment;

        if (string.IsNullOrWhiteSpace(title)) {
            string fallbackStem = Path.GetFileNameWithoutExtension(sourcePath);
            title = ExportFileNameFormatter.BuildCleanTitleStem(null, fallbackStem);
        }

        bool embedCover = store?.StudioExportEmbedCoverArt ?? true;
        byte[] coverBytes = null;
        int coverW = 0;
        int coverH = 0;
        if (embedCover) {
            coverBytes = MediaMetadataHelper.TryExtractCoverArtJpegBytes(
                ui.Activity,
                meta,
                ui.ShellState.currentMediaUri,
                sourcePath,
                out coverW,
                out coverH);
        }

        bool embedLyrics = store?.StudioExportEmbedLyrics ?? true;
        string syncedLrc = "";
        string plainLyrics = "";
        if (embedLyrics && meta?.Lyrics != null && meta.Lyrics.HasLyrics) {
            string serialized = LyricsService.SerializeToLrc(meta.Lyrics);
            if (!string.IsNullOrWhiteSpace(serialized)) {
                if (meta.Lyrics.IsSynced) {
                    syncedLrc = serialized;
                } else {
                    plainLyrics = serialized;
                }
            }
        }

        return new ExportMetadataPackage {
            Title = title ?? "",
            Artist = artist ?? "",
            AlbumArtist = albumArtist ?? "",
            Album = album ?? "",
            TrackNumber = trackNum,
            TrackTotal = trackTotal,
            DiscNumber = discNum,
            Year = year ?? "",
            Genre = genre ?? "",
            Comment = comment ?? "",
            Encoder = "Cavernize",
            EmbedCoverArt = embedCover && coverBytes != null && coverBytes.Length > 0,
            CoverArtBytes = coverBytes,
            CoverArtMimeType = "image/jpeg",
            CoverArtWidth = coverW,
            CoverArtHeight = coverH,
            EmbedLyrics = embedLyrics && (!string.IsNullOrWhiteSpace(syncedLrc) || !string.IsNullOrWhiteSpace(plainLyrics)),
            SyncedLyricsLrc = syncedLrc,
            PlainLyrics = plainLyrics
        };
    }

    /// <summary>Builds a snapshot of the active composable Studio Export options.</summary>
    public StudioComposableExportOptions BuildCurrentComposableOptions(bool buildChoreoIfMissing = false) {
        AppSettingsStore store = ui.Store;
        int fmtIdx = Math.Clamp(ExportCtrl.BaseFormatSelector?.SelectedIndex ?? store?.StudioBaseFormatIndex ?? 0, 0, 4);
        StudioCompressionTier tier = (StudioCompressionTier)Math.Clamp(store?.StudioCompressionTierIndex ?? 0, 0, 2);
        SpatialChoreoMode dynamicMode = GetSelectedStudioDynamicChoreoMode();
        MediaArtworkMetadata meta = ui.ShellState.currentMediaMeta;
        LyricMoodDigest[] moodDigests = dynamicMode != SpatialChoreoMode.Off && meta?.Lyrics != null
            ? LyricsService.ExtractMoodDigest(meta.Lyrics)
            : null;
        PerformanceRecordingTake take = ui.PlayerEngine?.LiveMicBridge?.LatestRecordedTake;
        bool includePerf = store?.StudioOptPerformance ?? false;
        return new StudioComposableExportOptions {
            BaseFormat = (StudioBaseOutputFormat)fmtIdx,
            CompressionTier = tier,
            DynamicChoreoMode = dynamicMode,
            LyricMoodDigests = moodDigests,
            FfmpegExecutablePath = ResolveExportFfmpegPath(),
            ChoreoTrack = ResolveActiveChoreoTrackForExport(buildChoreoIfMissing),
            OnSigpipeShield = () => { NativeProAudioBridge.InstallSigpipeShield(); },
            EnableAiSpatialUpmix = store?.StudioOptAiUpmix ?? false,
            EnableKaraokeInstrumental = store?.StudioOptKaraoke ?? false,
            IncludeRecordedPerformance = includePerf,
            EnableLosslessTwinRestoration = store?.StudioOptLosslessTwin ?? false,
            ApplyPersonalizedHeadphonePost = store?.StudioOptPersonalizedHeadphone ?? true,
            RecordedPerformanceStartTrackSample = includePerf ? (take?.StartTrackSample ?? 0L) : 0L,
            RecordedPerformanceSampleRate = includePerf ? (take?.SampleRate ?? 48000) : 48000
        };
    }

    /// <summary>Returns the localized display label for <paramref name="fmt"/>.</summary>
    public string GetStudioBaseFormatLabel(StudioBaseOutputFormat fmt) => fmt switch {
        StudioBaseOutputFormat.Headphone3D => S["StudioFmtHeadphone3D"],
        StudioBaseOutputFormat.Cinema714 => S["StudioFmtCinema714"],
        StudioBaseOutputFormat.DolbyAtmosAdm => S["StudioFmtAtmosMaster"],
        StudioBaseOutputFormat.EclipsaIamf => S["StudioFmtEclipsa3D"],
        StudioBaseOutputFormat.Ambisonics360 => S["StudioFmtSpatial360"],
        _ => fmt.ToString()
    };

    /// <summary>Returns the localized description for <paramref name="fmt"/>.</summary>
    public string GetStudioBaseFormatDescription(StudioBaseOutputFormat fmt) => fmt switch {
        StudioBaseOutputFormat.Headphone3D => S["StudioFmtHeadphone3DDesc"],
        StudioBaseOutputFormat.Cinema714 => S["StudioFmtCinema714Desc"],
        StudioBaseOutputFormat.DolbyAtmosAdm => S["StudioFmtAtmosMasterDesc"],
        StudioBaseOutputFormat.EclipsaIamf => S["StudioFmtEclipsa3DDesc"],
        StudioBaseOutputFormat.Ambisonics360 => S["StudioFmtSpatial360Desc"],
        _ => ""
    };

    /// <summary>Checks whether ONNX runtime and required neural models are ready for <paramref name="opts"/>.</summary>
    public bool IsComposableExportNeuralReady(StudioComposableExportOptions opts, out bool runtimeInstalled) {
        MainActivity host = ui.Host;
        ui.Settings.HubNav.EnsureOnnxModelCacheWarmedHook();
        runtimeInstalled = OnnxRuntimeInstallerService.IsRuntimeInstalledCached(ui.Activity);
        if (opts == null) {
            return runtimeInstalled;
        }
        bool needsNeural = (opts.EnableAiSpatialUpmix && !ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()) ||
                           opts.EnableKaraokeInstrumental ||
                           opts.EnableLosslessTwinRestoration;
        if (!needsNeural) {
            return true;
        }
        if (!runtimeInstalled || ui.NeuralOrchestrator == null) {
            return false;
        }
        OnnxRuntimeInstallerService.OnnxModelCatalogSnapshot catalogSnap =
            OnnxRuntimeInstallerService.GetCachedCatalogSnapshot(ui.Activity);
        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        if (opts.EnableAiSpatialUpmix && !ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()) {
            return ui.NeuralOrchestrator.BuildPreviewPlan(
                NeuralPipelineGoal.StemSeparation,
                cfg,
                catalogSnap.InstalledModels,
                catalogSnap.InstalledModelPaths).IsRunnable;
        }
        if (opts.EnableKaraokeInstrumental) {
            return ui.NeuralOrchestrator.BuildPreviewPlan(
                       NeuralPipelineGoal.SpatialKaraoke,
                       cfg,
                       catalogSnap.InstalledModels,
                       catalogSnap.InstalledModelPaths).IsRunnable ||
                   ui.NeuralOrchestrator.BuildPreviewPlan(
                       NeuralPipelineGoal.StemSeparation,
                       cfg,
                       catalogSnap.InstalledModels,
                       catalogSnap.InstalledModelPaths).IsRunnable;
        }
        return true;
    }

    /// <summary>Constructs a fully configured <see cref="StudioBatchExportJob"/> from composable export options.</summary>
    public StudioBatchExportJob BuildComposableExportJob(
        StudioComposableExportOptions opts,
        string dir,
        string fallbackSourceName,
        ExportMetadataPackage metadata = null) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        string ext = StudioBatchExporter.GetEffectiveOutputExtension(opts.BaseFormat, opts.CompressionTier, true);
        string cleanFileName = ExportFileNameFormatter.FormatStudioFileName(
            metadata,
            fallbackSourceName,
            opts.BaseFormat,
            opts.CompressionTier,
            opts.EnableAiSpatialUpmix,
            opts.EnableKaraokeInstrumental,
            !(store?.KaraokePreserveBackingVocals ?? true),
            opts.IncludeRecordedPerformance,
            opts.EnableLosslessTwinRestoration,
            opts.DynamicChoreoMode,
            ext);
        string outPath = ExportFileNameFormatter.ResolveUniqueOutputPath(dir, cleanFileName);

        PerformanceRecordingTake take = ui.PlayerEngine?.LiveMicBridge?.LatestRecordedTake;
        ExportMetadataPackage clonedMeta = metadata?.Clone();
        opts.Metadata = clonedMeta;
        return new StudioBatchExportJob {
            TrackName = !string.IsNullOrWhiteSpace(clonedMeta?.Title) ? clonedMeta.Title : fallbackSourceName,
            Preset = opts.BaseFormat switch {
                StudioBaseOutputFormat.EclipsaIamf => StudioExportPreset.EclipsaAudioIamf,
                StudioBaseOutputFormat.Ambisonics360 => StudioExportPreset.AmbisonicsHoa3rdOrder,
                StudioBaseOutputFormat.DolbyAtmosAdm => StudioExportPreset.AdmBwfItuBs2076,
                StudioBaseOutputFormat.Cinema714 => StudioExportPreset.HybridNeuralDirAc714,
                _ => StudioExportPreset.PersonalizedLosslessBinaural
            },
            ComposableOptions = opts,
            CompressionTier = opts.CompressionTier,
            DynamicChoreoMode = opts.DynamicChoreoMode,
            LyricMoodDigests = opts.LyricMoodDigests,
            Metadata = clonedMeta,
            FfmpegExecutablePath = opts.FfmpegExecutablePath ?? ResolveExportFfmpegPath(),
            ChoreoTrack = opts.ChoreoTrack,
            OnSigpipeShield = opts.OnSigpipeShield ?? (() => { NativeProAudioBridge.InstallSigpipeShield(); }),
            OutputPath = outPath,
            BitDepth = store.Force24Bit ? BitDepth.Int24 : BitDepth.Int16,
            TruePeakCeilingDbtp = store.ResolveTruePeakCeilingDbtp(),
            KaraokeVocalLevel = Math.Clamp(store.KaraokeVocalLevel, 0f, 1f),
            PreserveBackingVocals = store.KaraokePreserveBackingVocals,
            VocalDnaProfile = ui.PlayerEngine?.VocalMixMatchStage?.ActiveDna,
            LiveMicMonoCapture = opts.IncludeRecordedPerformance ? take?.MonoPcm : null,
            LosslessTwinProvider = ui.ShellState.activeLosslessTwin ?? ui.PlayerEngine?.SceneHub?.ActiveLosslessReference,
            NeuralRuntime = ui.NeuralRuntime,
            NeuralOrchestrator = ui.NeuralOrchestrator,
            NeuralConfig = store.BuildNeuralAudioConfig(),
            LgsrConfig = store.BuildLgsrConfig(),
            PostProcessingStages = ui.PlayerEngine?.SceneHub?.PostProcessingStages,
            OnSeparatedTrackReady = separated => {
                if (separated != null) {
                    ui.PlayerEngine?.BindSeparatedNeuralTrack(separated);
                    ui.RunOnUiThreadSafe(() => {
                        ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                        ui.Settings.NeuralCache.RefreshNeuralAudioUi();
                        ui.Sound.Room3D.RefreshNeuralPrepUi();
                    });
                }
            },
            HoaOrder = 3
        };
    }

    /// <summary>Estimates required temporary and final storage bytes for <paramref name="opts"/>.</summary>
    public long EstimateStudioExportBytes(CavernizeTrack active, StudioComposableExportOptions opts) {
        opts ??= new StudioComposableExportOptions();
        int sr = active != null && active.SampleRate > 0 ? active.SampleRate : 48000;
        double durSec = active != null && active.Length > 0 && sr > 0
            ? active.Length / (double)sr
            : Math.Max(30.0, ui.PlayerEngine?.TotalSeconds ?? 180.0);
        int channels = opts.BaseFormat switch {
            StudioBaseOutputFormat.Headphone3D => 2,
            StudioBaseOutputFormat.Cinema714 => 12,
            StudioBaseOutputFormat.DolbyAtmosAdm => Math.Max(12, active?.Renderer?.Objects?.Count ?? 12),
            StudioBaseOutputFormat.EclipsaIamf => 16,
            StudioBaseOutputFormat.Ambisonics360 => 16,
            _ => 2
        };
        int bytesPerSample = (ui.Store?.Force24Bit ?? false) ? 3 : 2;
        double bytesPerSec = opts.CompressionTier switch {
            StudioCompressionTier.PortableLossy => 96000.0,
            StudioCompressionTier.LosslessCompressed => sr * channels * bytesPerSample * 0.65,
            _ => sr * channels * bytesPerSample
        };

        double baseOutputBytes = durSec * bytesPerSec;
        double pcmTrackBytes = durSec * sr * channels * bytesPerSample;
        double intermediateBytes = 0.0;

        // Multi-pass transcode / FFmpeg staging / MediaStore pending copy headroom
        if (opts.CompressionTier != StudioCompressionTier.MasterPcm ||
            opts.BaseFormat == StudioBaseOutputFormat.EclipsaIamf ||
            opts.BaseFormat == StudioBaseOutputFormat.DolbyAtmosAdm) {
            intermediateBytes += Math.Max(baseOutputBytes, pcmTrackBytes * 0.5);
        }

        // Neural stem separation + Slot 7B CNTC cache + stereo stem working buffers
        if (opts.EnableAiSpatialUpmix || opts.EnableKaraokeInstrumental || opts.DynamicChoreoMode != SpatialChoreoMode.Off) {
            intermediateBytes += durSec * sr * 4.0 * 4.0;
        }

        // Lossless Twin (EM-MWF) temporary hybrid spatial master intermediate WAV
        if (opts.EnableLosslessTwinRestoration) {
            intermediateBytes += durSec * sr * 12.0 * bytesPerSample;
        }

        // Recorded live vocal performance mix intermediate
        if (opts.IncludeRecordedPerformance) {
            intermediateBytes += durSec * sr * 2.0 * bytesPerSample;
        }

        double totalEstimated = baseOutputBytes * 1.15 + intermediateBytes;
        return Math.Max(4L * 1024L * 1024L, (long)Math.Ceiling(totalEstimated));
    }
}
