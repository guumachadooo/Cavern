using Cavernize.Logic.Exceptions;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.External;

/// <summary>
/// Download required software.
/// </summary>
internal static class Downloader {
    /// <summary>
    /// Get the latest release build of a GitHub project if uploaded as release.
    /// </summary>
    /// <param name="repo">Username/repo</param>
    /// <param name="platform">Substring only matching the required release</param>
    /// <param name="http">Optional HTTP transport; defaults to <see cref="SystemHttpTransport.Shared"/>.</param>
    /// <returns>A link to the downloadable build.</returns>
    public static string GetLatestGitHubVersion(string repo, string platform, IHttpTransport http = null) {
        const string gitHubUrl = "https://github.com/";
        IHttpTransport transport = http ?? SystemHttpTransport.Shared;
        string releaseUrl = $"{gitHubUrl}{repo}/releases/latest";
        string latest = transport.GetStringSync(releaseUrl);
        if (string.IsNullOrEmpty(latest)) {
            throw new NetworkException($"Failed to query latest release for {repo}.");
        }

        string tagFinder = repo + "/releases/tag/";
        int tagStart = latest.IndexOf(tagFinder, StringComparison.Ordinal);
        if (tagStart < 0) {
            throw new NoValidReleaseException();
        }
        int latestTag = tagStart + tagFinder.Length;
        int tagEnd = latest.IndexOf('"', latestTag);
        if (tagEnd < 0) {
            throw new NoValidReleaseException();
        }
        string tag = latest[latestTag..tagEnd];

        latest = transport.GetStringSync($"{gitHubUrl}{repo}/releases/expanded_assets/{tag}");
        if (string.IsNullOrEmpty(latest)) {
            throw new NetworkException($"Failed to query release assets for {repo} ({tag}).");
        }

        int index = 0;
        string exactPattern = platform + "\"";
        while ((index = latest.IndexOf(exactPattern, index, StringComparison.Ordinal)) != -1) {
            int begin = latest.LastIndexOf('"', index) + 2;
            int end = index + platform.Length;
            if (begin > 1 && end > begin) {
                string link = latest[begin..end];
                if (link.StartsWith(repo, StringComparison.Ordinal)) {
                    return gitHubUrl + link;
                }
            }
            index += platform.Length;
        }
        throw new NoValidReleaseException();
    }

    /// <summary>
    /// Get a file from a <paramref name="url"/> and save it to a target <paramref name="path"/>.
    /// </summary>
    public static Task Download(
        string url,
        string path,
        Action<double> progressReport,
        IHttpTransport http = null,
        CancellationToken cancellationToken = default) {
        IHttpTransport transport = http ?? SystemHttpTransport.Shared;
        IProgress<double> progress = progressReport != null ? new InlineProgress(progressReport) : null;
        return transport.DownloadToFileAsync(url, path, progress, cancellationToken);
    }

    sealed class InlineProgress(Action<double> callback) : IProgress<double> {
        public void Report(double value) => callback(value);
    }
}
