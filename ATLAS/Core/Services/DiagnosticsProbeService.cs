using System.IO;
using System.Text;
using System.Text.RegularExpressions;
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
        Log.Debug("Diagnostics: watching server state.");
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

    public void RequestRun()
    {
        Log.Debug("Diagnostics: run requested explicitly (setting toggled on).");
        MaybeRun();
    }

    /// <summary>
    /// Runs once per server session while the setting is on. NOTE: this deliberately does NOT depend on the
    /// shared RCON session from the Console/RCON page — that only connects when a user clicks Connect, which
    /// never happens on an unattended server box. The probe opens its own short-lived RCON connection, the
    /// same way the scheduler and the graceful-shutdown path do.
    /// </summary>
    private void MaybeRun()
    {
        if (_ranThisSession) { Log.Debug("Diagnostics: already ran this session; skipping."); return; }
        if (!_settings.Settings.HelpDeveloperDiagnostics) { Log.Debug("Diagnostics: setting is off; skipping."); return; }
        if (_serverState != ServerState.Running) { Log.Debug("Diagnostics: server state is {State}, not Running; skipping.", _serverState); return; }

        _ranThisSession = true;
        Log.Debug("Diagnostics: conditions met; starting run.");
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
            Log.Debug("Diagnostics: RCON connected on port {Port}; building report (rawMode={RawMode}).",
                p.RconPort, _settings.Settings.DiagnosticsRawMode);

            var path = await BuildReportAsync(cmd => rcon.SendCommandAsync(cmd), rcon.MessageReceived,
                AppConstants.LogsDirectory, TimeSpan.FromSeconds(8),
                _settings.Settings.DiagnosticsRawMode).ConfigureAwait(false);

            Log.Information("Diagnostics: wrote developer report to {Path}{Raw}.", path,
                _settings.Settings.DiagnosticsRawMode ? " (raw mode)" : string.Empty);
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
    /// <param name="rawMode">
    /// False (default): each probe keeps only lines matching its own expected output; everything else is
    /// discarded, and any address/GUID/Steam ID surviving in a kept line is masked. True: every line received
    /// during each probe's window is kept, unfiltered and unmasked — the user opted into this explicitly in
    /// Settings, understanding it can include player names, GUIDs and IP addresses.
    /// </param>
    internal static async Task<string> BuildReportAsync(Func<string, Task<string>> send,
        IObservable<string> messages, string folder, TimeSpan perfWindow, bool rawMode = false)
    {
        var sb = new StringBuilder();
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        sb.AppendLine("ATLAS diagnostic report");
        sb.AppendLine("=======================");
        sb.AppendLine($"Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"ATLAS     : v{(v is null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}")}");
        sb.AppendLine();
        if (rawMode)
        {
            sb.AppendLine("RAW MODE — you turned on \"Send raw, unfiltered data\" in Settings. Every line the");
            sb.AppendLine("server sent back during each probe below is included as-is, with NO filtering or");
            sb.AppendLine("masking. This can include player names, BattlEye GUIDs and IP addresses. Only send");
            sb.AppendLine("this file to someone you actually know and trust with that data.");
        }
        else
        {
            sb.AppendLine("Server diagnostic output only. Each probe below keeps ONLY lines that match its own");
            sb.AppendLine("expected output (e.g. 'Server load:' lines for a performance probe) — anything else");
            sb.AppendLine("the server said during the listening window (admin logins, chat, other notices, no");
            sb.AppendLine("matter what they contain) is discarded, not just masked. Any IP address, BattlEye");
            sb.AppendLine("GUID or Steam ID that still turns up in a kept line is masked too. You can read the");
            sb.AppendLine("whole file before sending it on.");
        }
        sb.AppendLine();

        // Several of these are "#" SERVER commands, which answer asynchronously on the message stream rather
        // than as a command reply — the v0.4.10 report lost #mpmissions entirely by only subscribing around
        // the #monitords call. Subscribe once for the whole run and collect per probe instead.
        //
        // v0.4.11 filtered by BLACKLISTING known player-event line shapes ("Player #", "connected", ...) and
        // masking the rest. A real report then leaked an admin login line (no blacklisted word in it) and a
        // BattlEye "<name> uses modified data file" line (a real player name, no blacklisted word either) —
        // proof a blacklist can never anticipate every message shape BattlEye can emit. Flipped to an
        // ALLOW-list instead: every probe below only keeps lines matching ITS OWN expected output; anything
        // else is discarded regardless of content.
        // Raw mode keeps everything, unmasked — the user explicitly opted into that in Settings. Filtered
        // mode (default) masks what's kept and the per-probe allow-lists below decide what's kept at all.
        Func<string, bool> keepAll = _ => true;
        var inbox = new List<string>();
        var discarded = 0;
        using (messages.Subscribe(line =>
        {
            // Always log the REDACTED form here regardless of rawMode — rawMode only controls what goes into
            // the on-disk report the user explicitly opted into; Serilog output must stay masked either way.
            Log.Verbose("Diagnostics: RCON message received (redacted): {Line}", Redact(line));
            lock (inbox) { inbox.Add(rawMode ? line : Redact(line)); }
        }))
        {
            // "<console>,<rcon>" seconds; 0 for the console leg keeps the server window quiet.
            discarded += await ProbeAsync(sb, send, inbox, "#monitords 0,1", perfWindow,
                "Server performance reporting to RCON (2.22+). Expected: periodic 'Server load:' lines.",
                rawMode ? keepAll : IsMonitorLine).ConfigureAwait(false);

            // Stop the reporting again so an opted-in user is not left with a chatty server forever. Nothing
            // relevant is ever expected back from this one in filtered mode.
            discarded += await ProbeAsync(sb, send, inbox, "#monitords 0,0", TimeSpan.FromSeconds(1),
                "Stop performance reporting.", rawMode ? keepAll : (_ => false)).ConfigureAwait(false);

            // The 2.22 replacement for "missions", and the old command, so the two can be compared.
            discarded += await ProbeAsync(sb, send, inbox, "#mpmissions", TimeSpan.FromSeconds(3),
                "2.22 mission list. Compare with the 'missions' output below.",
                rawMode ? keepAll : IsMissionListLine).ConfigureAwait(false);
            discarded += await ProbeAsync(sb, send, inbox, "missions", TimeSpan.FromSeconds(3),
                "Legacy mission list (documented NOT to work with a custom -mpmissions=).",
                rawMode ? keepAll : IsMissionListLine).ConfigureAwait(false);
        }

        if (!rawMode && discarded > 0)
        {
            sb.AppendLine($"({discarded} line(s) outside each probe's expected output were discarded from " +
                          "this report — including anything about a specific player or admin.)");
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
    /// answer). Of what arrives in that window, only lines matching <paramref name="isExpected"/> — this
    /// probe's own expected output shape — are written to the report; everything else is discarded outright,
    /// regardless of what it says. Returns how many lines were discarded, so the caller can disclose a total.
    /// </summary>
    private static async Task<int> ProbeAsync(StringBuilder sb, Func<string, Task<string>> send,
        List<string> inbox, string command, TimeSpan window, string why, Func<string, bool> isExpected)
    {
        lock (inbox) inbox.Clear();

        Log.Debug("Diagnostics: probe {Command} starting.", command);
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

        int discarded;
        int keptCount;
        lock (inbox)
        {
            var kept = inbox.Where(isExpected).ToList();
            keptCount = kept.Count;
            discarded = inbox.Count - kept.Count;
            sb.AppendLine($"async output ({window.TotalSeconds:0}s window):");
            if (kept.Count == 0) sb.AppendLine("  (nothing received)");
            else foreach (var l in kept.Take(40)) sb.AppendLine("  " + l);
        }
        sb.AppendLine();
        // Metadata only (counts) — no message content, so this is safe regardless of rawMode.
        Log.Debug("Diagnostics: probe {Command} finished: kept {Kept}, discarded {Discarded}.", command, keptCount, discarded);
        return discarded;
    }

    /// <summary>The confirmed "#monitords" performance line shape (see docs/arma-2.22-support-plan.md).</summary>
    private static bool IsMonitorLine(string line) =>
        line.StartsWith("Server load:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The confirmed "missions" / "#mpmissions" output shape: a "Missions on server" header line, followed by
    /// bare mission identifiers — always "author.map[.pbo]" (e.g. "CodeNamedDom.AlFallujah" or
    /// "CodeNamedDom.AlFallujah.pbo"), so at least one dot is required. Deliberately narrow: a line with
    /// spaces (chat, admin notices, BattlEye warnings) never matches, and neither does a stray single word
    /// with no dot, however either is worded.
    /// </summary>
    private static bool IsMissionListLine(string line) =>
        line.StartsWith("Missions on server", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(line, @"^[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+)+$");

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
