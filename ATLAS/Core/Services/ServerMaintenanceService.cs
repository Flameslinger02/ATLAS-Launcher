using Atlas.Core.Models;
using Serilog;

namespace Atlas.Core.Services;

/// <inheritdoc cref="IServerMaintenanceService"/>
public sealed class ServerMaintenanceService : IServerMaintenanceService
{
    private readonly IServerProcessService _server;
    private readonly ISteamCmdService _steamCmd;
    private readonly ISettingsService _settings;

    private static readonly IProgress<string> Sink = new Progress<string>(_ => { });

    public ServerMaintenanceService(
        IServerProcessService server, ISteamCmdService steamCmd, ISettingsService settings)
    {
        _server = server;
        _steamCmd = steamCmd;
        _settings = settings;
    }

    public async Task<string> UpdateAndRestartAsync(
        ServerProfile profile, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var report = progress ?? Sink;
        void Say(string m) => report.Report(m);

        // Stop first so SteamCMD can replace the server exe / mod files without file locks, and so mod
        // (re)deployment on the next launch links the freshly-updated content.
        // ATLAS runs one SteamCMD at a time. Wait for any other run (e.g. a Mods-page download) to finish BEFORE
        // stopping the server, so the server isn't left down while this update sits in the queue.
        if (_steamCmd.IsBusy)
        {
            Say("Another SteamCMD task is running — waiting for it to finish before stopping the server…");
            Log.Information("UpdateAndRestartAsync('{Profile}'): waiting for another SteamCMD run before stopping the server.",
                profile.Name);
            while (_steamCmd.IsBusy) await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        var wasRunning = _server.CurrentState == ServerState.Running;
        Log.Debug("UpdateAndRestartAsync('{Profile}'): server state before update = {State}.", profile.Name, _server.CurrentState);
        if (wasRunning)
        {
            Say("Stopping the server…");
            await _server.StopAsync(force: false, ct).ConfigureAwait(false);
        }

        var serverUpdated = false;
        if (!string.IsNullOrWhiteSpace(profile.ServerDirectory))
        {
            Say("Updating the Arma 3 server (SteamCMD)…");
            await _steamCmd.UpdateServerAsync(profile.ServerDirectory, profile.UseProfilingBranch, report, ct)
                .ConfigureAwait(false);
            serverUpdated = true;
        }
        else
        {
            Say("Server directory not set — skipping the server update.");
        }

        var ids = profile.Mods.Where(m => m.WorkshopId > 0).Select(m => m.WorkshopId).Distinct().ToList();
        Log.Debug("UpdateAndRestartAsync('{Profile}'): {Count} distinct Workshop mod id(s) to consider.", profile.Name, ids.Count);
        var modsUpdated = 0;
        if (ids.Count > 0)
        {
            var login = _steamCmd.GetSavedUsername();
            if (string.IsNullOrWhiteSpace(login))
            {
                Log.Debug("UpdateAndRestartAsync('{Profile}'): no saved Steam login — mod update skipped.", profile.Name);
                Say("No saved Steam login — skipping mod updates (log in on the Mods page).");
            }
            else
            {
                Say($"Updating {ids.Count} Workshop mod(s)…");
                await _steamCmd.UpdateModsAsync(ids, StagingPath(), login, report, ct).ConfigureAwait(false);
                modsUpdated = ids.Count;
            }
        }

        Say("Launching the server…");
        await _server.LaunchAsync(profile, ct).ConfigureAwait(false);   // writes configs, deploys mods, starts

        var summary = $"Server {(serverUpdated ? "updated" : "update skipped")}, {modsUpdated} mod(s) updated, server restarted.";
        Log.Information("Update & Restart for '{Profile}': {Summary}", profile.Name, summary);
        return summary;
    }

    private string StagingPath()
    {
        var configured = _settings.Settings.ModStagingDirectory;
        var resolved = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppConstants.AppDataRoot, "Mods")
            : configured;
        Log.Debug("StagingPath: resolved -> {Path} ({Source}).", resolved,
            string.IsNullOrWhiteSpace(configured) ? "default" : "configured");
        return resolved;
    }
}
