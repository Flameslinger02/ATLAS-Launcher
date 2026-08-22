using System.IO;
using System.Text;
using Atlas.Core.Models;
using Serilog;

namespace Atlas.Core.Services;

/// <summary>
/// Opt-in developer diagnostics. When the user ticks "Help the developer" in Settings, ATLAS runs a small
/// set of read-only probes ONCE per server session and writes the answers to a dated file under
/// <c>%AppData%\ATLAS\Logs</c> that the user can send back.
/// </summary>
public interface IDiagnosticsProbeService
{
    /// <summary>The folder the reports are written to (always exists after a run).</summary>
    string ReportFolder { get; }

    /// <summary>Starts watching for server sessions. Safe to call once at startup; does nothing while the
    /// setting is off.</summary>
    void Start();
}

/// <inheritdoc cref="IDiagnosticsProbeService"/>
public sealed class DiagnosticsProbeService : IDiagnosticsProbeService, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IServerProcessService _server;
    private readonly IBattlEyeRconClient _rcon;
    private readonly List<IDisposable> _subs = new();

    /// <summary>Guards against running twice for one server session.</summary>
    private bool _ranThisSession;
    private RconState _rconState = RconState.Disconnected;
    private ServerState _serverState = ServerState.Stopped;

    public DiagnosticsProbeService(ISettingsService settings, IServerProcessService server,
        IBattlEyeRconClient rcon)
    {
        _settings = settings;
        _server = server;
        _rcon = rcon;
    }

    public string ReportFolder => AppConstants.LogsDirectory;

    public void Start()
    {
        _subs.Add(_server.StateChanged.Subscribe(s =>
        {
            _serverState = s;
            // A fresh launch re-arms the probe; that is the "once on start" the report is keyed to.
            if (s is ServerState.Starting or ServerState.Stopped) _ranThisSession = false;
            MaybeRun();
        }));
        _subs.Add(_rcon.StateChanged.Subscribe(s => { _rconState = s; MaybeRun(); }));
    }

    /// <summary>Runs when the server is up AND RCON is connected — the probes need RCON to answer.</summary>
    private void MaybeRun()
    {
        if (_ranThisSession) return;
        if (!_settings.Settings.HelpDeveloperDiagnostics) return;
        if (_serverState != ServerState.Running || _rconState != RconState.Connected) return;

        _ranThisSession = true;
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("ATLAS diagnostic report");
            sb.AppendLine("=======================");
            sb.AppendLine($"Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            sb.AppendLine($"ATLAS     : v{(v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}")}");
            sb.AppendLine();
            sb.AppendLine("This file contains server diagnostic output only — no player names, Steam IDs or");
            sb.AppendLine("IP addresses are collected. You can read it before sending it on.");
            sb.AppendLine();

            // Ask the server to report performance to RCON. Arma 3 v2.22+ takes "<console>,<rcon>" seconds;
            // 0 for the console leg keeps the server window quiet. Output arrives asynchronously on the RCON
            // message stream, so collect for a few seconds afterwards.
            var perf = new List<string>();
            using (_rcon.MessageReceived.Subscribe(line => { lock (perf) perf.Add(line); }))
            {
                await ProbeAsync(sb, "#monitords 0,1",
                    "Server performance reporting to RCON (2.22+). Expected: periodic perf lines below.")
                    .ConfigureAwait(false);

                await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);

                sb.AppendLine("--- lines received after #monitords (8s window) ---");
                lock (perf)
                {
                    if (perf.Count == 0) sb.AppendLine("(nothing received)");
                    else foreach (var l in perf.Take(40)) sb.AppendLine(l);
                }
                sb.AppendLine();

                // Stop the reporting again so an opted-in user is not left with a chatty server forever.
                await ProbeAsync(sb, "#monitords 0,0", "Stop performance reporting.").ConfigureAwait(false);
            }

            // The 2.22 replacement for "missions", and the old command, so the two can be compared.
            await ProbeAsync(sb, "#mpmissions",
                "2.22 mission list. Compare with the 'missions' output below.").ConfigureAwait(false);
            await ProbeAsync(sb, "missions",
                "Legacy mission list (documented NOT to work with a custom -mpmissions=).")
                .ConfigureAwait(false);

            Directory.CreateDirectory(AppConstants.LogsDirectory);
            var path = Path.Combine(AppConstants.LogsDirectory,
                $"atlas-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);

            Log.Information("Diagnostics: wrote developer report to {Path}.", path);
        }
        catch (Exception ex)
        {
            // Never let an opt-in diagnostic disturb a running server.
            Log.Warning(ex, "Diagnostics: developer report failed.");
        }
    }

    private async Task ProbeAsync(StringBuilder sb, string command, string why)
    {
        sb.AppendLine($"--- {command} ---");
        sb.AppendLine($"({why})");
        try
        {
            var reply = await _rcon.SendCommandAsync(command).ConfigureAwait(false);
            sb.AppendLine(string.IsNullOrWhiteSpace(reply) ? "(empty reply)" : reply.TrimEnd());
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(command failed: {ex.Message})");
        }
        sb.AppendLine();
    }

    public void Dispose()
    {
        foreach (var s in _subs) { try { s.Dispose(); } catch { /* ignore */ } }
        _subs.Clear();
    }
}
