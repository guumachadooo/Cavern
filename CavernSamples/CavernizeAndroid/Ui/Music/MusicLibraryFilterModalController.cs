using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Presents Music Library filter, sort, folder-scope, and Smart Clean v2 inspector modals.
/// </summary>
public sealed class MusicLibraryFilterModalController {
    readonly MainUiContext ui;

    MusicLibraryController LibCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryController(ui));
    MusicLibraryIndexController IndexCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    MusicLibraryViewsController ViewsCtrl => ui.Controllers.GetOrCreate(() => new MusicLibraryViewsController(ui));

    public MusicLibraryFilterModalController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    void ShowSingleSelectOptionDialog(
        string title,
        OneUiIconType icon,
        Color iconBadgeColor,
        int currentMode,
        (int mode, string label)[] opts,
        Action<int> onSelect) {
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;
        for (int i = 0; i < opts.Length; i++) {
            int m = opts[i].mode;
            bool sel = currentMode == m;
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
            row.Background = sel
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 95), 14f, OneUiTheme.PrimaryHigh, 1.2f)
                : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
            OneUiTheme.AttachRecoil(row, 0.98f);
            TextView tv = ui.Shell.Helpers.Label(opts[i].label, 13f, sel ? Color.White : OneUiTheme.TextSecondary);
            tv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Activity), sel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            tv.SetSingleLine(true);
            tv.Ellipsize = TextUtils.TruncateAt.End;
            row.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (sel) {
                row.AddView(new OneUiIconView(ui.Activity, OneUiIconType.Check, OneUiTheme.PrimaryHigh),
                    new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(16), ui.Shell.Helpers.Dp(16)) { LeftMargin = ui.Shell.Helpers.Dp(8) });
            }
            row.Click += (_, _) => {
                dlg?.Dismiss();
                onSelect(m);
            };
            content.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = i < opts.Length - 1 ? ui.Shell.Helpers.Dp(6) : 0
            });
        }
        dlg = OneUiModalDialog.Show(
            ui.Activity,
            title,
            customContent: content,
            icon: icon,
            iconBadgeColor: iconBadgeColor,
            positiveText: ui.S["CloseBtn"]);
    }

    public void ShowLibraryQualityFilterDialog() {
        ShowSingleSelectOptionDialog(
            ui.S["LibQualityDialogTitle"],
            OneUiIconType.Sparkles,
            OneUiTheme.Primary,
            Math.Clamp(ui.Store.LibraryFilterMode, 0, 2),
            [
                (0, ui.S["LibFilterAll"]),
                (1, ui.S["LibFilterSurround"]),
                (2, ui.S["LibFilterSpatialOnly"])
            ],
            m => {
                if (ui.Store.LibraryFilterMode != m) {
                    ui.Store.LibraryFilterMode = m;
                    ui.MusicRefs.libraryRenderLimit = 72;
                    IndexCtrl.InvalidateLibraryIndexCache();
                    LibCtrl.UpdateLibraryFilterStyles();
                    ViewsCtrl.RenderLibraryView();
                }
            });
    }

    public void ShowLibrarySortDialog() {
        ShowSingleSelectOptionDialog(
            ui.S["LibSortDialogTitle"],
            OneUiIconType.Sliders,
            OneUiTheme.Tertiary,
            ui.Store.LibrarySortMode,
            [
                (0, ui.S["LibSortTitleAsc"]),
                (1, ui.S["LibSortArtistAsc"]),
                (2, ui.S["LibSortRecentDesc"]),
                (3, ui.S["LibSortQualityDesc"])
            ],
            sMode => {
                if (ui.Store.LibrarySortMode != sMode) {
                    ui.Store.LibrarySortMode = sMode;
                    ui.MusicRefs.libraryRenderLimit = 72;
                    IndexCtrl.InvalidateLibraryIndexCache();
                    LibCtrl.UpdateLibraryFilterStyles();
                    ViewsCtrl.RenderLibraryView();
                }
            });
    }

    public void ShowSmartCleanInspectorModal() {
        Typeface sfBold = OneUiTheme.GetAppleFontBold(ui.Activity);
        Typeface sfSemi = OneUiTheme.GetAppleFontSemibold(ui.Activity);
        LinearLayout box = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;
        Java.Lang.Runnable sliderDebounce = null;
        bool suppressSwitchEvents = false;
        int inspectLimit = 12;

        string FormatMinDur(int sec) => sec <= 0 ? ui.S["SmartCleanMinDurationOff"] : $"{sec}s";

        void CancelInspectorDebounce() {
            if (sliderDebounce != null) {
                ui.ShellState.uiHandler?.RemoveCallbacks(sliderDebounce);
                sliderDebounce = null;
            }
        }

        LinearLayout dynamicSectionsHost = new(ui.Activity) { Orientation = Orientation.Vertical };

        void RebuildDynamicSections() {
            if (ui.ShellState.uiDestroyed) return;
            dynamicSectionsHost.RemoveAllViews();

            void NotifyAndRebuild() {
                IndexCtrl.InvalidateLibraryIndexCache();
                ui.MusicRefs.libraryRenderLimit = 72;
                LibCtrl.UpdateLibraryFilterStyles();
                ViewsCtrl.RenderLibraryView();
                RebuildDynamicSections();
            }

            HashSet<string> allowlist = ui.Store.SmartCleanAllowlistPaths;
            if (allowlist.Count > 0) {
                LinearLayout allowRow = ui.Shell.Helpers.HRow();
                allowRow.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                allowRow.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                TextView allowTv = ui.Shell.Helpers.Label(string.Format(ui.S["SmartCleanAllowlistInfo"], allowlist.Count), 11.8f, OneUiTheme.TextSecondary);
                allowTv.SetSingleLine(true);
                allowTv.Ellipsize = TextUtils.TruncateAt.End;
                string clearAllowLabel = string.Format(ui.S["SmartCleanClearAllowlistBtn"], allowlist.Count);
                Button clearAllowBtn = ui.Shell.Helpers.PillButton(clearAllowLabel, () => {
                    if (ui.Store.SmartCleanAllowlistPaths.Count == 0) {
                        return;
                    }
                    ui.ConfirmDestructiveAction(
                        ui.S["ConfirmDeleteTitle"],
                        string.Format(ui.S["SmartCleanAllowlistInfo"], ui.Store.SmartCleanAllowlistPaths.Count),
                        () => {
                            if (!ui.IsUiAlive) return;
                            ui.Store.ClearSmartCleanAllowlist();
                            NotifyAndRebuild();
                        },
                        clearAllowLabel);
                });
                clearAllowBtn.TextSize = 11f;
                clearAllowBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
                clearAllowBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
                allowRow.AddView(allowTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                allowRow.AddView(clearAllowBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                dynamicSectionsHost.AddView(allowRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(10)
                });
            }

            List<string> hiddenDirs = ui.Store.SmartCleanHiddenFolders
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            LinearLayout hiddenHdrRow = ui.Shell.Helpers.HRow();
            hiddenHdrRow.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
            TextView hiddenHdr = ui.Shell.Helpers.Label(string.Format(ui.S["SmartCleanHiddenFoldersHeader"], hiddenDirs.Count), 12.2f, OneUiTheme.PeachText);
            hiddenHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
            hiddenHdrRow.AddView(hiddenHdr, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (hiddenDirs.Count > 1) {
                Button clearDirsBtn = ui.Shell.Helpers.PillButton(ui.S["SmartCleanClearHiddenFoldersBtn"], () => {
                    if (ui.Store.SmartCleanHiddenFolders.Count == 0) {
                        return;
                    }
                    ui.ConfirmDestructiveAction(
                        ui.S["SmartCleanClearHiddenFoldersBtn"],
                        string.Format(ui.S["SmartCleanHiddenFoldersHeader"], ui.Store.SmartCleanHiddenFolders.Count),
                        () => {
                            if (!ui.IsUiAlive) return;
                            ui.Store.ClearHiddenLibraryFolders();
                            NotifyAndRebuild();
                        },
                        ui.S["SmartCleanClearHiddenFoldersBtn"]);
                });
                clearDirsBtn.TextSize = 10.8f;
                clearDirsBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(28));
                clearDirsBtn.SetPadding(ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(3));
                hiddenHdrRow.AddView(clearDirsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            }
            dynamicSectionsHost.AddView(hiddenHdrRow);

            if (hiddenDirs.Count == 0) {
                TextView noDirsTv = ui.Shell.Helpers.Label(ui.S["SmartCleanHiddenFoldersEmpty"], 11.5f, OneUiTheme.TextMuted);
                noDirsTv.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(8));
                dynamicSectionsHost.AddView(noDirsTv);
            } else {
                for (int i = 0; i < hiddenDirs.Count; i++) {
                    string dirPath = hiddenDirs[i];
                    string dirLeaf = Path.GetFileName(dirPath.TrimEnd('/'));
                    if (string.IsNullOrEmpty(dirLeaf)) dirLeaf = dirPath;
                    LinearLayout dirRow = ui.Shell.Helpers.HRow();
                    dirRow.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                    dirRow.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                    LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                    TextView nameTv = ui.Shell.Helpers.Label(dirLeaf, 12.2f, ui.ColText);
                    nameTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
                    nameTv.SetSingleLine(true);
                    nameTv.Ellipsize = TextUtils.TruncateAt.End;
                    TextView pathTv = ui.Shell.Helpers.Label(dirPath, 10.5f, OneUiTheme.TextMuted);
                    pathTv.SetSingleLine(true);
                    pathTv.Ellipsize = TextUtils.TruncateAt.Middle;
                    col.AddView(nameTv);
                    col.AddView(pathTv);
                    Button unhideBtn = ui.Shell.Helpers.PillButton(ui.S["SmartCleanUnhideFolderBtn"], () => {
                        ui.Store.UnhideLibraryFolder(dirPath);
                        NotifyAndRebuild();
                    });
                    unhideBtn.TextSize = 11f;
                    unhideBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
                    unhideBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
                    dirRow.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                    dirRow.AddView(unhideBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                    dynamicSectionsHost.AddView(dirRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                        BottomMargin = ui.Shell.Helpers.Dp(6)
                    });
                }
            }

            List<SmartCleanInspectionEntry> entries = (ui.MusicRefs.cachedSmartCleanEntries != null &&
                ui.MusicRefs.cachedLibIndexSnap == ui.MusicRefs.librarySnapshot &&
                ui.MusicRefs.cachedLibIndexRevision == ui.MusicRefs.libraryFilterRevision)
                ? ui.MusicRefs.cachedSmartCleanEntries
                : MediaLibraryService.GetSmartCleanInspectionList(ui.MusicRefs.librarySnapshot?.Tracks, ui.Store);
            TextView inspHdr = ui.Shell.Helpers.Label(string.Format(ui.S["SmartCleanInspectedHeader"], entries.Count), 12.2f, OneUiTheme.PeachText);
            inspHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
            inspHdr.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
            dynamicSectionsHost.AddView(inspHdr);

            if (entries.Count == 0) {
                TextView emptyTv = ui.Shell.Helpers.Label(ui.S["SmartCleanInspectedEmpty"], 11.5f, OneUiTheme.TextMuted);
                emptyTv.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
                dynamicSectionsHost.AddView(emptyTv);
                return;
            }

            int showCount = Math.Min(entries.Count, inspectLimit);
            for (int i = 0; i < showCount; i++) {
                SmartCleanInspectionEntry entry = entries[i];
                LibraryTrackItem t = entry.Track;
                string fileName = !string.IsNullOrEmpty(t.FilePath) && !t.FilePath.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(t.FilePath)
                    : t.Title;
                if (string.IsNullOrWhiteSpace(fileName)) fileName = t.Title;
                string durStr = "";
                if (t.DurationMs > 0) {
                    TimeSpan ts = TimeSpan.FromMilliseconds(t.DurationMs);
                    durStr = ts.TotalHours >= 1 ? $" • {ts:h\\:mm\\:ss}" : $" • {ts:mm\\:ss}";
                }
                string folderLine = $"{t.FolderName}{durStr}";
                string reasonText = !string.IsNullOrEmpty(entry.ReasonKey) ? ui.S[entry.ReasonKey] : entry.ReasonLabel;
                if (string.Equals(reasonText, entry.ReasonKey, StringComparison.Ordinal) && !string.IsNullOrEmpty(entry.ReasonLabel)) {
                    reasonText = entry.ReasonLabel;
                }

                LinearLayout itemRow = ui.Shell.Helpers.HRow();
                itemRow.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                itemRow.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);

                LinearLayout infoCol = new(ui.Activity) { Orientation = Orientation.Vertical };
                TextView fileTv = ui.Shell.Helpers.Label(fileName, 12.2f, ui.ColText);
                fileTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
                fileTv.SetSingleLine(true);
                fileTv.Ellipsize = TextUtils.TruncateAt.End;
                TextView fldTv = ui.Shell.Helpers.Label(folderLine, 10.5f, OneUiTheme.TextMuted);
                fldTv.SetSingleLine(true);
                fldTv.Ellipsize = TextUtils.TruncateAt.End;
                TextView reasonTv = ui.Shell.Helpers.Label(reasonText, 10.8f, OneUiTheme.PeachText);
                reasonTv.SetSingleLine(true);
                reasonTv.Ellipsize = TextUtils.TruncateAt.End;
                infoCol.AddView(fileTv);
                infoCol.AddView(fldTv);
                infoCol.AddView(reasonTv);

                Button restoreBtn = ui.Shell.Helpers.PillButton(ui.S["SmartCleanRestoreBtn"], () => {
                    string restoreKey = !string.IsNullOrEmpty(t.FilePath) ? t.FilePath : t.CacheKey;
                    ui.Store.AllowSmartCleanPath(restoreKey);
                    Toast.MakeText(ui.Activity, string.Format(ui.S["SmartCleanRestoredToast"], fileName), ToastLength.Short).Show();
                    NotifyAndRebuild();
                });
                restoreBtn.TextSize = 11f;
                restoreBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(30));
                restoreBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));

                itemRow.AddView(infoCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(8) });
                itemRow.AddView(restoreBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                dynamicSectionsHost.AddView(itemRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            }

            if (entries.Count > showCount) {
                Button showAllBtn = ui.Shell.Helpers.PillButton(string.Format(ui.S["SmartCleanInspectedMore"], entries.Count), () => {
                    inspectLimit = entries.Count;
                    RebuildDynamicSections();
                });
                showAllBtn.TextSize = 11.5f;
                dynamicSectionsHost.AddView(showAllBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(2)
                });
            }
        }

        void NotifySmartCleanChanged(bool rebuildInspectorList) {
            IndexCtrl.InvalidateLibraryIndexCache();
            ui.MusicRefs.libraryRenderLimit = 72;
            LibCtrl.UpdateLibraryFilterStyles();
            ViewsCtrl.RenderLibraryView();
            if (rebuildInspectorList) {
                RebuildDynamicSections();
            }
        }

        Switch masterSw = null, sysSfxSw = null, msgSw = null, camSw = null, stemSw = null;
        OneUiSeekBar minDurBar = null;

        masterSw = ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["SmartCleanMasterToggle"], ui.Store.LibraryHideNonMusic, on => {
            if (suppressSwitchEvents) return;
            ui.Store.LibraryHideNonMusic = on;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        });

        TextView rulesHdr = ui.Shell.Helpers.Label(ui.S["SmartCleanRulesHeader"], 12.2f, OneUiTheme.PeachText);
        rulesHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
        rulesHdr.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(4));
        box.AddView(rulesHdr);

        sysSfxSw = ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["SmartCleanCatSystemSfx"], ui.Store.SmartCleanHideSystemSfx, on => {
            if (suppressSwitchEvents) return;
            ui.Store.SmartCleanHideSystemSfx = on;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        });
        msgSw = ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["SmartCleanCatMessengers"], ui.Store.SmartCleanHideMessengers, on => {
            if (suppressSwitchEvents) return;
            ui.Store.SmartCleanHideMessengers = on;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        });
        camSw = ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["SmartCleanCatCameraSocial"], ui.Store.SmartCleanHideCameraSocialVideo, on => {
            if (suppressSwitchEvents) return;
            ui.Store.SmartCleanHideCameraSocialVideo = on;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        });
        stemSw = ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["SmartCleanCatStemsShort"], ui.Store.SmartCleanHideStemsAndShort, on => {
            if (suppressSwitchEvents) return;
            ui.Store.SmartCleanHideStemsAndShort = on;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        });

        minDurBar = new OneUiSeekBar(ui.Activity) {
            Max = 180,
            Progress = Math.Clamp(ui.Store.SmartCleanMinDurationSec, 0, 180),
            DefaultProgress = 25,
            HasDefaultReset = true,
            LabelText = ui.S["SmartCleanMinDurationLabel"],
            ValueText = FormatMinDur(ui.Store.SmartCleanMinDurationSec)
        };
        minDurBar.UserProgressChanged += val => {
            int clamped = Math.Clamp(val, 0, 180);
            minDurBar.ValueText = FormatMinDur(clamped);
            minDurBar.Invalidate();
            ui.Store.SmartCleanMinDurationSec = clamped;
            CancelInspectorDebounce();
            ui.ShellState.uiHandler ??= new Handler(Looper.MainLooper);
            sliderDebounce = new Java.Lang.Runnable(() => {
                if (!ui.ShellState.uiDestroyed) {
                    NotifySmartCleanChanged(rebuildInspectorList: true);
                }
            });
            ui.ShellState.uiHandler.PostDelayed(sliderDebounce, 150);
        };
        minDurBar.ResetRequested += val => {
            int clamped = Math.Clamp(val, 0, 180);
            CancelInspectorDebounce();
            minDurBar.ValueText = FormatMinDur(clamped);
            minDurBar.Invalidate();
            ui.Store.SmartCleanMinDurationSec = clamped;
            NotifySmartCleanChanged(rebuildInspectorList: true);
        };
        box.AddView(minDurBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            TopMargin = ui.Shell.Helpers.Dp(4),
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        List<string> scopeDirs = ui.Store.GetLibraryFilterFolders();
        string scopeSummary = ui.Store.LibraryFolderFilterMode > 0 && scopeDirs.Count > 0
            ? string.Format(ui.S["LibFolderScopeSummaryFiltered"], scopeDirs.Count)
            : ui.S["LibFolderScopeSummaryAll"];

        LinearLayout toolsRow = ui.Shell.Helpers.HRow();
        toolsRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        Button folderScopeBtn = ui.Shell.Helpers.PillButton(string.Format(ui.S["SmartCleanFolderScopeBtn"], scopeSummary), () => {
            dlg?.Dismiss();
            ShowLibraryFolderFilterDialog();
        });
        folderScopeBtn.TextSize = 11.5f;
        Button resetRulesBtn = ui.Shell.Helpers.PillButton(ui.S["SmartCleanResetDefaultsBtn"], () => {
            bool alreadyDefault = ui.Store.LibraryHideNonMusic &&
                ui.Store.SmartCleanHideSystemSfx &&
                ui.Store.SmartCleanHideMessengers &&
                ui.Store.SmartCleanHideCameraSocialVideo &&
                ui.Store.SmartCleanHideStemsAndShort &&
                ui.Store.SmartCleanMinDurationSec == 25;
            if (alreadyDefault) {
                return;
            }
            ui.ConfirmDestructiveAction(
                ui.S["SmartCleanResetDefaultsBtn"],
                $"{ui.S["SmartCleanResetDefaultsBtn"]} — {ui.S["SmartCleanModalTitle"]}",
                () => {
                    if (!ui.IsUiAlive) return;
                    CancelInspectorDebounce();
                    ui.Store.ResetSmartCleanToDefaults(clearAllowlistAndHiddenFolders: false);
                    suppressSwitchEvents = true;
                    masterSw.Checked = ui.Store.LibraryHideNonMusic;
                    sysSfxSw.Checked = ui.Store.SmartCleanHideSystemSfx;
                    msgSw.Checked = ui.Store.SmartCleanHideMessengers;
                    camSw.Checked = ui.Store.SmartCleanHideCameraSocialVideo;
                    stemSw.Checked = ui.Store.SmartCleanHideStemsAndShort;
                    suppressSwitchEvents = false;
                    minDurBar.Progress = ui.Store.SmartCleanMinDurationSec;
                    minDurBar.ValueText = FormatMinDur(ui.Store.SmartCleanMinDurationSec);
                    minDurBar.Invalidate();
                    NotifySmartCleanChanged(rebuildInspectorList: true);
                },
                ui.S["SmartCleanResetDefaultsBtn"]);
        });
        resetRulesBtn.TextSize = 11.5f;
        toolsRow.AddView(folderScopeBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        toolsRow.AddView(resetRulesBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        box.AddView(toolsRow);

        box.AddView(dynamicSectionsHost);
        RebuildDynamicSections();

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["SmartCleanModalTitle"],
            customContent: box,
            icon: OneUiIconType.CleanFilter,
            iconBadgeColor: OneUiTheme.Secondary,
            positiveText: ui.S["CloseBtn"]);
        if (dlg != null) {
            dlg.DismissEvent += (_, _) => CancelInspectorDebounce();
        } else {
            CancelInspectorDebounce();
        }
    }

    public void ShowLibraryFolderFilterDialog() {
        LinearLayout content = new(ui.Activity) { Orientation = Orientation.Vertical };
        int chosenMode = ui.Store.LibraryFolderFilterMode;
        List<string> chosenFolders = ui.Store.GetLibraryFilterFolders();

        LinearLayout[] modeRows = new LinearLayout[3];
        TextView[] modeLabels = new TextView[3];
        string[] labels = [ui.S["LibFoldersAll"], ui.S["LibFoldersExcept"], ui.S["LibFoldersOnly"]];
        TextView summaryTv = ui.Shell.Helpers.Label("", 11.5f, OneUiTheme.TextSub);

        void RefreshFolderFilterModalUi() {
            for (int i = 0; i < 3; i++) {
                bool sel = chosenMode == i;
                modeRows[i].Background = sel
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(OneUiTheme.Primary, 95), 14f, OneUiTheme.PrimaryHigh, 1.2f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                modeLabels[i].SetTextColor(sel ? Color.White : OneUiTheme.TextSecondary);
            }
            string listPreview = chosenFolders.Count == 0
                ? "—"
                : string.Join("\n", chosenFolders.Take(6).Select(p => $"• {p}")) +
                  (chosenFolders.Count > 6 ? $"\n(+{chosenFolders.Count - 6})" : "");
            summaryTv.Text = $"{string.Format(ui.S["LibFoldersCountBadge"], chosenFolders.Count, labels[Math.Clamp(chosenMode, 0, 2)])}\n{listPreview}";
        }

        for (int i = 0; i < 3; i++) {
            int m = i;
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
            OneUiTheme.AttachRecoil(row, 0.98f);
            TextView tv = ui.Shell.Helpers.Label(labels[i], 13f, OneUiTheme.TextSecondary);
            tv.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Activity), TypefaceStyle.Bold);
            row.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.Click += (_, _) => {
                chosenMode = m;
                RefreshFolderFilterModalUi();
            };
            modeRows[i] = row;
            modeLabels[i] = tv;
            content.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });
        }

        summaryTv.SetPadding(ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10));
        content.AddView(summaryTv);

        Button pickFoldersBtn = ui.Shell.Helpers.PrimaryButton(ui.S["LibFoldersPickBtn"], () => {
            OneUiFileExplorerDialog.Show(ui.Activity, new FileExplorerOptions {
                Title = ui.S["ExplorerTitleFolders"],
                Mode = ExplorerPickMode.MultiFolder,
                InitialDirectory = ui.Store.LastExplorerDirectory,
                InitiallySelectedPaths = chosenFolders,
                ConfirmLabel = ui.S["ExplorerApplyFolders"],
                OnConfirm = picked => {
                    chosenFolders = picked?.ToList() ?? [];
                    if (chosenFolders.Count > 0 && chosenMode == 0) {
                        chosenMode = 2; // Auto-activate "Only Selected" when user explicitly selects folders
                    }
                    RefreshFolderFilterModalUi();
                }
            });
        });
        content.AddView(pickFoldersBtn);
        RefreshFolderFilterModalUi();

        _ = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["LibFoldersFilter"],
            customContent: content,
            icon: OneUiIconType.FolderFilter,
            iconBadgeColor: OneUiTheme.Tertiary,
            positiveText: "OK",
            onPositive: () => {
                ui.Store.LibraryFolderFilterMode = chosenFolders.Count == 0 ? 0 : chosenMode;
                ui.Store.SetLibraryFilterFolders(chosenFolders);
                ui.MusicRefs.selectedLibraryAlbum = null;
                ui.MusicRefs.selectedLibraryArtist = null;
                ui.MusicRefs.selectedLibraryFolder = null;
                ui.MusicRefs.libraryRenderLimit = 72;
                IndexCtrl.InvalidateLibraryIndexCache();
                LibCtrl.UpdateLibraryFilterStyles();
                ViewsCtrl.RenderLibraryView();
            },
            negativeText: ui.S["CancelBtn"]);
    }
}
