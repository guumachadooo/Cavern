using System.Numerics;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Spatial;
using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages the Pro/Lab Spatial X-Ray inspector card, spectral band selector,
/// acoustic propagation delay toggle, bypass switches, and live HUD telemetry.
/// </summary>
public sealed class StageXRayControlsController {
    readonly MainUiContext ui;

    internal LinearLayout XrayInspectorCardRef { get; set; }
    internal LinearLayout XrayInspectorBody { get; private set; }
    internal Button XrayInspectorToggleBtn { get; private set; }
    internal Button XrayProTelemetryToggleBtn { get; private set; }
    internal LinearLayout XrayProTelemetryContainer { get; private set; }
    internal TextView XrayEssentialSummaryTv { get; private set; }
    internal bool IsProTelemetryExpanded { get; private set; }
    internal TextView XraySoundfieldMetricsTv { get; private set; }
    internal TextView XrayLgsrMetricsTv { get; private set; }
    internal TextView XrayVocalMetricsTv { get; private set; }
    internal Button XrayLgsrBypassBtn { get; private set; }
    internal Button XrayVocalBypassBtn { get; private set; }
    internal Switch XrayOverlaySwitch { get; private set; }
    internal Button[] XrayBandBtns { get; private set; }

    PlayerTabController PlayerTabCtrl => ui.Controllers.GetOrCreate(() => new PlayerTabController(ui));
    Room3DSceneController Room3DCtrl => ui.Controllers.GetOrCreate(() => new Room3DSceneController(ui));

    public StageXRayControlsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public Button FilterBtn(string text, Action onClick) {
        Button b = ui.Shell.Helpers.PillButton(text, onClick);
        b.TextSize = 12f;
        b.SetPadding(ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(13), ui.Shell.Helpers.Dp(7));
        b.SetMinimumHeight(ui.Shell.Helpers.Dp(38));
        b.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            RightMargin = ui.Shell.Helpers.Dp(6)
        };
        return b;
    }

    /// <summary>
    /// Toggles the advanced Spatial X-Ray telemetry inspector inside 3D Stage (Pro/Lab only).
    /// </summary>
    public void Refresh3DStageProVisibility() {
        if (XrayInspectorCardRef != null) {
            XrayInspectorCardRef.Visibility = ui.Settings.SearchPro.IsSettingsProMode ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    public void EnsureXRayInspectorExpanded() {
        if (!ui.Store.RoomXRayInspectorExpanded) {
            ui.Store.RoomXRayInspectorExpanded = true;
            if (XrayInspectorBody != null) {
                ui.Shell.Explorer.SetExpandedWithAnimation(XrayInspectorBody, true);
            }
            if (XrayInspectorToggleBtn != null) {
                XrayInspectorToggleBtn.Text = ui.S["XRayInspectorHideBtn"];
            }
        }
    }

    public LinearLayout BuildSpatialXRayInspectorCard() {
        LinearLayout card = ui.Shell.Helpers.Card();

        LinearLayout hdr = ui.Shell.Helpers.HRow();
        hdr.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
        hdr.AddView(OneUiTheme.CreateVectorIconBadge(ui.Activity, OneUiIconType.Sliders, OneUiTheme.IconStemsCalib, 30));
        TextView titleTv = ui.Shell.Helpers.SectionTitle(ui.S["XRayInspectorTitle"]);
        titleTv.SetSingleLine(false);
        titleTv.SetMaxLines(2);
        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        titleTv.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
        hdr.AddView(titleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        bool expanded = ui.Store.RoomXRayInspectorExpanded || ui.Store.RoomXRayOverlayEnabled;
        if (expanded && !ui.Store.RoomXRayInspectorExpanded) {
            ui.Store.RoomXRayInspectorExpanded = true;
        }
        XrayInspectorToggleBtn = ui.Shell.Helpers.PillButton(expanded ? ui.S["XRayInspectorHideBtn"] : ui.S["XRayInspectorShowBtn"], () => {
            bool next = !ui.Store.RoomXRayInspectorExpanded;
            ui.Store.RoomXRayInspectorExpanded = next;
            ui.Shell.Explorer.SetExpandedWithAnimation(XrayInspectorBody, next);
            XrayInspectorToggleBtn.Text = next ? ui.S["XRayInspectorHideBtn"] : ui.S["XRayInspectorShowBtn"];
            if (next) {
                RefreshSpatialXRayHud();
            }
        });
        XrayInspectorToggleBtn.TextSize = 11.2f;
        XrayInspectorToggleBtn.SetSingleLine(true);
        XrayInspectorToggleBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        XrayInspectorToggleBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6));
        XrayInspectorToggleBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
        hdr.AddView(XrayInspectorToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        card.AddView(hdr);

        XrayInspectorBody = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = expanded ? ViewStates.Visible : ViewStates.Gone
        };
        XrayInspectorBody.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);

        // Controls: 3D Heatmap Overlay + 6DoF Acoustic Propagation Delay (343 m/s)
        XrayOverlaySwitch = PlayerTabCtrl.AddSwitchRow(XrayInspectorBody, ui.S["XRayOverlayToggle"], ui.Store.RoomXRayOverlayEnabled, on => {
            ui.Store.RoomXRayOverlayEnabled = on;
            RoomSimulatorView roomView = Room3DCtrl.RoomView;
            if (roomView != null) {
                roomView.IsXRayEnabled = on;
                roomView.Invalidate();
            }
            if (on) {
                EnsureXRayInspectorExpanded();
                RefreshSpatialXRayHud();
            }
            Room3DCtrl.UpdateRoomCanvas();
        });

        // 3-Band Spectral Selector Row (All / Low / Mid / High)
        HorizontalScrollView bandScroll = new(ui.Activity) { HorizontalScrollBarEnabled = false };
        LinearLayout bandRow = ui.Shell.Helpers.HRow();
        bandRow.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(8));
        string[] bandLabels = [ui.S["XRayBandAll"], ui.S["XRayBandLow"], ui.S["XRayBandMid"], ui.S["XRayBandHigh"]];
        XrayBandBtns = new Button[4];
        if (ui.PlayerEngine?.SceneHub != null) {
            ui.PlayerEngine.SceneHub.ActiveXRayBandMode = (SpatialXRayBandMode)Math.Clamp(ui.Store.RoomXRayBandMode, 0, 3);
        }
        for (int b = 0; b < 4; b++) {
            int idx = b;
            Button btn = FilterBtn(bandLabels[b], () => {
                ui.Store.RoomXRayBandMode = idx;
                SpatialXRayBandMode mode = (SpatialXRayBandMode)idx;
                ui.PlayerEngine.SceneHub.ActiveXRayBandMode = mode;
                RoomSimulatorView roomView = Room3DCtrl.RoomView;
                if (roomView != null) {
                    roomView.XRayBandMode = mode;
                    roomView.Invalidate();
                }
                RefreshXRayBandButtonsUi();
            });
            XrayBandBtns[b] = btn;
            bandRow.AddView(btn);
        }
        bandScroll.AddView(bandRow);
        XrayInspectorBody.AddView(bandScroll);
        RefreshXRayBandButtonsUi();

        PlayerTabCtrl.AddSwitchRow(XrayInspectorBody, ui.S["XRayPropDelay6DoF"], ui.Store.PropagationDelay6DoFEnabled, on => {
            ui.Store.PropagationDelay6DoFEnabled = on;
            ui.PlayerEngine.PropagationDelay6DoFEnabled = on;
            Room3DCtrl.UpdateRoomCanvas();
        });

        // Instant A/B Bypass & Reset Object Pins (Compact 2+1 layout to prevent <=360dp clipping)
        LinearLayout actionRowTop = ui.Shell.Helpers.HRow();
        actionRowTop.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(6));
        XrayLgsrBypassBtn = ui.Shell.Helpers.PillButton(ui.S["XRayLgsrBypassBtn"], () => {
            ui.PlayerEngine.LgsrBypassed = !ui.PlayerEngine.LgsrBypassed;
            RefreshSpatialXRayHud();
            ui.Settings.NeuralCache.RefreshLgsrUi();
        });
        XrayVocalBypassBtn = ui.Shell.Helpers.PillButton(ui.S["XRayVocalBypassBtn"], () => {
            ui.PlayerEngine.VocalChainBypassed = !ui.PlayerEngine.VocalChainBypassed;
            RefreshSpatialXRayHud();
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
        });
        Button resetPinsBtn = ui.Shell.Helpers.PillButton(ui.S["XRayResetPinsBtn"], () => {
            ui.PlayerEngine.ResetAllCustomPositions();
            if (!ui.ShellState.useLiveEngineSources) {
                IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
                for (int i = 0; i < items.Count; i++) {
                    items[i].ResetPosition();
                }
            }
            Room3DCtrl.UpdateRoomCanvas();
            Toast.MakeText(ui.Activity, ui.S["XRayPinsResetToast"], ToastLength.Short).Show();
        });
        XrayLgsrBypassBtn.TextSize = 11.2f;
        XrayLgsrBypassBtn.SetSingleLine(true);
        XrayLgsrBypassBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        XrayVocalBypassBtn.TextSize = 11.2f;
        XrayVocalBypassBtn.SetSingleLine(true);
        XrayVocalBypassBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        resetPinsBtn.TextSize = 11.2f;
        resetPinsBtn.SetSingleLine(true);
        resetPinsBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        actionRowTop.AddView(XrayLgsrBypassBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actionRowTop.AddView(XrayVocalBypassBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        XrayInspectorBody.AddView(actionRowTop);
        XrayInspectorBody.AddView(resetPinsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // Essential Summary & Pro Acoustic Telemetry Disclosure Bar
        LinearLayout essentialTile = new(ui.Activity) { Orientation = Orientation.Vertical };
        essentialTile.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
        essentialTile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
        LinearLayout essentialHeaderRow = ui.Shell.Helpers.HRow();
        XrayEssentialSummaryTv = ui.Shell.Helpers.Label("—", 11.3f, OneUiTheme.TextSecondary);
        XrayEssentialSummaryTv.SetPadding(0, 0, ui.Shell.Helpers.Dp(8), 0);
        XrayProTelemetryToggleBtn = ui.Shell.Helpers.PillButton(IsProTelemetryExpanded ? ui.S["XRayModeProBtn"] : ui.S["XRayModeEssentialBtn"], () => {
            IsProTelemetryExpanded = !IsProTelemetryExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(XrayProTelemetryContainer, IsProTelemetryExpanded);
            XrayProTelemetryToggleBtn.Text = IsProTelemetryExpanded ? ui.S["XRayModeProBtn"] : ui.S["XRayModeEssentialBtn"];
            if (IsProTelemetryExpanded) {
                RefreshSpatialXRayHud();
            }
        });
        XrayProTelemetryToggleBtn.TextSize = 10.8f;
        XrayProTelemetryToggleBtn.SetSingleLine(true);
        XrayProTelemetryToggleBtn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        XrayProTelemetryToggleBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(32));
        XrayProTelemetryToggleBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
        essentialHeaderRow.AddView(XrayEssentialSummaryTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        essentialHeaderRow.AddView(XrayProTelemetryToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        essentialTile.AddView(essentialHeaderRow);
        XrayInspectorBody.AddView(essentialTile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(7)
        });

        XrayProTelemetryContainer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = IsProTelemetryExpanded ? ViewStates.Visible : ViewStates.Gone
        };

        // Live Pro Acoustic Telemetry Sub-Tiles (gated behind Essential / Pro disclosure toggle)
        LinearLayout AddXRaySubTile(string headerText, out TextView metricsOut) {
            LinearLayout tile = new(ui.Activity) { Orientation = Orientation.Vertical };
            tile.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
            tile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
            TextView hTv = ui.Shell.Helpers.Label(headerText, 11.2f, OneUiTheme.PrimaryHigh);
            hTv.SetTypeface(null, TypefaceStyle.Bold);
            hTv.SetSingleLine(true);
            hTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            metricsOut = ui.Shell.Helpers.Label("—", 11.5f, OneUiTheme.TextSecondary);
            metricsOut.SetPadding(0, ui.Shell.Helpers.Dp(3), 0, 0);
            tile.AddView(hTv);
            tile.AddView(metricsOut);
            XrayProTelemetryContainer.AddView(tile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(7)
            });
            return tile;
        }

        AddXRaySubTile(ui.S["XRaySectionSoundfield"], out TextView soundfieldTv);
        XraySoundfieldMetricsTv = soundfieldTv;
        AddXRaySubTile(ui.S["XRaySectionLgsr"], out TextView lgsrTv);
        XrayLgsrMetricsTv = lgsrTv;
        AddXRaySubTile(ui.S["XRaySectionVocal"], out TextView vocalTv);
        XrayVocalMetricsTv = vocalTv;
        XrayInspectorBody.AddView(XrayProTelemetryContainer);

        card.AddView(XrayInspectorBody);
        RefreshSpatialXRayHud();
        return card;
    }

    public void RefreshXRayBandButtonsUi() {
        if (XrayBandBtns == null) {
            return;
        }
        int active = Math.Clamp(ui.Store.RoomXRayBandMode, 0, 3);
        Color[] accents = [OneUiTheme.IconSpatial, OneUiTheme.IconAtmosUpmix, OneUiTheme.IconSliderMedia, OneUiTheme.IconStemsCalib];
        for (int i = 0; i < XrayBandBtns.Length; i++) {
            Button b = XrayBandBtns[i];
            if (b == null) {
                continue;
            }
            bool on = i == active;
            b.Background = on
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, accents[i], OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            b.SetTextColor(on ? OneUiTheme.GetContrastingTextColor(accents[i]) : ui.ColText);
            b.SetTypeface(null, on ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }
    }

    public void RefreshSpatialXRayHud() {
        if (ui.PlayerEngine == null || XraySoundfieldMetricsTv == null) {
            return;
        }
        SoundfieldTelemetry tel = ui.PlayerEngine.SceneHub.Telemetry;
        LoudnessStandardsDiagnostics loud = ui.PlayerEngine.LoudnessDiagnostics;
        LgsrDiagnostics lgsr = ui.PlayerEngine.LgsrDiagnostics;
        VocalChainTelemetry vocal = ui.PlayerEngine.SceneHub.VocalChainDiagnostics;
        SpatialProgramMetadata meta = ui.PlayerEngine.SceneHub.ProgramMetadata;

        float cohPct = Math.Clamp(tel.Coherence * 100f, 0f, 100f);
        float diffPct = Math.Clamp(tel.Diffuseness * 100f, 0f, 100f);
        string mLufs = loud.MomentaryLufs > -110f ? $"{loud.MomentaryLufs:0.0}" : "--";
        string iLufs = loud.IntegratedLufs > -110f ? $"{loud.IntegratedLufs:0.0}" : "--";
        string tpStr = loud.TruePeakDbtp > -110f ? $"{loud.TruePeakDbtp:0.0}" : "--";
        if (XrayEssentialSummaryTv != null) {
            XrayEssentialSummaryTv.Text = string.Format(ui.S["XRayEssentialSummaryFmt"], cohPct, diffPct, iLufs, tpStr);
        }
        XraySoundfieldMetricsTv.Text = string.Format(
            ui.S["XRaySoundfieldTelemetryFmt"],
            cohPct,
            diffPct,
            mLufs,
            iLufs,
            tpStr,
            loud.LoudnessRangeLu,
            MathF.Abs(loud.LimiterGainReductionDb));

        float cplHz = lgsr.CouplingStartHz > 0f ? lgsr.CouplingStartHz : meta.CouplingStartHz;
        float spxHz = lgsr.SpxStartHz > 0f ? lgsr.SpxStartHz : meta.SpxStartHz;
        string lgsrState = ui.PlayerEngine.LgsrBypassed ? ui.S["XRayBypassActive"] : (lgsr.IsActivePreHrtf ? ui.S["XRayActiveLive"] : ui.S["XRayStandbyState"]);
        XrayLgsrMetricsTv.Text = string.Format(
            ui.S["XRayLgsrTelemetryFmt"],
            lgsrState,
            cplHz,
            spxHz,
            lgsr.SyncOffsetSamples,
            lgsr.DriftPpm,
            lgsr.ActiveFusionRatio * 100f);

        string vocState = ui.PlayerEngine.VocalChainBypassed ? ui.S["XRayBypassActive"] : (tel.IsLiveMicActive ? ui.S["XRayActiveLive"] : ui.S["XRayStandbyState"]);
        float compGr = MathF.Abs(vocal.CompressorReductionDb);
        XrayVocalMetricsTv.Text = string.Format(
            ui.S["XRayVocalTelemetryFmt"],
            vocState,
            vocal.InputDbfs,
            vocal.OutputDbfs,
            MathF.Abs(vocal.GateReductionDb),
            MathF.Abs(vocal.DeEsserReductionDb),
            compGr,
            MathF.Abs(vocal.SidechainPocketDuckDb),
            tel.FullDuplexRoundTripMs);

        if (XrayLgsrBypassBtn != null) {
            bool byp = ui.PlayerEngine.LgsrBypassed;
            XrayLgsrBypassBtn.Text = $"{ui.S["XRayLgsrBypassBtn"]}: {(byp ? ui.S["XRayBypassActive"] : ui.S["XRayActiveLive"])}";
            XrayLgsrBypassBtn.Background = byp
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ui.ColDanger, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            XrayLgsrBypassBtn.SetTextColor(byp ? OneUiTheme.GetContrastingTextColor(ui.ColDanger) : ui.ColText);
        }
        if (XrayVocalBypassBtn != null) {
            bool byp = ui.PlayerEngine.VocalChainBypassed;
            XrayVocalBypassBtn.Text = $"{ui.S["XRayVocalBypassBtn"]}: {(byp ? ui.S["XRayBypassActive"] : ui.S["XRayActiveLive"])}";
            XrayVocalBypassBtn.Background = byp
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ui.ColDanger, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            XrayVocalBypassBtn.SetTextColor(byp ? OneUiTheme.GetContrastingTextColor(ui.ColDanger) : ui.ColText);
        }
        PlayerTabCtrl.RefreshSignalChainBarUi();
    }
}
