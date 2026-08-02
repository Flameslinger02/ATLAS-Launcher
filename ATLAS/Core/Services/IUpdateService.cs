using Atlas.Core.Models;

namespace Atlas.Core.Services;

/// <summary>
/// Checks the project's GitHub releases for a newer version (Octokit) and opens release pages.
/// </summary>
public interface IUpdateService
{
    /// <summary>
    /// Queries the latest GitHub release for the configured owner/repo and compares its tag to the
    /// running assembly version. Never throws — failures are reported via
    /// <see cref="UpdateCheckResult.Error"/> with <see cref="UpdateCheckResult.UpdateAvailable"/> false.
    /// </summary>
    Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default);

    /// <summary>
    /// Lightweight conditional poll of the latest-release endpoint, for the background update watcher. Sends
    /// the ETag from the previous poll as <c>If-None-Match</c> so an unchanged release answers <c>304</c>
    /// with no body — which avoids the Octokit round-trip and the settings write that
    /// <see cref="CheckForUpdateAsync"/> performs on every call. NOTE: a 304 still costs one unit of the
    /// 60/hour unauthenticated GitHub rate limit (measured — ETags save bandwidth, not quota), so the caller
    /// must still space these out; see <c>AppSettings.UpdateCheckIntervalMinutes</c>.
    /// Returns true when the release may have changed (and a full <see cref="CheckForUpdateAsync"/> is
    /// therefore worth running), false on 304 or any failure.
    /// Never throws except <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<bool> HasLatestReleaseChangedAsync(CancellationToken ct = default);

    /// <summary>Opens a release URL in the user's default browser.</summary>
    void OpenReleasePage(string url);

    /// <summary>
    /// Downloads the release's <c>ATLAS.exe</c> asset (<see cref="UpdateCheckResult.AssetDownloadUrl"/>) to a
    /// temp file, reporting 0..1 progress, and returns the downloaded path. Verifies the byte length against
    /// <see cref="UpdateCheckResult.AssetSize"/> when known. Throws when there is no asset or the download fails.
    /// </summary>
    Task<string> DownloadUpdateAsync(UpdateCheckResult result, IProgress<double>? progress, CancellationToken ct = default);

    /// <summary>
    /// Applies a previously downloaded update: launches a detached helper that waits for this process to exit,
    /// swaps the new exe over the running one (<see cref="System.Environment.ProcessPath"/>) and relaunches
    /// ATLAS, then requests application shutdown. A running single-file exe cannot overwrite itself, hence the helper.
    /// </summary>
    void ApplyUpdateAndRestart(string downloadedExePath);
}
