using System.Numerics;

using Cavern;
using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Container;
using Cavern.Format.Environment;
using Cavern.Utilities;
using Cavern.Virtualizer;

using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Handles converter track info synchronization, container extension options, lossless twin verification,
/// external TrueHD license/converter prompting, and low-level PCM/BWF frame-writing loops.
/// </summary>
public sealed class ConverterTrackInfoController {
    internal const string WaveExtension = ".wav";
    internal const int SecondFrame = 2 * 1536;
    internal const double ProgressSplit = .95;

    readonly MainUiContext ui;

    internal List<string> AvailableContainerExts { get; private set; } = [".wav"];
    internal int BlockSize { get; set; }
    internal Action PendingPostTrueHDStudioAction { get; set; }
    internal CavernizeTrack PendingTrueHDStudioTrack { get; set; }

    /// <summary>Initializes a new <see cref="ConverterTrackInfoController"/> bound to <paramref name="ui"/>.</summary>
    public ConverterTrackInfoController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ExportTabController ExportTab => ui.Controllers.GetOrCreate(() => new ExportTabController(ui));
    ConverterTabController ConverterTab => ui.Controllers.GetOrCreate(() => new ConverterTabController(ui));
    ConverterClassicController ConverterClassic => ui.Controllers.GetOrCreate(() => new ConverterClassicController(ui));

    public void RefreshConverterTrackInfo() {
        MainActivity host = ui.Host;
        ConverterTab.RefreshConverterTabState();
        if (!ui.ShellState.isPreparingTrueHD && PendingPostTrueHDStudioAction != null) {
            Action resume = PendingPostTrueHDStudioAction;
            CavernizeTrack expected = PendingTrueHDStudioTrack;
            PendingPostTrueHDStudioAction = null;
            PendingTrueHDStudioTrack = null;
            if (ui.ShellState.decodedTrueHDTrack != null && ui.ShellState.selectedTrack == expected && !ui.ShellState.isOperationRunning) {
                ui.ShellState.uiHandler?.Post(resume);
            }
        }
    }

    public void RefreshContainerOptions() {
        MainActivity host = ui.Host;
        OneUiInlineSelector containerSelector = ConverterClassic.ContainerSelector;
        if (containerSelector == null || host.ExportFormat == null) {
            return;
        }
        List<string> labels = [];
        List<string> exts = [];

        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (active != null) {
            try {
                string filter = MergeToContainer.GetPossibleContainers(active, host.ExportFormat.Codec, ui.Ffmpeg);
                string[] parts = filter.Split('|');
                for (int i = 0; i + 1 < parts.Length; i += 2) {
                    string pattern = parts[i + 1].Trim();
                    string firstExt = pattern.Split(';')[0].Replace("*", "").Trim();
                    if (!string.IsNullOrEmpty(firstExt)) {
                        labels.Add($"{parts[i]} ({firstExt})");
                        exts.Add(firstExt);
                    }
                }
            } catch {
                // Fallback below
            }
        }
        if (exts.Count == 0) {
            string ext = host.ExportFormat.Codec switch {
                Codec.LimitlessAudio => ".laf",
                Codec.IAMF => ".iamf",
                Codec.AmbisonicsHOA => ".amb",
                Codec.DAMF => ".atmos",
                Codec.FLAC => ".flac",
                Codec.Opus => ".opus",
                Codec.EnhancedAC3 => ".eac3",
                Codec.AC3 => ".ac3",
                _ => ".wav"
            };
            exts.Add(ext);
            labels.Add($"{host.ExportFormat.Codec} ({ext})");
        }

        // Default to native audio extension (.flac / .eac3 / .opus) when source is audio-only rather than video container
        int defaultIdx = 0;
        if (active == null || active.Container != Container.Matroska) {
            int nonMkv = exts.FindIndex(e => !e.Equals(".mkv", StringComparison.OrdinalIgnoreCase));
            if (nonMkv >= 0) {
                defaultIdx = nonMkv;
            }
        }

        AvailableContainerExts = exts;
        containerSelector.SetItems(labels.ToArray(), defaultIdx);
    }

    public bool IsLosslessTwinSynced(out string twinSummary) {
        MainActivity host = ui.Host;
        RealtimePlayerEngine playerEngine = ui.PlayerEngine;
        LgsrDiagnostics lgsr = playerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        var twinRef = ui.ShellState.activeLosslessTwin ?? playerEngine?.SceneHub?.ActiveLosslessReference as UniversalLosslessTwinProvider;
        bool synced = (twinRef != null && twinRef.HasSyncedLosslessTwin) ||
                      lgsr.State == LosslessTwinVerificationState.Synced;
        twinSummary = !string.IsNullOrEmpty(lgsr.TwinFormatSummary)
            ? lgsr.TwinFormatSummary
            : (!string.IsNullOrEmpty(lgsr.TwinFileName)
                ? lgsr.TwinFileName
                : (!string.IsNullOrEmpty(twinRef?.Metadata?.FilePath)
                    ? Path.GetFileName(twinRef.Metadata.FilePath)
                    : "FLAC"));
        return synced;
    }

    public ExternalConverterHandler CreateExternalHandler(CavernizeTrack target, int keepFirstSources, CancellationToken token = default) {
        MainActivity host = ui.Host;
        AppSettingsStore store = ui.Store;
        AndroidStrings s = ui.S;
        ConverterClassicController classic = ConverterClassic;

        AndroidLicencePrompt prompt = new((desc, text) => {
            if (store.TruehddLicenceAccepted) {
                return true;
            }
            if (!ui.IsUiAlive || token.IsCancellationRequested || ui.ShellState.uiTeardownCts.IsCancellationRequested) {
                return false;
            }
            bool accepted = false;
            using ManualResetEventSlim mre = new(false);
            int mreDisposed = 0;
            Android.App.Dialog shownDialog = null;
            void SafeSignal() {
                if (Volatile.Read(ref mreDisposed) != 0) {
                    return;
                }
                try { mre.Set(); } catch (ObjectDisposedException) { }
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive || token.IsCancellationRequested || ui.ShellState.uiTeardownCts.IsCancellationRequested || Volatile.Read(ref mreDisposed) != 0) {
                    SafeSignal();
                    return;
                }
                Android.App.Dialog dlg = OneUiModalDialog.Show(
                    host,
                    s["TrueHDLicenceTitle"],
                    $"{desc}\n\n{text}",
                    icon: OneUiIconType.Sparkles,
                    iconBadgeColor: OneUiTheme.Primary,
                    positiveText: s["TrueHDDownloadDecode"],
                    onPositive: () => {
                        store.TruehddLicenceAccepted = true;
                        accepted = true;
                        SafeSignal();
                    },
                    negativeText: s["CancelBtn"],
                    onNegative: () => {
                        accepted = false;
                        SafeSignal();
                    },
                    cancelable: false);
                if (dlg == null) {
                    accepted = false;
                    SafeSignal();
                    return;
                }
                ui.Modals.TrackDialog(dlg);
                Volatile.Write(ref shownDialog, dlg);
                void PostSignal() => (ui.ShellState.uiHandler ?? new Android.OS.Handler(Android.OS.Looper.MainLooper)).Post(SafeSignal);
                dlg.DismissEvent += (_, _) => PostSignal();
                dlg.CancelEvent += (_, _) => PostSignal();
                if (Volatile.Read(ref mreDisposed) != 0) {
                    try { if (dlg.IsShowing) dlg.Dismiss(); } catch { }
                }
            });
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, ui.ShellState.uiTeardownCts.Token);
            try {
                if (!mre.Wait(TimeSpan.FromSeconds(120), linked.Token)) {
                    accepted = false;
                }
            } catch (OperationCanceledException) {
                accepted = false;
            } finally {
                Volatile.Write(ref mreDisposed, 1);
                Android.App.Dialog dlgToDismiss = Volatile.Read(ref shownDialog);
                if (dlgToDismiss != null) {
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        try {
                            if (dlgToDismiss.IsShowing) {
                                dlgToDismiss.Dismiss();
                            }
                        } catch { }
                    });
                }
            }
            return accepted;
        });

        ExternalConverterHandler external = new(target, prompt,
            p => ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(classic?.ConvertStatusText?.Text ?? "", p);
            }),
            msg => ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(msg, (classic?.ConvertProgressBar?.Progress ?? 0) / 1000.0);
            }),
            ui.RunOnUiThreadSync,
            token);
        if (!external.Failed && external.ExternalConverterNeeded && target.Codec == Codec.TrueHD) {
            // Attachment for deferred TrueHD happens in RenderDeferredTrueHDTask / TranscodeDeferredTrueHDTask
        } else if (!external.Failed) {
            external.Attach(ui.Environment.Listener, ui.UpmixingSettings, keepFirstSources);
        }
        return external;
    }

    public RenderStats WriteRender(CavernizeTrack target, AudioWriter writer, RenderTarget renderTarget, CancellationToken token) {
        AppSettingsStore store = ui.Store;
        ConversionEnvironment environment = ui.Environment;
        AndroidStrings s = ui.S;
        IReadOnlyList<TrackSourceItem> trackSourceItems = ui.TrackSourceItems;

        RenderStats stats = store.QualityGrading ? new RenderStatsEx(environment.Listener) : new RenderStats(environment.Listener);
        long rendered = 0;
        long totalLength = target.Length;
        int updateRate = environment.Listener.UpdateRate;
        DateTime start = DateTime.Now;
        long nextUiSample = 0;

        VirtualizerFilter virtualizer = null;
        Normalizer normalizer = null;
        bool virtualizerState = Listener.HeadphoneVirtualizer;
        float prevListenerNormalizer = environment.Listener.Normalizer;

        if (virtualizerState || store.SpeakerVirtualizer) {
            environment.Listener.BypassInternalVirtualizer = true;
            virtualizer = new VirtualizerFilter();
            virtualizer.SetLayout();
            environment.Listener.Normalizer = 0f;
            normalizer = new Normalizer(true) {
                SampleRate = environment.Listener.SampleRate,
                Channels = Listener.Channels.Length
            };
        }

        int cachePosition = 0;
        float[] writeCache = new float[BlockSize / renderTarget.OutputChannels * Listener.Channels.Length];
        bool customPlayerMute = ConverterClassic.ApplyRoomToExportCheck != null && ConverterClassic.ApplyRoomToExportCheck.Checked;
        bool anySolo = customPlayerMute && trackSourceItems.Any(x => x.IsSolo);

        try {
            while (rendered < totalLength) {
                token.ThrowIfCancellationRequested();

                IReadOnlyList<Source> objects = target.Renderer.Objects;
                for (int i = 0; i < objects.Count; i++) {
                    bool mute = false;
                    Vector3 rawPos = objects[i].Position / Listener.EnvironmentSize;
                    if (ui.RenderingSettings.MuteBed && MathF.Abs(rawPos.X) % 1 < .01f &&
                        MathF.Abs(rawPos.Y) % 1 < .01f && MathF.Abs(rawPos.Z) % 1 < .01f) {
                        mute = true;
                    }
                    if (ui.RenderingSettings.MuteGround && MathF.Abs(rawPos.Y) < .05f) {
                        mute = true;
                    }
                    if (customPlayerMute && i < trackSourceItems.Count) {
                        if (trackSourceItems[i].IsMuted || (anySolo && !trackSourceItems[i].IsSolo)) {
                            mute = true;
                        }
                    }
                    objects[i].Mute = mute;
                }

                float[] result;
                try {
                    result = environment.Listener.Render();
                } catch {
                    result = new float[Listener.Channels.Length * updateRate];
                }

                bool flush = false;
                if (totalLength - rendered < updateRate) {
                    Array.Resize(ref result, (int)((totalLength - rendered) * Listener.Channels.Length));
                    flush = true;
                }

                Array.Copy(result, 0, writeCache, cachePosition, result.Length);
                cachePosition += result.Length;
                if (cachePosition == writeCache.Length || flush) {
                    if (flush && cachePosition < writeCache.Length) {
                        Array.Clear(writeCache, cachePosition, writeCache.Length - cachePosition);
                    }
                    if (virtualizer == null) {
                        if (renderTarget is not DownmixedRenderTarget downmix) {
                            writer?.WriteBlock(writeCache, 0, cachePosition);
                        } else {
                            downmix.PerformMerge(writeCache);
                            writer?.WriteChannelLimitedBlock(writeCache, downmix.OutputChannels, Listener.Channels.Length, 0, cachePosition);
                        }
                    } else {
                        if (cachePosition == writeCache.Length) {
                            virtualizer.Process(writeCache, environment.Listener.SampleRate);
                            normalizer.Process(writeCache);
                            writer?.WriteChannelLimitedBlock(writeCache, renderTarget.OutputChannels, Listener.Channels.Length, 0, cachePosition);
                        } else {
                            float[] tailBlock = new float[cachePosition];
                            Array.Copy(writeCache, 0, tailBlock, 0, cachePosition);
                            virtualizer.Process(tailBlock, environment.Listener.SampleRate);
                            normalizer.Process(tailBlock);
                            writer?.WriteChannelLimitedBlock(tailBlock, renderTarget.OutputChannels, Listener.Channels.Length, 0, cachePosition);
                        }
                    }
                    cachePosition = 0;
                }

                if (rendered > SecondFrame) {
                    stats.Update(result);
                }

                rendered += updateRate;
                if (rendered >= nextUiSample || rendered >= totalLength) {
                    double progress = Math.Clamp(rendered / (double)totalLength, 0, 1);
                    TimeSpan elapsed = DateTime.Now - start;
                    double speed = elapsed.TotalSeconds > 0 ? (rendered / (double)environment.Listener.SampleRate) / elapsed.TotalSeconds : 0;
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        ExportTab.SetConvertStatus(string.Format(s["RenderProgressSpeedFmt"], progress, speed), progress);
                    });
                    nextUiSample = rendered + 50000;
                }
            }
        } finally {
            writer?.Dispose();
            environment.Listener.BypassInternalVirtualizer = false;
            environment.Listener.Normalizer = prevListenerNormalizer;
            if (virtualizerState) {
                Listener.HeadphoneVirtualizer = true;
            }
        }
        return stats;
    }

    public RenderStats WriteTranscodeGeneric(CavernizeTrack target, EnvironmentWriter writer, CancellationToken token) {
        ConversionEnvironment environment = ui.Environment;
        AndroidStrings s = ui.S;
        RenderStats stats = new(environment.Listener);
        long rendered = 0;
        long total = target.Length;
        long nextUi = 0;
        try {
            while (rendered < total) {
                token.ThrowIfCancellationRequested();
                writer.WriteNextFrame();
                rendered += environment.Listener.UpdateRate;
                if (rendered >= nextUi || rendered >= total) {
                    double p = Math.Clamp(rendered / (double)total, 0, 1);
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        ExportTab.SetConvertStatus(string.Format(s["TranscodeProgressFmt"], p), p);
                    });
                    nextUi = rendered + 50000;
                }
            }
        } finally {
            try { writer?.Dispose(); } catch { }
        }
        return stats;
    }

    public RenderStats WriteTranscodeBwf(CavernizeTrack target, BroadcastWaveFormatWriter writer, CancellationToken token) {
        ConversionEnvironment environment = ui.Environment;
        AndroidStrings s = ui.S;
        RenderStats stats = new(environment.Listener);
        long rendered = 0;
        long total = target.Length;
        long nextUi = 0;
        bool failed = true;
        try {
            while (rendered < total) {
                token.ThrowIfCancellationRequested();
                writer.WriteNextFrame();
                rendered += environment.Listener.UpdateRate;
                if (rendered >= nextUi || rendered >= total) {
                    double p = Math.Clamp(rendered / (double)total * ProgressSplit, 0, ProgressSplit);
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        ExportTab.SetConvertStatus(string.Format(s["TranscodeAdmProgressFmt"], p), p);
                    });
                    nextUi = rendered + 50000;
                }
            }
            writer.FinalFeedback = p => ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(
                    string.Format(s["FinalizingAdmProgressFmt"], p),
                    ProgressSplit + p * (1 - ProgressSplit));
            });
            writer.FinalFeedbackStart = ProgressSplit;
            failed = false;
        } finally {
            if (failed) {
                try { writer?.Dispose(); } catch { }
            } else {
                writer?.Dispose();
            }
        }
        return stats;
    }
}
