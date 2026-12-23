using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Builds the Now Playing Lyrics + Sing Dock stage, Title/Wave Seekbar/Badge-Format section,
/// and Unified Transport/Volume/Spatial-AI/Bottom Utility rows.
/// </summary>
public sealed class MusicPlayerSectionBuilder {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MusicPlayerSectionBuilder"/> bound to <paramref name="ui"/>.</summary>
    public MusicPlayerSectionBuilder(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal AppleMusicLyricsView MusicLyricsView { get; private set; }
    internal Button MusicLyricsAiPrepBtn { get; private set; }
    internal TextView MusicLyricsAiStatusText { get; private set; }
    internal OneUiWaveMediaSeekBar MusicWaveSeekBar { get; private set; }
    internal OneUiIconView MusicPlayIcon { get; private set; }
    internal OneUiSeekBar MusicVolSeekBar { get; private set; }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    MusicPlayerCoreController CoreCtrl => ui.Controllers.GetOrCreate(() => new MusicPlayerCoreController(ui));
    MusicQueueNavigationController QueueNav => ui.Controllers.GetOrCreate(() => new MusicQueueNavigationController(ui));
    NowPlayingSheetController NowPlayingSheet => ui.Controllers.GetOrCreate(() => new NowPlayingSheetController(ui));

    internal LinearLayout BuildMusicPlayerLyricsAndSingStage(Typeface sfBold, Typeface sfSemi, Typeface sfReg) {
        // Borderless Apple Music Live Lyrics Sheet (expands to fill freed height in Simplified Lyrics Mode)
        ui.MusicRefs.musicLyricsContainer = new LinearLayout(Host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };

        LinearLayout lyricsHeader = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        lyricsHeader.SetGravity(GravityFlags.CenterVertical);
        lyricsHeader.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));

        ui.MusicRefs.musicLyricsMiniArt = new CavernizeAndroid.Ui.Music.RoundedArtworkView(Host) {
            PreferredSizeDp = 46,
            CornerDp = 10f
        };
        ui.MusicRefs.musicLyricsMiniArt.Click += (_, _) => ui.Music.NowPlaying.SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode.Cover);
        lyricsHeader.AddView(ui.MusicRefs.musicLyricsMiniArt, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(46), ui.Shell.Helpers.Dp(46)) { RightMargin = ui.Shell.Helpers.Dp(10) });

        LinearLayout lyricsMetaCol = new(Host) { Orientation = Orientation.Vertical };
        ui.MusicRefs.musicLyricsHeaderTitle = ui.Shell.Helpers.Label(S["PlayerEmptyTitle"], 16f, ColText);
        ui.MusicRefs.musicLyricsHeaderTitle.SetTypeface(sfBold, TypefaceStyle.Bold);
        ui.MusicRefs.musicLyricsHeaderTitle.SetSingleLine(true);
        ui.MusicRefs.musicLyricsHeaderTitle.Ellipsize = TextUtils.TruncateAt.End;
        ui.MusicRefs.musicLyricsHeaderSub = ui.Shell.Helpers.Label(S["LyricsTapHint"], 12.5f, Color.Argb(182, 252, 252, 255));
        ui.MusicRefs.musicLyricsHeaderSub.SetTypeface(sfReg, TypefaceStyle.Normal);
        ui.MusicRefs.musicLyricsHeaderSub.SetSingleLine(true);
        ui.MusicRefs.musicLyricsHeaderSub.Ellipsize = TextUtils.TruncateAt.End;
        lyricsMetaCol.AddView(ui.MusicRefs.musicLyricsHeaderTitle);
        lyricsMetaCol.AddView(ui.MusicRefs.musicLyricsHeaderSub);
        lyricsMetaCol.Click += (_, _) => ui.Music.NowPlaying.SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode.Cover);
        lyricsHeader.AddView(lyricsMetaCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        ui.MusicRefs.musicLyricsSingToggleBtn = new LinearLayout(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false,
            Clickable = true,
            Focusable = true,
            ContentDescription = S["LyricsSingToggleDesc"]
        };
        ui.MusicRefs.musicLyricsSingToggleBtn.SetGravity(GravityFlags.CenterVertical);
        ui.MusicRefs.musicLyricsSingToggleBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
        ui.MusicRefs.musicLyricsSingToggleBtn.SetPadding(ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6));
        ui.MusicRefs.musicLyricsSingToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(
            Host, Color.Argb(38, 255, 255, 255), 99f, Color.Argb(58, 255, 255, 255), 0.9f);
        ui.MusicRefs.musicLyricsSingToggleIcon = new OneUiIconView(Host, OneUiIconType.Microphone, Color.Argb(230, 252, 252, 255));
        ui.MusicRefs.musicLyricsSingToggleBtn.AddView(ui.MusicRefs.musicLyricsSingToggleIcon, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(15), ui.Shell.Helpers.Dp(15)) { RightMargin = ui.Shell.Helpers.Dp(5) });
        ui.MusicRefs.musicLyricsSingToggleText = ui.Shell.Helpers.Label(S["LyricsSingTogglePill"], 11.5f, Color.Argb(230, 252, 252, 255));
        ui.MusicRefs.musicLyricsSingToggleText.SetTypeface(sfSemi, TypefaceStyle.Bold);
        ui.MusicRefs.musicLyricsSingToggleText.SetIncludeFontPadding(false);
        ui.MusicRefs.musicLyricsSingToggleText.SetSingleLine(true);
        ui.MusicRefs.musicLyricsSingToggleText.Ellipsize = TextUtils.TruncateAt.End;
        ui.MusicRefs.musicLyricsSingToggleBtn.AddView(ui.MusicRefs.musicLyricsSingToggleText);
        OneUiTheme.AttachRecoil(ui.MusicRefs.musicLyricsSingToggleBtn, 0.94f);
        ui.MusicRefs.musicLyricsSingToggleBtn.Click += (_, _) => {
            ui.MusicRefs.isLyricsSingDockExpanded = !ui.MusicRefs.isLyricsSingDockExpanded;
            if (ui.MusicRefs.musicLyricsSingDock != null) {
                ui.MusicRefs.musicLyricsSingDock.Visibility = ui.MusicRefs.isLyricsSingDockExpanded ? ViewStates.Visible : ViewStates.Gone;
            }
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
        };
        lyricsHeader.AddView(ui.MusicRefs.musicLyricsSingToggleBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
            LeftMargin = ui.Shell.Helpers.Dp(8)
        });
        ui.MusicRefs.musicLyricsContainer.AddView(lyricsHeader);

        MusicLyricsView = new AppleMusicLyricsView(Host) {
            WordHighlightStyle = (LyricsWordHighlightStyle)Store.LyricsHighlightStyleIndex
        };
        MusicLyricsView.LineSeekRequested += sec => ui.Sound.Transport.SeekAbsoluteSeconds(sec);
        ui.MusicRefs.musicLyricsContainer.AddView(MusicLyricsView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // W14/W27: 2-Tier Apple Music Sing Dock (collapsed by default; expanded on demand via lyricsHeader Sing pill)
        ui.MusicRefs.musicLyricsSingDock = new LinearLayout(Host) {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        ui.MusicRefs.musicLyricsSingDock.Background = OneUiTheme.CreateRoundedDrawable(
            Host, Color.Argb(44, 20, 22, 32), 18f, Color.Argb(48, 255, 255, 255), 0.9f);
        ui.MusicRefs.musicLyricsSingDock.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8));

        // Tier 1 Header: Mic icon + Vocals label + un-crushed % readout + right-aligned Vocal DNA / Voiceprint status pill
        LinearLayout singTopRow = ui.Shell.Helpers.HRow();
        singTopRow.SetGravity(GravityFlags.CenterVertical);
        ui.MusicRefs.musicLyricsSingMicIcon = new OneUiIconView(Host, OneUiIconType.Microphone, OneUiTheme.PrimaryHigh);
        singTopRow.AddView(ui.MusicRefs.musicLyricsSingMicIcon, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)) { RightMargin = ui.Shell.Helpers.Dp(6) });

        TextView singLabelTv = ui.Shell.Helpers.Label(S["SingVocalLevelTitle"], 11.8f, ColText);
        singLabelTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
        singLabelTv.SetSingleLine(true);
        singLabelTv.Ellipsize = TextUtils.TruncateAt.End;
        singTopRow.AddView(singLabelTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsSingPctText = ui.Shell.Helpers.Label($"{Math.Clamp((int)Math.Round(Store.KaraokeVocalLevel * 100f), 0, 100)}%", 11.5f, OneUiTheme.PrimaryHigh);
        ui.MusicRefs.musicLyricsSingPctText.SetTypeface(sfBold, TypefaceStyle.Bold);
        ui.MusicRefs.musicLyricsSingPctText.SetIncludeFontPadding(false);
        ui.MusicRefs.musicLyricsSingPctText.SetSingleLine(true);
        ui.MusicRefs.musicLyricsSingPctText.SetMinimumWidth(ui.Shell.Helpers.Dp(40));
        singTopRow.AddView(ui.MusicRefs.musicLyricsSingPctText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(8) });

        LinearLayout singDnaPillHost = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        singDnaPillHost.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);

        MusicLyricsAiStatusText = ui.Shell.Helpers.Label(S["SingDockDnaIdlePill"], 10.2f, OneUiTheme.TextSecondary);
        MusicLyricsAiStatusText.SetTypeface(sfSemi, TypefaceStyle.Bold);
        MusicLyricsAiStatusText.SetIncludeFontPadding(false);
        MusicLyricsAiStatusText.SetSingleLine(true);
        MusicLyricsAiStatusText.Ellipsize = TextUtils.TruncateAt.End;
        MusicLyricsAiStatusText.Gravity = GravityFlags.Center;
        MusicLyricsAiStatusText.SetPadding(ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(3));
        MusicLyricsAiStatusText.Background = OneUiTheme.CreateRoundedDrawable(
            Host, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.8f);
        OneUiTheme.AttachRecoil(MusicLyricsAiStatusText, 0.94f);
        MusicLyricsAiStatusText.Click += (_, _) => ui.Settings.VocalChain.ShowAutoVocalMixMatchModal();

        singDnaPillHost.AddView(MusicLyricsAiStatusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        singTopRow.AddView(singDnaPillHost, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        ui.MusicRefs.musicLyricsSingDock.AddView(singTopRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        ui.MusicRefs.musicLyricsVocalSeekBar = new OneUiSeekBar(Host) {
            Max = 100,
            Progress = Math.Clamp((int)Math.Round(Store.KaraokeVocalLevel * 100f), 0, 100),
            DefaultProgress = 100,
            HasDefaultReset = true,
            SlimVolumeMode = true
        };
        ui.MusicRefs.musicLyricsVocalSeekBar.UserProgressChanged += v => ui.Music.LyricsSing.ApplyLyricsSingVocalLevel(v);
        ui.MusicRefs.musicLyricsVocalSeekBar.ResetRequested += v => ui.Music.LyricsSing.ApplyLyricsSingVocalLevel(v);
        ui.MusicRefs.musicLyricsSingDock.AddView(ui.MusicRefs.musicLyricsVocalSeekBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        // Tier 2: Horizontal scrollable row of compact plain-label chips (minH 30dp overriding PillButton 40dp)
        Button MakeSingDockChip(string text, Action onClick, bool active = false) {
            Button b = ui.Shell.Helpers.PillButton(text, onClick, active);
            b.TextSize = 10.8f;
            b.SetSingleLine(true);
            b.Ellipsize = TextUtils.TruncateAt.End;
            b.SetMinimumWidth(0);
            b.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
            b.SetMinHeight(ui.Shell.Helpers.Dp(30));
            b.SetPadding(ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(11), ui.Shell.Helpers.Dp(4));
            return b;
        }

        LinearLayout singChipsRow = new(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        singChipsRow.SetGravity(GravityFlags.CenterVertical);

        ui.MusicRefs.musicLyricsKaraokeBtn = MakeSingDockChip(S["SingDockKaraokeChip"], () =>
            ui.Music.LyricsSing.ApplyLyricsSingVocalLevel(Store.SpatialKaraokeEnabled ? 100 : 20));
        singChipsRow.AddView(ui.MusicRefs.musicLyricsKaraokeBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsPureInstrBtn = MakeSingDockChip(
            Store.KaraokePreserveBackingVocals ? S["SingDockKeepBackingChip"] : S["SingDockPureInstrChip"],
            () => ui.Neural.PlayAi.TogglePureInstrumentalMode(fromSingDock: true),
            active: !Store.KaraokePreserveBackingVocals);
        singChipsRow.AddView(ui.MusicRefs.musicLyricsPureInstrBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsLiveMicBtn = MakeSingDockChip(S["SingDockLiveMicChip"], () => {
            bool next = !Store.LiveMicEnabled;
            if (next) {
                ui.Shell.Permissions.RequestRecordAudioPermissionIfNeeded();
                if (!Store.ProAudioEnabled) {
                    Store.ProAudioEnabled = true;
                }
            }
            Store.LiveMicEnabled = next;
            if (ui.SettingsRefs.proAudioLiveMicSwitch != null && ui.SettingsRefs.proAudioLiveMicSwitch.Checked != next) {
                ui.SettingsRefs.proAudioLiveMicSwitch.Checked = next;
            }
            ui.Settings.ProAudio.ApplyAndRefreshProAudio();
            ui.Settings.VocalChain.ApplyAndRefreshVocalChain();
            ui.Music.LyricsSing.RefreshLyricsSingDockUi();
        });
        singChipsRow.AddView(ui.MusicRefs.musicLyricsLiveMicBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsMicSourceBtn = MakeSingDockChip(S["SingDockMicSrcPhoneChip"], () => {
            int nextSrc = (Math.Clamp(Store.ProAudioMicSource, 0, 2) + 1) % 3;
            ui.Settings.ProAudio.ApplyMicSourceSelection((Cavernize.Logic.Spatial.ProAudioMicSource)nextSrc, showFeedbackToast: true);
        });
        singChipsRow.AddView(ui.MusicRefs.musicLyricsMicSourceBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsMixMatchBtn = MakeSingDockChip(S["SingDockMixMatchChip"], ui.Settings.VocalChain.ShowAutoVocalMixMatchModal);
        singChipsRow.AddView(ui.MusicRefs.musicLyricsMixMatchBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsVocalAbBtn = MakeSingDockChip(S["SingDockVocalAbWetChip"], () => {
            if (ui.PlayerEngine == null) {
                return;
            }
            ui.PlayerEngine.VocalChainBypassed = !ui.PlayerEngine.VocalChainBypassed;
            ui.Settings.VocalChain.ApplyAndRefreshVocalChain();
        });
        ui.MusicRefs.musicLyricsVocalAbBtn.Visibility = Store.LiveMicEnabled ? ViewStates.Visible : ViewStates.Gone;
        singChipsRow.AddView(ui.MusicRefs.musicLyricsVocalAbBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsScarlettBtn = MakeSingDockChip(S["SingScarlettQuickBtn"], ui.Settings.Scarlett.ShowScarlett2i2ControlsModal);
        ui.MusicRefs.musicLyricsScarlettBtn.Visibility = ViewStates.Gone; // Shown only when a USB audio interface is connected
        singChipsRow.AddView(ui.MusicRefs.musicLyricsScarlettBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        MusicLyricsAiPrepBtn = MakeSingDockChip(S["NeuralPrepBtn"], () =>
            ui.Neural.Prep.PrepareActiveTrackNeuralStemsAsync(Cavernize.Logic.Spatial.NeuralPipelineGoal.SpatialKaraoke));
        singChipsRow.AddView(MusicLyricsAiPrepBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

        ui.MusicRefs.musicLyricsCacheBtn = MakeSingDockChip(S["SingDockCacheChip"], ui.Neural.PlayAi.ShowKaraokeCacheInspectorDialog);
        singChipsRow.AddView(ui.MusicRefs.musicLyricsCacheBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        HorizontalScrollView singChipsScroll = new(Host) {
            HorizontalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.Never
        };
        singChipsScroll.AddView(singChipsRow, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent));
        ui.MusicRefs.musicLyricsSingDock.AddView(singChipsScroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent));

        ui.MusicRefs.musicLyricsContainer.AddView(ui.MusicRefs.musicLyricsSingDock, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(6)
        });
        return ui.MusicRefs.musicLyricsContainer;
    }

    internal void BuildMusicPlayerTitleAndSeekSection(LinearLayout musicNowPlayingSection, Typeface sfBold, Typeface sfSemi, Typeface sfReg) {
        // 2. Apple Music Title + Artist Row (clean, zero duplicate buttons)
        ui.MusicRefs.musicTitleRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicTitleRow.SetGravity(GravityFlags.CenterVertical);

        LinearLayout titleMetaCol = new(Host) { Orientation = Orientation.Vertical };
        ui.MusicRefs.musicTitleText = new TextView(Host) {
            Text = S["PlayerEmptyTitle"],
            TextSize = 19.5f
        };
        ui.MusicRefs.musicTitleText.SetTextColor(ColText);
        ui.MusicRefs.musicTitleText.SetTypeface(sfBold, TypefaceStyle.Bold);
        ui.MusicRefs.musicTitleText.SetSingleLine(true);
        ui.MusicRefs.musicTitleText.Ellipsize = TextUtils.TruncateAt.End;
        titleMetaCol.AddView(ui.MusicRefs.musicTitleText);

        ui.MusicRefs.musicArtistText = new TextView(Host) {
            Text = S["PlayerEmptySub"],
            TextSize = 14f
        };
        ui.MusicRefs.musicArtistText.SetTextColor(Color.Argb(182, 252, 252, 255));
        ui.MusicRefs.musicArtistText.SetTypeface(sfReg, TypefaceStyle.Normal);
        ui.MusicRefs.musicArtistText.SetSingleLine(true);
        ui.MusicRefs.musicArtistText.Ellipsize = TextUtils.TruncateAt.End;
        titleMetaCol.AddView(ui.MusicRefs.musicArtistText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(1)
        });
        ui.MusicRefs.musicTitleRow.AddView(titleMetaCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        musicNowPlayingSection.AddView(ui.MusicRefs.musicTitleRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        // 3. One UI 9 Wave Media Seekbar + Compact Centered Audio Spec Badge & Format Variant Pill (26dp)
        MusicWaveSeekBar = new OneUiWaveMediaSeekBar(Host) {
            Max = 1000,
            CurrentTimeText = "00:00",
            TotalTimeText = "00:00"
        };
        MusicWaveSeekBar.SetThemeByColor(OneUiTheme.Primary);
        MusicWaveSeekBar.StartTrackingTouch += () => ui.Sound.Transport.IsUserSeeking = true;
        MusicWaveSeekBar.ProgressChanged += (prog, fromUser) => {
            if (fromUser && ui.PlayerEngine.TotalSeconds > 0) {
                double preview = prog / 1000.0 * ui.PlayerEngine.TotalSeconds;
                string curStr = $"{TimeSpan.FromSeconds(preview):mm\\:ss}";
                string totStr = $"{TimeSpan.FromSeconds(ui.PlayerEngine.TotalSeconds):mm\\:ss}";
                MusicWaveSeekBar.CurrentTimeText = curStr;
                MusicWaveSeekBar.TotalTimeText = totStr;
                MusicWaveSeekBar.Invalidate();
                if (ui.Sound.Transport.PlaybackSeekBar != null) {
                    ui.Sound.Transport.PlaybackSeekBar.Progress = prog;
                    ui.Sound.Transport.PlaybackSeekBar.CurrentTimeText = curStr;
                    ui.Sound.Transport.PlaybackSeekBar.TotalTimeText = totStr;
                    ui.Sound.Transport.PlaybackSeekBar.Invalidate();
                }
            }
        };
        MusicWaveSeekBar.StopTrackingTouch += () => {
            ui.Sound.Transport.IsUserSeeking = false;
            if (ui.PlayerEngine.TotalSeconds > 0) {
                ui.Sound.Transport.SeekAbsoluteSeconds(MusicWaveSeekBar.Progress / 1000.0 * ui.PlayerEngine.TotalSeconds);
            }
        };
        musicNowPlayingSection.AddView(MusicWaveSeekBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        ui.MusicRefs.musicSpatialBadgePill = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicSpatialBadgePill.SetGravity(GravityFlags.Center);
        ui.MusicRefs.musicSpatialBadgePill.SetMinimumWidth(ui.Shell.Helpers.Dp(26));
        ui.MusicRefs.musicSpatialBadgePill.SetMinimumHeight(ui.Shell.Helpers.Dp(26));
        ui.MusicRefs.musicSpatialBadgePill.SetPadding(ui.Shell.Helpers.Dp(9), 0, ui.Shell.Helpers.Dp(9), 0);
        ui.MusicRefs.musicSpatialBadgePill.Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(38, 255, 255, 255), 0.8f);
        ui.MusicRefs.musicSpatialBadgePill.ClipToOutline = true;
        ui.MusicRefs.musicSpatialBadgePill.OutlineProvider = new RoundedClipOutlineProvider(ui.Shell.Helpers.Dp(13));
        OneUiTheme.AttachRecoil(ui.MusicRefs.musicSpatialBadgePill, 0.94f);
        ui.MusicRefs.musicSpatialBadgeIcon = new OneUiIconView(Host, OneUiIconType.Sparkles, Color.Argb(228, 252, 252, 255));
        ui.MusicRefs.musicSpatialBadgeText = ui.Shell.Helpers.Label(S["PlayerBadgeSpatial"], 10.5f, Color.Argb(232, 252, 252, 255));
        ui.MusicRefs.musicSpatialBadgeText.Gravity = GravityFlags.Center;
        ui.MusicRefs.musicSpatialBadgeText.SetIncludeFontPadding(false);
        ui.MusicRefs.musicSpatialBadgeText.SetSingleLine(true);
        ui.MusicRefs.musicSpatialBadgeText.Ellipsize = TextUtils.TruncateAt.End;
        ui.MusicRefs.musicSpatialBadgeText.SetTypeface(sfSemi, TypefaceStyle.Bold);
        ui.MusicRefs.musicSpatialBadgePill.AddView(ui.MusicRefs.musicSpatialBadgeIcon, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(12)) { RightMargin = ui.Shell.Helpers.Dp(5) });
        ui.MusicRefs.musicSpatialBadgePill.AddView(ui.MusicRefs.musicSpatialBadgeText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.MatchParent));
        ui.MusicRefs.musicSpatialBadgePill.Click += (_, _) => ui.Music.Modals.ShowAudioSpecDialog();

        ui.MusicRefs.musicFormatSwitchRow = new LinearLayout(Host) {
            Orientation = Orientation.Horizontal,
            BaselineAligned = false
        };
        ui.MusicRefs.musicFormatSwitchRow.SetGravity(GravityFlags.Center);
        ui.MusicRefs.musicFormatSwitchRow.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2));

        ui.MusicRefs.musicFormatScrollView = new HorizontalScrollView(Host) {
            HorizontalScrollBarEnabled = false,
            OverScrollMode = OverScrollMode.Never,
            FillViewport = true
        };
        ui.MusicRefs.musicFormatScrollView.AddView(ui.MusicRefs.musicFormatSwitchRow, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.MatchParent) {
            Gravity = GravityFlags.Center
        });

        ui.MusicRefs.musicFormatPillContainer = new FrameLayout(Host) {
            Visibility = ViewStates.Gone,
            ClipToOutline = true,
            OutlineProvider = new RoundedClipOutlineProvider(ui.Shell.Helpers.Dp(13))
        };
        ui.MusicRefs.musicFormatPillContainer.Background = OneUiTheme.CreateRoundedDrawable(Host, Color.Argb(36, 255, 255, 255), 99f, Color.Argb(44, 255, 255, 255), 0.8f);
        ui.MusicRefs.musicFormatPillContainer.AddView(ui.MusicRefs.musicFormatScrollView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent) {
            Gravity = GravityFlags.Center
        });

        ui.MusicRefs.badgeFormatRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.badgeFormatRow.SetGravity(GravityFlags.Center);
        ui.MusicRefs.badgeFormatRow.AddView(ui.MusicRefs.musicSpatialBadgePill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(26)));
        ui.MusicRefs.badgeFormatRow.AddView(ui.MusicRefs.musicFormatPillContainer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ui.Shell.Helpers.Dp(26)) {
            LeftMargin = ui.Shell.Helpers.Dp(7)
        });
        musicNowPlayingSection.AddView(ui.MusicRefs.badgeFormatRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(2),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });
    }

    internal void BuildMusicPlayerTransportAndUtilityControls(LinearLayout musicNowPlayingSection, Typeface sfSemi) {
        // 4. Unified One UI 9 + Apple Music Transport Row:
        // Track Skip buttons OUTER [SkipPrevious] | Seek seconds INNER [-10s] | [Play/Pause] | [+10s] | [SkipNext]
        LinearLayout transportRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicTransportRow = transportRow;
        transportRow.SetGravity(GravityFlags.Center);

        FrameLayout rewBtn = CoreCtrl.MakeUnifiedGlassTransportBtn(OneUiIconType.SkipPrevious, 48, 26, frostedCircle: false, Color.Argb(245, 252, 252, 255), QueueNav.HandleMusicSkipPrevious, out _);
        FrameLayout seekBackBtn = CoreCtrl.MakeUnifiedGlassTransportBtn(OneUiIconType.Rewind10, 44, 21, frostedCircle: false, Color.Argb(186, 252, 252, 255), () => ui.Sound.Transport.SeekRelative(-10), out _);
        FrameLayout playCircleBtn = CoreCtrl.MakeUnifiedGlassTransportBtn(OneUiIconType.Play, 62, 31, frostedCircle: true, Color.White, ui.Sound.Transport.TogglePlayPause, out OneUiIconView playIcon);
        MusicPlayIcon = playIcon;
        playCircleBtn.ContentDescription = "Play / Pause";
        FrameLayout seekFwdBtn = CoreCtrl.MakeUnifiedGlassTransportBtn(OneUiIconType.Forward10, 44, 21, frostedCircle: false, Color.Argb(186, 252, 252, 255), () => ui.Sound.Transport.SeekRelative(10), out _);
        FrameLayout fwdBtn = CoreCtrl.MakeUnifiedGlassTransportBtn(OneUiIconType.SkipNext, 48, 26, frostedCircle: false, Color.Argb(245, 252, 252, 255), QueueNav.HandleMusicSkipNext, out _);

        transportRow.AddView(rewBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(48), ui.Shell.Helpers.Dp(50)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        transportRow.AddView(seekBackBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(44), ui.Shell.Helpers.Dp(46)) { RightMargin = ui.Shell.Helpers.Dp(12) });
        transportRow.AddView(playCircleBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(62), ui.Shell.Helpers.Dp(62)) { RightMargin = ui.Shell.Helpers.Dp(12) });
        transportRow.AddView(seekFwdBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(44), ui.Shell.Helpers.Dp(46)) { RightMargin = ui.Shell.Helpers.Dp(8) });
        transportRow.AddView(fwdBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(48), ui.Shell.Helpers.Dp(50)));
        musicNowPlayingSection.AddView(transportRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 5. Apple Music Volume Row (SpeakerLow + slim Samsung relative-drag slider + SpeakerHigh)
        LinearLayout volRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicVolRow = volRow;
        volRow.SetGravity(GravityFlags.CenterVertical);

        OneUiIconView lowSpk = new(Host, OneUiIconType.SpeakerLow, Color.Argb(165, 252, 252, 255));
        lowSpk.Click += (_, _) => ui.Music.VolumeSub.StepMasterVolumeByDelta(-1);
        volRow.AddView(lowSpk, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) { RightMargin = ui.Shell.Helpers.Dp(10) });

        int initVolPct = ui.Music.VolumeSub.IsDirectUsbSoftwareVolumeActive()
            ? Math.Clamp((int)Math.Round(Store.PlayerVolume * 100), 0, 100)
            : ui.Music.VolumeSub.ReadSystemMediaVolumePercent(out _, out _);
        MusicVolSeekBar = new OneUiSeekBar(Host) {
            Max = 100,
            Progress = initVolPct,
            DefaultProgress = 50,
            HasDefaultReset = false,
            SlimVolumeMode = true
        };
        MusicVolSeekBar.UserProgressChanged += v => ui.Music.VolumeSub.SetMasterVolumePercent(v);
        MusicVolSeekBar.ResetRequested += v => ui.Music.VolumeSub.SetMasterVolumePercent(v);
        volRow.AddView(MusicVolSeekBar, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        OneUiIconView highSpk = new(Host, OneUiIconType.SpeakerHigh, Color.Argb(165, 252, 252, 255));
        highSpk.Click += (_, _) => ui.Music.VolumeSub.StepMasterVolumeByDelta(+1);
        volRow.AddView(highSpk, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(20), ui.Shell.Helpers.Dp(20)) { LeftMargin = ui.Shell.Helpers.Dp(10) });

        musicNowPlayingSection.AddView(volRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 6. Unified Spatial & AI Hierarchy: [ Upmix: Direct / 7.1 / 3D ]  [ HRTF Profile ]  [ AI Engine ]  [ (i) ]
        LinearLayout spatialToggleRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicSpatialToggleRow = spatialToggleRow;
        spatialToggleRow.SetGravity(GravityFlags.CenterVertical);

        (ui.MusicRefs.musicUpmixToggleBtn, ui.MusicRefs.musicUpmixIcon, ui.MusicRefs.musicUpmixText) = CoreCtrl.MakeCompactSpatialPill(
            OneUiIconType.HeightUp, S["PlayTabUpmixDirectShort"], sfSemi,
            () => ui.Shell.RoomSignal.SetClassicUpmixMode((ui.Settings.Audio.ResolveUpmixModeIndex() + 1) % 3));
        ui.MusicRefs.musicUpmixToggleBtn.LongClick += (_, e) => {
            ui.Neural.CacheInspector.ShowPlayTabSpatialUpmixDialog();
            e.Handled = true;
        };

        (ui.MusicRefs.musicBottomSpatialBtn, ui.MusicRefs.musicBottomSpatialIcon, ui.MusicRefs.musicBottomSpatialText) = CoreCtrl.MakeCompactSpatialPill(
            OneUiIconType.Headphones, S["BentoHrtf"], sfSemi, ui.Shell.RoomSignal.ToggleActiveOutputSpatialization);
        ui.MusicRefs.musicBottomSpatialBtn.LongClick += (_, e) => {
            ui.Shell.RoomSignal.OpenActiveOutputSpatializationSheet();
            e.Handled = true;
        };

        (ui.MusicRefs.musicAiToggleBtn, ui.MusicRefs.musicAiToggleIcon, ui.MusicRefs.musicAiToggleText) = CoreCtrl.MakeCompactSpatialPill(
            OneUiIconType.Sparkles, S["PlayTabAiOffShort"], sfSemi, ui.Neural.PlayAi.TogglePlayTabAiProcessing);
        ui.MusicRefs.musicAiToggleBtn.LongClick += (_, e) => {
            ui.Neural.PlayAi.ShowPlayTabAiModeDialog();
            e.Handled = true;
        };

        FrameLayout spatialHelpBtn = new(Host) {
            ContentDescription = S["PlayTabSpatialGuideTitle"]
        };
        spatialHelpBtn.Background = OneUiTheme.CreateRoundedDrawable(
            Host,
            Color.Argb(28, 255, 255, 255),
            99f,
            Color.Argb(40, 255, 255, 255),
            0.8f);
        OneUiTheme.AttachRecoil(spatialHelpBtn, 0.88f);
        spatialHelpBtn.AddView(
            new OneUiIconView(Host, OneUiIconType.Info, Color.Argb(205, 244, 246, 252)),
            new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(15), ui.Shell.Helpers.Dp(15)) { Gravity = GravityFlags.Center });
        spatialHelpBtn.Click += (_, _) => ui.Neural.CacheInspector.ShowPlayTabSpatialHierarchyHelpDialog();

        spatialToggleRow.AddView(ui.MusicRefs.musicUpmixToggleBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
        spatialToggleRow.AddView(ui.MusicRefs.musicBottomSpatialBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
        spatialToggleRow.AddView(ui.MusicRefs.musicAiToggleBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(5) });
        spatialToggleRow.AddView(spatialHelpBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(30), ui.Shell.Helpers.Dp(30)));
        musicNowPlayingSection.AddView(spatialToggleRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 7. Integrated 4-Slot Bottom Utility Row: [ Letra / CC ] | [ Buscar Online ] | [ Repetir ] | [ + (Sala 3D & Nav Bar) ]
        LinearLayout bottomActionRow = ui.Shell.Helpers.HRow();
        ui.MusicRefs.musicBottomActionRow = bottomActionRow;
        bottomActionRow.SetGravity(GravityFlags.CenterVertical);

        ui.MusicRefs.musicBottomLeftBtn = new FrameLayout(Host);
        OneUiTheme.AttachRecoil(ui.MusicRefs.musicBottomLeftBtn, 0.88f);
        ui.MusicRefs.musicBottomLeftIcon = new OneUiIconView(Host, OneUiIconType.LyricsQuote, Color.Argb(195, 252, 252, 255));
        ui.MusicRefs.musicBottomLeftBtn.AddView(ui.MusicRefs.musicBottomLeftIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(21), ui.Shell.Helpers.Dp(21)) { Gravity = GravityFlags.Center });
        ui.MusicRefs.musicBottomLeftBtn.Click += (_, _) => {
            if (ui.ShellState.currentMediaMeta?.HasVideo == true) {
                ui.Music.VolumeSub.ShowSubtitlesDialog();
            } else {
                ui.Music.NowPlaying.SetPlayerStageMode(CoreCtrl.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics
                    ? CavernizeAndroid.Ui.PlayerStageMode.Cover
                    : CavernizeAndroid.Ui.PlayerStageMode.Lyrics);
            }
        };

        FrameLayout bottomOnlineBtn = new(Host);
        OneUiTheme.AttachRecoil(bottomOnlineBtn, 0.88f);
        OneUiIconView bottomOnlineIcon = new(Host, OneUiIconType.Globe, Color.Argb(195, 252, 252, 255));
        bottomOnlineBtn.AddView(bottomOnlineIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(21), ui.Shell.Helpers.Dp(21)) { Gravity = GravityFlags.Center });
        bottomOnlineBtn.Click += (_, _) => {
            if (ui.ShellState.currentMediaMeta?.HasVideo == true) {
                ui.Music.VolumeSub.ShowOnlineSubtitlesSearchDialog();
            } else {
                ui.Music.OnlineModals.ShowOnlineMetadataDialog();
            }
        };

        ui.MusicRefs.musicBottomLoopBtn = new FrameLayout(Host);
        OneUiTheme.AttachRecoil(ui.MusicRefs.musicBottomLoopBtn, 0.88f);
        ui.MusicRefs.musicBottomLoopIcon = new OneUiIconView(Host, OneUiIconType.RepeatLoop, Color.Argb(195, 252, 252, 255));
        ui.MusicRefs.musicBottomLoopBtn.AddView(ui.MusicRefs.musicBottomLoopIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(21), ui.Shell.Helpers.Dp(21)) { Gravity = GravityFlags.Center });
        ui.MusicRefs.musicBottomLoopBtn.Click += (_, _) => ui.Sound.Transport.ToggleLoopMode();

        // Compact frosted '+' pill integrated directly on the right side of the utility row (1-click jump to Sala 3D + full nav bar)
        FrameLayout bottomMoreBtn = new(Host);
        bottomMoreBtn.Background = OneUiTheme.CreateRoundedDrawable(
            Host, Color.Argb(54, 255, 255, 255), 999f, Color.Argb(84, 255, 255, 255), 1f);
        OneUiTheme.AttachRecoil(bottomMoreBtn, 0.88f);
        OneUiIconView bottomMoreIcon = new(Host, OneUiIconType.Plus, Color.Argb(248, 252, 252, 255));
        bottomMoreBtn.AddView(bottomMoreIcon, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(18), ui.Shell.Helpers.Dp(18)) { Gravity = GravityFlags.Center });

        ui.ShellState.settingsUpdateDotCollapsed = new View(Host) { Visibility = ViewStates.Gone };
        ui.ShellState.settingsUpdateDotCollapsed.Background = OneUiTheme.CreateRoundedDrawable(Host, OneUiTheme.FunctionalGreen, 99f);
        bottomMoreBtn.AddView(ui.ShellState.settingsUpdateDotCollapsed, new FrameLayout.LayoutParams(ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(6)) {
            Gravity = GravityFlags.Top | GravityFlags.End,
            TopMargin = ui.Shell.Helpers.Dp(4),
            RightMargin = ui.Shell.Helpers.Dp(7)
        });
        bottomMoreBtn.Click += (_, _) => NowPlayingSheet.SelectNowPlayingSubView(2);
        bottomMoreBtn.LongClick += (_, ev) => {
            ui.Shell.Modular.EnterModularInlineEditMode(isRoomTab: false);
            ev.Handled = true;
        };

        LinearLayout slot1 = ui.Shell.Helpers.HRow(); slot1.SetGravity(GravityFlags.Center); slot1.AddView(ui.MusicRefs.musicBottomLeftBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(46), ui.Shell.Helpers.Dp(34)));
        LinearLayout slot2 = ui.Shell.Helpers.HRow(); slot2.SetGravity(GravityFlags.Center); slot2.AddView(bottomOnlineBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(46), ui.Shell.Helpers.Dp(34)));
        LinearLayout slot3 = ui.Shell.Helpers.HRow(); slot3.SetGravity(GravityFlags.Center); slot3.AddView(ui.MusicRefs.musicBottomLoopBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(46), ui.Shell.Helpers.Dp(34)));
        LinearLayout slot4 = ui.Shell.Helpers.HRow(); slot4.SetGravity(GravityFlags.Center); slot4.AddView(bottomMoreBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(48), ui.Shell.Helpers.Dp(34)));

        bottomActionRow.AddView(slot1, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        bottomActionRow.AddView(slot2, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        bottomActionRow.AddView(slot3, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        bottomActionRow.AddView(slot4, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        musicNowPlayingSection.AddView(bottomActionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
    }
}
