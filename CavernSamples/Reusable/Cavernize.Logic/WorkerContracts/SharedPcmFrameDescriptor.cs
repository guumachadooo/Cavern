#nullable enable

namespace Cavernize.Logic.WorkerContracts;

/// <summary>
/// Metadata descriptor for a zero-copy shared-memory PCM frame buffer exchanged with the <c>:worker</c> process.
/// </summary>
public readonly record struct SharedPcmFrameDescriptor(
    string RegionName,
    int SampleRate,
    int Channels,
    int Frames,
    int BytesPerSample,
    long OffsetBytes,
    long ByteLength) {
    /// <summary>
    /// Validates descriptor geometry, sample format, and 64-bit byte-length bounds.
    /// </summary>
    public void Validate() {
        if (string.IsNullOrWhiteSpace(RegionName)) {
            throw new ArgumentException("Shared PCM region name cannot be null or whitespace.", nameof(RegionName));
        }

        if (SampleRate <= 0) {
            throw new ArgumentOutOfRangeException(nameof(SampleRate), SampleRate, "SampleRate must be positive.");
        }

        if (Channels <= 0) {
            throw new ArgumentOutOfRangeException(nameof(Channels), Channels, "Channels must be positive.");
        }

        if (Frames <= 0) {
            throw new ArgumentOutOfRangeException(nameof(Frames), Frames, "Frames must be positive.");
        }

        if (BytesPerSample != 2 && BytesPerSample != 4) {
            throw new ArgumentOutOfRangeException(
                nameof(BytesPerSample),
                BytesPerSample,
                "BytesPerSample must be 2 (16-bit PCM) or 4 (32-bit PCM/float).");
        }

        if (OffsetBytes < 0) {
            throw new ArgumentOutOfRangeException(nameof(OffsetBytes), OffsetBytes, "OffsetBytes cannot be negative.");
        }

        if (ByteLength <= 0) {
            throw new ArgumentOutOfRangeException(nameof(ByteLength), ByteLength, "ByteLength must be positive.");
        }

        try {
            checked {
                _ = OffsetBytes + ByteLength;
            }
        } catch (OverflowException ex) {
            throw new ArgumentOutOfRangeException(
                nameof(OffsetBytes),
                OffsetBytes,
                $"Shared PCM OffsetBytes ({OffsetBytes}) + ByteLength ({ByteLength}) overflows Int64: {ex.Message}");
        }

        long requiredBytes;
        try {
            requiredBytes = checked((long)Frames * Channels * BytesPerSample);
        } catch (OverflowException ex) {
            throw new ArgumentOutOfRangeException(nameof(Frames), Frames, $"PCM frame byte size overflows Int64: {ex.Message}");
        }

        if (requiredBytes > ByteLength) {
            throw new ArgumentOutOfRangeException(
                nameof(ByteLength),
                ByteLength,
                $"Shared PCM ByteLength ({ByteLength}) is smaller than required payload size ({requiredBytes} bytes).");
        }
    }
}
