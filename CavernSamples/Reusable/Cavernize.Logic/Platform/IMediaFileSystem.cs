#nullable enable

namespace Cavernize.Logic.Platform;

/// <summary>
/// Abstraction for file and directory operations used by conversion and media pipelines.
/// </summary>
public interface IMediaFileSystem {
    /// <summary>
    /// Returns whether a file exists at <paramref name="path"/>.
    /// </summary>
    bool FileExists(string path);

    /// <summary>
    /// Returns the length in bytes of the file at <paramref name="path"/>, or 0 if it does not exist.
    /// </summary>
    long GetFileLength(string path);

    /// <summary>
    /// Opens an existing file for sequential reading.
    /// </summary>
    Stream OpenRead(string path);

    /// <summary>
    /// Creates or overwrites a file for writing.
    /// </summary>
    Stream OpenWrite(string path);

    /// <summary>
    /// Deletes the file at <paramref name="path"/> if it exists.
    /// </summary>
    void DeleteIfExists(string path);

    /// <summary>
    /// Ensures the directory at <paramref name="path"/> exists.
    /// </summary>
    void EnsureDirectory(string path);

    /// <summary>
    /// Returns available free space in bytes for the storage volume containing <paramref name="path"/>.
    /// </summary>
    long GetAvailableBytes(string path);
}

/// <summary>
/// Default <see cref="IMediaFileSystem"/> backed by <see cref="System.IO"/>.
/// </summary>
public sealed class DefaultMediaFileSystem : IMediaFileSystem {
    /// <summary>
    /// Shared singleton instance.
    /// </summary>
    public static DefaultMediaFileSystem Shared { get; } = new();

    /// <inheritdoc/>
    public bool FileExists(string path) => !string.IsNullOrEmpty(path) && File.Exists(path);

    /// <inheritdoc/>
    public long GetFileLength(string path) => FileExists(path) ? new FileInfo(path).Length : 0;

    /// <inheritdoc/>
    public Stream OpenRead(string path) => File.OpenRead(path);

    /// <inheritdoc/>
    public Stream OpenWrite(string path) {
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) {
            Directory.CreateDirectory(parent);
        }
        return File.Open(path, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    /// <inheritdoc/>
    public void DeleteIfExists(string path) {
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
            File.Delete(path);
        }
    }

    /// <inheritdoc/>
    public void EnsureDirectory(string path) {
        if (!string.IsNullOrEmpty(path)) {
            Directory.CreateDirectory(path);
        }
    }

    /// <inheritdoc/>
    public long GetAvailableBytes(string path) {
        if (string.IsNullOrEmpty(path)) {
            return 0;
        }
        try {
            string? probe = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe)) {
                probe = Path.GetDirectoryName(probe);
            }
            if (string.IsNullOrEmpty(probe)) {
                probe = Path.GetPathRoot(Path.GetFullPath(path));
            }
            return string.IsNullOrEmpty(probe) ? 0 : new DriveInfo(probe).AvailableFreeSpace;
        } catch {
            return 0;
        }
    }
}
