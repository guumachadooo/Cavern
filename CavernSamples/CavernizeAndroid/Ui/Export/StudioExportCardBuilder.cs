using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Builds the One UI 9 Composable Studio Export Builder card hierarchy and wires its controls
/// to <see cref="StudioExportController"/>.
/// </summary>
public sealed class StudioExportCardBuilder {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="StudioExportCardBuilder"/> bound to <paramref name="ui"/>.</summary>
    public StudioExportCardBuilder(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    StudioExportController Ctrl => ui.Controllers.GetOrCreate(() => new StudioExportController(ui));
    AndroidStrings S => ui.S;

    /// <summary>Builds the composable Studio Export card with format, tier, AI/karaoke/twin/motion, and delivery selectors.</summary>
    public LinearLayout BuildStudioComposableExportCard() {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        StudioExportController ctrl = Ctrl;
        LinearLayout card = ui.Shell.Helpers.Card(S["StudioExportBuilderTitle"], OneUiIconType.Sparkles, OneUiTheme.IconStudioExport);

        ctrl.BaseFormatSelector = new OneUiInlineSelector(ui.Activity, S["StudioExportFormatLabel"]);
        ctrl.BaseFormatSelector.SetItems(new[] {
            S["StudioFmtHeadphone3D"],
            S["StudioFmtCinema714"],
            S["StudioFmtAtmosMaster"],
            S["StudioFmtEclipsa3D"],
            S["StudioFmtSpatial360"]
        }, store.StudioBaseFormatIndex);
        ctrl.BaseFormatSelector.SelectionChanged += idx => {
            store.StudioBaseFormatIndex = idx;
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        };
        card.AddView(ctrl.BaseFormatSelector);

        ctrl.BaseFormatDescText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        ctrl.BaseFormatDescText.SetPadding(0, ui.Shell.Helpers.Dp(5), 0, ui.Shell.Helpers.Dp(8));
        card.AddView(ctrl.BaseFormatDescText);

        // One UI 9 3-pill StudioCompressionTier selector (Master PCM | Lossless | Portable Lossy)
        LinearLayout tierHdrRow = ui.Shell.Helpers.HRow();
        tierHdrRow.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(5));
        tierHdrRow.AddView(ui.Shell.Helpers.Label(S["StudioCompressionTierLabel"], 12f, ui.ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        tierHdrRow.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["StudioCompressionTierLabel"], S["TipStudioCompressionTier"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        card.AddView(tierHdrRow);

        LinearLayout tierPillRow = ui.Shell.Helpers.HRow();
        tierPillRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        ctrl.TierPillBtns.Clear();
        string[] tierLabels = [
            S["StudioTierMasterPcm"],
            S["StudioTierLossless"],
            S["StudioTierPortable"]
        ];
        int savedTierIdx = Math.Clamp(store?.StudioCompressionTierIndex ?? 0, 0, 2);
        for (int i = 0; i < tierLabels.Length; i++) {
            int tierIdx = i;
            Button pill = ui.Shell.Helpers.PillButton(tierLabels[i], () => {
                if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
                    return;
                }
                if (store != null) {
                    store.StudioCompressionTierIndex = tierIdx;
                }
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            }, active: i == savedTierIdx);
            pill.TextSize = 11.2f;
            pill.SetPadding(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(7));
            ctrl.TierPillBtns.Add(pill);
            tierPillRow.AddView(pill, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                RightMargin = i < tierLabels.Length - 1 ? ui.Shell.Helpers.Dp(6) : 0
            });
        }
        card.AddView(tierPillRow);

        // Collapsed Codec Details summary line (GetCompressionSpecSummary + estimated extension)
        ctrl.CodecDetailsHeader = ui.Shell.Helpers.HRow();
        ctrl.CodecDetailsHeader.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
        ctrl.CodecDetailsHeader.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        OneUiTheme.AttachRecoil(ctrl.CodecDetailsHeader, 0.98f);
        ctrl.CodecDetailsSummaryText = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSecondary);
        ctrl.CodecDetailsSummaryText.SetSingleLine(true);
        ctrl.CodecDetailsSummaryText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        ctrl.CodecDetailsChevron = new OneUiIconView(
            ui.Activity,
            ctrl.IsCodecDetailsExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown,
            OneUiTheme.TextSub);
        ctrl.CodecDetailsHeader.AddView(ctrl.CodecDetailsSummaryText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
            RightMargin = ui.Shell.Helpers.Dp(6)
        });
        ctrl.CodecDetailsHeader.AddView(ctrl.CodecDetailsChevron, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(14)));
        card.AddView(ctrl.CodecDetailsHeader, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        ctrl.CodecDetailsBody = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ctrl.IsCodecDetailsExpanded ? ViewStates.Visible : ViewStates.Gone
        };
        ctrl.CodecDetailsBody.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(6));
        ctrl.CodecDetailsBodyText = ui.Shell.Helpers.Label("", 11f, OneUiTheme.TextSub);
        ctrl.CodecDetailsBody.AddView(ctrl.CodecDetailsBodyText);
        card.AddView(ctrl.CodecDetailsBody);

        ctrl.CodecDetailsHeader.Click += (_, _) => {
            ctrl.IsCodecDetailsExpanded = !ctrl.IsCodecDetailsExpanded;
            ui.Shell.Explorer.SetExpandedWithAnimation(ctrl.CodecDetailsBody, ctrl.IsCodecDetailsExpanded);
            ctrl.CodecDetailsChevron.IconType = ctrl.IsCodecDetailsExpanded
                ? OneUiIconType.ChevronUp
                : OneUiIconType.ChevronDown;
        };

        // Inline DolbyAtmosAdm Tier 2/3 lock warning banner with 1-tap "Switch to Eclipsa IAMF" button
        ctrl.AtmosLockBanner = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        ctrl.AtmosLockBanner.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
        ctrl.AtmosLockBanner.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity,
            OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 28),
            12f,
            OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 140),
            1f);
        TextView lockWarnTv = ui.Shell.Helpers.Label(S["StudioAtmosTierLockWarn"], 11.2f, OneUiTheme.PeachText);
        lockWarnTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        ctrl.AtmosLockBanner.AddView(lockWarnTv);
        ctrl.SwitchEclipsaBtn = ui.Shell.Helpers.PillButton(S["StudioSwitchToEclipsaBtn"], () => {
            if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
                return;
            }
            int eclipsaIdx = (int)StudioBaseOutputFormat.EclipsaIamf;
            if (store != null) {
                store.StudioBaseFormatIndex = eclipsaIdx;
            }
            ctrl.BaseFormatSelector?.SetSelection(eclipsaIdx, notify: false);
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        }, active: true);
        ctrl.SwitchEclipsaBtn.TextSize = 11.4f;
        ctrl.AtmosLockBanner.AddView(ctrl.SwitchEclipsaBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));
        card.AddView(ctrl.AtmosLockBanner, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView featuresHeader = ui.Shell.Helpers.Label(S["StudioExportModulesHeader"], 12.2f, OneUiTheme.TextPrimary);
        featuresHeader.SetTypeface(null, TypefaceStyle.Bold);
        featuresHeader.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        card.AddView(featuresHeader);

        ctrl.OptAiUpmixSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptAiTitle"],
            S["StudioOptAiDesc"],
            store.StudioOptAiUpmix,
            on => {
                store.StudioOptAiUpmix = on;
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out _);

        ctrl.AiModelPickerBtnInternal = ui.Shell.Helpers.PillButton(ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText(), () => ui.Shell.SpatialCoord.ShowUnifiedAiModelPickerDialog());
        ctrl.AiModelPickerBtnInternal.TextSize = 11.4f;
        ctrl.AiModelPickerBtnInternal.SetSingleLine(true);
        ctrl.AiModelPickerBtnInternal.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        card.AddView(ctrl.AiModelPickerBtnInternal, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        Button studioAiSettingsLinkBtn = ui.Shell.Helpers.PillButton(S["OpenAiSettingsBtn"], () => ui.Settings.HubNav.JumpToSettingsCategory(2));
        studioAiSettingsLinkBtn.TextSize = 11.4f;
        card.AddView(studioAiSettingsLinkBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ctrl.OptKaraokeSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptKaraokeTitle"],
            S["StudioOptKaraokeDesc"],
            store.StudioOptKaraoke,
            on => {
                store.StudioOptKaraoke = on;
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out _);

        ui.ShellState.studioW12KaraokeContainer = new LinearLayout(ui.Activity) {
            Orientation = Orientation.Vertical,
            Visibility = store.StudioOptKaraoke ? ViewStates.Visible : ViewStates.Gone
        };
        ui.ShellState.studioW12KaraokeContainer.SetPadding(ui.Shell.Helpers.Dp(6), 0, ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6));
        ui.ShellState.studioW12KaraokeBar = AddSliderRow(
            ui.ShellState.studioW12KaraokeContainer,
            S["StudioW12KaraokeLevelTitle"],
            0,
            100,
            Math.Clamp((int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100),
            v => {
                store.KaraokeVocalLevel = v * 0.01f;
                ui.PlayerEngine?.SetKaraokeVocalLevel(store.KaraokeVocalLevel);
                if (ui.SettingsRefs.karaokeVocalLevelBar != null) {
                    ui.SettingsRefs.karaokeVocalLevelBar.Progress = v;
                    ui.SettingsRefs.karaokeVocalLevelBar.Invalidate();
                }
                ui.Music.LyricsSing.RefreshLyricsSingDockUi();
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            "%",
            defaultValue: 5);
        ctrl.OptRemoveBackingSwitch = AddExplainedSwitchRow(
            ui.ShellState.studioW12KaraokeContainer,
            S["StudioOptRemoveBackingTitle"],
            S["StudioOptRemoveBackingDesc"],
            !store.KaraokePreserveBackingVocals,
            removeAll => {
                store.KaraokePreserveBackingVocals = !removeAll;
                ui.Settings.NeuralCache.ApplyAndRefreshNeuralAudio();
                ui.Music.LyricsSing.RefreshLyricsSingDockUi();
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out _);
        card.AddView(ui.ShellState.studioW12KaraokeContainer);

        ctrl.OptPerformanceSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptPerfTitle"],
            S["StudioOptPerfDesc"],
            store.StudioOptPerformance,
            on => {
                store.StudioOptPerformance = on;
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out ctrl.OptPerformanceHintText);

        ctrl.OptLosslessTwinSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptTwinTitle"],
            S["StudioOptTwinDesc"],
            store.StudioOptLosslessTwin,
            on => {
                store.StudioOptLosslessTwin = on;
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out ctrl.OptTwinHintText);

        ctrl.OptHeadphonePersonalRow = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        ctrl.OptHeadphonePersonalSwitch = AddExplainedSwitchRow(
            ctrl.OptHeadphonePersonalRow,
            S["StudioOptHeadphoneTitle"],
            S["StudioOptHeadphoneDesc"],
            store.StudioOptPersonalizedHeadphone,
            on => {
                store.StudioOptPersonalizedHeadphone = on;
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out _);
        card.AddView(ctrl.OptHeadphonePersonalRow);

        // Master Overhaul T5: Explicit Studio Dynamic Atmos Object Choreography selector (independent of 3D Room playback)
        ui.Shell.Helpers.AddDivider(card);
        LinearLayout motionHdrRow = ui.Shell.Helpers.HRow();
        motionHdrRow.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        motionHdrRow.AddView(ui.Shell.Helpers.Label(S["StudioDynamicMotionLabel"], 12f, ui.ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        motionHdrRow.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["StudioDynamicMotionLabel"], S["TipStudioDynamicMotion"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        card.AddView(motionHdrRow);

        ctrl.DynamicMotionSelector = new OneUiInlineSelector(ui.Activity, S["StudioDynamicMotionLabel"]);
        ctrl.DynamicMotionSelector.SetItems(new[] {
            S["SpatialChoreoOff"],
            S["SpatialChoreoSubtle"],
            S["SpatialChoreoMusical"],
            S["SpatialChoreoCinematic"],
            S["SpatialChoreoOrbit"]
        }, Math.Clamp(store?.StudioDynamicChoreoModeIndex ?? 0, 0, 4));
        ctrl.DynamicMotionSelector.SelectionChanged += idx => {
            if (store != null) {
                store.StudioDynamicChoreoModeIndex = idx;
            }
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        };
        card.AddView(ctrl.DynamicMotionSelector, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // Master Overhaul T5: Metadata Preservation, Optional Cover Art & Synced Lyrics, and Public Storage Folder
        ui.Shell.Helpers.AddDivider(card);
        TextView deliveryHeader = ui.Shell.Helpers.Label(S["StudioExportDeliveryHeader"], 12.2f, OneUiTheme.TextPrimary);
        deliveryHeader.SetTypeface(null, TypefaceStyle.Bold);
        deliveryHeader.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        card.AddView(deliveryHeader);

        ctrl.OptEmbedCoverSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptEmbedCoverTitle"],
            S["StudioOptEmbedCoverDesc"],
            store?.StudioExportEmbedCoverArt ?? true,
            on => {
                if (store != null) {
                    store.StudioExportEmbedCoverArt = on;
                }
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out ctrl.OptEmbedCoverHintText);

        ctrl.OptEmbedLyricsSwitch = AddExplainedSwitchRow(
            card,
            S["StudioOptEmbedLyricsTitle"],
            S["StudioOptEmbedLyricsDesc"],
            store?.StudioExportEmbedLyrics ?? true,
            on => {
                if (store != null) {
                    store.StudioExportEmbedLyrics = on;
                }
                ui.Export.ConverterTab.RefreshStudioW12ContextUi();
            },
            out ctrl.OptEmbedLyricsHintText);

        LinearLayout folderHdrRow = ui.Shell.Helpers.HRow();
        folderHdrRow.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
        folderHdrRow.AddView(ui.Shell.Helpers.Label(S["StudioExportFolderLabel"], 12f, ui.ColMuted), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        folderHdrRow.AddView(ui.Shell.Helpers.CreateInlineHelpBtn(S["StudioExportFolderLabel"], S["TipStudioExportFolder"]), new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(24), ui.Shell.Helpers.Dp(24)));
        card.AddView(folderHdrRow);

        ctrl.ExportFolderSelector = new OneUiInlineSelector(ui.Activity, S["StudioExportFolderLabel"]);
        ctrl.ExportFolderSelector.SetItems(new[] {
            S["StudioExportFolderMusic"],
            S["StudioExportFolderDownloads"]
        }, Math.Clamp(store?.StudioExportFolderIndex ?? 0, 0, 1));
        ctrl.ExportFolderSelector.SelectionChanged += idx => {
            if (store != null) {
                store.StudioExportFolderIndex = idx;
            }
            ui.Export.ConverterTab.RefreshStudioW12ContextUi();
        };
        card.AddView(ctrl.ExportFolderSelector);

        ctrl.ExportFolderHintText = ui.Shell.Helpers.Label("", 11.1f, OneUiTheme.TextSub);
        ctrl.ExportFolderHintText.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(6));
        card.AddView(ctrl.ExportFolderHintText);

        ui.ShellState.studioW12ContextText = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSub);
        ui.ShellState.studioW12ContextText.SetPadding(ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6));
        ui.ShellState.studioW12ContextText.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Activity, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        card.AddView(ui.ShellState.studioW12ContextText, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Export.ConverterTab.StudioW12BatchBtn = ui.Shell.Helpers.PillButton(S["StudioW12BatchBtn"], ui.Export.ConverterTab.ShowStudioW12BatchDialog);
        ui.Export.ConverterTab.StudioW12BatchBtn.SetSingleLine(false);
        ui.Export.ConverterTab.StudioW12BatchBtn.SetMaxLines(2);
        ui.Export.ConverterTab.StudioW12BatchBtn.Ellipsize = null;
        card.AddView(ui.Export.ConverterTab.StudioW12BatchBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(8)
        });

        return card;
    }

    Switch AddExplainedSwitchRow(
        LinearLayout parent,
        string title,
        string description,
        bool initial,
        Action<bool> onChanged,
        out TextView descView) {
        MainActivity host = ui.Host;
        LinearLayout wrap = new(ui.Activity) { Orientation = Orientation.Vertical };
        wrap.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(6));

        Switch sw = ui.Sound.PlayerTab.AddSwitchRow(wrap, title, initial, onChanged);
        descView = ui.Shell.Helpers.Label(description, 11.2f, OneUiTheme.TextSub);
        descView.SetPadding(0, ui.Shell.Helpers.Dp(1), ui.Shell.Helpers.Dp(46), 0);
        wrap.AddView(descView);

        parent.AddView(wrap);
        return sw;
    }

    OneUiSeekBar AddSliderRow(
        LinearLayout parent,
        string label,
        int min,
        int max,
        int initial,
        Action<int> onChanged,
        string suffix = "",
        int? defaultValue = null) {
        int def = defaultValue ?? initial;
        OneUiSeekBar bar = new(ui.Activity) {
            Max = max - min,
            Progress = Math.Clamp(initial - min, 0, max - min),
            DefaultProgress = Math.Clamp(def - min, 0, max - min),
            HasDefaultReset = true,
            LabelText = label,
            ValueText = $"{initial}{suffix}",
            UseBlueAccent = false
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
        parent.AddView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });
        return bar;
    }
}
