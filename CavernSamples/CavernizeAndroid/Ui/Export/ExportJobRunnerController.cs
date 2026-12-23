using Android.Content;
using Android.Views;
using Android.Widget;

using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Environment;
using Cavern.Utilities;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Export;

/// <summary>
/// Orchestrates background export/render operations, post-export action bar (Locate/Share/Play),
/// and render/transcode task execution pipelines.
/// </summary>
public sealed class ExportJobRunnerController {
    readonly MainUiContext ui;
    int activeOpGate;

    internal Android.Net.Uri LastExportContentUri { get; private set; }
    internal string LastExportFolderAbsPath { get; private set; } = "";
    internal string LastExportPublicDisplayPath { get; private set; } = "";
    internal string LastExportSourcePath { get; set; } = "";

    /// <summary>Initializes a new <see cref="ExportJobRunnerController"/> bound to <paramref name="ui"/>.</summary>
    public ExportJobRunnerController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    ExportTabController ExportTab => ui.Controllers.GetOrCreate(() => new ExportTabController(ui));
    ConverterClassicController ConverterClassic => ui.Controllers.GetOrCreate(() => new ConverterClassicController(ui));
    ConverterTrackInfoController ConverterTrackInfo => ui.Controllers.GetOrCreate(() => new ConverterTrackInfoController(ui));

    public void RunBackgroundOperation(Action<CancellationToken> work, string singleOutputPath) {
        if (ui.ShellState.isOperationRunning || Interlocked.CompareExchange(ref activeOpGate, 1, 0) != 0) {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                Toast.MakeText(ui.Host, ui.S["Starting"], ToastLength.Short).Show();
            });
            return;
        }
        MainActivity host = ui.Host;
        CancellationTokenSource nextCts = new();
        CancellationTokenSource oldCts = Interlocked.Exchange(ref ui.ShellState.activeCts, nextCts);
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        CancellationToken token = nextCts.Token;
        LastExportSourcePath = "";

        ui.ShellState.isOperationRunning = true;
        ui.RunOnUiThreadSafe(() => {
            if (!ui.IsUiAlive) return;
            HideLastExportActionBar();
            ExportTab.SetRunningUiState(true);
        });
        Task.Run(() => {
            AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS();
            try {
                work(token);
                if (!string.IsNullOrEmpty(singleOutputPath) &&
                    !string.Equals(LastExportSourcePath, singleOutputPath, StringComparison.Ordinal) &&
                    File.Exists(singleOutputPath)) {
                    try {
                        ExportMetadataPackage classicMeta = ui.Export.StudioJob.BuildExportMetadataPackageForActiveTrack(ui.Media.Binding.GetActiveTrack());
                        ExportMetadataEmbedder.EmbedInPlace(singleOutputPath, classicMeta);
                    } catch (Exception metaEx) {
                        AppLogger.Warn($"Background export metadata embed skipped: {metaEx.Message}");
                    }
                    ExportPublishResult pub = AndroidFileHelper.PublishExportedAudio(host, singleOutputPath, ui.Export.StudioJob.GetSelectedExportDestination());
                    string displayPath = !string.IsNullOrEmpty(pub?.LocalPath) ? pub.LocalPath : singleOutputPath;
                    LastExportSourcePath = singleOutputPath;
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        ShowPublishedExportActions(pub, displayPath);
                    });
                }
            } catch (System.OperationCanceledException) {
                AppLogger.Info("Background render operation cancelled by user.");
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    ExportTab.SetConvertStatus(ui.S["CancelledStatus"], 0);
                });
            } catch (Exception ex) {
                AppLogger.Error("RunBackgroundOperation", ex);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    ExportTab.SetConvertStatus(ex.Message, 0);
                    ui.Shell.Helpers.ShowError(ex.Message);
                });
            } finally {
                if (ReferenceEquals(Interlocked.CompareExchange(ref ui.ShellState.activeCts, null, nextCts), nextCts)) {
                    try { nextCts.Dispose(); } catch { }
                }
                ui.ShellState.isOperationRunning = false;
                Volatile.Write(ref activeOpGate, 0);
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    ExportTab.SetRunningUiState(false);
                });
            }
        });
    }

    public void HideLastExportActionBar() {
        ConverterClassicController classic = ConverterClassic;
        if (classic.LocateExportBtn != null) classic.LocateExportBtn.Visibility = ViewStates.Gone;
        if (classic.ShareExportBtn != null) classic.ShareExportBtn.Visibility = ViewStates.Gone;
        if (classic.PlayExportBtn != null) classic.PlayExportBtn.Visibility = ViewStates.Gone;
        if (classic.LastExportPathText != null) classic.LastExportPathText.Visibility = ViewStates.Gone;
    }

    public void ShowPublishedExportActions(ExportPublishResult publish, string fallbackFilePath) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        ConverterClassicController classic = ConverterClassic;

        LastExportContentUri = publish?.ContentUri;
        ui.ShellState.lastRenderedFilePath = !string.IsNullOrEmpty(publish?.LocalPath) && File.Exists(publish.LocalPath)
            ? publish.LocalPath
            : (!string.IsNullOrEmpty(fallbackFilePath) && File.Exists(fallbackFilePath) ? fallbackFilePath : "");
        LastExportFolderAbsPath = !string.IsNullOrEmpty(publish?.PublicFolderAbsolutePath)
            ? publish.PublicFolderAbsolutePath
            : (!string.IsNullOrEmpty(ui.ShellState.lastRenderedFilePath) ? Path.GetDirectoryName(ui.ShellState.lastRenderedFilePath) ?? "" : "");
        if (!string.IsNullOrEmpty(publish?.PublicDisplayPath)) {
            LastExportPublicDisplayPath = publish.PublicDisplayPath;
        } else {
            string fileName = !string.IsNullOrEmpty(ui.ShellState.lastRenderedFilePath) ? Path.GetFileName(ui.ShellState.lastRenderedFilePath) : "";
            string folderRel = !string.IsNullOrEmpty(publish?.FolderDisplayPath)
                ? publish.FolderDisplayPath
                : (ui.Export.StudioJob.GetSelectedExportDestination() == ExportStorageDestination.DownloadsCavernize ? "Download/Cavernize" : "Music/Cavernize");
            LastExportPublicDisplayPath = !string.IsNullOrEmpty(fileName) ? $"{folderRel}/{fileName}" : folderRel;
        }

        if (classic.LastExportPathText != null) {
            string msg = string.Format(s["ExportSavedToFmt"], LastExportPublicDisplayPath);
            if (publish?.RoutedToDownloadsForContainerCompat == true) {
                msg += $" · {s["ExportCompatDownloadsBadge"]}";
            }
            classic.LastExportPathText.Text = msg;
            classic.LastExportPathText.Visibility = ViewStates.Visible;
        }
        bool hasFileOrUri = !string.IsNullOrEmpty(ui.ShellState.lastRenderedFilePath) || LastExportContentUri != null;
        if (classic.LocateExportBtn != null) classic.LocateExportBtn.Visibility = hasFileOrUri ? ViewStates.Visible : ViewStates.Gone;
        if (classic.ShareExportBtn != null) classic.ShareExportBtn.Visibility = hasFileOrUri ? ViewStates.Visible : ViewStates.Gone;
        if (classic.PlayExportBtn != null) classic.PlayExportBtn.Visibility = hasFileOrUri ? ViewStates.Visible : ViewStates.Gone;
    }

    public void OnLocateExportClicked() {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        string folderRel = LastExportPublicDisplayPath.StartsWith("Download/", StringComparison.OrdinalIgnoreCase)
            ? "Download/Cavernize"
            : "Music/Cavernize";
        bool openedSystemFiles = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) {
            try {
                Android.Net.Uri docUri = Android.Provider.DocumentsContract.BuildDocumentUri(
                    "com.android.externalstorage.documents",
                    $"primary:{folderRel}");
                if (docUri != null) {
                    Intent viewDir = new(Intent.ActionView);
                    viewDir.SetDataAndType(docUri, "vnd.android.document/directory");
                    viewDir.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                    host.StartActivity(viewDir);
                    openedSystemFiles = true;
                }
            } catch (Exception ex) {
                AppLogger.Info($"Locate system folder intent fallback: {ex.Message}");
            }
        }
        if (openedSystemFiles) {
            Toast.MakeText(host, string.Format(s["ExportSavedToFmt"], LastExportPublicDisplayPath), ToastLength.Short).Show();
            return;
        }

        string initDir = !string.IsNullOrEmpty(LastExportFolderAbsPath) && Directory.Exists(LastExportFolderAbsPath)
            ? LastExportFolderAbsPath
            : AndroidFileHelper.GetPublicExportFolderAbsolutePath(
                folderRel.StartsWith("Download/", StringComparison.OrdinalIgnoreCase)
                    ? ExportStorageDestination.DownloadsCavernize
                    : ExportStorageDestination.MusicCavernize);
        Toast.MakeText(host, string.Format(s["ExportSavedToFmt"], LastExportPublicDisplayPath), ToastLength.Long).Show();
        if (!string.IsNullOrEmpty(initDir) && Directory.Exists(initDir)) {
            OneUiFileExplorerDialog.Show(host, new FileExplorerOptions {
                Title = s["LocateExportTitle"],
                Mode = ExplorerPickMode.SingleFile,
                AllowAllFiles = true,
                InitialDirectory = initDir,
                ConfirmLabel = s["OpenPlayer"],
                OnConfirm = paths => {
                    if (paths != null && paths.Count > 0 && File.Exists(paths[0])) {
                        ui.Media.Loader.OpenLocalPathWithFallbackAsync(paths[0], switchToTab: 0);
                    }
                }
            });
        }
    }

    public void OnShareLastExportClicked() {
        MainActivity host = ui.Host;
        if (LastExportContentUri != null) {
            try {
                string mime = !string.IsNullOrEmpty(LastExportPublicDisplayPath)
                    ? AndroidFileHelper.GetMimeType(LastExportPublicDisplayPath)
                    : "audio/*";
                Intent share = new(Intent.ActionSend);
                share.SetType(mime);
                share.PutExtra(Intent.ExtraStream, LastExportContentUri);
                share.AddFlags(ActivityFlags.GrantReadUriPermission);
                host.StartActivity(Intent.CreateChooser(share, ui.S["ShareFile"]));
                return;
            } catch (Exception ex) {
                AppLogger.Warn($"Share ContentUri fallback: {ex.Message}");
            }
        }
        ShareLocalFile(ui.ShellState.lastRenderedFilePath);
    }

    public void OnPlayLastExportClicked() {
        MainActivity host = ui.Host;
        if (!string.IsNullOrEmpty(ui.ShellState.lastRenderedFilePath) && File.Exists(ui.ShellState.lastRenderedFilePath)) {
            ui.Media.Loader.OpenLocalPathWithFallbackAsync(ui.ShellState.lastRenderedFilePath, switchToTab: 0);
            return;
        }
        if (LastExportContentUri != null) {
            ui.Shell.Navigation.SwitchTab(0);
            ui.Media.Loader.LoadUriAsync(LastExportContentUri);
        }
    }

    public void ShareLocalFile(string path) {
        MainActivity host = ui.Host;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
            return;
        }
        Android.Net.Uri uri = AndroidFileHelper.GetShareableUri(host, path);
        if (uri == null) {
            return;
        }
        Intent share = new(Intent.ActionSend);
        share.SetType(path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            ? "text/plain"
            : AndroidFileHelper.GetMimeType(path));
        share.PutExtra(Intent.ExtraStream, uri);
        share.AddFlags(ActivityFlags.GrantReadUriPermission);
        host.StartActivity(Intent.CreateChooser(share, ui.S["ShareFile"]));
    }

    public Action CreateRenderAction(string path, CavernizeTrack target = null) {
        MainActivity host = ui.Host;
        ConversionEnvironment environment = ui.Environment;
        ConverterTrackInfoController trackInfo = ConverterTrackInfo;

        target ??= ui.Media.Binding.GetActiveTrack();
        Codec codec = host.ExportFormat.Codec;
        BitDepth bits = codec == Codec.PCM_Float ? BitDepth.Float32 : ui.Store.Force24Bit ? BitDepth.Int24 : BitDepth.Int16;

        if (target.Codec == Codec.TrueHD) {
            if (codec.IsEnvironmental()) {
                return () => TranscodeDeferredTrueHDTask(target, path, codec, bits, ui.ShellState.activeCts?.Token ?? CancellationToken.None);
            }
            trackInfo.BlockSize = CavernizeOutput.GetBlockSize(host.RenderTarget, environment);
            return () => RenderDeferredTrueHDTask(target, path, codec, bits, ui.ShellState.activeCts?.Token ?? CancellationToken.None);
        }

        if (codec.IsEnvironmental()) {
            return () => {
                EnvironmentWriter transcoder = EnvironmentWriter.Create(path, codec, environment.Listener, target.Length, bits, target.Renderer);
                TranscodeTask(target, transcoder, path, ui.ShellState.activeCts?.Token ?? CancellationToken.None);
            };
        }

        trackInfo.BlockSize = CavernizeOutput.GetBlockSize(host.RenderTarget, environment);
        AudioWriter writer = CavernizeOutput.CreateRenderOutput(host, path, environment, target, codec, bits);
        return () => RenderTask(target, writer, path, ui.ShellState.activeCts?.Token ?? CancellationToken.None);
    }

    public void RenderDeferredTrueHDTask(CavernizeTrack rawTrueHDTarget, string finalName, Codec codec, BitDepth bits, CancellationToken token) {
        MainActivity host = ui.Host;
        ConverterTrackInfoController trackInfo = ConverterTrackInfo;

        using ExternalConverterHandler external = trackInfo.CreateExternalHandler(rawTrueHDTarget, 0, token);
        if (external.Failed) {
            if (external.Error != null) {
                throw external.Error;
            }
            return;
        }

        CavernizeTrack effective = external.IntermediateTrack ?? rawTrueHDTarget;
        ConverterClassic.AttachToListener(effective);
        trackInfo.BlockSize = CavernizeOutput.GetBlockSize(host.RenderTarget, ui.Environment);
        AudioWriter writer = !string.IsNullOrEmpty(finalName)
            ? CavernizeOutput.CreateRenderOutput(host, finalName, ui.Environment, effective, codec, bits)
            : null;
        ExecuteRenderBody(effective, writer, finalName, token);
    }

    public void TranscodeDeferredTrueHDTask(CavernizeTrack rawTrueHDTarget, string path, Codec codec, BitDepth bits, CancellationToken token) {
        int keepFirst = codec == Codec.ADM_BWF || codec == Codec.ADM_BWF_Atmos ? 10 : 0;
        using ExternalConverterHandler external = ConverterTrackInfo.CreateExternalHandler(rawTrueHDTarget, keepFirst, token);
        if (external.Failed) {
            if (external.Error != null) {
                throw external.Error;
            }
            return;
        }

        CavernizeTrack effective = external.IntermediateTrack ?? rawTrueHDTarget;
        ConverterClassic.AttachToListener(effective);
        EnvironmentWriter transcoder = EnvironmentWriter.Create(path, codec, ui.Environment.Listener, effective.Length, bits, effective.Renderer);
        ExecuteTranscodeBody(effective, transcoder, path, token);
    }

    public void RenderTask(CavernizeTrack target, AudioWriter writer, string finalName, CancellationToken token) {
        using ExternalConverterHandler external = ConverterTrackInfo.CreateExternalHandler(target, 0, token);
        if (external.Failed) {
            writer?.Dispose();
            if (external.Error != null) {
                throw external.Error;
            }
            return;
        }
        if (!external.ExternalConverterNeeded && target != ui.Media.Binding.GetActiveTrack()) {
            ConverterClassic.AttachToListener(target);
        }
        ExecuteRenderBody(target, writer, finalName, token);
    }

    public void ExecuteRenderBody(CavernizeTrack target, AudioWriter writer, string finalName, CancellationToken token) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        ui.RunOnUiThreadSafe(() => {
            if (!ui.IsUiAlive) return;
            ExportTab.SetConvertStatus(s["Starting"], 0);
        });
        RenderStats stats = ConverterTrackInfo.WriteRender(target, writer, host.RenderTarget, token);
        ui.ShellState.report.Generate(stats);

        if (writer is RIFFWaveWriter && !string.IsNullOrEmpty(finalName) && !finalName.EndsWith(ConverterTrackInfoController.WaveExtension, StringComparison.OrdinalIgnoreCase)) {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(s["FinalizingFormat"], 0.96);
            });
            string exportedAudio = Path.ChangeExtension(finalName, ConverterTrackInfoController.WaveExtension);
            string ffCodec = host.ExportFormat.Codec == Codec.PCM_LE && ui.Store.Force24Bit ? "pcm_s24le" : host.ExportFormat.FFName;
            MergeToContainer merger = new(host.LoadedFile.Path, exportedAudio, ffCodec);
            merger.AddArguments(ui.RenderingSettings.MergeArguments);
            merger.SetTrackName(string.Format(s["RenderedTrackNameFmt"], host.RenderTarget.Name));
            if (writer.ChannelCount > 8) {
                merger.Allow8PlusChannels();
            }
            merger.MakeSafe(finalName);
            if (!merger.Merge(ui.Ffmpeg, finalName)) {
                string reason = string.IsNullOrWhiteSpace(merger.LastError) ? s["RenderMergeUnknownError"] : merger.LastError;
                AppLogger.Error($"RenderTask merge failed for '{finalName}': {reason}");
                throw new IOException(string.Format(s["FFmpegMergeFailedFmt"], reason));
            }
        }

        if (!string.IsNullOrEmpty(finalName) && File.Exists(finalName)) {
            try {
                ExportMetadataPackage classicMeta = ui.Export.StudioJob.BuildExportMetadataPackageForActiveTrack(target);
                ExportMetadataEmbedder.EmbedInPlace(finalName, classicMeta);
            } catch (Exception metaEx) {
                AppLogger.Warn($"Classic export metadata embed skipped: {metaEx.Message}");
            }
            ExportPublishResult pub = AndroidFileHelper.PublishExportedAudio(host, finalName, ui.Export.StudioJob.GetSelectedExportDestination());
            string displayPath = !string.IsNullOrEmpty(pub?.LocalPath) ? pub.LocalPath : finalName;
            LastExportSourcePath = finalName;
            AppLogger.Info($"Render finished successfully: '{displayPath}'");
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(string.Format(s["ExportDone"], Path.GetFileName(displayPath)), 1);
                ShowPublishedExportActions(pub, displayPath);
            });
        } else {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                ExportTab.SetConvertStatus(s["ReportDone"], 1);
            });
        }
    }

    public void TranscodeTask(CavernizeTrack target, EnvironmentWriter writer, string finalName, CancellationToken token) {
        if (writer is DolbyAtmosBWFWriter bwfWriter) {
            bwfWriter.ExtendWithMuteTarget();
        }
        using ExternalConverterHandler external = ConverterTrackInfo.CreateExternalHandler(target, writer is DolbyAtmosBWFWriter ? 10 : 0, token);
        if (external.Failed) {
            writer.Dispose();
            if (external.Error != null) {
                throw external.Error;
            }
            return;
        }
        ExecuteTranscodeBody(target, writer, finalName, token);
    }

    public void ExecuteTranscodeBody(CavernizeTrack target, EnvironmentWriter writer, string finalName, CancellationToken token) {
        AndroidStrings s = ui.S;
        ui.RunOnUiThreadSafe(() => {
            if (!ui.IsUiAlive) return;
            ExportTab.SetConvertStatus(s["Starting"], 0);
        });
        RenderStats stats = writer is BroadcastWaveFormatWriter bwf
            ? ConverterTrackInfo.WriteTranscodeBwf(target, bwf, token)
            : ConverterTrackInfo.WriteTranscodeGeneric(target, writer, token);
        ui.ShellState.report.Generate(stats);
        string doneLabel = !string.IsNullOrEmpty(finalName)
            ? string.Format(s["ExportDone"], finalName)
            : s["ReportDone"];
        ui.RunOnUiThreadSafe(() => {
            if (!ui.IsUiAlive) return;
            ExportTab.SetConvertStatus(doneLabel, 1f);
        });
    }
}
