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

    /// <summary>
    /// Re-evaluates immediately — call this when the user switches the setting ON so they get a report from
    /// the server that is already running, instead of waiting for the next restart.
    /// </summary>
    void RequestRun();
}

/// <inheritdoc cref="IDiagnosticsProbeService"/>
public sealed class DiagnosticsProbeService : IDiagnosticsProbeService, IDisposable
{
    private readonly ISettingsService _settings;
    private readonly IServerProcessService _server;
    private readonly IProfileService _profiles;
    private readonly List<IDisposable> _subs = new();

    /// <summary>Guards against running twice for one server session.</summary>
    private bool _ranThisSession;
    private ServerState _serverState = ServerState.Stopped;

    public DiagnosticsProbeService(ISettingsService settings, IServerProcessService server,
        IProfileService profiles)
    {
        _settings = settings;
        _server = server;
        _profiles = profiles;
    }

    public string ReportFolder => AppConstants.LogsDirectory;

    public void Start()
    {
        // StateChanged is a BehaviorSubject, so this also seeds the current state for a server that was
        // already running (or adopted) before ATLAS started.
        _subs.Add(_server.StateChanged.Subscribe(s =>
        {
            _serverState = s;
            // A fresh launch re-arms the probe; that is the "once on start" the report is keyed to.
            if (s is ServerState.Starting or ServerState.Stopped) _ranThisSession = false;
            MaybeRun();
        }));
    }

    public void RequestRun() => MaybeRun();

    /// <summary>
    /// Runs once per server session while the setting is on. NOTE: this deliberately does NOT depend on the
    /// shared RCON session from the Console/RCON page — that only connects when a user clicks Connect, which
    /// never happens on an unattended server box. The probe opens its own short-lived RCON connection, the
    /// same way the scheduler and the graceful-shutdown path do.
    /// </summary>
    private void MaybeRun()
    {
        if (_ranThisSession) return;
        if (!_settings.Settings.HelpDeveloperDiagnostics) return;
        if (_serverState != ServerState.Running) return;

        _ranThisSession = true;
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            var p = _profiles.ActiveProfile;

            // Say plainly in the app log why nothing was produced — the first version of this feature failed
            // silently, which left the user hunting an empty folder.
            if (p is null)
            {
                Log.Information("Diagnostics: skipped — no active profile.");
                return;
            }
            if (!p.EnableBattlEye || string.IsNullOrWhiteSpace(p.RconPassword))
            {
                Log.Information("Diagnostics: skipped — the profile has no BattlEye RCON password, and the " +
                                "probes need RCON to answer.");
                return;
            }

            using var rcon = new BattlEyeRconClient();
            if (!await ConnectWithRetriesAsync(rcon, p).ConfigureAwait(false))
            {
                Log.Warning("Diagnostics: skipped — could not reach RCON on 127.0.0.1:{Port} after several " +
                            "attempts.", p.RconPort);
                return;
            }

            var path = await BuildReportAsync(cmd => rcon.SendCommandAsync(cmd), rcon.MessageReceived,
                AppConstants.LogsDirectory, TimeSpan.FromSeconds(8)).ConfigureAwait(false);

            Log.Information("Diagnostics: wrote developer report to {Path}.", path);
        }
        catch (Exception ex)
        {
            // Never let an opt-in diagnostic disturb a running server.
            Log.Warning(ex, "Diagnostics: developer report failed.");
        }
    }

    /// <summary>
    /// Builds the report and writes it to <paramref name="folder"/>, returning the file path. Takes the two
    /// RCON capabilities it needs as delegates rather than the client itself, so the whole report can be
    /// produced against canned answers in a test without a live Arma server.
    /// </summary>
    internal static async Task<string> BuildReportAsync(
        Func<string, Task<string>> send, IObservable<string> messages, string folder, TimeSpan perfWindow)
    {
        var sb = new StringBuilder();
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        sb.AppendLine("ATLAS diagnostic report");
        sb.AppendLine("=======================");
        sb.AppendLine($"Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"ATLAS     : v{(v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}")}");
        sb.AppendLine();
        sb.AppendLine("This file contains server diagnostic output only — no player names, Steam IDs or");
        sb.AppendLine("IP addresses are collected. You can read it before sending it on.");
        sb.AppendLine();

        // #monitords reports asynchronously on the message stream rather than as a command reply, so collect
        // for a few seconds after asking. "<console>,<rcon>" seconds; 0 for the console leg keeps the server
        // window quiet.
        var perf = new List<string>();
        using (messages.Subscribe(line => { lock (perf) perf.Add(line); }))
        {
            await ProbeAsync(sb, send, "#monitords 0,1",
                "Server performance reporting to RCON (2.22+). Expected: periodic perf lines below.")
                .ConfigureAwait(false);

            await Task.Delay(perfWindow).ConfigureAwait(false);

            sb.AppendLine($"--- lines received after #monitords ({perfWindow.TotalSeconds:0}s window) ---");
            lock (perf)
            {
                if (perf.Count == 0) sb.AppendLine("(nothing received)");
                else foreach (var l in perf.Take(40)) sb.AppendLine(l);
            }
            sb.AppendLine();

            // Stop the reporting again so an opted-in user is not left with a chatty server forever.
            await ProbeAsync(sb, send, "#monitords 0,0", "Stop performance reporting.").ConfigureAwait(false);
        }

        // The 2.22 replacement for "missions", and the old command, so the two can be compared.
        await ProbeAsync(sb, send, "#mpmissions",
            "2.22 mission list. Compare with the 'missions' output below.").ConfigureAwait(false);
        await ProbeAsync(sb, send, "missions",
            "Legacy mission list (documented NOT to work with a custom -mpmissions=).").ConfigureAwait(false);

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"atlas-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// The server reaches Running before BattlEye has finished starting its RCON listener, so the first
    /// connect usually fails. Retry for about a minute before giving up.
    /// </summary>
    private static async Task<bool> ConnectWithRetriesAsync(IBattlEyeRconClient rcon, ServerProfile p)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 10 : 10)).ConfigureAwait(false);
            try
            {
                if (await rcon.ConnectAsync("127.0.0.1", p.RconPort, p.RconPassword).ConfigureAwait(false))
                    return true;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Diagnostics: RCON connect attempt {Attempt} failed.", attempt + 1);
            }
        }
        return false;
    }

    private static async Task ProbeAsync(StringBuilder sb, Func<string, Task<string>> send, string command,
        string why)
    {
        sb.AppendLine($"--- {command} ---");
        sb.AppendLine($"({why})");
        try
        {
            var reply = await send(command).ConfigureAwait(false);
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
