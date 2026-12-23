using System.Globalization;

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

namespace CavernizeAndroid.Ui.Settings;

/// <summary>
/// Manages Neural catalog/ensemble models modal, track cache browser modal,
/// MVSEP Cloud configuration modal, and LGSR attribution modal in Settings.
/// </summary>
public sealed class SettingsNeuralModalsController {
    internal sealed record NeuralModelsModalSnapshot(
        int InstalledCount,
        long TotalOnnxBytes,
        NeuralTrackCacheStats TrackCacheStats,
        string PlanSummary,
        HashSet<string> AutoSelectedIds,
        List<NeuralModelCatalogEntry> AllModels,
        HashSet<string> InstalledModelIds);

    internal sealed class NeuralModelsModalSession {
        public Android.App.Dialog Dialog;
        public bool ModalClosed;
        public bool DownloadInFlight;
        public CancellationTokenSource ActiveDownloadCts;
        public LinearLayout Content, ModelsContainer;
        public TextView SummaryTv, TrackCacheTv, PlanTv, ModalStatusTv;
        public ProgressBar ModalProg;
        public Button CancelDlBtn;
        public Action<bool> RefreshModalInPlace;
    }

    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="SettingsNeuralModalsController"/> bound to <paramref name="ui"/>.</summary>
    public SettingsNeuralModalsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AppSettingsStore store => ui.Store;
    AndroidStrings S => ui.S;
    Color ColText => ui.ColText;

    SettingsNeuralCacheController CacheCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(ui));

    SettingsOnnxImportController ImportCtrl =>
        ui.Controllers.GetOrCreate(() => new SettingsOnnxImportController(ui));

    internal static LinearLayout.LayoutParams MatchWrapLp(MainActivity host, int bottomDp = 0, int topDp = 0) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = bottomDp > 0 ? host.Ui.Shell.Helpers.Dp(bottomDp) : 0,
            TopMargin = topDp > 0 ? host.Ui.Shell.Helpers.Dp(topDp) : 0
        };

    internal static void StyleModalBtn(MainActivity host, Button btn, float sizeSp = 11.6f, int hPadDp = 0, int vPadDp = 0) {
        btn.TextSize = sizeSp;
        btn.SetSingleLine(true);
        btn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        if (hPadDp > 0 || vPadDp > 0) btn.SetPadding(host.Ui.Shell.Helpers.Dp(hPadDp), host.Ui.Shell.Helpers.Dp(vPadDp), host.Ui.Shell.Helpers.Dp(hPadDp), host.Ui.Shell.Helpers.Dp(vPadDp));
    }

    public void ShowNeuralModelsModal() {
        NeuralModelsModalSession session = new();
        int modalRefreshGen = 0;
        session.Content = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };

        session.SummaryTv = ui.Shell.Helpers.Label("", 12f, OneUiTheme.IconSystemInfo);
        session.SummaryTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
        session.Content.AddView(session.SummaryTv);

        session.TrackCacheTv = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        session.TrackCacheTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
        session.Content.AddView(session.TrackCacheTv);

        OneUiInlineSelector modalCacheCapSelector = new(ui.Activity, S["NeuralTrackCacheCapTitle"]);
        modalCacheCapSelector.SetItems(["256 MB", "512 MB", "1024 MB", "2048 MB", "4096 MB"], SettingsNeuralCacheController.ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb));
        session.Content.AddView(modalCacheCapSelector, MatchWrapLp(Host, bottomDp: 8));

        OneUiInlineSelector modalOrchSelector = new(ui.Activity, S["NeuralOrchestrationTitle"]);
        modalOrchSelector.SetItems([S["NeuralOrchestrationAuto"], S["NeuralOrchestrationManual"]], Math.Clamp(store.NeuralOrchestrationModeIndex, 0, 1));
        session.Content.AddView(modalOrchSelector, MatchWrapLp(Host, bottomDp: 6));

        TextView orchHintTv = ui.Shell.Helpers.Label("", 11.4f, OneUiTheme.TextSecondary);
        orchHintTv.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
        orchHintTv.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        session.Content.AddView(orchHintTv, MatchWrapLp(Host, bottomDp: 8));

        if (ui.NeuralOrchestrator != null) {
            session.PlanTv = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.Primary);
            session.PlanTv.SetSingleLine(true);
            session.PlanTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            session.PlanTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
            session.Content.AddView(session.PlanTv);
        }

        Button importStandaloneBtn = ui.Shell.Helpers.PrimaryButton(S["NeuralImportStandaloneBtn"], () => {
            session.Dialog?.Dismiss();
            ImportCtrl?.ShowImportCustomOnnxDialog();
        });
        session.Content.AddView(importStandaloneBtn, MatchWrapLp(Host, bottomDp: 8));

        session.ModalProg = new ProgressBar(ui.Activity, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000, Progress = 0, Visibility = ViewStates.Gone
        };
        OneUiTheme.StyleProgressBar(ui.Activity, session.ModalProg);
        session.Content.AddView(session.ModalProg, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ui.Shell.Helpers.Dp(12)) { BottomMargin = ui.Shell.Helpers.Dp(8) });

        session.ModalStatusTv = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);
        session.ModalStatusTv.Visibility = ViewStates.Gone;
        session.Content.AddView(session.ModalStatusTv, MatchWrapLp(Host, bottomDp: 6));

        session.CancelDlBtn = ui.Shell.Helpers.PillButton(S["NeuralModelCancelDownloadBtn"], () => {
            try { session.ActiveDownloadCts?.Cancel(); } catch { }
            if (session.CancelDlBtn != null) session.CancelDlBtn.Visibility = ViewStates.Gone;
        });
        session.CancelDlBtn.Visibility = ViewStates.Gone;
        session.Content.AddView(session.CancelDlBtn, MatchWrapLp(Host, bottomDp: 8));

        session.ModelsContainer = new LinearLayout(ui.Activity) { Orientation = Orientation.Vertical };
        session.Content.AddView(session.ModelsContainer, MatchWrapLp(Host));

        void RefreshModalInPlace(bool preserveScroll = true) {
            if (!ui.IsUiAlive || session.ModalClosed || store == null) return;
            NeuralAudioConfig currentCfg = store.BuildNeuralAudioConfig();
            bool isManualEnsemble = currentCfg.OrchestrationMode == NeuralOrchestrationMode.Manual;
            if (modalOrchSelector.SelectedIndex != store.NeuralOrchestrationModeIndex) {
                modalOrchSelector.SetSelection(Math.Clamp(store.NeuralOrchestrationModeIndex, 0, 1), notify: false);
            }
            orchHintTv.Text = isManualEnsemble ? S["NeuralEnsembleCustomHint"] : S["NeuralOrchestrationAutoLockedHint"];
            orchHintTv.SetTextColor(isManualEnsemble ? OneUiTheme.PrimaryHigh : OneUiTheme.TextSecondary);

            int capIdx = SettingsNeuralCacheController.ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb);
            if (modalCacheCapSelector.SelectedIndex != capIdx) modalCacheCapSelector.SetSelection(capIdx, notify: false);
            if (CacheCtrl is { hasCachedNeuralDiskSnapshot: true } cacheSnap) {
                session.SummaryTv.Text = string.Format(S["NeuralModelsCacheSummary"], cacheSnap.cachedNeuralModelsAndRuntimeBytes / (1024.0 * 1024.0), cacheSnap.cachedNeuralModelCount);
                session.TrackCacheTv.Text = string.Format(S["NeuralTrackCacheSummary"], cacheSnap.cachedNeuralTrackStats.EntryCount, cacheSnap.cachedNeuralTrackStats.TotalBytes / (1024.0 * 1024.0), store.NeuralTrackCacheMaxMb);
            }

            int seq = Interlocked.Increment(ref modalRefreshGen);
            Context appCtx = ui.AppContext;
            _ = Task.Run(() => {
                List<string> installedIds = OnnxRuntimeInstallerService.GetInstalledModelIds(appCtx);
                HashSet<string> installedSet = new(installedIds, StringComparer.OrdinalIgnoreCase);
                long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
                NeuralTrackCacheStats trackStats = ui.NeuralTrackCache?.GetStats() ?? default;
                List<NeuralModelCatalogEntry> allModels = OnnxRuntimeInstallerService.GetAllRegisteredModels(appCtx);
                string planSummary = "";
                HashSet<string> autoSelectedIds = new(StringComparer.OrdinalIgnoreCase);
                if (ui.NeuralOrchestrator != null) {
                    planSummary = ui.NeuralOrchestrator.BuildPlan(NeuralPipelineGoal.StemSeparation, currentCfg).Summary;
                    if (!isManualEnsemble) {
                        NeuralPipelineGoal[] previewGoals = [
                            NeuralPipelineGoal.StemSeparation, NeuralPipelineGoal.SpatialKaraoke,
                            NeuralPipelineGoal.VocalMixDna, NeuralPipelineGoal.LosslessResidualRestore
                        ];
                        foreach (NeuralPipelineGoal g in previewGoals) {
                            foreach (NeuralExecutionStep st in ui.NeuralOrchestrator.BuildPlan(g, currentCfg).Steps) {
                                foreach (NeuralModelCatalogEntry m in st.Models) autoSelectedIds.Add(m.Id);
                            }
                        }
                    }
                }
                NeuralModelsModalSnapshot snap = new(installedIds.Count, totalBytes, trackStats, planSummary, autoSelectedIds, allModels, installedSet);
                if (!ui.IsUiAlive || session.ModalClosed || Volatile.Read(ref modalRefreshGen) != seq) return;
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || session.ModalClosed || Volatile.Read(ref modalRefreshGen) != seq || store == null) return;
                    ImportCtrl?.RenderModelsModalSnapshot(session, snap, currentCfg, isManualEnsemble, preserveScroll);
                });
            });
        }
        session.RefreshModalInPlace = RefreshModalInPlace;

        modalCacheCapSelector.SelectionChanged += pos => {
            int mb = CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb[Math.Clamp(pos, 0, CavernizeAndroid.Ui.SettingsPresetConstants.NeuralTrackCachePresetsMb.Length - 1)];
            CacheCtrl?.ApplyNeuralTrackCacheMaxMb(mb, () => { if (!session.ModalClosed && ui.IsUiAlive) RefreshModalInPlace(); });
        };

        modalOrchSelector.SelectionChanged += pos => {
            store.NeuralOrchestrationModeIndex = pos;
            CacheCtrl?.ApplyAndRefreshNeuralAudio();
            RefreshModalInPlace();
        };

        RefreshModalInPlace(preserveScroll: false);

        LinearLayout trackCacheBtnRow = ui.Shell.Helpers.HRow();
        Button browseTracksBtn = ui.Shell.Helpers.PillButton(S["NeuralCacheBrowserBtn"], () => {
            session.Dialog?.Dismiss();
            ShowNeuralTrackCacheBrowserModal();
        });
        Button clearTracksBtn = ui.Shell.Helpers.PillButton(S["NeuralClearTrackCacheBtn"], () => {
            ui.Shell.Helpers.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearAllTracksMsg"],
                () => CacheCtrl?.RunNeuralDiskMutation(() => ui.NeuralTrackCache?.Clear(), onAfterRefresh: () => {
                    ui.Shell.Explorer.ShowToast(S["NeuralTrackCacheClearedToast"]);
                    if (!session.ModalClosed) RefreshModalInPlace();
                }));
        });
        trackCacheBtnRow.AddView(browseTracksBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        trackCacheBtnRow.AddView(clearTracksBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        session.Content.AddView(trackCacheBtnRow, MatchWrapLp(Host, bottomDp: 6, topDp: 2));

        LinearLayout footerRow = ui.Shell.Helpers.HRow();
        Button licBtn = ui.Shell.Helpers.PillButton(S["NeuralLicensesBtn"], () =>
            ui.Shell.Helpers.ShowMessageDialog(S["NeuralLicensesBtn"], NeuralModelCatalog.BuildAttributionNotice(), OneUiIconType.Info));
        Button clearBtn = ui.Shell.Helpers.PillButton(S["NeuralClearCacheBtn"], () => {
            ui.Shell.Helpers.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearModelsAndCacheMsg"],
                () => {
                    Context clearCtx = ui.AppContext;
                    CacheCtrl?.RunNeuralDiskMutation(() => {
                        OnnxRuntimeInstallerService.ClearAllModelsAndCache(clearCtx);
                        OnnxRuntimeInstallerService.InvalidateModelCountCache();
                        ui.NeuralTrackCache?.Clear();
                    }, onAfterRefresh: () => {
                        ui.Shell.Explorer.ShowToast(S["NeuralCacheClearedToast"]);
                        if (!session.ModalClosed) session.Dialog?.Dismiss();
                    });
                });
        });
        footerRow.AddView(licBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        footerRow.AddView(clearBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        session.Content.AddView(footerRow, MatchWrapLp(Host, topDp: 2));

        Android.App.Dialog modalDlg = OneUiModalDialog.Show(
            ui.Activity, S["NeuralModelsModalTitle"], customContent: session.Content,
            icon: OneUiIconType.Sparkles, iconBadgeColor: OneUiTheme.IconAtmosUpmix, positiveText: S["CloseBtn"],
            onHelp: () => ui.Settings.Core.ShowModalGuidedHelp(S["NeuralModelsHelpTitle"], S["NeuralModelsHelpBody"], OneUiIconType.Sparkles),
            helpContentDesc: S["NeuralModelsHelpTitle"]);
        session.Dialog = modalDlg;
        if (modalDlg != null) {
            modalDlg.DismissEvent += (_, _) => {
                session.ModalClosed = true;
                try { session.ActiveDownloadCts?.Cancel(); } catch { }
                session.ActiveDownloadCts?.Dispose();
                session.ActiveDownloadCts = null;
            };
        }
    }

    public void ShowNeuralTrackCacheBrowserModal() {
        if (!ui.IsUiAlive || ui.NeuralTrackCache == null || store == null) return;
        Android.App.Dialog dialog = null;
        bool modalClosed = false;
        int browserRefreshGen = 0;
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };

        TextView headerSummaryTv = ui.Shell.Helpers.Label("", 12f, OneUiTheme.IconSystemInfo);
        headerSummaryTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(2));
        content.AddView(headerSummaryTv);

        TextView folderPathTv = ui.Shell.Helpers.Label(ui.NeuralTrackCache.CacheDirectoryPath, 10.6f, OneUiTheme.TextMuted);
        folderPathTv.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        folderPathTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        content.AddView(folderPathTv);

        LinearLayout entriesContainer = new(ui.Activity) { Orientation = Orientation.Vertical };
        content.AddView(entriesContainer, MatchWrapLp(Host));

        void RefreshBrowserInPlace() {
            if (!ui.IsUiAlive || modalClosed || ui.NeuralTrackCache == null || store == null) return;
            if (CacheCtrl is { hasCachedNeuralDiskSnapshot: true } cacheSnap) headerSummaryTv.Text = cacheSnap.FormatTrackCacheSummary(cacheSnap.cachedNeuralTrackStats);
            int seq = Interlocked.Increment(ref browserRefreshGen);
            _ = Task.Run(() => {
                NeuralTrackCacheStats stats = ui.NeuralTrackCache.GetStats();
                IReadOnlyList<NeuralTrackCacheEntryInfo> entries = ui.NeuralTrackCache.ListEntries();
                if (!ui.IsUiAlive || modalClosed || Volatile.Read(ref browserRefreshGen) != seq) return;
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive || modalClosed || Volatile.Read(ref browserRefreshGen) != seq || store == null) return;
                    RenderBrowserSnapshot(stats, entries);
                });
            });

            void RenderBrowserSnapshot(NeuralTrackCacheStats stats, IReadOnlyList<NeuralTrackCacheEntryInfo> entries) {
                headerSummaryTv.Text = CacheCtrl?.FormatTrackCacheSummary(stats) ?? "";
                entriesContainer.RemoveAllViews();
                if (entries.Count == 0) {
                    TextView emptyTv = ui.Shell.Helpers.Label(S["NeuralCacheBrowserEmpty"], 12.2f, OneUiTheme.TextSub);
                    emptyTv.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(14));
                    emptyTv.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
                    entriesContainer.AddView(emptyTv, MatchWrapLp(Host, bottomDp: 8));
                    return;
                }

                foreach (NeuralTrackCacheEntryInfo entry in entries) {
                    NeuralTrackCacheEntryInfo localEntry = entry;
                    LinearLayout tile = new(ui.Activity) { Orientation = Orientation.Vertical };
                    tile.Background = OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
                    tile.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

                    string headline = !string.IsNullOrWhiteSpace(localEntry.ArtistName)
                        ? $"{localEntry.DisplayTitle} — {localEntry.ArtistName}" : localEntry.DisplayTitle;
                    TextView titleTv = ui.Shell.Helpers.Label(headline, 12.5f, ColText);
                    titleTv.SetTypeface(null, TypefaceStyle.Bold);
                    titleTv.SetSingleLine(true);
                    titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                    tile.AddView(titleTv);

                    string compTag = localEntry.CompressionMode switch {
                        NeuralTrackCacheCompressionMode.Compact16Bit => "CNTC3 16-bit",
                        NeuralTrackCacheCompressionMode.Studio24Bit => "CNTC3 24-bit",
                        _ => $"CNTC{localEntry.FormatVersion} Raw"
                    };
                    string durTag = localEntry.DurationSeconds > 0.5 ? CavernizeAndroid.Ui.Export.StudioPerformanceRecorderController.FormatMmSs(localEntry.DurationSeconds) : "--:--";
                    TextView metaTv = ui.Shell.Helpers.Label($"{localEntry.OriginTag} · {localEntry.StemCount} stems · {durTag} · {compTag}", 11.2f, OneUiTheme.PrimaryHigh);
                    metaTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2));
                    tile.AddView(metaTv);

                    if (!string.IsNullOrWhiteSpace(localEntry.ModelSummary)) {
                        TextView modelTv = ui.Shell.Helpers.Label(localEntry.ModelSummary, 10.8f, OneUiTheme.TextSub);
                        modelTv.SetSingleLine(true);
                        modelTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                        tile.AddView(modelTv);
                    }

                    double entryMb = localEntry.CompressedBytes / (1024.0 * 1024.0);
                    double entryRawMb = localEntry.UncompressedBytes / (1024.0 * 1024.0);
                    string dateTag = localEntry.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    string sizeLine = localEntry.SavedPercent >= 5.0
                        ? string.Format(S["NeuralCacheEntrySizeSavedFmt"], entryMb, localEntry.SavedPercent, entryRawMb, dateTag)
                        : string.Format(S["NeuralCacheEntrySizeRawFmt"], entryMb, dateTag);

                    LinearLayout bottomRow = ui.Shell.Helpers.HRow();
                    bottomRow.SetGravity(GravityFlags.CenterVertical);
                    TextView sizeTv = ui.Shell.Helpers.Label(sizeLine, 11f, OneUiTheme.TextSecondary);
                    bottomRow.AddView(sizeTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });

                    Button delBtn = ui.Shell.Helpers.PillButton(S["NeuralModelDeleteBtn"], () => {
                        ui.Shell.Helpers.ConfirmDestructiveAction(
                            S["ConfirmDeleteTitle"],
                            string.Format(S["ConfirmDeleteVariantMsgFmt"], headline),
                            () => {
                                _ = Task.Run(() => {
                                    bool deleted = ui.NeuralTrackCache.DeleteEntry(localEntry.CacheKey);
                                    if (!deleted || !ui.IsUiAlive) return;
                                    ui.RunOnUiThreadSafe(() => {
                                        if (!ui.IsUiAlive) return;
                                        CacheCtrl?.SyncNeuralRuntimeDiagnostics();
                                        CacheCtrl?.RefreshNeuralAudioUi();
                                        ui.Shell.Explorer.ShowToast(S["NeuralCacheEntryDeletedToast"]);
                                        if (!modalClosed) RefreshBrowserInPlace();
                                    });
                                });
                            });
                    });
                    delBtn.TextSize = 11f;
                    delBtn.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(6));
                    bottomRow.AddView(delBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                    tile.AddView(bottomRow, MatchWrapLp(Host, topDp: 6));

                    entriesContainer.AddView(tile, MatchWrapLp(Host, bottomDp: 8));
                }
            }
        }

        RefreshBrowserInPlace();

        Button clearAllBtn = ui.Shell.Helpers.PillButton(S["NeuralClearTrackCacheBtn"], () => {
            ui.Shell.Helpers.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearAllTracksMsg"],
                () => CacheCtrl?.RunNeuralDiskMutation(() => ui.NeuralTrackCache.Clear(), onAfterRefresh: () => {
                    ui.Shell.Explorer.ShowToast(S["NeuralTrackCacheClearedToast"]);
                    if (!modalClosed) RefreshBrowserInPlace();
                }));
        });
        content.AddView(clearAllBtn, MatchWrapLp(Host, topDp: 4));

        dialog = OneUiModalDialog.Show(
            ui.Activity, S["NeuralCacheBrowserTitle"], customContent: content,
            icon: OneUiIconType.Sparkles, iconBadgeColor: OneUiTheme.IconSystemInfo, positiveText: S["CloseBtn"]);
        if (dialog != null) dialog.DismissEvent += (_, _) => modalClosed = true;
    }

    public void ShowLgsrLicensesModal() {
        OneUiModalDialog.Show(
            ui.Activity,
            S["LgsrLicensesTitle"],
            LgsrDiagnostics.BuildAttributionNotice(),
            icon: OneUiIconType.Sliders,
            iconBadgeColor: OneUiTheme.IconSystemInfo,
            positiveText: S["CloseBtn"]);
    }

    public void ShowMvsepCloudConfigModal() {
        if (ui.ShellState.uiDestroyed || store == null) {
            return;
        }
        Android.App.Dialog dialog = null;
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };

        TextView descTv = ui.Shell.Helpers.Label(S["MvsepConfigDesc"], 12.2f, OneUiTheme.TextSecondary);
        descTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        content.AddView(descTv);

        TextView tokenLbl = ui.Shell.Helpers.Label(S["MvsepApiTokenLabel"], 12f, ColText);
        tokenLbl.SetTypeface(null, TypefaceStyle.Bold);
        tokenLbl.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
        content.AddView(tokenLbl);

        EditText tokenInput = new(ui.Activity) {
            Hint = S["MvsepApiTokenHint"],
            Text = store.MvsepApiToken,
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword,
            TextSize = 13f
        };
        tokenInput.SetTextColor(ColText);
        tokenInput.SetHintTextColor(OneUiTheme.TextMuted);
        tokenInput.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
        tokenInput.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 14f, OneUiTheme.BorderSubtle, 1f);
        content.AddView(tokenInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        string[] serverUrls = [
            MvsepCloudOptions.DefaultBaseUrl,
            MvsepCloudOptions.MirrorBaseUrl
        ];
        string[] serverLabels = ["mvsep.com (Primary)", "de.mvsep.com (EU Mirror)"];
        int serverIdx = string.Equals(store.MvsepServerBaseUrl, serverUrls[1], StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        OneUiInlineSelector serverSel = new(ui.Activity, S["MvsepServerLabel"]);
        serverSel.SetItems(serverLabels, serverIdx);
        content.AddView(serverSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        IReadOnlyList<MvsepAlgorithmPreset> presets = MvsepAlgorithmPreset.Presets;
        string[] presetLabels = presets.Select(p => p.DisplayName).ToArray();
        int presetIdx = 0;
        for (int i = 0; i < presets.Count; i++) {
            if (string.Equals(presets[i].Id, store.MvsepPresetId, StringComparison.OrdinalIgnoreCase)) {
                presetIdx = i;
                break;
            }
        }
        OneUiInlineSelector presetSel = new(ui.Activity, S["MvsepPresetLabel"]);
        presetSel.SetItems(presetLabels, presetIdx);
        content.AddView(presetSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(6)
        });

        MvsepOutputFormat[] formatValues = [
            MvsepOutputFormat.Wav16Bit,
            MvsepOutputFormat.Flac16Bit,
            MvsepOutputFormat.Mp3_320
        ];
        int fmtIdx = Array.IndexOf(formatValues, (MvsepOutputFormat)Math.Clamp(store.MvsepOutputFormatIndex, 0, 2));
        if (fmtIdx < 0) {
            fmtIdx = 0;
        }
        OneUiInlineSelector fmtSel = new(ui.Activity, S["MvsepOutputFmtLabel"]);
        fmtSel.SetItems(new[] {
            S["MvsepFmtWav16"],
            S["MvsepFmtFlac"],
            S["MvsepFmtMp3"]
        }, fmtIdx);
        content.AddView(fmtSel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView testStatusTv = ui.Shell.Helpers.Label("", 11.6f, OneUiTheme.TextSub);
        testStatusTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(6));
        content.AddView(testStatusTv);

        LinearLayout actionRow = ui.Shell.Helpers.HRow();
        Button testBtn = ui.Shell.Helpers.PillButton(S["MvsepTestConnBtn"], () => {
            if (store.IsQaMvsepBlockActive || MvsepCloudClient.IsQaCloudBlockActive) {
                testStatusTv.Text = "Blocked by QA 0-credit MVSEP guard.";
                testStatusTv.SetTextColor(OneUiTheme.PeachText);
                return;
            }
            string chosenUrl = serverUrls[Math.Clamp(serverSel.SelectedIndex, 0, serverUrls.Length - 1)];
            string tokenForRedaction = tokenInput.Text;
            testStatusTv.Text = S["MvsepTestingStatus"];
            testStatusTv.SetTextColor(OneUiTheme.Primary);
            _ = Task.Run(async () => {
                try {
                    using MvsepCloudClient client = new();
                    IReadOnlyList<MvsepRemoteAlgorithmInfo> algos =
                        await client.FetchAlgorithmsAsync(chosenUrl).ConfigureAwait(false);
                    if (!ui.IsUiAlive) return;
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        testStatusTv.Text = string.Format(S["MvsepTestOkFmt"], algos.Count);
                        testStatusTv.SetTextColor(OneUiTheme.FunctionalGreen);
                    });
                } catch (Exception ex) {
                    string safe = MvsepCloudClient.RedactSecrets(ex.Message, tokenForRedaction);
                    if (!ui.IsUiAlive) return;
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        testStatusTv.Text = string.Format(S["MvsepTestFailFmt"], safe);
                        testStatusTv.SetTextColor(OneUiTheme.FunctionalRed);
                    });
                }
            });
        });
        Button clearTokenBtn = ui.Shell.Helpers.PillButton(S["MvsepClearTokenBtn"], () => {
            ui.Shell.Helpers.ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearMvsepTokenMsg"],
                () => {
                    tokenInput.Text = "";
                    store.MvsepApiToken = "";
                    if (store.NeuralExecutionBackendIndex == (int)NeuralExecutionBackend.MvsepCloud) {
                        store.NeuralExecutionBackendIndex = (int)NeuralExecutionBackend.OnDevice;
                    }
                    CacheCtrl?.ApplyAndRefreshNeuralAudio();
                    testStatusTv.Text = S["MvsepTokenClearedToast"];
                    testStatusTv.SetTextColor(OneUiTheme.TextSub);
                });
        });
        actionRow.AddView(testBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1.15f) { RightMargin = ui.Shell.Helpers.Dp(8) });
        actionRow.AddView(clearTokenBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 0.85f));
        content.AddView(actionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(4)
        });

        dialog = OneUiModalDialog.Show(
            ui.Activity,
            S["MvsepConfigTitle"],
            customContent: content,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["SaveBtn"],
            onPositive: () => {
                store.MvsepApiToken = (tokenInput.Text ?? "").Trim();
                store.MvsepServerBaseUrl = serverUrls[Math.Clamp(serverSel.SelectedIndex, 0, serverUrls.Length - 1)];
                int pIdx = Math.Clamp(presetSel.SelectedIndex, 0, presets.Count - 1);
                store.MvsepPresetId = presets[pIdx].Id;
                store.MvsepOutputFormatIndex = (int)formatValues[Math.Clamp(fmtSel.SelectedIndex, 0, formatValues.Length - 1)];
                CacheCtrl?.ApplyAndRefreshNeuralAudio();
                ui.Shell.Explorer.ShowToast(S["MvsepConfigSavedToast"]);
            },
            negativeText: S["CancelBtn"]);
    }
}
