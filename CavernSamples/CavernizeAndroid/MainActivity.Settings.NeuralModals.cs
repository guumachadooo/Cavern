using System.Globalization;

using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Spatial;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid;

public partial class MainActivity {
    sealed record NeuralModelsModalSnapshot(
        int InstalledCount,
        long TotalOnnxBytes,
        NeuralTrackCacheStats TrackCacheStats,
        string PlanSummary,
        HashSet<string> AutoSelectedIds,
        List<NeuralModelCatalogEntry> AllModels,
        HashSet<string> InstalledModelIds);

    LinearLayout.LayoutParams MatchWrapLp(int bottomDp = 0, int topDp = 0) =>
        new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = bottomDp > 0 ? Dp(bottomDp) : 0,
            TopMargin = topDp > 0 ? Dp(topDp) : 0
        };

    void StyleModalBtn(Button btn, float sizeSp = 11.6f, int hPadDp = 0, int vPadDp = 0) {
        btn.TextSize = sizeSp;
        btn.SetSingleLine(true);
        btn.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        if (hPadDp > 0 || vPadDp > 0) btn.SetPadding(Dp(hPadDp), Dp(vPadDp), Dp(hPadDp), Dp(vPadDp));
    }

    string FormatTrackCacheSummary(NeuralTrackCacheStats stats) {
        double diskMb = stats.TotalBytes / (1024.0 * 1024.0);
        double rawMb = stats.TotalUncompressedBytes / (1024.0 * 1024.0);
        double savedPct = stats.TotalUncompressedBytes > stats.TotalBytes && stats.TotalUncompressedBytes > 0
            ? Math.Clamp((1.0 - (stats.TotalBytes / (double)stats.TotalUncompressedBytes)) * 100.0, 0.0, 99.0)
            : 0.0;
        return stats.EntryCount > 0
            ? string.Format(S["NeuralCacheBrowserSummaryFmt"], stats.EntryCount, diskMb, store.NeuralTrackCacheMaxMb, savedPct, rawMb)
            : S["NeuralTrackCacheEmptySummary"];
    }

    void RunNeuralDiskMutation(Action diskWork, Action onBeforeRefresh = null, Action onAfterRefresh = null) {
        _ = Task.Run(() => {
            diskWork();
            if (!IsNeuralUiAlive()) return;
            RunOnUiThread(() => {
                if (!IsNeuralUiAlive()) return;
                onBeforeRefresh?.Invoke();
                SyncNeuralRuntimeDiagnostics();
                RefreshNeuralAudioUi();
                onAfterRefresh?.Invoke();
            });
        });
    }

    void ShowNeuralModelsModal() {
        Android.App.Dialog dialog = null;
        bool modalClosed = false;
        int modalRefreshGen = 0;
        LinearLayout content = new(this) { Orientation = Orientation.Vertical };

        TextView summaryTv = Label("", 12f, OneUiTheme.IconSystemInfo);
        summaryTv.SetPadding(0, 0, 0, Dp(4));
        content.AddView(summaryTv);

        TextView trackCacheTv = Label("", 11.5f, OneUiTheme.TextSub);
        trackCacheTv.SetPadding(0, 0, 0, Dp(4));
        content.AddView(trackCacheTv);

        OneUiInlineSelector modalCacheCapSelector = new(this, S["NeuralTrackCacheCapTitle"]);
        modalCacheCapSelector.SetItems(["256 MB", "512 MB", "1024 MB", "2048 MB", "4096 MB"], ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb));
        content.AddView(modalCacheCapSelector, MatchWrapLp(bottomDp: 8));

        OneUiInlineSelector modalOrchSelector = new(this, S["NeuralOrchestrationTitle"]);
        modalOrchSelector.SetItems([S["NeuralOrchestrationAuto"], S["NeuralOrchestrationManual"]], Math.Clamp(store.NeuralOrchestrationModeIndex, 0, 1));
        content.AddView(modalOrchSelector, MatchWrapLp(bottomDp: 6));

        TextView orchHintTv = Label("", 11.4f, OneUiTheme.TextSecondary);
        orchHintTv.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
        orchHintTv.Background = OneUiTheme.CreateRoundedDrawable(this, OneUiTheme.SurfaceSubTile, 12f, OneUiTheme.BorderSubtle, 0.8f);
        content.AddView(orchHintTv, MatchWrapLp(bottomDp: 8));

        TextView planTv = null;
        if (neuralOrchestrator != null) {
            planTv = Label("", 11.5f, OneUiTheme.Primary);
            planTv.SetSingleLine(true);
            planTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            planTv.SetPadding(0, 0, 0, Dp(8));
            content.AddView(planTv);
        }

        Button importStandaloneBtn = PrimaryButton(S["NeuralImportStandaloneBtn"], () => {
            dialog?.Dismiss();
            ShowImportCustomOnnxDialog();
        });
        content.AddView(importStandaloneBtn, MatchWrapLp(bottomDp: 8));

        ProgressBar modalProg = new(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) {
            Max = 1000, Progress = 0, Visibility = ViewStates.Gone
        };
        OneUiTheme.StyleProgressBar(this, modalProg);
        content.AddView(modalProg, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(12)) { BottomMargin = Dp(8) });

        TextView modalStatusTv = Label("", 11.5f, OneUiTheme.TextSub);
        modalStatusTv.Visibility = ViewStates.Gone;
        content.AddView(modalStatusTv, MatchWrapLp(bottomDp: 6));

        CancellationTokenSource activeDownloadCts = null;
        bool downloadInFlight = false;
        Button cancelDlBtn = null;
        cancelDlBtn = PillButton(S["NeuralModelCancelDownloadBtn"], () => {
            try { activeDownloadCts?.Cancel(); } catch { }
            if (cancelDlBtn != null) cancelDlBtn.Visibility = ViewStates.Gone;
        });
        cancelDlBtn.Visibility = ViewStates.Gone;
        content.AddView(cancelDlBtn, MatchWrapLp(bottomDp: 8));

        LinearLayout modelsContainer = new(this) { Orientation = Orientation.Vertical };
        content.AddView(modelsContainer, MatchWrapLp());

        void EndDownloadUi(bool hideStatus) {
            downloadInFlight = false;
            if (!IsNeuralUiAlive() || modalClosed) return;
            modalProg.Visibility = ViewStates.Gone;
            if (hideStatus) modalStatusTv.Visibility = ViewStates.Gone;
            if (cancelDlBtn != null) cancelDlBtn.Visibility = ViewStates.Gone;
        }

        void RefreshModalInPlace(bool preserveScroll = true) {
            if (!IsNeuralUiAlive() || modalClosed || store == null) return;
            NeuralAudioConfig currentCfg = store.BuildNeuralAudioConfig();
            bool isManualEnsemble = currentCfg.OrchestrationMode == NeuralOrchestrationMode.Manual;
            if (modalOrchSelector.SelectedIndex != store.NeuralOrchestrationModeIndex) {
                modalOrchSelector.SetSelection(Math.Clamp(store.NeuralOrchestrationModeIndex, 0, 1), notify: false);
            }
            orchHintTv.Text = isManualEnsemble ? S["NeuralEnsembleCustomHint"] : S["NeuralOrchestrationAutoLockedHint"];
            orchHintTv.SetTextColor(isManualEnsemble ? OneUiTheme.PrimaryHigh : OneUiTheme.TextSecondary);

            int capIdx = ResolveNeuralTrackCachePresetIndex(store.NeuralTrackCacheMaxMb);
            if (modalCacheCapSelector.SelectedIndex != capIdx) modalCacheCapSelector.SetSelection(capIdx, notify: false);
            if (hasCachedNeuralDiskSnapshot) {
                summaryTv.Text = string.Format(S["NeuralModelsCacheSummary"], cachedNeuralModelsAndRuntimeBytes / (1024.0 * 1024.0), cachedNeuralModelCount);
                trackCacheTv.Text = string.Format(S["NeuralTrackCacheSummary"], cachedNeuralTrackStats.EntryCount, cachedNeuralTrackStats.TotalBytes / (1024.0 * 1024.0), store.NeuralTrackCacheMaxMb);
            }

            int seq = Interlocked.Increment(ref modalRefreshGen);
            Context appCtx = ApplicationContext ?? this;
            _ = Task.Run(() => {
                List<string> installedIds = OnnxRuntimeInstallerService.GetInstalledModelIds(appCtx);
                HashSet<string> installedSet = new(installedIds, StringComparer.OrdinalIgnoreCase);
                long totalBytes = OnnxRuntimeInstallerService.GetModelsAndRuntimeSizeBytes(appCtx);
                NeuralTrackCacheStats trackStats = neuralTrackCache?.GetStats() ?? default;
                List<NeuralModelCatalogEntry> allModels = OnnxRuntimeInstallerService.GetAllRegisteredModels(appCtx);
                string planSummary = "";
                HashSet<string> autoSelectedIds = new(StringComparer.OrdinalIgnoreCase);
                if (neuralOrchestrator != null) {
                    planSummary = neuralOrchestrator.BuildPlan(NeuralPipelineGoal.StemSeparation, currentCfg).Summary;
                    if (!isManualEnsemble) {
                        NeuralPipelineGoal[] previewGoals = [
                            NeuralPipelineGoal.StemSeparation, NeuralPipelineGoal.SpatialKaraoke,
                            NeuralPipelineGoal.VocalMixDna, NeuralPipelineGoal.LosslessResidualRestore
                        ];
                        foreach (NeuralPipelineGoal g in previewGoals) {
                            foreach (NeuralExecutionStep st in neuralOrchestrator.BuildPlan(g, currentCfg).Steps) {
                                foreach (NeuralModelCatalogEntry m in st.Models) autoSelectedIds.Add(m.Id);
                            }
                        }
                    }
                }
                NeuralModelsModalSnapshot snap = new(installedIds.Count, totalBytes, trackStats, planSummary, autoSelectedIds, allModels, installedSet);
                if (!IsNeuralUiAlive() || modalClosed || Volatile.Read(ref modalRefreshGen) != seq) return;
                RunOnUiThread(() => {
                    if (!IsNeuralUiAlive() || modalClosed || Volatile.Read(ref modalRefreshGen) != seq || store == null) return;
                    RenderModelsSnapshot(snap, currentCfg, isManualEnsemble, preserveScroll);
                });
            });

            void RenderModelsSnapshot(NeuralModelsModalSnapshot snap, NeuralAudioConfig cfg, bool manualMode, bool keepScroll) {
                ScrollView hostScroll = content.Parent?.Parent as ScrollView;
                int savedScrollY = keepScroll && hostScroll != null ? hostScroll.ScrollY : 0;

                summaryTv.Text = string.Format(S["NeuralModelsCacheSummary"], snap.TotalOnnxBytes / (1024.0 * 1024.0), snap.InstalledCount);
                trackCacheTv.Text = string.Format(S["NeuralTrackCacheSummary"], snap.TrackCacheStats.EntryCount, snap.TrackCacheStats.TotalBytes / (1024.0 * 1024.0), store.NeuralTrackCacheMaxMb);
                if (planTv != null) planTv.Text = string.Format(S["NeuralPlanPreviewFmt"], snap.PlanSummary);

                modelsContainer.RemoveAllViews();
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

                    LinearLayout grpHeader = HRow();
                    grpHeader.SetPadding(Dp(2), gIdx == 0 ? Dp(2) : Dp(8), Dp(2), Dp(5));
                    TextView grpTitle = Label(S[grp.GroupTitleKey], 12.2f, OneUiTheme.TextPrimary);
                    grpTitle.SetTypeface(null, TypefaceStyle.Bold);
                    grpHeader.AddView(grpTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                    string countBadge = activeInGroup > 0 ? string.Format(S["NeuralGroupActiveCountFmt"], activeInGroup) : S["NeuralGroupNoneActive"];
                    grpHeader.AddView(Label(countBadge, 11f, activeInGroup > 0 ? OneUiTheme.FunctionalGreen : OneUiTheme.TextSub));
                    modelsContainer.AddView(grpHeader);

                    foreach (NeuralModelCatalogEntry entry in groupEntries) {
                        NeuralModelCatalogEntry localEntry = entry;
                        bool isInst = snap.InstalledModelIds.Contains(localEntry.Id);
                        bool inTaskSlot = cfg.GetModelsForTask(localEntry.Task).Any(id => string.Equals(id, localEntry.Id, StringComparison.OrdinalIgnoreCase));
                        bool isAutoChosen = !manualMode && isInst && snap.AutoSelectedIds.Contains(localEntry.Id);

                        LinearLayout tile = new(this) { Orientation = Orientation.Vertical };
                        tile.Background = OneUiTheme.CreateGlassCardDrawable(this, OneUiTheme.SurfaceSubTile, 18f);
                        tile.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));

                        string originTag = localEntry.IsCustomImported ? S["NeuralModelCustomTag"] : localEntry.License;
                        TextView titleTv = Label($"{localEntry.DisplayName} ({localEntry.ApproxSizeMb:0.0} MB · {originTag})", 12.5f, ColText);
                        titleTv.SetTypeface(null, TypefaceStyle.Bold);
                        titleTv.SetSingleLine(true);
                        titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                        tile.AddView(titleTv);

                        string stemsTag = localEntry.OutputStemNames != null && localEntry.OutputStemNames.Length > 0
                            ? string.Join(", ", localEntry.OutputStemNames) : localEntry.Task.ToString();
                        string statusHint = isInst
                            ? S["NeuralModelInstalledTag"]
                            : (localEntry.RequiresManualOnnxImport ? S["NeuralModelManualImportHint"] : localEntry.SourceRepository);
                        TextView subTv = Label($"{stemsTag} [{statusHint}]", 11.5f, isInst ? OneUiTheme.IconSystemInfo : OneUiTheme.TextSub);
                        subTv.SetPadding(0, Dp(2), 0, Dp(8));
                        tile.AddView(subTv);

                        List<Button> actionButtons = [];
                        if (!isInst && !string.IsNullOrWhiteSpace(localEntry.DownloadUrl)) {
                            actionButtons.Add(PrimaryButton(S["NeuralModelDownloadBtn"], () => {
                                if (downloadInFlight) { ShowToast(S["NeuralModelDownloadInProgressToast"]); return; }
                                downloadInFlight = true;
                                activeDownloadCts?.Dispose();
                                activeDownloadCts = new CancellationTokenSource();
                                CancellationToken dlToken = activeDownloadCts.Token;
                                Context dlCtx = ApplicationContext ?? this;
                                modalProg.Progress = 0;
                                modalProg.Visibility = ViewStates.Visible;
                                modalStatusTv.Text = $"{localEntry.DisplayName}...";
                                modalStatusTv.Visibility = ViewStates.Visible;
                                if (cancelDlBtn != null) cancelDlBtn.Visibility = ViewStates.Visible;
                                _ = Task.Run(async () => {
                                    try {
                                        await OnnxRuntimeInstallerService.DownloadModelAsync(dlCtx, localEntry, (frac, msg) => RunOnUiThread(() => {
                                            if (!IsNeuralUiAlive() || modalClosed) return;
                                            modalProg.Progress = Math.Clamp((int)Math.Round(frac * 1000.0), 0, 1000);
                                            modalStatusTv.Text = msg;
                                        }), dlToken);
                                        RunOnUiThread(() => {
                                            EndDownloadUi(hideStatus: true);
                                            if (!IsNeuralUiAlive()) return;
                                            SyncNeuralRuntimeDiagnostics();
                                            RefreshNeuralAudioUi();
                                            if (!modalClosed) RefreshModalInPlace();
                                        });
                                    } catch (OperationCanceledException) {
                                        RunOnUiThread(() => EndDownloadUi(hideStatus: true));
                                    } catch (Exception ex) {
                                        RunOnUiThread(() => {
                                            EndDownloadUi(hideStatus: false);
                                            if (!IsNeuralUiAlive()) return;
                                            modalStatusTv.Text = ex.Message;
                                            if (!modalClosed) {
                                                ShowModelDownloadErrorDialog(localEntry, ex.Message, onOpenImport: () => {
                                                    pendingStandaloneCustomOnnxImport = false;
                                                    pendingOnnxImportModelId = localEntry.Id;
                                                    pendingCustomOnnxTask = localEntry.Task;
                                                    dialog?.Dismiss();
                                                    OpenFileWithExplorerForExtensions(S["NeuralModelImportBtn"], [".onnx"], ImportCustomOnnxModelFromPath, ReqLoadOnnxModel);
                                                });
                                            }
                                        });
                                    }
                                });
                            }));
                        } else if (isInst) {
                            if (manualMode) {
                                actionButtons.Add(PillButton(inTaskSlot ? S["NeuralModelEnsembleInTag"] : S["NeuralModelEnsembleAddBtn"], () => {
                                    AssignActiveModelSlot(localEntry, toggleEnsemble: true);
                                    ApplyAndRefreshNeuralAudio();
                                    RefreshModalInPlace();
                                }, active: inTaskSlot));
                            } else {
                                Button autoBadgeBtn = PillButton(
                                    isAutoChosen ? S["NeuralModelAutoActiveTag"] : S["NeuralModelAutoLockedTag"],
                                    () => ShowToast(S["NeuralOrchestrationAutoLockedHint"]), active: isAutoChosen);
                                autoBadgeBtn.Alpha = isAutoChosen ? 0.92f : 0.62f;
                                actionButtons.Add(autoBadgeBtn);
                            }

                            actionButtons.Add(PillButton(S["NeuralModelDeleteBtn"], () => {
                                ConfirmDestructiveAction(
                                    S["ConfirmDeleteTitle"],
                                    string.Format(S["ConfirmDeleteModelMsgFmt"], localEntry.DisplayName),
                                    () => {
                                        Context delCtx = ApplicationContext ?? this;
                                        RunNeuralDiskMutation(
                                            () => OnnxRuntimeInstallerService.DeleteModel(delCtx, localEntry.Id),
                                            onBeforeRefresh: () => { if (inTaskSlot) store.ToggleNeuralTaskModelId(localEntry.Task, localEntry.Id); },
                                            onAfterRefresh: () => { if (!modalClosed) RefreshModalInPlace(); });
                                    });
                            }));
                        }

                        if (!localEntry.IsCustomImported) {
                            actionButtons.Add(PillButton(S["NeuralModelImportBtn"], () => {
                                pendingStandaloneCustomOnnxImport = false;
                                pendingOnnxImportModelId = localEntry.Id;
                                pendingCustomOnnxTask = localEntry.Task;
                                dialog?.Dismiss();
                                OpenFileWithExplorerForExtensions(S["NeuralModelImportBtn"], [".onnx"], ImportCustomOnnxModelFromPath, ReqLoadOnnxModel);
                            }));
                            if (!string.IsNullOrWhiteSpace(localEntry.DownloadUrl)) {
                                actionButtons.Add(PillButton(S["NeuralModelOpenLinkBtn"], () => OpenModelUrlInBrowser(localEntry.DownloadUrl)));
                            }
                        }

                        // 2-row flex layout so 3-4 action pills never clip horizontally
                        for (int idx = 0; idx < actionButtons.Count; idx += 2) {
                            LinearLayout row = HRow();
                            row.BaselineAligned = false;
                            row.SetGravity(GravityFlags.CenterVertical);
                            Button first = actionButtons[idx];
                            StyleModalBtn(first, 11.6f, 10, 8);
                            bool hasSecond = idx + 1 < actionButtons.Count;
                            row.AddView(first, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = hasSecond ? Dp(6) : 0 });
                            if (hasSecond) {
                                Button second = actionButtons[idx + 1];
                                StyleModalBtn(second, 11.6f, 10, 8);
                                row.AddView(second, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                            }
                            tile.AddView(row, MatchWrapLp(topDp: idx > 0 ? 6 : 0));
                        }

                        modelsContainer.AddView(tile, MatchWrapLp(bottomDp: 8));
                    }
                }

                if (keepScroll && hostScroll != null) {
                    hostScroll.Post(() => {
                        if (IsNeuralUiAlive() && !modalClosed) hostScroll.ScrollTo(0, savedScrollY);
                    });
                }
            }
        }

        modalCacheCapSelector.SelectionChanged += pos => {
            int mb = NeuralTrackCachePresetsMb[Math.Clamp(pos, 0, NeuralTrackCachePresetsMb.Length - 1)];
            ApplyNeuralTrackCacheMaxMb(mb, () => { if (!modalClosed && IsNeuralUiAlive()) RefreshModalInPlace(); });
        };

        modalOrchSelector.SelectionChanged += pos => {
            store.NeuralOrchestrationModeIndex = pos;
            ApplyAndRefreshNeuralAudio();
            RefreshModalInPlace();
        };

        RefreshModalInPlace(preserveScroll: false);

        LinearLayout trackCacheBtnRow = HRow();
        Button browseTracksBtn = PillButton(S["NeuralCacheBrowserBtn"], () => {
            dialog?.Dismiss();
            ShowNeuralTrackCacheBrowserModal();
        });
        Button clearTracksBtn = PillButton(S["NeuralClearTrackCacheBtn"], () => {
            ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearAllTracksMsg"],
                () => RunNeuralDiskMutation(() => neuralTrackCache?.Clear(), onAfterRefresh: () => {
                    ShowToast(S["NeuralTrackCacheClearedToast"]);
                    if (!modalClosed) RefreshModalInPlace();
                }));
        });
        trackCacheBtnRow.AddView(browseTracksBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });
        trackCacheBtnRow.AddView(clearTracksBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        content.AddView(trackCacheBtnRow, MatchWrapLp(bottomDp: 6, topDp: 2));

        LinearLayout footerRow = HRow();
        Button licBtn = PillButton(S["NeuralLicensesBtn"], () =>
            ShowMessageDialog(S["NeuralLicensesBtn"], NeuralModelCatalog.BuildAttributionNotice(), OneUiIconType.Info));
        Button clearBtn = PillButton(S["NeuralClearCacheBtn"], () => {
            ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearModelsAndCacheMsg"],
                () => {
                    Context clearCtx = ApplicationContext ?? this;
                    RunNeuralDiskMutation(() => {
                        OnnxRuntimeInstallerService.ClearAllModelsAndCache(clearCtx);
                        OnnxRuntimeInstallerService.InvalidateModelCountCache();
                        neuralTrackCache?.Clear();
                    }, onAfterRefresh: () => {
                        ShowToast(S["NeuralCacheClearedToast"]);
                        if (!modalClosed) dialog?.Dismiss();
                    });
                });
        });
        footerRow.AddView(licBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });
        footerRow.AddView(clearBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        content.AddView(footerRow, MatchWrapLp(topDp: 2));

        dialog = OneUiModalDialog.Show(
            this, S["NeuralModelsModalTitle"], customContent: content,
            icon: OneUiIconType.Sparkles, iconBadgeColor: OneUiTheme.IconAtmosUpmix, positiveText: S["CloseBtn"],
            onHelp: () => ShowModalGuidedHelp(S["NeuralModelsHelpTitle"], S["NeuralModelsHelpBody"], OneUiIconType.Sparkles),
            helpContentDesc: S["NeuralModelsHelpTitle"]);
        if (dialog != null) {
            dialog.DismissEvent += (_, _) => {
                modalClosed = true;
                try { activeDownloadCts?.Cancel(); } catch { }
                activeDownloadCts?.Dispose();
                activeDownloadCts = null;
            };
        }
    }

    void OpenModelUrlInBrowser(string url) {
        if (string.IsNullOrWhiteSpace(url)) return;
        try {
            StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(url.Trim())));
        } catch (Exception ex) {
            ShowError(ex.Message);
        }
    }

    void CopyModelUrlToClipboard(string url) {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (GetSystemService(ClipboardService) is ClipboardManager cm) {
            cm.PrimaryClip = ClipData.NewPlainText("ONNX Model URL", url.Trim());
            ShowToast(S["NeuralModelLinkCopiedToast"]);
        }
    }

    void ShowModelDownloadErrorDialog(NeuralModelCatalogEntry entry, string errorDetail, Action onOpenImport) {
        LinearLayout body = new(this) { Orientation = Orientation.Vertical };
        TextView detailTv = Label(errorDetail ?? "", 12.5f, OneUiTheme.TextSecondary);
        detailTv.SetPadding(0, 0, 0, Dp(10));
        body.AddView(detailTv);

        string url = entry?.DownloadUrl ?? "";
        if (!string.IsNullOrWhiteSpace(url)) {
            TextView urlBox = new(this) { Text = url, TextSize = 11.5f };
            urlBox.SetTextColor(OneUiTheme.PrimaryHigh);
            urlBox.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
            urlBox.SetTextIsSelectable(true);
            urlBox.Background = OneUiTheme.CreateGlassCardDrawable(this, OneUiTheme.SurfaceSubTile, 14f);
            urlBox.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
            body.AddView(urlBox, MatchWrapLp(bottomDp: 10));

            LinearLayout linkRow = HRow();
            linkRow.BaselineAligned = false;
            linkRow.SetGravity(GravityFlags.CenterVertical);
            Button openBtn = PrimaryButton(S["NeuralModelOpenLinkBtn"], () => OpenModelUrlInBrowser(url));
            Button copyBtn = PillButton(S["NeuralModelCopyLinkBtn"], () => CopyModelUrlToClipboard(url));
            StyleModalBtn(openBtn, 12f);
            StyleModalBtn(copyBtn, 12f);
            linkRow.AddView(openBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });
            linkRow.AddView(copyBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            body.AddView(linkRow, MatchWrapLp());
        }

        OneUiModalDialog.Show(
            this, S["NeuralModelDownloadFailedTitle"], customContent: body,
            icon: OneUiIconType.Info, iconBadgeColor: OneUiTheme.FunctionalAmber,
            positiveText: S["NeuralModelImportBtn"], onPositive: onOpenImport, negativeText: S["CloseBtn"]);
    }

    void ShowImportCustomOnnxDialog() {
        LinearLayout body = new(this) { Orientation = Orientation.Vertical };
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
        int selectedIdx = Math.Max(0, Array.IndexOf(taskOptions, pendingCustomOnnxTask));

        OneUiInlineSelector taskSelector = new(this, S["NeuralImportTaskTitle"]);
        taskSelector.SetItems(taskLabels, selectedIdx);
        taskSelector.SelectionChanged += pos => {
            if (pos >= 0 && pos < taskOptions.Length) pendingCustomOnnxTask = taskOptions[pos];
        };
        body.AddView(taskSelector, MatchWrapLp());

        OneUiModalDialog.Show(
            this, S["NeuralImportStandaloneBtn"], customContent: body,
            icon: OneUiIconType.Folder, iconBadgeColor: OneUiTheme.IconAtmosUpmix,
            positiveText: S["NeuralModelImportBtn"],
            onPositive: () => {
                pendingStandaloneCustomOnnxImport = true;
                pendingOnnxImportModelId = "";
                OpenFileWithExplorerForExtensions(S["NeuralImportStandaloneBtn"], [".onnx"], ImportCustomOnnxModelFromPath, ReqLoadOnnxModel);
            },
            negativeText: S["CancelBtn"]);
    }

    void ImportCustomOnnxModelFromPath(string path) {
        if (string.IsNullOrEmpty(path)) return;
        bool isStandalone = pendingStandaloneCustomOnnxImport;
        string slotId = isStandalone
            ? ""
            : (string.IsNullOrEmpty(pendingOnnxImportModelId) ? store?.ActiveStemModelId : pendingOnnxImportModelId);
        NeuralModelTask customTask = pendingCustomOnnxTask;
        pendingStandaloneCustomOnnxImport = false;
        Context appCtx = ApplicationContext ?? this;

        _ = Task.Run(() => {
            try {
                NeuralModelCatalogEntry imported = OnnxRuntimeInstallerService.ImportCustomOnnxModel(
                    appCtx, path, slotId, customTask: customTask);
                if (!IsNeuralUiAlive()) return;
                RunOnUiThread(() => {
                    if (!IsNeuralUiAlive()) return;
                    AssignActiveModelSlot(imported, toggleEnsemble: false);
                    ApplyAndRefreshNeuralAudio();
                    ShowToast(string.Format(S["NeuralModelImportedToast"], imported?.DisplayName ?? Path.GetFileNameWithoutExtension(path)));
                });
            } catch (Exception ex) {
                if (!IsNeuralUiAlive()) return;
                RunOnUiThread(() => {
                    if (!IsNeuralUiAlive()) return;
                    ShowError(ex.Message);
                });
            }
        });
    }

    void ShowNeuralTrackCacheBrowserModal() {
        if (!IsNeuralUiAlive() || neuralTrackCache == null || store == null) return;
        Android.App.Dialog dialog = null;
        bool modalClosed = false;
        int browserRefreshGen = 0;
        LinearLayout content = new(this) { Orientation = Orientation.Vertical };

        TextView headerSummaryTv = Label("", 12f, OneUiTheme.IconSystemInfo);
        headerSummaryTv.SetPadding(0, 0, 0, Dp(2));
        content.AddView(headerSummaryTv);

        TextView folderPathTv = Label(neuralTrackCache.CacheDirectoryPath, 10.6f, OneUiTheme.TextMuted);
        folderPathTv.SetTypeface(Typeface.Monospace, TypefaceStyle.Normal);
        folderPathTv.SetPadding(0, 0, 0, Dp(8));
        content.AddView(folderPathTv);

        LinearLayout entriesContainer = new(this) { Orientation = Orientation.Vertical };
        content.AddView(entriesContainer, MatchWrapLp());

        void RefreshBrowserInPlace() {
            if (!IsNeuralUiAlive() || modalClosed || neuralTrackCache == null || store == null) return;
            if (hasCachedNeuralDiskSnapshot) headerSummaryTv.Text = FormatTrackCacheSummary(cachedNeuralTrackStats);
            int seq = Interlocked.Increment(ref browserRefreshGen);
            _ = Task.Run(() => {
                NeuralTrackCacheStats stats = neuralTrackCache.GetStats();
                IReadOnlyList<NeuralTrackCacheEntryInfo> entries = neuralTrackCache.ListEntries();
                if (!IsNeuralUiAlive() || modalClosed || Volatile.Read(ref browserRefreshGen) != seq) return;
                RunOnUiThread(() => {
                    if (!IsNeuralUiAlive() || modalClosed || Volatile.Read(ref browserRefreshGen) != seq || store == null) return;
                    RenderBrowserSnapshot(stats, entries);
                });
            });

            void RenderBrowserSnapshot(NeuralTrackCacheStats stats, IReadOnlyList<NeuralTrackCacheEntryInfo> entries) {
                headerSummaryTv.Text = FormatTrackCacheSummary(stats);
                entriesContainer.RemoveAllViews();
                if (entries.Count == 0) {
                    TextView emptyTv = Label(S["NeuralCacheBrowserEmpty"], 12.2f, OneUiTheme.TextSub);
                    emptyTv.SetPadding(Dp(10), Dp(14), Dp(10), Dp(14));
                    emptyTv.Background = OneUiTheme.CreateGlassCardDrawable(this, OneUiTheme.SurfaceSubTile, 16f);
                    entriesContainer.AddView(emptyTv, MatchWrapLp(bottomDp: 8));
                    return;
                }

                foreach (NeuralTrackCacheEntryInfo entry in entries) {
                    NeuralTrackCacheEntryInfo localEntry = entry;
                    LinearLayout tile = new(this) { Orientation = Orientation.Vertical };
                    tile.Background = OneUiTheme.CreateGlassCardDrawable(this, OneUiTheme.SurfaceSubTile, 16f);
                    tile.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));

                    string headline = !string.IsNullOrWhiteSpace(localEntry.ArtistName)
                        ? $"{localEntry.DisplayTitle} — {localEntry.ArtistName}" : localEntry.DisplayTitle;
                    TextView titleTv = Label(headline, 12.5f, ColText);
                    titleTv.SetTypeface(null, TypefaceStyle.Bold);
                    titleTv.SetSingleLine(true);
                    titleTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                    tile.AddView(titleTv);

                    string compTag = localEntry.CompressionMode switch {
                        NeuralTrackCacheCompressionMode.Compact16Bit => "CNTC3 16-bit",
                        NeuralTrackCacheCompressionMode.Studio24Bit => "CNTC3 24-bit",
                        _ => $"CNTC{localEntry.FormatVersion} Raw"
                    };
                    string durTag = localEntry.DurationSeconds > 0.5 ? FormatMmSs(localEntry.DurationSeconds) : "--:--";
                    TextView metaTv = Label($"{localEntry.OriginTag} · {localEntry.StemCount} stems · {durTag} · {compTag}", 11.2f, OneUiTheme.PrimaryHigh);
                    metaTv.SetPadding(0, Dp(2), 0, Dp(2));
                    tile.AddView(metaTv);

                    if (!string.IsNullOrWhiteSpace(localEntry.ModelSummary)) {
                        TextView modelTv = Label(localEntry.ModelSummary, 10.8f, OneUiTheme.TextSub);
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

                    LinearLayout bottomRow = HRow();
                    bottomRow.SetGravity(GravityFlags.CenterVertical);
                    TextView sizeTv = Label(sizeLine, 11f, OneUiTheme.TextSecondary);
                    bottomRow.AddView(sizeTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });

                    Button delBtn = PillButton(S["NeuralModelDeleteBtn"], () => {
                        ConfirmDestructiveAction(
                            S["ConfirmDeleteTitle"],
                            string.Format(S["ConfirmDeleteVariantMsgFmt"], headline),
                            () => {
                                _ = Task.Run(() => {
                                    bool deleted = neuralTrackCache.DeleteEntry(localEntry.CacheKey);
                                    if (!deleted || !IsNeuralUiAlive()) return;
                                    RunOnUiThread(() => {
                                        if (!IsNeuralUiAlive()) return;
                                        SyncNeuralRuntimeDiagnostics();
                                        RefreshNeuralAudioUi();
                                        ShowToast(S["NeuralCacheEntryDeletedToast"]);
                                        if (!modalClosed) RefreshBrowserInPlace();
                                    });
                                });
                            });
                    });
                    delBtn.TextSize = 11f;
                    delBtn.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
                    bottomRow.AddView(delBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                    tile.AddView(bottomRow, MatchWrapLp(topDp: 6));

                    entriesContainer.AddView(tile, MatchWrapLp(bottomDp: 8));
                }
            }
        }

        RefreshBrowserInPlace();

        Button clearAllBtn = PillButton(S["NeuralClearTrackCacheBtn"], () => {
            ConfirmDestructiveAction(
                S["ConfirmDeleteTitle"],
                S["ConfirmClearAllTracksMsg"],
                () => RunNeuralDiskMutation(() => neuralTrackCache.Clear(), onAfterRefresh: () => {
                    ShowToast(S["NeuralTrackCacheClearedToast"]);
                    if (!modalClosed) RefreshBrowserInPlace();
                }));
        });
        content.AddView(clearAllBtn, MatchWrapLp(topDp: 4));

        dialog = OneUiModalDialog.Show(
            this, S["NeuralCacheBrowserTitle"], customContent: content,
            icon: OneUiIconType.Sparkles, iconBadgeColor: OneUiTheme.IconSystemInfo, positiveText: S["CloseBtn"]);
        if (dialog != null) dialog.DismissEvent += (_, _) => modalClosed = true;
    }
}
