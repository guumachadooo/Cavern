#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

using Cavernize.Logic.Capabilities;
using Cavernize.Logic.Media;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Tests;

public sealed class CapabilitiesAndMediaTests {
    sealed class FakeLyricsProvider(
        string id,
        int priority,
        bool isAvailable,
        Func<LyricsQuery, Task<LyricsDocument?>> handler) : ILyricsProvider {
        public string Id => id;
        public string DisplayName => id;
        public int Priority => priority;
        public bool IsAvailable => isAvailable;

        public Task<LyricsDocument?> FetchLyricsAsync(LyricsQuery query, CancellationToken cancellationToken = default) =>
            handler(query);
    }

    sealed class FakeHttpTransport(
        Func<string, string?> stringHandler,
        Func<string, byte[]?>? bytesHandler = null) : IHttpTransport {
        public List<string> RequestedUrls { get; } = new();

        public Task<string?> GetStringAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) {
            RequestedUrls.Add(url);
            return Task.FromResult(stringHandler(url));
        }

        public Task<byte[]?> GetBytesAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) {
            RequestedUrls.Add(url);
            return Task.FromResult(bytesHandler?.Invoke(url));
        }

        public Task DownloadToFileAsync(string url, string destinationPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public string? GetStringSync(string url, int timeoutSeconds = 5) {
            RequestedUrls.Add(url);
            return stringHandler(url);
        }
    }

    [Fact]
    public async Task CapabilityRegistry_OrdersByPriority_FiltersAvailability_Unregisters_AndFallsBack() {
        CapabilityRegistry registry = new();
        LyricsDocument expected = new(LyricsFormat.Plain, new[] { new LyricsLine(TimeSpan.Zero, null, "Found") });

        registry.Register(new FakeLyricsProvider("disabled-top", 500, false, _ => Task.FromResult<LyricsDocument?>(expected)));
        registry.Register(new FakeLyricsProvider("throwing", 300, true, _ => throw new InvalidOperationException("Boom")));
        registry.Register(new FakeLyricsProvider("null-return", 200, true, _ => Task.FromResult<LyricsDocument?>(null)));
        registry.Register(new FakeLyricsProvider("winner", 100, true, _ => Task.FromResult<LyricsDocument?>(expected)));
        registry.Register(new FakeLyricsProvider("removable", 50, true, _ => Task.FromResult<LyricsDocument?>(null)));

        IReadOnlyList<ILyricsProvider> all = registry.GetProviders<ILyricsProvider>(onlyAvailable: false);
        Assert.Equal(5, all.Count);
        Assert.Equal("disabled-top", all[0].Id);

        IReadOnlyList<ILyricsProvider> available = registry.GetProviders<ILyricsProvider>(onlyAvailable: true);
        Assert.Equal(4, available.Count);
        Assert.Equal(new[] { "throwing", "null-return", "winner", "removable" }, available.Select(p => p.Id));

        Assert.True(registry.Unregister("removable"));
        Assert.False(registry.Unregister("missing"));

        LyricsDocument? resolved = await registry.ResolveFirstAsync<ILyricsProvider, LyricsDocument>(
            (p, ct) => p.FetchLyricsAsync(new LyricsQuery("Song"), ct));

        Assert.NotNull(resolved);
        Assert.Equal("Found", resolved!.Lines[0].Text);
    }

    [Fact]
    public void ContainerTagReader_ReadsSyntheticWavWithListInfo() {
        using MemoryStream ms = BuildSyntheticWav(
            sampleRate: 48000,
            channels: 2,
            bitsPerSample: 24,
            dataBytesLength: 48000 * 2 * 3 * 2,
            title: "Wave Title",
            artist: "Wave Artist",
            album: "Wave Album",
            track: "3/12",
            year: "2026");

        AudioContainerTags tags = ContainerTagReader.Read(ms, "test.wav");

        Assert.Equal("PCM", tags.Codec);
        Assert.Equal(48000, tags.SampleRate);
        Assert.Equal(2, tags.Channels);
        Assert.Equal(24, tags.BitsPerSample);
        Assert.Equal("Wave Title", tags.Title);
        Assert.Equal("Wave Artist", tags.Artist);
        Assert.Equal("Wave Album", tags.Album);
        Assert.Equal(3, tags.TrackNumber);
        Assert.Equal("2026", tags.Year);
        Assert.InRange(tags.DurationSeconds, 1.99, 2.01);
    }

    [Fact]
    public void ContainerTagReader_ReadsSyntheticFlacWithVorbisComment() {
        using MemoryStream ms = BuildSyntheticFlac(
            sampleRate: 96000,
            channels: 6,
            bitsPerSample: 24,
            totalSamples: 96000 * 10,
            comments: new[] {
                "TITLE=Flac Song",
                "ARTIST=Flac Band",
                "ALBUM=Hi-Res LP",
                "TRACKNUMBER=07"
            });

        AudioContainerTags tags = ContainerTagReader.Read(ms, "song.flac");

        Assert.Equal("FLAC", tags.Codec);
        Assert.Equal(96000, tags.SampleRate);
        Assert.Equal(6, tags.Channels);
        Assert.Equal(24, tags.BitsPerSample);
        Assert.InRange(tags.DurationSeconds, 9.99, 10.01);
        Assert.Equal("Flac Song", tags.Title);
        Assert.Equal("Flac Band", tags.Artist);
        Assert.Equal("Hi-Res LP", tags.Album);
        Assert.Equal(7, tags.TrackNumber);
    }

    [Fact]
    public void ContainerTagReader_ReadsSyntheticId3v23Tags() {
        using MemoryStream ms = BuildSyntheticId3v23(
            ("TIT2", "ID3 Title"),
            ("TPE1", "ID3 Artist"),
            ("TALB", "ID3 Album"));

        AudioContainerTags tags = ContainerTagReader.Read(ms, "track.mp3");

        Assert.Equal("MP3", tags.Codec);
        Assert.Equal("ID3 Title", tags.Title);
        Assert.Equal("ID3 Artist", tags.Artist);
        Assert.Equal("ID3 Album", tags.Album);
    }

    [Fact]
    public void ContainerTagReader_TruncatedOrGarbageStream_NeverThrows() {
        using MemoryStream empty = new(Array.Empty<byte>());
        using MemoryStream shortBytes = new(new byte[] { 0x52, 0x49 });
        using MemoryStream garbage = new(Encoding.ASCII.GetBytes("NOT_A_VALID_AUDIO_CONTAINER_HEADER_123456"));

        Assert.NotNull(ContainerTagReader.Read(empty));
        Assert.NotNull(ContainerTagReader.Read(shortBytes, "x.wav"));
        Assert.NotNull(ContainerTagReader.Read(garbage, "x.flac"));
    }

    [Fact]
    public void PcmQualityAnalyzer_DistinguishesTrue24BitFromPadded16Bit_AndDetectsUltrasonicRollOff() {
        const int sampleRate = 96000;
        const int frames = 4096;
        float[] full24 = new float[frames];
        float[] padded16 = new float[frames];

        for (int i = 0; i < frames; i++) {
            double t = i / (double)sampleRate;
            // 15 kHz audible + 28 kHz ultrasonic content
            double sample = 0.4 * Math.Sin(2.0 * Math.PI * 15000.0 * t)
                + 0.25 * Math.Sin(2.0 * Math.PI * 28000.0 * t);

            long q24 = (long)Math.Round(sample * 8388608.0);
            full24[i] = (float)(q24 / 8388608.0);

            // 15 kHz only, quantized to 16-bit grid
            double audibleOnly = 0.5 * Math.Sin(2.0 * Math.PI * 15000.0 * t);
            long q16 = (long)Math.Round(audibleOnly * 32767.0);
            padded16[i] = (float)(q16 / 32767.0);
        }

        PcmQualityReport hiResReport = PcmQualityAnalyzer.Analyze(full24, sampleRate, channels: 1, declaredBitDepth: 24);
        PcmQualityReport paddedReport = PcmQualityAnalyzer.Analyze(padded16, sampleRate, channels: 1, declaredBitDepth: 24);

        Assert.Equal(24, hiResReport.EffectiveBitDepth);
        Assert.False(hiResReport.IsUpsampledSuspect);
        Assert.True(hiResReport.NyquistExtensionRatio > 0.005);

        Assert.Equal(16, paddedReport.EffectiveBitDepth);
        Assert.True(paddedReport.IsUpsampledSuspect);
        Assert.True(paddedReport.NyquistExtensionRatio < 0.005);
        Assert.Contains("Suspect", paddedReport.Verdict, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiFormatLyricsParser_ParsesLrcEnhancedLrcSrtTtmlAndPlain() {
        LyricsDocument lrc = MultiFormatLyricsParser.Parse("[00:10.00]First line\n[00:20.50]Second line");
        Assert.Equal(LyricsFormat.Lrc, lrc.Format);
        Assert.True(lrc.IsSynced);
        Assert.Equal(2, lrc.Lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(10), lrc.Lines[0].Timestamp);

        LyricsDocument elrc = MultiFormatLyricsParser.Parse("[00:05.00]<00:05.00>Hello <00:05.50>world");
        Assert.Equal(LyricsFormat.EnhancedLrc, elrc.Format);
        Assert.True(elrc.IsSynced);
        Assert.Single(elrc.Lines);
        Assert.NotNull(elrc.Lines[0].WordTimings);
        Assert.Equal(2, elrc.Lines[0].WordTimings!.Count);
        Assert.Equal("Hello", elrc.Lines[0].WordTimings![0].Text);

        LyricsDocument srt = MultiFormatLyricsParser.Parse(
            "1\n00:00:01,000 --> 00:00:03,000\nFirst cue\n\n2\n00:00:04,500 --> 00:00:06,000\nSecond cue");
        Assert.Equal(LyricsFormat.Srt, srt.Format);
        Assert.True(srt.IsSynced);
        Assert.Equal(2, srt.Lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), srt.Lines[0].EndTimestamp);

        LyricsDocument ttml = MultiFormatLyricsParser.Parse(
            "<tt><body><div><p begin=\"00:00:01.000\" end=\"00:00:03.000\"><span begin=\"1.0s\">One</span> <span begin=\"2.0s\">Two</span></p></div></body></tt>");
        Assert.Equal(LyricsFormat.Ttml, ttml.Format);
        Assert.True(ttml.IsSynced);
        Assert.Single(ttml.Lines);
        Assert.Equal(2, ttml.Lines[0].WordTimings!.Count);

        LyricsDocument plain = MultiFormatLyricsParser.Parse("Plain line 1\nPlain line 2");
        Assert.Equal(LyricsFormat.Plain, plain.Format);
        Assert.False(plain.IsSynced);
        Assert.Equal(2, plain.Lines.Count);
    }

    [Fact]
    public async Task LrclibLyricsProvider_And_OnlineArtworkProvider_ResolveUsingFakeHttpTransport() {
        FakeHttpTransport lyricsHttp = new(url => {
            if (url.Contains("/api/search", StringComparison.Ordinal)) {
                return """[{"instrumental":false,"syncedLyrics":"[00:01.00]Searched lyric"}]""";
            }
            return null;
        });

        LrclibLyricsProvider lrclib = new(lyricsHttp);
        LyricsDocument? doc = await lrclib.FetchLyricsAsync(new LyricsQuery("Track", "Artist", "Album", 180));

        Assert.NotNull(doc);
        Assert.Equal(LyricsFormat.Lrc, doc!.Format);
        Assert.Equal("Searched lyric", doc.Lines[0].Text);
        Assert.Contains(lyricsHttp.RequestedUrls, u => u.Contains("/api/search", StringComparison.Ordinal));

        byte[] pngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01 };
        FakeHttpTransport artworkHttp = new(
            url => """{"results":[{"trackName":"Track","artistName":"Artist","collectionName":"Album","artworkUrl100":"https://cdn.example.com/art/100x100bb.jpg"}]}""",
            _ => pngBytes);

        OnlineArtworkProvider artwork = new(artworkHttp);
        ArtworkAsset? asset = await artwork.FetchArtworkAsync(new ArtworkQuery("Track", "Artist", "Album"));

        Assert.NotNull(asset);
        Assert.Equal("image/png", asset!.MimeType);
        Assert.Equal("https://cdn.example.com/art/1000x1000bb.jpg", asset.SourceUrl);
        Assert.Equal(pngBytes, asset.ImageBytes);
    }

    [Fact]
    public void LosslessTwinResolver_PrefersLosslessHiRes_AndRejectsLargeDurationMismatch() {
        LosslessTwinCandidate reference = new(
            "file:///atmos/song.m4a",
            "Midnight City (Dolby Atmos)",
            "M83",
            "Hurry Up, We're Dreaming",
            243.0,
            48000,
            16,
            6,
            "EAC3",
            IsLossless: false);

        LosslessTwinCandidate[] candidates = {
            new("file:///lossy/song.mp3", "Midnight City", "M83", "Hurry Up, We're Dreaming", 243.0, 44100, 16, 2, "MP3", IsLossless: false),
            new("file:///cd/song.flac", "Midnight City", "M83", "Hurry Up, We're Dreaming", 243.2, 44100, 16, 2, "FLAC", IsLossless: true),
            new("file:///hires/song.flac", "Midnight City", "M83", "Hurry Up, We're Dreaming", 243.1, 96000, 24, 2, "FLAC", IsLossless: true),
            new("file:///mismatch/song.flac", "Midnight City", "M83", "Hurry Up, We're Dreaming", 260.0, 192000, 24, 2, "FLAC", IsLossless: true)
        };

        LosslessTwinMatch? match = LosslessTwinResolver.FindBestTwin(reference, candidates);
        Assert.NotNull(match);
        Assert.Equal("file:///hires/song.flac", match!.Candidate.Uri);

        LosslessTwinMatch? rejected = LosslessTwinResolver.FindBestTwin(
            reference,
            new[] { candidates[3] });
        Assert.Null(rejected);
    }

    [Fact]
    public void MultiFormatLyricsParser_RejectsTtmlBillionLaughsDtdWithoutExpansionOrCrash() {
        const string billionLaughs = """
            <!DOCTYPE tt [
              <!ENTITY lol "lol">
              <!ENTITY lol2 "&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;">
              <!ENTITY lol3 "&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;">
            ]>
            <tt><body><div><p begin="00:00:01.000" end="00:00:03.000">&lol3;</p></div></body></tt>
            """;

        LyricsDocument doc = MultiFormatLyricsParser.Parse(billionLaughs, "ttml");

        Assert.NotEqual(LyricsFormat.Ttml, doc.Format);
        Assert.DoesNotContain(doc.Lines, l => l.Text.Contains("lollollol", StringComparison.Ordinal));
    }

    [Fact]
    public void MultiFormatLyricsParser_HugeLrcOffset_DoesNotThrowOverflowException() {
        LyricsDocument doc = MultiFormatLyricsParser.Parse("[offset:999999999999999999]\n[00:01.00]x");

        Assert.NotNull(doc);
        Assert.Equal(LyricsFormat.Lrc, doc.Format);
        Assert.Single(doc.Lines);
        Assert.Equal("x", doc.Lines[0].Text);
        Assert.True(doc.Lines[0].Timestamp >= TimeSpan.Zero);
    }

    [Fact]
    public void MultiFormatLyricsParser_SrtPathologicalUnclosedAngleBrackets_CompletesUnder100Ms() {
        _ = MultiFormatLyricsParser.Parse("1\n00:00:01,000 --> 00:00:02,000\n<i>warm</i>", "srt");
        string pathological = "1\n00:00:01,000 --> 00:00:02,000\n" + new string('<', 50_000);

        Stopwatch sw = Stopwatch.StartNew();
        LyricsDocument doc = MultiFormatLyricsParser.Parse(pathological, "srt");
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100 ms, took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(LyricsFormat.Srt, doc.Format);
        Assert.Single(doc.Lines);
        Assert.Equal(50_000, doc.Lines[0].Text.Length);
    }

    [Fact]
    public void MultiFormatLyricsParser_DeepTtmlSpanNesting_ParsesCleanlyWithoutStackOverflow() {
        const int depth = 500;
        StringBuilder ttml = new(depth * 14 + 64);
        ttml.Append("<tt><body><div><p begin=\"0s\">");
        for (int i = 0; i < depth; i++) {
            ttml.Append("<span>");
        }
        ttml.Append("hello");
        for (int i = 0; i < depth; i++) {
            ttml.Append("</span>");
        }
        ttml.Append("</p></div></body></tt>");

        LyricsDocument doc = MultiFormatLyricsParser.Parse(ttml.ToString(), "ttml");

        Assert.Equal(LyricsFormat.Ttml, doc.Format);
        Assert.True(doc.IsSynced);
        Assert.Single(doc.Lines);
        Assert.Equal("hello", doc.Lines[0].Text);
    }

    [Fact]
    public void MultiFormatLyricsParser_TtmlNestedSpans_XmlExceptionFallback_AndPlainHeaderStrip() {
        const string nestedTtml =
            "<tt xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"><body><div><p begin=\"1.0s\" end=\"4.0s\"><span begin=\"1.0s\" ttm:role=\"x-bg\"><span begin=\"1.1s\" end=\"1.4s\">ooh</span> <span begin=\"1.5s\" dur=\"0.3s\">yeah</span></span></p></div></body></tt>";
        LyricsDocument nested = MultiFormatLyricsParser.Parse(nestedTtml, "ttml");
        Assert.Equal(LyricsFormat.Ttml, nested.Format);
        Assert.Single(nested.Lines);
        Assert.Equal(2, nested.Lines[0].WordTimings!.Count);
        Assert.Equal("ooh", nested.Lines[0].WordTimings![0].Text);
        Assert.Equal(TimeSpan.FromSeconds(1.4), nested.Lines[0].WordTimings![0].EndTimestamp);
        Assert.Equal("yeah", nested.Lines[0].WordTimings![1].Text);
        Assert.Equal(TimeSpan.FromSeconds(1.8), nested.Lines[0].WordTimings![1].EndTimestamp);

        const string unescapedFragment = "<p begin=\"1.0s\" end=\"3.0s\">Rock & Roll</p>\n<p begin=\"4.0s\" dur=\"1.5s\">Night &amp; Day</p>";
        LyricsDocument fragment = MultiFormatLyricsParser.Parse(unescapedFragment, "ttml");
        Assert.Equal(LyricsFormat.Ttml, fragment.Format);
        Assert.Equal(2, fragment.Lines.Count);
        Assert.Equal("Rock & Roll", fragment.Lines[0].Text);
        Assert.Equal("Night & Day", fragment.Lines[1].Text);
        Assert.Equal(TimeSpan.FromSeconds(5.5), fragment.Lines[1].EndTimestamp);

        LyricsDocument plain = MultiFormatLyricsParser.Parse("[ar:Artist]\n[ti:Title]\n[al:Album]\n[by:Author]\n[offset:+200]\nActual lyric line");
        Assert.Equal(LyricsFormat.Plain, plain.Format);
        Assert.Single(plain.Lines);
        Assert.Equal("Actual lyric line", plain.Lines[0].Text);
    }

    [Fact]
    public async Task Lrclib_SkipsGetWithoutArtist_And_OnlineArtworkProvider_UsesConfigurableLimit() {
        FakeHttpTransport lyricsHttp = new(url => """[{"instrumental":false,"syncedLyrics":"[00:02.00]Found"}]""");
        LrclibLyricsProvider lrclib = new(lyricsHttp);
        LyricsDocument? doc = await lrclib.FetchLyricsAsync(new LyricsQuery("Track", null, "Album", 180));

        Assert.NotNull(doc);
        Assert.Single(lyricsHttp.RequestedUrls);
        Assert.Contains("/api/search?", lyricsHttp.RequestedUrls[0], StringComparison.Ordinal);

        byte[] pngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01 };
        FakeHttpTransport defaultArtworkHttp = new(
            _ => """{"results":[{"trackName":"Track","artistName":"Artist","collectionName":"Album","artworkUrl100":"https://cdn.example.com/art/100x100bb.jpg"}]}""",
            _ => pngBytes);
        OnlineArtworkProvider defaultArtwork = new(defaultArtworkHttp);
        _ = await defaultArtwork.FetchArtworkAsync(new ArtworkQuery("Track", "Artist", "Album"));
        Assert.Contains("&limit=8", defaultArtworkHttp.RequestedUrls[0], StringComparison.Ordinal);

        FakeHttpTransport customArtworkHttp = new(
            _ => """{"results":[{"trackName":"Track","artistName":"Artist","collectionName":"Album","artworkUrl100":"https://cdn.example.com/art/100x100bb.jpg"}]}""",
            _ => pngBytes);
        OnlineArtworkProvider customArtwork = new(customArtworkHttp, searchLimit: 12);
        _ = await customArtwork.FetchArtworkAsync(new ArtworkQuery("Track", "Artist", "Album"));
        Assert.Contains("&limit=12", customArtworkHttp.RequestedUrls[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerTagReader_OutOfRangeBinaryGnreAtom_DoesNotWriteGarbage() {
        byte[] ftypPayload = Encoding.ASCII.GetBytes("M4A \0\0\0\0M4A ");
        byte[] ilstBox = WrapMp4Box(
            "ilst",
            BuildMp4DataAtom("gnre", 0u, new byte[] { 0x00, 0x00 }),
            BuildMp4DataAtom("gnre", 0u, new byte[] { 0x01, 0x2C }));
        byte[] moovBox = WrapMp4Box("moov", WrapMp4Box("udta", WrapMp4Box("meta", new byte[4], ilstBox)));

        using MemoryStream ms = new();
        using (BinaryWriter bw = new(ms, Encoding.Latin1, leaveOpen: true)) {
            WriteMp4Box(bw, "ftyp", ftypPayload);
            bw.Write(moovBox);
        }
        ms.Position = 0;

        AudioContainerTags tags = ContainerTagReader.Read(ms, "genre.m4a");
        Assert.Null(tags.Genre);
    }

    [Fact]
    public void ContainerTagReader_ReadsSyntheticMp4M4aBoxesAndMetadata() {
        using MemoryStream ms = BuildSyntheticMp4M4a(
            timescale: 1000,
            duration: 12345,
            codecTag: "alac",
            sampleRate: 48000,
            channels: 2,
            bitsPerSample: 24,
            title: "MP4 Title",
            artist: "MP4 Artist",
            album: "MP4 Album",
            trackNumber: 5);

        AudioContainerTags tags = ContainerTagReader.Read(ms, "song.m4a");

        Assert.Equal("ALAC", tags.Codec);
        Assert.Equal(48000, tags.SampleRate);
        Assert.Equal(2, tags.Channels);
        Assert.Equal(24, tags.BitsPerSample);
        Assert.InRange(tags.DurationSeconds, 12.34, 12.35);
        Assert.Equal("MP4 Title", tags.Title);
        Assert.Equal("MP4 Artist", tags.Artist);
        Assert.Equal("MP4 Album", tags.Album);
        Assert.Equal(5, tags.TrackNumber);
    }

    [Fact]
    public void ContainerTagReader_WavZeroByteJunkChunk_DoesNotTruncateListInfo() {
        using MemoryStream ms = BuildSyntheticWavWithZeroByteJunk(
            sampleRate: 48000,
            channels: 2,
            bitsPerSample: 24,
            dataBytesLength: 48000 * 2 * 3,
            title: "After Junk Title");

        AudioContainerTags tags = ContainerTagReader.Read(ms, "junk.wav");

        Assert.Equal("PCM", tags.Codec);
        Assert.Equal(48000, tags.SampleRate);
        Assert.Equal("After Junk Title", tags.Title);
        Assert.InRange(tags.DurationSeconds, 0.99, 1.01);
    }

    [Fact]
    public void ContainerTagReader_Mp4ExtendedSizeLongMaxValue_RejectsWithoutHangOrOverflow() {
        MemoryStream ms = new();
        using (BinaryWriter bw = new(ms, Encoding.Latin1, leaveOpen: true)) {
            WriteMp4Box(bw, "ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0M4A "));
            Span<byte> buf4 = stackalloc byte[4];
            Span<byte> buf8 = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(buf4, 1u);
            bw.Write(buf4);
            bw.Write(Encoding.ASCII.GetBytes("free"));
            BinaryPrimitives.WriteUInt64BigEndian(buf8, (ulong)long.MaxValue);
            bw.Write(buf8);
        }
        ms.Position = 0;

        Stopwatch sw = Stopwatch.StartNew();
        AudioContainerTags tags = ContainerTagReader.Read(ms, "overflow.mp4");
        sw.Stop();

        Assert.NotNull(tags);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected fast rejection, took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ContainerTagReader_FlacVorbisCommentIntMaxLength_RejectsSafely() {
        MemoryStream ms = new();
        ms.Write(Encoding.ASCII.GetBytes("fLaC"));

        byte[] si = new byte[34];
        const int sampleRate = 48000;
        const int channels = 2;
        const int bitsPerSample = 16;
        si[10] = (byte)((sampleRate >> 12) & 0xFF);
        si[11] = (byte)((sampleRate >> 4) & 0xFF);
        si[12] = (byte)(((sampleRate & 0x0F) << 4) | (((channels - 1) & 0x07) << 1) | (((bitsPerSample - 1) >> 4) & 0x01));
        si[13] = (byte)(((bitsPerSample - 1) & 0x0F) << 4);
        ms.WriteByte(0x00);
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte(34);
        ms.Write(si);

        MemoryStream vc = new();
        using (BinaryWriter bw = new(vc, Encoding.UTF8, leaveOpen: true)) {
            byte[] vendor = Encoding.UTF8.GetBytes("CavernTest");
            bw.Write(vendor.Length);
            bw.Write(vendor);
            bw.Write(1); // comment count
            bw.Write(int.MaxValue); // malicious length causing off + len overflow if unchecked
            bw.Write(Encoding.UTF8.GetBytes("TITLE=Bad"));
        }
        byte[] vcBytes = vc.ToArray();
        ms.WriteByte(0x84);
        ms.WriteByte((byte)((vcBytes.Length >> 16) & 0xFF));
        ms.WriteByte((byte)((vcBytes.Length >> 8) & 0xFF));
        ms.WriteByte((byte)(vcBytes.Length & 0xFF));
        ms.Write(vcBytes);
        ms.Position = 0;

        AudioContainerTags tags = ContainerTagReader.Read(ms, "bad_vc.flac");

        Assert.Equal("FLAC", tags.Codec);
        Assert.Equal(48000, tags.SampleRate);
        Assert.Null(tags.Title);
    }

    static MemoryStream BuildSyntheticWav(
        int sampleRate,
        short channels,
        short bitsPerSample,
        int dataBytesLength,
        string title,
        string artist,
        string album,
        string track,
        string year) {
        MemoryStream infoStream = new();
        using (BinaryWriter iw = new(infoStream, Encoding.UTF8, leaveOpen: true)) {
            iw.Write(Encoding.ASCII.GetBytes("INFO"));
            WriteInfoSubchunk(iw, "INAM", title);
            WriteInfoSubchunk(iw, "IART", artist);
            WriteInfoSubchunk(iw, "IPRD", album);
            WriteInfoSubchunk(iw, "ITRK", track);
            WriteInfoSubchunk(iw, "ICRD", year);
        }
        byte[] infoPayload = infoStream.ToArray();
        int paddedInfo = infoPayload.Length + (infoPayload.Length & 1);
        int riffPayloadSize = 4 + (8 + 16) + (8 + paddedInfo) + 8;

        MemoryStream wav = new();
        using BinaryWriter bw = new(wav, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(riffPayloadSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));

        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        bw.Write(byteRate);
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);

        bw.Write(Encoding.ASCII.GetBytes("LIST"));
        bw.Write(infoPayload.Length);
        bw.Write(infoPayload);
        if ((infoPayload.Length & 1) != 0) {
            bw.Write((byte)0);
        }

        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytesLength);

        wav.Position = 0;
        return wav;
    }

    static void WriteInfoSubchunk(BinaryWriter bw, string id, string text) {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        bw.Write(Encoding.ASCII.GetBytes(id));
        bw.Write(bytes.Length);
        bw.Write(bytes);
        if ((bytes.Length & 1) != 0) {
            bw.Write((byte)0);
        }
    }

    static MemoryStream BuildSyntheticFlac(
        int sampleRate,
        int channels,
        int bitsPerSample,
        long totalSamples,
        string[] comments) {
        MemoryStream ms = new();
        ms.Write(Encoding.ASCII.GetBytes("fLaC"));

        byte[] si = new byte[34];
        si[10] = (byte)((sampleRate >> 12) & 0xFF);
        si[11] = (byte)((sampleRate >> 4) & 0xFF);
        si[12] = (byte)(((sampleRate & 0x0F) << 4) | (((channels - 1) & 0x07) << 1) | (((bitsPerSample - 1) >> 4) & 0x01));
        si[13] = (byte)((((bitsPerSample - 1) & 0x0F) << 4) | (int)((totalSamples >> 32) & 0x0F));
        si[14] = (byte)((totalSamples >> 24) & 0xFF);
        si[15] = (byte)((totalSamples >> 16) & 0xFF);
        si[16] = (byte)((totalSamples >> 8) & 0xFF);
        si[17] = (byte)(totalSamples & 0xFF);

        // Block 0: STREAMINFO (not last)
        ms.WriteByte(0x00);
        ms.WriteByte(0);
        ms.WriteByte(0);
        ms.WriteByte(34);
        ms.Write(si);

        // Block 4: VORBIS_COMMENT (last = 0x84)
        MemoryStream vc = new();
        using (BinaryWriter bw = new(vc, Encoding.UTF8, leaveOpen: true)) {
            byte[] vendor = Encoding.UTF8.GetBytes("CavernTest");
            bw.Write(vendor.Length);
            bw.Write(vendor);
            bw.Write(comments.Length);
            foreach (string c in comments) {
                byte[] cb = Encoding.UTF8.GetBytes(c);
                bw.Write(cb.Length);
                bw.Write(cb);
            }
        }
        byte[] vcBytes = vc.ToArray();
        ms.WriteByte(0x84);
        ms.WriteByte((byte)((vcBytes.Length >> 16) & 0xFF));
        ms.WriteByte((byte)((vcBytes.Length >> 8) & 0xFF));
        ms.WriteByte((byte)(vcBytes.Length & 0xFF));
        ms.Write(vcBytes);

        ms.Position = 0;
        return ms;
    }

    static MemoryStream BuildSyntheticId3v23(params (string FrameId, string Value)[] frames) {
        MemoryStream frameStream = new();
        Span<byte> sizeBuf = stackalloc byte[4];
        foreach ((string frameId, string value) in frames) {
            byte[] textBytes = Encoding.UTF8.GetBytes(value);
            byte[] payload = new byte[1 + textBytes.Length];
            payload[0] = 0x03; // UTF-8
            Buffer.BlockCopy(textBytes, 0, payload, 1, textBytes.Length);

            frameStream.Write(Encoding.Latin1.GetBytes(frameId));
            BinaryPrimitives.WriteInt32BigEndian(sizeBuf, payload.Length);
            frameStream.Write(sizeBuf);
            frameStream.WriteByte(0);
            frameStream.WriteByte(0);
            frameStream.Write(payload);
        }

        byte[] framesBytes = frameStream.ToArray();
        int tagSize = framesBytes.Length;

        MemoryStream ms = new();
        ms.Write(Encoding.ASCII.GetBytes("ID3"));
        ms.WriteByte(3); // v2.3
        ms.WriteByte(0);
        ms.WriteByte(0); // flags
        ms.WriteByte((byte)((tagSize >> 21) & 0x7F));
        ms.WriteByte((byte)((tagSize >> 14) & 0x7F));
        ms.WriteByte((byte)((tagSize >> 7) & 0x7F));
        ms.WriteByte((byte)(tagSize & 0x7F));
        ms.Write(framesBytes);
        ms.Position = 0;
        return ms;
    }

    static MemoryStream BuildSyntheticWavWithZeroByteJunk(
        int sampleRate,
        short channels,
        short bitsPerSample,
        int dataBytesLength,
        string title) {
        MemoryStream infoStream = new();
        using (BinaryWriter iw = new(infoStream, Encoding.UTF8, leaveOpen: true)) {
            iw.Write(Encoding.ASCII.GetBytes("INFO"));
            WriteInfoSubchunk(iw, "INAM", title);
        }
        byte[] infoPayload = infoStream.ToArray();
        int paddedInfo = infoPayload.Length + (infoPayload.Length & 1);
        int riffPayloadSize = 4 + (8 + 16) + 8 + (8 + paddedInfo) + 8;

        MemoryStream wav = new();
        using BinaryWriter bw = new(wav, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(riffPayloadSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));

        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);

        // Valid 0-byte JUNK chunk immediately preceding LIST/INFO
        bw.Write(Encoding.ASCII.GetBytes("JUNK"));
        bw.Write(0);

        bw.Write(Encoding.ASCII.GetBytes("LIST"));
        bw.Write(infoPayload.Length);
        bw.Write(infoPayload);
        if ((infoPayload.Length & 1) != 0) {
            bw.Write((byte)0);
        }

        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytesLength);

        wav.Position = 0;
        return wav;
    }

    static MemoryStream BuildSyntheticMp4M4a(
        uint timescale,
        uint duration,
        string codecTag,
        int sampleRate,
        ushort channels,
        ushort bitsPerSample,
        string title,
        string artist,
        string album,
        ushort trackNumber) {
        byte[] ftypPayload = Encoding.ASCII.GetBytes("M4A \0\0\0\0M4A ");

        byte[] mvhdPayload = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(12, 4), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(16, 4), duration);

        byte[] hdlrPayload = new byte[12];
        Encoding.ASCII.GetBytes("soun").CopyTo(hdlrPayload, 8);

        byte[] stsdPayload = new byte[44];
        BinaryPrimitives.WriteUInt32BigEndian(stsdPayload.AsSpan(4, 4), 1u); // entryCount
        BinaryPrimitives.WriteUInt32BigEndian(stsdPayload.AsSpan(8, 4), 36u); // entry size
        Encoding.Latin1.GetBytes(codecTag.PadRight(4)[..4]).CopyTo(stsdPayload, 12);
        BinaryPrimitives.WriteUInt16BigEndian(stsdPayload.AsSpan(32, 2), channels);
        BinaryPrimitives.WriteUInt16BigEndian(stsdPayload.AsSpan(34, 2), bitsPerSample);
        BinaryPrimitives.WriteUInt32BigEndian(stsdPayload.AsSpan(40, 4), (uint)sampleRate << 16);

        byte[] stblBox = WrapMp4Box("stbl", WrapMp4Box("stsd", stsdPayload));
        byte[] minfBox = WrapMp4Box("minf", stblBox);
        byte[] mdiaBox = WrapMp4Box("mdia", WrapMp4Box("hdlr", hdlrPayload), minfBox);
        byte[] trakBox = WrapMp4Box("trak", mdiaBox);

        byte[] trknData = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(trknData.AsSpan(2, 2), trackNumber);

        byte[] ilstBox = WrapMp4Box(
            "ilst",
            BuildMp4TextAtom("\u00A9nam", title),
            BuildMp4TextAtom("\u00A9ART", artist),
            BuildMp4TextAtom("\u00A9alb", album),
            BuildMp4DataAtom("trkn", 0u, trknData));
        byte[] metaBox = WrapMp4Box("meta", new byte[4], ilstBox);
        byte[] udtaBox = WrapMp4Box("udta", metaBox);
        byte[] moovBox = WrapMp4Box("moov", WrapMp4Box("mvhd", mvhdPayload), trakBox, udtaBox);

        MemoryStream ms = new();
        using BinaryWriter bw = new(ms, Encoding.Latin1, leaveOpen: true);
        WriteMp4Box(bw, "ftyp", ftypPayload);
        bw.Write(moovBox);
        ms.Position = 0;
        return ms;
    }

    static byte[] BuildMp4TextAtom(string atomName, string text) =>
        BuildMp4DataAtom(atomName, 1u, Encoding.UTF8.GetBytes(text));

    static byte[] BuildMp4DataAtom(string atomName, uint dataType, byte[] payload) {
        byte[] dataBody = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(dataBody.AsSpan(0, 4), dataType);
        Buffer.BlockCopy(payload, 0, dataBody, 8, payload.Length);
        return WrapMp4Box(atomName, WrapMp4Box("data", dataBody));
    }

    static byte[] WrapMp4Box(string boxType, params byte[][] children) {
        int payloadLen = 0;
        for (int i = 0; i < children.Length; i++) {
            payloadLen += children[i].Length;
        }
        byte[] box = new byte[8 + payloadLen];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.Latin1.GetBytes(boxType).CopyTo(box, 4);
        int offset = 8;
        for (int i = 0; i < children.Length; i++) {
            Buffer.BlockCopy(children[i], 0, box, offset, children[i].Length);
            offset += children[i].Length;
        }
        return box;
    }

    static void WriteMp4Box(BinaryWriter bw, string boxType, byte[] payload) {
        Span<byte> sizeBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(sizeBuf, (uint)(8 + payload.Length));
        bw.Write(sizeBuf);
        bw.Write(Encoding.Latin1.GetBytes(boxType));
        bw.Write(payload);
    }
}
