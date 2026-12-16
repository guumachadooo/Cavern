#nullable enable

using Cavernize.Logic.State;

namespace Cavernize.Logic.Tests;

public sealed class AppStateStoreTests {
    [Fact]
    public async Task DispatchAsync_100ConcurrentUpdates_ProducesMonotonicEpochsAndFinalCount100() {
        await using AppStateStore store = new();

        Task<StateEpoch>[] tasks = Enumerable.Range(0, 100)
            .Select(_ => store.DispatchAsync(s => s with {
                Library = s.Library with { TotalTracks = s.Library.TotalTracks + 1 }
            }))
            .ToArray();

        StateEpoch[] epochs = await Task.WhenAll(tasks);

        Assert.Equal(100, epochs.Length);
        Assert.Equal(Enumerable.Range(1, 100).Select(i => (long)i), epochs.Select(e => e.Value).OrderBy(v => v));
        Assert.Equal(100L, store.Current.Epoch.Value);
        Assert.Equal(100, store.Current.Library.TotalTracks);
    }

    [Fact]
    public async Task Subscribe_DeduplicatesUnrelatedSlices_RespectsEmitCurrentAndDispose() {
        await using AppStateStore store = new();

        List<(PlaybackStateSlice Slice, long Epoch)> immediateEvents = new();
        using IDisposable immediateSub = store.Subscribe(
            s => s.Playback,
            (slice, epoch) => immediateEvents.Add((slice, epoch.Value)),
            emitCurrent: true);

        Assert.Single(immediateEvents);
        Assert.Equal(0L, immediateEvents[0].Epoch);

        List<(PlaybackStateSlice Slice, long Epoch)> deferredEvents = new();
        IDisposable deferredSub = store.Subscribe(
            s => s.Playback,
            (slice, epoch) => deferredEvents.Add((slice, epoch.Value)),
            emitCurrent: false);

        Assert.Empty(deferredEvents);

        // Mutate unrelated Settings slice — Playback subscribers must NOT fire
        await store.DispatchAsync(s => s with {
            Settings = s.Settings with { ProMode = true }
        });

        Assert.Single(immediateEvents);
        Assert.Empty(deferredEvents);

        // Mutate Playback slice — both subscribers fire once
        await store.DispatchAsync(s => s with {
            Playback = s.Playback with { IsPlaying = true, ActiveTrackTitle = "Atmos Demo" }
        });

        Assert.Equal(2, immediateEvents.Count);
        Assert.Single(deferredEvents);
        Assert.True(deferredEvents[0].Slice.IsPlaying);
        Assert.Equal(2L, deferredEvents[0].Epoch);

        // Dispose deferredSub and verify no more callbacks arrive
        deferredSub.Dispose();
        await store.DispatchAsync(s => s with {
            Playback = s.Playback with { PositionSeconds = 42.5 }
        });

        Assert.Single(deferredEvents);
        Assert.Equal(3, immediateEvents.Count);
    }

    [Fact]
    public async Task DispatchAsync_SupportsAllSevenSlices() {
        await using AppStateStore store = new();

        await store.DispatchAsync(s => s with {
            Playback = s.Playback with { IsPlaying = true, SampleRate = 96000, HasActiveSession = true },
            Queue = s.Queue with { TrackUris = new[] { "file:///a.flac" }, ActiveIndex = 0, ShuffleEnabled = true, RepeatMode = 1 },
            Library = s.Library with { TotalTracks = 25, VariantGroupsCount = 10, IsIndexing = true, IndexProgress = 0.5 },
            SpatialDsp = s.SpatialDsp with { HeadphoneVirtualizer = true, ActiveSofaProfileId = "sadie_d1_dfc", Generation = 7 },
            Neural = s.Neural with { ExecutionProvider = "QNN", IsSessionActive = true, ActiveModelId = "demucs", EstimatedPeakPssMb = 820.5 },
            Export = s.Export with { IsExporting = true, Progress = 0.75, ActiveJobId = "job-1", OutputPath = "/tmp/out.mka" },
            Settings = s.Settings with { LanguageCode = "pt-BR", ProMode = true, Force24Bit = true, GainDb = -3.0f }
        });

        AppStateSnapshot snap = store.Current;
        Assert.Equal(1L, snap.Epoch.Value);
        Assert.True(snap.Playback.IsPlaying);
        Assert.Equal(96000, snap.Playback.SampleRate);
        Assert.Single(snap.Queue.TrackUris);
        Assert.True(snap.Queue.ShuffleEnabled);
        Assert.Equal(25, snap.Library.TotalTracks);
        Assert.Equal("sadie_d1_dfc", snap.SpatialDsp.ActiveSofaProfileId);
        Assert.Equal("QNN", snap.Neural.ExecutionProvider);
        Assert.True(snap.Export.IsExporting);
        Assert.Equal("pt-BR", snap.Settings.LanguageCode);
    }

    [Fact]
    public async Task ObserveAsync_StreamsAndCancelsCleanly_AndDisposeAsyncRejectsFurtherDispatch() {
        AppStateStore store = new();
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        TaskCompletionSource<bool> initialReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> observedCounts = new();

        Task observerTask = Task.Run(async () => {
            try {
                await foreach ((int value, StateEpoch _) in store.ObserveAsync(s => s.Library.TotalTracks, cts.Token)) {
                    observedCounts.Add(value);
                    if (observedCounts.Count == 1) {
                        initialReceived.TrySetResult(true);
                    }
                    if (observedCounts.Count >= 3) {
                        cts.Cancel();
                    }
                }
            } catch (OperationCanceledException) {
                // Expected on cancellation
            }
        });

        await initialReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await store.DispatchAsync(s => s with { Library = s.Library with { TotalTracks = 1 } });
        await store.DispatchAsync(s => s with { Library = s.Library with { TotalTracks = 2 } });
        await observerTask;

        Assert.Equal(new[] { 0, 1, 2 }, observedCounts);

        await store.DisposeAsync();
        await store.DisposeAsync(); // Idempotent dispose

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            store.DispatchAsync(s => s));
    }

    [Fact]
    public async Task Subscribe_ThrowingOnEmitCurrent_RemovesLeakedSubscriptionAndKeepsStoreHealthy() {
        await using AppStateStore store = new();
        int throwingCalls = 0;

        Assert.Throws<InvalidOperationException>(() =>
            store.Subscribe(
                s => s.Library.TotalTracks,
                (_, _) => {
                    throwingCalls++;
                    throw new InvalidOperationException("Initial subscriber failure");
                },
                emitCurrent: true));

        Assert.Equal(1, throwingCalls);

        List<int> healthyEvents = new();
        using IDisposable healthySub = store.Subscribe(
            s => s.Library.TotalTracks,
            (count, _) => healthyEvents.Add(count),
            emitCurrent: false);

        StateEpoch epoch = await store.DispatchAsync(s => s with {
            Library = s.Library with { TotalTracks = 7 }
        });

        Assert.Equal(1L, epoch.Value);
        Assert.Equal(1, throwingCalls);
        Assert.Equal(new[] { 7 }, healthyEvents);
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentCalls_AllAwaitFullReaderDrainWithoutHangingOrThrowing() {
        AppStateStore store = new();
        using ManualResetEventSlim reducerStarted = new(false);
        using ManualResetEventSlim allowReducerExit = new(false);

        Task<StateEpoch> inFlightDispatch = store.DispatchAsync(s => {
            reducerStarted.Set();
            allowReducerExit.Wait(TimeSpan.FromSeconds(5));
            return s with { Library = s.Library with { TotalTracks = 1 } };
        });

        try {
            Assert.True(reducerStarted.Wait(TimeSpan.FromSeconds(5)));

            Task dispose1 = store.DisposeAsync().AsTask();
            Task dispose2 = store.DisposeAsync().AsTask();

            Assert.False(dispose1.IsCompleted);
            Assert.False(dispose2.IsCompleted);

            allowReducerExit.Set();

            await Task.WhenAll(dispose1, dispose2).WaitAsync(TimeSpan.FromSeconds(5));
            StateEpoch committed = await inFlightDispatch.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1L, committed.Value);
            Assert.Equal(1, store.Current.Library.TotalTracks);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => store.DispatchAsync(s => s));
        } finally {
            allowReducerExit.Set();
        }
    }
}
