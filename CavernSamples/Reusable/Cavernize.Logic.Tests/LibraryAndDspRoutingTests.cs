#nullable enable

using System.Diagnostics;
using System.Runtime.CompilerServices;

using Cavern.Filters;

using Cavernize.Logic.Capabilities;
using Cavernize.Logic.DspRouting;
using Cavernize.Logic.Library;
using Cavernize.Logic.Platform;
using Cavernize.Logic.Spatial;

namespace Cavernize.Logic.Tests;

public sealed class LibraryAndDspRoutingTests {
    sealed class FakeMusicSourceProvider(IReadOnlyList<MediaSourceDescriptor> descriptors) : IMusicSourceProvider {
        public string Id => "fake-source";
        public string DisplayName => "Fake Source";
        public int Priority => 100;
        public bool IsAvailable => true;
        public bool CanHandleUri(string uri) => true;

        public async IAsyncEnumerable<MediaSourceDescriptor> EnumerateTracksAsync(
            string rootUri,
            [EnumeratorCancellation] CancellationToken cancellationToken = default) {
            foreach (MediaSourceDescriptor item in descriptors) {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }
        }
    }

    sealed class InMemoryMediaFileSystem(Dictionary<string, byte[]> files) : IMediaFileSystem {
        public bool FileExists(string path) => files.ContainsKey(path);
        public long GetFileLength(string path) => files.TryGetValue(path, out byte[]? data) ? data.Length : 0;
        public Stream OpenRead(string path) => new MemoryStream(files[path], writable: false);
        public Stream OpenWrite(string path) => new MemoryStream();
        public void DeleteIfExists(string path) => files.Remove(path);
        public void EnsureDirectory(string path) { }
        public long GetAvailableBytes(string path) => 1024L * 1024 * 1024;
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T> {
        public void Report(T value) => onReport(value);
    }

    sealed class ThrowingUpsertLibraryIndexStore : ILibraryIndexStore {
        public int UpsertCallCount { get; private set; }
        public int MaxBatchSizeSeen { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task UpsertTracksAsync(IReadOnlyList<LibraryTrackRecord> batch, CancellationToken ct = default) {
            UpsertCallCount++;
            if (batch.Count > MaxBatchSizeSeen) {
                MaxBatchSizeSeen = batch.Count;
            }
            throw new InvalidOperationException("Simulated store upsert failure");
        }

        public Task RemoveByUriAsync(string uri, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<LibraryTrackRecord>> QueryTracksAsync(
            string? searchText = null,
            bool? isVideo = null,
            int limit = 500,
            int offset = 0,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LibraryTrackRecord>>(Array.Empty<LibraryTrackRecord>());

        public Task<string?> GetDeviceProfileJsonAsync(string deviceKey, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SaveDeviceProfileJsonAsync(string deviceKey, string json, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    sealed class InMemoryLibraryIndexStore : ILibraryIndexStore {
        readonly Dictionary<string, LibraryTrackRecord> tracks = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> profiles = new(StringComparer.Ordinal);
        public bool Initialized { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default) {
            Initialized = true;
            return Task.CompletedTask;
        }

        public Task UpsertTracksAsync(IReadOnlyList<LibraryTrackRecord> batch, CancellationToken ct = default) {
            foreach (LibraryTrackRecord t in batch) {
                tracks[t.Uri] = t;
            }
            return Task.CompletedTask;
        }

        public Task RemoveByUriAsync(string uri, CancellationToken ct = default) {
            tracks.Remove(uri);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<LibraryTrackRecord>> QueryTracksAsync(
            string? searchText = null,
            bool? isVideo = null,
            int limit = 500,
            int offset = 0,
            CancellationToken ct = default) {
            IEnumerable<LibraryTrackRecord> query = tracks.Values;
            if (!string.IsNullOrWhiteSpace(searchText)) {
                query = query.Where(t => t.Title.Contains(searchText, StringComparison.OrdinalIgnoreCase));
            }
            if (isVideo.HasValue) {
                query = query.Where(t => t.IsVideo == isVideo.Value);
            }
            return Task.FromResult<IReadOnlyList<LibraryTrackRecord>>(query.Skip(offset).Take(limit).ToArray());
        }

        public Task<string?> GetDeviceProfileJsonAsync(string deviceKey, CancellationToken ct = default) =>
            Task.FromResult(profiles.TryGetValue(deviceKey, out string? json) ? json : null);

        public Task SaveDeviceProfileJsonAsync(string deviceKey, string json, CancellationToken ct = default) {
            profiles[deviceKey] = json;
            return Task.CompletedTask;
        }
    }

    static LibraryTrackRecord MakeTrack(
        string uri,
        string title = "Track",
        string? artist = "Artist",
        string codec = "FLAC",
        int sampleRate = 48000,
        int bitsPerSample = 16,
        int channels = 2,
        double duration = 180.0,
        bool hasAtmos = false,
        bool isLossless = true,
        string? folderPath = null) =>
        new(
            Id: uri,
            Uri: uri,
            Title: title,
            Artist: artist,
            Album: "Album",
            Codec: codec,
            SampleRate: sampleRate,
            BitsPerSample: bitsPerSample,
            Channels: channels,
            DurationSeconds: duration,
            SizeBytes: 1024,
            LastModifiedUtcMs: 1000,
            IsVideo: false,
            HasAtmos: hasAtmos,
            IsLossless: isLossless,
            VariantGroupKey: null,
            FolderPath: folderPath);

    [Fact]
    public void VariantGroupMerger_GroupsAtmosFlacMp3IntoOneGroupAndPicksPreferredVariant() {
        LibraryTrackRecord mp3 = MakeTrack("file:///a.mp3", "Horizon (MP3)", "Aurora", "MP3", 44100, 16, 2, isLossless: false);
        LibraryTrackRecord flac = MakeTrack("file:///a.flac", "Horizon [FLAC]", "Aurora", "FLAC", 44100, 16, 2, isLossless: true);
        LibraryTrackRecord hiRes = MakeTrack("file:///a_hr.flac", "Horizon (24-bit 96kHz)", "Aurora", "FLAC", 96000, 24, 2, isLossless: true);
        LibraryTrackRecord atmos = MakeTrack("file:///a_atmos.m4a", "Horizon (Dolby Atmos)", "Aurora", "EAC3", 48000, 16, 6, hasAtmos: true, isLossless: false);

        IReadOnlyList<VariantGroup> groups = VariantGroupMerger.Merge(new[] { mp3, flac, hiRes, atmos });

        Assert.Single(groups);
        VariantGroup group = groups[0];
        Assert.Equal("Horizon", group.DisplayTitle);
        Assert.Equal(4, group.Variants.Count);
        Assert.Equal("file:///a_atmos.m4a", group.PreferredVariant.Uri);
        Assert.Equal(new[] { atmos.Uri, hiRes.Uri, flac.Uri, mp3.Uri }, group.Variants.Select(v => v.Uri));
    }

    [Fact]
    public void SmartCleanEngine_AppliesShortClipExcludedFolderAllowlistAndDeduplication() {
        LibraryTrackRecord normal = MakeTrack("file:///music/keep.flac", folderPath: "/music");
        LibraryTrackRecord shortClip = MakeTrack("file:///music/sfx.wav", duration: 2.5, folderPath: "/music");
        LibraryTrackRecord excluded = MakeTrack("file:///music/ringtones/bell.mp3", folderPath: "/music/ringtones");
        LibraryTrackRecord allowlisted = MakeTrack("file:///music/ringtones/keep_me.wav", duration: 1.5, folderPath: "/music/ringtones");
        LibraryTrackRecord duplicate = MakeTrack("file:///music/keep.flac", folderPath: "/music");

        SmartCleanRule rule = new(
            HideShortClipsUnderSecondsEnabled: true,
            MinDurationSeconds: 5.0,
            ExcludedFolders: new HashSet<string> { "/music/ringtones" },
            AllowlistedUris: new HashSet<string> { allowlisted.Uri });

        SmartCleanReport report = SmartCleanEngine.Evaluate(
            new[] { normal, shortClip, excluded, allowlisted, duplicate },
            rule);

        Assert.Equal(new[] { normal.Uri, allowlisted.Uri }, report.KeptTracks.Select(t => t.Uri));
        Assert.Equal(3, report.FilteredTracks.Count);
        Assert.Contains(report.FilteredTracks, f => f.Track.Uri == shortClip.Uri && f.Reason == SmartCleanEngine.ReasonShortClip);
        Assert.Contains(report.FilteredTracks, f => f.Track.Uri == excluded.Uri && f.Reason == SmartCleanEngine.ReasonExcludedFolder);
        Assert.Contains(report.FilteredTracks, f => f.Track.Uri == duplicate.Uri && f.Reason == SmartCleanEngine.ReasonDuplicateUri);
    }

    [Fact]
    public async Task LibraryIndexer_ScansSourceExtractsTagsAndUpsertsToStore() {
        byte[] minimalFlac = BuildMinimalFlacHeader(48000, 2, 24);
        string trackUri = "/storage/music/test_track.flac";

        FakeMusicSourceProvider source = new(new[] {
            new MediaSourceDescriptor(trackUri, "test_track.flac", minimalFlac.Length, 12345L, "audio/flac")
        });
        InMemoryMediaFileSystem fs = new(new Dictionary<string, byte[]> { [trackUri] = minimalFlac });
        InMemoryLibraryIndexStore store = new();

        List<LibraryIndexProgress> progressEvents = new();
        SyncProgress<LibraryIndexProgress> progress = new(p => progressEvents.Add(p));

        LibraryIndexer indexer = new(source, fs, store, batchSize: 10);
        LibraryIndexSummary summary = await indexer.IndexAsync("/storage/music", progress);

        Assert.True(store.Initialized);
        Assert.Equal(1, summary.ScannedCount);
        Assert.Equal(1, summary.UpsertedCount);
        Assert.Equal(0, summary.FailedCount);
        Assert.NotEmpty(progressEvents);
        Assert.Equal(trackUri, progressEvents[0].CurrentUri);
        for (int i = 1; i < progressEvents.Count; i++) {
            Assert.True(progressEvents[i].ScannedCount >= progressEvents[i - 1].ScannedCount);
            Assert.True(progressEvents[i].UpsertedCount >= progressEvents[i - 1].UpsertedCount);
            Assert.True(progressEvents[i].FailedCount >= progressEvents[i - 1].FailedCount);
        }
        LibraryIndexProgress finalProgress = progressEvents[^1];
        Assert.Equal(summary.ScannedCount, finalProgress.ScannedCount);
        Assert.Equal(summary.UpsertedCount, finalProgress.UpsertedCount);
        Assert.Equal(summary.FailedCount, finalProgress.FailedCount);

        IReadOnlyList<LibraryTrackRecord> stored = await store.QueryTracksAsync();
        Assert.Single(stored);
        Assert.Equal("FLAC", stored[0].Codec);
        Assert.Equal(48000, stored[0].SampleRate);
        Assert.Equal(24, stored[0].BitsPerSample);
        Assert.True(stored[0].IsLossless);
        Assert.False(string.IsNullOrWhiteSpace(stored[0].VariantGroupKey));
    }

    [Fact]
    public void PlaybackQueueManager_SupportsQueueMutationsNavigationShuffleAndRepeat() {
        LibraryTrackRecord t1 = MakeTrack("file:///1.flac", "One");
        LibraryTrackRecord t2 = MakeTrack("file:///2.flac", "Two");
        LibraryTrackRecord t3 = MakeTrack("file:///3.flac", "Three");
        LibraryTrackRecord t4 = MakeTrack("file:///4.flac", "Four");

        PlaybackQueueManager queue = new();
        queue.SetQueue(new[] { t1, t2, t3 }, startIndex: 0);
        queue.Enqueue(t4);
        Assert.Equal(4, queue.Count);
        Assert.Equal(t1.Uri, queue.CurrentTrack?.Uri);

        // Move t1 from index 0 to index 2 — CurrentTrack stays t1, CurrentIndex updates to 2
        Assert.True(queue.MoveItem(0, 2));
        Assert.Equal(2, queue.CurrentIndex);
        Assert.Equal(t1.Uri, queue.CurrentTrack?.Uri);

        // Remove item at index 0 (t2) — CurrentIndex shifts down to 1
        Assert.True(queue.RemoveAt(0));
        Assert.Equal(1, queue.CurrentIndex);
        Assert.Equal(t1.Uri, queue.CurrentTrack?.Uri);

        // Repeat modes: Off -> All -> One -> Off
        Assert.Equal(RepeatMode.All, queue.CycleRepeatMode());
        Assert.NotNull(queue.Next()); // moves to t4 (index 2)
        Assert.Equal(t3.Uri, queue.Next()?.Uri); // wraps around to index 0

        Assert.Equal(RepeatMode.One, queue.CycleRepeatMode());
        Assert.Equal(t3.Uri, queue.Next()?.Uri);
        Assert.Equal(t3.Uri, queue.Previous()?.Uri);

        Assert.Equal(RepeatMode.Off, queue.CycleRepeatMode());
        Assert.Null(queue.Previous()); // at index 0 with RepeatMode.Off

        // Shuffle pins current track at index 0 and restores original order when toggled off
        Assert.True(queue.ToggleShuffle(seed: 42));
        Assert.True(queue.IsShuffleEnabled);
        Assert.Equal(t3.Uri, queue.Items[0].Uri);
        Assert.Equal(0, queue.CurrentIndex);

        Assert.False(queue.ToggleShuffle());
        Assert.False(queue.IsShuffleEnabled);
        Assert.Equal(new[] { t3.Uri, t1.Uri, t4.Uri }, queue.Items.Select(i => i.Uri));
    }

    [Fact]
    public void DspMutualExclusionPolicy_EnforcesXtcBitExactAndPresetAuthority() {
        DspRoutingResolution xtc = DspMutualExclusionPolicy.Resolve(new DspRoutingInput {
            SpeakerXtcEnabled = true,
            VirtualRoomAmbienceEnabled = true,
            HeadphoneVirtualizer = true
        });
        Assert.False(xtc.VirtualRoomAmbienceEnabled);
        Assert.False(xtc.HeadphoneVirtualizer);
        Assert.Contains(DspMutualExclusionPolicy.ReasonSpeakerXtcBypassesAmbience, xtc.OverrideReasons);
        Assert.Contains(DspMutualExclusionPolicy.ReasonSpeakerXtcBypassesHeadphoneVirtualizer, xtc.OverrideReasons);

        DspRoutingResolution bypass = DspMutualExclusionPolicy.Resolve(new DspRoutingInput {
            BitExactBypass = true,
            HeadphoneVirtualizer = true,
            SpeakerXtcEnabled = true,
            EqEnabled = true,
            AutoEqEnabled = true
        });
        Assert.True(bypass.IsProcessingBypassed);
        Assert.False(bypass.HeadphoneVirtualizer);
        Assert.False(bypass.SpeakerXtcEnabled);
        Assert.False(bypass.EqEnabled);
        Assert.False(bypass.AutoEqEnabled);
        Assert.Contains(DspMutualExclusionPolicy.ReasonBitExactBypassActive, bypass.OverrideReasons);

        DspRoutingInput manualCurrent = new() { ManualOrCloudPresetActive = true, PresetId = "manual-1" };
        DspRoutingInput bundle = new() { PresetId = "bundle-1", MatrixUpmixing = true };

        DspRoutingResolution blocked = DspMutualExclusionPolicy.ApplyBundle(manualCurrent, bundle, forceOverrideBundle: false);
        Assert.True(blocked.WasBundleBlocked);
        Assert.Equal("manual-1", blocked.ResolvedConfig.PresetId);
        Assert.Contains(DspMutualExclusionPolicy.ReasonBundleBlockedByManualOrCloudAuthority, blocked.OverrideReasons);

        DspRoutingResolution forced = DspMutualExclusionPolicy.ApplyBundle(manualCurrent, bundle, forceOverrideBundle: true);
        Assert.False(forced.WasBundleBlocked);
        Assert.Equal("bundle-1", forced.ResolvedConfig.PresetId);
        Assert.True(forced.MatrixUpmixing);
    }

    [Fact]
    public void DspPresetSessionRouter_And_CatalogServices_OperateDeterministically() {
        DspPresetSessionRouter router = new();
        Assert.Equal(1L, router.Generation);
        Assert.Equal(PresetSource.Default, router.ActivePresetSource);

        DspGraphSnapshot manual = router.ApplyManual(new DspRoutingInput { PresetId = "user-eq" });
        Assert.Equal(2L, manual.Generation);
        Assert.Equal(PresetSource.Manual, router.ActivePresetSource);

        DspGraphSnapshot blockedBundle = router.ApplyBundle(new DspRoutingInput { PresetId = "cinema-bundle" });
        Assert.Equal(3L, blockedBundle.Generation);
        Assert.Equal("user-eq", blockedBundle.ResolvedConfig.PresetId);
        Assert.Equal(PresetSource.Manual, router.ActivePresetSource);

        DspGraphSnapshot forcedBundle = router.ApplyBundle(new DspRoutingInput { PresetId = "cinema-bundle" }, forceOverrideBundle: true);
        Assert.Equal(4L, forcedBundle.Generation);
        Assert.Equal("cinema-bundle", forcedBundle.ResolvedConfig.PresetId);
        Assert.Equal(PresetSource.Bundle, router.ActivePresetSource);

        DspGraphSnapshot cloud = router.ApplyCloud(new DspRoutingInput { PresetId = "cloud-ref" });
        Assert.Equal(5L, cloud.Generation);
        Assert.Equal(PresetSource.Cloud, router.ActivePresetSource);

        DspGraphSnapshot reset = router.ResetToDefault();
        Assert.Equal(6L, reset.Generation);
        Assert.Equal(PresetSource.Default, router.ActivePresetSource);

        // SofaCatalogService
        SofaCatalogService sofa = SofaCatalogService.FromText(
            "sadie_d1\tSADIE II D1\tSADIE II\t48000\t256\t1.2\t0\t1\t1\tsadie.sofa\tApache-2.0\n" +
            "thk_brir\tTHK BRIR\tTH Köln\t48000\t512\t2.0\t1\t1\t0\tthk.sofa\tCC BY");
        Assert.Equal(2, sofa.Count);
        Assert.NotNull(sofa.FindById("SADIE_D1"));
        Assert.Single(sofa.FilterByDataset("TH Köln"));
        Assert.Single(sofa.Search(query: "SADIE", isBrir: false));

        // BinauralProfileCatalog
        BinauralProfileCatalog binaural = BinauralProfileCatalog.BuiltIn;
        Assert.NotNull(binaural.FindById(BinauralProfileCatalog.DefaultProfileId));
        Assert.NotEmpty(binaural.FilterByGroup(BinauralProfileGroup.ThKoln));
        Assert.Equal(("sadie_d1_dfc", true), binaural.ResolveStoredProfileId("sadie_d1_minphase"));
        Assert.Equal(BinauralCompensationMode.DiffuseFieldCompensatedHrir, binaural.GetCompensationMode("sadie_d1_dfc", true));
        Assert.Equal(BinauralCompensationMode.DirectStereo, binaural.GetCompensationMode("sadie_d1_dfc", false));
        Assert.Equal("thk_ku100_nf075", BinauralProfileCatalog.GetNextDistanceProfileId("thk_ku100_nf050"));

        // AutoEqCatalog
        IReadOnlyList<AutoEqCatalogEntry> eqEntries = AutoEqCatalog.ParseCatalogTsv(
            "galaxy_buds2_pro\tSamsung Galaxy Buds2 Pro\toratory1990\tIE\t95\t1\tresults/buds2pro");
        IReadOnlyList<AutoEqHeadphoneProfile> bundled = AutoEqCatalog.ParseBundledProfilesJson(
            """[{"id":"galaxy_buds2_pro","name":"Samsung Galaxy Buds2 Pro","rig":"oratory1990","ff":"IE","preamp":-4.2,"bands":[["PK",1000.0,3.0,1.41]]}]""");
        AutoEqCatalog autoEq = new(eqEntries, bundled);

        Assert.NotNull(autoEq.FindById("galaxy_buds2_pro"));
        Assert.NotNull(autoEq.TryGetBundledProfile("galaxy_buds2_pro"));
        Assert.Single(autoEq.Search("Buds2 Pro", HeadphoneFormFactor.InEar));
        Assert.NotNull(autoEq.MatchDeviceName("Galaxy Buds2 Pro (A4B1)"));
        Assert.Null(autoEq.MatchDeviceName("Bluetooth Audio"));
    }

    [Fact]
    public void VariantGroupMerger_PathologicalUnclosedParenthesis_CompletesUnder100Ms() {
        // Warm up regex automatons before timing backtracking resistance on pathological inputs
        _ = VariantGroupMerger.StripFormatTags("Warmup (FLAC) [Atmos]");
        string spacePathological = "(" + new string(' ', 5000) + "atmos" + new string(' ', 5000);
        string nonSpacePathological = "(" + new string('a', 5000) + "atmos" + new string('a', 5000);
        string bracketPathological = new string('[', 50_000);

        LibraryTrackRecord spaceTrack = MakeTrack("file:///pathological_space.flac", spacePathological);
        LibraryTrackRecord nonSpaceTrack = MakeTrack("file:///pathological_nonspace.flac", nonSpacePathological);
        LibraryTrackRecord bracketTrack = MakeTrack("file:///pathological_brackets.flac", bracketPathological);

        Stopwatch sw = Stopwatch.StartNew();
        string strippedSpace = VariantGroupMerger.StripFormatTags(spacePathological);
        string strippedNonSpace = VariantGroupMerger.StripFormatTags(nonSpacePathological);
        string strippedBrackets = VariantGroupMerger.StripFormatTags(bracketPathological);
        IReadOnlyList<VariantGroup> spaceGroups = VariantGroupMerger.Merge(new[] { spaceTrack });
        IReadOnlyList<VariantGroup> nonSpaceGroups = VariantGroupMerger.Merge(new[] { nonSpaceTrack });
        IReadOnlyList<VariantGroup> bracketGroups = VariantGroupMerger.Merge(new[] { bracketTrack });
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100 ms, took {sw.ElapsedMilliseconds} ms");
        Assert.NotNull(strippedSpace);
        Assert.NotNull(strippedNonSpace);
        Assert.NotNull(strippedBrackets);
        Assert.Single(spaceGroups);
        Assert.Single(nonSpaceGroups);
        Assert.Single(bracketGroups);
    }

    [Fact]
    public async Task LibraryIndexer_ThrowingUpsertTracksAsync_CountsUpsertedPlusFailedEqualsScannedWithoutQuadraticRetries() {
        byte[] minimalFlac = BuildMinimalFlacHeader(48000, 2, 24);
        List<MediaSourceDescriptor> descriptors = new();
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        for (int i = 0; i < 10; i++) {
            string uri = $"/storage/music/fail_{i}.flac";
            descriptors.Add(new MediaSourceDescriptor(uri, $"fail_{i}.flac", minimalFlac.Length, 12345L, "audio/flac"));
            files[uri] = minimalFlac;
        }

        FakeMusicSourceProvider source = new(descriptors);
        InMemoryMediaFileSystem fs = new(files);
        ThrowingUpsertLibraryIndexStore store = new();

        LibraryIndexer indexer = new(source, fs, store, batchSize: 3);
        LibraryIndexSummary summary = await indexer.IndexAsync("/storage/music");

        Assert.Equal(10, summary.ScannedCount);
        Assert.Equal(summary.ScannedCount, summary.UpsertedCount + summary.FailedCount);
        Assert.Equal(0, summary.UpsertedCount);
        Assert.Equal(10, summary.FailedCount);
        Assert.True(store.MaxBatchSizeSeen <= 3, $"Batch grew unexpectedly to {store.MaxBatchSizeSeen}");
        Assert.True(store.UpsertCallCount <= 14, $"Too many upsert retries ({store.UpsertCallCount})");
    }

    [Fact]
    public void PlaybackQueueManager_DuplicateTracksRemoveAtAndDoubleShuffle_PreservesExactOrder() {
        LibraryTrackRecord t1 = MakeTrack("file:///dup1.flac", "One");
        LibraryTrackRecord t2 = MakeTrack("file:///dup2.flac", "Two");

        PlaybackQueueManager queue = new();
        queue.SetQueue(new[] { t1, t2, t1 }, startIndex: 0);

        Assert.True(queue.RemoveAt(2));
        Assert.Equal(new[] { t1, t2 }, queue.Items);

        Assert.True(queue.ToggleShuffle(seed: 17));
        Assert.False(queue.ToggleShuffle());

        Assert.Equal(new[] { t1, t2 }, queue.Items);
        Assert.Equal(0, queue.CurrentIndex);
        Assert.Same(t1, queue.CurrentTrack);
    }

    [Fact]
    public void SmartCleanEngine_FileUriExcludedFolderAndRootSlash_FiltersDeterministically() {
        LibraryTrackRecord excludedFileUri = MakeTrack("file:///music/ringtones/a.mp3", folderPath: null);
        LibraryTrackRecord siblingFolder = MakeTrack("file:///music/ringtones2/b.mp3", folderPath: null);

        SmartCleanRule ringtoneRule = new(
            ExcludedFolders: new HashSet<string> { "/music/ringtones" });
        SmartCleanReport ringtoneReport = SmartCleanEngine.Evaluate(
            new[] { excludedFileUri, siblingFolder },
            ringtoneRule);

        Assert.Single(ringtoneReport.KeptTracks);
        Assert.Equal(siblingFolder.Uri, ringtoneReport.KeptTracks[0].Uri);
        Assert.Contains(ringtoneReport.FilteredTracks, f =>
            f.Track.Uri == excludedFileUri.Uri && f.Reason == SmartCleanEngine.ReasonExcludedFolder);

        LibraryTrackRecord rootTrack = MakeTrack("file:///root.mp3", folderPath: "/");
        LibraryTrackRecord nestedTrack = MakeTrack("file:///music/nested.mp3", folderPath: "/music");
        SmartCleanRule rootRule = new(ExcludedFolders: new HashSet<string> { "/" });
        SmartCleanReport rootReport = SmartCleanEngine.Evaluate(
            new[] { rootTrack, nestedTrack },
            rootRule);

        Assert.Empty(rootReport.KeptTracks);
        Assert.Equal(2, rootReport.FilteredTracks.Count);
        Assert.All(rootReport.FilteredTracks, f => Assert.Equal(SmartCleanEngine.ReasonExcludedFolder, f.Reason));
    }

    [Fact]
    public async Task LibraryIndexer_And_SmartCleanEngine_FileUriRoot_ExcludesRootFolder() {
        const string rootUri = "file:///root.mp3";
        FakeMusicSourceProvider source = new(new[] {
            new MediaSourceDescriptor(rootUri, "root.mp3", 1024, 12345L, "audio/mpeg")
        });
        InMemoryMediaFileSystem fs = new(new Dictionary<string, byte[]>(StringComparer.Ordinal));
        InMemoryLibraryIndexStore store = new();

        LibraryIndexer indexer = new(source, fs, store);
        LibraryIndexSummary summary = await indexer.IndexAsync("file:///");

        Assert.Equal(1, summary.ScannedCount);
        Assert.Equal(1, summary.UpsertedCount);

        IReadOnlyList<LibraryTrackRecord> indexed = await store.QueryTracksAsync();
        Assert.Single(indexed);
        Assert.Equal("/", indexed[0].FolderPath);

        SmartCleanRule rootRule = new(ExcludedFolders: new HashSet<string> { "/" });
        SmartCleanReport report = SmartCleanEngine.Evaluate(indexed, rootRule);

        Assert.Empty(report.KeptTracks);
        Assert.Single(report.FilteredTracks);
        Assert.Equal(rootUri, report.FilteredTracks[0].Track.Uri);
        Assert.Equal(SmartCleanEngine.ReasonExcludedFolder, report.FilteredTracks[0].Reason);
    }

    static byte[] BuildMinimalFlacHeader(int sampleRate, int channels, int bitsPerSample) {
        byte[] data = new byte[4 + 4 + 34];
        data[0] = (byte)'f';
        data[1] = (byte)'L';
        data[2] = (byte)'a';
        data[3] = (byte)'C';
        data[4] = 0x80; // STREAMINFO & isLast
        data[7] = 34;

        int off = 8;
        data[off + 10] = (byte)((sampleRate >> 12) & 0xFF);
        data[off + 11] = (byte)((sampleRate >> 4) & 0xFF);
        data[off + 12] = (byte)(((sampleRate & 0x0F) << 4) | (((channels - 1) & 0x07) << 1) | (((bitsPerSample - 1) >> 4) & 0x01));
        data[off + 13] = (byte)(((bitsPerSample - 1) & 0x0F) << 4);
        return data;
    }
}
