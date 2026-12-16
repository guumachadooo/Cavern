#nullable enable

using System.Numerics;

using Cavern;

namespace Cavernize.Logic.Platform;

/// <summary>
/// Isolated platform and rendering context encapsulating <see cref="Cavern.ListenerContext"/> alongside
/// optional FFmpeg, HTTP, filesystem, path, and localization services.
/// </summary>
public sealed class ConversionContext {
    /// <summary>
    /// Isolated Cavern listener context bound to this conversion session.
    /// </summary>
    public ListenerContext ListenerContext { get; }

    /// <summary>
    /// Optional FFmpeg runner for container muxing and transcoding.
    /// </summary>
    public IFFmpegRunner? Ffmpeg { get; }

    /// <summary>
    /// HTTP transport used for network operations.
    /// </summary>
    public IHttpTransport Http { get; }

    /// <summary>
    /// File system abstraction used for file/directory operations.
    /// </summary>
    public IMediaFileSystem FileSystem { get; }

    /// <summary>
    /// Optional platform paths provider.
    /// </summary>
    public IAppPaths? Paths { get; }

    /// <summary>
    /// Optional localized text resolver.
    /// </summary>
    public ILocalizedTextResolver? Localization { get; }

    /// <summary>
    /// Creates a new <see cref="ConversionContext"/> with the specified services.
    /// </summary>
    public ConversionContext(
        ListenerContext? listenerContext = null,
        IFFmpegRunner? ffmpeg = null,
        IHttpTransport? http = null,
        IMediaFileSystem? fileSystem = null,
        IAppPaths? paths = null,
        ILocalizedTextResolver? localization = null) {
        ListenerContext = listenerContext ?? new ListenerContext();
        Ffmpeg = ffmpeg;
        Http = http ?? SystemHttpTransport.Shared;
        FileSystem = fileSystem ?? DefaultMediaFileSystem.Shared;
        Paths = paths;
        Localization = localization;
    }

    /// <summary>
    /// Binds <see cref="ListenerContext"/> on the calling thread until the returned scope is disposed.
    /// </summary>
    public ListenerContext.Scope EnterListenerScope() => ListenerContext.EnterScope();

    /// <summary>
    /// Creates a fresh isolated <see cref="ConversionContext"/> with its own <see cref="Cavern.ListenerContext"/>.
    /// </summary>
    public static ConversionContext CreateIsolated(
        IFFmpegRunner? ffmpeg = null,
        IHttpTransport? http = null,
        IMediaFileSystem? fileSystem = null,
        IAppPaths? paths = null,
        ILocalizedTextResolver? localization = null,
        Vector3? environmentSize = null) {
        ListenerContext ctx = new();
        if (environmentSize.HasValue) {
            ctx.EnvironmentSize = environmentSize.Value;
        }
        return new ConversionContext(ctx, ffmpeg, http, fileSystem, paths, localization);
    }
}
