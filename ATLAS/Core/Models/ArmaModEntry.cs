namespace Atlas.Core.Models;

/// <summary>
/// A mod as assigned to a profile or preset. Merges the shared metadata from the <c>Mods</c> table
/// with the per-assignment settings from <c>ProfileMods</c> / <c>PresetMods</c>.
/// </summary>
public class ArmaModEntry
{
    /// <summary>The name given to a mod added by Workshop ID before its real title is known.</summary>
    public static string PlaceholderName(ulong workshopId) => $"Workshop {workshopId}";

    /// <summary>True while this Workshop mod still carries <see cref="PlaceholderName"/> instead of its title.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPlaceholderName => WorkshopId != 0 && Name == PlaceholderName(WorkshopId);

    // ----- From Mods table (shared metadata) -----
    public int ModId { get; set; }            // Mods.Id (FK)
    public ulong WorkshopId { get; set; }     // 0 = local mod
    public string Name { get; set; } = string.Empty;
    public string FolderName { get; set; } = string.Empty; // @ModName
    public string LocalPath { get; set; } = string.Empty;
    public bool IsLocal { get; set; }
    public string Version { get; set; } = string.Empty;
    public ulong SteamFileSize { get; set; }
    public DateTime LastUpdated { get; set; }
    public DateTime LastChecked { get; set; }
    public bool UpdateAvailable { get; set; }

    // ----- From ProfileMods / PresetMods (per-assignment settings) -----
    public int LoadOrder { get; set; }
    public bool EnabledForServer { get; set; } = true;
    public bool EnabledForClient { get; set; } = true;
    public bool EnabledForHeadless { get; set; } = true;
    public bool IsOptional { get; set; }
    /// <summary>
    /// DEPRECATED (schema v13) — no longer read by the launch builders. "Server-only" is now derived from
    /// the roles: enabled for the server with <see cref="EnabledForClient"/> unticked
    /// (<c>ConfigGeneratorService.IsServerOnlyMod</c>). The v13 migration folded any old
    /// <c>IsServerOnly = 1</c> row into <c>EnabledForClient = 0</c>. Kept only so existing rows still load.
    /// </summary>
    public bool IsServerOnly { get; set; }
    public bool IsHeadlessOnly { get; set; }
}
