using Atlas.Core.Models;
using Serilog;

namespace Atlas.Core.Services;

/// <summary>
/// Keeps the shared RCON session connected whenever a BattlEye-enabled server is running, without the user
/// having to press Connect on the Dashboard or RCON page.
/// </summary>
public interface IRconAutoConnectService
{
    /// <summary>Begins watching server state. Safe to call once at startup.</summary>
    void Start();
}

/// <inheritdoc cref="IRconAutoConnectService"/>
public sealed class RconAutoConnectService : IRconAutoConnectService, IDisposable
{
    private readonly IServerProcessService _server;
    private readonly IBattlEyeRconClient _rcon;
    private readonly IProfileService _profiles;
    private readonly List<IDisposable> _subs = new();

    /// <summary>Set while a connect attempt loop is in flight, so overlapping state events don't stack.</summary>
    private bool _connecting;

    public RconAutoConnectService(IServerProcessService server, IBattlEyeRconClient rcon,
        IProfileService profiles)
    {
        _server = server;
        _rcon = rcon;
        _profiles = profiles;
    }

    public void Start()
    {
        // BehaviorSubject, so this also fires for a server that is already running (including one ATLAS
        // re-attached to at startup).
        _subs.Add(_server.StateChanged.Subscribe(s =>
        {
            if (s == ServerState.Running) _ = TryConnectAsync();
        }));
    }

    private async Task TryConnectAsync()
    {
        if (_connecting) return;
        if (_rcon.State == RconState.Connected) return;

        var p = _profiles.ActiveProfile;
        // Nothing to connect to without BattlEye and a password — this is the normal case for a profile that
        // does not use RCON, so it is not worth a warning.
        if (p is not { EnableBattlEye: true } || string.IsNullOrWhiteSpace(p.RconPassword)) return;

        _connecting = true;
        try
        {
            // The server reports Running before BattlEye has finished opening its RCON listener, so the first
            // attempt usually fails. Retry for roughly a minute before giving up quietly.
            for (var attempt = 0; attempt < 6; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (_rcon.State == RconState.Connected) return;
                if (_server.CurrentState != ServerState.Running) return;   // server went away mid-retry

                try
                {
                    if (await _rcon.ConnectAsync("127.0.0.1", p.RconPort, p.RconPassword).ConfigureAwait(false))
                    {
                        Log.Information("RCON auto-connected on 127.0.0.1:{Port}.", p.RconPort);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "RCON auto-connect attempt {Attempt} failed.", attempt + 1);
                }
            }
            Log.Information("RCON auto-connect gave up after several attempts on port {Port}.", p.RconPort);
        }
        finally
        {
            _connecting = false;
        }
    }

    public void Dispose()
    {
        foreach (var s in _subs) { try { s.Dispose(); } catch { /* ignore */ } }
        _subs.Clear();
    }
}
