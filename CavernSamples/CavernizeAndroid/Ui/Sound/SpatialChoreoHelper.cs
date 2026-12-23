using Android.Views;
using Android.Widget;

using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages v4.2 spatial choreography clarifier badges, async choreography track building,
/// lyric mood digest extraction, and zero-alloc ear-candy room canvas syncing.
/// </summary>
public sealed class SpatialChoreoHelper : IDisposable {
    readonly MainUiContext ui;
    readonly EarCandyMicroNode[] roomEarCandyScratch = new EarCandyMicroNode[EarCandySpectralDetector.MaxMicroObjects];

    CancellationTokenSource choreoBuildCts;
    string lastPushedLyricMoodSig = string.Empty;
    LyricMoodDigest[] cachedLyricMoodDigests = Array.Empty<LyricMoodDigest>();

    /// <summary>Initializes a new <see cref="SpatialChoreoHelper"/> bound to <paramref name="ui"/>.</summary>
    public SpatialChoreoHelper(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public LinearLayout SpatialChoreoContainer { get; set; }

    MainActivity Host => ui.Host;
    AppSettingsStore Store => ui.Store;
    RealtimePlayerEngine PlayerEngine => ui.PlayerEngine;
    AndroidStrings S => ui.S;

    bool Has3DSpatializationForChoreo() {
        if (Store == null) {
            return false;
        }
        return Store.HeadphoneVirtualizer ||
            ui.Shell.SpatialCoord.IsSpeakerXtcOutputActive() ||
            Store.CavernizeUpmix ||
            Store.MatrixUpmixing ||
            ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos() ||
            ui.Neural.PlayAi.IsPlayTabAiActive() ||
            (PlayerEngine?.IsLiveNeuralStemPlaybackActive == true) ||
            (PlayerEngine?.NeuralStage?.HasPlayableSpatialUpmixStems == true);
    }

    public void RefreshSpatialChoreoClarifierV42() {
        if (ui.ShellState.uiDestroyed || Store == null) {
            return;
        }
        bool has3D = Has3DSpatializationForChoreo();
        SpatialChoreoMode mode = (SpatialChoreoMode)Math.Clamp(Store.SpatialChoreoModeIndex, 0, 4);

        if (SpatialChoreoContainer != null) {
            ViewStates nextVis = has3D ? ViewStates.Visible : ViewStates.Gone;
            if (SpatialChoreoContainer.Visibility != nextVis) {
                SpatialChoreoContainer.Visibility = nextVis;
            }
        }

        if (!has3D) {
            if (ui.Sound.Room3D.SpatialChoreoTierBadgeText != null) {
                ui.Sound.Room3D.SpatialChoreoTierBadgeText.Visibility = ViewStates.Gone;
            }
            if (PlayerEngine?.SceneHub?.ActiveChoreoTrack != null) {
                ui.Sound.Room3D.ChoreoBuildGeneration++;
                ui.Sound.Room3D.LastChoreoBuiltStemTrack = null;
                ui.Sound.Room3D.LastChoreoBuiltMode = SpatialChoreoMode.Off;
                Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(null);
                PlayerEngine.SceneHub.SetChoreoTrack(null);
                PlayerEngine.SyncChoreographyPositions();
            }
            return;
        }

        if (ui.Sound.Room3D.SpatialChoreoTierBadgeText == null) {
            return;
        }

        if (mode == SpatialChoreoMode.Off) {
            ui.Sound.Room3D.SpatialChoreoTierBadgeText.Visibility = ViewStates.Gone;
            return;
        }

        ui.Sound.Room3D.SpatialChoreoTierBadgeText.Visibility = ViewStates.Visible;
        string motionDesc = mode switch {
            SpatialChoreoMode.Subtle => S["SpatialChoreoDescSubtle"],
            SpatialChoreoMode.Musical => S["SpatialChoreoDescMusical"],
            SpatialChoreoMode.Cinematic => S["SpatialChoreoDescCinematic"],
            SpatialChoreoMode.Orbit => S["SpatialChoreoDescOrbit"],
            _ => S["SpatialChoreoDescOff"]
        };

        string tierLabel;
        if (ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos()) {
            tierLabel = Store.PlayTabAtmosAiEnhancementEnabled ? S["SpatialTierAtmosAi"] : S["SpatialTierNativeAtmos"];
        } else if (ui.Neural.PlayAi.IsPlayTabAiActive()) {
            tierLabel = Store.NeuralSpatialUpmixModeIndex == (int)NeuralSpatialUpmixMode.HybridNeuralDirAc
                ? S["SpatialTierAiHybrid714"]
                : S["SpatialTierAiStems3D"];
        } else {
            int upmixIdx = ui.Settings.Audio.ResolveUpmixModeIndex();
            tierLabel = upmixIdx switch {
                2 => S["SpatialTierCavernize3D"],
                1 => S["SpatialTierMatrix71"],
                _ => S["SpatialTierDirect"]
            };
        }

        ui.Sound.Room3D.SpatialChoreoTierBadgeText.Text = string.Format(S["SpatialChoreoClarifierFmt"], tierLabel, motionDesc);
    }

    public void SyncSpatialChoreoTrackIfNeededV42(bool forceRebuild = false) {
        if (ui.ShellState.uiDestroyed || Store == null || PlayerEngine == null) {
            return;
        }
        bool has3D = Has3DSpatializationForChoreo();
        SpatialChoreoMode mode = has3D
            ? (SpatialChoreoMode)Math.Clamp(Store.SpatialChoreoModeIndex, 0, 4)
            : SpatialChoreoMode.Off;

        if (PlayerEngine.SceneHub != null) {
            PlayerEngine.SceneHub.ActiveChoreoMode = mode;
        }
        Cavern.Neural.NeuralStemSpatializer.ActiveChoreoMode = mode;
        if (ui.Sound.Room3D.SpatialChoreoSelector != null && has3D && ui.Sound.Room3D.SpatialChoreoSelector.SelectedIndex != (int)mode) {
            ui.Sound.Room3D.SpatialChoreoSelector.SetSelection((int)mode, notify: false);
        }

        if (!has3D || mode == SpatialChoreoMode.Off) {
            choreoBuildCts?.Cancel();
            if (ui.Sound.Room3D.LastChoreoBuiltMode != SpatialChoreoMode.Off || PlayerEngine.SceneHub?.ActiveChoreoTrack != null) {
                ui.Sound.Room3D.LastChoreoBuiltStemTrack = null;
                ui.Sound.Room3D.LastChoreoBuiltMode = SpatialChoreoMode.Off;
                ui.Sound.Room3D.LastChoreoBuiltLyricsSig = string.Empty;
                Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(null);
                PlayerEngine.SceneHub?.SetChoreoTrack(null);
                PlayerEngine.SyncChoreographyPositions();
            }
            return;
        }

        NeuralSeparatedTrack sep = PlayerEngine.NeuralStage?.ActiveSpatialUpmixTrack;
        if (sep == null || sep.Stems == null || sep.Stems.Count == 0 || sep.IsProgressiveStreaming) {
            if (ui.Sound.Room3D.LastChoreoBuiltStemTrack != null || PlayerEngine.SceneHub?.ActiveChoreoTrack != null) {
                ui.Sound.Room3D.LastChoreoBuiltStemTrack = null;
                ui.Sound.Room3D.LastChoreoBuiltLyricsSig = string.Empty;
                Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(null);
                PlayerEngine.SceneHub?.SetChoreoTrack(null);
                PlayerEngine.SyncChoreographyPositions();
            }
            return;
        }

        LyricsDocument lyricsDoc = ui.ShellState.currentMediaMeta?.Lyrics;
        string lyricsSig = BuildLyricsSignature(lyricsDoc);

        if (!forceRebuild &&
            ReferenceEquals(ui.Sound.Room3D.LastChoreoBuiltStemTrack, sep) &&
            ui.Sound.Room3D.LastChoreoBuiltMode == mode &&
            string.Equals(ui.Sound.Room3D.LastChoreoBuiltLyricsSig, lyricsSig, StringComparison.Ordinal) &&
            PlayerEngine.SceneHub?.ActiveChoreoTrack != null) {
            return;
        }

        if (!forceRebuild &&
            string.IsNullOrEmpty(lyricsSig) &&
            ui.NeuralTrackCache != null &&
            ui.NeuralTrackCache.TryGetAttachedChoreoTrack(sep, out SpatialChoreoTrack attached) &&
            attached != null &&
            attached.Mode == mode) {
            ui.Sound.Room3D.LastChoreoBuiltStemTrack = sep;
            ui.Sound.Room3D.LastChoreoBuiltMode = mode;
            ui.Sound.Room3D.LastChoreoBuiltLyricsSig = lyricsSig;
            Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(attached);
            PlayerEngine.SceneHub?.SetChoreoTrack(attached);
            PlayerEngine.SyncChoreographyPositions();
            ui.Sound.Room3D.UpdateRoomCanvas();
            return;
        }

        choreoBuildCts?.Cancel();
        choreoBuildCts?.Dispose();
        choreoBuildCts = new CancellationTokenSource();
        CancellationToken ct = choreoBuildCts.Token;

        int myGen = ++ui.Sound.Room3D.ChoreoBuildGeneration;
        ui.Sound.Room3D.LastChoreoBuiltStemTrack = sep;
        ui.Sound.Room3D.LastChoreoBuiltMode = mode;
        ui.Sound.Room3D.LastChoreoBuiltLyricsSig = lyricsSig;
        int sr = sep.SampleRate >= 8000 ? sep.SampleRate : (PlayerEngine.OutputSampleRate >= 8000 ? PlayerEngine.OutputSampleRate : 48000);
        LyricsDocument docSnap = lyricsDoc;
        string sigSnap = lyricsSig;

        _ = Task.Run(() => {
            try {
                ct.ThrowIfCancellationRequested();
                LyricMoodDigest[] moodDigests = ResolveOrExtractMoodDigests(docSnap, sigSnap);
                PlayerEngine?.SetLyricMoodDigests(moodDigests);
                ct.ThrowIfCancellationRequested();

                SpatialChoreoTrack built = Cavern.Neural.NeuralStemSpatializer.BuildAndSetChoreoTrack(
                    sep.Stems,
                    sr,
                    mode,
                    moodDigests);
                if (built == null || ct.IsCancellationRequested) {
                    return;
                }
                ui.NeuralTrackCache?.AttachChoreoTrack(sep, built);
                ui.RunOnUiThreadSafe(() => {
                    if (ui.ShellState.uiDestroyed ||
                        ct.IsCancellationRequested ||
                        myGen != ui.Sound.Room3D.ChoreoBuildGeneration ||
                        !ReferenceEquals(PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack, sep) ||
                        (SpatialChoreoMode)Math.Clamp(Store?.SpatialChoreoModeIndex ?? 0, 0, 4) != mode ||
                        !Has3DSpatializationForChoreo()) {
                        return;
                    }
                    Cavern.Neural.NeuralStemSpatializer.SetChoreoTrack(built);
                    PlayerEngine.SceneHub?.SetChoreoTrack(built);
                    PlayerEngine.SyncChoreographyPositions();
                    ui.Sound.Room3D.UpdateRoomCanvas();
                });
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                AppLogger.Warn($"SyncSpatialChoreoTrackIfNeededV42: {ex.Message}");
            }
        }, ct);
    }

    static string BuildLyricsSignature(LyricsDocument doc) {
        if (doc == null || !doc.HasLyrics) {
            return string.Empty;
        }
        return $"{doc.SourceLabel}:{doc.Lines?.Count ?? 0}:{doc.RawUnsyncedText?.Length ?? 0}";
    }

    LyricMoodDigest[] ResolveOrExtractMoodDigests(LyricsDocument doc, string sig) {
        if (doc == null || !doc.HasLyrics || string.IsNullOrEmpty(sig)) {
            lastPushedLyricMoodSig = string.Empty;
            cachedLyricMoodDigests = Array.Empty<LyricMoodDigest>();
            return cachedLyricMoodDigests;
        }
        if (string.Equals(sig, lastPushedLyricMoodSig, StringComparison.Ordinal) && cachedLyricMoodDigests.Length > 0) {
            return cachedLyricMoodDigests;
        }
        LyricMoodDigest[] extracted = LyricsService.ExtractMoodDigest(doc) ?? Array.Empty<LyricMoodDigest>();
        cachedLyricMoodDigests = extracted;
        lastPushedLyricMoodSig = sig;
        return extracted;
    }

    public void SyncTrackLyricsMoodToEngine(bool forceRebuildChoreo = false) {
        if (ui.ShellState.uiDestroyed || PlayerEngine == null) {
            return;
        }
        LyricsDocument doc = ui.ShellState.currentMediaMeta?.Lyrics;
        string sig = BuildLyricsSignature(doc);
        if (string.IsNullOrEmpty(sig)) {
            lastPushedLyricMoodSig = string.Empty;
            cachedLyricMoodDigests = Array.Empty<LyricMoodDigest>();
            PlayerEngine.SetLyricMoodDigests(null);
            if (forceRebuildChoreo) {
                ui.Sound.Room3D.SyncSpatialChoreoTrackIfNeeded(forceRebuild: false);
            }
            return;
        }

        _ = Task.Run(() => {
            try {
                LyricMoodDigest[] digests = ResolveOrExtractMoodDigests(doc, sig);
                PlayerEngine?.SetLyricMoodDigests(digests);
                if (forceRebuildChoreo) {
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.ShellState.uiDestroyed && ui.ShellState.currentMediaMeta?.Lyrics == doc) {
                            ui.Sound.Room3D.SyncSpatialChoreoTrackIfNeeded(forceRebuild: true);
                        }
                    });
                }
            } catch (Exception ex) {
                AppLogger.Warn($"SyncTrackLyricsMoodToEngine: {ex.Message}");
            }
        });
    }

    public void NotifyLyricsMetadataUpdated() {
        SyncTrackLyricsMoodToEngine(forceRebuildChoreo: true);
    }

    public void SyncEarCandyToRoomCanvas() {
        if (ui.Sound.Room3D.RoomView == null || PlayerEngine?.SceneHub == null) {
            return;
        }
        PlayerEngine.SceneHub.CopyEarCandySnapshotZeroAlloc(roomEarCandyScratch, out float sparkle01, out int activeCount);
        ui.Sound.Room3D.RoomView.UpdateEarCandyState(roomEarCandyScratch, activeCount, sparkle01, triggerInvalidate: false);
    }

    public void CancelChoreoBuild() {
        try { choreoBuildCts?.Cancel(); } catch { }
        choreoBuildCts?.Dispose();
        choreoBuildCts = null;
    }

    /// <inheritdoc />
    public void Dispose() => CancelChoreoBuild();
}
