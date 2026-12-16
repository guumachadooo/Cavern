#nullable enable

namespace Cavernize.Logic.Platform;

/// <summary>
/// Platform-agnostic application storage and native library directory paths.
/// </summary>
public interface IAppPaths {
    /// <summary>
    /// Directory for transient cache files.
    /// </summary>
    string CacheDirectory { get; }

    /// <summary>
    /// Directory for persistent application data.
    /// </summary>
    string DataDirectory { get; }

    /// <summary>
    /// Directory for temporary working files.
    /// </summary>
    string TempDirectory { get; }

    /// <summary>
    /// Directory containing bundled native executables or shared libraries.
    /// </summary>
    string NativeLibraryDirectory { get; }

    /// <summary>
    /// Directory for diagnostic and runtime logs.
    /// </summary>
    string LogsDirectory { get; }
}
