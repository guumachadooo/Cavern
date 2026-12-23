using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavern.Format;

using Cavernize.Logic.Models;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages background online cover/lyrics auto-enrichment and the interactive
/// online cover-art and synced-lyrics search modal.
/// </summary>
public sealed class MusicModalsOnlineController : IDisposable {
    static readonly Handler MainThreadHandler = Looper.MainLooper != null ? new Handler(Looper.MainLooper) : null;
    readonly MainUiContext ui;
    CancellationTokenSource onlineEnrichCts;

    MusicNowPlayingController NowPlayingCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicNowPlayingController(ui));

    public MusicModalsOnlineController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void StartBackgroundOnlineEnrichment(MediaArtworkMetadata meta) {
        if (meta == null) return;
        MainActivity host = ui.Host;
        bool needCover = !meta.HasEmbeddedArtwork;
        bool needLyrics = !meta.HasVideo && LyricsService.GetSyncTier(meta.Lyrics) < 2;
        CancellationTokenSource prevCts = Interlocked.Exchange(ref onlineEnrichCts, null);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
        if (!needCover && !needLyrics) {
            return;
        }
        int myGen = ++ui.MusicRefs.onlineEnrichGeneration;
        CancellationTokenSource myCts = new();
        onlineEnrichCts = myCts;
        CancellationToken ct = myCts.Token;
        MediaArtworkMetadata targetMeta = ReferenceEquals(ui.ShellState.currentMediaMeta, meta)
            ? ui.ShellState.currentMediaMeta
            : meta;
        Context appCtx = ui.AppContext;
        _ = Task.Run(async () => {
            try {
                try { Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background); } catch { }
                await Task.Delay(1500, ct).ConfigureAwait(false);
                if (!ui.IsUiAlive || myGen != ui.MusicRefs.onlineEnrichGeneration || !ReferenceEquals(ui.ShellState.currentMediaMeta, targetMeta)) {
                    return;
                }
                OnlineEnrichResult res = await OnlineMetadataService.AutoEnrichIfMissingAsync(appCtx, targetMeta, ct).ConfigureAwait(false);
                if (res == null || ct.IsCancellationRequested || !ui.IsUiAlive) {
                    DisposeBitmapSafe(res?.ArtworkBitmap);
                    return;
                }

                bool posted = MainThreadHandler?.Post(() => {
                    bool transferred = false;
                    try {
                        if (!ui.IsUiAlive || myGen != ui.MusicRefs.onlineEnrichGeneration || !ReferenceEquals(ui.ShellState.currentMediaMeta, targetMeta)) {
                            return;
                        }
                        bool changed = false;
                        if (res.ArtworkBitmap != null && MusicNowPlayingController.IsBitmapUsable(res.ArtworkBitmap)) {
                            if (targetMeta.ArtworkBitmap != null && !ReferenceEquals(targetMeta.ArtworkBitmap, res.ArtworkBitmap)) {
                                DisposeBitmapSafe(targetMeta.ArtworkBitmap);
                            }
                            targetMeta.ArtworkBitmap = res.ArtworkBitmap;
                            transferred = true;
                            targetMeta.HasEmbeddedArtwork = true;
                            MediaMetadataHelper.ExtractPalette(res.ArtworkBitmap, out Color p, out Color s);
                            targetMeta.PrimaryAccent = p;
                            targetMeta.SecondaryAccent = s;
                            changed = true;
                        }
                        if (res.Lyrics != null && res.Lyrics.HasLyrics) {
                            targetMeta.Lyrics = res.Lyrics;
                            changed = true;
                            ui.Sound.SpatialV42.NotifyLyricsMetadataUpdated();
                        }
                        if (changed) {
                            NowPlayingCtrl.RefreshMusicPlayerUi();
                            ui.MediaNotification?.UpdateMetadata(
                                targetMeta.Title,
                                string.IsNullOrWhiteSpace(targetMeta.Artist) ? "Cavernize 3D" : targetMeta.Artist,
                                targetMeta.Album ?? "",
                                ui.PlayerEngine?.TotalSeconds ?? 0,
                                targetMeta.ArtworkBitmap);
                        }
                    } finally {
                        if (!transferred) {
                            DisposeBitmapSafe(res.ArtworkBitmap);
                        }
                    }
                }) == true;
                if (!posted) {
                    DisposeBitmapSafe(res.ArtworkBitmap);
                }
            } catch (System.OperationCanceledException) {
                // Superseded by newer track load
            } catch (ObjectDisposedException) {
                // CTS disposed during rapid track switch
            } catch (Exception ex) {
                AppLogger.Warn($"Online auto-enrich: {ex.Message}");
            }
        });
    }

    public void ShowOnlineMetadataDialog() {
        MainActivity host = ui.Host;
        LinearLayout box = new(ui.Activity) { Orientation = Orientation.Vertical };

        EditText MakeModalInput(string initialText, string hint) {
            EditText et = new(ui.Activity) {
                Text = initialText ?? "",
                Hint = hint ?? "",
                TextSize = 13f
            };
            et.SetTextColor(ui.ColText);
            et.SetHintTextColor(ui.ColMuted);
            et.SetSingleLine(true);
            et.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(8));
            et.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
            return et;
        }

        string defTrack = OnlineMetadataService.CleanSearchTerm(
            !string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
                ? ui.ShellState.currentMediaMeta.Title
                : (host.LoadedFile != null ? Path.GetFileNameWithoutExtension(host.LoadedFile.Path) : ""));
        string defArtist = ui.ShellState.currentMediaMeta?.Artist ?? "";
        string defAlbum = ui.ShellState.currentMediaMeta?.Album ?? "";

        TextView trackLbl = ui.Shell.Helpers.Label(ui.S["OnlineTrackLabel"], 11f, OneUiTheme.TextMuted);
        trackLbl.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(3));
        box.AddView(trackLbl);
        EditText queryInput = MakeModalInput(defTrack, ui.S["OnlineSearchQueryHint"]);
        box.AddView(queryInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView artistLbl = ui.Shell.Helpers.Label(ui.S["OnlineArtistLabel"], 11f, OneUiTheme.TextMuted);
        artistLbl.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(3));
        box.AddView(artistLbl);
        EditText artistInput = MakeModalInput(defArtist, "");
        box.AddView(artistInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        TextView albumLbl = ui.Shell.Helpers.Label(ui.S["OnlineAlbumLabel"], 11f, OneUiTheme.TextMuted);
        albumLbl.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(3));
        box.AddView(albumLbl);
        EditText albumInput = MakeModalInput(defAlbum, "");
        box.AddView(albumInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        ui.Sound.PlayerTab.AddSwitchRow(box, ui.S["OnlineAutoBestSwitch"], ui.Store.OnlineAutoSelectBestMatch, v => ui.Store.OnlineAutoSelectBestMatch = v);

        LinearLayout resultsHost = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;

        void ApplyCoverCandidate(OnlineCoverCandidate c, string fallbackTitle, MediaArtworkMetadata targetMeta = null, AudioFile targetFile = null) {
            dlg?.Dismiss();
            targetMeta ??= ui.ShellState.currentMediaMeta;
            targetFile ??= host.LoadedFile;
            if (targetMeta == null || !ReferenceEquals(ui.ShellState.currentMediaMeta, targetMeta) || !ReferenceEquals(host.LoadedFile, targetFile)) {
                return;
            }
            string tName = !string.IsNullOrWhiteSpace(targetMeta.Title) ? targetMeta.Title : fallbackTitle;
            string arName = !string.IsNullOrWhiteSpace(targetMeta.Artist) ? targetMeta.Artist : c.Artist;
            string alName = !string.IsNullOrWhiteSpace(albumInput.Text) ? albumInput.Text.Trim()
                : (!string.IsNullOrWhiteSpace(targetMeta.Album) ? targetMeta.Album : c.Album);
            string pathOvr = targetMeta.SourceMediaPath ?? targetFile?.Path;
            bool autoPicked = ui.Store.OnlineAutoSelectBestMatch && c.IsExactMatch;
            Context appCtx = ui.AppContext;
            _ = Task.Run(async () => {
                try {
                    var (bmp, _) = await OnlineMetadataService.DownloadAndCacheCoverAsync(
                        appCtx, c.ImageUrl, tName, arName, alName, filePathOverride: pathOvr).ConfigureAwait(false);
                    if (!ui.IsUiAlive) {
                        DisposeBitmapSafe(bmp);
                        return;
                    }
                    bool posted = MainThreadHandler?.Post(() => {
                        bool transferred = false;
                        try {
                            if (!ui.IsUiAlive ||
                                ui.ShellState.currentMediaMeta == null ||
                                !ReferenceEquals(ui.ShellState.currentMediaMeta, targetMeta) ||
                                !ReferenceEquals(host.LoadedFile, targetFile) ||
                                !MusicNowPlayingController.IsBitmapUsable(bmp)) {
                                return;
                            }
                            if (!string.IsNullOrEmpty(pathOvr)) {
                                MediaLibraryService.InvalidateThumbCache(pathOvr);
                            }
                            Bitmap oldBmp = targetMeta.ArtworkBitmap;
                            if (oldBmp != null && !ReferenceEquals(oldBmp, bmp)) {
                                DisposeBitmapSafe(oldBmp);
                            }
                            targetMeta.ArtworkBitmap = bmp;
                            transferred = true;
                            targetMeta.HasEmbeddedArtwork = true;
                            MediaMetadataHelper.ExtractPalette(bmp, out Color p, out Color s);
                            targetMeta.PrimaryAccent = p;
                            targetMeta.SecondaryAccent = s;
                            NowPlayingCtrl.RefreshMusicPlayerUi();
                            if (ui.Music.Core.IsLibrarySectionOpen) {
                                ui.Music.LibraryViews.RenderLibraryView();
                            }
                            ui.MediaNotification?.UpdateMetadata(
                                targetMeta.Title ?? tName,
                                string.IsNullOrWhiteSpace(arName) ? "Cavernize 3D" : arName,
                                alName ?? "",
                                ui.PlayerEngine?.TotalSeconds ?? 0,
                                bmp);
                            string msg = autoPicked
                                ? string.Format(ui.S["OnlineAutoBestAppliedCover"], c.Source, c.Artist, c.Title)
                                : ui.S["OnlineAppliedCover"];
                            Toast.MakeText(ui.Activity, msg, ToastLength.Short).Show();
                        } finally {
                            if (!transferred) {
                                DisposeBitmapSafe(bmp);
                            }
                        }
                    }) == true;
                    if (!posted) {
                        DisposeBitmapSafe(bmp);
                    }
                } catch (Exception ex) {
                    AppLogger.Warn($"ApplyCoverCandidate failed: {ex.Message}");
                }
            });
        }

        void ApplyLyricsCandidate(OnlineLyricsCandidate c, bool autoPicked, MediaArtworkMetadata targetMeta = null, AudioFile targetFile = null) {
            dlg?.Dismiss();
            targetMeta ??= ui.ShellState.currentMediaMeta;
            targetFile ??= host.LoadedFile;
            if (!ui.IsUiAlive || targetMeta == null || !ReferenceEquals(ui.ShellState.currentMediaMeta, targetMeta) || !ReferenceEquals(host.LoadedFile, targetFile)) {
                return;
            }
            string tName = !string.IsNullOrWhiteSpace(targetMeta.Title) ? targetMeta.Title : c.TrackName;
            string arName = !string.IsNullOrWhiteSpace(targetMeta.Artist) ? targetMeta.Artist : c.ArtistName;
            Context appCtx = ui.AppContext;
            string lyricsContent = c.BestContent;
            _ = Task.Run(() => {
                try {
                    OnlineMetadataService.SaveLyricsToCache(appCtx, tName, arName, lyricsContent);
                } catch (Exception ex) {
                    AppLogger.Warn($"SaveLyricsToCache failed: {ex.Message}");
                }
            });
            LyricsDocument doc = LyricsService.ParseLyricsText(c.BestContent, c.Source);
            targetMeta.Lyrics = doc;
            ui.Sound.SpatialV42.NotifyLyricsMetadataUpdated();
            NowPlayingCtrl.RefreshMusicPlayerUi();
            NowPlayingCtrl.SetPlayerStageMode(CavernizeAndroid.Ui.PlayerStageMode.Lyrics);
            string msg = autoPicked
                ? string.Format(ui.S["OnlineAutoBestAppliedLyrics"], c.Source, c.ArtistName, c.TrackName)
                : ui.S["OnlineAppliedLyrics"];
            Toast.MakeText(ui.Activity, msg, ToastLength.Short).Show();
        }

        static int GetCandidateRiskPct(OnlineLyricsCandidate c) {
            double raw = c.MatchRiskScore;
            if ((raw > 0.0 && raw < 1.0) || (raw == 1.0 && !c.IsExactMatch && c.MatchScore < 200)) {
                return Math.Clamp((int)Math.Round(raw * 100.0), 0, 100);
            }
            return Math.Clamp((int)Math.Round(raw), 0, 100);
        }

        TextView MakeCandidateBadgePill(string text, Color accent) {
            TextView pill = ui.Shell.Helpers.Label(text, 10f, accent);
            pill.SetTypeface(OneUiTheme.GetAppleFontSemibold(ui.Activity), TypefaceStyle.Bold);
            pill.SetIncludeFontPadding(false);
            pill.SetSingleLine(true);
            pill.Ellipsize = TextUtils.TruncateAt.End;
            pill.SetPadding(ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(3));
            pill.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(accent, 34), 999f, OneUiTheme.WithAlpha(accent, 118), 0.8f);
            return pill;
        }

        void RunCoverSearch() {
            string searchTitle = queryInput.Text?.Trim() ?? "";
            string searchArtist = artistInput.Text?.Trim() ?? "";
            string searchAlbum = albumInput.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(searchTitle) && string.IsNullOrEmpty(searchAlbum)) return;
            resultsHost.RemoveAllViews();
            resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineSearching"], 12f, OneUiTheme.PeachText));

            bool isVid = ui.ShellState.currentMediaMeta?.HasVideo == true;
            string q = string.IsNullOrWhiteSpace(searchTitle) ? searchAlbum : searchTitle;
            MediaArtworkMetadata targetMeta = ui.ShellState.currentMediaMeta;
            AudioFile targetFile = host.LoadedFile;

            _ = Task.Run(async () => {
                try {
                    List<OnlineCoverCandidate> covers = await OnlineMetadataService.SearchCoverCandidatesAsync(
                        q, searchArtist, searchAlbum, isVid).ConfigureAwait(false);
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        resultsHost.RemoveAllViews();
                        if (covers.Count == 0) {
                            resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineNoResults"], 12f, ui.ColMuted));
                            return;
                        }

                        OnlineCoverCandidate exactBest = ui.Store.OnlineAutoSelectBestMatch
                            ? covers.FirstOrDefault(c => c.IsExactMatch)
                            : null;
                        if (exactBest != null) {
                            ApplyCoverCandidate(exactBest, q, targetMeta, targetFile);
                            return;
                        }

                        if (ui.Store.OnlineAutoSelectBestMatch) {
                            TextView hint = ui.Shell.Helpers.Label(ui.S["OnlineNoExactFallback"], 11.5f, OneUiTheme.PeachText);
                            hint.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
                            resultsHost.AddView(hint);
                        }

                        foreach (OnlineCoverCandidate c in covers) {
                            LinearLayout row = ui.Shell.Helpers.HRow();
                            row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                            row.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                            OneUiTheme.AttachRecoil(row, 0.97f);

                            LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                            string exactTag = c.IsExactMatch ? ui.S["OnlineExactMatchBadge"] : "";
                            TextView t1 = ui.Shell.Helpers.Label($"{c.Title}{exactTag}", 12.5f, ui.ColText);
                            t1.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
                            TextView t2 = ui.Shell.Helpers.Label($"{c.Artist} • {c.Album} ({c.Source})", 11f, c.IsExactMatch ? OneUiTheme.PrimaryHigh : OneUiTheme.TextMuted);
                            col.AddView(t1);
                            col.AddView(t2);
                            row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                            row.Click += (_, _) => ApplyCoverCandidate(c, q, targetMeta, targetFile);
                            resultsHost.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                                BottomMargin = ui.Shell.Helpers.Dp(6)
                            });
                        }
                    });
                } catch (Exception ex) {
                    AppLogger.Warn($"RunCoverSearch failed: {ex.Message}");
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        resultsHost.RemoveAllViews();
                        resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineNoResults"], 12f, ui.ColMuted));
                    });
                }
            });
        }

        void RunLyricsSearch() {
            string titleArg = queryInput.Text?.Trim() ?? "";
            string artistArg = artistInput.Text?.Trim() ?? "";
            string albumArg = albumInput.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(titleArg)) return;
            resultsHost.RemoveAllViews();
            resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineSearching"], 12f, OneUiTheme.PeachText));

            double durArg = ui.PlayerEngine?.TotalSeconds ?? 0;
            MediaArtworkMetadata targetMeta = ui.ShellState.currentMediaMeta;
            AudioFile targetFile = host.LoadedFile;

            _ = Task.Run(async () => {
                try {
                    List<OnlineLyricsCandidate> cands = await OnlineMetadataService.SearchLyricsAsync(
                        titleArg, artistArg, albumArg, expectedDurationSec: durArg).ConfigureAwait(false);
                    if (cands.Count == 0 && (!string.IsNullOrEmpty(artistArg) || !string.IsNullOrEmpty(albumArg))) {
                        cands = await OnlineMetadataService.SearchLyricsAsync(titleArg, "", "", expectedDurationSec: durArg).ConfigureAwait(false);
                    }
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        resultsHost.RemoveAllViews();
                        if (cands.Count == 0) {
                            resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineNoResults"], 12f, ui.ColMuted));
                            return;
                        }

                        OnlineLyricsCandidate exactBest = ui.Store.OnlineAutoSelectBestMatch
                            ? (cands.FirstOrDefault(c => (c.IsSyllableSynced || c.IsSynced) && (c.IsExactMatch || GetCandidateRiskPct(c) <= 25))
                               ?? cands.FirstOrDefault(c => c.IsExactMatch))
                            : null;
                        if (exactBest != null) {
                            ApplyLyricsCandidate(exactBest, autoPicked: true, targetMeta, targetFile);
                            return;
                        }

                        if (ui.Store.OnlineAutoSelectBestMatch) {
                            TextView hint = ui.Shell.Helpers.Label(ui.S["OnlineNoExactFallback"], 11.5f, OneUiTheme.PeachText);
                            hint.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
                            resultsHost.AddView(hint);
                        }

                        foreach (OnlineLyricsCandidate c in cands) {
                            LinearLayout row = ui.Shell.Helpers.HRow();
                            row.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
                            row.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                            OneUiTheme.AttachRecoil(row, 0.97f);

                            LinearLayout col = new(ui.Activity) { Orientation = Orientation.Vertical };
                            string exactTag = c.IsExactMatch ? ui.S["OnlineExactMatchBadge"] : "";
                            TextView t1 = ui.Shell.Helpers.Label($"{c.TrackName} — {c.ArtistName}{exactTag}", 12.5f, ui.ColText);
                            t1.SetTypeface(OneUiTheme.GetAppleFontBold(ui.Activity), TypefaceStyle.Bold);
                            col.AddView(t1);

                            LinearLayout badgeRow = ui.Shell.Helpers.HRow();
                            badgeRow.SetPadding(0, ui.Shell.Helpers.Dp(4), 0, ui.Shell.Helpers.Dp(3));
                            string tierText = c.IsSyllableSynced
                                ? string.Format(ui.S["OnlineSyllableLyricsBadge"], c.Source)
                                : (c.IsSynced
                                    ? string.Format(ui.S["OnlineSyncedLyricsBadge"], c.Source)
                                    : string.Format(ui.S["OnlinePlainLyricsBadge"], c.Source));
                            Color tierColor = c.IsSyllableSynced
                                ? OneUiTheme.IconSystemInfo
                                : (c.IsSynced ? OneUiTheme.PrimaryHigh : OneUiTheme.TextMuted);
                            badgeRow.AddView(MakeCandidateBadgePill(tierText, tierColor),
                                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });

                            int riskPct = GetCandidateRiskPct(c);
                            int confPct = Math.Clamp(100 - riskPct, 0, 100);
                            string riskText = riskPct <= 20
                                ? string.Format(ui.S["OnlineRiskLowBadge"], confPct)
                                : (riskPct <= 50
                                    ? string.Format(ui.S["OnlineRiskMedBadge"], confPct)
                                    : string.Format(ui.S["OnlineRiskHighBadge"], confPct));
                            Color riskColor = riskPct <= 20
                                ? OneUiTheme.FunctionalGreen
                                : (riskPct <= 50 ? OneUiTheme.PeachText : OneUiTheme.FunctionalOrange);
                            badgeRow.AddView(MakeCandidateBadgePill(riskText, riskColor),
                                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
                            col.AddView(badgeRow);

                            string durTag = c.DurationSec > 1 ? $" • {TimeSpan.FromSeconds(c.DurationSec):mm\\:ss}" : "";
                            string subLine = !string.IsNullOrWhiteSpace(c.AlbumName) ? $"{c.AlbumName}{durTag}" : durTag.TrimStart(' ', '•');
                            if (!string.IsNullOrWhiteSpace(subLine)) {
                                TextView t2 = ui.Shell.Helpers.Label(subLine, 11f, OneUiTheme.TextMuted);
                                col.AddView(t2);
                            }
                            if (!string.IsNullOrWhiteSpace(c.MatchRiskNotes)) {
                                TextView riskNoteTv = ui.Shell.Helpers.Label(c.MatchRiskNotes, 10.5f, riskPct > 50 ? OneUiTheme.FunctionalOrange : OneUiTheme.TextMuted);
                                riskNoteTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, 0);
                                col.AddView(riskNoteTv);
                            }
                            row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

                            row.Click += (_, _) => ApplyLyricsCandidate(c, autoPicked: false, targetMeta, targetFile);
                            resultsHost.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                                BottomMargin = ui.Shell.Helpers.Dp(6)
                            });
                        }
                    });
                } catch (Exception ex) {
                    AppLogger.Warn($"RunLyricsSearch failed: {ex.Message}");
                    ui.RunOnUiThreadSafe(() => {
                        if (!ui.IsUiAlive) return;
                        resultsHost.RemoveAllViews();
                        resultsHost.AddView(ui.Shell.Helpers.Label(ui.S["OnlineNoResults"], 12f, ui.ColMuted));
                    });
                }
            });
        }

        if (ui.ShellState.currentMediaMeta?.Lyrics is { HasLyrics: true } curLyr) {
            string curSrc = string.IsNullOrWhiteSpace(curLyr.SourceLabel) ? ui.S["OnlineLyricsSourceLocal"] : curLyr.SourceLabel;
            Color bannerAccent = curLyr.IsSyllableSynced
                ? OneUiTheme.IconSystemInfo
                : (curLyr.IsSynced ? OneUiTheme.PrimaryHigh : OneUiTheme.PeachText);
            string bannerText = curLyr.IsSyllableSynced
                ? string.Format(ui.S["OnlineCurrentLyricsSyllableBanner"], curSrc)
                : (curLyr.IsSynced
                    ? string.Format(ui.S["OnlineCurrentLyricsLineBanner"], curSrc)
                    : string.Format(ui.S["OnlineCurrentLyricsPlainBanner"], curSrc));

            LinearLayout curLyrBanner = ui.Shell.Helpers.HRow();
            curLyrBanner.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(8));
            curLyrBanner.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, OneUiTheme.WithAlpha(bannerAccent, 24), 12f, OneUiTheme.WithAlpha(bannerAccent, 110), 0.9f);
            TextView curLyrTv = ui.Shell.Helpers.Label(bannerText, 11.2f, bannerAccent);
            curLyrBanner.AddView(curLyrTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (!curLyr.IsSyllableSynced) {
                TextView upgPill = MakeCandidateBadgePill(ui.S["OnlineUpgradeLyricsBtn"], bannerAccent);
                curLyrBanner.AddView(upgPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = ui.Shell.Helpers.Dp(8) });
                OneUiTheme.AttachRecoil(curLyrBanner, 0.97f);
                curLyrBanner.Click += (_, _) => RunLyricsSearch();
            }
            box.AddView(curLyrBanner, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        }

        LinearLayout actionBtns = ui.Shell.Helpers.HRow();
        actionBtns.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(10));
        Button findCoverBtn = ui.Shell.Helpers.PrimaryButton(ui.S["OnlineCoverBtn"], RunCoverSearch);
        Button findLyricsBtn = ui.Shell.Helpers.PillButton(ui.S["OnlineLyricsBtn"], RunLyricsSearch);
        actionBtns.AddView(findCoverBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
        actionBtns.AddView(findLyricsBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        box.AddView(actionBtns);
        box.AddView(resultsHost);

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["OnlineSearchTitle"],
            null,
            icon: OneUiIconType.Globe,
            iconBadgeColor: ui.ColAccent,
            positiveText: ui.S["DismissBtn"],
            customContent: box);
    }

    static void DisposeBitmapSafe(Bitmap bmp) {
        if (bmp == null) return;
        try {
            if (bmp.Handle != IntPtr.Zero && !bmp.IsRecycled) {
                bmp.Dispose();
            }
        } catch { }
    }

    public void Dispose() {
        CancellationTokenSource prevCts = Interlocked.Exchange(ref onlineEnrichCts, null);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
    }
}
