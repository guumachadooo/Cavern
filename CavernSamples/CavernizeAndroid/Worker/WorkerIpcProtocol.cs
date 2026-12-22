#nullable enable

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

using Android.OS;

using Cavernize.Logic.WorkerContracts;

using Microsoft.Win32.SafeHandles;

using IOPath = System.IO.Path;

namespace CavernizeAndroid.Worker;

/// <summary>
/// Binder <see cref="Messenger"/> + <see cref="ParcelFileDescriptor"/> + <see cref="Android.OS.SharedMemory"/>
/// IPC protocol shared between <c>:main</c> (<see cref="WorkerJobCoordinator"/>) and
/// <c>:worker</c> (<see cref="CavernizeWorkerService"/>). Control payloads are strictly validated
/// to stay below <see cref="WorkerJobRequest.MaxControlMessageBytes"/> (64 KiB).
/// </summary>
public static class WorkerIpcProtocol {
    public const int MsgExecuteJob = 1001;
    public const int MsgCancelJob = 1002;
    public const int MsgJobProgress = 1003;
    public const int MsgJobResult = 1004;
    public const int MsgWorkerHealth = 1005;
    public const int MsgWorkerLog = 1006;

    public const string KeyPayloadJson = "payload_json";
    public const string KeyJobId = "job_id";
    public const string KeyInputFd = "input_pfd";
    public const string KeyOutputFd = "output_pfd";
    public const string KeySharedPcm = "shared_pcm";
    public const string KeySharedPcmMetaJson = "shared_pcm_meta_json";
    public const string KeyHealthJson = "health_json";
    public const string KeyLogLine = "log_line";

    static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Serializes a control-plane message to UTF-8 JSON and enforces the &lt; 64 KiB Binder limit.</summary>
    public static string SerializeControlPayload<T>(T payload) {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        int utf8Bytes = Encoding.UTF8.GetByteCount(json);
        WorkerJobRequest.ValidateControlPayloadSize(utf8Bytes);
        return json;
    }

    /// <summary>Validates UTF-8 byte count (&lt; 64 KiB) and deserializes a control-plane JSON payload.</summary>
    public static T DeserializeControlPayload<T>(string json) {
        if (string.IsNullOrWhiteSpace(json)) {
            throw new InvalidOperationException($"Missing worker IPC control payload for {typeof(T).Name}.");
        }
        int utf8Bytes = Encoding.UTF8.GetByteCount(json);
        WorkerJobRequest.ValidateControlPayloadSize(utf8Bytes);
        T? parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
        if (parsed is null) {
            throw new InvalidOperationException($"Invalid worker IPC control payload for {typeof(T).Name}.");
        }
        return parsed;
    }

    /// <summary>Validates <paramref name="text"/> stays strictly below the 64 KiB Binder control limit.</summary>
    public static void ValidateControlTextSize(string text) {
        int utf8Bytes = string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);
        WorkerJobRequest.ValidateControlPayloadSize(utf8Bytes);
    }

    /// <summary>Builds a <see cref="MsgExecuteJob"/> Binder message with optional FD / shared-PCM attachments.</summary>
    public static Message BuildExecuteJobMessage(
        WorkerJobRequest request,
        Messenger? replyTo = null,
        ParcelFileDescriptor? inputFd = null,
        ParcelFileDescriptor? outputFd = null,
        Bundle? extraSharedMemoryBundle = null) {
        ArgumentNullException.ThrowIfNull(request);
        Bundle data = new();
        if (extraSharedMemoryBundle != null) {
            if (OperatingSystem.IsAndroidVersionAtLeast(27)) {
                Android.OS.SharedMemory? extraShm = GetParcelableCompat<Android.OS.SharedMemory>(extraSharedMemoryBundle, KeySharedPcm);
                if (extraShm != null) {
                    data.PutParcelable(KeySharedPcm, extraShm);
                }
            }
            string? extraMetaJson = extraSharedMemoryBundle.GetString(KeySharedPcmMetaJson);
            if (!string.IsNullOrEmpty(extraMetaJson)) {
                data.PutString(KeySharedPcmMetaJson, extraMetaJson);
            }
            ParcelFileDescriptor? extraInFd = GetParcelableCompat<ParcelFileDescriptor>(extraSharedMemoryBundle, KeyInputFd);
            if (extraInFd != null) {
                data.PutParcelable(KeyInputFd, extraInFd);
            }
            ParcelFileDescriptor? extraOutFd = GetParcelableCompat<ParcelFileDescriptor>(extraSharedMemoryBundle, KeyOutputFd);
            if (extraOutFd != null) {
                data.PutParcelable(KeyOutputFd, extraOutFd);
            }
        }

        string payloadJson = JsonSerializer.Serialize(request, JsonOptions);
        data.PutString(KeyJobId, request.JobId);
        data.PutString(KeyPayloadJson, payloadJson);
        if (inputFd != null) {
            data.PutParcelable(KeyInputFd, inputFd);
        }
        if (outputFd != null) {
            data.PutParcelable(KeyOutputFd, outputFd);
        }

        int totalControlBytes = checked(
            Encoding.UTF8.GetByteCount(KeyJobId) +
            Encoding.UTF8.GetByteCount(request.JobId ?? string.Empty) +
            Encoding.UTF8.GetByteCount(KeyPayloadJson) +
            Encoding.UTF8.GetByteCount(payloadJson));
        string? sharedMetaJson = data.GetString(KeySharedPcmMetaJson);
        if (!string.IsNullOrEmpty(sharedMetaJson)) {
            totalControlBytes = checked(
                totalControlBytes +
                Encoding.UTF8.GetByteCount(KeySharedPcmMetaJson) +
                Encoding.UTF8.GetByteCount(sharedMetaJson));
        }
        if (data.ContainsKey(KeyInputFd)) {
            totalControlBytes = checked(totalControlBytes + Encoding.UTF8.GetByteCount(KeyInputFd));
        }
        if (data.ContainsKey(KeyOutputFd)) {
            totalControlBytes = checked(totalControlBytes + Encoding.UTF8.GetByteCount(KeyOutputFd));
        }
        if (data.ContainsKey(KeySharedPcm)) {
            totalControlBytes = checked(totalControlBytes + Encoding.UTF8.GetByteCount(KeySharedPcm));
        }
        WorkerJobRequest.ValidateControlPayloadSize(totalControlBytes);
        return ObtainMessage(MsgExecuteJob, data, replyTo);
    }

    /// <summary>Builds a <see cref="MsgCancelJob"/> Binder message.</summary>
    public static Message BuildCancelJobMessage(string jobId, Messenger? replyTo = null) {
        if (string.IsNullOrWhiteSpace(jobId)) {
            throw new ArgumentException("JobId cannot be null or whitespace.", nameof(jobId));
        }
        WorkerJobRequest.ValidateControlPayloadSize(SumControlEntryBytes((KeyJobId, jobId)));
        Bundle data = new();
        data.PutString(KeyJobId, jobId);
        return ObtainMessage(MsgCancelJob, data, replyTo);
    }

    /// <summary>Builds a <see cref="MsgJobProgress"/> Binder message.</summary>
    public static Message BuildJobProgressMessage(WorkerJobProgress progress) {
        ArgumentNullException.ThrowIfNull(progress);
        string payloadJson = JsonSerializer.Serialize(progress, JsonOptions);
        WorkerJobRequest.ValidateControlPayloadSize(
            SumControlEntryBytes((KeyJobId, progress.JobId), (KeyPayloadJson, payloadJson)));
        Bundle data = new();
        data.PutString(KeyJobId, progress.JobId);
        data.PutString(KeyPayloadJson, payloadJson);
        return ObtainMessage(MsgJobProgress, data, replyTo: null);
    }

    /// <summary>Builds a <see cref="MsgJobResult"/> Binder message.</summary>
    public static Message BuildJobResultMessage(WorkerJobResult result) {
        ArgumentNullException.ThrowIfNull(result);
        string payloadJson = JsonSerializer.Serialize(result, JsonOptions);
        WorkerJobRequest.ValidateControlPayloadSize(
            SumControlEntryBytes((KeyJobId, result.JobId), (KeyPayloadJson, payloadJson)));
        Bundle data = new();
        data.PutString(KeyJobId, result.JobId);
        data.PutString(KeyPayloadJson, payloadJson);
        return ObtainMessage(MsgJobResult, data, replyTo: null);
    }

    /// <summary>Builds a <see cref="MsgWorkerHealth"/> Binder message.</summary>
    public static Message BuildWorkerHealthMessage(string? healthJson = null, Messenger? replyTo = null) {
        Bundle data = new();
        if (!string.IsNullOrEmpty(healthJson)) {
            WorkerJobRequest.ValidateControlPayloadSize(SumControlEntryBytes((KeyHealthJson, healthJson)));
            data.PutString(KeyHealthJson, healthJson);
        }
        return ObtainMessage(MsgWorkerHealth, data, replyTo);
    }

    /// <summary>Builds a <see cref="MsgWorkerLog"/> Binder message.</summary>
    public static Message BuildWorkerLogMessage(string logLine) {
        string safe = logLine ?? string.Empty;
        WorkerJobRequest.ValidateControlPayloadSize(SumControlEntryBytes((KeyLogLine, safe)));
        Bundle data = new();
        data.PutString(KeyLogLine, safe);
        return ObtainMessage(MsgWorkerLog, data, replyTo: null);
    }

    static int SumControlEntryBytes(params (string Key, string? Value)[] entries) {
        int total = 0;
        for (int i = 0; i < entries.Length; i++) {
            (string key, string? value) = entries[i];
            total = checked(total + Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value ?? string.Empty));
        }
        return total;
    }

    /// <summary>Reads a <see cref="WorkerJobRequest"/> and duplicates any attached FDs synchronously before <paramref name="msg"/> is recycled.</summary>
    public static WorkerJobRequest ReadExecuteJobRequest(
        Message msg,
        out ParcelFileDescriptor? duplicatedInputFd,
        out ParcelFileDescriptor? duplicatedOutputFd,
        out Bundle? clonedDataBundle) {
        ArgumentNullException.ThrowIfNull(msg);
        Bundle? data = msg.Data;
        if (data == null) {
            throw new InvalidOperationException("MsgExecuteJob missing Bundle data.");
        }

        duplicatedInputFd = null;
        duplicatedOutputFd = null;
        clonedDataBundle = null;
        ParcelFileDescriptor? rawIn = null;
        ParcelFileDescriptor? rawOut = null;
        try {
            rawIn = GetParcelableCompat<ParcelFileDescriptor>(data, KeyInputFd);
            rawOut = GetParcelableCompat<ParcelFileDescriptor>(data, KeyOutputFd);
            string? jobIdStr = data.GetString(KeyJobId);
            string? json = data.GetString(KeyPayloadJson);
            string? sharedMetaJson = data.GetString(KeySharedPcmMetaJson);
            int totalControlBytes = checked(
                Encoding.UTF8.GetByteCount(KeyPayloadJson) +
                Encoding.UTF8.GetByteCount(json ?? string.Empty));
            if (!string.IsNullOrEmpty(jobIdStr)) {
                totalControlBytes = checked(
                    totalControlBytes +
                    Encoding.UTF8.GetByteCount(KeyJobId) +
                    Encoding.UTF8.GetByteCount(jobIdStr));
            }
            if (!string.IsNullOrEmpty(sharedMetaJson)) {
                totalControlBytes = checked(
                    totalControlBytes +
                    Encoding.UTF8.GetByteCount(KeySharedPcmMetaJson) +
                    Encoding.UTF8.GetByteCount(sharedMetaJson));
            }
            WorkerJobRequest.ValidateControlPayloadSize(totalControlBytes);

            WorkerJobRequest request = DeserializeControlPayload<WorkerJobRequest>(json ?? string.Empty);

            duplicatedInputFd = rawIn != null ? rawIn.Dup() : null;
            duplicatedOutputFd = rawOut != null ? rawOut.Dup() : null;

            Bundle safeClone = new();
            if (OperatingSystem.IsAndroidVersionAtLeast(27)) {
                Android.OS.SharedMemory? shm = GetParcelableCompat<Android.OS.SharedMemory>(data, KeySharedPcm);
                if (shm != null) {
                    safeClone.PutParcelable(KeySharedPcm, shm);
                }
            }
            if (!string.IsNullOrEmpty(sharedMetaJson)) {
                safeClone.PutString(KeySharedPcmMetaJson, sharedMetaJson);
            }
            clonedDataBundle = safeClone;
            return request;
        } catch {
            CloseAndDisposeQuiet(duplicatedInputFd);
            CloseAndDisposeQuiet(duplicatedOutputFd);
            duplicatedInputFd = null;
            duplicatedOutputFd = null;
            CloseAndDisposeSharedMemoryQuiet(data);
            throw;
        } finally {
            CloseAndDisposeQuiet(rawIn);
            CloseAndDisposeQuiet(rawOut);
        }
    }

    /// <summary>Reads a <see cref="WorkerJobProgress"/> from an incoming <see cref="MsgJobProgress"/> message.</summary>
    public static WorkerJobProgress ReadJobProgress(Message msg) {
        ArgumentNullException.ThrowIfNull(msg);
        string? json = msg.Data?.GetString(KeyPayloadJson);
        return DeserializeControlPayload<WorkerJobProgress>(json ?? string.Empty);
    }

    /// <summary>Reads a <see cref="WorkerJobResult"/> from an incoming <see cref="MsgJobResult"/> message.</summary>
    public static WorkerJobResult ReadJobResult(Message msg) {
        ArgumentNullException.ThrowIfNull(msg);
        string? json = msg.Data?.GetString(KeyPayloadJson);
        return DeserializeControlPayload<WorkerJobResult>(json ?? string.Empty);
    }

    /// <summary>Opens a read-only <see cref="ParcelFileDescriptor"/> for an existing file path.</summary>
    public static ParcelFileDescriptor OpenReadOnlyFd(string filePath) {
        if (string.IsNullOrWhiteSpace(filePath)) {
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        }
        Java.IO.File file = new(filePath);
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly)
            ?? throw new IOException($"Failed to open read-only ParcelFileDescriptor for '{filePath}'.");
    }

    /// <summary>Opens a read-write truncated <see cref="ParcelFileDescriptor"/> for creating/overwriting an output file.</summary>
    public static ParcelFileDescriptor OpenWriteTruncateFd(string filePath) {
        if (string.IsNullOrWhiteSpace(filePath)) {
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        }
        string? parent = IOPath.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent)) {
            Directory.CreateDirectory(parent);
        }
        Java.IO.File file = new(filePath);
        return ParcelFileDescriptor.Open(file, ParcelFileMode.Create | ParcelFileMode.ReadWrite | ParcelFileMode.Truncate)
            ?? throw new IOException($"Failed to open writable ParcelFileDescriptor for '{filePath}'.");
    }

    /// <summary>Opens a managed read <see cref="FileStream"/> backed by a duplicated FD without closing <paramref name="pfd"/>.</summary>
    public static FileStream OpenDupReadStream(ParcelFileDescriptor pfd) {
        ArgumentNullException.ThrowIfNull(pfd);
        using ParcelFileDescriptor dup = pfd.Dup() ?? throw new IOException("Failed to duplicate input ParcelFileDescriptor.");
        SafeFileHandle handle = new((IntPtr)dup.DetachFd(), ownsHandle: true);
        return new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: false);
    }

    /// <summary>Opens a managed write <see cref="FileStream"/> backed by a duplicated FD without closing <paramref name="pfd"/>.</summary>
    public static FileStream OpenDupWriteStream(ParcelFileDescriptor pfd) {
        ArgumentNullException.ThrowIfNull(pfd);
        using ParcelFileDescriptor dup = pfd.Dup() ?? throw new IOException("Failed to duplicate output ParcelFileDescriptor.");
        SafeFileHandle handle = new((IntPtr)dup.DetachFd(), ownsHandle: true);
        return new FileStream(handle, FileAccess.Write, bufferSize: 65536, isAsync: false);
    }

    /// <summary>Copies the contents of <paramref name="sourceFd"/> to <paramref name="destinationFilePath"/>.</summary>
    public static void CopyFdToFile(ParcelFileDescriptor sourceFd, string destinationFilePath, CancellationToken token = default) {
        ArgumentNullException.ThrowIfNull(sourceFd);
        if (string.IsNullOrWhiteSpace(destinationFilePath)) {
            throw new ArgumentException("Destination path cannot be empty.", nameof(destinationFilePath));
        }
        string? dir = IOPath.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }
        using FileStream src = OpenDupReadStream(sourceFd);
        using FileStream dst = File.Create(destinationFilePath);
        byte[] buffer = new byte[65536];
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0) {
            token.ThrowIfCancellationRequested();
            dst.Write(buffer, 0, read);
        }
    }

    /// <summary>Copies <paramref name="sourceFilePath"/> into <paramref name="destinationFd"/>.</summary>
    public static void CopyFileToFd(string sourceFilePath, ParcelFileDescriptor destinationFd, CancellationToken token = default) {
        ArgumentNullException.ThrowIfNull(destinationFd);
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath)) {
            throw new FileNotFoundException("Source file not found for FD copy.", sourceFilePath);
        }
        using FileStream src = File.OpenRead(sourceFilePath);
        using FileStream dst = OpenDupWriteStream(destinationFd);
        byte[] buffer = new byte[65536];
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0) {
            token.ThrowIfCancellationRequested();
            dst.Write(buffer, 0, read);
        }
        dst.Flush();
    }

    /// <summary>
    /// Attaches a validated <see cref="SharedPcmFrameDescriptor"/> and <see cref="Android.OS.SharedMemory"/>
    /// float32/int16 PCM buffer to <paramref name="bundle"/> on Android 8.1+ (API 27+).
    /// </summary>
    public static bool TryAttachSharedPcmFloats(
        Bundle bundle,
        SharedPcmFrameDescriptor descriptor,
        ReadOnlySpan<float> interleavedSamples,
        out IDisposable? sharedMemoryHandle) {
        ArgumentNullException.ThrowIfNull(bundle);
        sharedMemoryHandle = null;
        if (!OperatingSystem.IsAndroidVersionAtLeast(27)) {
            return false;
        }
        descriptor.Validate();
        if (descriptor.BytesPerSample != 4) {
            throw new ArgumentException("TryAttachSharedPcmFloats requires BytesPerSample == 4.", nameof(descriptor));
        }
        Android.OS.SharedMemory shm = CreateSharedMemoryFromFloats(descriptor, interleavedSamples);
        try {
            string metaJson = SerializeControlPayload(descriptor);
            bundle.PutParcelable(KeySharedPcm, shm);
            bundle.PutString(KeySharedPcmMetaJson, metaJson);
            sharedMemoryHandle = new SharedMemoryClosingHandle(shm);
            return true;
        } catch {
            CloseAndDisposeQuiet(shm);
            throw;
        }
    }

    /// <summary>
    /// Extracts and validates a zero-copy shared-memory PCM float32 payload from <paramref name="bundle"/>
    /// on Android 8.1+ (API 27+), unmapping and closing the <see cref="Android.OS.SharedMemory"/> cleanly.
    /// </summary>
    public static bool TryReadSharedPcmFloats(
        Bundle? bundle,
        out SharedPcmFrameDescriptor descriptor,
        out float[] interleavedSamples) {
        descriptor = default;
        interleavedSamples = Array.Empty<float>();
        if (bundle == null || !OperatingSystem.IsAndroidVersionAtLeast(27)) {
            return false;
        }
        string? metaJson = bundle.GetString(KeySharedPcmMetaJson);
        if (string.IsNullOrWhiteSpace(metaJson)) {
            return false;
        }
        Android.OS.SharedMemory? shm = GetParcelableCompat<Android.OS.SharedMemory>(bundle, KeySharedPcm);
        if (shm == null) {
            return false;
        }
        try {
            descriptor = DeserializeControlPayload<SharedPcmFrameDescriptor>(metaJson);
            descriptor.Validate();
            interleavedSamples = ReadSharedMemoryAsFloats(shm, descriptor);
            return true;
        } finally {
            try {
                bundle.Remove(KeySharedPcm);
            } catch {
                // Ignore
            }
            CloseAndDisposeQuiet(shm);
        }
    }

    /// <summary>Closes and disposes a <see cref="ParcelFileDescriptor"/> without throwing.</summary>
    public static void CloseAndDisposeQuiet(ParcelFileDescriptor? pfd) {
        if (pfd == null) {
            return;
        }
        try {
            pfd.Close();
        } catch {
            // Best-effort close
        }
        try {
            pfd.Dispose();
        } catch {
            // Best-effort dispose
        }
    }

    /// <summary>Closes and disposes any attached <see cref="KeySharedPcm"/> inside <paramref name="bundle"/> without throwing.</summary>
    public static void CloseAndDisposeSharedMemoryQuiet(Bundle? bundle) {
        if (bundle == null || !OperatingSystem.IsAndroidVersionAtLeast(27)) {
            return;
        }
        try {
            Android.OS.SharedMemory? shm = GetParcelableCompat<Android.OS.SharedMemory>(bundle, KeySharedPcm);
            if (shm != null) {
                bundle.Remove(KeySharedPcm);
                CloseAndDisposeQuiet(shm);
            }
        } catch {
            // Best-effort cleanup
        }
    }

    [SupportedOSPlatform("android27.0")]
    static void CloseAndDisposeQuiet(Android.OS.SharedMemory? shm) {
        if (shm == null) {
            return;
        }
        try {
            shm.Close();
        } catch {
            // Best-effort close
        }
        try {
            shm.Dispose();
        } catch {
            // Best-effort dispose
        }
    }

    [SupportedOSPlatform("android27.0")]
    sealed class SharedMemoryClosingHandle : IDisposable {
        Android.OS.SharedMemory? shm;

        public SharedMemoryClosingHandle(Android.OS.SharedMemory shm) {
            this.shm = shm;
        }

        public void Dispose() {
            Android.OS.SharedMemory? target = Interlocked.Exchange(ref shm, null);
            if (target != null) {
                CloseAndDisposeQuiet(target);
            }
        }
    }

    /// <summary>
    /// Creates an <see cref="Android.OS.SharedMemory"/> region sized for <paramref name="descriptor"/>,
    /// writes <paramref name="interleavedSamples"/>, and unmaps the writer view cleanly.
    /// </summary>
    [SupportedOSPlatform("android27.0")]
    public static Android.OS.SharedMemory CreateSharedMemoryFromFloats(
        SharedPcmFrameDescriptor descriptor,
        ReadOnlySpan<float> interleavedSamples) {
        descriptor.Validate();
        long totalBytes = checked(descriptor.OffsetBytes + descriptor.ByteLength);
        if (totalBytes > int.MaxValue) {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "SharedMemory size exceeds 2 GiB Android int limit.");
        }
        int requiredFloats = checked(descriptor.Frames * descriptor.Channels);
        if (interleavedSamples.Length < requiredFloats) {
            throw new ArgumentException("Interleaved PCM span is shorter than descriptor frame/channel count.", nameof(interleavedSamples));
        }

        byte[] rawBytes = new byte[checked((int)descriptor.ByteLength)];
        MemoryMarshal.AsBytes(interleavedSamples[..requiredFloats]).CopyTo(rawBytes);

        Android.OS.SharedMemory shm = Android.OS.SharedMemory.Create(descriptor.RegionName, (int)totalBytes);
        Java.Nio.ByteBuffer? buffer = null;
        try {
            buffer = shm.MapReadWrite();
            buffer.Position((int)descriptor.OffsetBytes);
            buffer.Put(rawBytes, 0, rawBytes.Length);
            return shm;
        } catch {
            shm.Close();
            shm.Dispose();
            throw;
        } finally {
            if (buffer != null) {
                Android.OS.SharedMemory.Unmap(buffer);
            }
        }
    }

    /// <summary>
    /// Validates <paramref name="descriptor"/> against <paramref name="shm"/> bounds, maps read-only,
    /// copies PCM samples (32-bit float or 16-bit PCM normalized to float32), and unmaps cleanly.
    /// </summary>
    [SupportedOSPlatform("android27.0")]
    public static float[] ReadSharedMemoryAsFloats(
        Android.OS.SharedMemory shm,
        SharedPcmFrameDescriptor descriptor) {
        ArgumentNullException.ThrowIfNull(shm);
        descriptor.Validate();

        long requiredEnd = checked(descriptor.OffsetBytes + descriptor.ByteLength);
        if (requiredEnd > shm.Size) {
            throw new ArgumentOutOfRangeException(
                nameof(descriptor),
                $"SharedMemory size ({shm.Size} bytes) is smaller than descriptor range end ({requiredEnd} bytes).");
        }
        if (descriptor.OffsetBytes > int.MaxValue || descriptor.ByteLength > int.MaxValue) {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "SharedMemory offset/length exceeds 32-bit mapping limits.");
        }

        int byteLen = (int)descriptor.ByteLength;
        byte[] rawBytes = new byte[byteLen];
        Java.Nio.ByteBuffer? buffer = null;
        try {
            buffer = shm.MapReadOnly();
            buffer.Position((int)descriptor.OffsetBytes);
            buffer.Get(rawBytes, 0, byteLen);
        } finally {
            if (buffer != null) {
                Android.OS.SharedMemory.Unmap(buffer);
            }
        }

        int sampleCount = checked(descriptor.Frames * descriptor.Channels);
        float[] output = new float[sampleCount];
        if (descriptor.BytesPerSample == 4) {
            ReadOnlySpan<float> srcFloats = MemoryMarshal.Cast<byte, float>(rawBytes.AsSpan(0, checked(sampleCount * 4)));
            srcFloats.CopyTo(output);
        } else {
            ReadOnlySpan<short> srcPcm16 = MemoryMarshal.Cast<byte, short>(rawBytes.AsSpan(0, checked(sampleCount * 2)));
            const float invScale = 1.0f / 32768.0f;
            for (int i = 0; i < sampleCount; i++) {
                output[i] = srcPcm16[i] * invScale;
            }
        }
        return output;
    }

    static Message ObtainMessage(int what, Bundle data, Messenger? replyTo) {
        Message msg = Message.Obtain(null, what) ?? new Message { What = what };
        msg.Data = data;
        msg.ReplyTo = replyTo;
        return msg;
    }

    static T? GetParcelableCompat<T>(Bundle bundle, string key) where T : class, IParcelable {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
            Java.Lang.Class? clazz = Java.Lang.Class.FromType(typeof(T));
            return clazz != null ? bundle.GetParcelable(key, clazz) as T : null;
        }
#pragma warning disable CS0618, CA1422
        return bundle.GetParcelable(key) as T;
#pragma warning restore CS0618, CA1422
    }
}
