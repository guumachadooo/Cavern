using System.Numerics;

using Android.Content;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Utilities;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.External;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Platform;

namespace CavernizeAndroid.Services;

/// <summary>
/// Persists all Cavernize settings to Android SharedPreferences and applies them to <see cref="Listener"/> and <see cref="RenderingSettings"/>.
/// </summary>
public sealed partial class AppSettingsStore {
    const string PrefsName = "cavernize_prefs";
    readonly ISharedPreferences prefs;

    public int RenderTargetIndex {
        get => prefs.GetInt("renderTarget", RenderTarget.Targets.Length - 1); // Default: Headphone Virtualizer
        set => SetInt("renderTarget", value);
    }

    public int ExportFormatIndex {
        get => prefs.GetInt("exportFormat", 4); // Default: PCM_LE
        set => SetInt("exportFormat", value);
    }

    public string LanguageCode {
        get => prefs.GetString("language", "");
        set {
            SetString("language", value ?? "");
            CavernizeAndroid.Language.AndroidStrings.SyncCultureOverride(value ?? "");
        }
    }

    // Upmixing
    public bool MatrixUpmixing {
        get => prefs.GetBoolean("matrixUpmix", false);
        set => SetBool("matrixUpmix", value);
    }

    public bool CavernizeUpmix {
        get => prefs.GetBoolean("cavernizeUpmix", false);
        set => SetBool("cavernizeUpmix", value);
    }

    public float UpmixEffect {
        get => prefs.GetFloat("upmixEffect", 0.75f);
        set => SetFloat("upmixEffect", value);
    }

    public float UpmixSmoothness {
        get => prefs.GetFloat("upmixSmooth", 0.80f);
        set => SetFloat("upmixSmooth", value);
    }

    /// <summary>
    /// Phase-coherent 1024-pt STFT Direct/Ambient (DirAC) decomposition is always enabled whenever spatial upmixing is active.
    /// </summary>
    public bool ParametricStftUpmix {
        get => true;
        set { }
    }

    public bool AtmosAwareUpmix {
        get => prefs.GetBoolean("atmosAwareUpmix", true);
        set => SetBool("atmosAwareUpmix", value);
    }

    // Player & Virtualization
    public bool HeadphoneVirtualizer {
        get => prefs.GetBoolean("headphoneVirt", true);
        set => SetBool("headphoneVirt", value);
    }

    /// <summary>
    /// Legacy synthetic moving-average Distancer filter is permanently disabled; real binaural distance is
    /// controlled via laboratory-measured near/mid/far-field HRIR profiles.
    /// </summary>
    public bool DistanceSimulation {
        get => false;
        set { }
    }

    /// <summary>
    /// Converts all anechoic HRIR profiles to mathematically exact Minimum-Phase + measured ITD (zero EQ alteration).
    /// Automatically bypassed on studio BRIR profiles to preserve room reflections.
    /// </summary>
    public bool MinimumPhaseHrir {
        get => prefs.GetBoolean("minPhaseHrir", false);
        set => SetBool("minPhaseHrir", value);
    }

    public int VolumeRolloffIndex {
        get => prefs.GetInt("volumeRolloff", (int)Rolloffs.Disabled);
        set => SetInt("volumeRolloff", value);
    }

    public float PlayerVolume {
        get => prefs.GetFloat("playerVol", 1.0f);
        set => SetFloat("playerVol", value);
    }

    public float LfeVolume {
        get => prefs.GetFloat("lfeVol", 1.0f);
        set => SetFloat("lfeVol", value);
    }

    // Rendering Settings
    public bool SpeakerVirtualizer {
        get => prefs.GetBoolean("speakerVirt", false);
        set => SetBool("speakerVirt", value);
    }

    public bool MuteBed {
        get => prefs.GetBoolean("muteBed", false);
        set => SetBool("muteBed", value);
    }

    public bool MuteGround {
        get => prefs.GetBoolean("muteGround", false);
        set => SetBool("muteGround", value);
    }

    public bool Force24Bit {
        get => prefs.GetBoolean("force24Bit", false);
        set => SetBool("force24Bit", value);
    }

    public bool SurroundSwap {
        get => prefs.GetBoolean("surroundSwap", false);
        set => SetBool("surroundSwap", value);
    }

    public bool WavChannelSkip {
        get => prefs.GetBoolean("wavSkip", false);
        set => SetBool("wavSkip", value);
    }

    public bool ReportOnlyMode {
        get => prefs.GetBoolean("reportOnly", false);
        set => SetBool("reportOnly", value);
    }

    public bool QualityGrading {
        get => prefs.GetBoolean("qualityGrading", true);
        set => SetBool("qualityGrading", value);
    }

    // Advanced / CLI
    public float RenderGainDb {
        get => prefs.GetFloat("renderGainDb", 0f);
        set => SetFloat("renderGainDb", value);
    }

    public float HeightSqueezePercent {
        get => prefs.GetFloat("heightSqueeze", 0f);
        set => SetFloat("heightSqueeze", value);
    }

    public int MlpPresentation {
        get => prefs.GetInt("mlpPresentation", -1);
        set => SetInt("mlpPresentation", value);
    }

    public int EnvironmentTypeIndex {
        get => prefs.GetInt("envType", (int)Environments.Home);
        set => SetInt("envType", value);
    }

    public float RoomSizeX {
        get => prefs.GetFloat("roomX", 10f);
        set => SetFloat("roomX", value);
    }

    public float RoomSizeY {
        get => prefs.GetFloat("roomY", 7f);
        set => SetFloat("roomY", value);
    }

    public float RoomSizeZ {
        get => prefs.GetFloat("roomZ", 10f);
        set => SetFloat("roomZ", value);
    }

    public int AudioQualityIndex {
        get => prefs.GetInt("audioQuality", (int)QualityModes.High);
        set => SetInt("audioQuality", value);
    }

    public bool Pedantic {
        get => prefs.GetBoolean("pedantic", false);
        set => SetBool("pedantic", value);
    }

    public bool Unsafe {
        get => prefs.GetBoolean("unsafe", false);
        set => SetBool("unsafe", value);
    }

    public bool KeepTempFiles {
        get => prefs.GetBoolean("keepTemp", false);
        set => SetBool("keepTemp", value);
    }

    public string BinauralProfileId {
        get => prefs.GetString("binauralProfileId", "");
        set => SetString("binauralProfileId", value ?? "");
    }

    public string HrirPath {
        get => prefs.GetString("hrirPath", "");
        set => SetString("hrirPath", value ?? "");
    }

    public string RoomCorrectionPath {
        get => prefs.GetString("roomCorrPath", "");
        set => SetString("roomCorrPath", value ?? "");
    }

    // Slot 6A: AutoEq Neutral Headphone Engine & Per-Device Auto-Profile
    public bool AutoEqEnabled {
        get => prefs.GetBoolean("autoEqEnabled", false);
        set => SetBool("autoEqEnabled", value);
    }

    public string AutoEqProfileId {
        get => prefs.GetString("autoEqProfileId", "");
        set => SetString("autoEqProfileId", value ?? "");
    }

    public string AutoEqProfileName {
        get => prefs.GetString("autoEqProfileName", "");
        set => SetString("autoEqProfileName", value ?? "");
    }

    public string AutoEqCustomPath {
        get => prefs.GetString("autoEqCustomPath", "");
        set => SetString("autoEqCustomPath", value ?? "");
    }

    public int AutoEqTargetIndex {
        get => prefs.GetInt("autoEqTargetIndex", (int)Cavern.Filters.AutoEqNeutralTarget.NativeAutoEqProfile);
        set => SetInt("autoEqTargetIndex", value);
    }

    public bool AutoEqDoubleEqGuard {
        get => prefs.GetBoolean("autoEqDoubleEqGuard", true);
        set => SetBool("autoEqDoubleEqGuard", value);
    }

    public bool AutoEqAutoSwitchByDevice {
        get => prefs.GetBoolean("autoEqAutoSwitchByDevice", true);
        set => SetBool("autoEqAutoSwitchByDevice", value);
    }

    // Slot 4: Low-Latency Audio, USB DAC & 3DoF/6DoF Head Tracking
    public bool LowLatencyAudio {
        get => prefs.GetBoolean("lowLatencyAudio", true);
        set => SetBool("lowLatencyAudio", value);
    }

    public bool UsbDacNativeSampleRate {
        get => prefs.GetBoolean("usbDacNativeSampleRate", true);
        set => SetBool("usbDacNativeSampleRate", value);
    }

    public bool HeadTrackingEnabled {
        get => prefs.GetBoolean("headTrackingEnabled", false);
        set => SetBool("headTrackingEnabled", value);
    }

    public int HeadTrackerSourceIndex {
        get => prefs.GetInt("headTrackerSourceIndex", (int)Cavernize.Logic.Spatial.HeadTrackerSourceKind.GalaxyBudsRfcomm);
        set => SetInt("headTrackerSourceIndex", value);
    }

    public bool HeadTrackingAutoRecenter {
        get => prefs.GetBoolean("headTrackingAutoRecenter", true);
        set => SetBool("headTrackingAutoRecenter", value);
    }

    public bool HeadTrackingLockRoll {
        get => prefs.GetBoolean("headTrackingLockRoll", false);
        set => SetBool("headTrackingLockRoll", value);
    }

    public float HeadTrackingPredictionMs {
        get => prefs.GetFloat("headTrackingPredictionMs", 25f);
        set => SetFloat("headTrackingPredictionMs", Math.Clamp(value, 0f, 120f));
    }

    public int HeadTrackingOscPort {
        get => prefs.GetInt("headTrackingOscPort", 9000);
        set => SetInt("headTrackingOscPort", Math.Clamp(value, 1024, 65535));
    }

    // Slot 5A: Physical Externalization (Allen & Berkley ISM Room, Duda & Martens Near-Field DVF, ISO 9613-1 Air Absorption)
    public bool IsmRoomEnabled {
        get => prefs.GetBoolean("ismRoomEnabled", false);
        set => SetBool("ismRoomEnabled", value);
    }

    public int IsmRoomPresetIndex {
        get => prefs.GetInt("ismRoomPreset", (int)Cavern.Virtualizer.IsmRoomPreset.MasteringStudio);
        set => SetInt("ismRoomPreset", Math.Clamp(value, 0, 4));
    }

    public int IsmWallMaterialIndex {
        get => prefs.GetInt("ismWallMaterial", (int)Cavern.Virtualizer.IsmWallMaterial.StudioBroadband);
        set => SetInt("ismWallMaterial", Math.Clamp(value, 0, 4));
    }

    public int IsmReflectionOrder {
        get => prefs.GetInt("ismReflectionOrder", 2);
        set => SetInt("ismReflectionOrder", value <= 1 ? 1 : 2);
    }

    public float IsmReflectionLevel {
        get => prefs.GetFloat("ismReflectionLevel", 1.0f);
        set => SetFloat("ismReflectionLevel", Math.Clamp(value, 0f, 1.5f));
    }

    public bool NearFieldCompensationEnabled {
        get => prefs.GetBoolean("nearFieldCompEnabled", true);
        set => SetBool("nearFieldCompEnabled", value);
    }

    public bool AirAbsorptionEnabled {
        get => prefs.GetBoolean("airAbsorptionEnabled", true);
        set => SetBool("airAbsorptionEnabled", value);
    }

    public float AirTemperatureCelsius {
        get => prefs.GetFloat("airTempC", Cavern.Virtualizer.AirAbsorptionFilter.DefaultTemperatureCelsius);
        set => SetFloat("airTempC", Math.Clamp(value, 0f, 40f));
    }

    public float AirRelativeHumidityPct {
        get => prefs.GetFloat("airRhPct", Cavern.Virtualizer.AirAbsorptionFilter.DefaultRelativeHumidityPct);
        set => SetFloat("airRhPct", Math.Clamp(value, 15f, 90f));
    }

    // Slot 5B: MagLS Ambisonics, Woodworth-Schlosberg Biometric ITD, HpTF Ear-Canal Notch & SONICOM/HUTUBS Wizard
    public int MagLsModeIndex {
        get => prefs.GetInt("magLsModeIndex", (int)Cavernize.Logic.Spatial.MagLsDecodeMode.Off);
        set => SetInt("magLsModeIndex", Math.Clamp(value, 0, 3));
    }

    public float MagLsCutoffHz {
        get => prefs.GetFloat("magLsCutoffHz", 0f);
        set => SetFloat("magLsCutoffHz", value <= 0f ? 0f : Math.Clamp(value, 800f, 8000f));
    }

    public bool BiometricItdEnabled {
        get => prefs.GetBoolean("biometricItdEnabled", false);
        set => SetBool("biometricItdEnabled", value);
    }

    public float HeadWidthCm {
        get => prefs.GetFloat("headWidthCm", Cavern.Virtualizer.BiometricItdScaler.ReferenceHeadWidthCm);
        set => SetFloat("headWidthCm", Math.Clamp(value,
            Cavern.Virtualizer.BiometricItdScaler.MinHeadWidthCm,
            Cavern.Virtualizer.BiometricItdScaler.MaxHeadWidthCm));
    }

    public float ManualItdOffsetUs {
        get => prefs.GetFloat("manualItdOffsetUs", 0f);
        set => SetFloat("manualItdOffsetUs", Math.Clamp(value,
            -Cavern.Virtualizer.BiometricItdScaler.MaxManualOffsetUs,
            Cavern.Virtualizer.BiometricItdScaler.MaxManualOffsetUs));
    }

    public bool HptfNotchEnabled {
        get => prefs.GetBoolean("hptfNotchEnabled", false);
        set => SetBool("hptfNotchEnabled", value);
    }

    public float HptfNotchFreqHz {
        get => prefs.GetFloat("hptfNotchFreqHz", Cavern.Filters.HptfNotchFilter.DefaultFrequencyHz);
        set => SetFloat("hptfNotchFreqHz", Math.Clamp(value,
            Cavern.Filters.HptfNotchFilter.MinFrequencyHz,
            Cavern.Filters.HptfNotchFilter.MaxFrequencyHz));
    }

    public float HptfNotchGainDb {
        get => prefs.GetFloat("hptfNotchGainDb", Cavern.Filters.HptfNotchFilter.DefaultGainDb);
        set => SetFloat("hptfNotchGainDb", Math.Clamp(value,
            Cavern.Filters.HptfNotchFilter.MaxCutDb,
            0f));
    }

    public float HptfNotchQ {
        get => prefs.GetFloat("hptfNotchQ", Cavern.Filters.HptfNotchFilter.DefaultQ);
        set => SetFloat("hptfNotchQ", Math.Clamp(value,
            Cavern.Filters.HptfNotchFilter.MinQ,
            Cavern.Filters.HptfNotchFilter.MaxQ));
    }

    public string PerceptualClusterId {
        get => prefs.GetString("perceptualClusterId", "");
        set => SetString("perceptualClusterId", value ?? "");
    }

    // Slot 6B: Psychoacoustics & Studio Loudness Standards (ISO 226:2023, ITU-R BS.1770-5 / EBU R128, Spatial Dialog, 4x True-Peak Limiter)
    public bool Iso226Enabled {
        get => prefs.GetBoolean("iso226Enabled", false);
        set => SetBool("iso226Enabled", value);
    }

    public float Iso226ReferenceSplPhon {
        get => prefs.GetFloat("iso226RefPhon", Cavern.Filters.Iso226LoudnessFilter.DefaultReferenceSplPhon);
        set => SetFloat("iso226RefPhon", Math.Clamp(value,
            Cavern.Filters.Iso226LoudnessFilter.MinReferenceSplPhon,
            Cavern.Filters.Iso226LoudnessFilter.MaxReferenceSplPhon));
    }

    public float Iso226ListeningSplPhon {
        get => prefs.GetFloat("iso226ListenPhon", Cavern.Filters.Iso226LoudnessFilter.DefaultListeningSplPhon);
        set => SetFloat("iso226ListenPhon", Math.Clamp(value,
            Cavern.Filters.Iso226LoudnessFilter.MinListeningSplPhon,
            Cavern.Filters.Iso226LoudnessFilter.MaxListeningSplPhon));
    }

    public bool Iso226TrackVolume {
        get => prefs.GetBoolean("iso226TrackVol", true);
        set => SetBool("iso226TrackVol", value);
    }

    public int LoudnessNormModeIndex {
        get => prefs.GetInt("loudnessNormMode", (int)Cavernize.Logic.Spatial.LoudnessNormalizationMode.Off);
        set => SetInt("loudnessNormMode", Math.Clamp(value, 0, 4));
    }

    public bool RespectDolbyDialnorm {
        get => prefs.GetBoolean("respectDialnorm", true);
        set => SetBool("respectDialnorm", value);
    }

    public bool DialogEnhancementEnabled {
        get => prefs.GetBoolean("dialogEnhanceEnabled", false);
        set => SetBool("dialogEnhanceEnabled", value);
    }

    public float DialogEnhancementDb {
        get => prefs.GetFloat("dialogEnhanceDb", Cavern.Filters.SpatialDialogEnhancer.DefaultBoostDb);
        set => SetFloat("dialogEnhanceDb", Math.Clamp(value,
            Cavern.Filters.SpatialDialogEnhancer.MinBoostDb,
            Cavern.Filters.SpatialDialogEnhancer.MaxBoostDb));
    }

    public int TruePeakCeilingIndex {
        get => prefs.GetInt("truePeakCeilingIdx", 0); // 0 = -0.1 dBTP, 1 = -1.0 dBTP, 2 = -2.0 dBTP
        set => SetInt("truePeakCeilingIdx", Math.Clamp(value, 0, 2));
    }

    // Slot 2B: On-Device Neural Audio Runtime (ONNX), MVSEP Anti-Artifact Pipeline & Spatial Karaoke
    public string InstalledOnnxRuntimeVersion {
        get => prefs.GetString("onnxRuntimeVer", "");
        set => SetString("onnxRuntimeVer", value ?? "");
    }

    public bool OnnxRuntimeQnnInstalled {
        get => prefs.GetBoolean("onnxRuntimeQnn", false);
        set => SetBool("onnxRuntimeQnn", value);
    }

    public int NeuralProviderIndex {
        get => prefs.GetInt("neuralProviderIdx", (int)Cavernize.Logic.Spatial.NeuralExecutionProvider.Auto);
        set => SetInt("neuralProviderIdx", Math.Clamp(value, 0, 4));
    }

    public int NeuralOverlapFactor {
        get => prefs.GetInt("neuralOverlapFactor", 2);
        set => SetInt("neuralOverlapFactor", Math.Clamp(value, 2, 8));
    }

    public bool NeuralTtaEnabled {
        get => prefs.GetBoolean("neuralTtaEnabled", false);
        set => SetBool("neuralTtaEnabled", value);
    }

    public int NeuralEnsembleModeIndex {
        get => prefs.GetInt("neuralEnsembleMode", (int)Cavern.Neural.MvsepEnsembleMethod.MinFft);
        set => SetInt("neuralEnsembleMode", Math.Clamp(value, 0, 2));
    }

    public bool NeuralPhaseFixEnabled {
        get => prefs.GetBoolean("neuralPhaseFix", true);
        set => SetBool("neuralPhaseFix", value);
    }

    public bool NeuralEnergyConservation {
        get => prefs.GetBoolean("neuralEnergyCons", true);
        set => SetBool("neuralEnergyCons", value);
    }

    public bool SpatialKaraokeEnabled {
        get => prefs.GetBoolean("spatialKaraokeEnabled", false);
        set => SetBool("spatialKaraokeEnabled", value);
    }

    public float KaraokeVocalLevel {
        get => prefs.GetFloat("karaokeVocalLevel", 1.0f);
        set => SetFloat("karaokeVocalLevel", Math.Clamp(value, 0f, 1f));
    }

    public bool KaraokePreserveBackingVocals {
        get => prefs.GetBoolean("karaokePreserveBacking", true);
        set => SetBool("karaokePreserveBacking", value);
    }

    public bool UseLosslessTwinForKaraoke {
        get => prefs.GetBoolean("useLosslessTwinKaraoke", true);
        set => SetBool("useLosslessTwinKaraoke", value);
    }

    public int NeuralSpatialUpmixModeIndex {
        get => prefs.GetInt("neuralSpatialUpmixMode", (int)Cavernize.Logic.Spatial.NeuralSpatialUpmixMode.Off);
        set {
            int clamped = Math.Clamp(value, 0, 2);
            using (BeginBatch()) {
                SetInt("neuralSpatialUpmixMode", clamped);
                if (clamped != 0) {
                    SetInt("lastActiveNeuralSpatialUpmixMode", clamped);
                }
            }
        }
    }

    public int LastActiveNeuralSpatialUpmixModeIndex {
        get {
            int v = prefs.GetInt("lastActiveNeuralSpatialUpmixMode", (int)Cavernize.Logic.Spatial.NeuralSpatialUpmixMode.HybridNeuralDirAc);
            return v == (int)Cavernize.Logic.Spatial.NeuralSpatialUpmixMode.Stems3DObjects
                ? (int)Cavernize.Logic.Spatial.NeuralSpatialUpmixMode.Stems3DObjects
                : (int)Cavernize.Logic.Spatial.NeuralSpatialUpmixMode.HybridNeuralDirAc;
        }
        set => SetInt("lastActiveNeuralSpatialUpmixMode", value == 1 ? 1 : 2);
    }

    public bool PlayTabAtmosAiEnhancementEnabled {
        get => prefs.GetBoolean("playTabAtmosAiEnhance", false);
        set => SetBool("playTabAtmosAiEnhance", value);
    }

    public int StudioBaseFormatIndex {
        get => Math.Clamp(prefs.GetInt("studioBaseFormatIndex", 0), 0, 4);
        set => SetInt("studioBaseFormatIndex", Math.Clamp(value, 0, 4));
    }

    public int StudioCompressionTierIndex {
        get => Math.Clamp(prefs.GetInt("studioCompressionTierIndex", (int)Cavernize.Logic.Rendering.StudioCompressionTier.MasterPcm), 0, 2);
        set => SetInt("studioCompressionTierIndex", Math.Clamp(value, 0, 2));
    }

    public int SpatialChoreoModeIndex {
        get => Math.Clamp(prefs.GetInt("spatialChoreoModeIndex", (int)Cavern.Spatial.SpatialChoreoMode.Off), 0, 4);
        set => SetInt("spatialChoreoModeIndex", Math.Clamp(value, 0, 4));
    }

    public bool RoomInvertOrbitDrag {
        get => prefs.GetBoolean("roomInvertOrbitDrag", false);
        set => SetBool("roomInvertOrbitDrag", value);
    }

    public int LyricsHighlightStyleIndex {
        get => Math.Clamp(prefs.GetInt("lyricsHighlightStyleIndex", 0), 0, 2);
        set => SetInt("lyricsHighlightStyleIndex", Math.Clamp(value, 0, 2));
    }

    public bool StudioOptAiUpmix {
        get => prefs.GetBoolean("studioOptAiUpmix", false);
        set => SetBool("studioOptAiUpmix", value);
    }

    public bool StudioOptKaraoke {
        get => prefs.GetBoolean("studioOptKaraoke", false);
        set => SetBool("studioOptKaraoke", value);
    }

    public bool StudioOptPerformance {
        get => prefs.GetBoolean("studioOptPerformance", false);
        set => SetBool("studioOptPerformance", value);
    }

    public bool StudioOptLosslessTwin {
        get => prefs.GetBoolean("studioOptLosslessTwin", false);
        set => SetBool("studioOptLosslessTwin", value);
    }

    public bool StudioOptPersonalizedHeadphone {
        get => prefs.GetBoolean("studioOptPersonalizedHeadphone", true);
        set => SetBool("studioOptPersonalizedHeadphone", value);
    }

    public int StudioDynamicChoreoModeIndex {
        get => Math.Clamp(prefs.GetInt("studioDynamicChoreoModeIndex", (int)Cavern.Spatial.SpatialChoreoMode.Off), 0, 4);
        set => SetInt("studioDynamicChoreoModeIndex", Math.Clamp(value, 0, 4));
    }

    public bool StudioExportEmbedCoverArt {
        get => prefs.GetBoolean("studioExportEmbedCoverArt", true);
        set => SetBool("studioExportEmbedCoverArt", value);
    }

    public bool StudioExportEmbedLyrics {
        get => prefs.GetBoolean("studioExportEmbedLyrics", true);
        set => SetBool("studioExportEmbedLyrics", value);
    }

    public int StudioExportFolderIndex {
        get => Math.Clamp(prefs.GetInt("studioExportFolderIndex", (int)ExportStorageDestination.MusicCavernize), 0, 1);
        set => SetInt("studioExportFolderIndex", Math.Clamp(value, 0, 1));
    }

    public int NeuralOrchestrationModeIndex {
        get => prefs.GetInt("neuralOrchestrationMode", (int)Cavernize.Logic.Spatial.NeuralOrchestrationMode.Auto);
        set => SetInt("neuralOrchestrationMode", Math.Clamp(value, 0, 1));
    }

    /// <summary>
    /// AI Compute Headroom tier: 0 = Eco, 1 = Balanced (Recommended, default), 2 = Fast (Max 75% CPU/NPU cap).
    /// </summary>
    public int AiComputeBudgetTier {
        get => Math.Clamp(prefs.GetInt("aiComputeBudgetTier", 1), 0, 2);
        set {
            int clamped = Math.Clamp(value, 0, 2);
            SetInt("aiComputeBudgetTier", clamped);
            AndroidRuntimeTelemetry.SetComputeBudgetTier(clamped);
        }
    }

    public int NeuralTrackCacheMaxMb {
        get => prefs.GetInt("neuralTrackCacheMaxMb", 512);
        set => SetInt("neuralTrackCacheMaxMb", Math.Clamp(value, 128, 4096));
    }

    public bool NeuralTrackCacheEnabled {
        get => prefs.GetBoolean("neuralTrackCacheEnabled", true);
        set => SetBool("neuralTrackCacheEnabled", value);
    }

    public int NeuralTrackCacheCompressionIndex {
        get => Math.Clamp(prefs.GetInt("neuralTrackCacheCompIdx", (int)Cavernize.Logic.Spatial.NeuralTrackCacheCompressionMode.Compact16Bit), 0, 2);
        set => SetInt("neuralTrackCacheCompIdx", Math.Clamp(value, 0, 2));
    }

    public int NeuralStudioBundleIndex {
        get => Math.Clamp(prefs.GetInt("neuralStudioBundleIdx", (int)Cavernize.Logic.Spatial.NeuralEnsembleBundlePreset.FastSingle), 0, 4);
        set => SetInt("neuralStudioBundleIdx", Math.Clamp(value, 0, 4));
    }

    public int NeuralExecutionBackendIndex {
        get => Math.Clamp(prefs.GetInt("neuralExecBackendIdx", (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.OnDevice), 0, 2);
        set {
            int clamped = Math.Clamp(value, 0, 2);
            if (clamped == (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.MvsepCloud && IsQaMvsepBlockActive) {
                using ISharedPreferencesEditor ed = Edit();
                ed.PutInt("neuralExecBackendIdx", clamped).PutBoolean("qaMvsepDirtyGuard", true).Commit();
                RecordDirectCommit("neuralExecBackendIdx", clamped);
                RecordDirectCommit("qaMvsepDirtyGuard", true);
            } else {
                SetInt("neuralExecBackendIdx", clamped);
            }
        }
    }

    public long QaMvsepBlockUntilUtcMs {
        get => prefs.GetLong("qaMvsepBlockUntilUtcMs", 0L);
        set {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (value > nowMs) {
                Cavernize.Logic.Spatial.MvsepCloudClient.ArmQaCloudBlockUntil(value);
                using ISharedPreferencesEditor ed = Edit();
                ed.PutLong("qaMvsepBlockUntilUtcMs", value).PutBoolean("qaMvsepDirtyGuard", true).Commit();
                RecordDirectCommit("qaMvsepBlockUntilUtcMs", value);
                RecordDirectCommit("qaMvsepDirtyGuard", true);
            } else {
                if (NeuralExecutionBackendIndex == (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.MvsepCloud) {
                    using ISharedPreferencesEditor edBackend = Edit();
                    edBackend.PutInt("neuralExecBackendIdx", (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.OnDevice).Commit();
                    RecordDirectCommit("neuralExecBackendIdx", (int)Cavernize.Logic.Spatial.NeuralExecutionBackend.OnDevice);
                }
                Cavernize.Logic.Spatial.MvsepCloudClient.ArmQaCloudBlockUntil(0L);
                using ISharedPreferencesEditor edClear = Edit();
                edClear.PutLong("qaMvsepBlockUntilUtcMs", 0L).PutBoolean("qaMvsepDirtyGuard", false).Commit();
                RecordDirectCommit("qaMvsepBlockUntilUtcMs", 0L);
                RecordDirectCommit("qaMvsepDirtyGuard", false);
            }
        }
    }

    public bool QaMvsepDirtyGuard {
        get => prefs.GetBoolean("qaMvsepDirtyGuard", false);
        set {
            using ISharedPreferencesEditor ed = Edit();
            ed.PutBoolean("qaMvsepDirtyGuard", value).Commit();
            RecordDirectCommit("qaMvsepDirtyGuard", value);
        }
    }

    public bool IsQaMvsepBlockActive =>
        QaMvsepBlockUntilUtcMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
        Cavernize.Logic.Spatial.MvsepCloudClient.IsQaCloudBlockActive;

    public void EnforceQaMvsepBootLeaseGuard() {
        long leaseUtcMs = prefs.GetLong("qaMvsepBlockUntilUtcMs", 0L);
        long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int backendIdx = NeuralExecutionBackendIndex;
        bool dirty = prefs.GetBoolean("qaMvsepDirtyGuard", false);
        Cavernize.Logic.Spatial.MvsepQaBootGuardResult res =
            Cavernize.Logic.Spatial.MvsepCloudClient.EvaluateBootLeaseGuard(leaseUtcMs, nowUtcMs, backendIdx, dirty);
        if (res.ShouldBlockCloud) {
            Cavernize.Logic.Spatial.MvsepCloudClient.ArmQaCloudBlockUntil(leaseUtcMs);
        }
        if (res.BackendRevertedToOffline) {
            using ISharedPreferencesEditor ed = Edit();
            ed.PutInt("neuralExecBackendIdx", res.SafeBackendIndex).Commit();
            RecordDirectCommit("neuralExecBackendIdx", res.SafeBackendIndex);
        }
        if (res.ShouldClearDirtyGuard) {
            using ISharedPreferencesEditor ed = Edit();
            ed.PutLong("qaMvsepBlockUntilUtcMs", 0L).PutBoolean("qaMvsepDirtyGuard", false).Commit();
            RecordDirectCommit("qaMvsepBlockUntilUtcMs", 0L);
            RecordDirectCommit("qaMvsepDirtyGuard", false);
        }
    }

    public string MvsepApiToken {
        get => prefs.GetString("mvsepApiToken", "") ?? "";
        set => SetString("mvsepApiToken", (value ?? "").Trim());
    }

    public string MvsepServerBaseUrl {
        get => prefs.GetString("mvsepServerBaseUrl", Cavernize.Logic.Spatial.MvsepCloudOptions.DefaultBaseUrl)
            ?? Cavernize.Logic.Spatial.MvsepCloudOptions.DefaultBaseUrl;
        set => SetString("mvsepServerBaseUrl",
            string.IsNullOrWhiteSpace(value) ? Cavernize.Logic.Spatial.MvsepCloudOptions.DefaultBaseUrl : value.Trim());
    }

    public string MvsepPresetId {
        get => prefs.GetString("mvsepPresetId", "mvsep_bs_roformer_vocals") ?? "mvsep_bs_roformer_vocals";
        set => SetString("mvsepPresetId",
            string.IsNullOrWhiteSpace(value) ? "mvsep_bs_roformer_vocals" : value.Trim());
    }

    public int MvsepOutputFormatIndex {
        get => Math.Clamp(prefs.GetInt("mvsepOutputFormatIdx", (int)Cavernize.Logic.Spatial.MvsepOutputFormat.Wav16Bit), 0, 2);
        set => SetInt("mvsepOutputFormatIdx", Math.Clamp(value, 0, 2));
    }

    sealed class PendingMvsepJobEntry {
        public string Hash { get; set; } = string.Empty;
        public long CreatedUtcTicks { get; set; }
    }

    readonly object mvsepPendingJobsLock = new();
    const string MvsepPendingJobsPrefKey = "mvsepPendingJobsV1";
    static readonly TimeSpan MvsepPendingJobTtl = TimeSpan.FromHours(24);

    static string BuildMvsepPendingJobKey(string trackKey, string presetId) =>
        $"{(trackKey ?? string.Empty).Trim()}|{(presetId ?? string.Empty).Trim()}";

    public bool TryGetPendingMvsepJobHash(string trackKey, string presetId, out string hash) {
        hash = string.Empty;
        if (string.IsNullOrWhiteSpace(trackKey) || string.IsNullOrWhiteSpace(presetId)) {
            return false;
        }
        bool savedExpiredRemoval = false;
        bool found = false;
        lock (mvsepPendingJobsLock) {
            Dictionary<string, PendingMvsepJobEntry> map = LoadPendingMvsepJobsUnlocked();
            string key = BuildMvsepPendingJobKey(trackKey, presetId);
            if (!map.TryGetValue(key, out PendingMvsepJobEntry entry) || entry == null || string.IsNullOrWhiteSpace(entry.Hash)) {
                return false;
            }
            if (DateTime.UtcNow.Ticks - entry.CreatedUtcTicks > MvsepPendingJobTtl.Ticks) {
                map.Remove(key);
                savedExpiredRemoval = SavePendingMvsepJobsUnlocked(map);
            } else {
                hash = entry.Hash.Trim();
                found = true;
            }
        }
        if (savedExpiredRemoval) {
            PublishChangedKey(MvsepPendingJobsPrefKey);
        }
        return found;
    }

    public void SavePendingMvsepJobHash(string trackKey, string presetId, string hash) {
        if (string.IsNullOrWhiteSpace(trackKey) || string.IsNullOrWhiteSpace(presetId) || string.IsNullOrWhiteSpace(hash)) {
            return;
        }
        bool saved;
        lock (mvsepPendingJobsLock) {
            Dictionary<string, PendingMvsepJobEntry> map = LoadPendingMvsepJobsUnlocked();
            long nowTicks = DateTime.UtcNow.Ticks;
            foreach (string expired in map.Where(kv => kv.Value == null || nowTicks - kv.Value.CreatedUtcTicks > MvsepPendingJobTtl.Ticks).Select(kv => kv.Key).ToList()) {
                map.Remove(expired);
            }
            map[BuildMvsepPendingJobKey(trackKey, presetId)] = new PendingMvsepJobEntry {
                Hash = hash.Trim(),
                CreatedUtcTicks = nowTicks
            };
            while (map.Count > 16) {
                string oldestKey = map.OrderBy(kv => kv.Value?.CreatedUtcTicks ?? 0L).First().Key;
                map.Remove(oldestKey);
            }
            saved = SavePendingMvsepJobsUnlocked(map);
        }
        if (saved) {
            PublishChangedKey(MvsepPendingJobsPrefKey);
        }
    }

    public void ClearPendingMvsepJobHash(string trackKey, string presetId) {
        if (string.IsNullOrWhiteSpace(trackKey) || string.IsNullOrWhiteSpace(presetId)) {
            return;
        }
        bool saved = false;
        lock (mvsepPendingJobsLock) {
            Dictionary<string, PendingMvsepJobEntry> map = LoadPendingMvsepJobsUnlocked();
            if (map.Remove(BuildMvsepPendingJobKey(trackKey, presetId))) {
                saved = SavePendingMvsepJobsUnlocked(map);
            }
        }
        if (saved) {
            PublishChangedKey(MvsepPendingJobsPrefKey);
        }
    }

    Dictionary<string, PendingMvsepJobEntry> LoadPendingMvsepJobsUnlocked() {
        try {
            string json = prefs.GetString(MvsepPendingJobsPrefKey, "{}");
            Dictionary<string, PendingMvsepJobEntry> parsed =
                System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, PendingMvsepJobEntry>>(json);
            return parsed != null
                ? new Dictionary<string, PendingMvsepJobEntry>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, PendingMvsepJobEntry>(StringComparer.OrdinalIgnoreCase);
        } catch {
            return new Dictionary<string, PendingMvsepJobEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    bool SavePendingMvsepJobsUnlocked(Dictionary<string, PendingMvsepJobEntry> map) {
        try {
            string json = System.Text.Json.JsonSerializer.Serialize(map);
            using ISharedPreferencesEditor ed = Edit();
            ed.PutString(MvsepPendingJobsPrefKey, json).Apply();
            RecordDirectCommit(MvsepPendingJobsPrefKey, json, publish: false);
            return true;
        } catch {
            // Best-effort persistence
            return false;
        }
    }

    public string ActiveStemModelId {
        get => prefs.GetString("activeStemModelId", Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultStemModelId);
        set => SetString("activeStemModelId", value ?? Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultStemModelId);
    }

    public string ActiveKaraokeModelId {
        get => prefs.GetString("activeKaraokeModelId", Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultKaraokeModelId);
        set => SetString("activeKaraokeModelId", value ?? Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultKaraokeModelId);
    }

    public string ActiveDereverbModelId {
        get => prefs.GetString("activeDereverbModelId", Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultDereverbModelId);
        set => SetString("activeDereverbModelId", value ?? Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultDereverbModelId);
    }

    public string ActiveDebleedModelId {
        get => prefs.GetString("activeDebleedModelId", Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultDebleedModelId);
        set => SetString("activeDebleedModelId", value ?? Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultDebleedModelId);
    }

    public string ActiveRestorerModelId {
        get => prefs.GetString("activeRestorerModelId", Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultRestorerModelId);
        set => SetString("activeRestorerModelId", value ?? Cavernize.Logic.Spatial.NeuralModelCatalog.DefaultRestorerModelId);
    }

    public string NeuralTaskSlotsJson {
        get => prefs.GetString("neuralTaskSlotsV1", "{}");
        set => SetString("neuralTaskSlotsV1", string.IsNullOrWhiteSpace(value) ? "{}" : value);
    }

    // Slot 2C: Universal Lossless Twin & Lossless-Guided Atmos Restoration (LGSR, W09)
    public bool LgsrEnabled {
        get => prefs.GetBoolean("lgsrEnabled", true);
        set => SetBool("lgsrEnabled", value);
    }

    public bool LgsrAutoDiscoverTwin {
        get => prefs.GetBoolean("lgsrAutoDiscoverTwin", true);
        set => SetBool("lgsrAutoDiscoverTwin", value);
    }

    public float LgsrFusionStrength {
        get => prefs.GetFloat("lgsrFusionStrength", 0.85f);
        set => SetFloat("lgsrFusionStrength", Math.Clamp(value, 0f, 1f));
    }

    public bool LgsrDynamicEnvelopeLock {
        get => prefs.GetBoolean("lgsrEnvelopeLock", true);
        set => SetBool("lgsrEnvelopeLock", value);
    }

    public bool LgsrClippingGuard {
        get => prefs.GetBoolean("lgsrClippingGuard", true);
        set => SetBool("lgsrClippingGuard", value);
    }

    public bool LgsrBitstreamGuide {
        get => prefs.GetBoolean("lgsrBitstreamGuide", true);
        set => SetBool("lgsrBitstreamGuide", value);
    }

    public bool LgsrRejectFakeLossless {
        get => prefs.GetBoolean("lgsrRejectFakeLossless", true);
        set => SetBool("lgsrRejectFakeLossless", value);
    }

    public bool LgsrTier3ResidualCleanup {
        get => prefs.GetBoolean("lgsrTier3Cleanup", false);
        set => SetBool("lgsrTier3Cleanup", value);
    }

    // Slot 1 / Slot 4: Pro-Audio Full-Duplex USB Engine (Path B libusb UAC2 + Path A AAudio/Oboe Exclusive, W10)
    public bool ProAudioEnabled {
        get => prefs.GetBoolean("proAudioEnabled", false);
        set => SetBool("proAudioEnabled", value);
    }

    public int ProAudioPreferredPathIndex {
        get => prefs.GetInt("proAudioPathIdx", (int)Cavernize.Logic.Spatial.ProAudioEnginePath.Auto);
        set => SetInt("proAudioPathIdx", Math.Clamp(value, 0, 3));
    }

    public int ProAudioBufferFrames {
        get => prefs.GetInt("proAudioBufferFrames", (int)Cavernize.Logic.Spatial.ProAudioBufferPreset.Frames128);
        set {
            int safe = value <= 64 ? 64 : (value <= 128 ? 128 : 256);
            SetInt("proAudioBufferFrames", safe);
        }
    }

    public int ProAudioLockedSampleRate {
        get => prefs.GetInt("proAudioLockedSr", 0);
        set => SetInt("proAudioLockedSr", value);
    }

    public bool LiveMicEnabled {
        get => prefs.GetBoolean("liveMicEnabled", false);
        set => SetBool("liveMicEnabled", value);
    }

    public int LiveMicRoutingIndex {
        get => prefs.GetInt("liveMicRoutingIdx", (int)Cavernize.Logic.Spatial.LiveMicRoutingMode.MonoChannel1);
        set => SetInt("liveMicRoutingIdx", Math.Clamp(value, 0, 3));
    }

    public int ProAudioMicSource {
        get => Math.Clamp(prefs.GetInt("proAudioMicSource", (int)Cavernize.Logic.Spatial.ProAudioMicSource.PhoneMic), 0, 2);
        set => SetInt("proAudioMicSource", Math.Clamp(value, 0, 2));
    }

    public float LiveMicInputGainDb {
        get => prefs.GetFloat("liveMicInputGainDb", 0f);
        set => SetFloat("liveMicInputGainDb", Math.Clamp(value, -18f, 24f));
    }

    public float LiveMicMonitorLevel {
        get => prefs.GetFloat("liveMicMonitorLevel", 0.85f);
        set => SetFloat("liveMicMonitorLevel", Math.Clamp(value, 0f, 1.25f));
    }

    public float CalibratedRoundTripSamples {
        get => prefs.GetFloat("proAudioCalRttSamples", 0f);
        set => SetFloat("proAudioCalRttSamples", Math.Clamp(value, 0f, 48000f));
    }

    public float CalibratedRoundTripMs {
        get => prefs.GetFloat("proAudioCalRttMs", 0f);
        set => SetFloat("proAudioCalRttMs", Math.Clamp(value, 0f, 500f));
    }

    // Slot 2D: Auto-Vocal Mix-Match & Live Mastering Vocal Chain (W11 / W14)
    public bool VocalMixMatchEnabled {
        get => prefs.GetBoolean("vocalMixMatchEnabled", true);
        set => SetBool("vocalMixMatchEnabled", value);
    }

    public float VocalMixMatchPct {
        get => prefs.GetFloat("vocalMixMatchPct", 75f);
        set => SetFloat("vocalMixMatchPct", Math.Clamp(value, 0f, 100f));
    }

    public float VocalReverbPct {
        get => prefs.GetFloat("vocalReverbPct", 100f);
        set => SetFloat("vocalReverbPct", Math.Clamp(value, 0f, 150f));
    }

    public float VocalDynamicsPct {
        get => prefs.GetFloat("vocalDynamicsPct", 100f);
        set => SetFloat("vocalDynamicsPct", Math.Clamp(value, 0f, 150f));
    }

    public float VocalWarmthPct {
        get => prefs.GetFloat("vocalWarmthPct", 35f);
        set => SetFloat("vocalWarmthPct", Math.Clamp(value, 0f, 100f));
    }

    public float VocalLevelDb {
        get => prefs.GetFloat("vocalLevelDb", 0f);
        set => SetFloat("vocalLevelDb", Math.Clamp(value, -18f, 12f));
    }

    public bool VocalSidechainPocketGlue {
        get => prefs.GetBoolean("vocalSidechainGlue", true);
        set => SetBool("vocalSidechainGlue", value);
    }

    public bool VocalNoiseGate {
        get => prefs.GetBoolean("vocalNoiseGate", true);
        set => SetBool("vocalNoiseGate", value);
    }

    public bool VocalDeEsser {
        get => prefs.GetBoolean("vocalDeEsser", true);
        set => SetBool("vocalDeEsser", value);
    }

    // W19.b: Calibrated 8-band live microphone voiceprint persistence (formant-safe Match EQ)
    public string MicVoiceprintBandsCsv {
        get => prefs.GetString("micVoiceprintBandsV1", "");
        set => SetString("micVoiceprintBandsV1", value ?? "");
    }

    public long MicVoiceprintCalibratedUtc {
        get => prefs.GetLong("micVoiceprintUtcV1", 0L);
        set => SetLong("micVoiceprintUtcV1", value);
    }

    public bool HasMicVoiceprint => GetMicVoiceprintBands() != null;

    public string DeviceProfilesJson {
        get => prefs.GetString("deviceProfilesV1", "[]");
        set => SetString("deviceProfilesV1", value ?? "[]");
    }

    public string FFmpegLocation {
        get => SanitizeBundledBinaryPath(prefs.GetString("ffmpegPath", ""));
        set => SetString("ffmpegPath", SanitizeBundledBinaryPath(value));
    }

    public string InstalledFFmpegVersion {
        get => prefs.GetString("ffmpegVer", "");
        set => SetString("ffmpegVer", value ?? "");
    }

    public string FFmpegExtraArgs {
        get => prefs.GetString("ffmpegArgs", "");
        set => SetString("ffmpegArgs", value ?? "");
    }

    public string TruehddLocation {
        get => SanitizeBundledBinaryPath(prefs.GetString("truehddPath", ""));
        set => SetString("truehddPath", SanitizeBundledBinaryPath(value));
    }

    public string InstalledTruehddVersion {
        get => prefs.GetString("truehddVer", "");
        set => SetString("truehddVer", value ?? "");
    }

    public bool TruehddLicenceAccepted {
        get => prefs.GetBoolean("truehddLicenceAccepted", false);
        set => SetBool("truehddLicenceAccepted", value);
    }

    public bool AutoCheckUpdates {
        get => prefs.GetBoolean("autoCheckUpdates", true);
        set => SetBool("autoCheckUpdates", value);
    }

    public bool RoomPositionLocked {
        get => prefs.GetBoolean("roomPosLocked", false);
        set => SetBool("roomPosLocked", value);
    }

    // W13: 6DoF Walkable 3D Room & Studio Spatial X-Ray Inspector
    public bool PropagationDelay6DoFEnabled {
        get => prefs.GetBoolean("propDelay6DoF", true);
        set => SetBool("propDelay6DoF", value);
    }

    public bool RoomXRayOverlayEnabled {
        get => prefs.GetBoolean("roomXRayEnabled", false);
        set => SetBool("roomXRayEnabled", value);
    }

    public int RoomXRayBandMode {
        get => prefs.GetInt("roomXRayBandMode", 0);
        set => SetInt("roomXRayBandMode", Math.Clamp(value, 0, 3));
    }

    public bool RoomXRayInspectorExpanded {
        get => prefs.GetBoolean("roomXRayInspectorExp", false);
        set => SetBool("roomXRayInspectorExp", value);
    }

    public bool OnlineAutoSelectBestMatch {
        get => prefs.GetBoolean("onlineAutoBestMatch", true);
        set => SetBool("onlineAutoBestMatch", value);
    }

    public int LibraryFilterMode {
        get => prefs.GetInt("libraryFilterMode", 0);
        set => SetInt("libraryFilterMode", value);
    }

    public bool LibraryHideNonMusic {
        get => prefs.GetBoolean("libraryHideNonMusic", true);
        set => SetBool("libraryHideNonMusic", value);
    }

    public int LibraryFolderFilterMode {
        get => prefs.GetInt("libraryFolderFilterMode", 0); // 0 = All, 1 = AllExcept, 2 = OnlySelected
        set => SetInt("libraryFolderFilterMode", value);
    }

    public string LibraryFilterFoldersJson {
        get => prefs.GetString("libraryFilterFolders", "[]");
        set => SetString("libraryFilterFolders", value ?? "[]");
    }

    // W25-A: Smart Clean v2 Rules & Library Information Architecture Preferences
    public bool SmartCleanHideSystemSfx {
        get => prefs.GetBoolean("smartCleanHideSystemSfx", true);
        set => SetBool("smartCleanHideSystemSfx", value);
    }

    public bool SmartCleanHideMessengers {
        get => prefs.GetBoolean("smartCleanHideMessengers", true);
        set => SetBool("smartCleanHideMessengers", value);
    }

    public bool SmartCleanHideCameraSocialVideo {
        get => prefs.GetBoolean("smartCleanHideCameraSocialVideo", true);
        set => SetBool("smartCleanHideCameraSocialVideo", value);
    }

    public bool SmartCleanHideStemsAndShort {
        get => prefs.GetBoolean("smartCleanHideStemsAndShort", true);
        set => SetBool("smartCleanHideStemsAndShort", value);
    }

    public int SmartCleanMinDurationSec {
        get => Math.Clamp(prefs.GetInt("smartCleanMinDurationSec", 25), 0, 180);
        set => SetInt("smartCleanMinDurationSec", Math.Clamp(value, 0, 180));
    }

    public HashSet<string> SmartCleanAllowlistPaths {
        get => ReadStringSetPref("smartCleanAllowlistPaths", trimTrailingSlash: false);
        set => WriteStringSetPref("smartCleanAllowlistPaths", value, trimTrailingSlash: false);
    }

    public HashSet<string> SmartCleanHiddenFolders {
        get => ReadStringSetPref("smartCleanHiddenFolders", trimTrailingSlash: true);
        set => WriteStringSetPref("smartCleanHiddenFolders", value, trimTrailingSlash: true);
    }

    /// <summary>0 = All, 1 = Music, 2 = Videos.</summary>
    public int LibraryMediaTypeFilter {
        get => Math.Clamp(prefs.GetInt("libraryMediaTypeFilter", 0), 0, 2);
        set => SetInt("libraryMediaTypeFilter", Math.Clamp(value, 0, 2));
    }

    /// <summary>0 = TitleAsc, 1 = ArtistAsc, 2 = RecentDesc, 3 = QualityDesc.</summary>
    public int LibrarySortMode {
        get => Math.Clamp(prefs.GetInt("librarySortMode", 0), 0, 3);
        set => SetInt("librarySortMode", Math.Clamp(value, 0, 3));
    }

    // Cloud Diagnostic Telemetry Sync (Cloudflare Unified Hub v3 default + GitHub optional legacy)
    public bool CloudLogSyncEnabled {
        get => prefs.GetBoolean("cloudLogSyncEnabled", false);
        set => SetBool("cloudLogSyncEnabled", value);
    }

    /// <summary>
    /// 0 = Cloudflare Unified Diagnostics Hub v3 (recommended, reuses Live Bridge Worker + Keystore key),
    /// 1 = GitHub Repository Contents API (optional legacy fallback).
    /// </summary>
    public int CloudLogProviderMode {
        get => prefs.GetInt("cloudLogProviderMode", 0);
        set => SetInt("cloudLogProviderMode", Math.Clamp(value, 0, 1));
    }

    public string CloudLogRepo {
        get => prefs.GetString("cloudLogRepo", "guumachadooo/Cavern");
        set => SetString("cloudLogRepo", string.IsNullOrWhiteSpace(value) ? "guumachadooo/Cavern" : value.Trim());
    }

    /// <summary>
    /// 0 = dedicated 'diagnostics' branch (recommended, zero conflicts on master),
    /// 1 = 'master' branch (.agents/device_logs/cavernize_log.txt with [skip ci]).
    /// </summary>
    public int CloudLogBranchMode {
        get => prefs.GetInt("cloudLogBranchMode", 0);
        set => SetInt("cloudLogBranchMode", Math.Clamp(value, 0, 1));
    }

    public string CloudLogEncryptedToken {
        get => prefs.GetString("cloudLogEncToken", "");
        set => SetString("cloudLogEncToken", value ?? "");
    }

    public bool CloudLogAutoOnCrash {
        get => prefs.GetBoolean("cloudLogAutoCrash", true);
        set => SetBool("cloudLogAutoCrash", value);
    }

    public bool CloudLogAutoOnError {
        get => prefs.GetBoolean("cloudLogAutoError", false);
        set => SetBool("cloudLogAutoError", value);
    }

    public string CloudLogLastSyncUtc {
        get => prefs.GetString("cloudLogLastSyncUtc", "");
        set => SetString("cloudLogLastSyncUtc", value ?? "");
    }

    public string CloudLogLastSyncStatus {
        get => prefs.GetString("cloudLogLastSyncStatus", "");
        set => SetString("cloudLogLastSyncStatus", value ?? "");
    }

    // Intelligent On-Device Self-Checkup
    public bool AutoSelfCheckAfterUpdate {
        get => prefs.GetBoolean("autoSelfCheckAfterUpdate", true);
        set => SetBool("autoSelfCheckAfterUpdate", value);
    }

    public long LastSelfCheckBuildCode {
        get => prefs.GetLong("lastSelfCheckBuildCode", 0L);
        set => SetLong("lastSelfCheckBuildCode", value);
    }

    public string LastSelfCheckUtc {
        get => prefs.GetString("lastSelfCheckUtc", "");
        set => SetString("lastSelfCheckUtc", value ?? "");
    }

    public string LastSelfCheckSummary {
        get => prefs.GetString("lastSelfCheckSummary", "");
        set => SetString("lastSelfCheckSummary", value ?? "");
    }

    // Free Live Bridge v2 (Cloudflare Worker HTTPS URL + Keystore-encrypted Pair Secret + Standby Wake)
    public string LiveRelayUrl {
        get => prefs.GetString("liveRelayUrl", "");
        set => SetString("liveRelayUrl", (value ?? "").Trim());
    }

    public string LiveBridgeEncryptedPairSecret {
        get => prefs.GetString("liveBridgeEncPairSecret", "");
        set => SetString("liveBridgeEncPairSecret", value ?? "");
    }

    public bool LiveBridgeStandbyEnabled {
        get => prefs.GetBoolean("liveBridgeStandbyEnabled", false);
        set => SetBool("liveBridgeStandbyEnabled", value);
    }

    /// <summary>
    /// Enables Zero-Secret Ephemeral P-256 ECDH Smart Knock so AI Studio can ring this phone
    /// with a 6-char visual code and BiometricPrompt without pasting URLs or tokens.
    /// </summary>
    public bool LiveBridgeSmartKnockEnabled {
        get => prefs.GetBoolean("liveBridgeSmartKnockEnabled", true);
        set => SetBool("liveBridgeSmartKnockEnabled", value);
    }

    /// <summary>
    /// 0 = Read-Only Diagnostics (T0), 1 = Interactive Control &amp; QA (T1), 2 = Full + Visual/Tools (T2).
    /// </summary>
    public int LiveBridgeDefaultTier {
        get => prefs.GetInt("liveBridgeDefaultTier", 1);
        set => SetInt("liveBridgeDefaultTier", Math.Clamp(value, 0, 2));
    }

    public int LiveBridgeSessionMinutes {
        get => prefs.GetInt("liveBridgeSessionMinutes", 30);
        set => SetInt("liveBridgeSessionMinutes", Math.Clamp(value, 15, 60));
    }

    public string LastExplorerDirectory {
        get => prefs.GetString("lastExplorerDir", "");
        set => SetString("lastExplorerDir", value ?? "");
    }

    // Wave D (W53.4 / B10): One UI 9 Modular Editable Quick-Panel Layouts (Play & 3D Room)
    public string ModularPlayLayoutJson {
        get => prefs.GetString("modularPlayLayoutV1", "");
        set => SetString("modularPlayLayoutV1", value ?? "");
    }

    public string ModularRoomLayoutJson {
        get => prefs.GetString("modularRoomLayoutV1", "");
        set => SetString("modularRoomLayoutV1", value ?? "");
    }

    // Wave E (W53.5 / B12): Mobile ONNX Quantization (0=Auto, 1=FP32, 2=FP16, 3=W8A16) & QNN SoC Context Cache
    public int NeuralQuantizationModeIndex {
        get => prefs.GetInt("neuralQuantizationModeIdx", 0);
        set => SetInt("neuralQuantizationModeIdx", Math.Clamp(value, 0, 3));
    }

    public bool NeuralQnnContextCacheEnabled {
        get => prefs.GetBoolean("neuralQnnContextCacheEnabled", true);
        set => SetBool("neuralQnnContextCacheEnabled", value);
    }

    // Wave F (W53.6 / B13): Physical Transaural XTC Spatializer for Phone & External Stereo Speakers
    public bool TransauralXtcEnabled {
        get => prefs.GetBoolean("transauralXtcEnabled", false);
        set => SetBool("transauralXtcEnabled", value);
    }

    public int TransauralXtcPresetIndex {
        get => prefs.GetInt("transauralXtcPresetIdx", 0);
        set => SetInt("transauralXtcPresetIdx", Math.Clamp(value, 0, 4));
    }

    public float TransauralXtcStrength {
        get => prefs.GetFloat("transauralXtcStrength", 0.85f);
        set => SetFloat("transauralXtcStrength", Math.Clamp(value, 0f, 1f));
    }

    public bool TransauralXtcAutoBypassHeadphones {
        get => prefs.GetBoolean("transauralXtcAutoBypassHeadphones", true);
        set => SetBool("transauralXtcAutoBypassHeadphones", value);
    }

    public AppSettingsStore(Context context) {
        rawPrefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        prefs = new BatchAwareSharedPreferences(rawPrefs, activeBatch);
        string rawFfmpeg = prefs.GetString("ffmpegPath", "");
        string rawTruehdd = prefs.GetString("truehddPath", "");
        if ((!string.IsNullOrEmpty(rawFfmpeg) && string.IsNullOrEmpty(SanitizeBundledBinaryPath(rawFfmpeg))) ||
            (!string.IsNullOrEmpty(rawTruehdd) && string.IsNullOrEmpty(SanitizeBundledBinaryPath(rawTruehdd)))) {
            using ISharedPreferencesEditor ed = Edit();
            if (string.IsNullOrEmpty(SanitizeBundledBinaryPath(rawFfmpeg))) {
                ed.Remove("ffmpegPath");
            }
            if (string.IsNullOrEmpty(SanitizeBundledBinaryPath(rawTruehdd))) {
                ed.Remove("truehddPath");
            }
            ed.Apply();
        }
        CavernizeAndroid.Language.AndroidStrings.SyncCultureOverride(LanguageCode ?? "");
        MigrateLegacyAutoEqTargetDefault();
        EnforceQaMvsepBootLeaseGuard();
    }

    /// <summary>
    /// Always enabled automatically whenever the same-signature OmniAgent Companion app is installed
    /// (protected strictly by Android <c>protectionLevel="signature"</c> permission + certificate match).
    /// </summary>
    public bool OmniAgentIpcEnabled {
        get => true;
        set { }
    }

    public bool FilterStudioEnabled {
        get => prefs.GetBoolean("filterStudioEnabled", false);
        set => SetBool("filterStudioEnabled", value);
    }

    public bool FilterStudioNyquistMatched {
        get => prefs.GetBoolean("filterStudioNyquistMatched", true);
        set => SetBool("filterStudioNyquistMatched", value);
    }

    public string FilterStudioBandsJson {
        get => prefs.GetString("filterStudioBandsJson", "") ?? "";
        set => SetString("filterStudioBandsJson", value ?? "");
    }

    // W55.6 + W57.4: Listening/Workspace Presets, Remote SAF/Drive Cache & QuickEQ Room Calibration
    public string ActiveListeningPresetId {
        get => prefs.GetString("activeListeningPresetId", "custom") ?? "custom";
        set => SetString("activeListeningPresetId", string.IsNullOrWhiteSpace(value) ? "custom" : value.Trim());
    }

    public string ActiveWorkspacePresetId {
        get => prefs.GetString("activeWorkspacePresetId", "listener") ?? "listener";
        set => SetString("activeWorkspacePresetId", string.IsNullOrWhiteSpace(value) ? "listener" : value.Trim());
    }

    public string RemoteNeuralCacheTreeUri {
        get => prefs.GetString("remoteNeuralCacheTreeUri", "") ?? "";
        set => SetString("remoteNeuralCacheTreeUri", value ?? "");
    }

    public bool RemoteNeuralCacheAutoSync {
        get => prefs.GetBoolean("remoteNeuralCacheAutoSync", false);
        set => SetBool("remoteNeuralCacheAutoSync", value);
    }

    public bool QuickEqEnabled {
        get => prefs.GetBoolean("quickEqEnabled", false);
        set => SetBool("quickEqEnabled", value);
    }

    public int QuickEqTargetIndex {
        get => Math.Clamp(prefs.GetInt("quickEqTargetIdx", 0), 0, 3);
        set => SetInt("quickEqTargetIdx", Math.Clamp(value, 0, 3));
    }

    public string QuickEqLastSummary {
        get => prefs.GetString("quickEqLastSummary", "") ?? "";
        set => SetString("quickEqLastSummary", value ?? "");
    }

    public string QuickEqBandsJson {
        get => prefs.GetString("quickEqBandsJson", "") ?? "";
        set => SetString("quickEqBandsJson", value ?? "");
    }

    // W64.2: Floating In-App Diagnostic Flight Recorder
    public bool FloatingRecorderEnabled {
        get => prefs.GetBoolean("floatingRecorderEnabled", false);
        set => SetBool("floatingRecorderEnabled", value);
    }

    public bool FloatingRecorderIncludeDuplexInput {
        get => prefs.GetBoolean("floatingRecorderIncludeDuplexIn", false);
        set => SetBool("floatingRecorderIncludeDuplexIn", value);
    }

    public bool FloatingRecorderIncludeVoiceNarration {
        get => prefs.GetBoolean("floatingRecorderIncludeVoiceNarration", false);
        set => SetBool("floatingRecorderIncludeVoiceNarration", value);
    }

    public float FloatingRecorderPosXFrac {
        get => Math.Clamp(prefs.GetFloat("floatingRecorderPosXFrac", 1.0f), 0f, 1f);
        set => SetFloat("floatingRecorderPosXFrac", Math.Clamp(value, 0f, 1f));
    }

    public float FloatingRecorderPosYFrac {
        get => Math.Clamp(prefs.GetFloat("floatingRecorderPosYFrac", 0.24f), 0.06f, 0.88f);
        set => SetFloat("floatingRecorderPosYFrac", Math.Clamp(value, 0.06f, 0.88f));
    }

    ISharedPreferencesEditor Edit() => prefs.Edit();
}
