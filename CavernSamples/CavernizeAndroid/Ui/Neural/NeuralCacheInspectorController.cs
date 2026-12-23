using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.VocalChain;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Neural;

/// <summary>
/// Renders the AI Cache Inspector section, non-destructive multi-variant switcher,
/// config diff display, and Play-tab spatial upmix/hierarchy help modals.
/// </summary>
public sealed class NeuralCacheInspectorController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="NeuralCacheInspectorController"/> bound to <paramref name="ui"/>.</summary>
    public NeuralCacheInspectorController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    NeuralMvsepController Mvsep => ui.Controllers.GetOrCreate(() => new NeuralMvsepController(ui));
    NeuralTwinAndAlignmentController Twin => ui.Controllers.GetOrCreate(() => new NeuralTwinAndAlignmentController(ui));
    NeuralVocalDnaController VocalDna => ui.Controllers.GetOrCreate(() => new NeuralVocalDnaController(ui));
    NeuralPrepController Prep => ui.Controllers.GetOrCreate(() => new NeuralPrepController(ui));
    NeuralPlayAiController PlayAi => ui.Controllers.GetOrCreate(() => new NeuralPlayAiController(ui));

    /// <summary>Maps a cache config diff field key to its localized display label.</summary>
    public string FormatCacheDiffFieldName(string fieldKey) => fieldKey switch {
        "Backend" => ui.S["AiCacheDiffFieldBackend"],
        "Models" => ui.S["AiCacheDiffFieldModels"],
        "Bundle" => ui.S["AiCacheDiffFieldBundle"],
        "Orchestration" => ui.S["AiCacheDiffFieldOrchestration"],
        "Overlap" => ui.S["AiCacheDiffFieldOverlap"],
        "TTA" => ui.S["AiCacheDiffFieldTta"],
        "Ensemble" => ui.S["AiCacheDiffFieldEnsemble"],
        "PhaseFix" => ui.S["AiCacheDiffFieldPhaseFix"],
        "EnergyConservation" => ui.S["AiCacheDiffFieldEnergyConservation"],
        "BackingVocals" => ui.S["AiCacheDiffFieldBackingVocals"],
        _ => fieldKey ?? ""
    };

    /// <summary>Formats a raw cache config diff value into its localized display string.</summary>
    public string FormatCacheDiffValue(string fieldKey, string rawVal) {
        if (string.Equals(fieldKey, "BackingVocals", StringComparison.OrdinalIgnoreCase)) {
            if (string.Equals(rawVal, "KeepBacking", StringComparison.OrdinalIgnoreCase)) return ui.S["AiCacheDiffValKeepBacking"];
            if (string.Equals(rawVal, "PureInstrumental", StringComparison.OrdinalIgnoreCase)) return ui.S["AiCacheDiffValPureInstr"];
        }
        return rawVal ?? "—";
    }

    internal (NeuralTrackCacheEntryInfo BestEntry, NeuralCacheConfigComparison Comparison) InspectActiveSongCacheState(
        NeuralPipelineGoal goal) {
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        if (activeTrack == null || ui.NeuralTrackCache == null || ui.Store == null) {
            return (null, null);
        }
        string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        string title = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileNameWithoutExtension(activePath);
        string artist = (ui.ShellState.currentMediaMeta?.Artist ?? "").Trim();

        IReadOnlyList<NeuralTrackCacheEntryInfo> matches =
            ui.NeuralTrackCache.FindEntriesForTrack(activePath, title, artist, goal);
        if (matches == null || matches.Count == 0) {
            return (null, null);
        }

        NeuralTrackCacheEntryInfo best = matches[0];
        NeuralAudioConfig cfg = ui.Store.BuildNeuralAudioConfig();
        bool usesCloud = Mvsep.CanUseMvsepCloud(cfg);
        NeuralExecutionPlan localPlan = ui.NeuralOrchestrator?.BuildPlan(goal, cfg);
        string cloudPresetId = usesCloud ? Mvsep.ResolveMvsepPresetForGoal(goal, cfg)?.Id : null;
        NeuralCacheConfigComparison cmp = NeuralCacheConfigDiff.Compare(
            best, cfg, localPlan, cloudPresetId, usesCloud, goal);
        return (best, cmp);
    }

    /// <summary>Returns all cached neural stem variants matching the active track and <paramref name="goal"/>.</summary>
    public IReadOnlyList<NeuralTrackCacheEntryInfo> FindAllActiveSongCacheVariants(NeuralPipelineGoal goal) {
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        if (activeTrack == null || ui.NeuralTrackCache == null) {
            return Array.Empty<NeuralTrackCacheEntryInfo>();
        }
        string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        string title = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileNameWithoutExtension(activePath);
        string artist = (ui.ShellState.currentMediaMeta?.Artist ?? "").Trim();
        return ui.NeuralTrackCache.FindEntriesForTrack(activePath, title, artist, goal);
    }

    /// <summary>Loads and activates a specific cached neural stem variant off the UI thread.</summary>
    public void ActivateCachedVariantAsync(
        NeuralTrackCacheEntryInfo entry,
        NeuralPipelineGoal goal,
        CavernizeTrack activeTrack,
        Action onActivated) {
        if (entry == null || ui.NeuralTrackCache == null || ui.PlayerEngine == null || activeTrack == null) {
            return;
        }
        string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
        string title = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
            ? ui.ShellState.currentMediaMeta.Title
            : Path.GetFileNameWithoutExtension(activePath);
        int sr = activeTrack.SampleRate >= 8000 ? activeTrack.SampleRate : 48000;
        string ffLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
        _ = Task.Run(async () => {
            try {
                if (!ui.IsUiAlive || ui.NeuralTrackCache == null || ui.PlayerEngine == null) {
                    return;
                }
                if (!ui.NeuralTrackCache.TryLoad(entry.CacheKey, out NeuralSeparatedTrack loaded) || loaded == null) {
                    return;
                }
                if (goal == NeuralPipelineGoal.SpatialKaraoke) {
                    if (!ui.IsUiAlive) return;
                    Twin?.EnsureCrossVariantAlignmentForCachedTrack(activeTrack, activePath, title, sr, ffLoc, loaded, CancellationToken.None);
                }
                VocalMixDnaProfile dna = VocalMixMatchStageProcessor.ExtractSongVocalDna(loaded, title);
                if (dna != null && dna.IsExtractedFromSong && ui.IsUiAlive) {
                    VocalDna?.SaveCachedSongVocalDna(activeTrack, dna);
                }
                if (ui.IsUiAlive && ui.Media.Binding.GetActiveTrack() == activeTrack) {
                    await NeuralPrepController.BindSpatialStemsOffUiThreadAsync(ui.PlayerEngine, loaded, goal, CancellationToken.None).ConfigureAwait(false);
                }
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || ui.Media.Binding.GetActiveTrack() != activeTrack) {
                        return;
                    }
                    Twin?.SyncNeuralReferenceOffsetForActiveTrack(activeTrack);
                    VocalDna?.ApplyExtractedSongDnaOnUiThread(dna);
                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Playback | UiStateDomain.Upmix, immediate: true);
                    Toast.MakeText(ui.Host, string.Format(ui.S["AiCacheVariantActivatedToast"], loaded.Stems.Count), ToastLength.Short).Show();
                    onActivated?.Invoke();
                });
            } catch (Exception ex) {
                AppLogger.Warn($"ActivateCachedVariantAsync failed: {ex.Message}");
            }
        });
    }

    /// <summary>Builds and appends the One UI 9 AI cache inspector card to <paramref name="parent"/>.</summary>
    public void AddSongAiCacheInspectorSection(
        LinearLayout parent,
        NeuralPipelineGoal goal,
        Action dismissDialog) {
        if (parent == null || ui.Store == null) {
            return;
        }
        CavernizeTrack activeTrack = ui.Media.Binding.GetActiveTrack();
        LinearLayout card = new(ui.Host) { Orientation = Orientation.Vertical };
        card.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        card.Background = OneUiTheme.CreateRoundedDrawable(
            ui.Host, OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 215), 16f, OneUiTheme.Divider, 1f);

        TextView titleTv = ui.Shell.Helpers.Label(ui.S["AiCacheSectionTitle"], 12.6f, OneUiTheme.TextPrimary);
        titleTv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Host), TypefaceStyle.Bold);
        card.AddView(titleTv);

        TextView sharedNote = ui.Shell.Helpers.Label(ui.S["AiCacheSharedNote"], 11.2f, OneUiTheme.TextSub);
        sharedNote.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(6));
        card.AddView(sharedNote);

        if (activeTrack == null) {
            card.AddView(ui.Shell.Helpers.Label(ui.S["NeuralPrepNoTrackToast"], 11.8f, OneUiTheme.TextSecondary));
        } else {
            IReadOnlyList<NeuralTrackCacheEntryInfo> variants = FindAllActiveSongCacheVariants(goal);
            (NeuralTrackCacheEntryInfo best, NeuralCacheConfigComparison cmp) = InspectActiveSongCacheState(goal);

            if (goal == NeuralPipelineGoal.SpatialKaraoke) {
                bool hasReusableVocals =
                    (ui.PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack?.FindStem("vocals") != null) ||
                    (variants != null && variants.Count > 0);
                if (hasReusableVocals) {
                    TextView reuseHint = ui.Shell.Helpers.Label(ui.S["AiCacheIncrementalReuseHint"], 11.2f, OneUiTheme.PrimaryHigh);
                    reuseHint.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
                    card.AddView(reuseHint);
                }
            }

            if (best == null) {
                TextView emptyTv = ui.Shell.Helpers.Label(ui.S["AiCacheStatusNotCached"], 12f, OneUiTheme.TextSecondary);
                emptyTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));
                card.AddView(emptyTv);

                Button extractBtn = ui.Shell.Helpers.PillButton(ui.S["AiCacheExtractNowBtn"], () => {
                    dismissDialog?.Invoke();
                    Prep.PrepareActiveTrackNeuralStemsAsync(goal, silentIfNotReady: false, forceReextract: false);
                }, active: true);
                extractBtn.TextSize = 11.8f;
                card.AddView(extractBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            } else {
                double sizeMb = best.CompressedBytes / (1024.0 * 1024.0);
                string formatBadge = !string.IsNullOrWhiteSpace(cmp?.SourceFormatLabel)
                    ? cmp.SourceFormatLabel
                    : NeuralCacheConfigDiff.ExtractSourceFormatLabel(best.SourceTrackKey);
                TextView statusTv = ui.Shell.Helpers.Label(
                    string.Format(ui.S["AiCacheStatusCachedFmt"], best.StemCount, sizeMb, formatBadge),
                    12.2f,
                    OneUiTheme.FunctionalGreen);
                statusTv.SetTypeface(OneUiTheme.GetAppleFontMedium(ui.Host), TypefaceStyle.Normal);
                card.AddView(statusTv);

                bool matches = cmp == null || cmp.MatchesCurrentConfig;
                TextView matchTv = ui.Shell.Helpers.Label(
                    matches ? ui.S["AiCacheConfigMatches"] : ui.S["AiCacheConfigDiffersHeader"],
                    11.8f,
                    matches ? OneUiTheme.PrimaryHigh : OneUiTheme.FunctionalOrange);
                matchTv.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
                matchTv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Host), TypefaceStyle.Bold);
                card.AddView(matchTv);

                if (!matches && cmp?.Differences != null && cmp.Differences.Count > 0) {
                    LinearLayout diffBox = new(ui.Host) { Orientation = Orientation.Vertical };
                    diffBox.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
                    diffBox.Background = OneUiTheme.CreateRoundedDrawable(
                        ui.Host, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 26), 12f, OneUiTheme.WithAlpha(OneUiTheme.FunctionalOrange, 96), 0.9f);
                    for (int i = 0; i < cmp.Differences.Count; i++) {
                        NeuralCacheConfigDiffItem d = cmp.Differences[i];
                        string fieldLabel = FormatCacheDiffFieldName(d.FieldKey);
                        string oldVal = FormatCacheDiffValue(d.FieldKey, d.CachedValue);
                        string newVal = FormatCacheDiffValue(d.FieldKey, d.CurrentValue);
                        TextView lineTv = ui.Shell.Helpers.Label($"• {fieldLabel}: {oldVal}  →  {newVal}", 11.4f, OneUiTheme.TextPrimary);
                        if (i > 0) {
                            lineTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, 0);
                        }
                        diffBox.AddView(lineTv);
                    }
                    card.AddView(diffBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                        BottomMargin = ui.Shell.Helpers.Dp(8)
                    });
                }

                // Multi-variant non-destructive cache switcher (shows all saved variants for this song)
                if (variants != null && variants.Count > 0) {
                    TextView varHdr = ui.Shell.Helpers.Label(string.Format(ui.S["AiCacheVariantsHeaderFmt"], variants.Count), 11.4f, OneUiTheme.TextSecondary);
                    varHdr.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Host), TypefaceStyle.Bold);
                    varHdr.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(4));
                    card.AddView(varHdr);

                    NeuralSeparatedTrack activeBound =
                        goal == NeuralPipelineGoal.SpatialKaraoke
                            ? ui.PlayerEngine?.NeuralStage?.ActiveKaraokeTrack
                            : ui.PlayerEngine?.NeuralStage?.ActiveSpatialUpmixTrack;

                    int visibleCount = Math.Min(variants.Count, 5);
                    for (int vi = 0; vi < visibleCount; vi++) {
                        NeuralTrackCacheEntryInfo entry = variants[vi];
                        bool isActiveVariant = activeBound != null &&
                            !string.IsNullOrEmpty(entry.PlanSignature) &&
                            string.Equals(activeBound.PlanSignature, entry.PlanSignature, StringComparison.OrdinalIgnoreCase);

                        LinearLayout row = new(ui.Host) { Orientation = Orientation.Vertical };
                        row.SetPadding(ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(6));
                        row.Background = OneUiTheme.CreateRoundedDrawable(
                            ui.Host,
                            isActiveVariant
                                ? OneUiTheme.WithAlpha(OneUiTheme.Primary, 32)
                                : OneUiTheme.WithAlpha(OneUiTheme.SurfaceElevated, 235),
                            12f,
                            isActiveVariant ? OneUiTheme.Primary : OneUiTheme.Divider,
                            isActiveVariant ? 1.2f : 0.8f);

                        string originLabel = !string.IsNullOrWhiteSpace(entry.OriginTag) ? entry.OriginTag : "AI";
                        string fmtLabel = NeuralCacheConfigDiff.ExtractSourceFormatLabel(entry.SourceTrackKey);
                        double entryMb = entry.CompressedBytes / (1024.0 * 1024.0);
                        string rowText = string.Format(
                            ui.S["AiCacheVariantRowFmt"],
                            originLabel,
                            entry.StemCount,
                            entryMb,
                            entry.SavedPercent,
                            fmtLabel);
                        if (isActiveVariant) {
                            rowText = $"[{ui.S["AiCacheVariantActiveBadge"]}] {rowText}";
                        }
                        TextView rowTv = ui.Shell.Helpers.Label(rowText, 11.3f, isActiveVariant ? OneUiTheme.TextPrimary : OneUiTheme.TextSecondary);
                        row.AddView(rowTv);

                        if (!string.IsNullOrWhiteSpace(entry.ModelSummary)) {
                            TextView modelTv = ui.Shell.Helpers.Label(entry.ModelSummary, 10.6f, OneUiTheme.TextSub);
                            modelTv.SetPadding(0, ui.Shell.Helpers.Dp(1), 0, ui.Shell.Helpers.Dp(4));
                            row.AddView(modelTv);
                        }

                        LinearLayout btnBar = new(ui.Host) { Orientation = Orientation.Horizontal, BaselineAligned = false };
                        if (!isActiveVariant) {
                            Button useBtn = ui.Shell.Helpers.PillButton(ui.S["AiCacheVariantUseBtn"], () => {
                                ActivateCachedVariantAsync(entry, goal, activeTrack, dismissDialog);
                            }, active: true);
                            useBtn.TextSize = 11.0f;
                            btnBar.AddView(useBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) {
                                RightMargin = ui.Shell.Helpers.Dp(6)
                            });
                        }
                        Button delOneBtn = ui.Shell.Helpers.PillButton(ui.S["AiCacheVariantDeleteBtn"], () => {
                            string keyToDelete = entry.CacheKey;
                            string variantLabel = !string.IsNullOrWhiteSpace(entry.ModelSummary) ? entry.ModelSummary : entry.OriginTag;
                            ui.Shell.Helpers.ConfirmDestructiveAction(
                                ui.S["ConfirmDeleteTitle"],
                                string.Format(ui.S["ConfirmDeleteVariantMsgFmt"], variantLabel),
                                () => {
                                    _ = Task.Run(() => {
                                        try {
                                            ui.NeuralTrackCache?.DeleteEntry(keyToDelete);
                                        } catch (Exception ex) {
                                            AppLogger.Warn($"DeleteEntry failed: {ex.Message}");
                                        }
                                        ui.RunOnUiThreadSafe(() => {
                                            if (!ui.IsUiAlive) {
                                                return;
                                            }
                                            if (isActiveVariant && ReferenceEquals(ui.Media.Binding?.GetActiveTrack(), activeTrack)) {
                                                if (goal == NeuralPipelineGoal.SpatialKaraoke) {
                                                    ui.PlayerEngine?.BindKaraokeReferenceTrack(null);
                                                } else {
                                                    ui.PlayerEngine?.BindSpatialUpmixTrack(null);
                                                }
                                            }
                                            ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                                            ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Playback, immediate: true);
                                            Toast.MakeText(ui.Host, ui.S["AiCacheVariantDeletedToast"], ToastLength.Short).Show();
                                            dismissDialog?.Invoke();
                                        });
                                    });
                                });
                        });
                        delOneBtn.TextSize = 11.0f;
                        delOneBtn.SetTextColor(OneUiTheme.FunctionalRed);
                        btnBar.AddView(delOneBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                        row.AddView(btnBar);

                        card.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                            BottomMargin = ui.Shell.Helpers.Dp(6)
                        });
                    }
                }

                string extractBtnLabel = !matches
                    ? ui.S["AiCacheExtractNewVariantBtn"]
                    : ui.S["AiCacheReextractCurrentBtn"];
                Button reextractBtn = ui.Shell.Helpers.PillButton(extractBtnLabel, () => {
                    dismissDialog?.Invoke();
                    Prep.PrepareActiveTrackNeuralStemsAsync(goal, silentIfNotReady: false, forceReextract: true);
                }, active: !matches);
                reextractBtn.TextSize = 11.8f;
                card.AddView(reextractBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(2)
                });

                Button compactBtn = ui.Shell.Helpers.PillButton(ui.S["AiCacheOptimizeStorageBtn"], () => {
                    _ = Task.Run(() => {
                        (int compactedCount, long reclaimedBytes) = (0, 0L);
                        try {
                            if (ui.NeuralTrackCache != null) {
                                (compactedCount, reclaimedBytes) = ui.NeuralTrackCache.OptimizeCacheStorage();
                            }
                        } catch (Exception ex) {
                            AppLogger.Warn($"OptimizeCacheStorage failed: {ex.Message}");
                        }
                        ui.RunOnUiThreadSafe(() => {
                            if (!ui.IsUiAlive) {
                                return;
                            }
                            ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                            string msg = compactedCount > 0 && reclaimedBytes > 0L
                                ? string.Format(ui.S["AiCacheOptimizeDoneToastFmt"], compactedCount, reclaimedBytes / (1024.0 * 1024.0))
                                : ui.S["AiCacheOptimizeAlreadyCompactToast"];
                            Toast.MakeText(ui.Host, msg, ToastLength.Short).Show();
                        });
                    });
                });
                compactBtn.TextSize = 11.4f;
                card.AddView(compactBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(6)
                });

                string removeLabel = variants != null && variants.Count > 1
                    ? string.Format(ui.S["AiCacheRemoveAllVariantsBtn"], variants.Count)
                    : ui.S["AiCacheRemoveBtn"];
                Button removeBtn = ui.Shell.Helpers.PillButton(removeLabel, () => {
                    ui.Shell.Helpers.ConfirmDestructiveAction(
                        ui.S["ConfirmDeleteTitle"],
                        ui.S["ConfirmRemoveAllVariantsMsg"],
                        () => {
                            string activePath = activeTrack.OriginalSourcePath ?? ui.ShellState.currentMediaMeta?.SourceMediaPath ?? ui.Host.LoadedFile?.Path ?? activeTrack.Path ?? "";
                            string title = !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
                                ? ui.ShellState.currentMediaMeta.Title
                                : Path.GetFileNameWithoutExtension(activePath);
                            string artist = (ui.ShellState.currentMediaMeta?.Artist ?? "").Trim();
                            _ = Task.Run(() => {
                                try {
                                    ui.NeuralTrackCache?.DeleteEntriesForTrack(activePath, title, artist);
                                } catch (Exception ex) {
                                    AppLogger.Warn($"DeleteEntriesForTrack failed: {ex.Message}");
                                }
                                ui.RunOnUiThreadSafe(() => {
                                    if (!ui.IsUiAlive) {
                                        return;
                                    }
                                    if (ReferenceEquals(ui.Media.Binding?.GetActiveTrack(), activeTrack)) {
                                        ui.PlayerEngine?.NeuralStage?.ClearAllSeparatedTracks();
                                        ui.PlayerEngine?.BindSeparatedNeuralTrack(null);
                                    }
                                    ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();
                                    ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.Neural | UiStateDomain.Playback, immediate: true);
                                    Toast.MakeText(ui.Host, ui.S["AiCacheRemovedToast"], ToastLength.Short).Show();
                                    dismissDialog?.Invoke();
                                });
                            });
                        });
                });
                removeBtn.TextSize = 11.6f;
                removeBtn.SetTextColor(OneUiTheme.FunctionalRed);
                card.AddView(removeBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(6)
                });
            }
        }

        parent.AddView(card, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(10)
        });
    }

    /// <summary>Opens the Play-tab spatial upmix quick-settings modal.</summary>
    public void ShowPlayTabSpatialUpmixDialog() {
        if (ui.ShellState.uiDestroyed || ui.Store == null) {
            return;
        }
        LinearLayout content = new(ui.Host) { Orientation = Orientation.Vertical };

        TextView desc = ui.Shell.Helpers.Label(ui.S["PlayTabUpmixDialogDesc"], 12.4f, OneUiTheme.TextSecondary);
        desc.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        content.AddView(desc);

        if (ui.Shell.RoomSignal.ShouldHideChannelUpmixSelectors()) {
            string reason = PlayAi.IsActiveTrackMultichannelOrAtmos() ? ui.S["UpmixHiddenAtmosHint"] : ui.S["UpmixHiddenAi3DHint"];
            TextView hiddenHint = ui.Shell.Helpers.Label(reason, 12.0f, OneUiTheme.PeachText);
            hiddenHint.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
            content.AddView(hiddenHint);
        } else {
            OneUiInlineSelector sel = new(ui.Host, ui.S["UpmixModeLabel"]);
            sel.SetItems([ui.S["UpmixModeDirect"], ui.S["UpmixModeSurround"], ui.S["UpmixModeFull3D"]], ui.Settings.Audio.ResolveUpmixModeIndex());
            sel.SelectionChanged += pos => ui.Shell.RoomSignal.SetClassicUpmixMode(pos);
            content.AddView(ui.Shell.Helpers.WrapControlWithHelp(sel, ui.S["UpmixModeLabel"].TrimEnd(':'), ui.S["TipUpmixMode"], bottomMarginDp: 6));
        }

        ui.Shell.Helpers.AddDivider(content);
        ui.Sound.PlayerTab.AddSwitchRow(content, ui.S["AtmosAwareUpmix"], ui.Store.AtmosAwareUpmix, ui.Shell.RoomSignal.SetAtmosAwareUpmix, helpBody: ui.S["TipAtmosAwareUpmix"]);

        OneUiModalDialog.Show(
            ui.Host,
            ui.S["UpmixTitle"],
            null,
            customContent: content,
            icon: OneUiIconType.HeightUp,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: ui.S["CloseBtn"],
            onHelp: ShowPlayTabSpatialHierarchyHelpDialog,
            helpContentDesc: ui.S["PlayTabSpatialGuideTitle"]);
    }

    /// <summary>Opens the spatial processing hierarchy help modal.</summary>
    public void ShowPlayTabSpatialHierarchyHelpDialog() {
        if (ui.ShellState.uiDestroyed) {
            return;
        }
        OneUiModalDialog.Show(
            ui.Host,
            ui.S["PlayTabSpatialGuideTitle"],
            ui.S["PlayTabSpatialGuideBody"],
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.Primary,
            positiveText: ui.S["OkBtn"]);
    }
}
