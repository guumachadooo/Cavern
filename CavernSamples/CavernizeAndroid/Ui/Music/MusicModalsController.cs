using Android.App;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages Now Playing playback control synchronization and track/audio-spec inspection dialogs
/// (Audio Spec with A/B comparison, LGSR telemetry, scientific quality analysis, and multi-track selector).
/// </summary>
public sealed class MusicModalsController {
    readonly MainUiContext ui;

    MusicNowPlayingController NowPlayingCtrl =>
        ui.Controllers.GetOrCreate(() => new MusicNowPlayingController(ui));

    public MusicModalsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void ShowAudioSpecDialog() {
        MainActivity host = ui.Host;
        CavernizeTrack active = ui.Media.Binding.GetActiveTrack();
        if (host.LoadedFile == null || active == null) {
            ui.Shell.Explorer.ShowToast(ui.S["ActiveSourceEmpty"]);
            return;
        }

        LinearLayout box = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;
        bool dialogOpen = true;

        Typeface sfBold = OneUiTheme.GetAppleFontBold(ui.Activity);
        Typeface sfSemi = OneUiTheme.GetAppleFontSemibold(ui.Activity);

        LgsrDiagnostics lgsrDiag = ui.PlayerEngine?.LgsrDiagnostics ?? LgsrDiagnostics.Default;
        bool twinSynced = lgsrDiag.State == LosslessTwinVerificationState.Synced;
        bool spatialActive = !twinSynced && (
            ui.Store.HeadphoneVirtualizer ||
            ui.Store.CavernizeUpmix ||
            ui.Store.MatrixUpmixing ||
            ui.PlayerEngine?.IsLiveNeuralStemPlaybackActive == true);

        TextView abStateTv = null;
        TextView twinPill = null;

        // 0. Prominent Segmented A/B Comparison Header: [A: Original | B: ATMOS+FLAC / Spatial 3D]
        if (twinSynced || spatialActive) {
            LinearLayout abHeaderCard = new(ui.Activity) { Orientation = Orientation.Vertical };
            abHeaderCard.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
            abHeaderCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

            LinearLayout abSegWrap = new(ui.Activity) {
                Orientation = Orientation.Horizontal,
                BaselineAligned = false
            };
            abSegWrap.SetPadding(ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(3));
            abSegWrap.Background = OneUiTheme.CreateRoundedDrawable(
                ui.Activity, Color.Argb(34, 255, 255, 255), 999f, Color.Argb(44, 255, 255, 255), 0.9f);

            TextView segOriginal = new(ui.Activity) {
                Text = ui.S["AudioSpecAbOriginalSeg"],
                TextSize = 11.5f,
                Gravity = GravityFlags.Center
            };
            segOriginal.SetTypeface(sfBold, TypefaceStyle.Bold);
            segOriginal.SetIncludeFontPadding(false);
            segOriginal.SetSingleLine(true);
            segOriginal.Ellipsize = TextUtils.TruncateAt.End;
            segOriginal.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
            OneUiTheme.AttachRecoil(segOriginal, 0.95f);

            TextView segMaster = new(ui.Activity) {
                Text = twinSynced ? ui.S["AudioSpecAbTwinSeg"] : ui.S["AudioSpecAbSpatialSeg"],
                TextSize = 11.5f,
                Gravity = GravityFlags.Center
            };
            segMaster.SetTypeface(sfBold, TypefaceStyle.Bold);
            segMaster.SetIncludeFontPadding(false);
            segMaster.SetSingleLine(true);
            segMaster.Ellipsize = TextUtils.TruncateAt.End;
            segMaster.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(7));
            OneUiTheme.AttachRecoil(segMaster, 0.95f);

            abSegWrap.AddView(segOriginal, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            abSegWrap.AddView(segMaster, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            abHeaderCard.AddView(abSegWrap, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

            abStateTv = ui.Shell.Helpers.Label("", 11.2f, OneUiTheme.TextSecondary);
            abStateTv.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(2), 0);
            abHeaderCard.AddView(abStateTv);

            void RefreshAbHeaderVisuals() {
                bool listeningOriginal = twinSynced
                    ? (ui.PlayerEngine?.LgsrBypassed ?? false)
                    : !ui.Store.HeadphoneVirtualizer;

                segOriginal.Background = listeningOriginal
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.PeachText, 999f)
                    : null;
                segOriginal.SetTextColor(listeningOriginal ? Color.Rgb(16, 18, 26) : OneUiTheme.TextSecondary);

                Color masterBg = twinSynced ? OneUiTheme.IconSystemInfo : OneUiTheme.PrimaryHigh;
                segMaster.Background = !listeningOriginal
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, masterBg, 999f)
                    : null;
                segMaster.SetTextColor(!listeningOriginal ? Color.Rgb(16, 18, 26) : OneUiTheme.TextSecondary);

                if (twinSynced) {
                    abStateTv.Text = listeningOriginal ? ui.S["AudioSpecLgsrAbOriginalHint"] : ui.S["AudioSpecLgsrAbRestoredHint"];
                    abStateTv.SetTextColor(listeningOriginal ? OneUiTheme.PeachText : OneUiTheme.IconSystemInfo);
                    if (twinPill != null) {
                        twinPill.Text = listeningOriginal ? ui.S["AudioSpecAtmosAbBadge"] : ui.S["AudioSpecAtmosFlacBadge"];
                        twinPill.Background = OneUiTheme.CreateRoundedDrawable(
                            ui.Activity, listeningOriginal ? OneUiTheme.PeachText : OneUiTheme.IconSystemInfo, 99f);
                    }
                } else {
                    abStateTv.Text = listeningOriginal ? ui.S["AudioSpecAbSpatialOffHint"] : ui.S["AudioSpecAbSpatialOnHint"];
                    abStateTv.SetTextColor(listeningOriginal ? OneUiTheme.PeachText : OneUiTheme.PrimaryHigh);
                }
            }

            void SelectAbMode(bool wantOriginal) {
                if (twinSynced) {
                    if (ui.PlayerEngine == null) {
                        return;
                    }
                    ui.PlayerEngine.LgsrBypassed = wantOriginal;
                    RefreshAbHeaderVisuals();
                    NowPlayingCtrl.UpdateSpatialBadgePillVisuals();
                    ui.Settings.NeuralCache.RefreshLgsrUi();
                    ui.Sound.XRay.RefreshSpatialXRayHud();
                } else {
                    ui.Shell.SpatialCoord.SetHeadphoneVirtualizerState(!wantOriginal);
                    NowPlayingCtrl.UpdateSpatialBadgePillVisuals();
                    RefreshAbHeaderVisuals();
                }
            }

            segOriginal.Click += (_, _) => SelectAbMode(wantOriginal: true);
            segMaster.Click += (_, _) => SelectAbMode(wantOriginal: false);
            RefreshAbHeaderVisuals();

            box.AddView(abHeaderCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(8)
            });
        }

        // 1. Primary Format & Spatial Engine Summary Card (read-only binaural engine line, no redundant profile button)
        LinearLayout specCard = new(ui.Activity) { Orientation = Orientation.Vertical };
        specCard.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
        specCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

        TextView fmtHdr = ui.Shell.Helpers.Label(active.FormatHeader, 14f, ui.ColText);
        fmtHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
        specCard.AddView(fmtHdr);

        int beds = ui.TrackSourceItems.Count(x => x.IsBed);
        int objs = ui.TrackSourceItems.Count(x => x.IsDynamicObject);
        int srHz = ui.PlayerEngine?.OutputSampleRate ?? 48000;
        string spatialLine = objs > 0
            ? string.Format(ui.S["AudioSpecSpatialChObjsFmt"], beds, objs, srHz)
            : string.Format(ui.S["AudioSpecChannelsFmt"], beds, srHz);
        TextView spatialTv = ui.Shell.Helpers.Label(spatialLine, 12f, OneUiTheme.PrimaryHigh);
        spatialTv.SetTypeface(sfSemi, TypefaceStyle.Bold);
        spatialTv.SetPadding(0, ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(4));
        specCard.AddView(spatialTv);

        TextView binLineTv = ui.Shell.Helpers.Label($"• {ui.S["BinauralProfileActive"]}: {BinauralProfileService.GetActiveDisplayTitle(ui.Store, ui.S)}", 11.5f, OneUiTheme.TextSecondary);
        specCard.AddView(binLineTv);

        foreach (var d in active.Details.Take(6)) {
            TextView dTv = ui.Shell.Helpers.Label($"• {d.property}: {d.value}", 11.5f, OneUiTheme.TextSecondary);
            specCard.AddView(dTv);
        }
        box.AddView(specCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 2. Scientific Audio Quality Analysis Card (True/Fake 24-bit, FFT cutoff, Dynamic Range, Clipping)
        string activePath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile.Path ?? "";
        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        LibraryTrackItem libItem = snap?.Tracks?.FirstOrDefault(t => string.Equals(t.FilePath, activePath, StringComparison.OrdinalIgnoreCase))
            ?? new LibraryTrackItem {
                FilePath = activePath,
                FormatBadge = Path.GetExtension(activePath).TrimStart('.').ToUpperInvariant(),
                AudioBadge = active.FormatHeader,
                ChannelCount = beds + objs,
                IsSpatial = objs > 0,
                FileSizeBytes = File.Exists(activePath) ? new FileInfo(activePath).Length : 0,
                LastModifiedTicks = File.Exists(activePath) ? File.GetLastWriteTimeUtc(activePath).Ticks : 0
            };

        LinearLayout qualCard = new(ui.Activity) { Orientation = Orientation.Vertical };
        qualCard.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
        qualCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

        void PopulateQualCard(bool triggerBackground) {
            qualCard.RemoveAllViews();
            AudioQualityReport qReport = AudioQualityAnalyzer.EvaluateFast(libItem, ui.Activity);
            string tierName = qReport.Category switch {
                AudioTierCategory.Atmos => ui.S["TierAtmos"],
                AudioTierCategory.Surround => ui.S["TierSurround"],
                _ => ui.S["TierStereo"]
            };
            TextView qualHdr = ui.Shell.Helpers.Label($"{tierName} • {string.Format(ui.S["QualityScoreLabel"], (int)Math.Round(qReport.Score))}", 12.5f, OneUiTheme.PeachText);
            qualHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
            qualHdr.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
            qualCard.AddView(qualHdr);

            if (qReport.DeepAnalyzed) {
                if (qReport.EffectiveBitDepth > 0) {
                    string bitStr = qReport.IsFake24Bit
                        ? ui.S["QualityFake24BitWarn"]
                        : (qReport.EffectiveBitDepth >= 20
                            ? string.Format(ui.S["QualityTrue24BitOk"], qReport.EffectiveBitDepth)
                            : string.Format(ui.S["QualityEffectiveBits"], qReport.EffectiveBitDepth));
                    Color bitCol = qReport.IsFake24Bit ? OneUiTheme.FunctionalRedFill : OneUiTheme.TextSecondary;
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {bitStr}", 11.5f, bitCol));
                }
                if (qReport.SpectralCutoffHz > 0) {
                    string cutStr = string.Format(ui.S["QualitySpectralCutoff"], (qReport.SpectralCutoffHz / 1000.0).ToString("0.0"));
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {cutStr}", 11.5f, OneUiTheme.TextSecondary));
                }
                if (qReport.IsFakeLossless) {
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {ui.S["QualityFakeLosslessWarn"]}", 11.5f, OneUiTheme.FunctionalRedFill));
                } else if (qReport.IsUpsampledHiRes) {
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {ui.S["QualityUpsampledHiResWarn"]}", 11.5f, OneUiTheme.PeachText));
                }
                if (qReport.DynamicRangeDb > 0.5) {
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["QualityDynamicRange"], qReport.DynamicRangeDb.ToString("0.0"))}", 11.5f, OneUiTheme.TextSecondary));
                }
                if (qReport.ClippedPercent >= 0.05) {
                    qualCard.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["QualityClippingWarn"], qReport.ClippedPercent.ToString("0.00"))}", 11.5f, OneUiTheme.FunctionalRedFill));
                }
            } else {
                TextView pendingTv = ui.Shell.Helpers.Label(triggerBackground ? ui.S["QualityAnalyzing"] : ui.S["QualityFastOnlyNote"], 11.5f, OneUiTheme.TextMuted);
                qualCard.AddView(pendingTv);
                if (triggerBackground) {
                    string ffLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
                    AudioQualityAnalyzer.AnalyzeVariantsInBackground(ui.Activity, [libItem], ffLoc, () => {
                        ui.Activity.RunOnUiThread(() => {
                            if (ui.ShellState.uiDestroyed || !dialogOpen || dlg == null || !dlg.IsShowing) {
                                return;
                            }
                            PopulateQualCard(triggerBackground: false);
                        });
                    });
                }
            }
        }
        PopulateQualCard(triggerBackground: true);

        box.AddView(qualCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = ui.Shell.Helpers.Dp(8)
        });

        // 2B. W09/W14 Universal Lossless Twin & LGSR Status Card + Collapsible Pro Signal Telemetry
        if (lgsrDiag.State != LosslessTwinVerificationState.None) {
            LinearLayout lgsrCard = new(ui.Activity) { Orientation = Orientation.Vertical };
            lgsrCard.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 16f, OneUiTheme.BorderSubtle, 1f);
            lgsrCard.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));

            LinearLayout lgsrHdrRow = ui.Shell.Helpers.HRow();
            lgsrHdrRow.SetPadding(0, 0, 0, ui.Shell.Helpers.Dp(4));
            TextView lgsrHdr = ui.Shell.Helpers.Label(ui.S["AudioSpecLgsrHeader"], 12.5f, OneUiTheme.IconSystemInfo);
            lgsrHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
            lgsrHdr.SetSingleLine(true);
            lgsrHdr.Ellipsize = TextUtils.TruncateAt.End;
            lgsrHdrRow.AddView(lgsrHdr, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            if (twinSynced) {
                twinPill = new TextView(ui.Activity) {
                    Text = ui.PlayerEngine.LgsrBypassed ? ui.S["AudioSpecAtmosAbBadge"] : ui.S["AudioSpecAtmosFlacBadge"],
                    TextSize = 10f,
                    Gravity = GravityFlags.Center
                };
                twinPill.SetTypeface(sfBold, TypefaceStyle.Bold);
                twinPill.SetSingleLine(true);
                twinPill.SetPadding(ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(3), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(3));
                twinPill.SetTextColor(Color.Rgb(14, 18, 26));
                twinPill.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity,
                    ui.PlayerEngine.LgsrBypassed ? OneUiTheme.PeachText : OneUiTheme.IconSystemInfo,
                    99f);
                lgsrHdrRow.AddView(twinPill, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                    LeftMargin = ui.Shell.Helpers.Dp(6)
                });
                lgsrCard.AddView(lgsrHdrRow);

                string twinLabel = string.IsNullOrEmpty(lgsrDiag.TwinFormatSummary)
                    ? lgsrDiag.TwinFileName
                    : $"{lgsrDiag.TwinFormatSummary} • {lgsrDiag.TwinFileName}";
                lgsrCard.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["AudioSpecLgsrActive"], twinLabel)}", 11.5f, ui.ColText));

                // Collapsible Pro Signal Telemetry disclosure (DriftPpm, Coherence, EnvelopeLock)
                bool telemetryExpanded = false;
                LinearLayout telemetryToggleRow = ui.Shell.Helpers.HRow();
                telemetryToggleRow.SetPadding(ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(8), ui.Shell.Helpers.Dp(6));
                telemetryToggleRow.Background = OneUiTheme.CreateRoundedDrawable(
                    ui.Activity, Color.Argb(24, 255, 255, 255), 12f, Color.Argb(36, 255, 255, 255), 0.8f);
                OneUiTheme.AttachRecoil(telemetryToggleRow, 0.97f);

                TextView telemetryTitle = ui.Shell.Helpers.Label(ui.S["AudioSpecProTelemetryToggle"], 11.2f, OneUiTheme.TextSecondary);
                telemetryTitle.SetTypeface(sfSemi, TypefaceStyle.Bold);
                telemetryTitle.SetSingleLine(true);
                telemetryTitle.Ellipsize = TextUtils.TruncateAt.End;
                OneUiIconView telemetryChevron = new(ui.Activity, OneUiIconType.ChevronDown, OneUiTheme.TextMuted);
                telemetryToggleRow.AddView(telemetryTitle, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = ui.Shell.Helpers.Dp(6) });
                telemetryToggleRow.AddView(telemetryChevron, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(14)));

                LinearLayout telemetryBody = new(ui.Activity) {
                    Orientation = Orientation.Vertical,
                    Visibility = ViewStates.Gone
                };
                telemetryBody.SetPadding(ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6), ui.Shell.Helpers.Dp(2), 0);
                telemetryBody.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["AudioSpecLgsrSync"], lgsrDiag.SyncOffsetMs, lgsrDiag.DriftPpm, lgsrDiag.SyncConfidence * 100f)}", 11.2f, OneUiTheme.TextSecondary));
                telemetryBody.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["AudioSpecLgsrBands"], lgsrDiag.CouplingStartHz / 1000f, lgsrDiag.SpxStartHz / 1000f, lgsrDiag.AverageCoherence * 100f)}", 11.2f, OneUiTheme.TextSecondary));
                telemetryBody.AddView(ui.Shell.Helpers.Label($"• {string.Format(ui.S["AudioSpecLgsrGuards"], lgsrDiag.DynamicEnvelopeLockDb, lgsrDiag.ClippingGuardActive ? ui.S["StatusOnTag"] : "OK")}", 11.2f, OneUiTheme.TextSecondary));

                telemetryToggleRow.Click += (_, _) => {
                    telemetryExpanded = !telemetryExpanded;
                    telemetryBody.Visibility = telemetryExpanded ? ViewStates.Visible : ViewStates.Gone;
                    telemetryChevron.IconType = telemetryExpanded ? OneUiIconType.ChevronUp : OneUiIconType.ChevronDown;
                };

                lgsrCard.AddView(telemetryToggleRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    TopMargin = ui.Shell.Helpers.Dp(6)
                });
                lgsrCard.AddView(telemetryBody);
            } else {
                lgsrCard.AddView(lgsrHdrRow);
                string stateMsg = lgsrDiag.State switch {
                    LosslessTwinVerificationState.Searching => ui.S["LgsrStatusSearching"],
                    LosslessTwinVerificationState.BypassedAlreadyLossless => ui.S["LgsrStatusBypassedLossless"],
                    LosslessTwinVerificationState.BypassedFakeLossless => ui.S["LgsrStatusBypassedFake"],
                    _ => ui.S["LgsrStatusBypassedLowConf"]
                };
                lgsrCard.AddView(ui.Shell.Helpers.Label($"• {stateMsg}", 11.5f, OneUiTheme.TextSecondary));

                if (lgsrDiag.State != LosslessTwinVerificationState.BypassedAlreadyLossless) {
                    LinearLayout rescanRow = ui.Shell.Helpers.HRow();
                    rescanRow.SetPadding(0, ui.Shell.Helpers.Dp(6), 0, 0);
                    Button rescanBtn = ui.Shell.Helpers.PillButton(ui.S["LgsrRescanTwinBtn"], () => {
                        ui.Neural.Twin.StartLosslessTwinDiscoveryAsync(active);
                        dlg?.Dismiss();
                    });
                    rescanRow.AddView(rescanBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
                    lgsrCard.AddView(rescanRow);
                }
            }

            box.AddView(lgsrCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = host.LoadedFile.Tracks.Count > 1 ? ui.Shell.Helpers.Dp(10) : 0
            });
        }

        // 3. Audio Streams Selector (only if container holds multiple audio tracks)
        if (host.LoadedFile.Tracks.Count > 1) {
            TextView stHdr = ui.Shell.Helpers.Label(ui.S["AudioStreamsSection"], 12.5f, ui.ColText);
            stHdr.SetTypeface(sfBold, TypefaceStyle.Bold);
            stHdr.SetPadding(ui.Shell.Helpers.Dp(2), 0, ui.Shell.Helpers.Dp(2), ui.Shell.Helpers.Dp(6));
            box.AddView(stHdr);

            for (int i = 0; i < host.LoadedFile.Tracks.Count; i++) {
                CavernizeTrack tr = host.LoadedFile.Tracks[i];
                bool isSel = tr == ui.ShellState.selectedTrack;
                LinearLayout row = ui.Shell.Helpers.HRow();
                row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9));
                row.Background = isSel
                    ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 82), 14f)
                    : OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
                OneUiTheme.AttachRecoil(row, 0.98f);
                TextView nameTv = ui.Shell.Helpers.Label($"#{i + 1}: {tr}", 12f, isSel ? ui.ColText : OneUiTheme.TextSecondary);
                nameTv.SetTypeface(isSel ? sfBold : sfSemi, isSel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
                row.AddView(nameTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                row.Click += (_, _) => {
                    dlg?.Dismiss();
                    if (host.SelectedTrack != tr) {
                        host.SelectedTrack = tr;
                    }
                };
                box.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                    BottomMargin = ui.Shell.Helpers.Dp(5)
                });
            }
        }

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["AudioSpecTitle"],
            null,
            icon: OneUiIconType.Sparkles,
            iconBadgeColor: ui.ColAccent,
            positiveText: ui.S["CloseBtn"],
            customContent: box);
        if (dlg != null) {
            dlg.DismissEvent += (_, _) => dialogOpen = false;
        } else {
            dialogOpen = false;
        }
    }

    public void RefreshMusicPlayerControlsUi() {
        MainActivity host = ui.Host;
        if (ui.Music.Sections.MusicWaveSeekBar == null) {
            return;
        }
        bool isPlaying = ui.PlayerEngine?.IsPlaying ?? false;
        double curSec = ui.PlayerEngine?.CurrentSeconds ?? 0;
        double lyricsSec = ui.PlayerEngine?.HeardSeconds ?? curSec;
        double totSec = ui.PlayerEngine?.TotalSeconds ?? 0;

        ui.Music.Core.MusicArtworkView?.SetPlaying(isPlaying);
        if (ui.Music.Core.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Video && (ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen || ui.MusicRefs.fullscreenVideoDlg != null)) {
            string trkStr = host.LoadedFile != null && host.LoadedFile.Tracks.Count > 1
                ? $"{Math.Max(1, host.LoadedFile.Tracks.ToList().IndexOf(ui.ShellState.selectedTrack) + 1)}/{host.LoadedFile.Tracks.Count}"
                : "";
            ui.Music.Core.MusicVideoStage?.SyncPlaybackState(isPlaying, curSec, totSec);
            ui.Music.Core.MusicVideoStage?.ConfigureMetadata(
                ui.MusicRefs.musicTitleText.Text,
                ui.MusicRefs.musicSpatialBadgeText.Text,
                trkStr,
                host.LoadedFile?.Tracks.Count > 1,
                ui.ShellState.activeSubtitleCues.Count > 0,
                ui.PlayerEngine?.Loop ?? false,
                ui.S["VideoUnlockHint"]);
        } else if (ui.Music.Core.MusicStageMode == CavernizeAndroid.Ui.PlayerStageMode.Lyrics && ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen) {
            ui.Music.Sections.MusicLyricsView?.UpdatePlayback(lyricsSec, isPlaying);
        }
        if (ui.Music.Sections.MusicPlayIcon != null) {
            ui.Music.Sections.MusicPlayIcon.IconType = isPlaying ? OneUiIconType.Pause : OneUiIconType.Play;
        }

        NowPlayingCtrl.RefreshBottomActionBarVisuals();
    }

    public void ShowTrackSelectorDialog() {
        MainActivity host = ui.Host;
        if (host.LoadedFile == null || host.LoadedFile.Tracks.Count <= 1) {
            return;
        }
        LinearLayout list = new(ui.Activity) { Orientation = Orientation.Vertical };
        Dialog dlg = null;

        for (int i = 0; i < host.LoadedFile.Tracks.Count; i++) {
            CavernizeTrack tr = host.LoadedFile.Tracks[i];
            bool isSel = tr == ui.ShellState.selectedTrack;
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(10));
            row.Background = isSel
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, OneUiTheme.WithAlpha(ui.ColAccent, 80), 16f)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, 16f);
            OneUiTheme.AttachRecoil(row, 0.97f);

            TextView tv = ui.Shell.Helpers.Label($"#{i + 1}: {tr}", 13f, isSel ? ui.ColText : OneUiTheme.TextSecondary);
            tv.SetTypeface(null, isSel ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            row.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.Click += (_, _) => {
                dlg?.Dismiss();
                if (host.SelectedTrack != tr) {
                    host.SelectedTrack = tr;
                }
            };
            list.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            });
        }

        dlg = OneUiModalDialog.Show(
            ui.Activity,
            ui.S["SelectTrackHeader"],
            null,
            icon: OneUiIconType.Queue,
            iconBadgeColor: ui.ColAccent,
            positiveText: ui.S["DismissBtn"],
            customContent: list);
    }
}
