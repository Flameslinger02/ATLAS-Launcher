using Atlas.Core.Models;

namespace Atlas.Core.Services;

/// <summary>
/// Deploys a profile's enabled mods into its server directory using NTFS junctions (with symlink/copy
/// fallbacks), syncs <c>.bikey</c> files into the server's <c>Keys</c> folder, removes stale deployed
/// links and reports duplicate-key conflicts.
/// </summary>
public interface IModDeploymentService
{
    /// <summary>Links/copies every server-enabled mod into the profile's server directory, then syncs keys.
    /// Returns the names of mods that were skipped because their source folder doesn't exist.</summary>
    Task<IReadOnlyList<string>> DeployModsAsync(ServerProfile profile, IProgress<string> progress, CancellationToken ct);

    /// <summary>Pre-launch check, read-only: which server-enabled mods (resolved through the profile's active
    /// preset, as a launch does) have no source folder in the mod download directory. Splits them into mods
    /// that won't load at all and mods that will load from an older copy already in the server folder.</summary>
    Task<ModSourceCheck> CheckModSourcesAsync(ServerProfile profile, CancellationToken ct = default);

    /// <summary>Removes deployed <c>@*</c> links in the server directory that are no longer enabled,
    /// reporting what it scanned, skipped and removed via <paramref name="progress"/>.</summary>
    Task CleanupStaleDeployedModsAsync(ServerProfile profile, IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>Copies each enabled mod's <c>.bikey</c> files into the server's <c>Keys</c> folder.</summary>
    Task CopyModKeysAsync(ServerProfile profile, IProgress<string> progress, CancellationToken ct = default);

    /// <summary>Returns the set of <c>.bikey</c> file names shipped by more than one enabled mod.</summary>
    Task<List<KeyConflict>> CheckKeyConflictsAsync(ServerProfile profile, CancellationToken ct = default);
}

/// <summary>Result of <see cref="IModDeploymentService.CheckModSourcesAsync"/>.</summary>
/// <param name="StagingRoot">The mod download directory ATLAS looked in.</param>
/// <param name="EnabledCount">Number of server-enabled mods checked.</param>
/// <param name="Missing">Mods with no source folder and no usable copy in the server folder — they won't load.</param>
/// <param name="ServerCopyOnly">Mods with no source folder that will load from a copy already in the server
/// folder, which ATLAS can't update.</param>
public sealed record ModSourceCheck(
    string StagingRoot, int EnabledCount, IReadOnlyList<string> Missing, IReadOnlyList<string> ServerCopyOnly);
