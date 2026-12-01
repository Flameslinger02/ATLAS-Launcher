using System.Globalization;
using Atlas.Core.Models;
using Atlas.Data;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Atlas.Core.Services;

/// <inheritdoc cref="IModLibraryService"/>
public sealed class ModLibraryService : IModLibraryService
{
    private readonly AtlasDatabase _db;
    private readonly ISteamCmdService _steam;
    private readonly ISettingsService _settings;

    public ModLibraryService(AtlasDatabase db, ISteamCmdService steam, ISettingsService settings)
    {
        _db = db;
        _steam = steam;
        _settings = settings;
    }

    // name = "Some Mod"; — "" inside the quotes is an escaped quote in Arma config syntax.
    private static readonly System.Text.RegularExpressions.Regex CppName = new(
        @"^\s*name\s*=\s*""((?:[^""]|"""")*)""\s*;",
        System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The mod's name from its downloaded files: <c>meta.cpp</c> (written with the Workshop title on
    /// publish) or <c>mod.cpp</c>. Works for unlisted/private items, which Steam's public API won't describe
    /// (seen 2026-11-30: GetPublishedFileDetails result 9 for two unlisted mods).</summary>
    private string? NameFromDisk(ulong workshopId, IEnumerable<string> localPaths)
    {
        var folders = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        folders.Add(WorkshopPaths.ResolveModFolder(_settings.Settings.ModStagingDirectory, workshopId));
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (var file in new[] { "meta.cpp", "mod.cpp" })
        {
            try
            {
                var path = Path.Combine(folder, file);
                if (!File.Exists(path)) continue;
                var m = CppName.Match(File.ReadAllText(path));
                var name = m.Success ? m.Groups[1].Value.Replace("\"\"", "\"").Trim() : null;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* try the next */ }
        }
        return null;
    }

    public async Task<Dictionary<ulong, string>> ResolveWorkshopNamesAsync(IEnumerable<ulong> workshopIds,
        CancellationToken ct = default)
    {
        var found = new Dictionary<ulong, string>();
        var ids = workshopIds.Where(id => id != 0).Distinct().ToList();
        if (ids.Count == 0) return found;
        try
        {
            await using var conn = _db.CreateOpenConnection();
            foreach (var id in ids)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT Name FROM Mods
WHERE WorkshopId = @w AND Name <> '' AND Name <> 'Workshop ' || WorkshopId
LIMIT 1;";
                cmd.Parameters.AddWithValue("@w", (long)id);
                if (await cmd.ExecuteScalarAsync(ct) is string known) found[id] = known;
            }

            // Downloaded files next: they also cover unlisted/private items the public API reports as not found.
            foreach (var id in ids.Where(id => !found.ContainsKey(id)).ToList())
            {
                var paths = new List<string>();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT LocalPath FROM Mods WHERE WorkshopId = @w;";
                    cmd.Parameters.AddWithValue("@w", (long)id);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) paths.Add(r.GetString(0));
                }
                if (NameFromDisk(id, paths) is { } local) found[id] = local;
            }

            foreach (var id in ids.Where(id => !found.ContainsKey(id)))
            {
                var info = await _steam.GetWorkshopModInfoAsync(id, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(info?.Title)) found[id] = info.Title;
            }

            // Save each title onto every placeholder row for that mod (the profile's copy and the library's copy
            // are separate rows when only one of them has a local path).
            foreach (var (id, title) in found)
            {
                await using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE Mods SET Name = @n WHERE WorkshopId = @w AND Name = 'Workshop ' || WorkshopId;";
                upd.Parameters.AddWithValue("@n", title);
                upd.Parameters.AddWithValue("@w", (long)id);
                await upd.ExecuteNonQueryAsync(ct);
            }
            Log.Debug("Resolved {Found} of {Count} Workshop mod name(s) that only had a placeholder.", found.Count, ids.Count);
        }
        catch (OperationCanceledException) { /* caller gave up */ }
        catch (Exception ex) { Log.Warning(ex, "Could not resolve Workshop mod names."); }
        return found;
    }

    public async Task<List<ArmaModEntry>> GetAllModsAsync()
    {
        var result = new List<ArmaModEntry>();
        await using var conn = _db.CreateOpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT Id, WorkshopId, Name, FolderName, IsLocal, LocalPath, Version, SteamFileSize,
       LastUpdated, LastChecked, UpdateAvailable
FROM Mods
ORDER BY Name COLLATE NOCASE;";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new ArmaModEntry
            {
                ModId = reader.GetInt32(0),
                WorkshopId = (ulong)reader.GetInt64(1),
                Name = reader.GetString(2),
                FolderName = reader.GetString(3),
                IsLocal = reader.GetInt64(4) != 0,
                LocalPath = reader.GetString(5),
                Version = reader.GetString(6),
                SteamFileSize = (ulong)reader.GetInt64(7),
                LastUpdated = ParseDate(reader.GetString(8)),
                LastChecked = ParseDate(reader.GetString(9)),
                UpdateAvailable = reader.GetInt64(10) != 0,
            });
        }
        return result;
    }

    public async Task<Dictionary<int, List<string>>> GetModUsageAsync()
    {
        var map = new Dictionary<int, List<string>>();
        await using var conn = _db.CreateOpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT pm.ModId, p.Name
FROM ProfileMods pm
JOIN ServerProfiles p ON p.Id = pm.ProfileId
ORDER BY p.Name COLLATE NOCASE;";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var modId = reader.GetInt32(0);
            var name = reader.GetString(1);
            if (!map.TryGetValue(modId, out var list)) { list = new List<string>(); map[modId] = list; }
            if (!list.Contains(name)) list.Add(name);
        }
        return map;
    }

    public async Task<int> UpsertModAsync(ArmaModEntry mod)
    {
        await using var conn = _db.CreateOpenConnection();
        using var tx = conn.BeginTransaction();
        var id = await UpsertModAsync(conn, tx, mod);
        tx.Commit();
        return id;
    }

    public async Task DeleteModAsync(int modId)
    {
        await using var conn = _db.CreateOpenConnection();
        using var tx = conn.BeginTransaction();

        // Remove assignments first (explicit, so this works regardless of the FK-cascade pragma).
        foreach (var table in new[] { "ProfileMods", "PresetMods" })
        {
            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE ModId = @id;";
            del.Parameters.AddWithValue("@id", modId);
            await del.ExecuteNonQueryAsync();
        }
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM Mods WHERE Id = @id;";
            del.Parameters.AddWithValue("@id", modId);
            await del.ExecuteNonQueryAsync();
        }
        tx.Commit();
    }

    private static DateTime ParseDate(string s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d : DateTime.MinValue;

    /// <summary>Master-registry upsert — mirrors the private helper in ProfileService / ModPresetService.</summary>
    private static async Task<int> UpsertModAsync(SqliteConnection conn, SqliteTransaction tx, ArmaModEntry mod)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO Mods (WorkshopId, Name, FolderName, IsLocal, LocalPath, Version, SteamFileSize,
                  LastUpdated, LastChecked, UpdateAvailable)
VALUES (@w, @n, @f, @il, @lp, @v, @sz, @lu, @lc, @ua)
ON CONFLICT(WorkshopId, LocalPath) DO UPDATE SET
    Name = CASE WHEN excluded.Name = 'Workshop ' || excluded.WorkshopId THEN Mods.Name ELSE excluded.Name END,
    FolderName = excluded.FolderName, IsLocal = excluded.IsLocal,
    Version = excluded.Version, SteamFileSize = excluded.SteamFileSize,
    LastUpdated = excluded.LastUpdated, LastChecked = excluded.LastChecked,
    UpdateAvailable = excluded.UpdateAvailable;";
            cmd.Parameters.AddWithValue("@w", (long)mod.WorkshopId);
            cmd.Parameters.AddWithValue("@n", mod.Name);
            cmd.Parameters.AddWithValue("@f", mod.FolderName);
            cmd.Parameters.AddWithValue("@il", mod.IsLocal);
            cmd.Parameters.AddWithValue("@lp", mod.LocalPath);
            cmd.Parameters.AddWithValue("@v", mod.Version);
            cmd.Parameters.AddWithValue("@sz", (long)mod.SteamFileSize);
            cmd.Parameters.AddWithValue("@lu", mod.LastUpdated.ToString("o"));
            cmd.Parameters.AddWithValue("@lc", mod.LastChecked.ToString("o"));
            cmd.Parameters.AddWithValue("@ua", mod.UpdateAvailable);
            await cmd.ExecuteNonQueryAsync();
        }
        await using (var idCmd = conn.CreateCommand())
        {
            idCmd.Transaction = tx;
            idCmd.CommandText = "SELECT Id FROM Mods WHERE WorkshopId = @w AND LocalPath = @lp;";
            idCmd.Parameters.AddWithValue("@w", (long)mod.WorkshopId);
            idCmd.Parameters.AddWithValue("@lp", mod.LocalPath);
            return Convert.ToInt32(await idCmd.ExecuteScalarAsync());
        }
    }
}
