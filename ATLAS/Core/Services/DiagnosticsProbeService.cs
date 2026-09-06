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
        sb.AppendLine("Server diagnostic output only. Player connect/disconnect messages are dropped, and any");
        sb.AppendLine("IP address, BattlEye GUID or Steam ID in the remaining lines is masked before it is");
        sb.AppendLine("written here. You can read the whole file before sending it on.");
        sb.AppendLine();

        // Several of these are "#" SERVER commands, which answer asynchronously on the message stream rather
        // than as a command reply — the v0.4.10 report lost #mpmissions entirely by only subscribing around
        // the #monitords call. Subscribe once for the whole run and collect per probe instead.
        var inbox = new List<string>();
        var suppressed = 0;
        using (messages.Subscribe(line =>
        {
            lock (inbox)
            {
                if (IsPlayerEvent(line)) { suppressed++; return; }
                inbox.Add(Redact(line));
            }
        }))
        {
            // "<console>,<rcon>" seconds; 0 for the console leg keeps the server window quiet.
            await ProbeAsync(sb, send, inbox, "#monitords 0,1", perfWindow,
                "Server performance reporting to RCON (2.22+). Expected: periodic 'Server load:' lines.")
                .ConfigureAwait(false);

            // Stop the reporting again so an opted-in user is not left with a chatty server forever.
            await ProbeAsync(sb, send, inbox, "#monitords 0,0", TimeSpan.FromSeconds(1),
                "Stop performance reporting.").ConfigureAwait(false);

            // The 2.22 replacement for "missions", and the old command, so the two can be compared.
            await ProbeAsync(sb, send, inbox, "#mpmissions", TimeSpan.FromSeconds(3),
                "2.22 mission list. Compare with the 'missions' output below.").ConfigureAwait(false);
            await ProbeAsync(sb, send, inbox, "missions", TimeSpan.FromSeconds(3),
                "Legacy mission list (documented NOT to work with a custom -mpmissions=).")
                .ConfigureAwait(false);
        }

        if (suppressed > 0)
        {
            sb.AppendLine($"({suppressed} player connect/disconnect message(s) were dropped from this report.)");
            sb.AppendLine();
        }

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

    /// <summary>
    /// Runs one probe: sends the command, records its synchronous reply, then waits <paramref name="window"/>
    /// for anything the server pushes back on the message stream (how the "#" server commands actually
    /// answer) and records that too.
    /// </summary>
    private static async Task ProbeAsync(StringBuilder sb, Func<string, Task<string>> send, List<string> inbox,
        string command, TimeSpan window, string why)
    {
        lock (inbox) inbox.Clear();

        sb.AppendLine($"--- {command} ---");
        sb.AppendLine($"({why})");
        try
        {
            var reply = await send(command).ConfigureAwait(false);
            sb.AppendLine($"reply: {(string.IsNullOrWhiteSpace(reply) ? "(empty)" : reply.TrimEnd())}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"reply: (command failed: {ex.Message})");
        }

        await Task.Delay(window).ConfigureAwait(false);

        lock (inbox)
        {
            sb.AppendLine($"async output ({window.TotalSeconds:0}s window):");
            if (inbox.Count == 0) sb.AppendLine("  (nothing received)");
            else foreach (var l in inbox.Take(40)) sb.AppendLine("  " + l);
        }
        sb.AppendLine();
    }

    /// <summary>
    /// True for BattlEye messages about a specific player. These carry names, GUIDs and real IP addresses,
    /// and this report is written to be shared, so they are dropped entirely rather than masked.
    /// </summary>
    private static bool IsPlayerEvent(string line) =>
        line.Contains("Player #", StringComparison.OrdinalIgnoreCase)
        || line.Contains("GUID", StringComparison.OrdinalIgnoreCase)
        || line.Contains("connected", StringComparison.OrdinalIgnoreCase)
        || line.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
        || line.Contains("kicked", StringComparison.OrdinalIgnoreCase)
        || line.Contains("banned", StringComparison.OrdinalIgnoreCase);

    /// <summary>Masks anything identifying that survives in a line we do keep.</summary>
    private static string Redact(string line)
    {
        line = System.Text.RegularExpressions.Regex.Replace(
            line, @"\b\d{1,3}(?:\.\d{1,3}){3}\b(?::\d+)?", "<address>");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\b[0-9a-fA-F]{32}\b", "<guid>");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\b7656\d{13}\b", "<steamid>");
        return line;
    }

    public void Dispose()
    {
        foreach (var s in _subs) { try { s.Dispose(); } catch { /* ignore */ } }
        _subs.Clear();
    }
}
