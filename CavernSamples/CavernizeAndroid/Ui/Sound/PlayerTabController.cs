using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern;
using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Orchestrates the 3D Stage PlayerTab page layout, active signal chain bar,
/// Quick Spatial Bento panel, Mixer card shell, and reusable slider/switch row helpers.
/// </summary>
public sealed class PlayerTabController {
    readonly MainUiContext ui;

    internal Button SignalChainDecoderPill { get; private set; }
    internal Button SignalChainUpmixPill { get; private set; }
    internal Button SignalChainLgsrPill { get; private set; }
    internal Button SignalChainRoomHrtfPill { get; private set; }
    internal Button SignalChainAutoEqLoudnessPill { get; private set; }
    internal LinearLayout BentoRow1 { get; private set; }
    internal bool? LastDistTileVisible { get; set; }
    internal TextView RoomBinauralProfileText { get; private set; }
    internal OneUiSeekBar SeekBarLfe { get; private set; }
    internal OneUiInlineSelector RolloffSelector { get; private set; }
    internal Action RefreshBentoTilesUi { get; set; }

    StageXRayControlsController XRayCtrl => ui.Controllers.GetOrCreate(() => new StageXRayControlsController(ui));
    StageMixerRowController StageMixerCtrl => ui.Controllers.GetOrCreate(() => new StageMixerRowController(ui));
    Room3DSceneController Room3DCtrl => ui.Controllers.GetOrCreate(() => new Room3DSceneController(ui));
    RoomTransportAndTelemetryController TransportCtrl => ui.Controllers.GetOrCreate(() => new RoomTransportAndTelemetryController(ui));

    public PlayerTabController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout BuildPlayerTab() {
        LinearLayout page = new(ui.Activity) { Orientation = Orientation.Vertical };
        page.SetPadding(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(116));

        // 0. Live Tappable Active Signal Chain Bar (WorkspaceSourceBar is hoisted stationary above contentFrame)
        HorizontalScrollView signalChainBar = BuildActiveSignalChainBar();
        page.AddView(signalChainBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 1. 3D Room Simulator Card (One UI 9 Frosted Surface)
        LinearLayout roomCard = Room3DCtrl.BuildRoomSimulatorCard();
        page.AddView(roomCard);

        // 1B. Compact 1-Row Mini Transport & Master Strip (keeps 3D Room canvas above the fold without 5-card vertical bloat)
        LinearLayout miniTransportStrip = TransportCtrl.BuildMiniTransportStrip();
        page.AddView(miniTransportStrip);

        // 1C. W13/W55.4 Studio Spatial X-Ray Inspector Card (Pro/Lab-gated so 3D Stage stays focused on 3 essential zones)
        LinearLayout xrayCard = XRayCtrl.BuildSpatialXRayInspectorCard();
        XRayCtrl.XrayInspectorCardRef = xrayCard;
        xrayCard.Visibility = ui.Settings.SearchPro.IsSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        page.AddView(xrayCard);

        // 3. One UI 9 Quick Spatial Panel Card (1x2 Bento Toggles + Fat Dynamic Capsules + In-App Rolloff Selector)
        LinearLayout quickCard = BuildQuickSpatialPanelCard();
        page.AddView(quickCard);

        // 4. Live Channel & 3D Object Mixer Card (Filter buttons visibly toggle Solo state)
        LinearLayout mixerCard = BuildMixerCard();
        page.AddView(mixerCard);

        ui.Shell.Modular.RegisterRoomModularBlocks(page, signalChainBar, roomCard, miniTransportStrip, xrayCard, quickCard, mixerCard);
        StageMixerCtrl.RefreshFilterButtonsUi();
        Room3DCtrl.RefreshNeuralPrepUi();
        RefreshSignalChainBarUi();
        return page;
    }

    LinearLayout BuildQuickSpatialPanelCard() {
        LinearLayout quickCard = ui.Shell.Helpers.Card(ui.S["QuickPanelTitle"], OneUiIconType.Sliders, OneUiTheme.IconAtmosUpmix);

        BentoRow1 = ui.Shell.Helpers.HRow();
        BentoRow1.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));

        var tileHrtf = CreateBentoToggle(
            OneUiIconType.Headphones, ui.S["BentoHrtf"],
            () => ui.Store.HeadphoneVirtualizer,
            ui.Shell.RoomSignal.ToggleActiveOutputSpatialization,
            OneUiTheme.IconSpatial,
            helpBody: ui.S["TipHrtf"]);

        var tileDist = CreateBentoActionTile(
            OneUiIconType.Distance, ui.S["BentoDist"],
            () => Services.BinauralProfileService.GetActiveDistanceShortText(ui.Store, ui.S),
            () => ui.Store.HeadphoneVirtualizer,
            ui.Settings.Binaural.CycleThKolnDistance,
            OneUiTheme.IconSliderMedia,
            helpBody: ui.S["TipDistSim"]);

        var tileSpeakerXtc = CreateBentoToggle(
            OneUiIconType.Speaker, ui.S["BentoSpeakerXtc"],
            () => ui.Store.TransauralXtcEnabled,
            ui.Shell.RoomSignal.ToggleActiveOutputSpatialization,
            OneUiTheme.IconSpatial,
            helpBody: ui.S["TipBentoSpeakerXtc"]);

        BentoRow1.AddView(tileHrtf.view, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        BentoRow1.AddView(tileDist.view, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        BentoRow1.AddView(tileSpeakerXtc.view, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        quickCard.AddView(BentoRow1);

        LinearLayout roomProfRow = ui.Shell.Helpers.HRow();
        ui.Shell.RoomSignal.RoomProfRowRef = roomProfRow;
        roomProfRow.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
        roomProfRow.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
        OneUiTheme.AttachRecoil(roomProfRow, 0.98f);
        roomProfRow.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Headphones, OneUiTheme.IconSpatial),
            new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(17), ui.Shell.Helpers.Dp(17)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        RoomBinauralProfileText = ui.Shell.Helpers.Label(Services.BinauralProfileService.GetActiveDisplayTitle(ui.Store, ui.S), 12.5f, ui.ColText);
        RoomBinauralProfileText.SetIncludeFontPadding(false);
        RoomBinauralProfileText.Typeface = OneUiTheme.GetAppleFontMedium(ui.Activity);
        RoomBinauralProfileText.SetSingleLine(true);
        RoomBinauralProfileText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        roomProfRow.AddView(RoomBinauralProfileText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        roomProfRow.AddView(new OneUiIconView(ui.Activity, OneUiIconType.ChevronDown, OneUiTheme.TextSub), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(15), ui.Shell.Helpers.Dp(15)));
        roomProfRow.Click += (_, _) => ui.Settings.Binaural.ShowBinauralProfileSelectorDialog();
        quickCard.AddView(roomProfRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(10) });
        quickCard.AddView(ui.Shell.RoomSignal.BuildRoomSpeakerXtcQuickRow(), new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = ui.Shell.Helpers.Dp(10) });

        RefreshBentoTilesUi = () => ui.Shell.RoomSignal.SyncRoomBentoOutputUi(tileHrtf, tileDist, tileSpeakerXtc);
        RefreshBentoTilesUi();

        (SeekBarLfe, _) = AddSliderRow(quickCard, ui.S["LfeVol"], 0, 200, (int)Math.Round(ui.Store.LfeVolume * 100), v => {
            float vol = v / 100f;
            ui.Store.LfeVolume = vol;
            ui.PlayerEngine.LFEVolume = vol;
        }, "%", defaultValue: 100);

        ui.Shell.Helpers.AddDivider(quickCard);
        RolloffSelector = new OneUiInlineSelector(ui.Activity, ui.S["RolloffLabel"]);
        string[] rolloffNames = [ui.S["RolloffDisabled"], ui.S["RolloffLogarithmic"], ui.S["RolloffLinear"], ui.S["RolloffReal"]];
        RolloffSelector.SetItems(rolloffNames, Math.Clamp(ui.Store.VolumeRolloffIndex, 0, 3));
        RolloffSelector.SelectionChanged += pos => {
            ui.Store.VolumeRolloffIndex = pos;
            ui.PlayerEngine.VolumeRolloff = (Rolloffs)pos;
        };
        quickCard.AddView(ui.Shell.Helpers.WrapControlWithHelp(RolloffSelector, ui.S["RolloffLabel"].TrimEnd(':'), ui.S["TipRolloff"]));
        return quickCard;
    }

    LinearLayout BuildMixerCard() {
        LinearLayout mixerCard = ui.Shell.Helpers.Card(ui.S["MixerTitle"], OneUiIconType.Queue, OneUiTheme.IconStudioExport);
        StageMixerCtrl.MixerCardRef = mixerCard;

        HorizontalScrollView filterScroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout filterRow = ui.Shell.Helpers.HRow();
        StageMixerCtrl.FilterAllBtn = XRayCtrl.FilterBtn(ui.S["FilterAll"], StageMixerCtrl.ClearAllSoloFilters);
        StageMixerCtrl.Filter3DBtn = XRayCtrl.FilterBtn(ui.S["Filter3DOnly"], () => StageMixerCtrl.ToggleCategorySolo(item => item.IsDynamicObject, flag => {
            ui.Store.MuteBed = flag;
            ui.PlayerEngine.MuteBed = flag;
        }));
        StageMixerCtrl.FilterStemsMicBtn = XRayCtrl.FilterBtn(ui.S["FilterStemsMicOnly"], () => StageMixerCtrl.ToggleCategorySolo(
            item => item.Layer == SourceLayer.NeuralStem || item.Layer == SourceLayer.RestoredResidual || item.Layer == SourceLayer.LiveMicrophone,
            _ => { }));
        StageMixerCtrl.FilterHeightBtn = XRayCtrl.FilterBtn(ui.S["FilterHeightOnly"], StageMixerCtrl.ToggleDynamicCeilingFilter);
        StageMixerCtrl.FilterBedsBtn = XRayCtrl.FilterBtn(ui.S["FilterBedsOnly"], () => StageMixerCtrl.ToggleCategorySolo(item => item.IsBed, flag => {
            ui.PlayerEngine.OnlyBeds = flag;
        }));
        filterRow.AddView(StageMixerCtrl.FilterAllBtn);
        filterRow.AddView(StageMixerCtrl.Filter3DBtn);
        filterRow.AddView(StageMixerCtrl.FilterStemsMicBtn);
        filterRow.AddView(StageMixerCtrl.FilterHeightBtn);
        filterRow.AddView(StageMixerCtrl.FilterBedsBtn);
        filterScroll.AddView(filterRow);
        mixerCard.AddView(filterScroll);

        // W18 Live Neural 3D Stems / Karaoke Prep bar (non-blocking background ONNX + Slot 7B cache)
        LinearLayout neuralPrepRow = ui.Shell.Helpers.HRow();
        neuralPrepRow.SetGravity(GravityFlags.CenterVertical);
        neuralPrepRow.SetPadding(0, ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(2));
        TextView statusTv = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSub);
        statusTv.SetSingleLine(true); statusTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        statusTv.Click += (_, _) => ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog();
        Room3DCtrl.RoomNeuralStatusText = statusTv;
        neuralPrepRow.AddView(statusTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

        Button prepBtn = ui.Shell.Helpers.PillButton(ui.S["NeuralPrep3DBtn"], () => {
            CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
            if (active == null || !active.Supported) {
                if (Room3DCtrl.RoomNeuralStatusText != null) {
                    Room3DCtrl.RoomNeuralStatusText.Text = ui.S["NeuralPrepNoTrackToast"];
                    Room3DCtrl.RoomNeuralStatusText.SetTextColor(OneUiTheme.FunctionalOrange);
                }
                Toast.MakeText(ui.Activity, ui.S["NeuralPrepNoTrackToast"], ToastLength.Short).Show();
                return;
            }
            if (!ui.ShellState.isNeuralPrepRunning && ui.PlayerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems == true) {
                int stemCnt = ui.PlayerEngine.NeuralStage.ActiveSpatialUpmixTrack?.Stems?.Count ?? 0;
                Toast.MakeText(ui.Activity, string.Format(ui.S["NeuralPrepCacheHitToast"], stemCnt), ToastLength.Short).Show();
                StageMixerCtrl.ToggleCategorySolo(
                    item => item.Layer == SourceLayer.NeuralStem || item.Layer == SourceLayer.RestoredResidual || item.Layer == SourceLayer.LiveMicrophone,
                    _ => { });
                return;
            }
            ui.Neural.Prep.PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.StemSeparation);
        });
        prepBtn.TextSize = 11.2f;
        prepBtn.SetSingleLine(true);
        prepBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        prepBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6));
        Room3DCtrl.RoomNeuralPrepBtn = prepBtn;
        neuralPrepRow.AddView(prepBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            RightMargin = ui.Shell.Helpers.Dp(6)
        });

        Button roomAiSettingsBtn = ui.Shell.Helpers.PillButton(ui.S["OpenAiSettingsShortBtn"], () => ui.Settings.HubNav.JumpToSettingsCategory(2));
        roomAiSettingsBtn.TextSize = 11f;
        roomAiSettingsBtn.SetSingleLine(true);
        roomAiSettingsBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6));
        neuralPrepRow.AddView(roomAiSettingsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        mixerCard.AddView(neuralPrepRow);

        LinearLayout mixerContainer = new(ui.Activity) { Orientation = Orientation.Vertical };
        mixerContainer.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
        StageMixerCtrl.MixerContainer = mixerContainer;
        mixerCard.AddView(mixerContainer);
        return mixerCard;
    }

    public void ToggleRoomHrtfVirtualizer() => ui.Shell.RoomSignal.ToggleActiveOutputSpatialization();

    public HorizontalScrollView BuildActiveSignalChainBar() {
        HorizontalScrollView scroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout row = ui.Shell.Helpers.HRow();
        row.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2));

        Button MakeStagePill(string text, Action onTapWhenTrackLoaded) {
            Button b = ui.Shell.Helpers.PillButton(text, () => {
                CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
                if (ui.Host.LoadedFile == null || active == null || !active.Supported) {
                    Toast.MakeText(ui.Activity, ui.S["SignalChainNoTrackToast"], ToastLength.Short).Show();
                    return;
                }
                onTapWhenTrackLoaded?.Invoke();
            });
            b.TextSize = 11.2f;
            b.SetSingleLine(true);
            b.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            b.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
            b.SetPadding(ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(5), ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(5));
            return b;
        }

        void AddChainArrow() {
            TextView arr = ui.Shell.Helpers.Label("→", 11f, OneUiTheme.TextMuted);
            arr.SetIncludeFontPadding(false);
            arr.SetSingleLine(true);
            arr.SetPadding(ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4), 0);
            row.AddView(arr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        }

        SignalChainDecoderPill = MakeStagePill(ui.S["SignalChainDecoderIdle"], ui.Shell.Explorer.ShowTechnicalStreamDialog);
        SignalChainUpmixPill = MakeStagePill(ui.S["SignalChainUpmixDirect"], () => {
            if (ui.Music.NowPlayingSheet.Stage3dScrollView is ScrollView roomScroll && StageMixerCtrl.MixerCardRef != null) {
                roomScroll.SmoothScrollTo(0, Math.Max(0, StageMixerCtrl.MixerCardRef.Top - ui.Shell.Helpers.Dp(12)));
            }
            if (!ui.ShellState.isNeuralPrepRunning && !(ui.PlayerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems ?? false)) {
                ui.Neural.Prep.PrepareActiveTrackNeuralStemsAsync(NeuralPipelineGoal.StemSeparation);
            }
        });
        SignalChainLgsrPill = MakeStagePill(ui.S["SignalChainLgsrIdle"], () => {
            if (ui.PlayerEngine != null) {
                ui.PlayerEngine.LgsrBypassed = !ui.PlayerEngine.LgsrBypassed;
                XRayCtrl.EnsureXRayInspectorExpanded();
                XRayCtrl.RefreshSpatialXRayHud();
                ui.Settings.NeuralCache.RefreshLgsrUi();
                RefreshSignalChainBarUi();
            }
        });
        SignalChainRoomHrtfPill = MakeStagePill(ui.S["SignalChainHrtfDirect"], ui.Shell.RoomSignal.OpenActiveOutputSpatializationSheet);
        SignalChainAutoEqLoudnessPill = MakeStagePill(ui.S["SignalChainEqLoudIdle"], () => { ui.Music.NowPlayingSheet.CloseNowPlayingSheet(); ui.Settings.HubNav.SwitchToSettingsCategory(3); });

        row.AddView(SignalChainDecoderPill);
        AddChainArrow();
        row.AddView(SignalChainUpmixPill);
        AddChainArrow();
        row.AddView(SignalChainLgsrPill);
        AddChainArrow();
        row.AddView(SignalChainRoomHrtfPill);
        AddChainArrow();
        row.AddView(SignalChainAutoEqLoudnessPill);

        scroll.AddView(row);
        return scroll;
    }

    public void RefreshSignalChainBarUi() {
        if (ui.ShellState.uiDestroyed || SignalChainDecoderPill == null) {
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        bool hasTrack = ui.Host.LoadedFile != null && active != null && active.Supported;

        void StyleStagePill(Button b, string text, bool isStageActive, Color accent) {
            if (b == null) {
                return;
            }
            b.Text = text;
            b.Background = isStageActive
                ? OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.WithAlpha(accent, 74), OneUiTheme.PillCornerDp, OneUiTheme.WithAlpha(accent, 180))
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            b.SetTypeface(null, isStageActive ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            b.SetTextColor(isStageActive ? ui.ColText : OneUiTheme.TextSecondary);
        }

        string decLabel = hasTrack
            ? string.Format(ui.S["SignalChainDecoderFmt"], active.FormatHeader)
            : ui.S["SignalChainDecoderIdle"];
        StyleStagePill(SignalChainDecoderPill, decLabel, hasTrack, OneUiTheme.IconSliderMedia);

        bool hasStems = ui.PlayerEngine?.NeuralStage?.HasPlayableSeparatedStems == true;
        int stemCnt = ui.PlayerEngine?.NeuralStage?.ActiveSeparatedTrack?.Stems?.Count ?? 0;
        string upmixLabel;
        bool upmixActive = false;
        if (ui.ShellState.isNeuralPrepRunning) {
            upmixLabel = string.Format(ui.S["NeuralPrepBusyFmt"], ui.ShellState.neuralPrepProgress);
            upmixActive = true;
        } else if (hasStems) {
            upmixLabel = string.Format(ui.S["SignalChainUpmixAiActive"], stemCnt);
            upmixActive = true;
        } else if (ui.Store?.CavernizeUpmix == true) {
            upmixLabel = ui.S["SignalChainUpmixCavernize"];
            upmixActive = true;
        } else if (ui.Store?.MatrixUpmixing == true) {
            upmixLabel = ui.S["SignalChainUpmixMatrix"];
            upmixActive = true;
        } else {
            upmixLabel = ui.S["SignalChainUpmixDirect"];
        }
        StyleStagePill(SignalChainUpmixPill, upmixLabel, hasTrack && upmixActive, OneUiTheme.IconAtmosUpmix);

        bool lgsrLive = ui.PlayerEngine?.LgsrDiagnostics.IsActivePreHrtf == true;
        bool lgsrByp = ui.PlayerEngine?.LgsrBypassed == true;
        string lgsrLabel = lgsrByp
            ? ui.S["SignalChainLgsrBypass"]
            : (lgsrLive ? ui.S["SignalChainLgsrActive"] : (ui.Store?.LgsrEnabled == true ? ui.S["SignalChainLgsrIdle"] : ui.S["SignalChainLgsrOff"]));
        StyleStagePill(SignalChainLgsrPill, lgsrLabel, hasTrack && !lgsrByp && (lgsrLive || ui.Store?.LgsrEnabled == true), OneUiTheme.IconStemsCalib);

        string spatialLabel = ui.Shell.RoomSignal.GetRoomSignalChainSpatialLabel(out bool spatialActive);
        StyleStagePill(SignalChainRoomHrtfPill, spatialLabel, spatialActive, OneUiTheme.IconSpatial);

        bool autoEqOn = ui.Store?.AutoEqEnabled == true && !string.IsNullOrEmpty(ui.Store.AutoEqProfileId);
        bool loudOn = ui.Store?.Iso226Enabled == true || (ui.Store?.LoudnessNormModeIndex ?? 0) > 0 || ui.Store?.DialogEnhancementEnabled == true;
        string eqLoudLabel = (autoEqOn && loudOn)
            ? ui.S["SignalChainEqLoudActive"]
            : (autoEqOn ? ui.S["SignalChainEqActive"] : (loudOn ? ui.S["SignalChainLoudActive"] : ui.S["SignalChainEqLoudIdle"]));
        StyleStagePill(SignalChainAutoEqLoudnessPill, eqLoudLabel, autoEqOn || loudOn, OneUiTheme.IconStudioExport);
    }

    (LinearLayout view, Action refresh) CreateBentoToggle(
        OneUiIconType iconType,
        string title,
        Func<bool> getState,
        Action onToggle,
        Color activeColor,
        string helpBody = null) {
        LinearLayout tile = ui.Shell.Helpers.HRow();
        tile.SetMinimumHeight(ui.Shell.Helpers.Dp(62));
        tile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10));
        OneUiTheme.AttachRecoil(tile, 0.95f);

        OneUiIconBadge badge = OneUiTheme.CreateVectorIconBadge(ui.Activity, iconType, activeColor, 34);
        LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView titleTv = ui.Shell.Helpers.Label(title, 12.5f, ui.ColText);
        titleTv.SetIncludeFontPadding(false);
        titleTv.SetTypeface(null, TypefaceStyle.Bold);
        titleTv.SetSingleLine(true);
        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        TextView stateTv = ui.Shell.Helpers.Label("", 11f, OneUiTheme.TextSub);
        stateTv.SetSingleLine(true);
        stateTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        col.AddView(titleTv);
        col.AddView(stateTv);

        tile.AddView(badge, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(34), ui.Shell.Helpers.Dp(34)) { RightMargin = ui.Shell.Helpers.Dp(9) });
        tile.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        if (!string.IsNullOrEmpty(helpBody)) {
            tile.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(title, helpBody), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)) { LeftMargin = ui.Shell.Helpers.Dp(4) });
        }

        void Refresh() {
            bool on = getState();
            Color tileTint = on
                ? Color.Argb(92, activeColor.R, activeColor.G, activeColor.B)
                : OneUiTheme.SurfaceSubTile;
            tile.Background = OneUiTheme.CreateGlassCardDrawable(
                ui.Activity,
                tileTint,
                OneUiTheme.TileCornerDp,
                on ? activeColor : null);
            badge.UpdateColors(on ? activeColor : OneUiTheme.ControlStroke, ui.ColText, solidOverride: on);
            stateTv.Text = on ? ui.S["StatusOnTag"] : ui.S["StatusOffTag"];
            stateTv.SetTextColor(on ? ui.ColText : OneUiTheme.TextMuted);
        }

        tile.Click += (_, _) => {
            onToggle();
            Refresh();
            RefreshBentoTilesUi?.Invoke();
        };

        Refresh();
        return (tile, Refresh);
    }

    (LinearLayout view, Action refresh) CreateBentoActionTile(
        OneUiIconType iconType,
        string title,
        Func<string> getSubtitle,
        Func<bool> getActive,
        Action onClick,
        Color activeColor,
        string helpBody = null) {
        LinearLayout tile = ui.Shell.Helpers.HRow();
        tile.SetMinimumHeight(ui.Shell.Helpers.Dp(62));
        tile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10));
        OneUiTheme.AttachRecoil(tile, 0.95f);

        OneUiIconBadge badge = OneUiTheme.CreateVectorIconBadge(ui.Activity, iconType, activeColor, 34);
        LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView titleTv = ui.Shell.Helpers.Label(title, 12.5f, ui.ColText);
        titleTv.SetIncludeFontPadding(false);
        titleTv.SetTypeface(null, TypefaceStyle.Bold);
        titleTv.SetSingleLine(false);
        titleTv.SetMaxLines(2);
        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        TextView stateTv = ui.Shell.Helpers.Label("", 10.8f, OneUiTheme.TextSub);
        stateTv.SetSingleLine(true);
        stateTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        col.AddView(titleTv);
        col.AddView(stateTv);

        tile.AddView(badge, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(34), ui.Shell.Helpers.Dp(34)) { RightMargin = ui.Shell.Helpers.Dp(9) });
        tile.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        if (!string.IsNullOrEmpty(helpBody)) {
            tile.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(title, helpBody), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)) { LeftMargin = ui.Shell.Helpers.Dp(4) });
        }

        void Refresh() {
            bool on = getActive();
            Color tileTint = on
                ? Color.Argb(78, activeColor.R, activeColor.G, activeColor.B)
                : OneUiTheme.SurfaceSubTile;
            tile.Background = OneUiTheme.CreateGlassCardDrawable(
                ui.Activity,
                tileTint,
                OneUiTheme.TileCornerDp,
                on ? OneUiTheme.WithAlpha(activeColor, 175) : null);
            badge.UpdateColors(on ? activeColor : OneUiTheme.ControlStroke, ui.ColText, solidOverride: on);
            string nextSub = getSubtitle();
            bool textChanged = !string.IsNullOrEmpty(stateTv.Text) && !string.Equals(stateTv.Text, nextSub, StringComparison.Ordinal);
            stateTv.Text = nextSub;
            stateTv.SetTextColor(on ? ui.ColText : OneUiTheme.TextMuted);
            if (textChanged && tile.IsLaidOut) {
                stateTv.Animate()?.Cancel();
                stateTv.Alpha = 0.35f;
                stateTv.TranslationY = ui.Shell.Helpers.Dp(3);
                stateTv.Animate()
                    .Alpha(1f)
                    .TranslationY(0f)
                    .SetDuration(190)
                    .SetInterpolator(CavernizeAndroid.Ui.Shell.NavigationShellController.CreateOneUiEase())
                    .Start();
            }
        }

        tile.Click += (_, _) => onClick?.Invoke();
        Refresh();
        return (tile, Refresh);
    }

    public (OneUiSeekBar bar, TextView valLabel) AddSliderRow(
        LinearLayout parent,
        string label,
        int min,
        int max,
        int initial,
        Action<int> onChanged,
        string suffix = "",
        bool useBlue = false,
        int? defaultValue = null,
        string helpBody = null) {
        int def = defaultValue ?? initial;
        OneUiSeekBar bar = new(ui.Activity) {
            Max = max - min,
            Progress = Math.Clamp(initial - min, 0, max - min),
            DefaultProgress = Math.Clamp(def - min, 0, max - min),
            HasDefaultReset = true,
            LabelText = label,
            ValueText = $"{initial}{suffix}",
            UseBlueAccent = useBlue
        };
        bar.ProgressChanged += (_, e) => {
            int val = e.Progress + min;
            bar.ValueText = $"{val}{suffix}";
            bar.Invalidate();
            if (e.FromUser) {
                onChanged?.Invoke(val);
            }
        };
        bar.UserProgressChanged += prog => {
            int val = prog + min;
            bar.ValueText = $"{val}{suffix}";
            bar.Invalidate();
            onChanged?.Invoke(val);
        };
        bar.ResetRequested += prog => {
            int val = prog + min;
            bar.ValueText = $"{val}{suffix}";
            bar.Invalidate();
            onChanged?.Invoke(val);
        };
        if (string.IsNullOrEmpty(helpBody)) {
            parent.AddView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        } else {
            parent.AddView(ui.Shell.Helpers.WrapControlWithHelp(bar, label, helpBody, bottomMarginDp: 8));
        }
        return (bar, null);
    }

    public Switch AddSwitchRow(LinearLayout parent, string label, bool initial, Action<bool> onChanged, string helpBody = null) {
        LinearLayout row = ui.Shell.Helpers.HRow();
        row.SetPadding(0, ui.Shell.Helpers.Dp(7), 0, ui.Shell.Helpers.Dp(7));
        TextView lbl = ui.Shell.Helpers.Label(label, 13.5f, ui.ColText);
        OneUiSwitch sw = new(ui.Activity) {
            Checked = initial
        };
        sw.CheckedChange += (_, e) => onChanged?.Invoke(e.IsChecked);
        lbl.Click += (_, _) => sw.Checked = !sw.Checked;

        row.AddView(lbl, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        if (!string.IsNullOrEmpty(helpBody)) {
            View helpBtn = ui.Shell.Helpers.CreateInlineHelpBtn(label, helpBody);
            row.AddView(helpBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(26), ui.Shell.Helpers.Dp(26)) { LeftMargin = ui.Shell.Helpers.Dp(6), RightMargin = ui.Shell.Helpers.Dp(8) });
        } else {
            lbl.SetPadding(0, 0, ui.Shell.Helpers.Dp(10), 0);
        }
        row.AddView(sw, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        parent.AddView(row);
        return sw;
    }
}
