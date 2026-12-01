using System.Text;
using Atlas.Core.Models;
using Serilog;

namespace Atlas.Core.Services;

/// <summary>
/// Shared interactive pre-launch gate: when server-enabled mods have no source folder in the mod download
/// directory (so deploy would skip them and the server would start without them), asks the user to Start
/// Anyway or Cancel. Only for interactive launch paths (Dashboard, profile workspace) — unattended launches
/// (scheduler, Discord, tray, auto-restart) never hang on a dialog; ServerProcessService logs an Error instead.
/// </summary>
public static class ModSourceGate
{
    /// <summary>Returns true when the launch should proceed (nothing missing, or the user overrode).</summary>
    public static async Task<bool> ConfirmAsync(
        IModDeploymentService deploy, IDialogService dialogs, ServerProfile profile)
    {
        ModSourceCheck check;
        try
        {
            check = await deploy.CheckModSourcesAsync(profile).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Mod source pre-flight failed; not blocking the launch.");
            return true;
        }
        if (check.Missing.Count == 0) return true;

        var sb = new StringBuilder();
        sb.Append($"{check.Missing.Count} of {check.EnabledCount} server mods weren't found, so the server would start without them:\n\n");
        sb.Append(Bullets(check.Missing, 20));
        if (check.ServerCopyOnly.Count > 0)
        {
            sb.Append($"\n\n{check.ServerCopyOnly.Count} more will load from the copy already in the server folder, which ATLAS can't update:\n\n");
            sb.Append(Bullets(check.ServerCopyOnly, 10));
        }
        sb.Append($"\n\nATLAS looked in: {check.StagingRoot}\n");
        sb.Append("If your mods are somewhere else, set the mod download folder on the Mods page.\n\nStart anyway?");

        var go = await dialogs.ConfirmAsync("Mods not found", sb.ToString(), "Start Anyway", "Cancel");
        Log.Information("Launch of '{Profile}' with {Count} missing mod(s): user chose {Choice}.",
            profile.Name, check.Missing.Count, go ? "Start Anyway" : "Cancel");
        return go;
    }

    private static string Bullets(IReadOnlyList<string> items, int maxShown)
    {
        var list = string.Join("\n", items.Take(maxShown).Select(n => "  • " + n));
        if (items.Count > maxShown) list += $"\n  … and {items.Count - maxShown} more";
        return list;
    }
}
