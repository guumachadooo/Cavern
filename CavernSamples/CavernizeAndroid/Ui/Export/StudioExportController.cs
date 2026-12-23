using Android.Content;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;
using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Orchestrates composable Studio Export UI synchronization, busy-state control locking,
/// and foreground/background single-track composable export execution.
/// </summary>
public sealed class StudioExportController {
    readonly MainUiContext ui;

    internal OneUiInlineSelector BaseFormatSelector;
    internal TextView BaseFormatDescText;
    internal readonly List<Button> TierPillBtns = [];
    internal LinearLayout CodecDetailsHeader, CodecDetailsBody, AtmosLockBanner;
    internal OneUiIconView CodecDetailsChevron;
    internal TextView CodecDetailsSummaryText, CodecDetailsBodyText;
    internal Button SwitchEclipsaBtn;
    internal bool IsCodecDetailsExpanded;
    internal Switch OptAiUpmixSwitch, OptKaraokeSwitch, OptRemoveBackingSwitch, OptPerformanceSwitch;
    internal Switch OptLosslessTwinSwitch, OptHeadphonePersonalSwitch;
    internal Switch OptEmbedCoverSwitch, OptEmbedLyricsSwitch;
    internal OneUiInlineSelector DynamicMotionSelector, ExportFolderSelector;
    internal Button AiModelPickerBtnInternal;
    internal TextView OptPerformanceHintText, OptTwinHintText;
    internal TextView OptEmbedCoverHintText, OptEmbedLyricsHintText, ExportFolderHintText;
    internal LinearLayout OptHeadphonePersonalRow;

    /// <summary>Initializes a new <see cref="StudioExportController"/> bound to <paramref name="ui"/>.</summary>
    public StudioExportController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public Button AiModelPickerBtn => AiModelPickerBtnInternal;
    public Switch OptPerformanceSwitchView => OptPerformanceSwitch;

    StudioExportJobBuilder JobBuilder => ui.Controllers.GetOrCreate(() => new StudioExportJobBuilder(ui));
    StudioPerformanceRecorderController Recorder => ui.Controllers.GetOrCreate(() => new StudioPerformanceRecorderController(ui));
    AndroidStrings S => ui.S;

    /// <summary>Refreshes all composable Studio Export card labels, badges, toggles, and recipe summary.</summary>
    public void RefreshStudioComposableExportUi() {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        if (ui.ShellState.uiDestroyed || store == null || BaseFormatSelector == null) {
            return;
        }
        StudioComposableExportOptions opts = JobBuilder.BuildCurrentComposableOptions();
        StudioCompressionTier tier = opts.CompressionTier;
        int tierIdx = Math.Clamp((int)tier, 0, 2);

        if (BaseFormatDescText != null) {
            BaseFormatDescText.Text = JobBuilder.GetStudioBaseFormatDescription(opts.BaseFormat);
        }
        for (int i = 0; i < TierPillBtns.Count; i++) {
            bool sel = i == tierIdx;
            Button pill = TierPillBtns[i];
            pill.Background = sel
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, ui.ColAccent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            pill.SetTextColor(sel ? OneUiTheme.OnPrimary : ui.ColText);
            pill.SetTypeface(null, sel ? Android.Graphics.TypefaceStyle.Bold : Android.Graphics.TypefaceStyle.Normal);
        }

        string effectiveExt = StudioBatchExporter.GetEffectiveOutputExtension(opts.BaseFormat, tier, true);
        string specSummary = StudioBatchExporter.GetCompressionSpecSummary(opts.BaseFormat, tier);
        if (CodecDetailsSummaryText != null) {
            CodecDetailsSummaryText.Text = string.Format(S["StudioCodecDetailsToggleFmt"], specSummary, effectiveExt);
        }
        if (CodecDetailsBodyText != null) {
            CodecDetailsBodyText.Text = string.Format(
                S["StudioCodecDetailsBodyFmt"],
                effectiveExt,
                specSummary,
                store.ResolveTruePeakCeilingDbtp());
        }
        if (AtmosLockBanner != null) {
            AtmosLockBanner.Visibility = StudioBatchExporter.IsAdmCompressionLocked(opts.BaseFormat, tier)
                ? ViewStates.Visible
                : ViewStates.Gone;
        }
        if (ui.ShellState.studioW12KaraokeContainer != null) {
            ui.ShellState.studioW12KaraokeContainer.Visibility = opts.EnableKaraokeInstrumental ? ViewStates.Visible : ViewStates.Gone;
        }
        int vocPct = Math.Clamp((int)Math.Round(store.KaraokeVocalLevel * 100f), 0, 100);
        if (ui.ShellState.studioW12KaraokeBar != null && ui.ShellState.studioW12KaraokeBar.Progress != vocPct) {
            ui.ShellState.studioW12KaraokeBar.Progress = vocPct;
            ui.ShellState.studioW12KaraokeBar.Invalidate();
        }
        bool removeBacking = !store.KaraokePreserveBackingVocals;
        if (OptRemoveBackingSwitch != null && OptRemoveBackingSwitch.Checked != removeBacking) {
            OptRemoveBackingSwitch.Checked = removeBacking;
        }
        if (AiModelPickerBtnInternal != null) {
            AiModelPickerBtnInternal.Text = ui.Shell.SpatialCoord.BuildActiveAiPickerSummaryText();
        }
        if (OptHeadphonePersonalRow != null) {
            OptHeadphonePersonalRow.Visibility = opts.BaseFormat == StudioBaseOutputFormat.Headphone3D
                ? ViewStates.Visible
                : ViewStates.Gone;
        }

        PerformanceRecordingTake take = ui.PlayerEngine?.LiveMicBridge?.LatestRecordedTake;
        bool hasTake = take != null && take.HasAudio;
        if (OptPerformanceHintText != null) {
            if (hasTake) {
                OptPerformanceHintText.Text = string.Format(S["StudioOptPerfReadyDescFmt"], StudioPerformanceRecorderController.FormatMmSs(take.DurationSeconds));
                OptPerformanceHintText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else if (opts.IncludeRecordedPerformance) {
                OptPerformanceHintText.Text = S["StudioOptPerfMissingDesc"];
                OptPerformanceHintText.SetTextColor(OneUiTheme.FunctionalOrange);
            } else {
                OptPerformanceHintText.Text = S["StudioOptPerfDesc"];
                OptPerformanceHintText.SetTextColor(OneUiTheme.TextSub);
            }
        }

        bool twinSynced = ui.Export.ConverterTrackInfo.IsLosslessTwinSynced(out string twinLabel);
        if (OptTwinHintText != null) {
            if (twinSynced) {
                OptTwinHintText.Text = string.Format(S["StudioContextHybridReadyClean"], twinLabel);
                OptTwinHintText.SetTextColor(OneUiTheme.IconSystemInfo);
            } else if (opts.EnableLosslessTwinRestoration) {
                OptTwinHintText.Text = S["StudioW12ContextHybridNoTwin"];
                OptTwinHintText.SetTextColor(OneUiTheme.PeachText);
            } else {
                OptTwinHintText.Text = S["StudioOptTwinDesc"];
                OptTwinHintText.SetTextColor(OneUiTheme.TextSub);
            }
        }

        if (DynamicMotionSelector != null) {
            int mIdx = Math.Clamp(store.StudioDynamicChoreoModeIndex, 0, 4);
            if (DynamicMotionSelector.SelectedIndex != mIdx) {
                DynamicMotionSelector.SetSelection(mIdx, notify: false);
            }
        }
        if (OptEmbedCoverSwitch != null && OptEmbedCoverSwitch.Checked != store.StudioExportEmbedCoverArt) {
            OptEmbedCoverSwitch.Checked = store.StudioExportEmbedCoverArt;
        }
        if (OptEmbedLyricsSwitch != null && OptEmbedLyricsSwitch.Checked != store.StudioExportEmbedLyrics) {
            OptEmbedLyricsSwitch.Checked = store.StudioExportEmbedLyrics;
        }
        if (ExportFolderSelector != null) {
            int fIdx = Math.Clamp(store.StudioExportFolderIndex, 0, 1);
            if (ExportFolderSelector.SelectedIndex != fIdx) {
                ExportFolderSelector.SetSelection(fIdx, notify: false);
            }
        }

        MediaArtworkMetadata meta = ui.ShellState.currentMediaMeta;
        if (OptEmbedCoverHintText != null) {
            bool hasCover = meta != null && meta.HasEmbeddedArtwork;
            if (store.StudioExportEmbedCoverArt && hasCover) {
                OptEmbedCoverHintText.Text = S["StudioOptEmbedCoverReadyDesc"];
                OptEmbedCoverHintText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else {
                OptEmbedCoverHintText.Text = S["StudioOptEmbedCoverDesc"];
                OptEmbedCoverHintText.SetTextColor(OneUiTheme.TextSub);
            }
        }

        if (OptEmbedLyricsHintText != null) {
            bool hasLyrics = meta?.Lyrics != null && meta.Lyrics.HasLyrics;
            if (store.StudioExportEmbedLyrics && hasLyrics) {
                OptEmbedLyricsHintText.Text = meta.Lyrics.IsSynced
                    ? S["StudioOptEmbedLyricsSyncedReadyDesc"]
                    : S["StudioOptEmbedLyricsPlainReadyDesc"];
                OptEmbedLyricsHintText.SetTextColor(OneUiTheme.FunctionalGreen);
            } else {
                OptEmbedLyricsHintText.Text = S["StudioOptEmbedLyricsDesc"];
                OptEmbedLyricsHintText.SetTextColor(OneUiTheme.TextSub);
            }
        }

        if (ExportFolderHintText != null) {
            ExportStorageDestination dest = JobBuilder.GetSelectedExportDestination();
            if (dest == ExportStorageDestination.MusicCavernize &&
                !AndroidFileHelper.IsStandardAndroidMusicExtension(effectiveExt)) {
                ExportFolderHintText.Text = string.Format(S["StudioExportFolderCompatNoteFmt"], effectiveExt);
                ExportFolderHintText.SetTextColor(OneUiTheme.PeachText);
            } else {
                string folderDisplay = dest == ExportStorageDestination.DownloadsCavernize
                    ? S["StudioExportFolderDownloads"]
                    : S["StudioExportFolderMusic"];
                ExportFolderHintText.Text = string.Format(S["StudioExportFolderActiveFmt"], folderDisplay);
                ExportFolderHintText.SetTextColor(OneUiTheme.TextSub);
            }
        }

        if (ui.ShellState.studioW12ContextText != null) {
            string tierTag = tier switch {
                StudioCompressionTier.LosslessCompressed => S["StudioTierLossless"],
                StudioCompressionTier.PortableLossy => S["StudioTierPortable"],
                _ => S["StudioTierMasterPcm"]
            };
            List<string> tags = [$"{JobBuilder.GetStudioBaseFormatLabel(opts.BaseFormat)} ({tierTag})"];
            if (opts.EnableAiSpatialUpmix) {
                tags.Add(ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos() ? S["StudioTagAtmosAi"] : S["StudioTagAiUpmix"]);
            }
            if (opts.DynamicChoreoMode != SpatialChoreoMode.Off) {
                tags.Add(string.Format(S["StudioTagMotionFmt"], JobBuilder.GetStudioDynamicChoreoLabel(opts.DynamicChoreoMode)));
            }
            if (opts.EnableKaraokeInstrumental) {
                tags.Add(removeBacking
                    ? string.Format(S["StudioTagPureInstrFmt"], vocPct)
                    : string.Format(S["StudioTagKaraokeFmt"], vocPct));
            }
            if (opts.IncludeRecordedPerformance) {
                tags.Add(S["StudioTagVocalTake"]);
            }
            if (opts.EnableLosslessTwinRestoration) {
                tags.Add(S["StudioTagLosslessTwin"]);
            }
            ui.ShellState.studioW12ContextText.Text = string.Format(
                S["StudioExportRecipeSummaryFmt"],
                string.Join(" + ", tags),
                store.ResolveTruePeakCeilingDbtp());
            ui.ShellState.studioW12ContextText.SetTextColor(OneUiTheme.TextSecondary);
        }

        Recorder.RefreshStudioRecorderUi();
    }

    /// <summary>Validates prerequisites and runs a composable single-track Studio Export via <see cref="ExportMediaProcessingService"/>.</summary>
    public void StartStudioComposableExport() {
        MainActivity host = ui.Host;
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ExportMediaProcessingService.IsExportActive) {
            ui.Shell.Helpers.ShowError(S["OpRunning"]);
            return;
        }
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active == null || !active.Supported) {
            ui.Shell.Helpers.ShowError(S["NoTrack"]);
            return;
        }
        if (active.Codec == Codec.TrueHD) {
            ui.Export.ConverterTrackInfo.PendingTrueHDStudioTrack = ui.ShellState.selectedTrack;
            ui.Export.ConverterTrackInfo.PendingPostTrueHDStudioAction = StartStudioComposableExport;
            ui.Neural.TrueHdPrep.PrepareSelectedTrueHDTrackAsync(ui.ShellState.selectedTrack, autoPlayAfter: false);
            return;
        }

        // Stop any active recording cleanly before exporting so the recorded take is finalized
        if (ui.PlayerEngine?.LiveMicBridge?.IsRecordingPerformance == true) {
            Recorder.StopStudioPerformanceRecording(autoSelectInExport: true);
        }

        StudioComposableExportOptions opts = JobBuilder.BuildCurrentComposableOptions(buildChoreoIfMissing: true);
        if (StudioBatchExporter.IsAdmCompressionLocked(opts.BaseFormat, opts.CompressionTier)) {
            ui.Shell.Helpers.ShowError(S["StudioAtmosTierLockWarn"]);
            return;
        }
        if (opts.IncludeRecordedPerformance && !(ui.PlayerEngine?.LiveMicBridge?.HasRecordedPerformance ?? false)) {
            ui.Shell.Helpers.ShowError(S["StudioRecNeedTakeToast"]);
            return;
        }
        if (opts.EnableAiSpatialUpmix && !ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos() &&
            !JobBuilder.IsComposableExportNeuralReady(opts, out bool runtimeInstalled)) {
            ui.Shell.Helpers.ShowError(runtimeInstalled ? S["NeuralModelNeedInstall"] : S["NeuralRuntimeNeedInstall"]);
            return;
        }
        if (opts.EnableLosslessTwinRestoration && !ui.Export.ConverterTrackInfo.IsLosslessTwinSynced(out _)) {
            ui.Shell.Helpers.ShowError(S["LgsrMasterNeedsTwin"]);
            return;
        }

        ExportStorageDestination dest = JobBuilder.GetSelectedExportDestination();
        string ext = StudioBatchExporter.GetEffectiveOutputExtension(opts.BaseFormat, opts.CompressionTier, true);
        string dir = AndroidFileHelper.GetExportWorkingDir(ui.Activity, dest, ext, out _, out _);
        if (!ExportMediaProcessingService.CheckFreeSpacePreflight(dir, JobBuilder.EstimateStudioExportBytes(active, opts), out string spaceErr)) {
            ui.Shell.Helpers.ShowError(string.IsNullOrWhiteSpace(spaceErr) ? S["StudioExportLowSpaceError"] : spaceErr);
            return;
        }

        ui.PlayerEngine?.SetPerformancePreviewTake(null, enabled: false);
        ui.Sound.Transport.StopPlayback();
        string baseName = Path.GetFileNameWithoutExtension(ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile?.Path ?? "master");
        string label = JobBuilder.GetStudioBaseFormatLabel(opts.BaseFormat);
        Context appCtx = ui.AppContext;

        ui.ShellState.isOperationRunning = true;
        ui.RunOnUiThreadSafe(() => {
            ui.Export.JobRunner.HideLastExportActionBar();
            ui.Export.Tab.SetRunningUiState(true);
            ui.Export.Tab.SetConvertStatus(S["Starting"], 0);
        });

        _ = Task.Run(async () => {
            AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS();
            StudioBatchExportResult res = null;
            StudioBatchExportJob job = null;
            ExportPublishResult publishResult = null;
            bool cancelled = false;
            Exception fatalEx = null;
            try {
                ExportMetadataPackage metadata = JobBuilder.BuildExportMetadataPackageForActiveTrack(active);
                job = JobBuilder.BuildComposableExportJob(opts, dir, baseName, metadata);
                res = await ExportMediaProcessingService.EnqueueSingleExportAsync(
                    appCtx,
                    active,
                    job,
                    p => {
                        if (!ui.ShellState.uiDestroyed) {
                            ui.RunOnUiThreadSafe(() => ui.Export.Tab.SetConvertStatus(label, p));
                        }
                    },
                    label,
                    CancellationToken.None).ConfigureAwait(false);
                if (res == null || res.IsCancelled) {
                    cancelled = true;
                }
            } catch (OperationCanceledException) {
                cancelled = true;
            } catch (Exception ex) {
                fatalEx = ex;
                AppLogger.Error("StartStudioComposableExport", ex);
            } finally {
                bool ok = !cancelled && fatalEx == null && res != null && res.Succeeded && !string.IsNullOrEmpty(res.OutputPath) && File.Exists(res.OutputPath);
                string finalPath = res?.OutputPath ?? job?.OutputPath;
                try {
                    await ExportMediaProcessingService.CommitOrCleanupPendingMediaStoreAsync(appCtx, null, finalPath, ok).ConfigureAwait(false);
                    if (ok) {
                        publishResult = AndroidFileHelper.PublishExportedAudio(appCtx, finalPath, dest);
                        if (publishResult != null && !string.IsNullOrEmpty(publishResult.LocalPath)) {
                            finalPath = publishResult.LocalPath;
                        }
                    }
                } catch (Exception cleanupEx) {
                    AppLogger.Warn($"PublishExportedAudio: {cleanupEx.Message}");
                }

                ui.ShellState.isOperationRunning = false;
                if (!ui.ShellState.uiDestroyed) {
                    ui.RunOnUiThreadSafe(() => {
                        if (ui.ShellState.uiDestroyed) {
                            return;
                        }
                        if (cancelled) {
                            ui.Export.Tab.SetConvertStatus(S["CancelledStatus"], 0);
                            Toast.MakeText(ui.Activity, S["StudioExportFgCancelledToast"], ToastLength.Short).Show();
                        } else if (fatalEx != null) {
                            ui.Export.Tab.SetConvertStatus(fatalEx.Message, 0);
                            ui.Shell.Helpers.ShowError(fatalEx.Message);
                        } else if (!ok) {
                            string errMsg = !string.IsNullOrWhiteSpace(res?.ErrorMessage) ? res.ErrorMessage : S["RenderMergeUnknownError"];
                            ui.Export.Tab.SetConvertStatus(errMsg, 0);
                            ui.Shell.Helpers.ShowError(errMsg);
                        } else {
                            ui.Export.JobRunner.ShowPublishedExportActions(publishResult, finalPath);
                            ui.Export.Tab.SetConvertStatus(
                                string.Format(S["StudioW12DoneFormat"], Path.GetFileName(finalPath), res.IntegratedLufs, res.MaxTruePeakDbtp),
                                1.0);
                        }
                        ui.Export.Tab.SetRunningUiState(false);
                    });
                }
            }
        });
    }

    /// <summary>Enables or disables Studio Export and Performance Recorder controls while an export is active.</summary>
    public void SetStudioExportControlsBusy(bool running) {
        if (BaseFormatSelector != null) {
            BaseFormatSelector.Enabled = !running;
            BaseFormatSelector.Alpha = running ? 0.55f : 1f;
        }
        for (int i = 0; i < TierPillBtns.Count; i++) {
            TierPillBtns[i].Enabled = !running;
            TierPillBtns[i].Alpha = running ? 0.55f : 1f;
        }
        if (SwitchEclipsaBtn != null) SwitchEclipsaBtn.Enabled = !running;
        if (OptAiUpmixSwitch != null) OptAiUpmixSwitch.Enabled = !running;
        if (AiModelPickerBtnInternal != null) {
            AiModelPickerBtnInternal.Enabled = !running;
            AiModelPickerBtnInternal.Alpha = running ? 0.55f : 1f;
        }
        if (OptKaraokeSwitch != null) OptKaraokeSwitch.Enabled = !running;
        if (OptRemoveBackingSwitch != null) OptRemoveBackingSwitch.Enabled = !running;
        if (OptPerformanceSwitch != null) OptPerformanceSwitch.Enabled = !running;
        if (OptLosslessTwinSwitch != null) OptLosslessTwinSwitch.Enabled = !running;
        if (OptHeadphonePersonalSwitch != null) OptHeadphonePersonalSwitch.Enabled = !running;
        if (DynamicMotionSelector != null) {
            DynamicMotionSelector.Enabled = !running;
            DynamicMotionSelector.Alpha = running ? 0.55f : 1f;
        }
        if (OptEmbedCoverSwitch != null) OptEmbedCoverSwitch.Enabled = !running;
        if (OptEmbedLyricsSwitch != null) OptEmbedLyricsSwitch.Enabled = !running;
        if (ExportFolderSelector != null) {
            ExportFolderSelector.Enabled = !running;
            ExportFolderSelector.Alpha = running ? 0.55f : 1f;
        }
        Recorder.SetControlsBusy(running);
    }
}
