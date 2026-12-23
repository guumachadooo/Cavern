using Android.Graphics;
using Android.Views;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages the Lyrics Sing Dock (karaoke vocal level, live mic routing,
/// neural cache inspection badge, and Mix-Match/Scarlett quick pills).
/// </summary>
public sealed class MusicLyricsSingDockController {
    readonly MainUiContext ui;
    string lastLyricsSingDockSig = "";

    public MusicLyricsSingDockController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void ApplyLyricsSingVocalLevel(int pct) {
        MainActivity host = ui.Host;
        int clamped = Math.Clamp(pct, 0, 100);
        bool shouldEnableKaraoke = clamped < 99;
        float level01 = shouldEnableKaraoke ? clamped * 0.01f : 1.0f;
        ui.Store.KaraokeVocalLevel = level01;
        if (ui.Store.SpatialKaraokeEnabled != shouldEnableKaraoke) {
            ui.Store.SpatialKaraokeEnabled = shouldEnableKaraoke;
            _ = ui.PlayerEngine?.ApplyNeuralConfigAsync(ui.Store.BuildNeuralAudioConfig());
        } else {
            ui.PlayerEngine?.SetKaraokeVocalLevel(level01);
        }
        if (ui.SettingsRefs.karaokeVocalLevelBar != null && ui.SettingsRefs.karaokeVocalLevelBar.Progress != clamped) {
            ui.SettingsRefs.karaokeVocalLevelBar.Progress = clamped;
            ui.SettingsRefs.karaokeVocalLevelBar.Invalidate();
        }
        if (ui.SettingsRefs.spatialKaraokeSwitch != null && ui.SettingsRefs.spatialKaraokeSwitch.Checked != ui.Store.SpatialKaraokeEnabled) {
            ui.SettingsRefs.spatialKaraokeSwitch.Checked = ui.Store.SpatialKaraokeEnabled;
        }
        RefreshLyricsSingDockUi();
        ui.Export.ConverterTab.RefreshStudioW12ContextUi();
    }

    public void RefreshLyricsSingDockUi() {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicLyricsSingDock == null || ui.Store == null) {
            return;
        }
        int pct = Math.Clamp((int)Math.Round(ui.Store.KaraokeVocalLevel * 100f), 0, 100);
        bool micEnabled = ui.Store.LiveMicEnabled;
        int micSrc = Math.Clamp(ui.Store.ProAudioMicSource, 0, 2);
        bool dryBypass = ui.PlayerEngine?.VocalChainBypassed == true;
        bool karaokeOn = ui.Store.SpatialKaraokeEnabled && pct < 99;
        bool hasUsb = ui.UsbProAudioManager?.CurrentSnapshot?.IsAttached == true;
        bool hasDna = ui.PlayerEngine?.VocalMixMatchStage?.ActiveDna?.IsExtractedFromSong == true;
        bool hasVp = ui.PlayerEngine?.VocalMixMatchStage?.HasMicVoiceprint == true;
        bool hasNeuralLead = ui.PlayerEngine?.NeuralStage?.HasIsolatedNeuralVocalReference == true;
        bool preserveBacking = ui.Store.KaraokePreserveBackingVocals;
        bool prepRunning = ui.ShellState.isNeuralPrepRunning;

        NeuralTrackCacheEntryInfo dockCacheEntry = null;
        NeuralCacheConfigComparison dockCacheCmp = null;
        int cacheBadgeState = 0; // 0 = not cached, 1 = cached match, 2 = cached diff
        if (ui.MusicRefs.isLyricsSingDockExpanded) {
            (dockCacheEntry, dockCacheCmp) = ui.Neural.CacheInspector.InspectActiveSongCacheState(NeuralPipelineGoal.SpatialKaraoke);
            if (dockCacheEntry != null) {
                cacheBadgeState = dockCacheCmp != null && !dockCacheCmp.MatchesCurrentConfig ? 2 : 1;
            }
        }

        string sig = $"{ui.MusicRefs.isLyricsSingDockExpanded}|{pct}|{micEnabled}|{micSrc}|{dryBypass}|{karaokeOn}|{preserveBacking}|{hasUsb}|{hasDna}|{hasVp}|{hasNeuralLead}|{prepRunning}|{cacheBadgeState}";
        if (string.Equals(lastLyricsSingDockSig, sig, StringComparison.Ordinal)) {
            return;
        }
        lastLyricsSingDockSig = sig;

        ViewStates expectedDockVis = ui.MusicRefs.isLyricsSingDockExpanded ? ViewStates.Visible : ViewStates.Gone;
        if (ui.MusicRefs.musicLyricsSingDock.Visibility != expectedDockVis) {
            ui.MusicRefs.musicLyricsSingDock.Visibility = expectedDockVis;
        }
        if (ui.MusicRefs.musicLyricsSingPctText != null) {
            ui.MusicRefs.musicLyricsSingPctText.Text = $"{pct}%";
            ui.MusicRefs.musicLyricsSingPctText.SetTextColor(pct < 99 ? OneUiTheme.IconSystemInfo : OneUiTheme.PrimaryHigh);
        }
        if (ui.MusicRefs.musicLyricsVocalSeekBar != null && ui.MusicRefs.musicLyricsVocalSeekBar.Progress != pct) {
            ui.MusicRefs.musicLyricsVocalSeekBar.Progress = pct;
            ui.MusicRefs.musicLyricsVocalSeekBar.Invalidate();
        }
        if (ui.MusicRefs.musicLyricsSingMicIcon != null) {
            ui.MusicRefs.musicLyricsSingMicIcon.IconColor = micEnabled
                ? OneUiTheme.IconSystemInfo
                : (pct < 99 ? OneUiTheme.PrimaryHigh : Color.Argb(215, 252, 252, 255));
        }
        if (ui.MusicRefs.musicLyricsSingToggleBtn != null) {
            bool anySingActive = micEnabled || karaokeOn;
            Color toggleBg = ui.MusicRefs.isLyricsSingDockExpanded
                ? OneUiTheme.WithAlpha(ui.ColAccent, 108)
                : (anySingActive
                    ? OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 68)
                    : Color.Argb(38, 255, 255, 255));
            Color toggleStroke = ui.MusicRefs.isLyricsSingDockExpanded
                ? OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 200)
                : (anySingActive
                    ? OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 175)
                    : Color.Argb(58, 255, 255, 255));
            Color toggleFg = ui.MusicRefs.isLyricsSingDockExpanded
                ? OneUiTheme.PrimaryHigh
                : (anySingActive ? OneUiTheme.IconSystemInfo : Color.Argb(230, 252, 252, 255));
            ui.MusicRefs.musicLyricsSingToggleBtn.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, toggleBg, 99f, toggleStroke, ui.MusicRefs.isLyricsSingDockExpanded ? 1.1f : 0.95f);
            if (ui.MusicRefs.musicLyricsSingToggleIcon != null) {
                ui.MusicRefs.musicLyricsSingToggleIcon.IconColor = toggleFg;
            }
            if (ui.MusicRefs.musicLyricsSingToggleText != null) {
                ui.MusicRefs.musicLyricsSingToggleText.SetTextColor(toggleFg);
            }
        }
        if (ui.MusicRefs.musicLyricsKaraokeBtn != null) {
            ui.MusicRefs.musicLyricsKaraokeBtn.Text = ui.S["SingDockKaraokeChip"];
            ui.MusicRefs.musicLyricsKaraokeBtn.Background = karaokeOn
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 86), 99f, OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 185), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f);
        }
        if (ui.MusicRefs.musicLyricsPureInstrBtn != null) {
            bool pureInstr = !preserveBacking;
            ui.MusicRefs.musicLyricsPureInstrBtn.Text = pureInstr ? ui.S["SingDockPureInstrChip"] : ui.S["SingDockKeepBackingChip"];
            ui.MusicRefs.musicLyricsPureInstrBtn.Background = pureInstr
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconAtmosUpmix, 96), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconAtmosUpmix, 200), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f);
        }
        if (ui.MusicRefs.musicLyricsLiveMicBtn != null) {
            ui.MusicRefs.musicLyricsLiveMicBtn.Text = micEnabled ? ui.S["SingDockLiveMicOnChip"] : ui.S["SingDockLiveMicChip"];
            ui.MusicRefs.musicLyricsLiveMicBtn.Background = micEnabled
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 76), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 175), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f);
        }
        if (ui.MusicRefs.musicLyricsMicSourceBtn != null) {
            if (micSrc == (int)ProAudioMicSource.UsbInterfaceMic) {
                ui.MusicRefs.musicLyricsMicSourceBtn.Text = ui.S["SingDockMicSrcUsbChip"];
                Color usbCol = hasUsb ? OneUiTheme.IconSpatial : OneUiTheme.FunctionalOrange;
                ui.MusicRefs.musicLyricsMicSourceBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, OneUiTheme.WithAlpha(usbCol, 76), 99f, OneUiTheme.WithAlpha(usbCol, 175), 1f);
            } else if (micSrc == (int)ProAudioMicSource.Auto) {
                ui.MusicRefs.musicLyricsMicSourceBtn.Text = ui.S["SingDockMicSrcAutoChip"];
                ui.MusicRefs.musicLyricsMicSourceBtn.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 72), 99f, OneUiTheme.WithAlpha(OneUiTheme.PrimaryHigh, 170), 1f);
            } else {
                ui.MusicRefs.musicLyricsMicSourceBtn.Text = ui.S["SingDockMicSrcPhoneChip"];
                ui.MusicRefs.musicLyricsMicSourceBtn.Background = micEnabled
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 68), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 165), 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f);
            }
        }
        if (ui.MusicRefs.musicLyricsMixMatchBtn != null) {
            bool micLive = micEnabled && !dryBypass;
            ui.MusicRefs.musicLyricsMixMatchBtn.Text = micEnabled
                ? (dryBypass ? ui.S["SingDockMixMatchDryChip"] : ui.S["SingDockMixMatchWetChip"])
                : ui.S["SingDockMixMatchChip"];
            ui.MusicRefs.musicLyricsMixMatchBtn.Background = micLive
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 76), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 170), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(38, 255, 255, 255), 99f, Color.Argb(54, 255, 255, 255), 0.9f);
        }
        if (ui.MusicRefs.musicLyricsVocalAbBtn != null) {
            ui.MusicRefs.musicLyricsVocalAbBtn.Visibility = micEnabled ? ViewStates.Visible : ViewStates.Gone;
            if (micEnabled) {
                ui.MusicRefs.musicLyricsVocalAbBtn.Text = dryBypass ? ui.S["SingDockVocalAbDryChip"] : ui.S["SingDockVocalAbWetChip"];
                ui.MusicRefs.musicLyricsVocalAbBtn.Background = dryBypass
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 82), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 185), 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 76), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 175), 1f);
            }
        }
        if (ui.MusicRefs.musicLyricsScarlettBtn != null) {
            ui.MusicRefs.musicLyricsScarlettBtn.Visibility = hasUsb ? ViewStates.Visible : ViewStates.Gone;
            ui.MusicRefs.musicLyricsScarlettBtn.Background = hasUsb
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 76), 99f, OneUiTheme.WithAlpha(OneUiTheme.IconSpatial, 175), 1f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f);
        }
        if (ui.MusicRefs.musicLyricsCacheBtn != null && ui.MusicRefs.isLyricsSingDockExpanded) {
            bool isCached = dockCacheEntry != null;
            bool hasDiff = cacheBadgeState == 2;
            ui.MusicRefs.musicLyricsCacheBtn.Text = hasDiff ? ui.S["SingDockCacheDiffChip"] : ui.S["SingDockCacheChip"];
            ui.MusicRefs.musicLyricsCacheBtn.Background = hasDiff
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 82), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 190), 1f)
                : (isCached
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 76), 99f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 175), 1f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(34, 255, 255, 255), 99f, Color.Argb(48, 255, 255, 255), 0.9f));
        }
        if (ui.MusicRefs.isLyricsSingDockExpanded || prepRunning) {
            ui.Sound.Room3D.RefreshNeuralPrepUi();
        }
        if (ui.Music.Sections.MusicLyricsAiStatusText != null) {
            if (!prepRunning) {
                if (karaokeOn && pct < 99) {
                    string modeBadge = hasNeuralLead ? ui.S["SingDockKaraokeAiPill"] : ui.S["SingDockKaraokeCenterPill"];
                    ui.Music.Sections.MusicLyricsAiStatusText.Text = (hasDna || hasVp) ? $"{modeBadge} · {ui.S["SingDockDnaActivePill"]}" : modeBadge;
                    ui.Music.Sections.MusicLyricsAiStatusText.SetTextColor(hasNeuralLead ? OneUiTheme.FunctionalGreen : OneUiTheme.IconSystemInfo);
                } else {
                    ui.Music.Sections.MusicLyricsAiStatusText.Text = (hasDna || hasVp) ? ui.S["SingDockDnaActivePill"] : ui.S["SingDockDnaIdlePill"];
                    ui.Music.Sections.MusicLyricsAiStatusText.SetTextColor((hasDna || hasVp) ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSecondary);
                }
            }
            if (ui.Music.Sections.MusicLyricsAiStatusText.Visibility != ViewStates.Visible) {
                ui.Music.Sections.MusicLyricsAiStatusText.Visibility = ViewStates.Visible;
            }
            Color pillBg = prepRunning
                ? OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 48)
                : (hasNeuralLead && karaokeOn && pct < 99
                    ? OneUiTheme.WithAlpha(OneUiTheme.FunctionalGreen, 44)
                    : (hasDna || hasVp || micEnabled || (karaokeOn && pct < 99)
                        ? OneUiTheme.WithAlpha(OneUiTheme.IconSystemInfo, 44)
                        : Color.Argb(34, 255, 255, 255)));
            ui.Music.Sections.MusicLyricsAiStatusText.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, pillBg, 99f, Color.Argb(54, 255, 255, 255), 0.8f);
        }
    }
}
