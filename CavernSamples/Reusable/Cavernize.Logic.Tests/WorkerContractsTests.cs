#nullable enable

using Cavernize.Logic.WorkerContracts;

namespace Cavernize.Logic.Tests;

public sealed class WorkerContractsTests {
    sealed class FakeMemoryProbe(double processPssMb, double availableSystemRamMb = 4096.0) : ILiveMemoryProbe {
        public MemoryProbeReading CaptureReading() => new(processPssMb, availableSystemRamMb, "fake-probe");
    }

    sealed class NullMemoryProbe : ILiveMemoryProbe {
        public MemoryProbeReading CaptureReading() => null!;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1024)]
    [InlineData(65535)]
    public void ValidateControlPayloadSize_Under64KiB_Passes(int sizeBytes) {
        WorkerJobRequest.ValidateControlPayloadSize(sizeBytes);
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(131072)]
    public void ValidateControlPayloadSize_AtOrAbove64KiB_ThrowsInvalidOperationException(int sizeBytes) {
        Assert.Throws<InvalidOperationException>(() => WorkerJobRequest.ValidateControlPayloadSize(sizeBytes));
    }

    [Fact]
    public void ValidateControlPayloadSize_Negative_ThrowsArgumentOutOfRangeException() {
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerJobRequest.ValidateControlPayloadSize(-1));
    }

    [Theory]
    [InlineData(48000, 2, 1024, 2, 0L, 4096L)]
    [InlineData(96000, 6, 512, 4, 128L, 12288L)]
    public void SharedPcmFrameDescriptor_ValidBounds_Passes(
        int sampleRate,
        int channels,
        int frames,
        int bytesPerSample,
        long offsetBytes,
        long byteLength) {
        SharedPcmFrameDescriptor descriptor = new(
            "cavern-pcm-ring",
            sampleRate,
            channels,
            frames,
            bytesPerSample,
            offsetBytes,
            byteLength);

        descriptor.Validate();
    }

    [Theory]
    [InlineData(" ", 48000, 2, 1024, 4, 0L, 8192L)]
    [InlineData("pcm", 0, 2, 1024, 4, 0L, 8192L)]
    [InlineData("pcm", -48000, 2, 1024, 4, 0L, 8192L)]
    [InlineData("pcm", 48000, 0, 1024, 4, 0L, 8192L)]
    [InlineData("pcm", 48000, 2, 0, 4, 0L, 8192L)]
    [InlineData("pcm", 48000, 2, 1024, 3, 0L, 8192L)]
    [InlineData("pcm", 48000, 2, 1024, 4, -1L, 8192L)]
    [InlineData("pcm", 48000, 2, 1024, 4, 0L, 8191L)]
    [InlineData("pcm", 48000, int.MaxValue, int.MaxValue, 4, 0L, long.MaxValue)]
    public void SharedPcmFrameDescriptor_InvalidBoundsOrOverflow_Throws(
        string regionName,
        int sampleRate,
        int channels,
        int frames,
        int bytesPerSample,
        long offsetBytes,
        long byteLength) {
        SharedPcmFrameDescriptor descriptor = new(
            regionName,
            sampleRate,
            channels,
            frames,
            bytesPerSample,
            offsetBytes,
            byteLength);

        Assert.ThrowsAny<ArgumentException>(() => descriptor.Validate());
    }

    [Theory]
    [InlineData(WorkerMemoryGate.PreCreateSession)]
    [InlineData(WorkerMemoryGate.PostExecutionProviderInit)]
    [InlineData(WorkerMemoryGate.PreCpuFallbackEscalation)]
    public void WorkerMemoryBudgetGuard_EnforcesMinCapAndAllThreeGates(WorkerMemoryGate gate) {
        // Governor cap above hard ceiling (2600 MiB) is clamped to 2600 MiB
        WorkerMemoryBudgetGuard clampedGuard = new(new FakeMemoryProbe(2400.0), governorCapMb: 3500.0);
        Assert.Equal(2600.0, clampedGuard.EffectiveCapMb);

        MemoryGateDecision allowedHard = clampedGuard.EvaluateGate(gate, estimatedAdditionalMb: 200.0);
        Assert.True(allowedHard.Allowed);
        Assert.Equal(2600.0, allowedHard.ProjectedPssMb);

        MemoryGateDecision deniedHard = clampedGuard.EvaluateGate(gate, estimatedAdditionalMb: 201.0);
        Assert.False(deniedHard.Allowed);
        Assert.Equal(2600.0, deniedHard.EffectiveCapMb);

        // Governor cap below 2600 MiB becomes the effective ceiling
        WorkerMemoryBudgetGuard lowerGuard = new(new FakeMemoryProbe(1500.0), governorCapMb: 1800.0);
        Assert.Equal(1800.0, lowerGuard.EffectiveCapMb);
        Assert.True(lowerGuard.EvaluateGate(gate, estimatedAdditionalMb: 250.0).Allowed);
        Assert.False(lowerGuard.EvaluateGate(gate, estimatedAdditionalMb: 350.0).Allowed);
    }

    [Fact]
    public void WorkerMemoryBudgetGuard_InvalidProbeReading_Denies() {
        WorkerMemoryBudgetGuard nanGuard = new(new FakeMemoryProbe(double.NaN));
        MemoryGateDecision decision = nanGuard.EvaluateGate(WorkerMemoryGate.PreCreateSession, 100.0);
        Assert.False(decision.Allowed);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1.0)]
    public void WorkerMemoryBudgetGuard_InvalidProcessPssMb_FailsClosed(double invalidPssMb) {
        WorkerMemoryBudgetGuard guard = new(new FakeMemoryProbe(invalidPssMb));
        MemoryGateDecision decision = guard.EvaluateGate(WorkerMemoryGate.PreCreateSession, estimatedAdditionalMb: 100.0);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void WorkerMemoryBudgetGuard_NullProbeReading_FailsClosed() {
        WorkerMemoryBudgetGuard guard = new(new NullMemoryProbe());
        MemoryGateDecision decision = guard.EvaluateGate(WorkerMemoryGate.PreCreateSession, estimatedAdditionalMb: 100.0);
        Assert.False(decision.Allowed);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1.0)]
    public void WorkerMemoryBudgetGuard_InvalidEstimatedAdditionalMb_FailsClosed(double invalidAdditionalMb) {
        WorkerMemoryBudgetGuard guard = new(new FakeMemoryProbe(500.0));
        MemoryGateDecision decision = guard.EvaluateGate(WorkerMemoryGate.PreCreateSession, invalidAdditionalMb);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void SharedPcmFrameDescriptor_NegativeOffsetOrInt64OffsetPlusLengthOverflow_Throws() {
        SharedPcmFrameDescriptor negativeOffset = new(
            "cavern-pcm-ring",
            48000,
            2,
            512,
            4,
            OffsetBytes: -1L,
            ByteLength: 4096L);
        Assert.ThrowsAny<ArgumentException>(() => negativeOffset.Validate());

        SharedPcmFrameDescriptor offsetLengthOverflow = new(
            "cavern-pcm-ring",
            48000,
            2,
            512,
            4,
            OffsetBytes: long.MaxValue,
            ByteLength: 4096L);
        Assert.ThrowsAny<ArgumentException>(() => offsetLengthOverflow.Validate());
    }
}
