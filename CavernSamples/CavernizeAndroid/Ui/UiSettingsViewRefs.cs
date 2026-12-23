using Android.Widget;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>Shared Settings widget references and async operation state across modular Settings controllers.</summary>
public sealed class UiSettingsViewRefs {
    public TextView cloudLogStatusText { get; set; }
    public TextView liveBridgeStatusText { get; set; }
    public Button cloudLogUploadBtn { get; set; }
    public Button liveBridgeToggleBtn { get; set; }
    public Button liveBridgeCopyBtn { get; set; }
    public Switch liveBridgeStandbySwitch { get; set; }
    public TextView logPathInfoText, selfCheckStatusText, omniBridgeStatusText, floatingRecorderStatusText;
    public Button selfCheckQuickBtn, selfCheckFullBtn, selfCheckUltraBtn, omniBridgeOpenBtn, floatingRecorderManageBtn;
    public Switch floatingRecorderEnableSwitch, floatingRecorderDuplexSwitch;
    public bool isCloudLogUploading, isSelfCheckRunning, isLiveBridgeBusy;
    public int cachedFlightRecCount = -1, flightRecRefreshGen;
    public TextView settingsBinauralTitleText, settingsBinauralSubText, settingsAutoEqTitleText, settingsAutoEqSubText, settingsAudioDeviceText, audioOutputDiagText, headTrackingStatusText, headphoneCalibBypassHintText;
    public Switch autoEqEnabledSwitch, autoEqDoubleEqGuardSwitch, autoEqAutoSwitchDeviceSwitch, lowLatencyAudioSwitch, usbDacNativeSrSwitch, headTrackingEnabledSwitch, headTrackingAutoRecenterSwitch, headTrackingLockRollSwitch, speakerVirtSwitch;
    public OneUiInlineSelector autoEqTargetSelector, headTrackerSourceSelector;
    public OneUiSeekBar headTrackingPredictBar;
    public Button headTrackingOscPortBtn, filtersBtn;
    public LinearLayout headphoneOnlyCalibGroup;
    public Switch proAudioEnabledSwitch, proAudioLiveMicSwitch;
    public OneUiInlineSelector proAudioPathSelector, proAudioBufferSelector, proAudioSrSelector, proAudioMicRouteSelector;
    public OneUiSeekBar proAudioMicGainBar, proAudioMicMonitorBar;
    public TextView proAudioStatusText, proAudioTelemetryText;
    public Button proAudioGrantUsbBtn, proAudioScarlettBtn, proAudioVocalChainBtn;
    public Switch ismRoomEnabledSwitch, nearFieldEnabledSwitch, airAbsorptionEnabledSwitch, biometricItdSwitch, hptfNotchSwitch;
    public OneUiInlineSelector ismRoomPresetSelector, ismWallMaterialSelector, ismOrderSelector, magLsModeSelector, magLsCutoffSelector;
    public OneUiSeekBar ismLevelBar, airTempBar, airHumidityBar, headWidthBar, manualItdBar, hptfFreqBar, hptfGainBar, hptfQBar;
    public TextView externalizationStatusText, personalizationStatusText;
    public CancellationTokenSource calibrationAudioCts;
    public int personalizationRebuildSeq;
    public LinearLayout slot5aCardRef, slot5bCardRef, xtcCardRef, externalizationDetailsSection;
    public TextView neuralRuntimeStatusText, neuralPlanSummaryText, mvsepStatusText, neuralTrackCacheSavingsText, lgsrStatusText;
    public Button neuralRuntimeCheckBtn, neuralModelsBtn, mvsepConfigBtn, neuralBrowseTrackCacheBtn, neuralModelPickerBtn, lgsrAbBypassBtn;
    public OneUiInlineSelector neuralProviderSelector, neuralExecBackendSelector, neuralComputeBudgetSelector, neuralOrchestrationSelector, neuralStudioBundleSelector, neuralEnsembleSelector, neuralUpmixModeSelector, neuralTrackCacheCompSelector, neuralTrackCacheCapSelector;
    public OneUiSeekBar neuralOverlapBar, karaokeVocalLevelBar, lgsrFusionBar;
    public Switch neuralTtaSwitch, neuralPhaseFixSwitch, neuralConservationSwitch, neuralTrackCacheEnabledSwitch, spatialKaraokeSwitch, karaokePreserveBackingSwitch, karaokeLosslessTwinSwitch;
    public Switch lgsrEnabledSwitch, lgsrAutoDiscoverSwitch, lgsrEnvelopeLockSwitch, lgsrClippingGuardSwitch, lgsrBitstreamGuideSwitch, lgsrRejectFakeSwitch, lgsrTier3CleanupSwitch;
}
