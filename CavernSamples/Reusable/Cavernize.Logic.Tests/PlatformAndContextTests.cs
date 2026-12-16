#nullable enable

using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Text;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Channels;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Listeners;
using Cavern.Utilities;
using Cavern.Virtualizer;
using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.External;
using Cavernize.Logic.Language;
using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Platform;
using Cavernize.Logic.Rendering;

namespace Cavernize.Logic.Tests;

public sealed class PlatformAndContextTests {
    [Fact]
    public void Assembly_HasNoAndroidOrVoidXDependencies_AndNoVoidXNamespaceTypes() {
        Assembly logicAssembly = typeof(ConversionContext).Assembly;

        AssemblyName[] referenced = logicAssembly.GetReferencedAssemblies();
        Assert.DoesNotContain(referenced, asm => {
            string name = asm.Name ?? string.Empty;
            return name.StartsWith("VoidX", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Android", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mono.Android", StringComparison.OrdinalIgnoreCase);
        });

        Type[] allTypes = logicAssembly.GetTypes();
        Assert.DoesNotContain(allTypes, t => {
            string ns = t.Namespace ?? string.Empty;
            return string.Equals(ns, "VoidX", StringComparison.OrdinalIgnoreCase)
                || ns.StartsWith("VoidX.", StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task ConversionContext_CreateIsolated_ParallelScopesDoNotMutateDefaultContext() {
        ListenerContext defaultCtx = ListenerContext.Default;
        int initialChannels = defaultCtx.Channels.Length;
        bool initialVirtualizer = defaultCtx.HeadphoneVirtualizer;
        Vector3 initialSize = defaultCtx.EnvironmentSize;

        Task[] workers = Enumerable.Range(0, 12).Select(i => Task.Run(() => {
            Vector3 customSize = new(12f + i, 8f + i, 14f + i);
            ConversionContext isolated = ConversionContext.CreateIsolated(environmentSize: customSize);

            using ListenerContext.Scope scope = isolated.EnterListenerScope();
            Assert.Same(isolated.ListenerContext, ListenerContext.Current);
            Assert.Equal(customSize, ListenerContext.Current.EnvironmentSize);

            isolated.ListenerContext.HeadphoneVirtualizer = !initialVirtualizer;
            isolated.ListenerContext.ReplaceChannels(i % 2 == 0 ? 8 : 2);
            isolated.ListenerContext.EnvironmentSize = new Vector3(20f + i, 10f, 20f);

            Assert.Equal(!initialVirtualizer, ListenerContext.Current.HeadphoneVirtualizer);
            Assert.Equal(i % 2 == 0 ? 8 : 2, ListenerContext.Current.Channels.Length);
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Same(defaultCtx, ListenerContext.Current);
        Assert.Equal(initialChannels, defaultCtx.Channels.Length);
        Assert.Equal(initialVirtualizer, defaultCtx.HeadphoneVirtualizer);
        Assert.Equal(initialSize, defaultCtx.EnvironmentSize);
    }

    [Fact]
    public void FFmpegConfigurator_BuildsQuotedMappingsMetadataAndChannelFlags() {
        FFmpegConfigurator cfg = new();
        cfg.AddInputFile("/tmp/my audio file.wav", new FFmpegArgument("-f", "wav"));
        cfg.AddInputFile("/tmp/video.mp4");
        cfg.AddMapping(0, FFmpegStream.Audio);
        cfg.AddMapping(1, FFmpegStream.Video, 0);
        cfg.AddMappingIfExists(1, FFmpegStream.Subtitle);
        cfg.RemoveMapping(FFmpegStream.Subtitle);
        cfg.SetCodec(FFmpegStream.Audio, "flac");
        cfg.SetMetadata(FFmpegStream.Audio, 0, "language", "eng");
        cfg.Allow8PlusChannels();
        cfg.SetOverwrite(true);
        cfg.OutputFile = "/tmp/out dir/final output.mkv";

        string cmd = cfg.ToString();

        Assert.Contains("-f wav -i \"/tmp/my audio file.wav\"", cmd, StringComparison.Ordinal);
        Assert.Contains("-i /tmp/video.mp4", cmd, StringComparison.Ordinal);
        Assert.Contains("-map 0:a", cmd, StringComparison.Ordinal);
        Assert.Contains("-map 1:v:0", cmd, StringComparison.Ordinal);
        Assert.DoesNotContain("-map 1:s?", cmd, StringComparison.Ordinal);
        Assert.Contains("-c:a flac", cmd, StringComparison.Ordinal);
        Assert.Contains("-metadata:s:a:0 language=eng", cmd, StringComparison.Ordinal);
        Assert.Contains("-mapping_family 255", cmd, StringComparison.Ordinal);
        Assert.Contains("-y", cmd, StringComparison.Ordinal);
        Assert.EndsWith("\"/tmp/out dir/final output.mkv\"", cmd, StringComparison.Ordinal);
    }

    [Fact]
    public void FFmpegConfigurator_ThrowsOnMissingOutputOrInvalidInputIndex() {
        FFmpegConfigurator cfg = new();
        Assert.Throws<InvalidOperationException>(() => cfg.ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => cfg.AddMapping(0, FFmpegStream.Audio));

        cfg.AddInputFile("/tmp/input.wav");
        Assert.Throws<ArgumentOutOfRangeException>(() => cfg.AddMapping(1, FFmpegStream.Audio));
    }

    [Fact]
    public void LocalizedCatalogs_SwitchCulturesViaCultureOverrideAndReload() {
        try {
            string LoadConversion(string culture) {
                LogicLocalizationSettings.CultureOverride = culture;
                ConversionStrings.Reload();
                return ConversionStrings.Active["ErIRo"];
            }

            string LoadTrack(string culture) {
                LogicLocalizationSettings.CultureOverride = culture;
                TrackStrings.Reload();
                return TrackStrings.Active["NoSup"];
            }

            string convEn = LoadConversion("en-US");
            string convPt = LoadConversion("pt-BR");
            string convHu = LoadConversion("hu-HU");
            string convZh = LoadConversion("zh-CN");

            Assert.Equal("The root file was invalid. It must have an extension.", convEn);
            Assert.Contains("arquivo raiz", convPt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("gyökérfájl", convHu, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("根文件", convZh, StringComparison.Ordinal);

            string trackEn = LoadTrack("en-US");
            string trackPt = LoadTrack("pt-BR");
            string trackHu = LoadTrack("hu-HU");
            string trackZh = LoadTrack("zh-CN");

            Assert.Equal("Format unsupported by Cavern", trackEn);
            Assert.NotEqual(trackEn, trackPt);
            Assert.NotEqual(trackEn, trackHu);
            Assert.NotEqual(trackEn, trackZh);
            Assert.NotEmpty(TrackStrings.Active.CodecNames);
            Assert.NotEmpty(TrackStrings.Active.ExportFormats);
        } finally {
            LogicLocalizationSettings.CultureOverride = null;
            ConversionStrings.Reload();
            TrackStrings.Reload();
        }
    }

    [Fact]
    public async Task LocalizedCatalogs_ConcurrentActiveReloadAndCultureFlip_NeverReturnsNullOrThrows() {
        string?[] cultures = { "en-US", "pt-BR", "hu-HU", "zh-CN", null };
        try {
            Task[] tasks = Enumerable.Range(0, 12).Select(workerId => Task.Run(() => {
                for (int i = 0; i < 40; i++) {
                    LogicLocalizationSettings.CultureOverride = cultures[(workerId + i) % cultures.Length];
                    if ((i & 1) == 0) {
                        ConversionStrings.Reload();
                        TrackStrings.Reload();
                        ExternalConverterStrings.Reload();
                    }

                    ConversionStrings conv = ConversionStrings.Active;
                    TrackStrings track = TrackStrings.Active;
                    ExternalConverterStrings ext = ExternalConverterStrings.Active;

                    Assert.NotNull(conv);
                    Assert.NotNull(track);
                    Assert.NotNull(ext);
                    Assert.False(string.IsNullOrEmpty(conv["ErIRo"]));
                    Assert.False(string.IsNullOrEmpty(track["NoSup"]));
                    Assert.False(string.IsNullOrEmpty(ext["PrgCo"]));
                }
            })).ToArray();

            await Task.WhenAll(tasks);
        } finally {
            LogicLocalizationSettings.CultureOverride = null;
            ConversionStrings.Reload();
            TrackStrings.Reload();
            ExternalConverterStrings.Reload();
        }
    }

    [Fact]
    public void DriverRenderTarget_And_RenderTargetTargets_DoNotMutateListenerContextDefault() {
        ListenerContext defaultCtx = ListenerContext.Default;
        (float X, float Y, bool LFE)[] initialChannels = defaultCtx.Channels
            .Select(c => (c.X, c.Y, c.LFE))
            .ToArray();
        bool initialVirtualizer = defaultCtx.HeadphoneVirtualizer;
        Vector3 initialSize = defaultCtx.EnvironmentSize;
        Environments initialEnvType = defaultCtx.EnvironmentType;
        int initialLeft = defaultCtx.LeftChannels;
        int initialRight = defaultCtx.RightChannels;

        RenderTarget[] targets = RenderTarget.Targets;
        DriverRenderTarget driverTarget = new();

        Assert.NotEmpty(targets);
        Assert.NotEmpty(driverTarget.Channels);
        Assert.Equal(initialChannels.Length, defaultCtx.Channels.Length);
        for (int i = 0; i < initialChannels.Length; i++) {
            Assert.Equal(initialChannels[i], (defaultCtx.Channels[i].X, defaultCtx.Channels[i].Y, defaultCtx.Channels[i].LFE));
        }
        Assert.Equal(initialVirtualizer, defaultCtx.HeadphoneVirtualizer);
        Assert.Equal(initialSize, defaultCtx.EnvironmentSize);
        Assert.Equal(initialEnvType, defaultCtx.EnvironmentType);
        Assert.Equal(initialLeft, defaultCtx.LeftChannels);
        Assert.Equal(initialRight, defaultCtx.RightChannels);
    }

    [Fact]
    public void ConversionEnvironment_RoomCorrectionUsableToggle_ResetsConvolvedListenerToPlainListener() {
        using MemoryStream wavStream = BuildSyntheticStereoWav(sampleRate: 48000, frameCount: 4800);
        using RIFFWaveReader reader = new(wavStream);
        using CavernizeTrack track = new(reader, Codec.PCM_LE, 0);
        RenderTarget stereoTarget = new("2.0", ChannelPrototype.ref200);
        AudioFile audioFile = AudioFile.FromCustomTracks("/tmp/room_corr_test.wav", new[] { track });
        FakeCavernizeApp app = new(audioFile, track, stereoTarget);
        ConversionEnvironment env = new(app);

        app.RenderingSettings.RoomCorrection = new Clip(new float[2 * 64], 2, 48000);
        env.AttachToListener(track);
        Assert.IsType<ConvolvedListener>(env.Listener);

        app.RenderingSettings.RoomCorrection = null;
        env.AttachToListener(track);
        Assert.IsType<Listener>(env.Listener);
        Assert.IsNotType<ConvolvedListener>(env.Listener);
    }

    [Fact]
    public void ConversionEnvironment_SpeakerVirtualizer_IsolatesVirtualizerFilterFromDefaultContext() {
        ListenerContext defaultCtx = ListenerContext.Default;
        int initialDefaultChannelCount = defaultCtx.Channels.Length;
        bool initialDefaultVirtualizer = defaultCtx.HeadphoneVirtualizer;
        Vector3 initialDefaultSize = defaultCtx.EnvironmentSize;
        int initialFilterVersion = VirtualizerFilter.ProfileVersion;
        int initialSpatialChannelCount = VirtualizerFilter.VirtualChannels;
        ListenerContext initialCurrent = ListenerContext.Current;

        using MemoryStream wavStream = BuildSyntheticStereoWav(sampleRate: 48000, frameCount: 4800);
        using RIFFWaveReader reader = new(wavStream);
        using CavernizeTrack track = new(reader, Codec.PCM_LE, 0);
        RenderTarget stereoTarget = new("2.0", ChannelPrototype.ref200);
        AudioFile audioFile = AudioFile.FromCustomTracks("/tmp/speaker_virt_test.wav", new[] { track });
        FakeCavernizeApp app = new(audioFile, track, stereoTarget);
        app.RenderingSettings.SpeakerVirtualizer = true;

        ConversionEnvironment env = new(app);
        using (env.EnterIsolatedScope()) {
            env.AttachToListener(track);

            Assert.Same(env.Context.ListenerContext, ListenerContext.Current);
            Assert.Equal(VirtualizerFilter.FilterSampleRate, env.Listener.SampleRate);
            Assert.Equal(initialDefaultChannelCount, defaultCtx.Channels.Length);
            Assert.Equal(initialDefaultVirtualizer, defaultCtx.HeadphoneVirtualizer);
            Assert.Equal(initialDefaultSize, defaultCtx.EnvironmentSize);

            int otherThreadVersion = -1;
            int otherThreadChannels = -1;
            using ManualResetEventSlim done = new(false);
            Thread worker = new(() => {
                otherThreadVersion = VirtualizerFilter.ProfileVersion;
                otherThreadChannels = VirtualizerFilter.VirtualChannels;
                done.Set();
            }) { IsBackground = true };
            worker.Start();
            done.Wait();
            worker.Join();

            Assert.Equal(initialFilterVersion, otherThreadVersion);
            Assert.Equal(initialSpatialChannelCount, otherThreadChannels);
        }
        Assert.Same(initialCurrent, ListenerContext.Current);
        Assert.Equal(initialFilterVersion, VirtualizerFilter.ProfileVersion);
        Assert.Equal(initialSpatialChannelCount, VirtualizerFilter.VirtualChannels);
    }

    [Fact]
    public void Truehdd_UsesExternalConverterStringsActive_HonoringCultureOverride() {
        string? previousCustomExe = Truehdd.CustomExecutablePath;
        try {
            Truehdd.CustomExecutablePath = null;
            LogicLocalizationSettings.CultureOverride = "pt-BR";
            ExternalConverterStrings.Reload();

            FakeLicence licence = new(accept: false);
            List<string> statuses = new();
            Truehdd converter = new() {
                HttpTransport = new FakeTextHttpTransport("Apache 2.0"),
                LicenceDisplay = licence
            };
            converter.UpdateStatus += msg => statuses.Add(msg);

            LogicLocalizationSettings.CultureOverride = "hu-HU";
            ExternalConverterStrings.Reload();

            OperationCanceledException ex = Assert.Throws<OperationCanceledException>(() => converter.PrepareOnUI());
            Assert.Equal(ExternalConverterStrings.Active["LicCa"], ex.Message);
            Assert.Contains(ExternalConverterStrings.Active["LicFe"], statuses);
            Assert.Contains("licenszének", licence.Description ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        } finally {
            Truehdd.CustomExecutablePath = previousCustomExe;
            LogicLocalizationSettings.CultureOverride = null;
            ExternalConverterStrings.Reload();
        }
    }

    [Fact]
    public async Task ProcessFFmpegRunner_LaunchAndLaunchAsync_HonorsLongLivedTokenAndCancellationTimeout() {
        bool previousConsoleMode = ProcessFFmpegRunner.ConsoleMode;
        try {
            ProcessFFmpegRunner.ConsoleMode = false;
            TestFFmpegRunner runner = new();

            // Missing executable fails cleanly without throwing
            Assert.False(runner.Launch("-version"));
            Assert.Equal(-1, runner.LastExitCode);

            if (!OperatingSystem.IsWindows() && File.Exists("/bin/sh")) {
                runner.Location = "/bin/sh";
                Assert.True(runner.Found);

                bool syncOk = runner.Launch("-c \"echo sync-out; echo sync-err >&2; exit 0\"");
                Assert.True(syncOk);
                Assert.Equal(0, runner.LastExitCode);
                Assert.Contains("sync-out", runner.LastOutput, StringComparison.Ordinal);
                Assert.Contains("sync-err", runner.LastError, StringComparison.Ordinal);

                using CancellationTokenSource longLivedCts = new(TimeSpan.FromSeconds(10));
                bool asyncOk = await runner.LaunchAsync("-c \"echo async-out; exit 0\"", longLivedCts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(asyncOk);
                Assert.Equal(0, runner.LastExitCode);
                Assert.Contains("async-out", runner.LastOutput, StringComparison.Ordinal);

                using CancellationTokenSource shortTimeoutCts = new(TimeSpan.FromMilliseconds(150));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runner.LaunchAsync("-c \"sleep 30\"", shortTimeoutCts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
            }
        } finally {
            ProcessFFmpegRunner.ConsoleMode = previousConsoleMode;
        }
    }

    sealed class FakeCavernizeApp(AudioFile loadedFile, CavernizeTrack selectedTrack, RenderTarget renderTarget) : ICavernizeApp {
        public bool Rendering => false;
        public AudioFile LoadedFile => loadedFile;
        public CavernizeTrack SelectedTrack { get; set; } = selectedTrack;
        public ExportFormat ExportFormat { get; set; } = new(Codec.PCM_LE, "pcm_s16le", 64, "PCM");
        public RenderTarget RenderTarget { get; set; } = renderTarget;
        public UpmixingSettings UpmixingSettings { get; } = new(loadDefaults: true);
        public RenderingSettings RenderingSettings { get; } = new();
        public void OpenContent(string path) => throw new NotSupportedException();
        public void OpenContent(AudioFile file) => throw new NotSupportedException();
        public Action GetRenderTask(string path) => throw new NotSupportedException();
        public void RenderContent(string path) => throw new NotSupportedException();
        public void Reset() { }
    }

    sealed class FakeLicence(bool accept) : ILicence {
        public string? Description { get; private set; }
        public void SetDescription(string description) => Description = description;
        public void SetLicenceText(string licence) { }
        public bool Prompt() => accept;
    }

    sealed class FakeTextHttpTransport(string? response) : IHttpTransport {
        public Task<string?> GetStringAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(response);
        public Task<byte[]?> GetBytesAsync(string url, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(null);
        public Task DownloadToFileAsync(string url, string destinationPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public string? GetStringSync(string url, int timeoutSeconds = 5) => response;
    }

    sealed class TestFFmpegRunner : ProcessFFmpegRunner {
        public List<string> StatusMessages { get; } = new();
        public override void UpdateStatusText(string text) => StatusMessages.Add(text);
    }

    static MemoryStream BuildSyntheticStereoWav(int sampleRate = 48000, int frameCount = 4800) {
        const short channels = 2;
        const short bitsPerSample = 16;
        int dataBytes = frameCount * channels * (bitsPerSample / 8);
        int riffSize = 4 + (8 + 16) + (8 + dataBytes);

        MemoryStream ms = new();
        using BinaryWriter bw = new(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(riffSize);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        ms.Position = 0;
        return ms;
    }
}
