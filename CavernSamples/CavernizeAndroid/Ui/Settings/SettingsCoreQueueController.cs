using System.Collections.Specialized;

using Android.Graphics;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages batch render queue enqueueing, protected session path tracking,
/// queue job list rendering, and sequential background queue processing.
/// </summary>
public sealed class SettingsCoreQueueController {
    readonly MainUiContext ui;

    internal LinearLayout queueListContainer;

    /// <summary>Initializes a new <see cref="SettingsCoreQueueController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsCoreQueueController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;
    Color ColMuted => ui.ColMuted;

    public LinearLayout QueueListContainer {
        get => queueListContainer;
        set => queueListContainer = value;
    }

    public void AddCurrentToQueue() {
        if (ui.RenderQueue.AddCurrent(null)) {
            string trueHdDir = ui.ShellState.activeTrueHDSessionDir;
            string fallbackDir = ui.ShellState.activeFallbackSessionDir;
            string loadedPath = Host.LoadedFile?.Path;
            string fullTrueHd = !string.IsNullOrEmpty(trueHdDir) ? Path.GetFullPath(trueHdDir) : null;
            string fullFallback = !string.IsNullOrEmpty(fallbackDir) ? Path.GetFullPath(fallbackDir) : null;
            string fullLoaded = !string.IsNullOrEmpty(loadedPath) ? Path.GetFullPath(loadedPath) : null;
            lock (ui.ShellState.protectedQueuePaths) {
                if (fullTrueHd != null) ui.ShellState.protectedQueuePaths.Add(fullTrueHd);
                if (fullFallback != null) ui.ShellState.protectedQueuePaths.Add(fullFallback);
                if (fullLoaded != null) ui.ShellState.protectedQueuePaths.Add(fullLoaded);
            }
            RefreshQueueList();
            Toast.MakeText(ui.Activity, S["AddQueueBtn"], ToastLength.Short).Show();
        }
    }

    public void RemoveLastFromQueue() {
        if (ui.ShellState.isOperationRunning) {
            ui.Shell.Helpers.ShowError(S["OpRunning"]);
            return;
        }
        if (ui.RenderQueue.Jobs.Count > 0) {
            ui.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmRemoveQueueJobMsg"],
                () => {
                    if (ui.ShellState.isOperationRunning || ui.RenderQueue.Jobs.Count == 0) {
                        return;
                    }
                    ui.RenderQueue.Jobs.RemoveAt(ui.RenderQueue.Jobs.Count - 1);
                    if (ui.RenderQueue.Jobs.Count == 0) {
                        lock (ui.ShellState.protectedQueuePaths) {
                            ui.ShellState.protectedQueuePaths.Clear();
                        }
                    }
                    RefreshQueueList();
                });
        }
    }

    public void AddLocalPathsToQueue(IReadOnlyList<string> rawPaths) {
        if (rawPaths == null || rawPaths.Count == 0) {
            return;
        }
        StringCollection paths = [];
        foreach (string p in rawPaths) {
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) {
                paths.Add(p);
            }
        }
        if (paths.Count > 0) {
            EnqueueResolvedPaths(paths);
        }
    }

    public void AddUrisToQueueAsync(List<Android.Net.Uri> uris) {
        if (uris == null || uris.Count == 0) {
            return;
        }
        Task.Run(() => {
            StringCollection paths = [];
            foreach (Android.Net.Uri uri in uris) {
                try {
                    string resolved = AndroidFileHelper.ResolveReadablePath(ui.Activity, uri);
                    if (!string.IsNullOrEmpty(resolved)) {
                        paths.Add(resolved);
                    }
                } catch {
                    // Skip unreadable
                }
            }
            if (paths.Count == 0 || !ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                EnqueueResolvedPaths(paths);
            });
        });
    }

    public void EnqueueResolvedPaths(StringCollection paths) {
        if (paths == null || paths.Count == 0) {
            return;
        }
        List<string> fullPaths = [];
        foreach (string p in paths) {
            if (!string.IsNullOrEmpty(p)) {
                fullPaths.Add(Path.GetFullPath(p));
            }
        }
        if (fullPaths.Count > 0) {
            lock (ui.ShellState.protectedQueuePaths) {
                foreach (string fp in fullPaths) {
                    ui.ShellState.protectedQueuePaths.Add(fp);
                }
            }
        }
        string targetFolder = AndroidFileHelper.GetWorkingOutputDir(ui.Activity, "Queue");
        List<string> invalids = [];
        ui.ShellState.suppressAutoTrueHDPrepare = true;
        try {
            ui.RenderQueue.AddRange(paths, targetFolder, invalids, ui.Ffmpeg);
        } finally {
            ui.ShellState.suppressAutoTrueHDPrepare = false;
        }
        RefreshQueueList();
        if (invalids.Count > 0) {
            ui.Shell.Helpers.ShowError(string.Format(S["QueueUnsupportedFilesFmt"], string.Join('\n', invalids)));
        }
    }

    public void StartQueueProcessing() {
        if (ui.ShellState.isOperationRunning || ui.ShellState.isPreparingTrueHD || ui.RenderQueue.Jobs.Count == 0) {
            return;
        }
        ui.Sound.Transport.StopPlayback();
        QueuedJob[] jobs = [.. ui.RenderQueue.Jobs];
        ui.Export.JobRunner.RunBackgroundOperation(token => {
            for (int i = 0; i < jobs.Length; i++) {
                token.ThrowIfCancellationRequested();
                QueuedJob job = jobs[i];
                ui.RunOnUiThreadSync(() => {
                    ui.ShellState.suppressAutoTrueHDPrepare = true;
                    try {
                        job.Prepare(Host);
                        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
                        if (active != null && active.Codec != Codec.TrueHD) {
                            ui.Export.ConverterClassic.AttachToListener(active);
                        }
                    } finally {
                        ui.ShellState.suppressAutoTrueHDPrepare = false;
                    }
                }, 15000, token);
                job.Run();
                ui.RunOnUiThreadSync(() => {
                    ui.RenderQueue.Jobs.Remove(job);
                    RefreshQueueList();
                }, 15000, token);
            }
            ui.RunOnUiThreadSync(() => {
                lock (ui.ShellState.protectedQueuePaths) {
                    ui.ShellState.protectedQueuePaths.Clear();
                }
                Host.Reset();
                TrueHDDecoderService.CleanupOrphanedCache(ui.Activity);
            }, 15000, token);
        }, null);
    }

    public void RefreshQueueList() {
        if (queueListContainer == null) {
            return;
        }
        queueListContainer.RemoveAllViews();
        if (ui.RenderQueue.Jobs.Count == 0) {
            queueListContainer.AddView(ui.Shell.Helpers.Label(S["QueueEmptyZeroJobs"], 12f, ColMuted));
            return;
        }
        foreach (QueuedJob job in ui.RenderQueue.Jobs) {
            queueListContainer.AddView(ui.Shell.Helpers.Label($"• {job}", 12f, ColText));
        }
    }
}
