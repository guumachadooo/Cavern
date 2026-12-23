#nullable enable

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

namespace Cavernize.Logic.Media;

/// <summary>
/// Pure <see cref="Stream"/> container header and metadata tag reader supporting WAV/RIFF, FLAC, ID3v2 (v2.2/v2.3/v2.4),
/// and MP4/M4A containers. Never throws on truncated or unknown streams.
/// </summary>
public static class ContainerTagReader {
    const int MaxTagPayloadBytes = 4 * 1024 * 1024;

    sealed class MutableTags {
        public string? Title;
        public string? Artist;
        public string? AlbumArtist;
        public string? Album;
        public int TrackNumber;
        public int TrackTotal;
        public int DiscNumber;
        public string? Year;
        public string? Genre;
        public string? Comment;
        public string? Codec;
        public int SampleRate;
        public int BitsPerSample;
        public int Channels;
        public double DurationSeconds;
        public bool HasEmbeddedArtwork;
        public string? EmbeddedLyrics;
        public bool HasSyncedLyrics;
        public float? TrackIntegratedLufs;

        public AudioContainerTags ToImmutable() => new() {
            Title = Title,
            Artist = Artist,
            AlbumArtist = AlbumArtist,
            Album = Album,
            TrackNumber = TrackNumber,
            TrackTotal = TrackTotal,
            DiscNumber = DiscNumber,
            Year = Year,
            Genre = Genre,
            Comment = Comment,
            Codec = Codec,
            SampleRate = SampleRate,
            BitsPerSample = BitsPerSample,
            Channels = Channels,
            DurationSeconds = DurationSeconds,
            HasEmbeddedArtwork = HasEmbeddedArtwork,
            EmbeddedLyrics = EmbeddedLyrics,
            TrackIntegratedLufs = TrackIntegratedLufs
        };
    }

    sealed class StreamCursor {
        readonly Stream stream;
        readonly byte[] prefix;
        readonly int prefixLen;
        int prefixPos;
        long logicalPos;

        public long Length { get; }
        public long Position => logicalPos;
        public bool CanSeek => stream.CanSeek;

        public StreamCursor(Stream stream, byte[] prefix, int prefixLen, long length) {
            this.stream = stream;
            this.prefix = prefix;
            this.prefixLen = prefixLen;
            Length = length;
        }

        public int ReadExact(Span<byte> dest) {
            int total = 0;
            if (prefixPos < prefixLen) {
                int fromPrefix = Math.Min(dest.Length, prefixLen - prefixPos);
                prefix.AsSpan(prefixPos, fromPrefix).CopyTo(dest);
                prefixPos += fromPrefix;
                logicalPos += fromPrefix;
                total += fromPrefix;
            }

            while (total < dest.Length) {
                int read = stream.Read(dest[total..]);
                if (read <= 0) {
                    break;
                }
                logicalPos += read;
                total += read;
            }

            return total;
        }

        public void Skip(long count) {
            if (count <= 0) {
                return;
            }

            if (prefixPos < prefixLen) {
                int fromPrefix = (int)Math.Min(count, prefixLen - prefixPos);
                prefixPos += fromPrefix;
                logicalPos += fromPrefix;
                count -= fromPrefix;
            }

            if (count <= 0) {
                return;
            }

            if (stream.CanSeek) {
                long target = Math.Min(Length, logicalPos + count);
                long delta = target - logicalPos;
                if (delta > 0) {
                    stream.Seek(delta, SeekOrigin.Current);
                    logicalPos += delta;
                }
                return;
            }

            Span<byte> scratch = stackalloc byte[4096];
            while (count > 0) {
                int chunk = (int)Math.Min(scratch.Length, count);
                int read = stream.Read(scratch[..chunk]);
                if (read <= 0) {
                    break;
                }
                logicalPos += read;
                count -= read;
            }
        }

        public bool SeekTo(long targetPos) {
            if (targetPos < 0) {
                return false;
            }

            if (targetPos == logicalPos) {
                return true;
            }

            if (targetPos > logicalPos && !stream.CanSeek) {
                Skip(targetPos - logicalPos);
                return logicalPos == targetPos;
            }

            if (!stream.CanSeek) {
                return false;
            }

            long clamped = Math.Min(Length, targetPos);
            if (clamped <= prefixLen) {
                if (logicalPos > prefixLen) {
                    stream.Seek(prefixLen - logicalPos, SeekOrigin.Current);
                }
                prefixPos = (int)clamped;
                logicalPos = clamped;
                return true;
            }

            long streamPos = Math.Max(logicalPos, (long)prefixLen);
            long streamDelta = clamped - streamPos;
            if (streamDelta != 0) {
                stream.Seek(streamDelta, SeekOrigin.Current);
            }
            prefixPos = prefixLen;
            logicalPos = clamped;
            return true;
        }
    }

    /// <summary>
    /// Reads best-effort container audio parameters and metadata tags from <paramref name="stream"/>.
    /// Returns an empty <see cref="AudioContainerTags"/> on unsupported, empty, or truncated streams without throwing.
    /// </summary>
    /// <param name="stream">Readable media stream.</param>
    /// <param name="fileNameHint">Optional file name or extension hint used when magic bytes are ambiguous.</param>
    public static AudioContainerTags Read(Stream stream, string? fileNameHint = null) {
        if (stream == null || !stream.CanRead) {
            return new AudioContainerTags();
        }

        MutableTags tags = new();
        try {
            byte[] sniff = new byte[12];
            int sniffed = 0;
            while (sniffed < sniff.Length) {
                int r = stream.Read(sniff, sniffed, sniff.Length - sniffed);
                if (r <= 0) {
                    break;
                }
                sniffed += r;
            }

            if (sniffed < 4) {
                return tags.ToImmutable();
            }

            long totalLength = stream.CanSeek
                ? Math.Max(sniffed, stream.Length - stream.Position + sniffed)
                : long.MaxValue;

            StreamCursor cursor = new(stream, sniff, sniffed, totalLength);
            string ext = !string.IsNullOrWhiteSpace(fileNameHint)
                ? Path.GetExtension(fileNameHint).ToLowerInvariant()
                : string.Empty;

            if (sniffed >= 12 &&
                ((sniff[0] == 'R' && sniff[1] == 'I' && sniff[2] == 'F' && sniff[3] == 'F') ||
                 (sniff[0] == 'R' && sniff[1] == 'F' && sniff[2] == '6' && sniff[3] == '4')) &&
                sniff[8] == 'W' && sniff[9] == 'A' && sniff[10] == 'V' && sniff[11] == 'E') {
                ParseRiff(cursor, tags);
            } else if (sniff[0] == 'f' && sniff[1] == 'L' && sniff[2] == 'a' && sniff[3] == 'C') {
                ParseFlac(cursor, tags);
            } else if (sniff[0] == 'I' && sniff[1] == 'D' && sniff[2] == '3') {
                if (ext == ".mp3" || string.IsNullOrEmpty(ext)) {
                    tags.Codec = "MP3";
                }
                ParseId3v2(cursor, totalLength, tags);
            } else if (sniffed >= 8 && IsMp4TopLevelBox(sniff)) {
                tags.Codec = ext == ".m4a" ? "AAC" : "MP4";
                ParseMp4(cursor, totalLength, tags);
            } else if (ext == ".wav") {
                ParseRiff(cursor, tags);
            } else if (ext == ".flac") {
                ParseFlac(cursor, tags);
            } else if (ext is ".mp4" or ".m4a" or ".m4v" or ".mov") {
                tags.Codec = ext == ".m4a" ? "AAC" : "MP4";
                ParseMp4(cursor, totalLength, tags);
            }
        } catch {
            // Best-effort parsing: never throw on corrupt or truncated input
        }

        return tags.ToImmutable();
    }

    static bool IsMp4TopLevelBox(ReadOnlySpan<byte> sniff) {
        string fourcc = Encoding.Latin1.GetString(sniff.Slice(4, 4));
        return fourcc is "ftyp" or "moov" or "free" or "wide" or "skip" or "mdat";
    }

    static void ParseRiff(StreamCursor cursor, MutableTags tags) {
        Span<byte> hdr = stackalloc byte[12];
        if (cursor.ReadExact(hdr) < 12) {
            return;
        }

        bool isRiff = hdr[0] == 'R' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == 'F';
        bool isRf64 = hdr[0] == 'R' && hdr[1] == 'F' && hdr[2] == '6' && hdr[3] == '4';
        if ((!isRiff && !isRf64) || hdr[8] != 'W' || hdr[9] != 'A' || hdr[10] != 'V' || hdr[11] != 'E') {
            return;
        }

        tags.Codec = "PCM";
        uint riffSize32 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
        long endPos = (isRf64 || riffSize32 == 0xFFFFFFFFu || riffSize32 == 0)
            ? cursor.Length
            : Math.Min(cursor.Length, 8L + riffSize32);

        Span<byte> chunkHdr = stackalloc byte[8];
        Span<byte> listType = stackalloc byte[4];
        Span<byte> fmtBuf = stackalloc byte[40];
        Span<byte> ds64Buf = stackalloc byte[24];
        uint avgBytesPerSec = 0;
        ulong dataBytes = 0;
        ulong rf64DataBytes = 0;

        for (int n = 0; n < 256 && cursor.Position + 8 <= endPos; n++) {
            if (cursor.ReadExact(chunkHdr) < 8) {
                break;
            }

            string chunkId = Encoding.Latin1.GetString(chunkHdr[..4]);
            uint chunkSize32 = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(4, 4));
            long payloadStart = cursor.Position;
            long chunkSize = (chunkId == "data" && chunkSize32 == 0xFFFFFFFFu && rf64DataBytes > 0)
                ? (long)rf64DataBytes
                : chunkSize32;
            long paddedSize = chunkSize + (chunkSize & 1L);
            long nextPos = payloadStart + paddedSize;

            if (chunkId == "ds64" && chunkSize >= 24 && cursor.ReadExact(ds64Buf) == 24) {
                ulong rf64Riff = BinaryPrimitives.ReadUInt64LittleEndian(ds64Buf.Slice(0, 8));
                rf64DataBytes = BinaryPrimitives.ReadUInt64LittleEndian(ds64Buf.Slice(8, 8));
                if (rf64Riff > 0 && rf64Riff <= (ulong)long.MaxValue - 8UL) {
                    endPos = Math.Min(cursor.Length, 8L + (long)rf64Riff);
                }
            } else if (chunkId == "fmt " && chunkSize >= 16) {
                int toRead = (int)Math.Min(40L, chunkSize);
                int got = cursor.ReadExact(fmtBuf[..toRead]);
                if (got >= 16) {
                    ushort audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(0, 2));
                    ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(2, 2));
                    uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf.Slice(4, 4));
                    avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf.Slice(8, 4));
                    ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(14, 2));

                    tags.Channels = channels;
                    tags.SampleRate = sampleRate <= int.MaxValue ? (int)sampleRate : 0;
                    tags.BitsPerSample = bitsPerSample;

                    if (audioFormat == 3) {
                        tags.Codec = "PCM_Float";
                    } else if (audioFormat == 0xFFFE && got >= 28) {
                        ushort validBits = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuf.Slice(18, 2));
                        if (validBits > 0) {
                            tags.BitsPerSample = validBits;
                        }
                        uint subFormat = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuf.Slice(24, 4));
                        tags.Codec = subFormat == 3 ? "PCM_Float" : "PCM";
                    } else if (audioFormat == 1) {
                        tags.Codec = "PCM";
                    } else if (audioFormat == 0x0055) {
                        tags.Codec = "MP3";
                    }
                }
            } else if (chunkId == "data" && chunkSize > 0) {
                dataBytes = (ulong)chunkSize;
            } else if (chunkId == "LIST" && chunkSize >= 4 && cursor.ReadExact(listType) == 4) {
                if (listType[0] == 'I' && listType[1] == 'N' && listType[2] == 'F' && listType[3] == 'O') {
                    int infoLen = (int)Math.Min(262144L, Math.Max(0, chunkSize - 4L));
                    if (infoLen >= 8) {
                        byte[] buf = new byte[infoLen];
                        int got = cursor.ReadExact(buf);
                        ParseRiffInfoSubchunks(buf.AsSpan(0, got), tags);
                    }
                }
            } else if ((chunkId is "id3 " or "ID3 ") && chunkSize >= 10) {
                ParseId3v2(cursor, Math.Min(endPos, payloadStart + chunkSize), tags);
            }

            if (chunkSize < 0 || nextPos < payloadStart || nextPos > endPos) {
                break;
            }
            if (!cursor.SeekTo(nextPos)) {
                break;
            }
        }

        if (tags.DurationSeconds <= 0 && dataBytes > 0) {
            double bytesPerSec = avgBytesPerSec;
            if (bytesPerSec <= 0 && tags.SampleRate > 0 && tags.Channels > 0 && tags.BitsPerSample > 0) {
                bytesPerSec = tags.SampleRate * (double)tags.Channels * (tags.BitsPerSample / 8.0);
            }
            if (bytesPerSec > 0) {
                tags.DurationSeconds = dataBytes / bytesPerSec;
            }
        }
    }

    static void ParseRiffInfoSubchunks(ReadOnlySpan<byte> span, MutableTags tags) {
        int off = 0;
        while (off + 8 <= span.Length) {
            string id = Encoding.Latin1.GetString(span.Slice(off, 4));
            uint sz = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off + 4, 4));
            off += 8;
            if (sz > (uint)(span.Length - off)) {
                break;
            }

            string text = Encoding.UTF8.GetString(span.Slice(off, (int)sz)).Trim('\0', ' ', '\t', '\r', '\n');
            if (IsMeaningfulText(text)) {
                switch (id) {
                    case "INAM":
                        tags.Title ??= text;
                        break;
                    case "IART":
                        tags.Artist ??= text;
                        break;
                    case "IPRD":
                        tags.Album ??= text;
                        break;
                    case "ITRK":
                        if (TryParseSlashInt(text, out int trk, out int trkTot)) {
                            if (tags.TrackNumber <= 0) {
                                tags.TrackNumber = trk;
                            }
                            if (trkTot > 0 && tags.TrackTotal <= 0) {
                                tags.TrackTotal = trkTot;
                            }
                        }
                        break;
                    case "ICRD":
                        tags.Year ??= text;
                        break;
                    case "IGNR":
                        tags.Genre ??= text;
                        break;
                    case "ICMT":
                        tags.Comment ??= text;
                        break;
                }
            }

            int step = (int)sz + ((int)sz & 1);
            if (step <= 0) {
                continue;
            }
            off += step;
        }
    }

    static void ParseFlac(StreamCursor cursor, MutableTags tags) {
        Span<byte> hdr = stackalloc byte[4];
        if (cursor.ReadExact(hdr) < 4 || hdr[0] != 'f' || hdr[1] != 'L' || hdr[2] != 'a' || hdr[3] != 'C') {
            return;
        }

        tags.Codec = "FLAC";
        Span<byte> si = stackalloc byte[34];

        while (cursor.Position + 4 <= cursor.Length) {
            if (cursor.ReadExact(hdr) < 4) {
                break;
            }

            bool isLast = (hdr[0] & 0x80) != 0;
            int blockType = hdr[0] & 0x7F;
            int blockLen = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
            if (blockLen < 0 || cursor.Position + blockLen > cursor.Length) {
                break;
            }

            long blockEnd = cursor.Position + blockLen;

            if (blockType == 0 && blockLen >= 34) {
                if (cursor.ReadExact(si) == 34) {
                    int sampleRate = (si[10] << 12) | (si[11] << 4) | (si[12] >> 4);
                    int channels = ((si[12] >> 1) & 0x07) + 1;
                    int bitsPerSample = (((si[12] & 0x01) << 4) | (si[13] >> 4)) + 1;
                    long totalSamples = ((long)(si[13] & 0x0F) << 32)
                        | ((long)si[14] << 24)
                        | ((long)si[15] << 16)
                        | ((long)si[16] << 8)
                        | si[17];

                    if (sampleRate > 0) {
                        tags.SampleRate = sampleRate;
                    }
                    tags.Channels = channels;
                    tags.BitsPerSample = bitsPerSample;
                    if (sampleRate > 0 && totalSamples > 0) {
                        tags.DurationSeconds = totalSamples / (double)sampleRate;
                    }
                }
            } else if (blockType == 4 && blockLen <= MaxTagPayloadBytes) {
                byte[] buf = new byte[blockLen];
                int got = cursor.ReadExact(buf);
                ParseVorbisComment(buf.AsSpan(0, got), tags);
            } else if (blockType == 6 && blockLen > 0) {
                tags.HasEmbeddedArtwork = true;
            }

            if (!cursor.SeekTo(blockEnd) || isLast) {
                break;
            }
        }
    }

    static void ParseVorbisComment(ReadOnlySpan<byte> buf, MutableTags tags) {
        if (buf.Length < 8) {
            return;
        }

        int blockEnd = buf.Length;
        int off = 0;
        int vendorLen = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(off, 4));
        off += 4;
        if (vendorLen < 0 || (long)off + vendorLen + 4 > blockEnd) {
            return;
        }
        off += vendorLen;

        int count = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(off, 4));
        off += 4;
        if (count < 0) {
            return;
        }

        for (int i = 0; i < count && (long)off + 4 <= blockEnd; i++) {
            int len = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(off, 4));
            off += 4;
            if (len < 0 || (long)off + len > blockEnd) {
                break;
            }

            string entry = Encoding.UTF8.GetString(buf.Slice(off, len));
            off += len;

            int eq = entry.IndexOf('=');
            if (eq <= 0) {
                continue;
            }

            string key = entry[..eq].Trim().ToUpperInvariant();
            string val = entry[(eq + 1)..].Trim();
            if (!IsMeaningfulText(val)) {
                continue;
            }

            switch (key) {
                case "TITLE":
                    tags.Title ??= val;
                    break;
                case "ARTIST":
                    tags.Artist ??= val;
                    break;
                case "ALBUMARTIST":
                case "ALBUM ARTIST":
                    tags.AlbumArtist ??= val;
                    break;
                case "ALBUM":
                    tags.Album ??= val;
                    break;
                case "TRACKNUMBER":
                case "TRACK":
                    if (TryParseSlashInt(val, out int trk, out int trkTot)) {
                        if (tags.TrackNumber <= 0) {
                            tags.TrackNumber = trk;
                        }
                        if (trkTot > 0 && tags.TrackTotal <= 0) {
                            tags.TrackTotal = trkTot;
                        }
                    }
                    break;
                case "TRACKTOTAL":
                case "TOTALTRACKS":
                    if (tags.TrackTotal <= 0 && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tt) && tt > 0) {
                        tags.TrackTotal = tt;
                    }
                    break;
                case "DISCNUMBER":
                case "DISC":
                    if (tags.DiscNumber <= 0 && TryParseSlashInt(val, out int disc, out _)) {
                        tags.DiscNumber = disc;
                    }
                    break;
                case "DATE":
                case "YEAR":
                    tags.Year ??= val;
                    break;
                case "GENRE":
                    tags.Genre ??= val;
                    break;
                case "COMMENT":
                case "DESCRIPTION":
                    tags.Comment ??= val;
                    break;
                case "METADATA_BLOCK_PICTURE":
                    if (val.Length > 16) {
                        tags.HasEmbeddedArtwork = true;
                    }
                    break;
                case "SYNCEDLYRICS":
                    tags.EmbeddedLyrics = val;
                    tags.HasSyncedLyrics = true;
                    break;
                case "LYRICS":
                case "UNSYNCEDLYRICS":
                    if (!tags.HasSyncedLyrics && string.IsNullOrEmpty(tags.EmbeddedLyrics)) {
                        tags.EmbeddedLyrics = val;
                    }
                    break;
                case "REPLAYGAIN_TRACK_GAIN":
                case "REPLAYGAIN_ALBUM_GAIN":
                case "REPLAYGAIN_GAIN":
                case "R128_TRACK_GAIN":
                case "R128_ALBUM_GAIN":
                case "ITUNNORM":
                    ApplyLoudnessTagIfPresent(key, val, tags);
                    break;
            }
        }
    }

    static void ParseId3v2(StreamCursor cursor, long limitEnd, MutableTags tags) {
        Span<byte> hdr = stackalloc byte[10];
        if (cursor.ReadExact(hdr) < 10 || hdr[0] != 'I' || hdr[1] != 'D' || hdr[2] != '3') {
            return;
        }

        int ver = hdr[3];
        if (ver < 2 || ver > 4) {
            return;
        }

        int tagSize = ReadSyncsafeInt(hdr.Slice(6, 4));
        if (tagSize <= 0) {
            return;
        }

        long tagEnd = Math.Min(limitEnd, cursor.Position + tagSize);

        if ((hdr[5] & 0x40) != 0 && ver >= 3 && cursor.Position + 4 <= tagEnd) {
            Span<byte> extHdr = stackalloc byte[4];
            if (cursor.ReadExact(extHdr) < 4) {
                return;
            }
            int extSize = ver == 4
                ? ReadSyncsafeInt(extHdr)
                : BinaryPrimitives.ReadInt32BigEndian(extHdr) + 4;
            if (extSize > 4 && cursor.Position + (extSize - 4) <= tagEnd) {
                cursor.Skip(extSize - 4);
            }
        }

        int frameHdrLen = ver == 2 ? 6 : 10;
        Span<byte> fHdr = stackalloc byte[10];

        while (cursor.Position + frameHdrLen <= tagEnd) {
            if (cursor.ReadExact(fHdr[..frameHdrLen]) < frameHdrLen) {
                break;
            }
            if (fHdr[0] == 0) {
                break;
            }

            string id = ver == 2
                ? Encoding.Latin1.GetString(fHdr[..3])
                : Encoding.Latin1.GetString(fHdr[..4]);

            int fSize = ver switch {
                2 => (fHdr[3] << 16) | (fHdr[4] << 8) | fHdr[5],
                4 => ReadSyncsafeInt(fHdr.Slice(4, 4)),
                _ => BinaryPrimitives.ReadInt32BigEndian(fHdr.Slice(4, 4))
            };

            if (fSize <= 0 || cursor.Position + fSize > tagEnd) {
                break;
            }

            long frameEnd = cursor.Position + fSize;

            if (id is "APIC" or "PIC") {
                tags.HasEmbeddedArtwork = true;
            } else if ((id is "TIT2" or "TT2" or "TPE1" or "TP1" or "TPE2" or "TP2" or "TALB" or "TAL"
                           or "TRCK" or "TRK" or "TPOS" or "TPA" or "TYER" or "TDRC" or "TYE"
                           or "TCON" or "TCO" or "COMM" or "COM" or "TXXX" or "TXX"
                           or "USLT" or "ULT" or "SYLT") &&
                       fSize <= MaxTagPayloadBytes) {
                byte[] buf = new byte[fSize];
                int got = cursor.ReadExact(buf);
                if (got > 0) {
                    ReadOnlySpan<byte> payload = buf.AsSpan(0, got);
                    if (id is "TXXX" or "TXX") {
                        ParseId3TxxxLoudness(payload, tags);
                    } else if (id == "SYLT") {
                        string sylt = ParseId3SyltAsLrc(payload);
                        if (!string.IsNullOrEmpty(sylt)) {
                            tags.EmbeddedLyrics = sylt;
                            tags.HasSyncedLyrics = true;
                        }
                    } else if (id is "USLT" or "ULT") {
                        if (!tags.HasSyncedLyrics && string.IsNullOrEmpty(tags.EmbeddedLyrics)) {
                            string uslt = ParseId3Uslt(payload);
                            if (IsMeaningfulText(uslt)) {
                                tags.EmbeddedLyrics = uslt;
                            }
                        }
                    } else if (id is "COMM" or "COM") {
                        string comm = ParseId3Uslt(payload).Trim('\0', ' ', '\t', '\r', '\n');
                        if (IsMeaningfulText(comm)) {
                            tags.Comment ??= comm;
                        }
                    } else {
                        string text = DecodeId3Text(payload);
                        if (IsMeaningfulText(text)) {
                            switch (id) {
                                case "TIT2":
                                case "TT2":
                                    tags.Title ??= text;
                                    break;
                                case "TPE1":
                                case "TP1":
                                    tags.Artist ??= text;
                                    break;
                                case "TPE2":
                                case "TP2":
                                    tags.AlbumArtist ??= text;
                                    break;
                                case "TALB":
                                case "TAL":
                                    tags.Album ??= text;
                                    break;
                                case "TRCK":
                                case "TRK":
                                    if (TryParseSlashInt(text, out int trk, out int trkTot)) {
                                        if (tags.TrackNumber <= 0) {
                                            tags.TrackNumber = trk;
                                        }
                                        if (trkTot > 0 && tags.TrackTotal <= 0) {
                                            tags.TrackTotal = trkTot;
                                        }
                                    }
                                    break;
                                case "TPOS":
                                case "TPA":
                                    if (tags.DiscNumber <= 0 && TryParseSlashInt(text, out int disc, out _)) {
                                        tags.DiscNumber = disc;
                                    }
                                    break;
                                case "TYER":
                                case "TDRC":
                                case "TYE":
                                    tags.Year ??= text;
                                    break;
                                case "TCON":
                                case "TCO":
                                    tags.Genre ??= text;
                                    break;
                            }
                        }
                    }
                }
            }

            if (!cursor.SeekTo(frameEnd)) {
                break;
            }
        }
    }

    static void ParseMp4(StreamCursor cursor, long limitEnd, MutableTags tags) {
        WalkMp4Boxes(cursor, limitEnd, depth: 0, inAudioTrack: false, tags);
    }

    static void WalkMp4Boxes(StreamCursor cursor, long endPos, int depth, bool inAudioTrack, MutableTags tags) {
        if (depth > 8) {
            return;
        }

        Span<byte> hdr = stackalloc byte[8];
        Span<byte> extSize = stackalloc byte[8];
        Span<byte> hdlr = stackalloc byte[12];
        Span<byte> peek = stackalloc byte[8];
        bool trackIsAudio = inAudioTrack;

        while (cursor.Position + 8 <= endPos) {
            long boxStart = cursor.Position;
            if (cursor.ReadExact(hdr) < 8) {
                break;
            }

            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            long boxSize = sz32;
            if (sz32 == 1) {
                if (cursor.ReadExact(extSize) < 8) {
                    break;
                }
                ulong extVal = BinaryPrimitives.ReadUInt64BigEndian(extSize);
                if (extVal < 16 || extVal > (ulong)(endPos - boxStart)) {
                    break;
                }
                boxSize = (long)extVal;
            } else if (sz32 == 0) {
                boxSize = endPos - boxStart;
            }

            if (boxSize < 8) {
                break;
            }

            long boxEnd = boxSize > endPos - boxStart ? endPos : boxStart + boxSize;
            string boxType = Encoding.Latin1.GetString(hdr.Slice(4, 4));

            if (boxType is "moov" or "udta" or "trak" or "mdia" or "minf" or "stbl") {
                bool childAudio = boxType == "trak" ? false : trackIsAudio;
                WalkMp4Boxes(cursor, boxEnd, depth + 1, childAudio, tags);
            } else if (boxType == "hdlr" && boxEnd - cursor.Position >= 12) {
                if (cursor.ReadExact(hdlr) == 12) {
                    string handler = Encoding.Latin1.GetString(hdlr.Slice(8, 4));
                    if (handler == "soun") {
                        trackIsAudio = true;
                    }
                }
            } else if (boxType == "mvhd" && tags.DurationSeconds <= 0) {
                ParseMp4Mvhd(cursor, boxEnd, tags);
            } else if (boxType == "stsd" && trackIsAudio && tags.SampleRate <= 0) {
                ParseMp4AudioStsd(cursor, boxEnd, tags);
            } else if (boxType == "meta") {
                if (cursor.Position + 8 <= boxEnd) {
                    if (cursor.ReadExact(peek) == 8) {
                        string possibleBox = Encoding.Latin1.GetString(peek.Slice(4, 4));
                        if (possibleBox is "hdlr" or "ilst" or "mvhd") {
                            cursor.SeekTo(cursor.Position - 8);
                        } else {
                            cursor.SeekTo(cursor.Position - 4);
                        }
                        WalkMp4Boxes(cursor, boxEnd, depth + 1, trackIsAudio, tags);
                    }
                }
            } else if (boxType == "ilst") {
                ParseMp4Ilst(cursor, boxEnd, tags);
            }

            if (!cursor.SeekTo(boxEnd)) {
                break;
            }
        }
    }

    static void ParseMp4Mvhd(StreamCursor cursor, long boxEnd, MutableTags tags) {
        long avail = boxEnd - cursor.Position;
        if (avail < 20) {
            return;
        }

        int toRead = (int)Math.Min(32L, avail);
        Span<byte> buf = stackalloc byte[32];
        int got = cursor.ReadExact(buf[..toRead]);
        if (got < 20) {
            return;
        }

        byte version = buf[0];
        if (version == 0) {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(12, 4));
            uint duration = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(16, 4));
            if (timescale > 0 && duration > 0 && duration != uint.MaxValue) {
                tags.DurationSeconds = duration / (double)timescale;
            }
        } else if (version == 1 && got >= 32) {
            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(20, 4));
            ulong duration = BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(24, 8));
            if (timescale > 0 && duration > 0 && duration != ulong.MaxValue) {
                tags.DurationSeconds = duration / (double)timescale;
            }
        }
    }

    static void ParseMp4AudioStsd(StreamCursor cursor, long boxEnd, MutableTags tags) {
        if (boxEnd - cursor.Position < 44) {
            return;
        }

        Span<byte> stsdHdr = stackalloc byte[8];
        if (cursor.ReadExact(stsdHdr) < 8) {
            return;
        }

        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(stsdHdr.Slice(4, 4));
        if (entryCount == 0 || boxEnd - cursor.Position < 36) {
            return;
        }

        Span<byte> entry = stackalloc byte[36];
        if (cursor.ReadExact(entry) < 36) {
            return;
        }

        string codecTag = Encoding.Latin1.GetString(entry.Slice(4, 4));
        ushort channels = BinaryPrimitives.ReadUInt16BigEndian(entry.Slice(24, 2));
        ushort bits = BinaryPrimitives.ReadUInt16BigEndian(entry.Slice(26, 2));
        uint srFixed = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(32, 4));
        int sampleRate = (int)(srFixed >> 16);

        if (channels > 0) {
            tags.Channels = channels;
        }
        if (bits > 0) {
            tags.BitsPerSample = bits;
        }
        if (sampleRate > 0) {
            tags.SampleRate = sampleRate;
        }

        tags.Codec = codecTag switch {
            "alac" => "ALAC",
            "fLaC" => "FLAC",
            "mp4a" => "AAC",
            "ec-3" => "E-AC-3",
            "ac-3" => "AC-3",
            "mlpa" => "TrueHD",
            "Opus" => "Opus",
            _ => tags.Codec ?? codecTag.Trim()
        };
    }

    static void ParseMp4Ilst(StreamCursor cursor, long ilstEnd, MutableTags tags) {
        Span<byte> hdr = stackalloc byte[8];
        Span<byte> dataHdr = stackalloc byte[8];

        while (cursor.Position + 8 <= ilstEnd) {
            long itemStart = cursor.Position;
            if (cursor.ReadExact(hdr) < 8) {
                break;
            }

            uint itemSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            if (itemSize < 8) {
                break;
            }

            long itemEnd = Math.Min(ilstEnd, itemStart + itemSize);
            string atomName = Encoding.Latin1.GetString(hdr.Slice(4, 4));
            string freeformName = string.Empty;

            while (cursor.Position + 8 <= itemEnd) {
                long subStart = cursor.Position;
                if (cursor.ReadExact(hdr) < 8) {
                    break;
                }

                uint subSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
                if (subSize < 8) {
                    break;
                }

                long subEnd = Math.Min(itemEnd, subStart + subSize);
                string subType = Encoding.Latin1.GetString(hdr.Slice(4, 4));

                if (atomName == "----" && subType == "name" && subEnd - cursor.Position > 4) {
                    cursor.Skip(4);
                    int nameLen = (int)Math.Min(128L, Math.Max(0L, subEnd - cursor.Position));
                    if (nameLen > 0) {
                        byte[] nb = new byte[nameLen];
                        int nRead = cursor.ReadExact(nb);
                        freeformName = Encoding.UTF8.GetString(nb, 0, nRead).Trim('\0', ' ', '\t', '\r', '\n');
                    }
                } else if (subType == "data" && subEnd - cursor.Position >= 8) {
                    if (cursor.ReadExact(dataHdr) < 8) {
                        break;
                    }

                    uint typeInd = BinaryPrimitives.ReadUInt32BigEndian(dataHdr[..4]) & 0xFFFFFFu;
                    if (atomName == "covr") {
                        if (subEnd - cursor.Position > 0 && typeInd is 13 or 14 or 27 or 0) {
                            tags.HasEmbeddedArtwork = true;
                        }
                    } else if (atomName == "----" && !string.IsNullOrEmpty(freeformName) && typeInd is 1 or 2 or 0) {
                        int payloadLen = (int)Math.Min(4096L, Math.Max(0L, subEnd - cursor.Position));
                        if (payloadLen > 0) {
                            byte[] buf = new byte[payloadLen];
                            int got = cursor.ReadExact(buf);
                            string val = (typeInd == 2
                                ? Encoding.BigEndianUnicode.GetString(buf, 0, got)
                                : Encoding.UTF8.GetString(buf, 0, got)).Trim('\0', ' ', '\t', '\r', '\n');
                            ApplyLoudnessTagIfPresent(freeformName, val, tags);
                        }
                    } else if (atomName is "trkn" or "disk" or "gnre" || typeInd is 1 or 2 or 0) {
                        int payloadLen = (int)Math.Min(MaxTagPayloadBytes, Math.Max(0, subEnd - cursor.Position));
                        if (payloadLen > 0) {
                            byte[] buf = new byte[payloadLen];
                            int got = cursor.ReadExact(buf);
                            ApplyMp4Atom(atomName, typeInd, buf.AsSpan(0, got), tags);
                        }
                    }
                }

                if (!cursor.SeekTo(subEnd)) {
                    break;
                }
            }

            if (!cursor.SeekTo(itemEnd)) {
                break;
            }
        }
    }

    static void ApplyMp4Atom(string atom, uint dataType, ReadOnlySpan<byte> data, MutableTags tags) {
        if (atom == "trkn" && data.Length >= 4) {
            ushort trk = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            if (trk > 0 && tags.TrackNumber <= 0) {
                tags.TrackNumber = trk;
            }
            if (data.Length >= 6) {
                ushort tot = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
                if (tot > 0 && tags.TrackTotal <= 0) {
                    tags.TrackTotal = tot;
                }
            }
            return;
        }

        if (atom == "disk" && data.Length >= 4) {
            ushort dsk = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
            if (dsk > 0 && tags.DiscNumber <= 0) {
                tags.DiscNumber = dsk;
            }
            return;
        }

        if (atom == "gnre" && dataType == 0) {
            if (data.Length == 2) {
                ushort code = BinaryPrimitives.ReadUInt16BigEndian(data);
                if (code >= 1 && code <= Id3v1Genres.Length) {
                    tags.Genre ??= Id3v1Genres[code - 1];
                }
            }
            return;
        }

        if (dataType is not (1 or 2 or 0)) {
            return;
        }

        string text = (dataType == 2
            ? Encoding.BigEndianUnicode.GetString(data)
            : Encoding.UTF8.GetString(data)).Trim('\0', ' ', '\t', '\r', '\n');

        if (!IsMeaningfulText(text)) {
            return;
        }

        switch (atom) {
            case "\u00A9nam":
                tags.Title ??= text;
                break;
            case "\u00A9ART":
                tags.Artist ??= text;
                break;
            case "aART":
                tags.AlbumArtist ??= text;
                break;
            case "\u00A9alb":
                tags.Album ??= text;
                break;
            case "\u00A9trk":
                if (TryParseSlashInt(text, out int trk, out int trkTot)) {
                    if (tags.TrackNumber <= 0) {
                        tags.TrackNumber = trk;
                    }
                    if (trkTot > 0 && tags.TrackTotal <= 0) {
                        tags.TrackTotal = trkTot;
                    }
                }
                break;
            case "\u00A9day":
                tags.Year ??= text;
                break;
            case "\u00A9gen":
            case "gnre":
                tags.Genre ??= text;
                break;
            case "\u00A9cmt":
                tags.Comment ??= text;
                break;
            case "\u00A9lyr":
                tags.EmbeddedLyrics ??= text;
                break;
        }
    }

    static readonly string[] Id3v1Genres = [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop", "Jazz", "Metal",
        "New Age", "Oldies", "Other", "Pop", "R&B", "Rap", "Reggae", "Rock", "Techno", "Industrial",
        "Alternative", "Ska", "Death Metal", "Pranks", "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk",
        "Fusion", "Trance", "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
        "Alt. Rock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop", "Instrumental Rock", "Ethnic", "Gothic",
        "Darkwave", "Techno-Industrial", "Electronic", "Pop-Folk", "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta",
        "Top 40", "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret", "New Wave", "Psychedelic", "Rave", "Showtunes",
        "Trailer", "Lo-Fi", "Tribal", "Acid Punk", "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock",
        "Folk", "Folk-Rock", "National Folk", "Swing", "Fast Fusion", "Bebop", "Latin", "Revival", "Celtic", "Bluegrass",
        "Avantgarde", "Gothic Rock", "Progressive Rock", "Psychedelic Rock", "Symphonic Rock", "Slow Rock", "Big Band", "Chorus", "Easy Listening", "Acoustic",
        "Humour", "Speech", "Chanson", "Opera", "Chamber Music", "Sonata", "Symphony", "Booty Bass", "Primus", "Porn Groove",
        "Satire", "Slow Jam", "Club", "Tango", "Samba", "Folklore", "Ballad", "Power Ballad", "Rhythmic Soul", "Freestyle",
        "Duet", "Punk Rock", "Drum Solo", "A Cappella", "Euro-House", "Dance Hall", "Goa", "Drum & Bass", "Club-House", "Hardcore",
        "Terror", "Indie", "BritPop", "Negerpunk", "Polsk Punk", "Beat", "Christian Gangsta Rap", "Heavy Metal", "Black Metal", "Crossover",
        "Contemporary Christian", "Christian Rock", "Merengue", "Salsa", "Thrash Metal", "Anime", "JPop", "Synthpop"
    ];

    /// <summary>
    /// Converts ReplayGain (track/album), EBU R128 Q7.8 fixed-point, or Apple iTunNORM SoundCheck tag values
    /// into an absolute integrated loudness estimate in LUFS.
    /// </summary>
    public static bool TryParseLoudnessTagToLufs(string key, string value, out float lufs) {
        lufs = float.NaN;
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) {
            return false;
        }
        string k = key.Trim().ToUpperInvariant();
        string v = value.Trim();

        if (k is "REPLAYGAIN_TRACK_GAIN" or "REPLAYGAIN_ALBUM_GAIN" or "REPLAYGAIN_GAIN") {
            string cleaned = v.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (float.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out float gainDb) &&
                float.IsFinite(gainDb) && gainDb >= -30f && gainDb <= 30f) {
                lufs = Math.Clamp(-18.0f - gainDb, -50f, 0f);
                return true;
            }
            return false;
        }

        if (k is "R128_TRACK_GAIN" or "R128_ALBUM_GAIN") {
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int q78) && q78 is >= -12800 and <= 12800) {
                lufs = Math.Clamp(-23.0f - (q78 / 256.0f), -50f, 0f);
                return true;
            }
            return false;
        }

        if (k == "ITUNNORM") {
            string[] parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint scL) &&
                uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint scR)) {
                uint sc = Math.Max(scL, scR);
                if (sc is >= 1 and <= 1000000) {
                    lufs = Math.Clamp(-16.0f - (float)(-10.0 * Math.Log10(sc / 1000.0)), -50f, 0f);
                    return true;
                }
            }
        }

        return false;
    }

    static void ApplyLoudnessTagIfPresent(string key, string value, MutableTags tags) {
        bool isTrack = key.Contains("TRACK", StringComparison.OrdinalIgnoreCase) ||
                       key.Equals("ITUNNORM", StringComparison.OrdinalIgnoreCase);
        if (tags.TrackIntegratedLufs.HasValue && !isTrack) {
            return;
        }
        if (TryParseLoudnessTagToLufs(key, value, out float lufs)) {
            tags.TrackIntegratedLufs = lufs;
        }
    }

    static void ParseId3TxxxLoudness(ReadOnlySpan<byte> payload, MutableTags tags) {
        if (payload.Length < 4) {
            return;
        }
        byte enc = payload[0];
        string full = DecodeId3String(payload[1..], enc);
        int nul = full.IndexOf('\0');
        if (nul <= 0 || nul + 1 >= full.Length) {
            return;
        }
        string desc = full[..nul].Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
        string val = full[(nul + 1)..].Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
        ApplyLoudnessTagIfPresent(desc, val, tags);
    }

    static int ReadSyncsafeInt(ReadOnlySpan<byte> bytes) =>
        ((bytes[0] & 0x7F) << 21) | ((bytes[1] & 0x7F) << 14) | ((bytes[2] & 0x7F) << 7) | (bytes[3] & 0x7F);

    static string ParseId3Uslt(ReadOnlySpan<byte> frame) {
        if (frame.Length < 5) {
            return string.Empty;
        }

        byte enc = frame[0];
        int i = 4; // encoding (1) + lang (3)
        int term = FindNullTerminator(frame, enc, i);
        int stepNull = (enc == 1 || enc == 2) ? 2 : 1;
        i = term >= 0 ? term + stepNull : frame.Length;
        if (i >= frame.Length) {
            return string.Empty;
        }

        return DecodeId3String(frame[i..], enc).TrimEnd('\0');
    }

    static string ParseId3SyltAsLrc(ReadOnlySpan<byte> frame) {
        if (frame.Length < 7) {
            return string.Empty;
        }

        byte enc = frame[0];
        byte tsFormat = frame[4];
        int i = 6;
        int descTerm = FindNullTerminator(frame, enc, i);
        int stepNull = (enc == 1 || enc == 2) ? 2 : 1;
        i = descTerm >= 0 ? descTerm + stepNull : frame.Length;

        StringBuilder sb = new();
        while (i < frame.Length) {
            int termPos = FindNullTerminator(frame, enc, i);
            if (termPos < 0 || termPos + stepNull + 4 > frame.Length) {
                break;
            }

            string txt = DecodeId3String(frame[i..termPos], enc).Trim('\0', '\r', '\n');
            int tsPos = termPos + stepNull;
            uint tsVal = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(tsPos, 4));
            double sec = tsFormat == 2 ? tsVal / 1000.0 : tsVal / 25.0;
            if (!string.IsNullOrWhiteSpace(txt)) {
                int mins = (int)(sec / 60.0);
                double rem = Math.Max(0.0, sec - mins * 60.0);
                sb.AppendFormat(CultureInfo.InvariantCulture, "[{0:00}:{1:00.000}] {2}\n", mins, rem, txt);
            }
            i = tsPos + 4;
        }

        return sb.ToString();
    }

    static int FindNullTerminator(ReadOnlySpan<byte> frame, byte enc, int start) {
        if (enc == 1 || enc == 2) {
            for (int i = start; i + 1 < frame.Length; i += 2) {
                if (frame[i] == 0 && frame[i + 1] == 0) {
                    return i;
                }
            }
            return -1;
        }

        for (int i = start; i < frame.Length; i++) {
            if (frame[i] == 0) {
                return i;
            }
        }
        return -1;
    }

    static string DecodeId3Text(ReadOnlySpan<byte> payload) {
        if (payload.Length < 2) {
            return string.Empty;
        }
        return DecodeId3String(payload[1..], payload[0]).Trim('\0', ' ', '\t', '\r', '\n');
    }

    static string DecodeId3String(ReadOnlySpan<byte> bytes, byte enc) {
        if (bytes.IsEmpty) {
            return string.Empty;
        }

        Encoding decoder = enc switch {
            0 => Encoding.Latin1,
            1 => Encoding.Unicode,
            2 => Encoding.BigEndianUnicode,
            _ => Encoding.UTF8
        };

        if (enc == 1 && bytes.Length >= 2) {
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) {
                decoder = Encoding.BigEndianUnicode;
                bytes = bytes[2..];
            } else if (bytes[0] == 0xFF && bytes[1] == 0xFE) {
                decoder = Encoding.Unicode;
                bytes = bytes[2..];
            }
        }

        return decoder.GetString(bytes);
    }

    static bool IsMeaningfulText(string value) =>
        !string.IsNullOrWhiteSpace(value) && !"<unknown>".Equals(value.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool TryParseSlashInt(string text, out int primary, out int total) {
        primary = 0;
        total = 0;
        if (string.IsNullOrWhiteSpace(text)) {
            return false;
        }
        string[] parts = text.Split('/');
        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out primary) || primary <= 0) {
            primary = 0;
            return false;
        }
        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tot) && tot > 0) {
            total = tot;
        }
        return true;
    }
}
