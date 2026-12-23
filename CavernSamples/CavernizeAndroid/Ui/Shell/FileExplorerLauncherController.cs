using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages in-app One UI 9 file explorer launchers, SAF document picker fallbacks,
/// workspace inline track selector drawers, technical stream info dialog, external subtitle loading,
/// and toast / expand-collapse helpers.
/// </summary>
public sealed class FileExplorerLauncherController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="FileExplorerLauncherController"/> bound to <paramref name="ui"/>.</summary>
    public FileExplorerLauncherController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    Color ColAccent => ui.ColAccent;
    Color ColMuted => ui.ColMuted;
    Color ColText => ui.ColText;

    public void RebuildInlineTrackList() {
        MainActivity host = Host;
        foreach (CavernizeAndroid.Ui.WorkspaceSourceBar ws in ui.ShellState.workspaceSourceBars) {
            if (ws?.InlineTrackList == null || ws.TrackBadge == null) {
                continue;
            }
            ws.InlineTrackList.RemoveAllViews();
            if (host.LoadedFile == null || host.LoadedFile.Tracks.Count <= 1) {
                ws.TrackBadge.Visibility = ViewStates.Gone;
                ws.InlineTrackList.Visibility = ViewStates.Gone;
                continue;
            }

            int selIdx = Math.Max(0, host.LoadedFile.Tracks.ToList().IndexOf(ui.ShellState.selectedTrack));
            ws.TrackBadge.Visibility = ViewStates.Visible;
            ws.TrackBadgeLabel.Text = $"{selIdx + 1}/{host.LoadedFile.Tracks.Count}";

            TextView hdr = ui.Shell.Helpers.Label(S["SelectTrackHeader"], 11.5f, ColMuted);
            hdr.SetPadding(ui.Shell.Helpers.Dp(2), 0, 0, ui.Shell.Helpers.Dp(6));
            ws.InlineTrackList.AddView(hdr);

            for (int i = 0; i < host.LoadedFile.Tracks.Count; i++) {
                CavernizeTrack tr = host.LoadedFile.Tracks[i];
                bool isSel = tr == ui.ShellState.selectedTrack;

                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                row.Background = isSel
                    ? OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.WithAlpha(ColAccent, 72), 14f)
                    : OneUiTheme.CreateGlassCardDrawable(host, OneUiTheme.SurfaceSubTile, 14f);
                OneUiTheme.AttachRecoil(row, 0.98f);

                View dot = new(host) {
                    Background = isSel
                        ? OneUiTheme.CreateRoundedDrawable(host, ColAccent, 99f, ColText, 2.5f)
                        : OneUiTheme.CreateRoundedDrawable(host, Color.Transparent, 99f, ColMuted, 1.5f)
                };

                TextView nameTv = ui.Shell.Helpers.Label($"#{i + 1}: {tr}", 12.5f, isSel ? ColText : OneUiTheme.TextSecondary);
                nameTv.SetIncludeFontPadding(false);
                nameTv.SetTypeface(null, isSel ? TypefaceStyle.Bold : TypefaceStyle.Normal);

                row.AddView(dot, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(14)) { RightMargin = ui.Shell.Helpers.Dp(8) });
                row.AddView(nameTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                row.Click += (_, _) => {
                    ui.ShellState.fileDetailsExpanded = false;
                    if (host.SelectedTrack != tr) {
                        host.SelectedTrack = tr;
                    } else {
                        UpdateInlineTrackListVisibility();
                    }
                };
                ws.InlineTrackList.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(4)
                });
            }
        }
        UpdateInlineTrackListVisibility();
    }

    public void UpdateInlineTrackListVisibility() {
        MainActivity host = Host;
        bool hasFile = host.LoadedFile != null;
        bool showDrawer = ui.ShellState.fileDetailsExpanded && hasFile;
        foreach (CavernizeAndroid.Ui.WorkspaceSourceBar ws in ui.ShellState.workspaceSourceBars) {
            if (ws?.DetailsDrawer == null || ws.Chevron == null) {
                continue;
            }
            ws.Chevron.Visibility = hasFile ? ViewStates.Visible : ViewStates.Gone;
            SetExpandedWithAnimation(ws.DetailsDrawer, showDrawer);
            if (ws.InlineTrackList != null) {
                ws.InlineTrackList.Visibility = (showDrawer && host.LoadedFile.Tracks.Count > 1) ? ViewStates.Visible : ViewStates.Gone;
            }
            ws.Chevron.IconType = showDrawer ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
        }
    }

    public void OpenMediaWithExplorer(Action<string> onSelected = null, int? switchToTab = null, bool autoPlay = false) {
        MainActivity host = Host;
        string startDir = !string.IsNullOrEmpty(host.LoadedFile?.Path)
            ? Path.GetDirectoryName(host.LoadedFile.Path)
            : ui.ShellState.store.LastExplorerDirectory;
        OneUiFileExplorerDialog.Show(host, new FileExplorerOptions {
            Title = S["ExplorerTitle"],
            Mode = ExplorerPickMode.SingleFile,
            InitialDirectory = startDir,
            OnConfirm = paths => {
                if (paths == null || paths.Count == 0) {
                    return;
                }
                string path = paths[0];
                ui.ShellState.store.LastExplorerDirectory = Path.GetDirectoryName(path) ?? "";
                if (onSelected != null) {
                    onSelected(path);
                } else {
                    ui.Media.Loader.OpenLocalPathWithFallbackAsync(path, switchToTab, autoPlay);
                }
            },
            OnFallbackSystemPicker = () => LaunchFilePicker(CavernizeAndroid.Ui.ActivityRequestCodes.ReqOpenMedia, allowMultiple: false)
        });
    }

    public void OpenMultiFilesWithExplorer(Action<IReadOnlyList<string>> onSelected) {
        MainActivity host = Host;
        OneUiFileExplorerDialog.Show(host, new FileExplorerOptions {
            Title = S["ExplorerTitleMultiFiles"],
            Mode = ExplorerPickMode.MultiFile,
            InitialDirectory = ui.ShellState.store.LastExplorerDirectory,
            OnConfirm = paths => {
                if (paths != null && paths.Count > 0) {
                    ui.ShellState.store.LastExplorerDirectory = Path.GetDirectoryName(paths[0]) ?? "";
                    onSelected?.Invoke(paths);
                }
            },
            OnFallbackSystemPicker = () => LaunchFilePicker(CavernizeAndroid.Ui.ActivityRequestCodes.ReqBatchMedia, allowMultiple: true)
        });
    }

    public void OpenFileWithExplorerForExtensions(string title, IEnumerable<string> extensions, Action<string> onSelected, int fallbackRequestCode, bool allowAllFiles = false) {
        MainActivity host = Host;
        HashSet<string> allowed = extensions != null
            ? new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase)
            : null;
        OneUiFileExplorerDialog.Show(host, new FileExplorerOptions {
            Title = string.IsNullOrWhiteSpace(title) ? S["ExplorerTitle"] : title,
            Mode = ExplorerPickMode.SingleFile,
            InitialDirectory = ui.ShellState.store.LastExplorerDirectory,
            AllowedExtensions = allowed,
            AllowAllFiles = allowAllFiles,
            OnConfirm = paths => {
                if (paths != null && paths.Count > 0) {
                    ui.ShellState.store.LastExplorerDirectory = Path.GetDirectoryName(paths[0]) ?? "";
                    onSelected?.Invoke(paths[0]);
                }
            },
            OnFallbackSystemPicker = () => LaunchFilePicker(fallbackRequestCode, allowMultiple: false)
        });
    }

    public void LaunchFilePicker(int requestCode, bool allowMultiple) {
        Intent intent = new(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraAllowMultiple, allowMultiple);
        Host.StartActivityForResult(intent, requestCode);
    }

    public void ShowToast(string msg) {
        MainActivity host = Host;
        if (!string.IsNullOrEmpty(msg) && !ui.ShellState.uiDestroyed) {
            Toast.MakeText(host, msg, ToastLength.Short).Show();
        }
    }

    public void ShowTechnicalStreamDialog() {
        MainActivity host = Host;
        if (host.LoadedFile == null || ui.ShellState.selectedTrack == null) {
            ShowToast(S["ActiveSourceEmpty"]);
            return;
        }
        LinearLayout content = new(host) { Orientation = Orientation.Vertical };
        TextView pathTv = ui.Shell.Helpers.Label(host.LoadedFile.Path ?? "", 11f, OneUiTheme.TextMuted);
        pathTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(8));
        content.AddView(pathTv);

        string details = string.Join("\n", ui.ShellState.selectedTrack.Details.Select(d => $"• {d.property}: {d.value}"));
        TextView techTv = ui.Shell.Helpers.Label($"{ui.ShellState.selectedTrack.FormatHeader}\n\n{details}", 12f, OneUiTheme.TextSecondary);
        techTv.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(12));
        content.AddView(techTv);

        if (host.LoadedFile.Tracks.Count > 1) {
            TextView hdr = ui.Shell.Helpers.Label(S["SelectTrackHeader"], 12.5f, OneUiTheme.TextPrimary);
            hdr.Typeface = OneUiTheme.GetAppleFontBold(host);
            hdr.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(8));
            content.AddView(hdr);

            Android.App.Dialog activeDlg = null;
            for (int i = 0; i < host.LoadedFile.Tracks.Count; i++) {
                CavernizeTrack tr = host.LoadedFile.Tracks[i];
                bool isSel = tr == ui.ShellState.selectedTrack;
                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
                row.Background = isSel
                    ? OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.WithAlpha(ColAccent, 82), 14f)
                    : OneUiTheme.CreateRoundedDrawable(host, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                OneUiTheme.AttachRecoil(row, 0.98f);
                TextView nameTv = ui.Shell.Helpers.Label($"#{i + 1}: {tr}", 12.5f, isSel ? ColText : OneUiTheme.TextSecondary);
                nameTv.Typeface = isSel ? OneUiTheme.GetAppleFontBold(host) : OneUiTheme.GetAppleFontMedium(host);
                row.AddView(nameTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                row.Click += (_, _) => {
                    activeDlg?.Dismiss();
                    if (host.SelectedTrack != tr) {
                        host.SelectedTrack = tr;
                    }
                };
                content.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(6)
                });
            }
            activeDlg = OneUiModalDialog.Show(
                host,
                S["PlayerTechInfo"],
                customContent: content,
                icon: OneUiIconType.Info,
                iconBadgeColor: OneUiTheme.Tertiary,
                positiveText: S["CloseBtn"]);
            return;
        }

        OneUiModalDialog.Show(
            host,
            S["PlayerTechInfo"],
            customContent: content,
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.Tertiary,
            positiveText: S["CloseBtn"]);
    }

    public void SetExpandedWithAnimation(View panel, bool expanded) {
        if (panel == null) {
            return;
        }
        bool isCurrentlyVisible = panel.Visibility == ViewStates.Visible;
        if (isCurrentlyVisible == expanded) {
            return;
        }
        panel.Animate()?.Cancel();
        if (panel.Parent is ViewGroup vg) {
            Android.Transitions.TransitionSet ts = new();
            ts.SetOrdering(Android.Transitions.TransitionOrdering.Together);
            ts.AddTransition(new Android.Transitions.ChangeBounds());
            ts.AddTransition(new Android.Transitions.Fade());
            ts.SetDuration(240);
            ts.SetInterpolator(NavigationShellController.CreateOneUiEase());
            Android.Transitions.TransitionManager.BeginDelayedTransition(vg, ts);
        }
        panel.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
        panel.Alpha = 1f;
        panel.TranslationY = 0f;
    }

    public void LoadExternalSubtitleFromPath(string path) {
        MainActivity host = Host;
        if (string.IsNullOrEmpty(path)) return;
        Task.Run(() => {
            List<SubtitleCue> cues = SubtitleService.LoadFromFilePath(path);
            host.RunOnUiThread(() => {
                if (ui.ShellState.uiDestroyed) return;
                if (cues.Count == 0) {
                    ui.Shell.Helpers.ShowError(S["SubtitlesNoneFound"]);
                    return;
                }
                SubtitleTrackInfo imported = new() {
                    Id = "ext:" + path,
                    Title = Path.GetFileName(path),
                    ExternalFilePath = path
                };
                ui.ShellState.discoveredSubtitles.RemoveAll(s => string.Equals(s.Id, imported.Id, StringComparison.OrdinalIgnoreCase));
                ui.ShellState.discoveredSubtitles.Insert(0, imported);
                ui.ShellState.activeSubtitleTrackId = imported.Id;
                ui.ShellState.activeSubtitleCues = cues;
                ui.Music.Core.MusicVideoStage?.SetSubtitles(ui.ShellState.activeSubtitleCues);
                ui.Music.NowPlaying.RefreshBottomActionBarVisuals();
            });
        });
    }
}
