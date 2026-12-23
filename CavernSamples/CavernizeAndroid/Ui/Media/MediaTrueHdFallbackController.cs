using Android.Content;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.Models;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Ui.Export;
using CavernizeAndroid.Ui.Shell;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Media;

/// <summary>
/// Handles resilient container/codec fallbacks (FFmpeg TrueHD/EAC3/AC3 extraction, MediaCodec, FFmpeg WAV),
/// decode preflight space estimation, TrueHD session cleanup, and queue-protected off-UI resource disposal.
/// </summary>
public sealed class MediaTrueHdFallbackController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="MediaTrueHdFallbackController"/> bound to <paramref name="ui"/>.</summary>
    public MediaTrueHdFallbackController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    void ReportProgressSafe(string text, double progress) => ui.RunOnUiThreadSafe(() => {
        ui.Controllers.Get<MainRootLayoutController>()?.SetWorkspaceHeaderText(text);
        ui.Controllers.Get<ExportTabController>()?.SetConvertStatus(text, progress);
    });

    /// <summary>Checks via Android <c>MediaExtractor</c> whether <paramref name="resolved"/> contains only video tracks.</summary>
    public static bool HasVideoOnlyTrackViaMediaExtractor(string resolved) {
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

    /// <summary>Opens <paramref name="resolved"/> with native Cavern readers, falling back to smart container/codec decoding.</summary>
    public AudioFile OpenAudioFileResilient(string resolved, out string fallbackSessionDir) {
        fallbackSessionDir = null;
        string ext = Path.GetExtension(resolved);
        if (ext.Equals(".atmos", StringComparison.OrdinalIgnoreCase)) {
            if (!File.Exists(resolved + ".audio")) {
                throw new InvalidDataException(ui.S["DamfMissingAudioError"]);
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

    /// <summary>Estimates channel count from a probed channel summary string for storage preflight checks.</summary>
    public static int EstimateDecodeChannelCount(string channelSummary) {
        if (string.IsNullOrWhiteSpace(channelSummary)) return 8;
        if (channelSummary.Contains("mono", StringComparison.OrdinalIgnoreCase)) return 1;
        if (channelSummary.Contains("stereo", StringComparison.OrdinalIgnoreCase)) return 2;
        if (channelSummary.Contains("5.1", StringComparison.OrdinalIgnoreCase)) return 6;
        return 8;
    }

    /// <summary>Estimates temporary storage bytes required to extract or decode a stream.</summary>
    public static long EstimateDecodeRequiredBytes(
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

    /// <summary>Decodes an audio stream to WAV via FFmpeg after checking free storage space.</summary>
    public AudioFile TryDecodeViaFfmpegWavWithPreflight(
        string resolved,
        ContainerProbeResult probe,
        ProbedAudioStream streamInfo,
        Container guessedContainer,
        long sourceFileBytes,
        out string workDirOut) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        workDirOut = null;
        string workRoot = TrueHDDecoderService.GetWorkRoot(host);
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
            ReportProgressSafe(s["DecodingFallback"], -1);
            bool ffOk = TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                ui.Ffmpeg.Location, resolved, streamIdx, outWav, "wav",
                probe?.DurationSeconds ?? 0,
                (p, msg) => ReportProgressSafe(msg, p));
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

    /// <summary>Probes containers and cascades through spatial extraction, fast FFmpeg lossless, MediaCodec, and universal FFmpeg WAV fallbacks.</summary>
    public AudioFile TryOpenWithSmartFallbacks(string resolved, out string fallbackSessionDir) {
        MainActivity host = ui.Host;
        AndroidStrings s = ui.S;
        AndroidFFmpegRunner ffmpeg = ui.Ffmpeg;
        fallbackSessionDir = null;
        if (string.IsNullOrEmpty(resolved) || !File.Exists(resolved)) {
            throw new InvalidOperationException(s["MediaDecodeFailedCorrupt"]);
        }
        long sourceFileBytes = new FileInfo(resolved).Length;
        if (sourceFileBytes < 16) {
            throw new InvalidOperationException(s["MediaDecodeFailedCorrupt"]);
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
            ReportProgressSafe(s["ProbingContainer"], -1);
            probe = TrueHDDecoderService.ProbeContainerWithFFmpeg(ffmpeg.Location, resolved);
            ProbedAudioStream spatialStream = probe.AudioStreams.FirstOrDefault(st => st.IsTrueHD)
                ?? probe.AudioStreams.FirstOrDefault(st => st.IsEnhancedAC3)
                ?? probe.AudioStreams.FirstOrDefault(st => st.IsAC3);

            if (spatialStream != null) {
                string workRoot = TrueHDDecoderService.GetWorkRoot(host);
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
                        ReportProgressSafe(s["ExtractingTrueHD"], -1);
                        string rawThd = Path.Combine(workDir, "extracted.thd");
                        bool ok = TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                            ffmpeg.Location, resolved, spatialStream.StreamIndex, rawThd, "truehd",
                            probe.DurationSeconds,
                            (p, msg) => ReportProgressSafe(msg, p));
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
                            (p, msg) => ReportProgressSafe(msg, p));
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
            throw new InvalidOperationException(s["VideoNoAudioTrack"]);
        }
        if (probe != null && probe.AudioStreams.Count == 0 && !string.IsNullOrWhiteSpace(probe.RawOutput) &&
            (probe.RawOutput.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("could not find codec", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase) ||
             probe.RawOutput.Contains("End of file", StringComparison.OrdinalIgnoreCase))) {
            throw new InvalidOperationException(s["MediaDecodeFailedCorrupt"]);
        }
        if (probe != null && probe.AudioStreams.Count == 0 && guessedContainer != Container.NotContainer) {
            throw new InvalidOperationException(s["VideoNoAudioTrack"]);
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
        ReportProgressSafe(s["DecodingFallback"], -1);
        string wavCacheDir = Path.Combine(host.CacheDir.AbsolutePath, "decoded_fallback");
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
                p => ReportProgressSafe($"{s["DecodingFallback"]} ({p:0%})", p));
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
                throw new NotSupportedException(s["TrueHDContainerNeedTools"], mediaEx);
            }
            throw new InvalidOperationException(s["MediaDecodeFailedCorrupt"], mediaEx);
        }
    }

    /// <summary>Infers the original source <see cref="Codec"/> and lossiness flag from FFmpeg codec names or file extensions.</summary>
    public static (Codec SourceCodec, bool IsLossy) InferFallbackCodecAndLossy(string sourcePath, string ffCodecName) {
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

    /// <summary>Returns <c>true</c> if <paramref name="sessionDir"/> is still referenced by queued render jobs.</summary>
    public bool IsSessionProtectedByQueue(string sessionDir) {
        if (string.IsNullOrEmpty(sessionDir)) {
            return false;
        }
        string full = Path.GetFullPath(sessionDir);
        lock (ui.ShellState.protectedQueuePaths) {
            return ui.ShellState.protectedQueuePaths.Any(p => p.StartsWith(full, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Collects all active file and session directory paths that orphan cleanup must preserve.</summary>
    public IEnumerable<string> CollectActiveProtectedFiles(string alsoKeep = null) {
        MainActivity host = ui.Host;
        List<string> list = [];
        if (!string.IsNullOrEmpty(alsoKeep)) {
            list.Add(alsoKeep);
        }
        if (host.LoadedFile != null && !string.IsNullOrEmpty(host.LoadedFile.Path)) {
            list.Add(host.LoadedFile.Path);
        }
        if (!string.IsNullOrEmpty(ui.ShellState.activeTrueHDSessionDir)) {
            list.Add(ui.ShellState.activeTrueHDSessionDir);
        }
        if (!string.IsNullOrEmpty(ui.ShellState.activeFallbackSessionDir)) {
            list.Add(ui.ShellState.activeFallbackSessionDir);
        }
        lock (ui.ShellState.protectedQueuePaths) {
            foreach (string p in ui.ShellState.protectedQueuePaths) {
                list.Add(p);
            }
        }
        return list;
    }

    /// <summary>Disposes superseded files/tracks and cleans work directories on a background thread.</summary>
    public void OffloadBackgroundCleanup(
        AudioFile oldFile = null,
        ExternalDecodedTrack oldDecoded = null,
        string oldDir1 = null,
        string oldDir2 = null,
        IReadOnlyList<string> orphanProtected = null) {
        if (oldFile == null && oldDecoded == null &&
            string.IsNullOrEmpty(oldDir1) && string.IsNullOrEmpty(oldDir2) && orphanProtected == null) {
            return;
        }
        Context appCtx = ui.AppContext;
        SemaphoreSlim swapLock = ui.ShellState.variantSwapLock;
        _ = Task.Run(() => {
            bool swapLockAcquired = false;
            try {
                try { Android.OS.Process.SetThreadPriority(Android.OS.ThreadPriority.Background); } catch { }
                swapLock.Wait();
                swapLockAcquired = true;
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
            } finally {
                if (swapLockAcquired) {
                    try { swapLock.Release(); } catch { }
                }
            }
        });
    }

    /// <summary>Cancels any in-flight TrueHD preparation and disposes unqueued TrueHD decoded track/session dirs.</summary>
    public void ClearDecodedTrueHDState() {
        ui.ShellState.truehdPrepareGeneration++;
        CancellationTokenSource cts = Interlocked.Exchange(ref ui.ShellState.truehdPrepareCts, null);
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        ui.ShellState.isPreparingTrueHD = false;

        ExternalDecodedTrack oldDecoded = ui.ShellState.decodedTrueHDTrack;
        ui.ShellState.decodedTrueHDTrack = null;
        string oldSession = ui.ShellState.activeTrueHDSessionDir;
        ui.ShellState.activeTrueHDSessionDir = null;

        bool rawProtected = false;
        if (oldDecoded != null) {
            string rawPath = oldDecoded.RawBitstreamPath ?? "";
            lock (ui.ShellState.protectedQueuePaths) {
                rawProtected = ui.ShellState.protectedQueuePaths.Contains(rawPath);
            }
        }
        bool sessionProtected = IsSessionProtectedByQueue(oldSession);
        ExternalDecodedTrack disposeDecoded = (oldDecoded != null && !rawProtected && !sessionProtected) ? oldDecoded : null;
        string cleanSession = (!string.IsNullOrEmpty(oldSession) && !sessionProtected) ? oldSession : null;
        OffloadBackgroundCleanup(oldDecoded: disposeDecoded, oldDir1: cleanSession);
    }
}
