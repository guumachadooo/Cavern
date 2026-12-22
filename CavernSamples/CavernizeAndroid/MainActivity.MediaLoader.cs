using Android;
using Android.Animation;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Channels;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Utilities;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.External;
using Cavernize.Logic.Language;
using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Rendering;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using Cavernize.Logic.Platform;

using Path = System.IO.Path;

namespace CavernizeAndroid;


public partial class MainActivity {
    readonly SemaphoreSlim variantSwapLock = new(1, 1);
    readonly object trackResourceLock = new();
    AudioFile engineOwnedFile;
    ExternalDecodedTrack engineOwnedDecodedTrueHD;
    string engineOwnedFallbackDir;
    string engineOwnedTrueHDSession;
    int queueResolveGeneration;

    (AudioFile oldFile, ExternalDecodedTrack oldDecoded, string oldFallbackDir, string oldTrueHdSession)
        SwapEngineOwnedResources(
            AudioFile newFile,
            ExternalDecodedTrack newDecoded,
            string newFallbackDir,
            string newTrueHdSession) {
        lock (trackResourceLock) {
            var prev = (engineOwnedFile, engineOwnedDecodedTrueHD, engineOwnedFallbackDir, engineOwnedTrueHDSession);
            engineOwnedFile = newFile;
            engineOwnedDecodedTrueHD = newDecoded;
            engineOwnedFallbackDir = newFallbackDir;
            engineOwnedTrueHDSession = newTrueHdSession;
            return prev;
        }
    }

    (AudioFile oldFile, ExternalDecodedTrack oldDecoded, string oldFallbackDir, string oldTrueHdSession)
        TakeEngineOwnedResources() => SwapEngineOwnedResources(null, null, null, null);

    void LoadUriAsync(Android.Net.Uri uri) {
        if (isOperationRunning || isPreparingTrueHD) {
            ShowError(S["OpRunning"]);
            return;
        }
        AppLogger.Info($"Loading URI: {uri}");
        // Stop active RT playback BEFORE background decode/metadata allocations so STW GC never hits live RT audio
        StopPlayback();
        int myGen = Interlocked.Increment(ref variantSwitchGeneration);
        currentMediaUri = uri;
        SetConvertStatus(S["CopyingMedia"], -1);
        SetWorkspaceHeaderText(S["CopyingMedia"]);
        Task.Run(() => {
            AudioFile file = null;
            string newFallbackSessionDir = null;
            MediaArtworkMetadata extractedMeta = null;
            try {
                string resolved = AndroidFileHelper.ResolveReadablePath(this, uri,
                    (p, name) => RunOnUiThread(() => {
                        if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) return;
                        string msg = $"{S["CopyingMedia"]} ({name}: {p:0%})";
                        SetWorkspaceHeaderText(msg);
                        SetConvertStatus(msg, p);
                    }));
                AppLogger.Info($"Resolved file path: '{resolved}'");
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    return;
                }

                extractedMeta = MediaMetadataHelper.Extract(
                    this, uri, resolved, Path.GetFileName(resolved));
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    DisposeBitmapSafe(extractedMeta);
                    return;
                }

                file = OpenAudioFileResilient(resolved, out newFallbackSessionDir);

                RunOnUiThread(() => {
                    if (!IsActiveUiOwner() || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                        DisposeBitmapSafe(extractedMeta);
                        OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir);
                        return;
                    }
                    string queueSeed = !string.IsNullOrEmpty(extractedMeta?.SourceMediaPath) && File.Exists(extractedMeta.SourceMediaPath)
                        ? extractedMeta.SourceMediaPath
                        : resolved;
                    EnsureActiveQueueForCurrentFile(queueSeed);
                    string oldFallback = activeFallbackSessionDir;
                    activeFallbackSessionDir = newFallbackSessionDir;
                    OpenContent(file, extractedMeta);
                    string dirToClean = (!string.IsNullOrEmpty(oldFallback) &&
                        !string.Equals(oldFallback, newFallbackSessionDir, StringComparison.Ordinal) &&
                        !IsSessionProtectedByQueue(oldFallback)) ? oldFallback : null;
                    List<string> protectedSnap = CollectActiveProtectedFiles(resolved).ToList();
                    OffloadBackgroundCleanup(oldDir1: dirToClean, orphanProtected: protectedSnap);
                    SetConvertStatus(S["Ready"], 0);
                });
            } catch (Exception ex) {
                DisposeBitmapSafe(extractedMeta);
                OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir);
                AppLogger.Error("LoadUriAsync", ex);
                RunOnUiThread(() => {
                    if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                        return;
                    }
                    SetWorkspaceHeaderText(LoadedFile != null ? Path.GetFileName(LoadedFile.Path) : S["SelectFilePill"]);
                    SetConvertStatus(ex.Message, 0);
                    ShowLoadFailureDialog(ex);
                });
            }
        });
    }

    static void DisposeBitmapSafe(MediaArtworkMetadata meta) {
        Bitmap bmp = meta?.ArtworkBitmap;
        if (bmp != null && !bmp.IsRecycled) {
            try { bmp.Dispose(); } catch { }
            meta.ArtworkBitmap = null;
        }
    }

    static bool HasVideoOnlyTrackViaMediaExtractor(string resolved) {
        if (string.IsNullOrEmpty(resolved) || !File.Exists(resolved)) {
            return false;
        }
        Android.Media.MediaExtractor extractor = null;
        try {
            extractor = new Android.Media.MediaExtractor();
            extractor.SetDataSource(resolved);
            bool hasVideo = false;
            bool hasAudio = false;
            for (int i = 0; i < extractor.TrackCount; i++) {
                string mime = extractor.GetTrackFormat(i)?.GetString(Android.Media.MediaFormat.KeyMime) ?? "";
                if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) {
                    hasAudio = true;
                } else if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) {
                    hasVideo = true;
                }
            }
            return hasVideo && !hasAudio;
        } catch {
            return false;
        } finally {
            try { extractor?.Release(); } catch { }
            try { extractor?.Dispose(); } catch { }
        }
    }

    AudioFile OpenAudioFileResilient(string resolved, out string fallbackSessionDir) {
        fallbackSessionDir = null;
        string ext = Path.GetExtension(resolved);
        if (ext.Equals(".atmos", StringComparison.OrdinalIgnoreCase)) {
            if (!File.Exists(resolved + ".audio")) {
                throw new InvalidDataException(S["DamfMissingAudioError"]);
            }
            // DAMF (.atmos + .atmos.audio) must never enter FFmpeg/MediaCodec video/audio fallbacks
            return new AudioFile(resolved);
        }

        try {
            AudioFile file = new(resolved);
            if (file.Tracks.Count > 0 && file.Tracks.Any(t => t.Supported)) {
                return file;
            }
            file.Dispose();
            throw new NotSupportedException("Fallback required for container/codec");
        } catch (Exception nativeEx) {
            AppLogger.Info($"Native Cavern reader fallback ({nativeEx.GetType().Name}): inspecting container/codec...");
            return TryOpenWithSmartFallbacks(resolved, out fallbackSessionDir);
        }
    }

    static int EstimateDecodeChannelCount(string channelSummary) {
        if (string.IsNullOrWhiteSpace(channelSummary)) return 8;
        if (channelSummary.Contains("mono", StringComparison.OrdinalIgnoreCase)) return 1;
        if (channelSummary.Contains("stereo", StringComparison.OrdinalIgnoreCase)) return 2;
        if (channelSummary.Contains("5.1", StringComparison.OrdinalIgnoreCase)) return 6;
        return 8;
    }

    static long EstimateDecodeRequiredBytes(
        long sourceFileBytes,
        double durationSeconds,
        int sampleRate,
        string channelSummary,
        bool isWavDecode) {
        if (!isWavDecode) {
            return Math.Max(0L, sourceFileBytes);
        }
        int sr = sampleRate >= 8000 ? sampleRate : 48000;
        int ch = EstimateDecodeChannelCount(channelSummary);
        long pcmEstimate = durationSeconds > 0
            ? (long)Math.Ceiling(durationSeconds * sr * ch * 3.0)
            : 0L;
        long scaledSource = sourceFileBytes > long.MaxValue / 4 ? long.MaxValue : sourceFileBytes * 4L;
        return Math.Max(pcmEstimate, scaledSource);
    }

    AudioFile TryDecodeViaFfmpegWavWithPreflight(
        string resolved,
        ContainerProbeResult probe,
        ProbedAudioStream streamInfo,
        Container guessedContainer,
        long sourceFileBytes,
        out string workDirOut) {
        workDirOut = null;
        string workRoot = TrueHDDecoderService.GetWorkRoot(this);
        long reqBytes = EstimateDecodeRequiredBytes(
            sourceFileBytes,
            probe?.DurationSeconds ?? 0,
            streamInfo?.SampleRate ?? 48000,
            streamInfo?.ChannelSummary,
            isWavDecode: true);
        if (!AndroidFileHelper.HasSufficientFreeSpace(workRoot, reqBytes, out _, out string spaceErr)) {
            throw new IOException(string.IsNullOrWhiteSpace(spaceErr) ? "Insufficient storage space to decode audio." : spaceErr);
        }

        int streamIdx = streamInfo?.StreamIndex ?? -1;
        string workDir = Path.Combine(workRoot, $"ffwav_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string outWav = Path.Combine(workDir, "decoded.wav");
        bool handedOff = false;
        try {
            RunOnUiThread(() => {
                SetWorkspaceHeaderText(S["DecodingFallback"]);
                SetConvertStatus(S["DecodingFallback"], -1);
            });
            bool ffOk = TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                ffmpeg.Location, resolved, streamIdx, outWav, "wav",
                probe?.DurationSeconds ?? 0,
                (p, msg) => RunOnUiThread(() => {
                    SetWorkspaceHeaderText(msg);
                    SetConvertStatus(msg, p);
                }));
            if (ffOk) {
                AudioReader wavReader = AudioReader.Open(outWav);
                Codec pcmCodec = wavReader.Bits == BitDepth.Float32 ? Codec.PCM_Float : Codec.PCM_LE;
                (Codec srcCodec, bool isLossy) = InferFallbackCodecAndLossy(resolved, streamInfo?.CodecName);
                ExternalDecodedTrack wavTrack = new(
                    wavReader, pcmCodec, srcCodec, null, guessedContainer, null, null, streamInfo?.Language,
                    isLossySource: isLossy, originalSourcePath: resolved);
                AudioFile result = AudioFile.FromCustomTracks(resolved, [wavTrack]);
                workDirOut = workDir;
                handedOff = true;
                return result;
            }
            return null;
        } catch (Exception ex) when (AndroidFileHelper.IsDiskFullException(ex)) {
            throw new IOException("Insufficient storage space while decoding audio (ENOSPC).", ex);
        } finally {
            if (!handedOff) {
                TrueHDDecoderService.CleanupWorkDirectory(workDir);
            }
        }
    }

    AudioFile TryOpenWithSmartFallbacks(string resolved, out string fallbackSessionDir) {
        fallbackSessionDir = null;
        if (string.IsNullOrEmpty(resolved) || !File.Exists(resolved)) {
            throw new InvalidOperationException(S["MediaDecodeFailedCorrupt"]);
        }
        long sourceFileBytes = new FileInfo(resolved).Length;
        if (sourceFileBytes < 16) {
            throw new InvalidOperationException(S["MediaDecodeFailedCorrupt"]);
        }
        string containerExt = Path.GetExtension(resolved).ToLowerInvariant();
        Container guessedContainer = containerExt switch {
            ".mkv" or ".mka" or ".webm" or ".weba" => Container.Matroska,
            ".mp4" or ".m4a" or ".m4v" or ".mov" or ".qt" => Container.MP4,
            ".mxf" => Container.MXF,
            _ => Container.NotContainer
        };

        ContainerProbeResult probe = null;
        if (ffmpeg.Found) {
            RunOnUiThread(() => {
                SetWorkspaceHeaderText(S["ProbingContainer"]);
                SetConvertStatus(S["ProbingContainer"], -1);
            });
            probe = TrueHDDecoderService.ProbeContainerWithFFmpeg(ffmpeg.Location, resolved);
            ProbedAudioStream spatialStream = probe.AudioStreams.FirstOrDefault(s => s.IsTrueHD)
                ?? probe.AudioStreams.FirstOrDefault(s => s.IsEnhancedAC3)
                ?? probe.AudioStreams.FirstOrDefault(s => s.IsAC3);

            if (spatialStream != null) {
                string workRoot = TrueHDDecoderService.GetWorkRoot(this);
                long reqBytes = EstimateDecodeRequiredBytes(
                    sourceFileBytes, probe.DurationSeconds, spatialStream.SampleRate, spatialStream.ChannelSummary, isWavDecode: false);
                if (!AndroidFileHelper.HasSufficientFreeSpace(workRoot, reqBytes, out _, out string spaceErr)) {
                    throw new IOException(string.IsNullOrWhiteSpace(spaceErr) ? "Insufficient storage space to extract audio stream." : spaceErr);
                }

                string workDir = Path.Combine(workRoot, $"probe_{Guid.NewGuid():N}");
                Directory.CreateDirectory(workDir);
                bool handedOff = false;
                try {
                    if (spatialStream.IsTrueHD) {
                        RunOnUiThread(() => {
                            SetWorkspaceHeaderText(S["ExtractingTrueHD"]);
                            SetConvertStatus(S["ExtractingTrueHD"], -1);
                        });
                        string rawThd = Path.Combine(workDir, "extracted.thd");
                        bool ok = TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                            ffmpeg.Location, resolved, spatialStream.StreamIndex, rawThd, "truehd",
                            probe.DurationSeconds,
                            (p, msg) => RunOnUiThread(() => {
                                SetWorkspaceHeaderText(msg);
                                SetConvertStatus(msg, p);
                            }));
                        if (ok) {
                            ExternalPendingTrack pending = new(
                                resolved, rawThd, Codec.TrueHD, guessedContainer,
                                spatialStream.AudioOrdinal, spatialStream.Language,
                                spatialStream.SampleRate, probe.DurationSeconds, spatialStream.ChannelSummary);
                            AudioFile thdFile = AudioFile.FromCustomTracks(resolved, [pending]);
                            fallbackSessionDir = workDir;
                            handedOff = true;
                            return thdFile;
                        }
                    } else {
                        string fmt = spatialStream.IsEnhancedAC3 ? "eac3" : "ac3";
                        string ext = "." + fmt;
                        string rawPath = Path.Combine(workDir, "extracted" + ext);
                        bool ok = TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                            ffmpeg.Location, resolved, spatialStream.StreamIndex, rawPath, fmt,
                            probe.DurationSeconds,
                            (p, msg) => RunOnUiThread(() => {
                                SetWorkspaceHeaderText(msg);
                                SetConvertStatus(msg, p);
                            }));
                        if (ok) {
                            AudioReader extractedReader = AudioReader.Open(rawPath);
                            Codec c = spatialStream.IsEnhancedAC3 ? Codec.EnhancedAC3 : Codec.AC3;
                            ExternalDecodedTrack decoded = new(
                                extractedReader, c, c, null, guessedContainer, null, rawPath, spatialStream.Language);
                            AudioFile ac3File = AudioFile.FromCustomTracks(resolved, [decoded]);
                            fallbackSessionDir = workDir;
                            handedOff = true;
                            return ac3File;
                        }
                    }
                } catch (Exception ex) when (AndroidFileHelper.IsDiskFullException(ex)) {
                    throw new IOException("Insufficient storage space while extracting audio stream (ENOSPC).", ex);
                } finally {
                    if (!handedOff) {
                        TrueHDDecoderService.CleanupWorkDirectory(workDir);
                    }
                }
            }
        }

        if ((probe == null && HasVideoOnlyTrackViaMediaExtractor(resolved)) ||
            (probe != null && probe.AudioStreams.Count == 0 && guessedContainer != Container.NotContainer &&
             probe.RawOutput != null && probe.RawOutput.Contains("Video:", StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidOperationException(S["VideoNoAudioTrack"]);
        }
        if (probe != null && probe.AudioStreams.Count == 0 && !string.IsNullOrWhiteSpace(probe.RawOutput) &&
            (probe.RawOutput.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("could not find codec", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("End of file", StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidOperationException(S["MediaDecodeFailedCorrupt"]);
        }
        if (probe != null && probe.AudioStreams.Count == 0 && guessedContainer != Container.NotContainer) {
            throw new InvalidOperationException(S["VideoNoAudioTrack"]);
        }

        // Fast native NEON FFmpeg path for FLAC, ALAC (.m4a), and other lossless/MediaCodec-unsupported codecs
        // (avoids slow MediaCodec decode / audio/unknown IllegalArgumentException and preserves 24-bit PCM depth)
        ProbedAudioStream fastStream = probe != null && probe.AudioStreams.Count > 0 ? probe.AudioStreams[0] : null;
        string fastCodec = (fastStream?.CodecName ?? string.Empty).ToLowerInvariant();
        bool preferFastFfmpeg = containerExt == ".flac" ||
                                fastCodec == "flac" ||
                                fastCodec == "alac" ||
                                fastCodec == "ape" ||
                                fastCodec == "wavpack" ||
                                fastCodec == "wv" ||
                                fastCodec == "tta" ||
                                fastCodec == "dts" ||
                                fastCodec == "mlp" ||
                                fastCodec.StartsWith("pcm_", StringComparison.Ordinal);
        if (preferFastFfmpeg && ffmpeg.Found) {
            AudioFile fastWavFile = TryDecodeViaFfmpegWavWithPreflight(
                resolved, probe, fastStream, guessedContainer, sourceFileBytes, out string fastWorkDir);
            if (fastWavFile != null) {
                fallbackSessionDir = fastWorkDir;
                return fastWavFile;
            }
        }

        // Standard Android MediaCodec fallback (AAC, MP3, OGG, Opus, etc., or FLAC if FFmpeg failed)
        RunOnUiThread(() => {
            SetWorkspaceHeaderText(S["DecodingFallback"]);
            SetConvertStatus(S["DecodingFallback"], -1);
        });
        string wavCacheDir = Path.Combine(CacheDir.AbsolutePath, "decoded_fallback");
        Directory.CreateDirectory(wavCacheDir);
        long mediaCodecReqBytes = EstimateDecodeRequiredBytes(
            sourceFileBytes,
            probe?.DurationSeconds ?? 0,
            fastStream?.SampleRate ?? 48000,
            fastStream?.ChannelSummary,
            isWavDecode: true);
        if (!AndroidFileHelper.HasSufficientFreeSpace(wavCacheDir, mediaCodecReqBytes, out _, out string wavSpaceErr)) {
            throw new IOException(string.IsNullOrWhiteSpace(wavSpaceErr) ? "Insufficient storage space to decode audio." : wavSpaceErr);
        }
        try {
            string decodedWav = AndroidMediaFallbackDecoder.DecodeToWav(resolved, wavCacheDir,
                p => RunOnUiThread(() => {
                    string msg = $"{S["DecodingFallback"]} ({p:0%})";
                    SetWorkspaceHeaderText(msg);
                    SetConvertStatus(msg, p);
                }));
            AudioReader fallbackReader = AudioReader.Open(decodedWav);
            Codec pcmCodec = fallbackReader.Bits == BitDepth.Float32 ? Codec.PCM_Float : Codec.PCM_LE;
            string probedCodecName = probe != null && probe.AudioStreams.Count > 0 ? probe.AudioStreams[0].CodecName : null;
            string probedLang = probe != null && probe.AudioStreams.Count > 0 ? probe.AudioStreams[0].Language : null;
            (Codec srcCodec, bool isLossy) = InferFallbackCodecAndLossy(resolved, probedCodecName);
            ExternalDecodedTrack fallbackTrack = new(
                fallbackReader, pcmCodec, srcCodec, null, guessedContainer, null, null, probedLang,
                isLossySource: isLossy, originalSourcePath: resolved);
            return AudioFile.FromCustomTracks(resolved, [fallbackTrack]);
        } catch (Exception mediaEx) {
            if (AndroidFileHelper.IsDiskFullException(mediaEx)) {
                throw new IOException("Insufficient storage space while decoding audio (ENOSPC).", mediaEx);
            }
            AppLogger.Warn($"Android MediaCodec fallback failed ({mediaEx.GetType().Name}): {mediaEx.Message}");

            // Final universal fallback: decode audio stream via FFmpeg to WAV (even when container probe returned 0 explicit streams)
            if (ffmpeg.Found) {
                ProbedAudioStream firstAudio = probe != null && probe.AudioStreams.Count > 0 ? probe.AudioStreams[0] : null;
                AudioFile finalWavFile = TryDecodeViaFfmpegWavWithPreflight(
                    resolved, probe, firstAudio, guessedContainer, sourceFileBytes, out string finalWorkDir);
                if (finalWavFile != null) {
                    fallbackSessionDir = finalWorkDir;
                    return finalWavFile;
                }
            }

            if (!ffmpeg.Found && containerExt is ".mkv" or ".mka" or ".m2ts" or ".ts" or ".mp4" or ".thd" or ".mlp" or ".truehd") {
                throw new NotSupportedException(S["TrueHDContainerNeedTools"], mediaEx);
            }
            throw new InvalidOperationException(S["MediaDecodeFailedCorrupt"], mediaEx);
        }
    }

    static (Codec SourceCodec, bool IsLossy) InferFallbackCodecAndLossy(string sourcePath, string ffCodecName) {
        string token = (ffCodecName ?? "").Trim().ToLowerInvariant();
        if (token.Contains("flac")) return (Codec.FLAC, false);
        if (token.Contains("truehd") || token.Contains("mlp")) return (Codec.TrueHD, false);
        if (token.Contains("alac") || token.StartsWith("pcm")) return (Codec.PCM_LE, false);
        if (token.Contains("eac3")) return (Codec.EnhancedAC3, true);
        if (token.Contains("ac3")) return (Codec.AC3, true);
        if (token.Contains("dts")) return (token.Contains("hd") || token.Contains("ma") ? Codec.DTS_HD : Codec.DTS, !(token.Contains("hd") || token.Contains("ma")));
        if (token.Contains("aac") || token.Contains("mp3") || token.Contains("opus") || token.Contains("vorbis") || token.Contains("wma")) {
            return (Codec.Unknown, true);
        }

        string ext = Path.GetExtension(sourcePath ?? "").ToLowerInvariant();
        return ext switch {
            ".flac" => (Codec.FLAC, false),
            ".wav" or ".aif" or ".aiff" or ".caf" => (Codec.PCM_LE, false),
            ".laf" => (Codec.LimitlessAudio, false),
            ".mp3" or ".aac" or ".m4a" or ".ogg" or ".opus" or ".wma" => (Codec.Unknown, true),
            ".ac3" => (Codec.AC3, true),
            ".ec3" or ".eac3" => (Codec.EnhancedAC3, true),
            ".dts" => (Codec.DTS, true),
            _ => (Codec.Unknown, true)
        };
    }

    void ShowLoadFailureDialog(Exception ex) {
        if (uiDestroyed) {
            return;
        }
        bool suggestSettings = !ffmpeg.Found || string.IsNullOrEmpty(TruehddInstallerService.ResolveExistingTruehddPath(this, store));
        if (suggestSettings) {
            OneUiModalDialog.Show(
                this,
                S["ErrorTitle"],
                ex.Message,
                icon: OneUiIconType.Info,
                iconBadgeColor: ColDanger,
                positiveText: S["OpenSettingsBtn"],
                onPositive: () => JumpToSettingsCategory(4),
                negativeText: S["DismissBtn"]);
        } else {
            ShowError(ex.Message);
        }
    }

    // ICavernizeApp implementation
    public void OpenContent(string path) {
        Reset();
        int myGen = Interlocked.Increment(ref variantSwitchGeneration);
        if (suppressAutoTrueHDPrepare) {
            ffmpeg.CheckFFmpeg();
            MediaArtworkMetadata meta = MediaMetadataHelper.Extract(this, null, path, Path.GetFileName(path));
            AudioFile file = OpenAudioFileResilient(path, out string fallbackDir);
            if (!string.IsNullOrEmpty(fallbackDir)) {
                protectedQueuePaths.Add(Path.GetFullPath(fallbackDir));
            }
            OpenContent(file, meta);
            return;
        }

        SetConvertStatus(S["CopyingMedia"], -1);
        SetWorkspaceHeaderText(Path.GetFileName(path));
        _ = Task.Run(() => {
            AudioFile file = null;
            string fallbackDir = null;
            MediaArtworkMetadata meta = null;
            try {
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    return;
                }
                ffmpeg.CheckFFmpeg();
                meta = MediaMetadataHelper.Extract(this, null, path, Path.GetFileName(path));
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    DisposeBitmapSafe(meta);
                    return;
                }
                file = OpenAudioFileResilient(path, out fallbackDir);
                RunOnUiThread(() => {
                    if (!IsActiveUiOwner() || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                        DisposeBitmapSafe(meta);
                        OffloadBackgroundCleanup(oldFile: file, oldDir1: fallbackDir);
                        return;
                    }
                    string queueSeed = !string.IsNullOrEmpty(meta?.SourceMediaPath) && File.Exists(meta.SourceMediaPath)
                        ? meta.SourceMediaPath
                        : path;
                    EnsureActiveQueueForCurrentFile(queueSeed);
                    string oldFallback = activeFallbackSessionDir;
                    activeFallbackSessionDir = fallbackDir;
                    OpenContent(file, meta);
                    if (!string.IsNullOrEmpty(oldFallback) &&
                        !string.Equals(oldFallback, fallbackDir, StringComparison.Ordinal) &&
                        !IsSessionProtectedByQueue(oldFallback)) {
                        OffloadBackgroundCleanup(oldDir1: oldFallback);
                    }
                    SetConvertStatus(S["Ready"], 0);
                });
            } catch (Exception ex) {
                DisposeBitmapSafe(meta);
                OffloadBackgroundCleanup(oldFile: file, oldDir1: fallbackDir);
                AppLogger.Error("OpenContent(string)", ex);
                RunOnUiThread(() => {
                    if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                        return;
                    }
                    SetWorkspaceHeaderText(LoadedFile != null ? Path.GetFileName(LoadedFile.Path) : S["SelectFilePill"]);
                    SetConvertStatus(ex.Message, 0);
                    ShowLoadFailureDialog(ex);
                });
            }
        });
    }

    void OpenLocalPathWithFallbackAsync(string path, int? switchToTab = null, bool autoPlay = false, bool bypassBusyGuard = false) =>
        _ = OpenLocalPathWithFallbackTaskAsync(path, switchToTab, autoPlay, bypassBusyGuard);

    Task<(bool ok, string message)> OpenLocalPathWithFallbackTaskAsync(
        string path,
        int? switchToTab = null,
        bool autoPlay = false,
        bool bypassBusyGuard = false) {
        if (!bypassBusyGuard && (isOperationRunning || isPreparingTrueHD)) {
            ShowError(S["OpRunning"]);
            return Task.FromResult((false, S["OpRunning"]));
        }
        TaskCompletionSource<(bool ok, string message)> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Stop active RT playback BEFORE background decode/metadata allocations so STW GC never hits live RT audio
        StopPlayback();
        int myGen = Interlocked.Increment(ref variantSwitchGeneration);
        currentMediaUri = null;
        SetConvertStatus(S["CopyingMedia"], -1);
        SetWorkspaceHeaderText(Path.GetFileName(path));
        _ = Task.Run(() => {
            AudioFile file = null;
            string newFallbackSessionDir = null;
            MediaArtworkMetadata meta = null;
            try {
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    tcs.TrySetResult((false, "Load superseded or MainActivity destroyed."));
                    return;
                }
                meta = MediaMetadataHelper.Extract(this, null, path, Path.GetFileName(path));
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    DisposeBitmapSafe(meta);
                    tcs.TrySetResult((false, "Load superseded or MainActivity destroyed."));
                    return;
                }
                file = OpenAudioFileResilient(path, out newFallbackSessionDir);
                RunOnUiThread(() => {
                    try {
                        if (!IsActiveUiOwner() || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                            DisposeBitmapSafe(meta);
                            OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir);
                            tcs.TrySetResult((false, "Load superseded or MainActivity destroyed."));
                            return;
                        }
                        EnsureActiveQueueForCurrentFile(path);
                        string oldFallback = activeFallbackSessionDir;
                        activeFallbackSessionDir = newFallbackSessionDir;
                        pendingAutoPlayAfterLoad = autoPlay;
                        OpenContent(file, meta);
                        pendingAutoPlayAfterLoad = false;
                        if (!string.IsNullOrEmpty(oldFallback) &&
                            !string.Equals(oldFallback, newFallbackSessionDir, StringComparison.Ordinal) &&
                            !IsSessionProtectedByQueue(oldFallback)) {
                            OffloadBackgroundCleanup(oldDir1: oldFallback);
                        }
                        SetConvertStatus(S["Ready"], 0);
                        if (switchToTab.HasValue) {
                            SwitchTab(switchToTab.Value);
                        }
                        tcs.TrySetResult((true, $"Opened '{Path.GetFileName(path)}' (codec={selectedTrack?.Codec}, autoPlay={autoPlay})."));
                    } catch (Exception uiEx) {
                        tcs.TrySetResult((false, uiEx.Message));
                    }
                });
            } catch (Exception ex) {
                DisposeBitmapSafe(meta);
                OffloadBackgroundCleanup(oldFile: file, oldDir1: newFallbackSessionDir);
                bool isExpectedMediaReject = ex is InvalidOperationException &&
                    (string.Equals(ex.Message, S["VideoNoAudioTrack"], StringComparison.Ordinal) ||
                     string.Equals(ex.Message, S["MediaDecodeFailedCorrupt"], StringComparison.Ordinal));
                if (isExpectedMediaReject) {
                    AppLogger.Warn($"OpenLocalPathWithFallbackAsync rejected '{Path.GetFileName(path)}': {ex.Message}");
                } else {
                    AppLogger.Error("OpenLocalPathWithFallbackAsync", ex);
                }
                RunOnUiThread(() => {
                    if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                        tcs.TrySetResult((false, "Load superseded or MainActivity destroyed."));
                        return;
                    }
                    pendingSeekAfterLoadSeconds = -1;
                    pendingAutoPlayAfterLoad = false;
                    SetWorkspaceHeaderText(LoadedFile != null ? Path.GetFileName(LoadedFile.Path) : S["SelectFilePill"]);
                    SetConvertStatus(ex.Message, 0);
                    ShowLoadFailureDialog(ex);
                    tcs.TrySetResult((false, ex.Message));
                });
            }
        });
        return tcs.Task;
    }

    void SwitchActiveTrackVariant(LibraryTrackItem targetVariant, IReadOnlyList<LibraryTrackItem> allVariants) {
        if (targetVariant == null || string.IsNullOrEmpty(targetVariant.FilePath)) {
            return;
        }
        if (LoadedFile != null && string.Equals(LoadedFile.Path, targetVariant.FilePath, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        int myGen = Interlocked.Increment(ref variantSwitchGeneration);
        bool wasPlaying = playerEngine?.IsPlaying ?? false;
        double baseSec = (playerEngine != null && playerEngine.TotalSeconds > 0) ? playerEngine.CurrentSeconds : 0;
        long startElapsedMs = SystemClock.ElapsedRealtime();
        preferredAudioCategory = AudioQualityAnalyzer.ClassifyCategory(targetVariant);
        preferredFormatVariantKey = MediaLibraryService.GetDistinctVariantLabel(targetVariant, allVariants);

        if (activeLibraryQueueIndex >= 0 && activeLibraryQueueIndex < activeLibraryQueue.Count) {
            activeLibraryQueue[activeLibraryQueueIndex] = targetVariant;
        }

        string targetPath = targetVariant.FilePath;
        string prevTitle = currentMediaMeta?.Title;
        MediaArtworkMetadata prevMetaSnap = currentMediaMeta;
        CavernizeTrack prevTrackSnap = GetActiveTrack();
        string prevPathSnap = currentMediaMeta?.SourceMediaPath ?? LoadedFile?.Path ?? prevTrackSnap?.Path ?? "";
        Cavernize.Logic.Spatial.UniversalLosslessTwinProvider activeTwinSnap = activeLosslessTwin;
        string ffLocSnap = ffmpeg?.Found == true ? ffmpeg.Location : null;

        // Keep current track playing seamlessly in the background while loading, decoding & sub-sample aligning the target variant
        Task.Run(() => {
            AudioFile newFile = null;
            string newFallbackDir = null;
            ExternalDecodedTrack newDecodedTrueHD = null;
            string newTrueHDSession = null;
            MediaArtworkMetadata meta = null;
            bool swapped = false;
            try {
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    return;
                }
                meta = MediaMetadataHelper.Extract(this, null, targetPath, Path.GetFileName(targetPath));
                if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) {
                    DisposeBitmapSafe(meta);
                    return;
                }
                newFile = OpenAudioFileResilient(targetPath, out newFallbackDir);
                if (newFile == null || newFile.Tracks.Count == 0) {
                    throw new InvalidOperationException("No playable audio tracks in selected variant.");
                }
                CavernizeTrack bestTrack = newFile.Tracks
                    .Where(x => x.Codec != Codec.Unknown && x.Supported)
                    .OrderBy(x => x.Codec)
                    .FirstOrDefault() ?? newFile.Tracks[0];

                CavernizeTrack readyTrack = bestTrack;
                if (bestTrack.Codec == Codec.TrueHD) {
                    string truehddPath = TruehddInstallerService.ResolveExistingTruehddPath(this, store);
                    if (string.IsNullOrEmpty(truehddPath) || !File.Exists(truehddPath) || !store.TruehddLicenceAccepted) {
                        // Needs interactive truehdd download/licence modal -> fall back cleanly with elapsed-time compensation
                        DisposeBitmapSafe(meta);
                        newFile.Dispose();
                        if (!string.IsNullOrEmpty(newFallbackDir)) {
                            TrueHDDecoderService.CleanupWorkDirectory(newFallbackDir);
                        }
                        RunOnUiThread(() => {
                            if (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration)) return;
                            double liveSec = (wasPlaying && playerEngine.IsPlaying)
                                ? playerEngine.CurrentSeconds
                                : (wasPlaying ? baseSec + (SystemClock.ElapsedRealtime() - startElapsedMs) / 1000.0 : baseSec);
                            pendingSeekAfterLoadSeconds = liveSec > 0.25 ? liveSec : -1;
                            ShowToast(string.Format(S["FormatSwitchedToast"], preferredFormatVariantKey));
                            OpenLocalPathWithFallbackAsync(targetPath, switchToTab: null, autoPlay: wasPlaying, bypassBusyGuard: true);
                        });
                        return;
                    }

                    int? forcedPres = store.MlpPresentation >= 0 ? store.MlpPresentation : null;
                    TrueHDDecodeResult decRes = TrueHDDecoderService.DecodeTrack(
                        this,
                        bestTrack,
                        newFile.Path,
                        ffLocSnap,
                        truehddPath,
                        forcedPres,
                        null,
                        CancellationToken.None);
                    newDecodedTrueHD = decRes.DecodedTrack;
                    newTrueHDSession = decRes.SessionDirectory;
                    readyTrack = newDecodedTrueHD;
                }

                string targetResolvedPath = meta?.SourceMediaPath ?? targetPath;
                bool sameSong = prevMetaSnap != null &&
                    (string.Equals(prevTitle, meta?.Title, StringComparison.OrdinalIgnoreCase) ||
                     string.IsNullOrWhiteSpace(meta?.Title) ||
                     string.Equals(
                         ResolveCanonicalSongKey(prevTitle, prevPathSnap),
                         ResolveCanonicalSongKey(meta?.Title, targetResolvedPath),
                         StringComparison.OrdinalIgnoreCase));

                // W62.1: Resolve exact sub-sample Atmos <-> Lossless master offset & ppm drift so swaps never jump or lose beat sync
                double timelineOffsetSamples = 0.0;
                double timelineDriftPpm = 0.0;
                int timelineOffsetSr = 0;
                bool invertTimelineMapping = false;
                if (sameSong && prevTrackSnap != null) {
                    bool prevIsAtmos = IsTrackMultichannelOrAtmos(prevTrackSnap, prevPathSnap);
                    bool targetIsAtmos = IsTrackMultichannelOrAtmos(readyTrack, targetResolvedPath);
                    if (prevIsAtmos != targetIsAtmos) {
                        invertTimelineMapping = !prevIsAtmos && targetIsAtmos;
                        string canonKey = ResolveCanonicalSongKey(
                            !string.IsNullOrWhiteSpace(meta?.Title) ? meta.Title : prevTitle,
                            targetResolvedPath);
                        bool hasSync = false;
                        if (activeTwinSnap != null && activeTwinSnap.HasSyncedLosslessTwin) {
                            timelineOffsetSamples = activeTwinSnap.SyncResult.BaseOffsetSamples;
                            timelineDriftPpm = activeTwinSnap.SyncResult.DriftPpm;
                            timelineOffsetSr = activeTwinSnap.SampleRate >= 8000 ? activeTwinSnap.SampleRate : 48000;
                            hasSync = true;
                            CacheCrossVariantAlignment(canonKey, timelineOffsetSamples, timelineDriftPpm, timelineOffsetSr, activeTwinSnap.SyncResult.Confidence);
                        } else if (TryGetCachedCrossVariantAlignment(canonKey, out double cOff, out double cDrift, out int cSr, out _)) {
                            timelineOffsetSamples = cOff;
                            timelineDriftPpm = cDrift;
                            timelineOffsetSr = cSr;
                            hasSync = true;
                        }
                        if (!hasSync && !uiDestroyed && myGen == Volatile.Read(ref variantSwitchGeneration)) {
                            CavernizeTrack atmosTr = prevIsAtmos ? prevTrackSnap : readyTrack;
                            string atmosP = prevIsAtmos ? prevPathSnap : targetResolvedPath;
                            CavernizeTrack lossTr = prevIsAtmos ? readyTrack : prevTrackSnap;
                            string lossP = prevIsAtmos ? targetResolvedPath : prevPathSnap;
                            if (LosslessTwinDiscoveryService.TryComputeCrossVariantSync(
                                this, atmosTr, atmosP, lossTr, lossP, ffLocSnap, CancellationToken.None,
                                out Cavern.Restoration.SubSampleSyncResult syncRes, out int syncSr)) {
                                timelineOffsetSamples = syncRes.BaseOffsetSamples;
                                timelineDriftPpm = syncRes.DriftPpm;
                                timelineOffsetSr = syncSr;
                                CacheCrossVariantAlignment(canonKey, timelineOffsetSamples, timelineDriftPpm, timelineOffsetSr, syncRes.Confidence);
                                AppLogger.Info(
                                    $"W62.1 HotSwap sync ({(invertTimelineMapping ? "FLAC->Atmos" : "Atmos->FLAC")}): " +
                                    $"offset={timelineOffsetSamples:0.00} smp ({timelineOffsetSamples * 1000.0 / Math.Max(1, timelineOffsetSr):0.00} ms), " +
                                    $"drift={timelineDriftPpm:+0.00;-0.00;0.00} ppm, conf={syncRes.Confidence:0.00}");
                            }
                        }
                    }
                }

                // W62.6: Retain current synced FLAC twin & resolve target session twin + target LUFS BEFORE HotSwapTrackSeamless
                Cavernize.Logic.Spatial.LgsrConfig lgsrCfgSnap = store.BuildLgsrConfig();
                int lgsrCfgHash = ComputeLgsrConfigHash(lgsrCfgSnap);
                if (activeTwinSnap != null && activeTwinSnap.HasSyncedLosslessTwin && !string.IsNullOrEmpty(prevPathSnap)) {
                    RetainSessionLosslessTwin(prevPathSnap, lastLgsrSyncedConfigHash, activeTwinSnap);
                }
                bool targetAlreadyLossless = LosslessTwinDiscoveryService.IsTrackAlreadyLossless(readyTrack, targetResolvedPath);
                bool targetNeedsTwin = lgsrCfgSnap.Enabled && lgsrCfgSnap.AutoDiscoverTwin && !(lgsrCfgSnap.BypassOnAlreadyLossless && targetAlreadyLossless);
                Cavernize.Logic.Spatial.UniversalLosslessTwinProvider preboundTwin = null;
                if (targetNeedsTwin) {
                    TryGetSessionLosslessTwin(targetResolvedPath, lgsrCfgHash, out preboundTwin);
                }
                bool armStandby = targetNeedsTwin && preboundTwin == null;

                float targetPrimedLufs = float.NaN;
                if (meta?.TrackIntegratedLufs is float tagLufs && float.IsFinite(tagLufs)) {
                    targetPrimedLufs = tagLufs;
                    if (!string.IsNullOrEmpty(targetResolvedPath)) {
                        AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(ApplicationContext, targetResolvedPath, tagLufs);
                    }
                } else if (!string.IsNullOrEmpty(targetResolvedPath) &&
                    AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(ApplicationContext, targetResolvedPath, out float cachedTargetLufs)) {
                    targetPrimedLufs = cachedTargetLufs;
                } else if (store.LoudnessNormModeIndex > 0 && !string.IsNullOrEmpty(targetResolvedPath) && File.Exists(targetResolvedPath)) {
                    try {
                        float? scanned = AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                            ApplicationContext, targetResolvedPath, ffLocSnap, startupDelayMs: 0, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        if (scanned.HasValue && float.IsFinite(scanned.Value)) {
                            targetPrimedLufs = scanned.Value;
                        }
                    } catch {
                        // Best-effort loudness pre-scan before swap
                    }
                }

                double liveSec = (wasPlaying && playerEngine.IsPlaying)
                    ? playerEngine.CurrentSeconds
                    : (wasPlaying ? baseSec + (SystemClock.ElapsedRealtime() - startElapsedMs) / 1000.0 : baseSec);
                AudioFile swappedOldFile = null;
                ExternalDecodedTrack swappedOldDecoded = null;
                string swappedOldFallback = null;
                string swappedOldTrueHDSession = null;

                if (!uiDestroyed && myGen == Volatile.Read(ref variantSwitchGeneration) && readyTrack.Supported && readyTrack.Codec != Codec.TrueHD) {
                    // Serialize HotSwapTrackSeamless + engine ownership transfer on background threads only (NEVER wait variantSwapLock on UI thread)
                    variantSwapLock.Wait();
                    try {
                        if (!uiDestroyed && myGen == Volatile.Read(ref variantSwitchGeneration) && readyTrack.Supported && readyTrack.Codec != Codec.TrueHD) {
                            liveSec = (wasPlaying && playerEngine.IsPlaying)
                                ? playerEngine.CurrentSeconds
                                : (wasPlaying ? baseSec + (SystemClock.ElapsedRealtime() - startElapsedMs) / 1000.0 : baseSec);
                            try {
                                RecordActiveTrackMeasuredLoudnessIfValid();
                                double crossOffset = ComputeCrossVariantNeuralOffsetSamples(readyTrack, targetResolvedPath, out double crossDriftPpm);
                                playerEngine.HotSwapTrackSeamless(
                                    readyTrack,
                                    liveSec,
                                    upmixingSettings,
                                    renderingSettings,
                                    preserveNeuralStems: sameSong,
                                    neuralReferenceOffset: crossOffset,
                                    neuralReferenceDriftPpm: crossDriftPpm,
                                    useLiveCursor: sameSong && playerEngine.TotalSeconds > 0,
                                    timelineOffsetSamples: timelineOffsetSamples,
                                    timelineDriftPpm: timelineDriftPpm,
                                    timelineOffsetSampleRate: timelineOffsetSr,
                                    invertTimelineMapping: invertTimelineMapping,
                                    primedTrackLufs: targetPrimedLufs,
                                    preboundLosslessTwin: preboundTwin,
                                    updateLosslessReference: true,
                                    armLgsrStandbyDelay: armStandby);
                                lastLoudnessMeasuredPath = targetResolvedPath ?? "";
                                bool engineRetained = playbackStateManager != null && ReferenceEquals(playbackStateManager.Engine, playerEngine);
                                if (!(uiDestroyed && engineRetained) && (uiDestroyed || myGen != Volatile.Read(ref variantSwitchGeneration))) {
                                    try { if (playerEngine != null) playerEngine.IsPlaying = false; } catch { }
                                    swapped = false;
                                } else {
                                    swapped = true;
                                    (swappedOldFile, swappedOldDecoded, swappedOldFallback, swappedOldTrueHDSession) =
                                        SwapEngineOwnedResources(newFile, newDecodedTrueHD, newFallbackDir, newTrueHDSession);
                                    if (DiagnosticFlightRecorderService.IsRecording) {
                                        DiagnosticFlightRecorderService.RecordEvent(
                                            "variant_hotswap",
                                            "AUDIO",
                                            $"ok=true codec={readyTrack.Codec} sr={readyTrack.SampleRate} sameSong={sameSong} liveSec={liveSec:0.00} offsetSamples={timelineOffsetSamples:0.0} driftPpm={timelineDriftPpm:0.0} primedLufs={targetPrimedLufs:0.0} twin={(preboundTwin != null)} standby={armStandby}");
                                    }
                                }
                            } catch (Exception swapEx) {
                                AppLogger.Warn($"HotSwapTrackSeamless fallback: {swapEx.Message}");
                                if (DiagnosticFlightRecorderService.IsRecording) {
                                    DiagnosticFlightRecorderService.RecordEvent(
                                        "variant_hotswap",
                                        "AUDIO",
                                        $"ok=false codec={readyTrack.Codec} sr={readyTrack.SampleRate} err={DiagnosticRecorderSecurity.SanitizeText(swapEx.Message)}");
                                }
                                swapped = false;
                            }
                        }
                    } finally {
                        variantSwapLock.Release();
                    }
                }

                RunOnUiThread(() => {
                    if (!IsActiveUiOwner() || myGen != Volatile.Read(ref variantSwitchGeneration) || readyTrack == null) {
                        bool engineRetainedNow = playbackStateManager != null && ReferenceEquals(playbackStateManager.Engine, playerEngine);
                        bool canUpdateRetained = swapped && uiDestroyed && engineRetainedNow && playbackStateManager.IsCurrentOwner(playbackOwnerToken);
                        if (canUpdateRetained) {
                            playbackStateManager.TryGetRetainedMediaState(out RetainedMediaSessionState prevRetained);
                            MediaArtworkMetadata nextMeta = meta ?? currentMediaMeta ?? prevRetained?.CurrentMediaMeta;
                            Bitmap nextArt = nextMeta?.ArtworkBitmap;
                            Bitmap prevArt = prevMetaSnap?.ArtworkBitmap;
                            if (prevArt != null && !ReferenceEquals(prevArt, nextArt) && !prevArt.IsRecycled) {
                                try { prevArt.Dispose(); } catch { }
                                prevMetaSnap.ArtworkBitmap = null;
                            }
                            Bitmap prevRetArt = prevRetained?.CurrentMediaMeta?.ArtworkBitmap;
                            if (prevRetArt != null && !ReferenceEquals(prevRetArt, nextArt) && !ReferenceEquals(prevRetArt, prevArt) && !prevRetArt.IsRecycled) {
                                try { prevRetArt.Dispose(); } catch { }
                                prevRetained.CurrentMediaMeta.ArtworkBitmap = null;
                            }
                            LoadedFile = newFile;
                            selectedTrack = bestTrack;
                            decodedTrueHDTrack = newDecodedTrueHD;
                            activeTrueHDSessionDir = newTrueHDSession;
                            activeFallbackSessionDir = newFallbackDir;
                            currentMediaMeta = nextMeta;
                            currentMediaUri = targetVariant.ContentUri;
                            playbackStateManager.SaveRetainedMediaState(new RetainedMediaSessionState(
                                newFile,
                                bestTrack,
                                newDecodedTrueHD,
                                newTrueHDSession,
                                newFallbackDir,
                                preboundTwin ?? activeTwinSnap ?? prevRetained?.ActiveLosslessTwin,
                                nextMeta,
                                targetVariant.ContentUri), playbackOwnerToken);
                        } else {
                            DisposeBitmapSafe(meta);
                        }
                        if (!swapped) {
                            OffloadBackgroundCleanup(
                                oldFile: newFile,
                                oldDecoded: newDecodedTrueHD,
                                oldDir1: newTrueHDSession,
                                oldDir2: newFallbackDir);
                        } else {
                            RetainedMediaSessionState liveRetained = null;
                            if (uiDestroyed && engineRetainedNow && !canUpdateRetained) {
                                playbackStateManager.TryGetRetainedMediaState(out liveRetained);
                                MediaArtworkMetadata nextMeta = meta ?? currentMediaMeta ?? liveRetained?.CurrentMediaMeta;
                                RetainedMediaSessionState handedOff = new(
                                    newFile,
                                    bestTrack,
                                    newDecodedTrueHD,
                                    newTrueHDSession,
                                    newFallbackDir,
                                    preboundTwin ?? activeTwinSnap ?? liveRetained?.ActiveLosslessTwin,
                                    nextMeta,
                                    targetVariant.ContentUri);
                                playbackStateManager.ApplyExternalMediaSwap(handedOff);
                                LoadedFile = newFile;
                                selectedTrack = bestTrack;
                                decodedTrueHDTrack = newDecodedTrueHD;
                                activeTrueHDSessionDir = newTrueHDSession;
                                activeFallbackSessionDir = newFallbackDir;
                            }
                            // playerEngine already bound newFile/newDecodedTrueHD -> NEVER dispose them while alive; only clean detached old handles
                            ExternalDecodedTrack staleDecoded = (swappedOldDecoded != null &&
                                !ReferenceEquals(swappedOldDecoded, decodedTrueHDTrack) &&
                                !ReferenceEquals(swappedOldDecoded, newDecodedTrueHD) &&
                                !ReferenceEquals(swappedOldDecoded, liveRetained?.DecodedTrueHDTrack) &&
                                !IsSessionProtectedByQueue(swappedOldTrueHDSession))
                                ? swappedOldDecoded
                                : null;
                            AudioFile staleFile = (swappedOldFile != null &&
                                !ReferenceEquals(swappedOldFile, LoadedFile) &&
                                !ReferenceEquals(swappedOldFile, newFile) &&
                                !ReferenceEquals(swappedOldFile, liveRetained?.LoadedFile) &&
                                renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(swappedOldFile)) == null)
                                ? swappedOldFile
                                : null;
                            string staleTrueHd = (!string.IsNullOrEmpty(swappedOldTrueHDSession) &&
                                !string.Equals(swappedOldTrueHDSession, activeTrueHDSessionDir, StringComparison.Ordinal) &&
                                !string.Equals(swappedOldTrueHDSession, newTrueHDSession, StringComparison.Ordinal) &&
                                !string.Equals(swappedOldTrueHDSession, liveRetained?.ActiveTrueHDSessionDir, StringComparison.Ordinal) &&
                                !IsSessionProtectedByQueue(swappedOldTrueHDSession))
                                ? swappedOldTrueHDSession
                                : null;
                            string staleFallback = (!string.IsNullOrEmpty(swappedOldFallback) &&
                                !string.Equals(swappedOldFallback, activeFallbackSessionDir, StringComparison.Ordinal) &&
                                !string.Equals(swappedOldFallback, newFallbackDir, StringComparison.Ordinal) &&
                                !string.Equals(swappedOldFallback, liveRetained?.ActiveFallbackSessionDir, StringComparison.Ordinal) &&
                                !IsSessionProtectedByQueue(swappedOldFallback))
                                ? swappedOldFallback
                                : null;
                            if (!(uiDestroyed && engineRetainedNow && !canUpdateRetained)) {
                                OffloadBackgroundCleanup(oldFile: staleFile, oldDecoded: staleDecoded, oldDir1: staleTrueHd, oldDir2: staleFallback);
                            }
                            if (uiDestroyed && !engineRetainedNow) {
                                var leaked = TakeEngineOwnedResources();
                                OffloadBackgroundCleanup(
                                    oldFile: leaked.oldFile,
                                    oldDecoded: leaked.oldDecoded,
                                    oldDir1: leaked.oldTrueHdSession,
                                    oldDir2: leaked.oldFallbackDir);
                            }
                        }
                        return;
                    }

                    // Preserve high-res artwork & synced lyrics from current song to prevent visual flash
                    if (meta != null && sameSong) {
                        if (!meta.HasEmbeddedArtwork && prevMetaSnap != null && IsBitmapUsable(prevMetaSnap.ArtworkBitmap)) {
                            meta.ArtworkBitmap = prevMetaSnap.ArtworkBitmap;
                            meta.HasEmbeddedArtwork = prevMetaSnap.HasEmbeddedArtwork;
                            meta.PrimaryAccent = prevMetaSnap.PrimaryAccent;
                            meta.SecondaryAccent = prevMetaSnap.SecondaryAccent;
                        }
                        if ((meta.Lyrics == null || !meta.Lyrics.HasLyrics) && prevMetaSnap?.Lyrics?.HasLyrics == true) {
                            meta.Lyrics = prevMetaSnap.Lyrics;
                        }
                        if (string.IsNullOrWhiteSpace(meta.Title)) meta.Title = prevMetaSnap?.Title;
                        if (string.IsNullOrWhiteSpace(meta.Artist)) meta.Artist = prevMetaSnap?.Artist;
                        if (string.IsNullOrWhiteSpace(meta.Album)) meta.Album = prevMetaSnap?.Album;
                    }

                    if (!swapped) {
                        // Safe fallback if seamless swap couldn't initialize
                        pendingSeekAfterLoadSeconds = liveSec > 0.25 ? liveSec : -1;
                        pendingAutoPlayAfterLoad = wasPlaying;
                        activeFallbackSessionDir = newFallbackDir;
                        OpenContent(newFile, meta);
                        pendingAutoPlayAfterLoad = false;
                        return;
                    }

                    MediaArtworkMetadata oldMeta = currentMediaMeta;
                    AudioFile oldFile = LoadedFile;
                    ExternalDecodedTrack oldDecoded = decodedTrueHDTrack;
                    string oldTrueHDSession = activeTrueHDSessionDir;
                    string oldFallback = activeFallbackSessionDir;

                    // Update active references without stopping AudioTrack or tearing down playback
                    LoadedFile = newFile;
                    selectedTrack = bestTrack;
                    decodedTrueHDTrack = newDecodedTrueHD;
                    activeTrueHDSessionDir = newTrueHDSession;
                    activeFallbackSessionDir = newFallbackDir;
                    currentMediaMeta = meta;
                    currentMediaUri = targetVariant.ContentUri;
                    SyncTrackLyricsMoodToEngine();
                    SetLiveTrackSourceItems();
                    SyncRetainedMediaStateToService();

                    // Keep current stage mode (Cover or Lyrics) intact without flashing
                    if (sameSong && meta?.HasVideo != true && musicStageMode != PlayerStageMode.Video) {
                        lastStageBoundPath = meta?.SourceMediaPath ?? newFile.Path ?? "";
                    }

                    if (wasPlaying && !playerEngine.IsPlaying) {
                        bool focusOk = playbackStateManager == null || playbackStateManager.PrepareForPlaybackStart(
                            playerEngine.CurrentSeconds,
                            playerEngine.TotalSeconds,
                            currentMediaUri?.ToString() ?? LoadedFile?.Path,
                            currentMediaMeta?.Title,
                            audioDeviceProfileManager?.CurrentDevice?.DisplayName,
                            audioOutput?.Diagnostics.SampleRate ?? 48000);
                        if (focusOk) {
                            playerEngine.IsPlaying = true;
                            audioOutput.Start();
                        } else {
                            AppLogger.Warn("AUDIO", "SwitchActiveTrackVariant: audio focus denied by system.");
                        }
                    } else if (playerEngine.IsPlaying) {
                        playbackStateManager?.NotifyPlaybackStateChanged(
                            true,
                            playerEngine.CurrentSeconds,
                            playerEngine.TotalSeconds,
                            currentMediaUri?.ToString() ?? LoadedFile?.Path,
                            currentMediaMeta?.Title,
                            audioDeviceProfileManager?.CurrentDevice?.DisplayName,
                            audioOutput?.Diagnostics.SampleRate ?? 48000,
                            hasSession: true);
                    }
                    if (meta?.HasVideo == true) {
                        musicVideoStage?.SeekTo(liveSec);
                    }

                    EnsureActiveQueueForCurrentFile(targetPath);
                    SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(meta?.Title) ? meta.Title : Path.GetFileName(newFile.Path));
                    string details = string.Join(" | ", readyTrack.Details.Select(d => $"{d.property}: {d.value}"));
                    SetWorkspaceSummaryText($"{readyTrack.FormatHeader}\n{details}");

                    mediaNotification?.UpdateMetadata(
                        !string.IsNullOrWhiteSpace(meta?.Title) ? meta.Title : Path.GetFileNameWithoutExtension(newFile.Path),
                        !string.IsNullOrWhiteSpace(meta?.Artist) ? meta.Artist : $"Cavernize 3D • {readyTrack.FormatHeader}",
                        !string.IsNullOrWhiteSpace(meta?.Album) ? meta.Album : readyTrack.FormatHeader,
                        playerEngine.TotalSeconds,
                        meta?.ArtworkBitmap);
                    if (wasPlaying || playerEngine.IsPlaying) {
                        mediaNotification?.UpdatePlaybackState(playerEngine.IsPlaying, playerEngine.CurrentSeconds, showNotification: true);
                    }

                    RebuildInlineTrackList();
                    RefreshConverterTrackInfo();
                    RefreshContainerOptions();
                    SyncPlaybackUi(playerEngine.IsPlaying, playerEngine.CurrentSeconds, playerEngine.TotalSeconds);
                    SyncNeuralReferenceOffsetForActiveTrack(readyTrack);
                    if (!(playerEngine?.NeuralStage?.HasPlayableSeparatedStems ?? false)) {
                        TryAutoBindCachedNeuralStemsAsync(readyTrack, startupDelayMs: wasPlaying ? 1500 : 0);
                    }
                    if (preboundTwin != null) {
                        activeLosslessTwin = preboundTwin;
                        lastLgsrSyncedPath = targetResolvedPath;
                        lastLgsrSyncedConfigHash = lgsrCfgHash;
                        playerEngine.LgsrStage.SetActiveTrackLosslessStatus(false);
                        SyncRetainedMediaStateToService();
                        RefreshLgsrUi();
                    } else {
                        StartLosslessTwinDiscoveryAsync(readyTrack, startupDelayMs: wasPlaying ? 4500 : 1200);
                    }
                    ScheduleNextTrackLoudnessPreScan(targetResolvedPath);
                    NotifyUiDomainChanged(
                        UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.Neural | UiStateDomain.Playback,
                        immediate: true);
                    RefreshMusicPlayerUi();
                    ShowToast(string.Format(S["FormatSwitchedToast"], preferredFormatVariantKey));

                    // Dispose superseded artwork ONLY AFTER committing currentMediaMeta & refreshing UI
                    Bitmap oldBmp = oldMeta?.ArtworkBitmap;
                    if (oldBmp != null && !ReferenceEquals(oldBmp, currentMediaMeta?.ArtworkBitmap) && !oldBmp.IsRecycled) {
                        try { oldBmp.Dispose(); } catch { }
                        oldMeta.ArtworkBitmap = null;
                    }

                    // Clean up previous file/session resources off-UI AFTER engine has atomically switched
                    ExternalDecodedTrack disposeDecoded = (oldDecoded != null && !ReferenceEquals(oldDecoded, newDecodedTrueHD) && !IsSessionProtectedByQueue(oldTrueHDSession))
                        ? oldDecoded
                        : null;
                    AudioFile disposeFile = (oldFile != null && !ReferenceEquals(oldFile, newFile) && renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(oldFile)) == null)
                        ? oldFile
                        : null;
                    string cleanTrueHdDir = (!string.IsNullOrEmpty(oldTrueHDSession) && !string.Equals(oldTrueHDSession, newTrueHDSession, StringComparison.Ordinal) &&
                        !IsSessionProtectedByQueue(oldTrueHDSession)) ? oldTrueHDSession : null;
                    string cleanFallbackDir = (!string.IsNullOrEmpty(oldFallback) && !string.Equals(oldFallback, newFallbackDir, StringComparison.Ordinal) &&
                        !IsSessionProtectedByQueue(oldFallback)) ? oldFallback : null;
                    OffloadBackgroundCleanup(oldFile: disposeFile, oldDecoded: disposeDecoded, oldDir1: cleanTrueHdDir, oldDir2: cleanFallbackDir);

                    ExternalDecodedTrack extraDecoded = (swappedOldDecoded != null && !ReferenceEquals(swappedOldDecoded, oldDecoded) &&
                        !ReferenceEquals(swappedOldDecoded, newDecodedTrueHD) && !IsSessionProtectedByQueue(swappedOldTrueHDSession))
                        ? swappedOldDecoded
                        : null;
                    AudioFile extraFile = (swappedOldFile != null && !ReferenceEquals(swappedOldFile, oldFile) &&
                        !ReferenceEquals(swappedOldFile, newFile) && renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(swappedOldFile)) == null)
                        ? swappedOldFile
                        : null;
                    string extraTrueHd = (!string.IsNullOrEmpty(swappedOldTrueHDSession) && !string.Equals(swappedOldTrueHDSession, oldTrueHDSession, StringComparison.Ordinal) &&
                        !string.Equals(swappedOldTrueHDSession, newTrueHDSession, StringComparison.Ordinal) && !IsSessionProtectedByQueue(swappedOldTrueHDSession))
                        ? swappedOldTrueHDSession
                        : null;
                    string extraFallback = (!string.IsNullOrEmpty(swappedOldFallback) && !string.Equals(swappedOldFallback, oldFallback, StringComparison.Ordinal) &&
                        !string.Equals(swappedOldFallback, newFallbackDir, StringComparison.Ordinal) && !IsSessionProtectedByQueue(swappedOldFallback))
                        ? swappedOldFallback
                        : null;
                    OffloadBackgroundCleanup(oldFile: extraFile, oldDecoded: extraDecoded, oldDir1: extraTrueHd, oldDir2: extraFallback);
                });
            } catch (Exception ex) {
                DisposeBitmapSafe(meta);
                if (!swapped) {
                    OffloadBackgroundCleanup(oldFile: newFile, oldDecoded: newDecodedTrueHD, oldDir1: newTrueHDSession, oldDir2: newFallbackDir);
                }
                AppLogger.Error("SwitchActiveTrackVariant", ex);
                RunOnUiThread(() => {
                    if (!uiDestroyed && myGen == Volatile.Read(ref variantSwitchGeneration)) {
                        ShowLoadFailureDialog(ex);
                    }
                });
            }
        });
    }

    void DrainVariantSwapBeforeMutation(int timeoutMs = -1) {
        Interlocked.Increment(ref variantSwitchGeneration);
        bool acquired = false;
        try {
            if (timeoutMs >= 0) {
                acquired = variantSwapLock.Wait(timeoutMs);
            } else {
                variantSwapLock.Wait();
                acquired = true;
            }
        } catch {
            // Best-effort drain during lifecycle teardown
        } finally {
            if (acquired) {
                try { variantSwapLock.Release(); } catch { }
            }
        }
    }

    internal void DrainAndDisposeMediaOnDestroy() {
        DrainVariantSwapBeforeMutation(500);
        playerEngine?.CancelMicVoiceprintCalibration();
        playerEngine?.Dispose();
        var leftover = TakeEngineOwnedResources();
        try { leftover.oldDecoded?.Dispose(); } catch { }
        try { leftover.oldFile?.Dispose(); } catch { }
        if (decodedTrueHDTrack != null && !ReferenceEquals(decodedTrueHDTrack, leftover.oldDecoded)) {
            try { decodedTrueHDTrack.Dispose(); } catch { }
        }
        if (LoadedFile != null && !ReferenceEquals(LoadedFile, leftover.oldFile)) {
            try { LoadedFile.Dispose(); } catch { }
        }
        if (!string.IsNullOrEmpty(leftover.oldTrueHdSession)) TrueHDDecoderService.CleanupWorkDirectory(leftover.oldTrueHdSession);
        if (!string.IsNullOrEmpty(leftover.oldFallbackDir)) TrueHDDecoderService.CleanupWorkDirectory(leftover.oldFallbackDir);
        if (!string.IsNullOrEmpty(activeTrueHDSessionDir) && !string.Equals(activeTrueHDSessionDir, leftover.oldTrueHdSession, StringComparison.Ordinal)) {
            TrueHDDecoderService.CleanupWorkDirectory(activeTrueHDSessionDir);
        }
        if (!string.IsNullOrEmpty(activeFallbackSessionDir) && !string.Equals(activeFallbackSessionDir, leftover.oldFallbackDir, StringComparison.Ordinal)) {
            TrueHDDecoderService.CleanupWorkDirectory(activeFallbackSessionDir);
        }
    }

    public void OpenContent(AudioFile file) => OpenContent(file, null);

    void OpenContent(AudioFile file, MediaArtworkMetadata meta) {
        DrainVariantSwapBeforeMutation();
        AudioFile prevFile = LoadedFile;
        ExternalDecodedTrack prevDecoded = decodedTrueHDTrack;
        string prevTrueHDSession = activeTrueHDSessionDir;
        StopPlayback();
        var prevOwned = TakeEngineOwnedResources();
        MediaArtworkMetadata prevMeta = currentMediaMeta;
        bool deferMetaExtract = meta == null && !string.IsNullOrEmpty(file?.Path);
        currentMediaMeta = meta ?? (deferMetaExtract
            ? new MediaArtworkMetadata {
                Title = Path.GetFileNameWithoutExtension(file.Path),
                SourceMediaPath = file.Path
            }
            : null);

        LoadedFile = file;
        SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(currentMediaMeta?.Title)
            ? currentMediaMeta.Title
            : Path.GetFileName(file.Path));
        AppLogger.Info($"Opened file: '{file.Path}', tracks={file.Tracks.Count}, embeddedArt={currentMediaMeta?.HasEmbeddedArtwork}");

        if (file.Tracks.Count > 0) {
            CavernizeTrack best = file.Tracks
                .Where(x => x.Codec != Codec.Unknown && x.Supported)
                .OrderBy(x => x.Codec)
                .FirstOrDefault() ?? file.Tracks[0];
            SelectedTrack = best;
        } else {
            SelectedTrack = null;
        }

        // Track current engine-owned handles AFTER StopPlayback & SelectedTrack binding
        SwapEngineOwnedResources(file, decodedTrueHDTrack, activeFallbackSessionDir, activeTrueHDSessionDir);
        SyncRetainedMediaStateToService();

        // D7: deterministically dispose superseded container/file handles off-UI AFTER playerEngine stopped/detached
        ExternalDecodedTrack supersededDecoded = (prevDecoded != null && !ReferenceEquals(prevDecoded, decodedTrueHDTrack) && !IsSessionProtectedByQueue(prevTrueHDSession))
            ? prevDecoded
            : null;
        AudioFile supersededFile = (prevFile != null && !ReferenceEquals(prevFile, file) && renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevFile)) == null)
            ? prevFile
            : null;
        OffloadBackgroundCleanup(oldFile: supersededFile, oldDecoded: supersededDecoded);

        ExternalDecodedTrack ownedOldDecoded = (prevOwned.oldDecoded != null &&
            !ReferenceEquals(prevOwned.oldDecoded, prevDecoded) &&
            !ReferenceEquals(prevOwned.oldDecoded, decodedTrueHDTrack) &&
            !IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldDecoded
            : null;
        AudioFile ownedOldFile = (prevOwned.oldFile != null &&
            !ReferenceEquals(prevOwned.oldFile, prevFile) &&
            !ReferenceEquals(prevOwned.oldFile, file) &&
            renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevOwned.oldFile)) == null)
            ? prevOwned.oldFile
            : null;
        string ownedOldTrueHd = (!string.IsNullOrEmpty(prevOwned.oldTrueHdSession) &&
            !string.Equals(prevOwned.oldTrueHdSession, prevTrueHDSession, StringComparison.Ordinal) &&
            !string.Equals(prevOwned.oldTrueHdSession, activeTrueHDSessionDir, StringComparison.Ordinal) &&
            !IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldTrueHdSession
            : null;
        string ownedOldFallback = (!string.IsNullOrEmpty(prevOwned.oldFallbackDir) &&
            !string.Equals(prevOwned.oldFallbackDir, activeFallbackSessionDir, StringComparison.Ordinal) &&
            !IsSessionProtectedByQueue(prevOwned.oldFallbackDir))
            ? prevOwned.oldFallbackDir
            : null;
        OffloadBackgroundCleanup(oldFile: ownedOldFile, oldDecoded: ownedOldDecoded, oldDir1: ownedOldTrueHd, oldDir2: ownedOldFallback);

        discoveredSubtitles = [];
        activeSubtitleTrackId = null;
        activeSubtitleCues = [];
        musicVideoStage?.SetSubtitles(activeSubtitleCues);
        if (deferMetaExtract) {
            string extractPath = file.Path;
            string extractName = Path.GetFileName(extractPath);
            AudioFile targetFile = file;
            _ = Task.Run(() => {
                MediaArtworkMetadata extracted = MediaMetadataHelper.Extract(this, null, extractPath, extractName);
                RunOnUiThread(() => {
                    if (!IsActiveUiOwner() || LoadedFile != targetFile) {
                        DisposeBitmapSafe(extracted);
                        return;
                    }
                    MediaArtworkMetadata stale = currentMediaMeta;
                    currentMediaMeta = extracted;
                    SyncRetainedMediaStateToService();
                    SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(extracted?.Title)
                        ? extracted.Title
                        : Path.GetFileName(targetFile.Path));
                    if (extracted?.HasVideo == true) {
                        StartBackgroundSubtitleDiscovery(targetFile.Path);
                    }
                    StartBackgroundOnlineEnrichment(extracted);
                    RefreshMusicPlayerUi();
                    Bitmap staleBmp = stale?.ArtworkBitmap;
                    if (stale != null && !ReferenceEquals(stale, extracted) &&
                        staleBmp != null && !ReferenceEquals(staleBmp, currentMediaMeta?.ArtworkBitmap) && !staleBmp.IsRecycled) {
                        try { staleBmp.Dispose(); } catch { }
                        stale.ArtworkBitmap = null;
                    }
                });
            });
        } else {
            if (currentMediaMeta?.HasVideo == true) {
                StartBackgroundSubtitleDiscovery(file?.Path);
            }
            StartBackgroundOnlineEnrichment(currentMediaMeta);
        }
        RefreshMusicPlayerUi();
        Bitmap prevBmp = prevMeta?.ArtworkBitmap;
        if (prevMeta != null && !ReferenceEquals(prevMeta, currentMediaMeta) &&
            prevBmp != null && !ReferenceEquals(prevBmp, currentMediaMeta?.ArtworkBitmap) && !prevBmp.IsRecycled) {
            try { prevBmp.Dispose(); } catch { }
            prevMeta.ArtworkBitmap = null;
        }
    }

    void StartBackgroundSubtitleDiscovery(string fallbackPath) {
        string mediaPath = currentMediaMeta?.SourceMediaPath;
        if (string.IsNullOrEmpty(mediaPath)) mediaPath = fallbackPath;
        string title = currentMediaMeta?.Title ?? "";
        Android.Net.Uri uriSnap = currentMediaUri;
        Task.Run(() => {
            List<SubtitleTrackInfo> tracks = SubtitleService.DiscoverTracks(this, uriSnap, mediaPath, title, ffmpeg);
            RunOnUiThread(() => {
                if (uiDestroyed) return;
                discoveredSubtitles = tracks;
                // Auto-enable first external subtitle if found alongside video
                SubtitleTrackInfo autoExt = tracks.FirstOrDefault(t => !string.IsNullOrEmpty(t.ExternalFilePath));
                if (autoExt != null && string.IsNullOrEmpty(activeSubtitleTrackId)) {
                    SelectSubtitleTrack(autoExt);
                }
            });
        });
    }

    CavernizeTrack GetActiveTrack() => decodedTrueHDTrack ?? selectedTrack;

    bool IsSessionProtectedByQueue(string sessionDir) {
        if (string.IsNullOrEmpty(sessionDir)) {
            return false;
        }
        string full = Path.GetFullPath(sessionDir);
        return protectedQueuePaths.Any(p => p.StartsWith(full, StringComparison.OrdinalIgnoreCase));
    }

    IEnumerable<string> CollectActiveProtectedFiles(string alsoKeep = null) {
        List<string> list = [];
        if (!string.IsNullOrEmpty(alsoKeep)) {
            list.Add(alsoKeep);
        }
        if (LoadedFile != null && !string.IsNullOrEmpty(LoadedFile.Path)) {
            list.Add(LoadedFile.Path);
        }
        if (!string.IsNullOrEmpty(activeTrueHDSessionDir)) {
            list.Add(activeTrueHDSessionDir);
        }
        if (!string.IsNullOrEmpty(activeFallbackSessionDir)) {
            list.Add(activeFallbackSessionDir);
        }
        foreach (string p in protectedQueuePaths) {
            list.Add(p);
        }
        return list;
    }

    void OffloadBackgroundCleanup(
        AudioFile oldFile = null,
        ExternalDecodedTrack oldDecoded = null,
        string oldDir1 = null,
        string oldDir2 = null,
        IReadOnlyList<string> orphanProtected = null) {
        if (oldFile == null && oldDecoded == null &&
            string.IsNullOrEmpty(oldDir1) && string.IsNullOrEmpty(oldDir2) && orphanProtected == null) {
            return;
        }
        Context appCtx = ApplicationContext;
        _ = Task.Run(() => {
            try {
                try { Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background); } catch { }
                if (oldDecoded != null) {
                    try { oldDecoded.Dispose(); } catch { }
                }
                if (oldFile != null) {
                    try { oldFile.Dispose(); } catch { }
                }
                if (!string.IsNullOrEmpty(oldDir1)) {
                    TrueHDDecoderService.CleanupWorkDirectory(oldDir1);
                }
                if (!string.IsNullOrEmpty(oldDir2)) {
                    TrueHDDecoderService.CleanupWorkDirectory(oldDir2);
                }
                if (orphanProtected != null && appCtx != null) {
                    TrueHDDecoderService.CleanupOrphanedCache(appCtx, orphanProtected);
                }
            } catch {
                // Best-effort off-UI cleanup
            }
        });
    }

    void ClearDecodedTrueHDState() {
        truehdPrepareGeneration++;
        truehdPrepareCts?.Cancel();
        truehdPrepareCts?.Dispose();
        truehdPrepareCts = null;
        isPreparingTrueHD = false;

        ExternalDecodedTrack oldDecoded = decodedTrueHDTrack;
        decodedTrueHDTrack = null;
        string oldSession = activeTrueHDSessionDir;
        activeTrueHDSessionDir = null;

        ExternalDecodedTrack disposeDecoded = (oldDecoded != null && !protectedQueuePaths.Contains(oldDecoded.RawBitstreamPath ?? "") &&
            !IsSessionProtectedByQueue(oldSession)) ? oldDecoded : null;
        string cleanSession = (!string.IsNullOrEmpty(oldSession) && !IsSessionProtectedByQueue(oldSession)) ? oldSession : null;
        OffloadBackgroundCleanup(oldDecoded: disposeDecoded, oldDir1: cleanSession);
    }

    public void Reset() {
        DrainVariantSwapBeforeMutation();
        Interlocked.Increment(ref queueResolveGeneration);
        StopPlayback();
        ExternalDecodedTrack prevDecodedBeforeClear = decodedTrueHDTrack;
        string prevTrueHdBeforeClear = activeTrueHDSessionDir;
        ClearDecodedTrueHDState();
        environment.Reset();
        var prevOwned = TakeEngineOwnedResources();
        AudioFile disposeFile = null;
        if (LoadedFile != null && renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(LoadedFile)) == null) {
            disposeFile = LoadedFile;
            LoadedFile = null;
        }
        string cleanFallback = null;
        if (!string.IsNullOrEmpty(activeFallbackSessionDir) && !IsSessionProtectedByQueue(activeFallbackSessionDir)) {
            cleanFallback = activeFallbackSessionDir;
            activeFallbackSessionDir = null;
        }
        OffloadBackgroundCleanup(oldFile: disposeFile, oldDir1: cleanFallback);

        AudioFile ownedOldFile = (prevOwned.oldFile != null &&
            !ReferenceEquals(prevOwned.oldFile, disposeFile) &&
            !ReferenceEquals(prevOwned.oldFile, LoadedFile) &&
            renderQueue.Jobs.FirstOrDefault(x => x.IsUsingFile(prevOwned.oldFile)) == null)
            ? prevOwned.oldFile
            : null;
        ExternalDecodedTrack ownedOldDecoded = (prevOwned.oldDecoded != null &&
            !ReferenceEquals(prevOwned.oldDecoded, prevDecodedBeforeClear) &&
            !IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldDecoded
            : null;
        string ownedOldTrueHd = (!string.IsNullOrEmpty(prevOwned.oldTrueHdSession) &&
            !string.Equals(prevOwned.oldTrueHdSession, prevTrueHdBeforeClear, StringComparison.Ordinal) &&
            !IsSessionProtectedByQueue(prevOwned.oldTrueHdSession))
            ? prevOwned.oldTrueHdSession
            : null;
        string ownedOldFallback = (!string.IsNullOrEmpty(prevOwned.oldFallbackDir) &&
            !string.Equals(prevOwned.oldFallbackDir, cleanFallback, StringComparison.Ordinal) &&
            !IsSessionProtectedByQueue(prevOwned.oldFallbackDir))
            ? prevOwned.oldFallbackDir
            : null;
        OffloadBackgroundCleanup(oldFile: ownedOldFile, oldDecoded: ownedOldDecoded, oldDir1: ownedOldTrueHd, oldDir2: ownedOldFallback);

        MediaArtworkMetadata oldMeta = currentMediaMeta;
        currentMediaMeta = null;
        currentMediaUri = null;
        discoveredSubtitles = [];
        activeSubtitleTrackId = null;
        activeSubtitleCues = [];
        selectedTrack = null;
        SetFallbackTrackSourceItems(null);
        fileDetailsExpanded = false;
        SetWorkspaceHeaderText(S["SelectFilePill"]);
        SetWorkspaceSummaryText("");
        mediaNotification?.CancelNotification();
        SyncRetainedMediaStateToService();
        RefreshMusicPlayerUi();
        Bitmap oldBmp = oldMeta?.ArtworkBitmap;
        if (oldBmp != null && !ReferenceEquals(oldBmp, currentMediaMeta?.ArtworkBitmap) && !oldBmp.IsRecycled) {
            try { oldBmp.Dispose(); } catch { }
            oldMeta.ArtworkBitmap = null;
        }
        RebuildInlineTrackList();
        report = new PostRenderReport(environment.Listener);
    }

    static bool TryBuildQueueFromSnapshot(
        MediaLibrarySnapshot snap,
        string targetPath,
        IReadOnlyList<LibraryTrackItem> existingQueue,
        int filterMode,
        bool hideNonMusic,
        int folderFilterMode,
        IReadOnlyList<string> selectedFolders,
        AudioTierCategory? preferredCategory,
        Context variantScoreCtx,
        out List<LibraryTrackItem> newQueue,
        out int newIndex,
        out int updatedExistingIdx,
        out LibraryTrackItem updatedExistingItem) {
        newQueue = null;
        newIndex = -1;
        updatedExistingIdx = -1;
        updatedExistingItem = null;
        if (snap == null || string.IsNullOrWhiteSpace(targetPath)) {
            return false;
        }
        LibraryTrackItem match = snap.Tracks.FirstOrDefault(t => string.Equals(t.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (match == null) {
            return false;
        }

        // Check if current activeLibraryQueue already contains another format variant of this exact song
        if (existingQueue != null && existingQueue.Count > 0) {
            List<LibraryTrackItem> matchVariants = MediaLibraryService.FindVariantsForTrack(
                snap, targetPath, match.Title, match.EffectiveAlbumArtist, match.Album);
            for (int i = 0; i < existingQueue.Count; i++) {
                if (matchVariants.Any(v => string.Equals(v.FilePath, existingQueue[i].FilePath, StringComparison.OrdinalIgnoreCase))) {
                    updatedExistingIdx = i;
                    updatedExistingItem = match;
                    return true;
                }
            }
        }

        LibraryAlbumGroup alb = snap.Albums.FirstOrDefault(a => a.Tracks.Contains(match));
        List<LibraryTrackItem> group = alb != null && alb.Tracks.Count > 1
            ? alb.Tracks
            : snap.Tracks.Where(t => string.Equals(t.FolderPath, match.FolderPath, StringComparison.OrdinalIgnoreCase)).ToList();

        List<LibraryTrackItem> filteredGroup = group
            .Where(t => MediaLibraryService.PassesAllFilters(
                t, filterMode, hideNonMusic, folderFilterMode, selectedFolders))
            .ToList();
        List<LibraryTrackItem> useList = filteredGroup.Contains(match) ? filteredGroup : group;
        List<LibraryMergedTrack> merged = MediaLibraryService.MergeAlbumTrackVariants(useList);
        List<LibraryTrackItem> built = new(merged.Count);
        foreach (LibraryMergedTrack m in merged) {
            LibraryTrackItem pick = m.Variants.Contains(match)
                ? match
                : (preferredCategory.HasValue
                    ? AudioQualityAnalyzer.PickBestVariantForNextTrack(m.Variants, preferredCategory.Value, variantScoreCtx)
                    : m.Primary);
            built.Add(pick ?? m.Primary);
        }
        int idx = built.IndexOf(match);
        if (built.Count > 0 && idx >= 0) {
            newQueue = built;
            newIndex = idx;
            return true;
        }
        return false;
    }

    bool TryEnsureActiveQueueFromMemory(string targetPath) {
        if (string.IsNullOrWhiteSpace(targetPath)) {
            return false;
        }
        int existingIdx = activeLibraryQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0) {
            activeLibraryQueueIndex = existingIdx;
            return true;
        }

        MediaLibrarySnapshot snap = librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        if (snap == null) {
            return false;
        }
        List<string> selectedFolders = store.GetLibraryFilterFolders();
        if (TryBuildQueueFromSnapshot(
            snap,
            targetPath,
            activeLibraryQueue,
            store.LibraryFilterMode,
            store.LibraryHideNonMusic,
            store.LibraryFolderFilterMode,
            selectedFolders,
            preferredAudioCategory,
            this,
            out List<LibraryTrackItem> newQueue,
            out int newIdx,
            out int updatedExistingIdx,
            out LibraryTrackItem updatedExistingItem)) {
            if (updatedExistingIdx >= 0) {
                activeLibraryQueue[updatedExistingIdx] = updatedExistingItem;
                activeLibraryQueueIndex = updatedExistingIdx;
                return true;
            }
            activeLibraryQueue.Clear();
            activeLibraryQueue.AddRange(newQueue);
            activeLibraryQueueIndex = newIdx;
            return true;
        }
        return false;
    }

    void EnsureActiveQueueForCurrentFileAsync(string targetPath, Action onResolved = null) {
        if (TryEnsureActiveQueueFromMemory(targetPath)) {
            onResolved?.Invoke();
            return;
        }
        if (string.IsNullOrWhiteSpace(targetPath)) {
            onResolved?.Invoke();
            return;
        }

        int myGen = Interlocked.Increment(ref queueResolveGeneration);
        Context appCtx = ApplicationContext;
        string cacheRoot = CacheDir?.AbsolutePath ?? "";
        int filterMode = store.LibraryFilterMode;
        bool hideNonMusic = store.LibraryHideNonMusic;
        int folderFilterMode = store.LibraryFolderFilterMode;
        List<string> selectedFolders = store.GetLibraryFilterFolders();
        AudioTierCategory? prefCat = preferredAudioCategory;
        List<LibraryTrackItem> queueSnap = activeLibraryQueue.ToList();

        _ = Task.Run(() => {
            List<LibraryTrackItem> resolvedQueue = null;
            int resolvedIdx = -1;
            int updatedExistingIdx = -1;
            LibraryTrackItem updatedExistingItem = null;
            bool matchedFromSnapshot = false;

            try {
                MediaLibrarySnapshot snap = librarySnapshot ?? MediaLibraryService.CachedSnapshot ?? MediaLibraryService.TryLoadCachedSnapshot(appCtx);
                if (snap != null && TryBuildQueueFromSnapshot(
                    snap,
                    targetPath,
                    queueSnap,
                    filterMode,
                    hideNonMusic,
                    folderFilterMode,
                    selectedFolders,
                    prefCat,
                    appCtx,
                    out resolvedQueue,
                    out resolvedIdx,
                    out updatedExistingIdx,
                    out updatedExistingItem)) {
                    matchedFromSnapshot = true;
                }

                if (!matchedFromSnapshot) {
                    // Fallback: enumerate sibling media files in the same folder outside app cache
                    string dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                        (string.IsNullOrEmpty(cacheRoot) || !dir.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase))) {
                        List<string> siblings = Directory.EnumerateFiles(dir)
                            .Where(f => MediaLibraryService.IsSupportedMediaExtension(Path.GetExtension(f)))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        resolvedQueue = new List<LibraryTrackItem>(siblings.Count);
                        foreach (string s in siblings) {
                            resolvedQueue.Add(new LibraryTrackItem {
                                FilePath = s,
                                Title = Path.GetFileNameWithoutExtension(s),
                                FolderPath = dir,
                                FolderName = Path.GetFileName(dir) ?? "",
                                FormatBadge = Path.GetExtension(s).TrimStart('.').ToUpperInvariant()
                            });
                        }
                        resolvedIdx = resolvedQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
                    }
                }
            } catch {
                // Keep queue empty on scoped folder error
            }

            RunOnUiThread(() => {
                if (uiDestroyed || myGen != Volatile.Read(ref queueResolveGeneration)) {
                    return;
                }
                string currentPath = LoadedFile?.Path ?? currentMediaMeta?.SourceMediaPath ?? "";
                if (!string.IsNullOrEmpty(currentPath) &&
                    !string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase)) {
                    return;
                }
                if (updatedExistingIdx >= 0 && updatedExistingIdx < activeLibraryQueue.Count && updatedExistingItem != null) {
                    activeLibraryQueue[updatedExistingIdx] = updatedExistingItem;
                    activeLibraryQueueIndex = updatedExistingIdx;
                } else if (resolvedQueue != null && resolvedQueue.Count > 0) {
                    activeLibraryQueue.Clear();
                    activeLibraryQueue.AddRange(resolvedQueue);
                    activeLibraryQueueIndex = resolvedIdx;
                } else if (activeLibraryQueue.FindIndex(x => string.Equals(x.FilePath, targetPath, StringComparison.OrdinalIgnoreCase)) < 0) {
                    activeLibraryQueue.Clear();
                    activeLibraryQueueIndex = -1;
                }
                onResolved?.Invoke();
            });
        });
    }

    void EnsureActiveQueueForCurrentFile(string targetPath) {
        if (!TryEnsureActiveQueueFromMemory(targetPath)) {
            EnsureActiveQueueForCurrentFileAsync(targetPath);
        }
    }

    void OnSelectedTrackChanged() {
        StopPlayback();
        CancelNeuralTrackPrep(silent: true);
        ClearDecodedTrueHDState();
        if (selectedTrack == null) {
            fileDetailsExpanded = false;
            SetWorkspaceSummaryText("");
            SetFallbackTrackSourceItems(null);
            playerEngine?.BindSeparatedNeuralTrack(null);
            playerEngine?.VocalMixMatchStage?.ApplySongDna(Cavern.VocalChain.VocalMixDnaProfile.CreateStudioDefault());
            mediaNotification?.CancelNotification();
            RefreshPlayerSourcesList();
            RefreshMusicPlayerUi();
            RefreshExtractorChecklist();
            RefreshConverterTrackInfo();
            RebuildInlineTrackList();
            RefreshNeuralPrepUi();
            SyncRetainedMediaStateToService();
            return;
        }

        bool shouldAutoPlay = pendingAutoPlayAfterLoad;
        pendingAutoPlayAfterLoad = false;
        if (DiagnosticFlightRecorderService.IsRecording) {
            DiagnosticFlightRecorderService.RecordEvent(
                "track_switch",
                "AUDIO",
                $"codec={selectedTrack.Codec} sr={selectedTrack.SampleRate} supported={selectedTrack.Supported} autoPlay={shouldAutoPlay} hdr='{DiagnosticRecorderSecurity.SanitizeText(selectedTrack.FormatHeader ?? "")}'");
        }

        if (selectedTrack.Codec == Codec.TrueHD) {
            AppLogger.Info($"Selected TrueHD track: {selectedTrack.FormatHeader}");
            SetFallbackTrackSourceItems(null);
            RebuildInlineTrackList();
            RefreshConverterTrackInfo();
            RefreshContainerOptions();
            RefreshMusicPlayerUi();
            SyncRetainedMediaStateToService();
            if (!suppressAutoTrueHDPrepare) {
                PrepareSelectedTrueHDTrackAsync(selectedTrack, autoPlayAfter: shouldAutoPlay);
            }
            return;
        }

        // Bind track & offload HotSwapTrackSeamless off UI thread so Atmos/FLAC/Opus switching causes 0 freezes
        BindActiveTrackToUiAndPlayer(selectedTrack, autoPlayAfter: shouldAutoPlay && selectedTrack.Supported && !(playerEngine?.IsPlaying ?? false));
    }

    void BindActiveTrackToUiAndPlayer(CavernizeTrack activeTrack, bool autoPlayAfter = false) {
        BindActiveTrackToUiAndPlayerOffUi(activeTrack, autoPlayAfter);
    }

    string lastLoudnessMeasuredPath = "";
    CancellationTokenSource nextTrackLoudnessCts;

    void RecordActiveTrackMeasuredLoudnessIfValid() {
        try {
            if (string.IsNullOrWhiteSpace(lastLoudnessMeasuredPath) || playerEngine == null) {
                return;
            }
            // W63.2: Require >= 18 s of live analyzed playback before overwriting cached integrated LUFS
            // so skipping a track during a quiet intro never poisons the persistent loudness cache.
            if (playerEngine.LoudnessMeterStage.AnalyzedSeconds < 18.0) {
                return;
            }
            float integrated = playerEngine.LoudnessMeterStage.Snapshot.IntegratedLufs;
            if (float.IsFinite(integrated) && integrated >= -55f && integrated <= 3f) {
                AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(ApplicationContext, lastLoudnessMeasuredPath, integrated);
            }
        } catch {
            // Best-effort loudness caching
        }
    }

    void PrimeEngineLoudnessForPath(string trackPath, MediaArtworkMetadata meta) {
        lastLoudnessMeasuredPath = trackPath ?? "";
        if (playerEngine == null) {
            return;
        }
        if (meta?.TrackIntegratedLufs is float tagLufs && float.IsFinite(tagLufs)) {
            playerEngine.PrimeTrackLoudnessLufs(tagLufs);
            if (!string.IsNullOrEmpty(trackPath)) {
                AudioQualityAnalyzer.RecordMeasuredTrackIntegratedLufs(ApplicationContext, trackPath, tagLufs);
            }
            AppLogger.Info($"W51.6 Loudness primed from embedded tag: {tagLufs:F1} LUFS ({Path.GetFileName(trackPath ?? "")})");
            return;
        }
        if (!string.IsNullOrEmpty(trackPath) &&
            AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(ApplicationContext, trackPath, out float cachedLufs)) {
            playerEngine.PrimeTrackLoudnessLufs(cachedLufs);
            AppLogger.Info($"W51.6 Loudness primed from cache: {cachedLufs:F1} LUFS ({Path.GetFileName(trackPath)})");
        }
    }

    void ScheduleNextTrackLoudnessPreScan(string currentTrackPath) {
        try { nextTrackLoudnessCts?.Cancel(); } catch { }
        CancellationTokenSource cts = new();
        nextTrackLoudnessCts = cts;
        CancellationToken ct = cts.Token;

        string nextQueuePath = null;
        if (activeLibraryQueue != null && activeLibraryQueueIndex >= 0 && activeLibraryQueueIndex + 1 < activeLibraryQueue.Count) {
            nextQueuePath = activeLibraryQueue[activeLibraryQueueIndex + 1]?.FilePath;
        }
        // W62.6: Also collect sibling format variants of the current song (e.g., FLAC twin when Atmos plays)
        // so switching Atmos <-> FLAC always has exact cached LUFS ready before sample 0.
        List<string> siblingVariantPaths = [];
        try {
            MediaLibrarySnapshot snap = librarySnapshot ?? MediaLibraryService.CachedSnapshot;
            if (snap != null && !string.IsNullOrEmpty(currentTrackPath)) {
                List<LibraryTrackItem> variants = MediaLibraryService.FindVariantsForTrack(
                    snap, currentTrackPath, currentMediaMeta?.Title, currentMediaMeta?.Artist, currentMediaMeta?.Album);
                for (int i = 0; i < variants.Count; i++) {
                    string vp = variants[i]?.FilePath;
                    if (!string.IsNullOrEmpty(vp) &&
                        !string.Equals(vp, currentTrackPath, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(vp)) {
                        siblingVariantPaths.Add(vp);
                    }
                }
            }
        } catch {
            // Best-effort sibling variant lookup
        }
        string ffmpegLoc = ffmpeg?.Found == true ? ffmpeg.Location : null;
        Context appCtx = ApplicationContext;

        _ = Task.Run(async () => {
            try {
                // 1. Pre-scan sibling format variants of the active song first (instant 0 dB FLAC<->Atmos switches!)
                for (int i = 0; i < siblingVariantPaths.Count; i++) {
                    string sibPath = siblingVariantPaths[i];
                    if (!AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(appCtx, sibPath, out _)) {
                        await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                            appCtx, sibPath, ffmpegLoc, startupDelayMs: i == 0 ? 3000 : 500, ct).ConfigureAwait(false);
                    }
                }
                // 2. Pre-scan next track in album/queue (eliminates loud next-track transition spikes!)
                if (!string.IsNullOrEmpty(nextQueuePath) && File.Exists(nextQueuePath)) {
                    float? nextLufs = await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                        appCtx, nextQueuePath, ffmpegLoc, startupDelayMs: 4500, ct).ConfigureAwait(false);
                    if (nextLufs.HasValue) {
                        AppLogger.Info($"W51.6 Pre-scanned next album track loudness: {nextLufs.Value:F1} LUFS ({Path.GetFileName(nextQueuePath)})");
                    }
                }
                // 3. Also pre-scan current track if uncached so future replays & cross-variant switches start at 0 dB error
                if (!string.IsNullOrEmpty(currentTrackPath) && File.Exists(currentTrackPath) &&
                    !AudioQualityAnalyzer.TryGetCachedTrackIntegratedLufs(appCtx, currentTrackPath, out _)) {
                    await AudioQualityAnalyzer.PreScanTrackIntegratedLufsAsync(
                        appCtx, currentTrackPath, ffmpegLoc, startupDelayMs: 6000, ct).ConfigureAwait(false);
                }
            } catch (System.OperationCanceledException) {
                // Superseded by track change
            } catch (ObjectDisposedException) {
                // CTS already disposed during teardown
            } catch {
                // Best-effort background pre-scan
            } finally {
                try { cts.Dispose(); } catch { }
            }
        });
    }

}
