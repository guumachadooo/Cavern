using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Cavernize.Logic.Media;

using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace CavernizeAndroid.Services;

public sealed class ParsedAudioTags {
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Album { get; set; } = "";
    public int TrackNumber { get; set; }
    public int TrackTotal { get; set; }
    public int DiscNumber { get; set; }
    public string Year { get; set; } = "";
    public string Genre { get; set; } = "";
    public string Comment { get; set; } = "";
    public string Lyrics { get; set; } = "";
    /// <summary>True when container explicitly carries embedded front artwork.</summary>
    public bool HasEmbeddedArtwork { get; set; }
    /// <summary>Container duration in milliseconds, or 0 when unavailable.</summary>
    public long DurationMs { get; set; }
    /// <summary>True only when embedded music metadata was parsed from the container (never filename heuristics).</summary>
    public bool HasEmbeddedMusicTags { get; set; }
    /// <summary>Embedded track integrated loudness in LUFS (ReplayGain / EBU R128 / Apple iTunNORM), or null.</summary>
    public float? TrackIntegratedLufs { get; set; }
}

/// <summary>
/// Delegates core MP4/M4A/FLAC/ID3v2/WAV container tag parsing to <see cref="ContainerTagReader"/>
/// while retaining Ogg/Opus, WavPack APEv2, ID3v1 fallback, filename track heuristics, and loudness tag parsing.
/// </summary>
public static partial class AudioTagReader {
    [GeneratedRegex(@"^(?<disc>\d{1,2})\s*[-]\s*(?<trk>\d{1,3})(?:\s*[-._ ]\s*|\s+)(?<rest>.+)$", RegexOptions.Compiled)]
    private static partial Regex FilenameDiscTrackRegex();

    [GeneratedRegex(@"^(?<trk>\d{1,3})\s*(?:\.|-|_|\s)\s*(?<rest>.+)$", RegexOptions.Compiled)]
    private static partial Regex FilenameTrackPrefixRegex();

    /// <summary>
    /// Returns true if <paramref name="extensionWithDot"/> uses a container natively parsed by <see cref="AudioTagReader"/>.
    /// </summary>
    public static bool IsContainerSupported(string extensionWithDot) {
        if (string.IsNullOrEmpty(extensionWithDot)) return false;
        string ext = extensionWithDot.StartsWith('.') ? extensionWithDot.ToLowerInvariant() : "." + extensionWithDot.ToLowerInvariant();
        return ext is ".mp4" or ".m4a" or ".m4v" or ".mov" or ".qt" or ".flac" or ".mp3" or ".wav" or ".amb" or ".opus" or ".ogg" or ".wv";
    }

    public static ParsedAudioTags TryReadTags(string filePath) {
        if (string.IsNullOrEmpty(filePath) || !IOFile.Exists(filePath)) return null;

        ParsedAudioTags tags = new();
        try {
            string ext = IOPath.GetExtension(filePath).ToLowerInvariant();
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16384);
            if (fs.Length < 16) return null;

            if (ext is ".opus" or ".ogg") {
                ParseOggOpusTags(fs, tags);
            } else if (ext == ".wv") {
                ParseApeV2FooterTags(fs, tags);
            } else {
                string hint = ext switch { ".qt" => "track.mp4", ".amb" => "track.wav", _ => filePath };
                ApplyContainerTags(ContainerTagReader.Read(fs, hint), tags);

                if (!tags.HasEmbeddedMusicTags) {
                    fs.Position = 0;
                    Span<byte> head = stackalloc byte[4];
                    int sniffed = fs.Read(head);
                    fs.Position = 0;
                    if (ext == ".mp3") {
                        ParseId3v1Fallback(fs, tags);
                    } else if (sniffed >= 4 && head.SequenceEqual("OggS"u8)) {
                        ParseOggOpusTags(fs, tags);
                    } else if (sniffed >= 4 && head.SequenceEqual("wvpk"u8)) {
                        ParseApeV2FooterTags(fs, tags);
                    }
                }
            }
        } catch {
            // Best-effort metadata inspection
        }

        ApplyFilenameFallbacks(filePath, tags);
        return tags;
    }

    static void ApplyContainerTags(AudioContainerTags core, ParsedAudioTags tags) {
        if (core == null) return;
        if (!string.IsNullOrEmpty(core.Title)) tags.Title = core.Title;
        if (!string.IsNullOrEmpty(core.Artist)) tags.Artist = core.Artist;
        if (!string.IsNullOrEmpty(core.AlbumArtist)) tags.AlbumArtist = core.AlbumArtist;
        if (!string.IsNullOrEmpty(core.Album)) tags.Album = core.Album;
        if (core.TrackNumber > 0) tags.TrackNumber = core.TrackNumber;
        if (core.TrackTotal > 0) tags.TrackTotal = core.TrackTotal;
        if (core.DiscNumber > 0) tags.DiscNumber = core.DiscNumber;
        if (!string.IsNullOrEmpty(core.Year)) tags.Year = core.Year;
        if (!string.IsNullOrEmpty(core.Genre)) tags.Genre = core.Genre;
        if (!string.IsNullOrEmpty(core.Comment)) tags.Comment = core.Comment;
        if (!string.IsNullOrEmpty(core.EmbeddedLyrics)) tags.Lyrics = core.EmbeddedLyrics;
        if (core.HasEmbeddedArtwork) tags.HasEmbeddedArtwork = true;
        if (core.DurationSeconds > 0) tags.DurationMs = (long)Math.Round(core.DurationSeconds * 1000.0);
        if (core.TrackIntegratedLufs.HasValue) tags.TrackIntegratedLufs = core.TrackIntegratedLufs;
        if (!string.IsNullOrEmpty(tags.Title) || !string.IsNullOrEmpty(tags.Artist) ||
            !string.IsNullOrEmpty(tags.AlbumArtist) || !string.IsNullOrEmpty(tags.Album) ||
            !string.IsNullOrEmpty(tags.Year) || !string.IsNullOrEmpty(tags.Genre) ||
            !string.IsNullOrEmpty(tags.Comment) || !string.IsNullOrEmpty(tags.Lyrics) ||
            tags.TrackNumber > 0 || tags.TrackTotal > 0 || tags.DiscNumber > 0 ||
            tags.HasEmbeddedArtwork) {
            tags.HasEmbeddedMusicTags = true;
        }
    }

    static void ApplyFilenameFallbacks(string filePath, ParsedAudioTags tags) {
        if (tags == null || tags.TrackNumber > 0) return;
        ParseTrackFromFilename(IOPath.GetFileNameWithoutExtension(filePath), out int fnDisc, out int fnTrk, out _);
        if (fnTrk > 0) tags.TrackNumber = fnTrk;
        if (tags.DiscNumber <= 0 && fnDisc > 0) tags.DiscNumber = fnDisc;
    }

    public static void ParseTrackFromFilename(string fileNameWithoutExt, out int discNumber, out int trackNumber, out string strippedTitle) {
        discNumber = 0;
        trackNumber = 0;
        strippedTitle = fileNameWithoutExt ?? "";
        if (string.IsNullOrWhiteSpace(fileNameWithoutExt)) return;

        // Avoid parsing dates/timestamps like 2024-03-09 or 10-18-25 or 20240309_... as track numbers
        if (Regex.IsMatch(fileNameWithoutExt, @"^\d{4}[-_]\d{2}[-_]\d{2}") ||
            Regex.IsMatch(fileNameWithoutExt, @"^\d{2}-\d{2}-\d{2}[,_ ]") ||
            Regex.IsMatch(fileNameWithoutExt, @"^\d{7,}")) {
            return;
        }

        Match dm = FilenameDiscTrackRegex().Match(fileNameWithoutExt);
        if (dm.Success &&
            int.TryParse(dm.Groups["disc"].Value, out int dVal) && dVal is >= 1 and <= 20 &&
            int.TryParse(dm.Groups["trk"].Value, out int tVal) && tVal is >= 1 and <= 250) {
            discNumber = dVal;
            trackNumber = tVal;
            strippedTitle = dm.Groups["rest"].Value.Trim();
            return;
        }

        Match tm = FilenameTrackPrefixRegex().Match(fileNameWithoutExt);
        if (tm.Success && int.TryParse(tm.Groups["trk"].Value, out int tVal2) && tVal2 is >= 1 and <= 250) {
            trackNumber = tVal2;
            strippedTitle = tm.Groups["rest"].Value.Trim();
        }
    }

    /// <summary>
    /// Converts ReplayGain (track/album), EBU R128 Q7.8 fixed-point, or Apple iTunNORM SoundCheck tag values
    /// into an absolute integrated loudness estimate in LUFS.
    /// </summary>
    public static bool TryParseLoudnessTagToLufs(string key, string value, out float lufs) =>
        ContainerTagReader.TryParseLoudnessTagToLufs(key, value, out lufs);

    static void ApplyLoudnessTagIfPresent(string key, string value, ParsedAudioTags tags) {
        if (tags == null) return;
        bool isTrack = key.Contains("TRACK", StringComparison.OrdinalIgnoreCase) || key.Equals("ITUNNORM", StringComparison.OrdinalIgnoreCase);
        if (tags.TrackIntegratedLufs.HasValue && !isTrack) return;
        if (TryParseLoudnessTagToLufs(key, value, out float lufs)) tags.TrackIntegratedLufs = lufs;
    }

    static void ApplyStandardTag(string key, string val, ParsedAudioTags tags, ref bool hasSyncedLyrics) {
        if (!IsMeaningfulTagText(val)) return;
        switch (key) {
            case "TITLE" or "INAM": if (string.IsNullOrEmpty(tags.Title)) tags.Title = val; break;
            case "ARTIST" or "IART": if (string.IsNullOrEmpty(tags.Artist)) tags.Artist = val; break;
            case "ALBUMARTIST" or "ALBUM ARTIST" or "aART" or "TPE2" or "TP2": if (string.IsNullOrEmpty(tags.AlbumArtist)) tags.AlbumArtist = val; break;
            case "ALBUM" or "IPRD": if (string.IsNullOrEmpty(tags.Album)) tags.Album = val; break;
            case "TRACKNUMBER" or "TRACK" or "\u00A9trk" or "TRCK" or "TRK" or "ITRK":
                if (TryParseSlashInt(val, out int t, out int tot)) {
                    if (tags.TrackNumber <= 0) tags.TrackNumber = t;
                    if (tot > 0 && tags.TrackTotal <= 0) tags.TrackTotal = tot;
                    tags.HasEmbeddedMusicTags = true;
                }
                return;
            case "TRACKTOTAL" or "TOTALTRACKS":
                if (int.TryParse(val, out int tt) && tt > 0) { if (tags.TrackTotal <= 0) tags.TrackTotal = tt; tags.HasEmbeddedMusicTags = true; }
                return;
            case "DISCNUMBER" or "DISC" or "TPOS" or "TPA":
                if (TryParseSlashInt(val, out int d, out _)) { if (tags.DiscNumber <= 0) tags.DiscNumber = d; tags.HasEmbeddedMusicTags = true; }
                return;
            case "DATE" or "YEAR" or "ICRD": if (string.IsNullOrEmpty(tags.Year)) tags.Year = val; break;
            case "GENRE" or "\u00A9gen" or "TCON" or "IGNR": if (string.IsNullOrEmpty(tags.Genre)) tags.Genre = val; break;
            case "COMMENT" or "DESCRIPTION" or "\u00A9cmt" or "ICMT": if (string.IsNullOrEmpty(tags.Comment)) tags.Comment = val; break;
            case "SYNCEDLYRICS": tags.Lyrics = val; hasSyncedLyrics = true; break;
            case "LYRICS" or "UNSYNCEDLYRICS": if (!hasSyncedLyrics && string.IsNullOrEmpty(tags.Lyrics)) tags.Lyrics = val; break;
            case "REPLAYGAIN_TRACK_GAIN" or "REPLAYGAIN_ALBUM_GAIN" or "REPLAYGAIN_GAIN" or "R128_TRACK_GAIN" or "R128_ALBUM_GAIN" or "ITUNNORM":
                ApplyLoudnessTagIfPresent(key, val, tags);
                return;
            default: return;
        }
        tags.HasEmbeddedMusicTags = true;
    }

    static void ParseVorbisComment(byte[] buf, ParsedAudioTags tags) {
        if (buf.Length < 8) return;
        int off = 4 + BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
        if (off < 4 || off + 4 > buf.Length) return;
        int count = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4));
        off += 4;
        bool hasSyncedLyrics = false;
        for (int i = 0; i < count && off + 4 <= buf.Length; i++) {
            int len = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off, 4));
            off += 4;
            if (len < 0 || off + len > buf.Length) break;
            string entry = Encoding.UTF8.GetString(buf, off, len);
            off += len;
            int eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            string key = entry[..eq].Trim().ToUpperInvariant(), val = entry[(eq + 1)..].Trim();
            if (key == "METADATA_BLOCK_PICTURE" && val.Length > 24) { tags.HasEmbeddedArtwork = true; tags.HasEmbeddedMusicTags = true; }
            else ApplyStandardTag(key, val, tags, ref hasSyncedLyrics);
        }
    }

    static void ParseId3v1Fallback(FileStream fs, ParsedAudioTags tags) {
        if (fs.Length < 128) return;
        fs.Position = fs.Length - 128;
        byte[] buf = new byte[128];
        if (ReadExact(fs, buf, 128) < 128 || buf[0] != 'T' || buf[1] != 'A' || buf[2] != 'G') return;
        bool dummy = false;
        ApplyStandardTag("TITLE", Encoding.Latin1.GetString(buf, 3, 30).TrimEnd('\0', ' '), tags, ref dummy);
        ApplyStandardTag("ARTIST", Encoding.Latin1.GetString(buf, 33, 30).TrimEnd('\0', ' '), tags, ref dummy);
        ApplyStandardTag("ALBUM", Encoding.Latin1.GetString(buf, 63, 30).TrimEnd('\0', ' '), tags, ref dummy);
        if (buf[125] == 0 && buf[126] > 0 && tags.TrackNumber <= 0) { tags.TrackNumber = buf[126]; tags.HasEmbeddedMusicTags = true; }
    }

    static void ParseOggOpusTags(FileStream fs, ParsedAudioTags tags) {
        int scanLen = (int)Math.Min(512 * 1024L, fs.Length);
        if (scanLen < 32) return;
        byte[] buf = new byte[scanLen];
        int got = ReadExact(fs, buf, scanLen), pos = 0;
        if (got < 32 || buf[0] != 'O' || buf[1] != 'g' || buf[2] != 'g' || buf[3] != 'S') return;
        using MemoryStream commentPacket = new(4096);
        bool collecting = false;
        while (pos + 27 <= got) {
            if (buf[pos] != 'O' || buf[pos + 1] != 'g' || buf[pos + 2] != 'g' || buf[pos + 3] != 'S') { pos++; continue; }
            int segCount = buf[pos + 26];
            if (pos + 27 + segCount > got) break;
            int dataStart = pos + 27 + segCount, pageBodyLen = 0;
            for (int s = 0; s < segCount; s++) pageBodyLen += buf[pos + 27 + s];
            if (dataStart + pageBodyLen > got) break;
            if (!collecting) {
                if (pageBodyLen >= 16 && buf.AsSpan(dataStart, 8).SequenceEqual("OpusTags"u8)) {
                    collecting = true;
                    commentPacket.Write(buf, dataStart + 8, pageBodyLen - 8);
                    if (segCount > 0 && buf[pos + 27 + segCount - 1] < 255) break;
                }
            } else {
                if ((buf[pos + 5] & 0x01) == 0) break;
                commentPacket.Write(buf, dataStart, pageBodyLen);
                if (segCount > 0 && buf[pos + 27 + segCount - 1] < 255) break;
            }
            pos = dataStart + pageBodyLen;
        }
        if (commentPacket.Length >= 8) ParseVorbisComment(commentPacket.ToArray(), tags);
    }

    static void ParseApeV2FooterTags(FileStream fs, ParsedAudioTags tags) {
        if (fs.Length < 32) return;
        fs.Position = fs.Length - 32;
        byte[] footer = new byte[32];
        if (ReadExact(fs, footer, 32) < 32 || Encoding.ASCII.GetString(footer, 0, 8) != "APETAGEX") return;
        int tagSize = BinaryPrimitives.ReadInt32LittleEndian(footer.AsSpan(12, 4));
        int itemCount = BinaryPrimitives.ReadInt32LittleEndian(footer.AsSpan(16, 4));
        if (tagSize <= 32 || tagSize > 2 * 1024 * 1024 || itemCount <= 0 || itemCount > 512 || fs.Length - tagSize < 0) return;
        fs.Position = fs.Length - tagSize;
        byte[] body = new byte[tagSize - 32];
        if (ReadExact(fs, body, body.Length) < body.Length) return;
        int off = 0;
        bool hasSyncedLyrics = false;
        for (int i = 0; i < itemCount && off + 9 < body.Length; i++) {
            int valLen = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(off, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(off + 4, 4));
            off += 8;
            int keyStart = off;
            while (off < body.Length && body[off] != 0) off++;
            if (off >= body.Length) break;
            string key = Encoding.ASCII.GetString(body, keyStart, off - keyStart).Trim().ToUpperInvariant();
            off++;
            if (valLen < 0 || off + valLen > body.Length) break;
            if (((flags >> 1) & 0x03) == 1) {
                if (key.Contains("COVER", StringComparison.Ordinal) && valLen > 16) { tags.HasEmbeddedArtwork = true; tags.HasEmbeddedMusicTags = true; }
                off += valLen;
                continue;
            }
            string val = Encoding.UTF8.GetString(body, off, valLen).Trim('\0', ' ', '\t', '\r', '\n');
            off += valLen;
            ApplyStandardTag(key, val, tags, ref hasSyncedLyrics);
        }
    }

    static int ReadExact(FileStream fs, byte[] buf, int count) {
        int total = 0;
        while (total < count) {
            int n = fs.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    static bool IsMeaningfulTagText(string value) =>
        !string.IsNullOrWhiteSpace(value) && !"<unknown>".Equals(value.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool TryParseSlashInt(string text, out int primary, out int total) {
        primary = 0; total = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] parts = text.Split('/');
        if (!int.TryParse(parts[0].Trim(), out primary) || primary <= 0) { primary = 0; return false; }
        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int tot) && tot > 0) total = tot;
        return true;
    }
}
