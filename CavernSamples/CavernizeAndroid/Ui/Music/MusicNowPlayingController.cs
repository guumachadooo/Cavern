using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Controls the Now Playing stage mode (Cover / Video / Lyrics), bottom action bar,
/// spatial badge summary, and track metadata/artwork presentation.
/// </summary>
public sealed class MusicNowPlayingController {
    readonly MainUiContext ui;

    MusicNowPlayingFormatPillController FormatPillCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicNowPlayingFormatPillController(ui));
    MusicLyricsSingDockController LyricsSingCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicLyricsSingDockController(ui));
    MusicModalsController ModalsCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicModalsController(ui));
    MusicVideoFullscreenController VideoFullscreenCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicVideoFullscreenController(ui));

    public MusicNowPlayingController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void SetMusicPlayerSection(bool openLibrary) {
        MainActivity host = ui.Host;
        if (openLibrary) {
            ui.Music.NowPlayingSheet.CloseNowPlayingSheet();
            if (ui.ShellState.activeTab != 0) {
                ui.Shell.Navigation.SwitchTab(0);
            }
            ui.Music.Library.RefreshLibraryScanAsync(force: false);
        } else {
            ui.Music.NowPlayingSheet.OpenNowPlayingSheet(subViewIndex: 0);
        }
    }

    public void UpdateSectionSwitcherStyle() => ui.Music.NowPlayingSheet.UpdateNowPlayingSubViewPillsUi();

    public void SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode mode, bool animate = true) {
        MainActivity host = ui.Host;
        if (ui.ShellState.currentMediaMeta?.HasVideo == true) {
            mode = CavernizeAndroid.Ui.PlayerStageMode.Video;
        } else if (mode == CavernizeAndroid.Ui.PlayerStageMode.Video) {
            mode = CavernizeAndroid.Ui.PlayerStageMode.Cover;
        }
        CavernizeAndroid.Ui.PlayerStageMode prevMode = ui.Music.Core.MusicStageMode;
        ui.Music.Core.MusicStageMode = mode;
        if (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen && ui.Music.NowPlayingSheet.ActiveNowPlayingSubView != 2) {
            ui.Music.NowPlayingSheet.ActiveNowPlayingSubView = mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics ? 1 : 0;
            ui.Music.NowPlayingSheet.UpdateNowPlayingSubViewPillsUi();
        }
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();

        if (mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics && ui.MusicRefs.isFormatPillExpanded) {
            FormatPillCtrl.SetFormatPillExpanded(false, animate: false);
        }

        bool canAnimateCoverLyrics = animate &&
            prevMode != mode &&
            ui.Music.Core.MusicArtworkSlot != null &&
            ui.MusicRefs.musicLyricsContainer != null &&
            ((prevMode == CavernizeAndroid.Ui.PlayerStageMode.Cover && mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics) ||
             (prevMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics && mode == CavernizeAndroid.Ui.PlayerStageMode.Cover));

        int myAnimGen = ++ui.MusicRefs.stageAnimGen;
        ui.Music.Core.MusicArtworkSlot?.Animate()?.Cancel();
        ui.MusicRefs.musicLyricsContainer?.Animate()?.Cancel();

        if (ui.Music.Core.MusicVideoSlot != null) {
            ui.Music.Core.MusicVideoSlot.Visibility = mode == CavernizeAndroid.Ui.PlayerStageMode.Video ? ViewStates.Visible : ViewStates.Gone;
            if (mode == CavernizeAndroid.Ui.PlayerStageMode.Video && ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
                ui.Music.Core.MusicVideoStage?.SyncPlaybackState(ui.PlayerEngine?.IsPlaying == true, ui.PlayerEngine?.CurrentSeconds ?? 0, ui.PlayerEngine?.TotalSeconds ?? 0);
            } else {
                ui.Music.Core.MusicVideoStage?.PauseVideoDecoderOnly();
            }
        }

        // Simplified Lyrics Mode: hide non-essential rows cleanly while preserving Wave D modular visibility preferences
        bool isLyrics = mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics;
        if (ui.MusicRefs.musicTitleRow != null) {
            ui.MusicRefs.musicTitleRow.Visibility = (!isLyrics && ui.Shell.Modular.IsPlayModularBlockVisible(ModularQuickPanelLayout.PlayIds.Title))
                ? ViewStates.Visible : ViewStates.Gone;
            ui.MusicRefs.musicTitleRow.Alpha = 1f;
        }
        if (ui.MusicRefs.badgeFormatRow != null) {
            ui.MusicRefs.badgeFormatRow.Visibility = (!isLyrics && ui.Shell.Modular.IsPlayModularBlockVisible(ModularQuickPanelLayout.PlayIds.Badges))
                ? ViewStates.Visible : ViewStates.Gone;
            ui.MusicRefs.badgeFormatRow.Alpha = 1f;
        }
        if (ui.MusicRefs.musicVolRow != null) {
            ui.MusicRefs.musicVolRow.Visibility = (!isLyrics && ui.Shell.Modular.IsPlayModularBlockVisible(ModularQuickPanelLayout.PlayIds.Volume))
                ? ViewStates.Visible : ViewStates.Gone;
            ui.MusicRefs.musicVolRow.Alpha = 1f;
        }
        if (ui.MusicRefs.musicSpatialToggleRow != null) {
            ui.MusicRefs.musicSpatialToggleRow.Visibility = (!isLyrics && ui.Shell.Modular.IsPlayModularBlockVisible(ModularQuickPanelLayout.PlayIds.SpatialPills))
                ? ViewStates.Visible : ViewStates.Gone;
            ui.MusicRefs.musicSpatialToggleRow.Alpha = 1f;
        }

        if (canAnimateCoverLyrics) {
            bool toLyrics = mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics;
            View outgoing = toLyrics ? (View)ui.Music.Core.MusicArtworkSlot : ui.MusicRefs.musicLyricsContainer;
            View incoming = toLyrics ? (View)ui.MusicRefs.musicLyricsContainer : ui.Music.Core.MusicArtworkSlot;

            if (toLyrics) {
                ui.Music.Sections.MusicLyricsView?.UpdatePlayback(ui.PlayerEngine?.HeardSeconds ?? ui.PlayerEngine?.CurrentSeconds ?? 0, ui.PlayerEngine?.IsPlaying == true);
            }

            outgoing.Visibility = ViewStates.Visible;
            outgoing.Animate()
                .Alpha(0f)
                .ScaleX(0.96f)
                .ScaleY(0.96f)
                .TranslationY(toLyrics ? -ui.Shell.Helpers.Dp(10) : ui.Shell.Helpers.Dp(10))
                .SetDuration(175)
                .SetInterpolator(CavernizeAndroid.Ui.Shell.NavigationShellController.CreateOneUiEase())
                .WithLayer()
                .WithEndAction(new Java.Lang.Runnable(() => {
                    if (ui.ShellState.uiDestroyed || myAnimGen != ui.MusicRefs.stageAnimGen) return;
                    outgoing.Visibility = ViewStates.Gone;
                    outgoing.Alpha = 1f;
                    outgoing.ScaleX = 1f;
                    outgoing.ScaleY = 1f;
                    outgoing.TranslationY = 0f;
                }))
                .Start();

            incoming.Visibility = ViewStates.Visible;
            incoming.Alpha = 0f;
            incoming.ScaleX = 0.96f;
            incoming.ScaleY = 0.96f;
            incoming.TranslationY = toLyrics ? ui.Shell.Helpers.Dp(14) : -ui.Shell.Helpers.Dp(14);
            incoming.Animate()
                .Alpha(1f)
                .ScaleX(1f)
                .ScaleY(1f)
                .TranslationY(0f)
                .SetStartDelay(30)
                .SetDuration(260)
                .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.16f, 1f, 0.3f, 1f))
                .WithLayer()
                .Start();
        } else {
            if (ui.Music.Core.MusicArtworkSlot != null) {
                ui.Music.Core.MusicArtworkSlot.Visibility = mode == CavernizeAndroid.Ui.PlayerStageMode.Cover ? ViewStates.Visible : ViewStates.Gone;
                ui.Music.Core.MusicArtworkSlot.Alpha = 1f;
                ui.Music.Core.MusicArtworkSlot.ScaleX = 1f;
                ui.Music.Core.MusicArtworkSlot.ScaleY = 1f;
                ui.Music.Core.MusicArtworkSlot.TranslationY = 0f;
            }
            if (ui.MusicRefs.musicLyricsContainer != null) {
                ui.MusicRefs.musicLyricsContainer.Visibility = mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics ? ViewStates.Visible : ViewStates.Gone;
                ui.MusicRefs.musicLyricsContainer.Alpha = 1f;
                ui.MusicRefs.musicLyricsContainer.ScaleX = 1f;
                ui.MusicRefs.musicLyricsContainer.ScaleY = 1f;
                ui.MusicRefs.musicLyricsContainer.TranslationY = 0f;
                if (mode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics) {
                    ui.Music.Sections.MusicLyricsView?.UpdatePlayback(ui.PlayerEngine?.HeardSeconds ?? ui.PlayerEngine?.CurrentSeconds ?? 0, ui.PlayerEngine?.IsPlaying == true);
                }
            }
        }

        LyricsSingCtrl.RefreshLyricsSingDockUi();
        RefreshBottomActionBarVisuals();
        ui.Music.Core.MusicTabRootPage?.Post(() => {
            if (!ui.IsUiAlive) return;
            ui.Controllers.Get<MusicPlayerCoreController>()?.UpdatePlayTabSpacingForViewport(force: true);
        });
    }

    public void RefreshBottomActionBarVisuals() {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicBottomLeftBtn == null) return;

        bool hasVideo = ui.ShellState.currentMediaMeta?.HasVideo == true;
        if (hasVideo) {
            ui.MusicRefs.musicBottomLeftIcon.IconType = OneUiIconType.SubtitlesCc;
            bool subActive = ui.ShellState.activeSubtitleCues.Count > 0;
            ui.MusicRefs.musicBottomLeftBtn.Background = subActive
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(225, 252, 252, 255), 14f)
                : null;
            ui.MusicRefs.musicBottomLeftIcon.IconColor = subActive ? Color.Rgb(20, 22, 28) : Color.Argb(195, 252, 252, 255);
        } else {
            ui.MusicRefs.musicBottomLeftIcon.IconType = OneUiIconType.LyricsQuote;
            bool lyricsActive = ui.Music.Core.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics;
            ui.MusicRefs.musicBottomLeftBtn.Background = lyricsActive
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(225, 252, 252, 255), 14f)
                : null;
            ui.MusicRefs.musicBottomLeftIcon.IconColor = lyricsActive ? Color.Rgb(20, 22, 28) : Color.Argb(195, 252, 252, 255);
        }

        // Unified Spatial & AI pills: [Upmix: Direct / Matrix 7.1 / Cavernize 3D] | [HRTF Profile] | [AI Engine]
        void StyleSpatialPill(LinearLayout btn, OneUiIconView ico, TextView tv, bool on, Color accent, string labelText = null) {
            if (btn == null) return;
            if (labelText != null) tv.Text = labelText;
            btn.Background = on
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(accent, 96), 99f, OneUiTheme.WithAlpha(accent, 175), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(24, 255, 255, 255), 99f, Color.Argb(26, 255, 255, 255), 0.8f);
            Color fg = on ? ui.ColText : Color.Argb(150, 240, 242, 250);
            ico.IconColor = on ? Color.White : fg;
            tv.SetTextColor(fg);
        }

        bool hideChannelUpmix = ui.Shell.RoomSignal.ShouldHideChannelUpmixSelectors();
        ui.MusicRefs.musicUpmixToggleBtn.Visibility = hideChannelUpmix ? ViewStates.Gone : ViewStates.Visible;
        if (!hideChannelUpmix) {
            int upmixIdx = ui.Settings.Audio.ResolveUpmixModeIndex();
            string upmixPillLabel = upmixIdx switch {
                2 => ui.S["PlayTabUpmix3DShort"],
                1 => ui.S["PlayTabUpmixMatrixShort"],
                _ => ui.S["PlayTabUpmixDirectShort"]
            };
            Color upmixPillAccent = upmixIdx == 2 ? OneUiTheme.IconAtmosUpmix : OneUiTheme.IconStudioExport;
            StyleSpatialPill(ui.MusicRefs.musicUpmixToggleBtn, ui.MusicRefs.musicUpmixIcon, ui.MusicRefs.musicUpmixText, upmixIdx > 0, upmixPillAccent, upmixPillLabel);
        }
        bool isSpeakerRoute = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute();
        bool spatialOn = isSpeakerRoute ? ui.Store.TransauralXtcEnabled : ui.Store.HeadphoneVirtualizer;
        string spatialBadge = isSpeakerRoute
            ? (spatialOn ? ui.S["SpatialOutSpeakerXtcOnShort"] : ui.S["SpatialOutSpeakerXtcOffShort"])
            : BinauralProfileService.GetActiveShortBadge(ui.Store, ui.S);
        ui.MusicRefs.musicBottomSpatialIcon.IconType = isSpeakerRoute ? OneUiIconType.Speaker : OneUiIconType.Headphones;
        StyleSpatialPill(ui.MusicRefs.musicBottomSpatialBtn, ui.MusicRefs.musicBottomSpatialIcon, ui.MusicRefs.musicBottomSpatialText, spatialOn, ui.ColAccent, spatialBadge);

        bool aiPrepBusy = ui.ShellState.isNeuralPrepRunning &&
                          ui.ShellState.activeNeuralPrepGoal == NeuralPipelineGoal.StemSeparation;
        bool isAtmosTrack = ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos();
        bool aiActive = ui.Neural.PlayAi.IsPlayTabAiActive();
        string aiPillText;
        Color aiPillAccent;
        if (aiPrepBusy) {
            int pct = Math.Clamp((int)Math.Round(ui.ShellState.neuralPrepProgress * 100.0), 1, 99);
            aiPillText = string.Format(ui.S["PlayTabAiPrepShortFmt"], pct);
            aiPillAccent = OneUiTheme.FunctionalOrange;
        } else if (aiActive && isAtmosTrack) {
            aiPillText = ui.S["PlayTabAiAtmosShort"];
            aiPillAccent = OneUiTheme.IconSliderMedia;
        } else if (aiActive) {
            aiPillText = ui.Store.NeuralSpatialUpmixModeIndex == (int)NeuralSpatialUpmixMode.HybridNeuralDirAc
                ? ui.S["PlayTabAi714Short"]
                : ui.S["PlayTabAi3DShort"];
            aiPillAccent = OneUiTheme.IconSliderMedia;
        } else {
            aiPillText = ui.S["PlayTabAiOffShort"];
            aiPillAccent = OneUiTheme.IconSliderMedia;
        }
        StyleSpatialPill(ui.MusicRefs.musicAiToggleBtn, ui.MusicRefs.musicAiToggleIcon, ui.MusicRefs.musicAiToggleText, aiPrepBusy || aiActive, aiPillAccent, aiPillText);

        bool loop = ui.PlayerEngine?.Loop ?? false;
        ui.MusicRefs.musicBottomLoopBtn.Background = loop
            ? OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(52, 255, 255, 255), 14f)
            : null;
        ui.MusicRefs.musicBottomLoopIcon.IconColor = loop ? ui.ColText : Color.Argb(180, 252, 252, 255);
    }

    public static bool IsBitmapUsable(Bitmap bmp) {
        if (bmp == null) return false;
        try {
            return bmp.Handle != IntPtr.Zero && !bmp.IsRecycled && bmp.Width > 0 && bmp.Height > 0;
        } catch {
            return false;
        }
    }

    public void RefreshMusicPlayerUi() {
        MainActivity host = ui.Host;
        if (ui.Music.Core.MusicArtworkView == null) {
            return;
        }
        Color accent = ui.ShellState.currentMediaMeta?.PrimaryAccent ?? ui.ColAccent;
        Color accent2 = ui.ShellState.currentMediaMeta?.SecondaryAccent ?? OneUiTheme.Secondary;
        ui.ShellState.backdropView?.SetMediaAccent(
            host.LoadedFile != null ? accent : null,
            host.LoadedFile != null ? accent2 : null);

        Bitmap activeArt = (host.LoadedFile != null && IsBitmapUsable(ui.ShellState.currentMediaMeta?.ArtworkBitmap))
            ? ui.ShellState.currentMediaMeta.ArtworkBitmap
            : (ui.ShellState.defaultFallbackCover ??= MediaMetadataHelper.CreateSpatialFallbackArtwork("Cavernize", OneUiTheme.PrimaryHigh, OneUiTheme.Secondary, 512));
        ui.Music.Core.MusicArtworkView.SetArtwork(activeArt, host.LoadedFile != null ? accent : ui.ColAccent);
        ui.MusicRefs.musicLyricsMiniArt?.SetArtwork(activeArt, host.LoadedFile != null ? accent : ui.ColAccent);

        bool hasVideo = host.LoadedFile != null && ui.ShellState.currentMediaMeta?.HasVideo == true && !string.IsNullOrEmpty(ui.ShellState.currentMediaMeta.SourceMediaPath);
        if (hasVideo) {
            ui.Music.Core.MusicVideoStage?.BindVideoSource(ui.ShellState.currentMediaMeta.SourceMediaPath, ui.ShellState.currentMediaMeta.VideoWidth, ui.ShellState.currentMediaMeta.VideoHeight);
        } else {
            VideoFullscreenCtrl.ExitVideoFullscreenIfNeeded();
            ui.Music.Core.MusicVideoStage?.ReleasePlayer();
        }

        ui.Music.Sections.MusicLyricsView?.SetLyrics(ui.ShellState.currentMediaMeta?.Lyrics, ui.S["NoLyricsFound"], accent);

        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        string badgeStr;
        if (host.LoadedFile == null || active == null) {
            ui.MusicRefs.musicTitleText.Text = ui.S["PlayerEmptyTitle"];
            ui.MusicRefs.musicArtistText.Text = ui.S["PlayerEmptySub"];
            if (ui.MusicRefs.musicLyricsHeaderTitle != null) ui.MusicRefs.musicLyricsHeaderTitle.Text = ui.S["PlayerEmptyTitle"];
            if (ui.MusicRefs.musicLyricsHeaderSub != null) ui.MusicRefs.musicLyricsHeaderSub.Text = ui.S["ModeLyrics"];
            badgeStr = ui.S["PlayerBadgeSpatial"];
            ui.MusicRefs.musicSpatialBadgeText.Text = badgeStr;
            ui.Music.Sections.MusicWaveSeekBar?.SetThemeByColor(OneUiTheme.Tertiary);
        } else {
            string title = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
                ? ui.ShellState.currentMediaMeta.Title
                : Path.GetFileNameWithoutExtension(host.LoadedFile.Path);
            ui.MusicRefs.musicTitleText.Text = title;

            string sub = string.Join(" — ", new[] { ui.ShellState.currentMediaMeta?.Artist, ui.ShellState.currentMediaMeta?.Album }.Where(s => !string.IsNullOrWhiteSpace(s)));
            ui.MusicRefs.musicArtistText.Text = !string.IsNullOrWhiteSpace(sub)
                ? sub
                : active.FormatHeader;

            if (ui.MusicRefs.musicLyricsHeaderTitle != null) {
                ui.MusicRefs.musicLyricsHeaderTitle.Text = title;
            }
            if (ui.MusicRefs.musicLyricsHeaderSub != null) {
                string baseSub = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Artist)
                    ? ui.ShellState.currentMediaMeta.Artist
                    : active.FormatHeader;
                LyricsDocument curLyr = ui.ShellState.currentMediaMeta?.Lyrics;
                if (curLyr != null && curLyr.HasLyrics) {
                    string tierTag = curLyr.IsSyllableSynced
                        ? ui.S["LyricsSyllableSyncTag"]
                        : (curLyr.IsSynced ? ui.S["LyricsLineSyncTag"] : ui.S["LyricsPlainTag"]);
                    ui.MusicRefs.musicLyricsHeaderSub.Text = string.IsNullOrWhiteSpace(baseSub) ? tierTag : $"{baseSub} • {tierTag}";
                } else {
                    ui.MusicRefs.musicLyricsHeaderSub.Text = baseSub;
                }
            }

            badgeStr = BuildSpatialBadgeSummary(active);
            UpdateSpatialBadgePillVisuals(badgeStr);

            bool hasArt = ui.ShellState.currentMediaMeta?.HasEmbeddedArtwork == true;
            Color sliderTone = hasArt ? accent : OneUiTheme.Tertiary;
            ui.Music.Sections.MusicWaveSeekBar?.SetThemeByColor(sliderTone);
        }

        if (hasVideo) {
            string trkStr = host.LoadedFile.Tracks.Count > 1
                ? $"{Math.Max(1, host.LoadedFile.Tracks.ToList().IndexOf(ui.ShellState.selectedTrack) + 1)}/{host.LoadedFile.Tracks.Count}"
                : "";
            ui.Music.Core.MusicVideoStage?.ConfigureMetadata(
                ui.MusicRefs.musicTitleText.Text,
                badgeStr,
                trkStr,
                host.LoadedFile.Tracks.Count > 1,
                ui.ShellState.activeSubtitleCues.Count > 0,
                ui.PlayerEngine?.Loop ?? false,
                ui.S["VideoUnlockHint"]);
        }

        string boundKey = host.LoadedFile != null ? (ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile.Path ?? "") : "";
        if (!string.Equals(ui.MusicRefs.lastStageBoundPath, boundKey, StringComparison.Ordinal)) {
            ui.MusicRefs.lastStageBoundPath = boundKey;
            FormatPillCtrl.SetFormatPillExpanded(false, animate: false);
            SetPlayerStageMode(hasVideo ? CavernizeAndroid.Ui.PlayerStageMode.Video : CavernizeAndroid.Ui.PlayerStageMode.Cover, animate: false);
        } else {
            SetPlayerStageMode(ui.Music.Core.MusicStageMode, animate: false);
        }

        FormatPillCtrl.RefreshActiveTrackFormatSwitcher(triggerDeepAnalysis: true);
        LyricsSingCtrl.RefreshLyricsSingDockUi();
        ui.Music.MiniPlayer.RefreshMiniPlayerUi();
        ModalsCtrl.RefreshMusicPlayerControlsUi();
    }

    public string BuildSpatialBadgeSummary(CavernizeTrack active) {
        MainActivity host = ui.Host;
        if (host.LoadedFile == null || active == null) {
            return ui.S["PlayerBadgeSpatial"];
        }
        int objs = ui.TrackSourceItems.Count(x => x.IsDynamicObject);
        LgsrDiagnostics lgsr = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool twinSynced = lgsr.State == LosslessTwinVerificationState.Synced;
        bool lgsrBypassed = ui.PlayerEngine?.LgsrBypassed ?? false;

        string badgeStr;
        if (twinSynced) {
            string twinTag = lgsrBypassed ? ui.S["AudioSpecAtmosAbBadge"] : ui.S["AudioSpecAtmosFlacBadge"];
            badgeStr = objs > 0 ? string.Format(ui.S["PlayerBadgeObjFmt"], twinTag, objs) : twinTag;
        } else if (active.SourceCodec == Codec.TrueHD) {
            badgeStr = objs > 0
                ? string.Format(ui.S["PlayerBadgeTrueHdAtmosObjs"], objs)
                : ui.S["PlayerBadgeTrueHdLossless"];
        } else {
            badgeStr = objs > 0
                ? string.Format(ui.S["PlayerBadgeSpatialObjs"], objs)
                : active.Codec.ToString().ToUpperInvariant();
        }
        if (ui.MusicRefs.activeLibraryQueue.Count > 1 && ui.MusicRefs.activeLibraryQueueIndex >= 0) {
            badgeStr = $"{badgeStr} • {ui.MusicRefs.activeLibraryQueueIndex + 1}/{ui.MusicRefs.activeLibraryQueue.Count}";
        }
        return badgeStr;
    }

    public void UpdateSpatialBadgePillVisuals(string badgeOverride = null) {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicSpatialBadgeText == null || ui.MusicRefs.musicSpatialBadgePill == null) {
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        string badgeStr = badgeOverride ?? BuildSpatialBadgeSummary(active);
        ui.MusicRefs.musicSpatialBadgeText.Text = badgeStr;

        LgsrDiagnostics lgsr = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool twinSynced = host.LoadedFile != null && lgsr.State == LosslessTwinVerificationState.Synced;
        bool lgsrBypassed = ui.PlayerEngine?.LgsrBypassed ?? false;

        if (twinSynced && !lgsrBypassed) {
            ui.MusicRefs.musicSpatialBadgePill.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 56), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 165), 1f);
            if (ui.MusicRefs.musicSpatialBadgeIcon != null) {
                ui.MusicRefs.musicSpatialBadgeIcon.IconColor = OneUiTheme.IconSystemInfo;
            }
        } else if (twinSynced && lgsrBypassed) {
            ui.MusicRefs.musicSpatialBadgePill.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 48), 99f, OneUiTheme.WithAlpha(OneUiTheme.PeachText, 145), 1f);
            if (ui.MusicRefs.musicSpatialBadgeIcon != null) {
                ui.MusicRefs.musicSpatialBadgeIcon.IconColor = OneUiTheme.PeachText;
            }
        } else {
            ui.MusicRefs.musicSpatialBadgePill.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(38, 255, 255, 255), 0.8f);
            if (ui.MusicRefs.musicSpatialBadgeIcon != null) {
                ui.MusicRefs.musicSpatialBadgeIcon.IconColor = Color.Argb(228, 252, 252, 255);
            }
        }
        FormatPillCtrl.ApplyFormatPillExpandFraction(ui.MusicRefs.isFormatPillExpanded ? 1f : 0f);
    }
}
