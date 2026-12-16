#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cavernize.Logic.Platform;

/// <summary>
/// A single FFmpeg command line argument as a key-value pair.
/// </summary>
public readonly struct FFmpegArgument(string key, string? value) {
    /// <summary>
    /// FFmpeg command line argument name.
    /// </summary>
    public readonly string key = key;

    /// <summary>
    /// Optional value passed for this argument.
    /// </summary>
    public readonly string? value = value;

    /// <summary>
    /// Appends this argument to a command line builder.
    /// </summary>
    public void ToString(StringBuilder builder) {
        builder.Append(key);
        builder.Append(' ');
        if (string.IsNullOrEmpty(value)) {
            return;
        }

        if (value.Contains(' ')) {
            builder.Append('"').Append(value.Replace("\"", "\\\"")).Append('"');
        } else {
            builder.Append(value);
        }
        builder.Append(' ');
    }
}

/// <summary>
/// Stream types in FFmpeg used for mapping and codec selection.
/// </summary>
public enum FFmpegStream {
    /// <summary>
    /// Video stream selection.
    /// </summary>
    Video = 'v',

    /// <summary>
    /// Audio stream selection.
    /// </summary>
    Audio = 'a',

    /// <summary>
    /// Subtitle stream selection.
    /// </summary>
    Subtitle = 's'
}

/// <summary>
/// Configures FFmpeg inputs, stream mappings, codecs, and metadata into a command line argument string.
/// </summary>
public sealed class FFmpegConfigurator {
    /// <summary>
    /// Path to the resulting output file.
    /// </summary>
    public string OutputFile { get; set; } = string.Empty;

    readonly List<FFmpegArgument> inputs = [];
    readonly List<FFmpegArgument> settings = [];
    int inputFiles;

    /// <summary>
    /// Adds a custom argument to the settings list.
    /// </summary>
    public void AddArgument(FFmpegArgument argument) => settings.Add(argument);

    /// <summary>
    /// Adds an input file along with any arguments that precede it.
    /// </summary>
    public void AddInputFile(string path, params FFmpegArgument[] arguments) {
        if (arguments.Length != 0) {
            inputs.AddRange(arguments);
        }
        inputs.Add(new FFmpegArgument("-i", path));
        inputFiles++;
    }

    /// <summary>
    /// Selects a substream category of an input file.
    /// </summary>
    public void AddMapping(int inputFile, FFmpegStream streamType) {
        CheckInputFile(inputFile);
        settings.Add(new FFmpegArgument("-map", $"{inputFile}:{(char)streamType}"));
    }

    /// <summary>
    /// Selects a specific substream index of an input file.
    /// </summary>
    public void AddMapping(int inputFile, FFmpegStream streamType, int streamIndex) {
        CheckInputFile(inputFile);
        settings.Add(new FFmpegArgument("-map", $"{inputFile}:{(char)streamType}:{streamIndex}"));
    }

    /// <summary>
    /// Selects all substreams of an input file of a given type if any exist.
    /// </summary>
    public void AddMappingIfExists(int inputFile, FFmpegStream streamType) {
        CheckInputFile(inputFile);
        settings.Add(new FFmpegArgument("-map", $"{inputFile}:{(char)streamType}?"));
    }

    /// <summary>
    /// Disables FFmpeg's internal channel mixer and channel map export so 8+ channels pass through.
    /// </summary>
    public void Allow8PlusChannels() => settings.Add(new FFmpegArgument("-mapping_family", "255"));

    /// <summary>
    /// Removes all mappings for a given stream type.
    /// </summary>
    public void RemoveMapping(FFmpegStream streamType) {
        for (int i = settings.Count - 1; i >= 0; i--) {
            if (settings[i].key == "-map" &&
                settings[i].value != null &&
                settings[i].value!.Contains((char)streamType)) {
                settings.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Sets the codec for the given stream type.
    /// </summary>
    public void SetCodec(FFmpegStream streamType, string codec) =>
        settings.Add(new FFmpegArgument("-c:" + (char)streamType, codec));

    /// <summary>
    /// Sets a metadata key-value pair for a specific output stream.
    /// </summary>
    public void SetMetadata(FFmpegStream streamType, int streamIndex, string key, string value) =>
        settings.Add(new FFmpegArgument($"-metadata:s:{(char)streamType}:{streamIndex}", $"{key}={value}"));

    /// <summary>
    /// Forces overwriting (<c>-y</c>) or skipping (<c>-n</c>) existing output files.
    /// </summary>
    public void SetOverwrite(bool overwrite) => settings.Add(new FFmpegArgument(overwrite ? "-y" : "-n", null));

    /// <summary>
    /// Builds the full FFmpeg command line argument string.
    /// </summary>
    public override string ToString() {
        if (string.IsNullOrEmpty(OutputFile)) {
            throw new InvalidOperationException("Output file must be set before converting to string.");
        }

        StringBuilder result = new();
        for (int i = 0, c = inputs.Count; i < c; i++) {
            inputs[i].ToString(result);
        }

        for (int i = 0, c = settings.Count; i < c; i++) {
            settings[i].ToString(result);
        }

        if (OutputFile.Contains(' ')) {
            result.Append('"').Append(OutputFile.Replace("\"", "\\\"")).Append('"');
        } else {
            result.Append(OutputFile);
        }
        return result.ToString();
    }

    void CheckInputFile(int index) {
        if (index < 0 || index >= inputFiles) {
            throw new ArgumentOutOfRangeException(nameof(index), "Input file index is out of range.");
        }
    }
}

/// <summary>
/// Platform-agnostic FFmpeg execution abstraction.
/// </summary>
public interface IFFmpegRunner {
    /// <summary>
    /// Whether FFmpeg was located and is ready to execute.
    /// </summary>
    bool Found { get; }

    /// <summary>
    /// Resolved path or command name of the FFmpeg executable.
    /// </summary>
    string Location { get; set; }

    /// <summary>
    /// Command line arguments of the most recent launch.
    /// </summary>
    string LastCommand { get; }

    /// <summary>
    /// Exit code of the most recent launch.
    /// </summary>
    int LastExitCode { get; }

    /// <summary>
    /// Captured standard output of the most recent launch.
    /// </summary>
    string LastOutput { get; }

    /// <summary>
    /// Captured standard error or exception details of the most recent launch.
    /// </summary>
    string LastError { get; }

    /// <summary>
    /// Synchronously launches FFmpeg with the given arguments.
    /// </summary>
    bool Launch(string arguments);

    /// <summary>
    /// Asynchronously launches FFmpeg with structured progress reporting and cancellation cleanup.
    /// </summary>
    Task<bool> LaunchAsync(
        string arguments,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null,
        double totalDurationSeconds = 0);
}

/// <summary>
/// Process-backed <see cref="IFFmpegRunner"/> supporting executable discovery, progress parsing, and process-tree teardown.
/// </summary>
public abstract class ProcessFFmpegRunner : IFFmpegRunner {
    static readonly Regex stderrTimeRegex = new(@"time=(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);
    const string lesserOutput = " -v error -stats";

    /// <summary>
    /// In console mode, reduce FFmpeg log verbosity.
    /// </summary>
    public static bool ConsoleMode { get; set; }

    /// <summary>
    /// Displayed status message when FFmpeg is found.
    /// </summary>
    public static string ReadyText { get; set; } = "Ready.";

    /// <summary>
    /// Displayed status message when FFmpeg is not found.
    /// </summary>
    public static string NotReadyText { get; set; } = "FFmpeg isn't found, codec limitations are applied.";

    /// <inheritdoc/>
    public bool Found { get; private set; }

    /// <inheritdoc/>
    public string Location {
        get => location;
        set {
            location = value ?? string.Empty;
            CheckFFmpeg();
        }
    }
    string location = string.Empty;

    /// <inheritdoc/>
    public string LastCommand { get; protected set; } = string.Empty;

    /// <inheritdoc/>
    public int LastExitCode { get; protected set; }

    /// <inheritdoc/>
    public string LastOutput { get; protected set; } = string.Empty;

    /// <inheritdoc/>
    public string LastError { get; protected set; } = string.Empty;

    /// <summary>
    /// Resolves an executable path via direct path probing, Windows <c>where</c> / POSIX <c>which</c>,
    /// and <c>PATH</c> directory scanning.
    /// </summary>
    public static string FindExecutable(string key) => GetPathOfProgram(key);

    static string GetPathOfProgram(string key) {
        if (string.IsNullOrWhiteSpace(key)) {
            return string.Empty;
        }
        string trimmed = key.Trim();
        try {
            if (File.Exists(trimmed)) {
                return Path.GetFullPath(trimmed);
            }
        } catch {
            // Fall through to PATH lookup
        }

        string locator = OperatingSystem.IsWindows() ? "where" : "which";
        try {
            using Process process = new() {
                StartInfo = new ProcessStartInfo {
                    FileName = locator,
                    Arguments = trimmed,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (process.Start()) {
                string? output = process.StandardOutput.ReadLine();
                if (!process.WaitForExit(3000)) {
                    TerminateProcessTree(process);
                    return string.Empty;
                }
                if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)) {
                    string candidate = output.Trim();
                    if (File.Exists(candidate)) {
                        return candidate;
                    }
                }
            }
        } catch {
            // Fall through to direct PATH scan when `where`/`which` is absent
        }

        try {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv)) {
                string[] dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
                bool hasExt = Path.HasExtension(trimmed);
                for (int i = 0; i < dirs.Length; i++) {
                    string dir = dirs[i].Trim();
                    if (string.IsNullOrEmpty(dir)) {
                        continue;
                    }
                    string candidate = Path.Combine(dir, trimmed);
                    if (File.Exists(candidate)) {
                        return candidate;
                    }
                    if (OperatingSystem.IsWindows() && !hasExt) {
                        string exeCandidate = candidate + ".exe";
                        if (File.Exists(exeCandidate)) {
                            return exeCandidate;
                        }
                    }
                }
            }
        } catch {
            // Best-effort PATH scan
        }
        return string.Empty;
    }

    /// <summary>
    /// Updates the host UI status message for FFmpeg availability.
    /// </summary>
    public abstract void UpdateStatusText(string text);

    /// <summary>
    /// Optional hook to customize the <see cref="ProcessStartInfo"/> before launching FFmpeg.
    /// </summary>
    protected virtual void ConfigureStartInfo(ProcessStartInfo startInfo) { }

    /// <summary>
    /// Optional hook invoked after each FFmpeg invocation completes or fails.
    /// </summary>
    protected virtual void OnCommandCompleted(string executable, string arguments, int exitCode, string stdout, string stderr) { }

    /// <summary>
    /// Checks whether the FFmpeg executable exists and notifies <see cref="UpdateStatusText"/>.
    /// </summary>
    public void CheckFFmpeg() {
        if (string.IsNullOrEmpty(location)) {
            location = GetPathOfProgram("ffmpeg");
        } else if (!File.Exists(location) &&
            location.IndexOf(Path.DirectorySeparatorChar) < 0 &&
            location.IndexOf(Path.AltDirectorySeparatorChar) < 0) {
            string resolved = GetPathOfProgram(location);
            if (!string.IsNullOrEmpty(resolved)) {
                location = resolved;
            }
        }
        Found = !string.IsNullOrEmpty(location) && File.Exists(location);
        UpdateStatusText(Found ? ReadyText : NotReadyText);
    }

    /// <inheritdoc/>
    public bool Launch(string arguments) {
        string safeArgs = arguments ?? string.Empty;
        string finalArgs = ConsoleMode ? safeArgs + lesserOutput : safeArgs;
        LastCommand = finalArgs;
        LastExitCode = -1;
        LastOutput = string.Empty;
        LastError = string.Empty;
        Console.WriteLine("Launching FFmpeg with the following arguments: " + finalArgs);

        if (string.IsNullOrEmpty(Location) || !File.Exists(Location)) {
            LastError = $"FFmpeg executable not found at '{Location}'.";
            OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
            return false;
        }

        ProcessStartInfo start = new() {
            Arguments = finalArgs,
            FileName = Location,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ConfigureStartInfo(start);
        try {
            using Process? proc = Process.Start(start);
            if (proc == null) {
                LastError = "Process.Start returned null.";
                OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
                return false;
            }
            StringBuilder outSb = new();
            StringBuilder errSb = new();
            object outLock = new();
            object errLock = new();
            TaskCompletionSource<bool> outDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> errDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.OutputDataReceived += (_, e) => {
                if (e.Data == null) {
                    outDone.TrySetResult(true);
                } else {
                    lock (outLock) {
                        outSb.AppendLine(e.Data);
                    }
                }
            };
            proc.ErrorDataReceived += (_, e) => {
                if (e.Data == null) {
                    errDone.TrySetResult(true);
                } else {
                    lock (errLock) {
                        errSb.AppendLine(e.Data);
                    }
                }
            };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();
            outDone.Task.Wait(2000);
            errDone.Task.Wait(2000);
            CancelOutputReads(proc);

            LastExitCode = proc.ExitCode;
            lock (outLock) {
                LastOutput = outSb.ToString().Trim();
            }
            lock (errLock) {
                LastError = errSb.ToString().Trim();
            }
            OnCommandCompleted(Location, finalArgs, LastExitCode, LastOutput, LastError);
            return LastExitCode == 0;
        } catch (Exception ex) {
            LastExitCode = -1;
            LastError = ex.ToString();
            OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<bool> LaunchAsync(
        string arguments,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null,
        double totalDurationSeconds = 0) {
        cancellationToken.ThrowIfCancellationRequested();

        string safeArgs = arguments ?? string.Empty;
        string finalArgs = safeArgs;
        if (progress != null && safeArgs.IndexOf("-progress", StringComparison.OrdinalIgnoreCase) < 0) {
            finalArgs = string.IsNullOrWhiteSpace(safeArgs)
                ? "-progress pipe:1"
                : "-progress pipe:1 " + safeArgs;
        }
        if (ConsoleMode) {
            finalArgs += lesserOutput;
        }

        LastCommand = finalArgs;
        LastExitCode = -1;
        LastOutput = string.Empty;
        LastError = string.Empty;
        Console.WriteLine("Launching FFmpeg with the following arguments: " + finalArgs);

        if (string.IsNullOrEmpty(Location) || !File.Exists(Location)) {
            LastError = $"FFmpeg executable not found at '{Location}'.";
            OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
            return false;
        }

        ProcessStartInfo start = new() {
            Arguments = finalArgs,
            FileName = Location,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ConfigureStartInfo(start);

        Process? proc = null;
        try {
            proc = Process.Start(start);
            if (proc == null) {
                LastError = "Process.Start returned null.";
                OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
                return false;
            }

            StringBuilder outSb = new();
            StringBuilder errSb = new();
            TaskCompletionSource<bool> outDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> errDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

            bool sawOutTimeUs = false;
            bool reportedEnd = false;
            double maxProgress = 0.0;
            object progressGate = new();

            void ReportNormalized(double value, bool isEnd = false) {
                if (progress == null) {
                    return;
                }
                lock (progressGate) {
                    if (isEnd) {
                        if (!reportedEnd) {
                            reportedEnd = true;
                            maxProgress = 1.0;
                            progress.Report(1.0);
                        }
                        return;
                    }
                    double clamped = Math.Clamp(value, 0.0, 0.999);
                    if (clamped > maxProgress) {
                        maxProgress = clamped;
                        progress.Report(clamped);
                    }
                }
            }

            proc.OutputDataReceived += (_, e) => {
                if (e.Data == null) {
                    outDone.TrySetResult(true);
                    return;
                }
                lock (outSb) {
                    outSb.AppendLine(e.Data);
                }
                if (progress != null) {
                    ParseProgressLine(e.Data, totalDurationSeconds, ref sawOutTimeUs, ReportNormalized);
                }
            };

            proc.ErrorDataReceived += (_, e) => {
                if (e.Data == null) {
                    errDone.TrySetResult(true);
                    return;
                }
                lock (errSb) {
                    errSb.AppendLine(e.Data);
                }
                if (progress != null && totalDurationSeconds > 0.0 && !Volatile.Read(ref sawOutTimeUs)) {
                    Match m = stderrTimeRegex.Match(e.Data);
                    if (m.Success &&
                        int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                        int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) &&
                        double.TryParse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec)) {
                        double elapsed = h * 3600.0 + min * 60.0 + sec;
                        ReportNormalized(elapsed / totalDurationSeconds);
                    }
                }
            };

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using (CancellationTokenRegistration cancelReg = cancellationToken.Register(() => {
                try {
                    TerminateProcessTree(proc);
                } catch {
                    // Best-effort process tree termination on cancellation
                }
            })) {
                if (cancellationToken.IsCancellationRequested) {
                    TerminateProcessTree(proc);
                }
                try {
                    await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                    TerminateProcessTree(proc);
                    await Task.WhenAny(proc.WaitForExitAsync(CancellationToken.None), Task.Delay(2000, CancellationToken.None)).ConfigureAwait(false);
                }
            }

            await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(2000, CancellationToken.None)).ConfigureAwait(false);
            CancelOutputReads(proc);

            lock (outSb) {
                LastOutput = outSb.ToString().Trim();
            }
            lock (errSb) {
                LastError = errSb.ToString().Trim();
            }

            if (cancellationToken.IsCancellationRequested) {
                LastExitCode = -1;
                if (string.IsNullOrEmpty(LastError)) {
                    LastError = "Operation canceled.";
                }
                OnCommandCompleted(Location, finalArgs, -1, LastOutput, LastError);
                cancellationToken.ThrowIfCancellationRequested();
            }

            LastExitCode = proc.HasExited ? proc.ExitCode : -1;
            if (LastExitCode == 0 && progress != null) {
                ReportNormalized(1.0, isEnd: true);
            }
            OnCommandCompleted(Location, finalArgs, LastExitCode, LastOutput, LastError);
            return LastExitCode == 0;
        } catch (OperationCanceledException) {
            TerminateProcessTree(proc);
            throw;
        } catch (Exception ex) {
            TerminateProcessTree(proc);
            LastExitCode = -1;
            LastError = ex.ToString();
            OnCommandCompleted(Location, finalArgs, -1, string.Empty, LastError);
            return false;
        } finally {
            if (proc != null) {
                if (cancellationToken.IsCancellationRequested) {
                    TerminateProcessTree(proc);
                }
                CancelOutputReads(proc);
                proc.Dispose();
            }
        }
    }

    static void ParseProgressLine(
        string line,
        double totalDurationSeconds,
        ref bool sawOutTimeUs,
        Action<double, bool> report) {
        int eq = line.IndexOf('=');
        if (eq <= 0) {
            return;
        }
        ReadOnlySpan<char> key = line.AsSpan(0, eq).Trim();
        ReadOnlySpan<char> val = line.AsSpan(eq + 1).Trim();

        if (key.Equals("out_time_us", StringComparison.Ordinal)) {
            if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0) {
                Volatile.Write(ref sawOutTimeUs, true);
                if (totalDurationSeconds > 0.0) {
                    report((us / 1_000_000.0) / totalDurationSeconds, false);
                }
            }
        } else if (key.Equals("out_time_ms", StringComparison.Ordinal)) {
            if (!Volatile.Read(ref sawOutTimeUs) &&
                long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long msUs) &&
                msUs >= 0 &&
                totalDurationSeconds > 0.0) {
                report((msUs / 1_000_000.0) / totalDurationSeconds, false);
            }
        } else if (key.Equals("out_time", StringComparison.Ordinal)) {
            if (TimeSpan.TryParse(val, CultureInfo.InvariantCulture, out TimeSpan ts) && ts.TotalSeconds >= 0.0) {
                Volatile.Write(ref sawOutTimeUs, true);
                if (totalDurationSeconds > 0.0) {
                    report(ts.TotalSeconds / totalDurationSeconds, false);
                }
            }
        } else if (key.Equals("progress", StringComparison.Ordinal) &&
            val.Equals("end", StringComparison.OrdinalIgnoreCase)) {
            report(1.0, true);
        }
    }

    static void TerminateProcessTree(Process? proc) {
        if (proc == null) {
            return;
        }
        try {
            if (!proc.HasExited) {
                proc.Kill(entireProcessTree: true);
            }
        } catch {
            // Process may have already exited or been disposed
        }
    }

    static void CancelOutputReads(Process proc) {
        try {
            proc.CancelOutputRead();
        } catch {
            // Ignore when already completed
        }
        try {
            proc.CancelErrorRead();
        } catch {
            // Ignore when already completed
        }
    }
}
