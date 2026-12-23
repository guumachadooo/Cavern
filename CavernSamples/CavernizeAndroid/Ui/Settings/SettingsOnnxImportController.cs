using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Handles ONNX runtime capability checks, catalog model tile rendering and downloads,
/// custom ONNX model import/slot assignment, and model download fallback/link dialogs.
/// </summary>
public sealed class SettingsOnnxImportController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsOnnxImportController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsOnnxImportController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsNeuralCacheController CacheCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(ui));

    internal void RenderModelsModalSnapshot(
        SettingsNeuralModalsController.NeuralModelsModalSession session,
        SettingsNeuralModalsController.NeuralModelsModalSnapshot snap,
        NeuralAudioConfig cfg,
        bool manualMode,
        bool keepScroll) {
        ScrollView hostScroll = session.Content.Parent?.Parent as ScrollView;
        int savedScrollY = keepScroll && hostScroll != null ? hostScroll.ScrollY : 0;

        session.SummaryTv.Text = string.Format(S["NeuralModelsCacheSummary"], snap.TotalOnnxBytes / (1024.0 * 1024.0), snap.InstalledCount);
        session.TrackCacheTv.Text = string.Format(S["NeuralTrackCacheSummary"], snap.TrackCacheStats.EntryCount, snap.TrackCacheStats.TotalBytes / (1024.0 * 1024.0), store.NeuralTrackCacheMaxMb);
        if (session.PlanTv != null) session.PlanTv.Text = string.Format(S["NeuralPlanPreviewFmt"], snap.PlanSummary);

        session.ModelsContainer.RemoveAllViews();
        (string GroupTitleKey, NeuralModelTask[] Tasks)[] modelGroups = [
            ("NeuralGroupMultiStem", [NeuralModelTask.StemSeparation6, NeuralModelTask.StemSeparation4]),
            ("NeuralGroupVocals", [NeuralModelTask.VocalSeparation]),
            ("NeuralGroupKaraoke", [NeuralModelTask.KaraokeLeadBacking]),
            ("NeuralGroupDereverb", [NeuralModelTask.Dereverb]),
            ("NeuralGroupDebleed", [NeuralModelTask.DebleedDenoise]),
            ("NeuralGroupRestore", [NeuralModelTask.CodecRestoreApollo, NeuralModelTask.BandwidthExtension])
        ];

        for (int gIdx = 0; gIdx < modelGroups.Length; gIdx++) {
            var grp = modelGroups[gIdx];
            List<NeuralModelCatalogEntry> groupEntries = snap.AllModels.Where(m => Array.IndexOf(grp.Tasks, m.Task) >= 0).ToList();
            if (groupEntries.Count == 0) continue;

            int activeInGroup = 0;
            foreach (NeuralModelCatalogEntry ge in groupEntries) {
                if (!snap.InstalledModelIds.Contains(ge.Id)) continue;
                bool chosen = manualMode
                    ? cfg.GetModelsForTask(ge.Task).Any(id => string.Equals(id, ge.Id, StringComparison.OrdinalIgnoreCase))
                    : snap.AutoSelectedIds.Contains(ge.Id);
                if (chosen) activeInGroup++;
            }

            LinearLayout grpHeader = ui.Shell.Helpers.HRow();
            grpHeader.SetPadding(ui.Shell.Helpers.Dp(2), gIdx == 0 ? ui.Shell.Helpers.Dp(2) : ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(5));
            TextView grpTitle = ui.Shell.Helpers.Label(S[grp.GroupTitleKey], 12.2f, OneUiTheme.TextPrimary);
            grpTitle.SetTypeface(null, TypefaceStyle.Bold);
            grpHeader.AddView(grpTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            string countBadge = activeInGroup > 0 ? string.Format(S["NeuralGroupActiveCountFmt"], activeInGroup) : S["NeuralGroupNoneActive"];
            grpHeader.AddView(ui.Shell.Helpers.Label(countBadge, 11f, activeInGroup > 0 ? OneUiTheme.FunctionalGreen : OneUiTheme.TextSub));
            session.ModelsContainer.AddView(grpHeader);

            foreach (NeuralModelCatalogEntry entry in groupEntries) {
                session.ModelsContainer.AddView(BuildCatalogModelTile(session, snap, cfg, manualMode, entry), SettingsNeuralModalsController.MatchWrapLp(Host, bottomDp: 8));
            }
        }

        if (keepScroll && hostScroll != null) {
            hostScroll.Post(() => {
                if (ui.IsUiAlive && !session.ModalClosed) hostScroll.ScrollTo(0, savedScrollY);
            });
        }
    }

    LinearLayout BuildCatalogModelTile(
        SettingsNeuralModalsController.NeuralModelsModalSession session,
        SettingsNeuralModalsController.NeuralModelsModalSnapshot snap,
        NeuralAudioConfig cfg,
        bool manualMode,
        NeuralModelCatalogEntry localEntry) {
        bool isInst = snap.InstalledModelIds.Contains(localEntry.Id);
        bool inTaskSlot = cfg.GetModelsForTask(localEntry.Task).Any(id => string.Equals(id, localEntry.Id, StringComparison.OrdinalIgnoreCase));
        bool isAutoChosen = !manualMode && isInst && snap.AutoSelectedIds.Contains(localEntry.Id);

        LinearLayout tile = new(ui.Activity) { Orientation = Orientation.Vertical };
        tile.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 18f);
        tile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

        string originTag = localEntry.IsCustomImported ? S["NeuralModelCustomTag"] : localEntry.License;
        TextView titleTv = ui.Shell.Helpers.Label($"{localEntry.DisplayName} ({localEntry.ApproxSizeMb:0.0} MB · {originTag})", 12.5f, ColText);
        titleTv.SetTypeface(null, TypefaceStyle.Bold);
        titleTv.SetSingleLine(true);
        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        tile.AddView(titleTv);

        string stemsTag = localEntry.OutputStemNames != null && localEntry.OutputStemNames.Length > 0
            ? string.Join(", ", localEntry.OutputStemNames) : localEntry.Task.ToString();
        string statusHint = isInst
            ? S["NeuralModelInstalledTag"]
            : (localEntry.RequiresManualOnnxImport ? S["NeuralModelManualImportHint"] : localEntry.SourceRepository);
        TextView subTv = ui.Shell.Helpers.Label($"{stemsTag} [{statusHint}]", 11.5f, isInst ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
        subTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(8));
        tile.AddView(subTv);

        List<Button> actionButtons = [];
        if (!isInst && !string.IsNullOrWhiteSpace(localEntry.DownloadUrl)) {
            actionButtons.Add(ui.Shell.Helpers.PrimaryButton(S["NeuralModelDownloadBtn"], () => StartCatalogModelDownload(session, localEntry)));
        } else if (isInst) {
            if (manualMode) {
                actionButtons.Add(ui.Shell.Helpers.PillButton(inTaskSlot ? S["NeuralModelEnsembleInTag"] : S["NeuralModelEnsembleAddBtn"], () => {
                    AssignActiveModelSlot(localEntry, toggleEnsemble: true);
                    CacheCtrl?.ApplyAndRefreshNeuralAudio();
                    session.RefreshModalInPlace(true);
                }, active: inTaskSlot));
            } else {
                Button autoBadgeBtn = ui.Shell.Helpers.PillButton(
                    isAutoChosen ? S["NeuralModelAutoActiveTag"] : S["NeuralModelAutoLockedTag"],
                    () => ui.Shell.Explorer.ShowToast(S["NeuralOrchestrationAutoLockedHint"]), active: isAutoChosen);
                autoBadgeBtn.Alpha = isAutoChosen ? 0.92f : 0.62f;
                actionButtons.Add(autoBadgeBtn);
            }

            actionButtons.Add(ui.Shell.Helpers.PillButton(S["NeuralModelDeleteBtn"], () => {
                ui.Shell.Helpers.ConfirmDestructiveAction(
                    S["ConfirmDeleteTitle"],
                    string.Format(S["ConfirmDeleteModelMsgFmt"], localEntry.DisplayName),
                    () => {
                        Context delCtx = ui.AppContext;
                        CacheCtrl?.RunNeuralDiskMutation(
                            () => OnnxRuntimeInstallerService.DeleteModel(delCtx, localEntry.Id),
                            onBeforeRefresh: () => { if (inTaskSlot) store.ToggleNeuralTaskModelId(localEntry.Task, localEntry.Id); },
                            onAfterRefresh: () => { if (!session.ModalClosed) session.RefreshModalInPlace(true); });
                    });
            }));
        }

        if (!localEntry.IsCustomImported) {
            actionButtons.Add(ui.Shell.Helpers.PillButton(S["NeuralModelImportBtn"], () => {
                ui.ShellState.pendingStandaloneCustomOnnxImport = false;
                ui.ShellState.pendingOnnxImportModelId = localEntry.Id;
                ui.ShellState.pendingCustomOnnxTask = localEntry.Task;
                session.Dialog?.Dismiss();
                ui.Shell.Explorer.OpenFileWithExplorerForExtensions(S["NeuralModelImportBtn"], [".onnx"], ImportCustomOnnxModelFromPath, CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadOnnxModel);
            }));
            if (!string.IsNullOrWhiteSpace(localEntry.DownloadUrl)) {
                actionButtons.Add(ui.Shell.Helpers.PillButton(S["NeuralModelOpenLinkBtn"], () => OpenModelUrlInBrowser(localEntry.DownloadUrl)));
            }
        }

        // 2-row flex layout so 3-4 action pills never clip horizontally
        for (int idx = 0; idx < actionButtons.Count; idx += 2) {
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.BaselineAligned = false;
            row.SetGravity(GravityFlags.CenterVertical);
            Button first = actionButtons[idx];
            SettingsNeuralModalsController.StyleModalBtn(Host, first, 11.6f, 10, 8);
            bool hasSecond = idx + 1 < actionButtons.Count;
            row.AddView(first, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = hasSecond ? ui.Shell.Helpers.Dp(6) : 0 });
            if (hasSecond) {
                Button second = actionButtons[idx + 1];
                SettingsNeuralModalsController.StyleModalBtn(Host, second, 11.6f, 10, 8);
                row.AddView(second, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            }
            tile.AddView(row, SettingsNeuralModalsController.MatchWrapLp(Host, topDp: idx > 0 ? 6 : 0));
        }

        return tile;
    }

    void StartCatalogModelDownload(SettingsNeuralModalsController.NeuralModelsModalSession session, NeuralModelCatalogEntry localEntry) {
        if (session.DownloadInFlight) { ui.Shell.Explorer.ShowToast(S["NeuralModelDownloadInProgressToast"]); return; }
        session.DownloadInFlight = true;
        session.ActiveDownloadCts?.Dispose();
        session.ActiveDownloadCts = new CancellationTokenSource();
        CancellationToken dlToken = session.ActiveDownloadCts.Token;
        Context dlCtx = ui.AppContext;
        session.ModalProg.Progress = 0;
        session.ModalProg.Visibility = ViewStates.Visible;
        session.ModalStatusTv.Text = $"{localEntry.DisplayName}...";
        session.ModalStatusTv.Visibility = ViewStates.Visible;
        if (session.CancelDlBtn != null) session.CancelDlBtn.Visibility = ViewStates.Visible;

        void EndDownloadUi(bool hideStatus) {
            session.DownloadInFlight = false;
            if (!ui.IsUiAlive || session.ModalClosed) return;
            session.ModalProg.Visibility = ViewStates.Gone;
            if (hideStatus) session.ModalStatusTv.Visibility = ViewStates.Gone;
            if (session.CancelDlBtn != null) session.CancelDlBtn.Visibility = ViewStates.Gone;
        }

        _ = Task.Run(async () => {
            try {
                await OnnxRuntimeInstallerService.DownloadModelAsync(dlCtx, localEntry, (frac, msg) => ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || session.ModalClosed) return;
                    session.ModalProg.Progress = Math.Clamp((int)Math.Round(frac * 1000.0), 0, 1000);
                    session.ModalStatusTv.Text = msg;
                }), dlToken);
                ui.RunOnUiThreadSafe(() => {
                    EndDownloadUi(hideStatus: true);
                    if (!ui.IsUiAlive) return;
                    CacheCtrl?.SyncNeuralRuntimeDiagnostics();
                    CacheCtrl?.RefreshNeuralAudioUi();
                    if (!session.ModalClosed) session.RefreshModalInPlace(true);
                });
            } catch (OperationCanceledException) {
                ui.RunOnUiThreadSafe(() => EndDownloadUi(hideStatus: true));
            } catch (Exception ex) {
                ui.RunOnUiThreadSafe(() => {
                    EndDownloadUi(hideStatus: false);
                    if (!ui.IsUiAlive) return;
                    session.ModalStatusTv.Text = ex.Message;
                    if (!session.ModalClosed) {
                        ShowModelDownloadErrorDialog(localEntry, ex.Message, onOpenImport: () => {
                            ui.ShellState.pendingStandaloneCustomOnnxImport = false;
                            ui.ShellState.pendingOnnxImportModelId = localEntry.Id;
                            ui.ShellState.pendingCustomOnnxTask = localEntry.Task;
                            session.Dialog?.Dismiss();
                            ui.Shell.Explorer.OpenFileWithExplorerForExtensions(S["NeuralModelImportBtn"], [".onnx"], ImportCustomOnnxModelFromPath, CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadOnnxModel);
                        });
                    }
                });
            }
        });
    }

    public async Task CheckOnnxRuntimeUpdateAsync(bool silent) {
        Context appCtx = ui.AppContext;
        try {
            bool preferQnn = store.NeuralProviderIndex == (int)NeuralExecutionProvider.QnnHtp ||
                             store.NeuralProviderIndex == (int)NeuralExecutionProvider.Auto;
            OnnxRuntimeStatusResult status = await Task.Run(() =>
                OnnxRuntimeInstallerService.CheckStatusAsync(appCtx, store, preferQnn));
            if (status.IsInstalled && ui.NeuralRuntime != null) {
                await ui.NeuralRuntime.ProbeCapabilitiesAsync();
            }
            ui.ShellState.latestOnnxStatus = status;
            if (!ui.IsUiAlive) {
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) return;
                CacheCtrl?.SyncNeuralRuntimeDiagnostics();
                CacheCtrl?.RefreshNeuralAudioUi();
                if (!silent) {
                    if (status.IsInstalled) {
                        ui.Shell.Explorer.ShowToast(string.Format(S["NeuralRuntimeUpToDate"], string.IsNullOrEmpty(status.InstalledVersion) ? "local" : "v" + status.InstalledVersion));
                    } else {
                        ui.Shell.Explorer.ShowToast(S["NeuralRuntimeNotInstalled"]);
                    }
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn($"ONNX Runtime check failed: {ex.Message}");
            if (!silent && ui.IsUiAlive) {
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    ui.Shell.Helpers.ShowError(ex.Message);
                });
            }
        }
    }

    public void AssignActiveModelSlot(NeuralModelCatalogEntry entry, bool toggleEnsemble = false) {
        if (entry == null) return;
        if (toggleEnsemble) {
            // Cleanly toggle membership without chain-locking back to a removed primary model ID
            store.ToggleNeuralTaskModelId(entry.Task, entry.Id);
            return;
        }
        store.SetNeuralTaskModelIds(entry.Task, [entry.Id]);
        store.SyncPrimarySlotFromTaskSlots(entry.Task);
    }

    public void OpenModelUrlInBrowser(string url) {
        if (string.IsNullOrWhiteSpace(url)) return;
        try {
            Host.StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(url.Trim())));
        } catch (Exception ex) {
            ui.Shell.Helpers.ShowError(ex.Message);
        }
    }

    public void CopyModelUrlToClipboard(string url) {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (Host.GetSystemService(Context.ClipboardService) is ClipboardManager cm) {
            cm.PrimaryClip = ClipData.NewPlainText("ONNX Model URL", url.Trim());
            ui.Shell.Explorer.ShowToast(S["NeuralModelLinkCopiedToast"]);
        }
    }

    public void ShowModelDownloadErrorDialog(NeuralModelCatalogEntry entry, string errorDetail, Action onOpenImport) {
        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        TextView detailTv = ui.Shell.Helpers.Label(errorDetail ?? "", 12.5f, OneUiTheme.TextSecondary);
        detailTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        body.AddView(detailTv);

        string url = entry?.DownloadUrl ?? "";
        if (!string.IsNullOrWhiteSpace(url)) {
            TextView urlBox = new(ui.Activity) { Text = url, TextSize = 11.5f };
            urlBox.SetTextColor(OneUiTheme.PrimaryHigh);
            urlBox.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
            urlBox.SetTextIsSelectable(true);
            urlBox.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 14f);
            urlBox.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
            body.AddView(urlBox, SettingsNeuralModalsController.MatchWrapLp(Host, bottomDp: 10));

            LinearLayout linkRow = ui.Shell.Helpers.HRow();
            linkRow.BaselineAligned = false;
            linkRow.SetGravity(GravityFlags.CenterVertical);
            Button openBtn = ui.Shell.Helpers.PrimaryButton(S["NeuralModelOpenLinkBtn"], () => OpenModelUrlInBrowser(url));
            Button copyBtn = ui.Shell.Helpers.PillButton(S["NeuralModelCopyLinkBtn"], () => CopyModelUrlToClipboard(url));
            SettingsNeuralModalsController.StyleModalBtn(Host, openBtn, 12f);
            SettingsNeuralModalsController.StyleModalBtn(Host, copyBtn, 12f);
            linkRow.AddView(openBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
            linkRow.AddView(copyBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            body.AddView(linkRow, SettingsNeuralModalsController.MatchWrapLp(Host));
        }

        OneUiModalDialog.Show(
            ui.Activity, S["NeuralModelDownloadFailedTitle"], customContent: body,
            icon: OneUiIconType.Info, iconBadgeColor: OneUiTheme.FunctionalAmber,
            positiveText: S["NeuralModelImportBtn"], onPositive: onOpenImport, negativeText: S["CloseBtn"]);
    }

    public void ShowImportCustomOnnxDialog() {
        LinearLayout body = new(ui.Activity) { Orientation = Orientation.Vertical };
        NeuralModelTask[] taskOptions = [
            NeuralModelTask.StemSeparation4, NeuralModelTask.StemSeparation6,
            NeuralModelTask.VocalSeparation, NeuralModelTask.KaraokeLeadBacking,
            NeuralModelTask.Dereverb, NeuralModelTask.DebleedDenoise,
            NeuralModelTask.CodecRestoreApollo, NeuralModelTask.BandwidthExtension
        ];
        string[] taskLabels = [
            S["NeuralTaskStem4"], S["NeuralTaskStem6"], S["NeuralTaskVocal"], S["NeuralTaskKaraoke"],
            S["NeuralTaskDereverb"], S["NeuralTaskDebleed"], S["NeuralTaskRestore"], S["NeuralTaskBwe"]
        ];
        int selectedIdx = Math.Max(0, Array.IndexOf(taskOptions, ui.ShellState.pendingCustomOnnxTask));

        OneUiInlineSelector taskSelector = new(ui.Activity, S["NeuralImportTaskTitle"]);
        taskSelector.SetItems(taskLabels, selectedIdx);
        taskSelector.SelectionChanged += pos => {
            if (pos >= 0 && pos < taskOptions.Length) ui.ShellState.pendingCustomOnnxTask = taskOptions[pos];
        };
        body.AddView(taskSelector, SettingsNeuralModalsController.MatchWrapLp(Host));

        OneUiModalDialog.Show(
            ui.Activity, S["NeuralImportStandaloneBtn"], customContent: body,
            icon: OneUiIconType.Folder, iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["NeuralModelImportBtn"],
            onPositive: () => {
                ui.ShellState.pendingStandaloneCustomOnnxImport = true;
                ui.ShellState.pendingOnnxImportModelId = "";
                ui.Shell.Explorer.OpenFileWithExplorerForExtensions(S["NeuralImportStandaloneBtn"], [".onnx"], ImportCustomOnnxModelFromPath, CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadOnnxModel);
            },
            negativeText: S["CancelBtn"]);
    }

    public void ImportCustomOnnxModelFromPath(string path) {
        if (string.IsNullOrEmpty(path)) return;
        bool isStandalone = ui.ShellState.pendingStandaloneCustomOnnxImport;
        string slotId = isStandalone
            ? ""
            : (string.IsNullOrEmpty(ui.ShellState.pendingOnnxImportModelId) ? store?.ActiveStemModelId : ui.ShellState.pendingOnnxImportModelId);
        NeuralModelTask customTask = ui.ShellState.pendingCustomOnnxTask;
        ui.ShellState.pendingStandaloneCustomOnnxImport = false;
        Context appCtx = ui.AppContext;

        _ = Task.Run(() => {
            try {
                NeuralModelCatalogEntry imported = OnnxRuntimeInstallerService.ImportCustomOnnxModel(
                    appCtx, path, slotId, customTask: customTask);
                if (!ui.IsUiAlive) return;
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    AssignActiveModelSlot(imported, toggleEnsemble: false);
                    CacheCtrl?.ApplyAndRefreshNeuralAudio();
                    ui.Shell.Explorer.ShowToast(string.Format(S["NeuralModelImportedToast"], imported?.DisplayName ?? Path.GetFileNameWithoutExtension(path)));
                });
            } catch (Exception ex) {
                if (!ui.IsUiAlive) return;
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) return;
                    ui.Shell.Helpers.ShowError(ex.Message);
                });
            }
        });
    }
}
