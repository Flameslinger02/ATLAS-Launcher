using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlas.Core.Models;
using Serilog;

namespace Atlas.Core.Services;

/// <inheritdoc cref="ISteamCmdService"/>
public sealed class SteamCmdService : ISteamCmdService
{
    // Single shared HttpClient for the lifetime of the app (no per-call disposal).
    private static readonly HttpClient Http = new();

    private const string GetPublishedFileDetailsUrl =
        "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    // Substrings (matched case-insensitively) that indicate SteamCMD is waiting for a Steam Guard code.
    private static readonly string[] SteamGuardPrompts =
    [
        "steam guard",
        "two-factor",
        "two factor",
    ];

    // Substrings (case-insensitive) that indicate SteamCMD is waiting for an account PASSWORD — i.e. there
    // is no cached session. ATLAS never sends a password, so detecting this lets the (interactive) mod
    // download path fail fast with a clear "log in first" message instead of blocking on stdin forever.
    private static readonly string[] PasswordPrompts =
    [
        "password:",
    ];

    private readonly ISettingsService _settings;

    public SteamCmdService(ISettingsService settings) => _settings = settings;

    // ------------------------------------------------------------------ availability / path

    public async Task<string> GetSteamCmdPathAsync()
    {
        var configured = _settings.Settings.SteamCmdPath;
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
            return configured;
        return await Task.FromResult(Path.Combine(AppConstants.SteamCmdDirectory, "steamcmd.exe")).ConfigureAwait(false);
    }

    public async Task<bool> IsSteamCmdAvailableAsync()
    {
        var path = await GetSteamCmdPathAsync().ConfigureAwait(false);
        return File.Exists(path);
    }

    // ------------------------------------------------------------------ download / install

    public async Task DownloadSteamCmdAsync(IProgress<(string message, int percent)> progress, CancellationToken ct)
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"steamcmd-{Guid.NewGuid():N}.zip");
        try
        {
            progress.Report(("Downloading SteamCMD…", 0));

            using (var resp = await Http.GetAsync(AppConstants.SteamCmdDownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength;

                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(tempZip);

                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total is > 0)
                    {
                        var pct = (int)(received * 100 / total.Value);
                        progress.Report(("Downloading SteamCMD…", pct));
                    }
                }
            }

            progress.Report(("Extracting SteamCMD…", 100));
            Directory.CreateDirectory(AppConstants.SteamCmdDirectory);
            ZipFile.ExtractToDirectory(tempZip, AppConstants.SteamCmdDirectory, overwriteFiles: true);

            var exePath = Path.Combine(AppConstants.SteamCmdDirectory, "steamcmd.exe");
            _settings.Settings.SteamCmdPath = exePath;
            await _settings.SaveAsync().ConfigureAwait(false);

            progress.Report(("SteamCMD installed.", 100));
            Log.Information("SteamCMD installed at {Path}", exePath);
        }
        catch (OperationCanceledException)
        {
            Log.Warning("SteamCMD download cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to download/extract SteamCMD.");
            throw;
        }
        finally
        {
            TryDeleteFile(tempZip);
        }
    }

    // ------------------------------------------------------------------ server / mod updates

    public async Task UpdateServerAsync(string installPath, bool profilingBranch, IProgress<string> progress,
        CancellationToken ct, Func<CancellationToken, Task<string?>>? steamGuardProvider = null)
    {
        // Update the app that is ACTUALLY installed here, so this is a real in-place update and never installs a
        // different app on top of an existing one (which corrupts it). A folder containing the game client
        // (arma3_x64.exe) is the Arma 3 GAME (107410) — the dedicated server ships with the game, so update the
        // game in place; a server-only or empty folder gets the standalone dedicated server (233780).
        var isGame = ArmaInstallLocator.LooksLikeGameInstall(installPath);
        var appId = isGame ? AppConstants.Arma3GameAppId : AppConstants.Arma3ServerAppId;

        var login = GetSavedUsername() is { Length: > 0 } user ? user : "anonymous";

        var args = new List<string>
        {
            "+force_install_dir", installPath,
            "+login", login,
            "+app_update", appId,
        };
        // The "profiling" performance beta is published under the standalone dedicated-server app only.
        if (profilingBranch && !isGame)
        {
            args.Add("-beta");
            args.Add("profiling");
        }
        args.Add("validate");
        args.Add("+quit");

        Log.Information("Updating Arma 3 (app {AppId}, profiling={Profiling}) in place at {Path}.",
            appId, profilingBranch && !isGame, installPath);
        await RunSteamCmdAsync(args, progress, ct, steamGuardProvider).ConfigureAwait(false);
    }

    public Task UpdateModAsync(ulong workshopId, string stagingPath, string steamLogin, IProgress<string> progress,
        CancellationToken ct, Func<CancellationToken, Task<string?>>? steamGuardProvider = null)
        => UpdateModsAsync(new[] { workshopId }, stagingPath, steamLogin, progress, ct, steamGuardProvider);

    public async Task UpdateModsAsync(IEnumerable<ulong> workshopIds, string stagingPath, string steamLogin,
        IProgress<string> progress, CancellationToken ct,
        Func<CancellationToken, Task<string?>>? steamGuardProvider = null,
        IProgress<WorkshopItemProgress>? itemProgress = null)
    {
        var ids = workshopIds.ToList();
        if (ids.Count == 0)
        {
            progress.Report("No mods to update.");
            return;
        }

        var login = string.IsNullOrWhiteSpace(steamLogin) ? "anonymous" : steamLogin;

        var args = new List<string>
        {
            "+force_install_dir", stagingPath,
            "+login", login,
        };
        // Batch every item into one session (single login, single client spin-up).
        foreach (var id in ids)
        {
            args.Add("+workshop_download_item");
            args.Add(AppConstants.Arma3WorkshopAppId);
            args.Add(id.ToString());
            args.Add("validate");
        }
        args.Add("+quit");

        // Watch for the pump's "not logged in" marker (SteamCMD asked for a password we can't supply through
        // a pipe) so the caller can run a login and retry instead of silently downloading nothing.
        var loginRequired = false;
        var sink = new InlineProgress<string>(line =>
        {
            if (line.Contains("Not logged in to Steam", StringComparison.OrdinalIgnoreCase)) loginRequired = true;
            progress.Report(line);
        });

        Log.Information("Downloading {Count} Workshop item(s) (app {AppId}) into {Path}.",
            ids.Count, AppConstants.Arma3WorkshopAppId, stagingPath);
        Log.Debug("Workshop item(s) in this batch: {Ids}", string.Join(", ", ids));
        var tracker = itemProgress is null ? null : new WorkshopBatchTracker(itemProgress);
        await RunSteamCmdAsync(args, sink, ct, steamGuardProvider, tracker).ConfigureAwait(false);
        if (loginRequired) throw new SteamLoginRequiredException();
    }

    /// <summary>
    /// Turns SteamCMD's own log lines into per-item events (formats VERIFIED from a real 40-item run, 2026-11-30):
    /// console_log "Downloading item {id} ..." and "Success. Downloaded item {id} to "…" ({n} bytes)";
    /// workshop_log "Download item {id} result : {result}" (anything but OK = failed); content_log
    /// "update started : download 0/{x}, …, stage 0/{y}" = bytes the current item will write. SteamCMD logs NO
    /// progress inside an item, so the Downloading estimate samples the process's disk-write counter every 2 s
    /// against that stage size (SteamCMD preallocates, so folder sizes are useless for this).
    /// </summary>
    private sealed class WorkshopBatchTracker(IProgress<WorkshopItemProgress> sink)
    {
        private static readonly Regex Started = new(@"Downloading item (\d+) \.\.\.");
        private static readonly Regex Succeeded = new(@"Success\. Downloaded item (\d+) .*\((\d+) bytes\)");
        private static readonly Regex Result = new(@"Download item (\d+) result : (.+)$");
        private static readonly Regex Stage = new(@"update started : download \d+/\d+,.*stage \d+/(\d+)");

        private readonly object _gate = new();
        private readonly HashSet<ulong> _failed = new();
        private Process? _proc;
        private ulong _current;
        private long _stage;
        private ulong _writesAtStage;
        // content_log and console_log are read by separate watchers, so the next item's stage line can be processed
        // before its "Downloading item" line (16 of 17 were within the same second in a real run). The stage line
        // names no item, so one that can't belong to the current item is held here until the next item starts.
        private long _pendingStage;
        private ulong _pendingWrites;

        public void Attach(Process proc, CancellationToken ct)
        {
            lock (_gate) _proc = proc;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        Sample();
                    }
                }
                catch (OperationCanceledException) { /* run finished */ }
                catch (Exception ex) { Log.Debug(ex, "Workshop progress sampler stopped."); }
            }, CancellationToken.None);
        }

        public void OnLogLine(string log, string line)
        {
            Match m;
            if (log == "console_log" && (m = Succeeded.Match(line)).Success)
            {
                var id = ulong.Parse(m.Groups[1].Value);
                lock (_gate) { if (_current == id) { _current = 0; _stage = 0; } }
                sink.Report(new WorkshopItemProgress(id, WorkshopItemState.Succeeded, long.Parse(m.Groups[2].Value)));
            }
            else if (log == "console_log" && (m = Started.Match(line)).Success)
            {
                var id = ulong.Parse(m.Groups[1].Value);
                lock (_gate)
                {
                    _current = id;
                    _stage = _pendingStage;
                    _writesAtStage = _pendingWrites;
                    _pendingStage = 0;
                }
                sink.Report(new WorkshopItemProgress(id, WorkshopItemState.Started));
            }
            else if (log == "workshop_log" && (m = Result.Match(line)).Success)
            {
                var id = ulong.Parse(m.Groups[1].Value);
                var result = m.Groups[2].Value.Trim();
                if (result.Equals("OK", StringComparison.OrdinalIgnoreCase)) return;
                bool first;
                lock (_gate) first = _failed.Add(id);
                if (first) sink.Report(new WorkshopItemProgress(id, WorkshopItemState.Failed, Detail: result));
            }
            else if (log == "content_log" && (m = Stage.Match(line)).Success)
            {
                var stage = long.Parse(m.Groups[1].Value);
                lock (_gate)
                {
                    var writes = _proc is null ? 0 : WriteBytes(_proc);
                    // The current item already has its stage (or none is running): this line is the next item's.
                    if (_current == 0 || _stage > 0) { _pendingStage = stage; _pendingWrites = writes; }
                    else { _stage = stage; _writesAtStage = writes; }
                }
            }
        }

        private void Sample()
        {
            ulong id; long stage; ulong start; Process? proc;
            lock (_gate) { id = _current; stage = _stage; start = _writesAtStage; proc = _proc; }
            if (id == 0 || stage <= 0 || proc is null) return;
            var now = WriteBytes(proc);
            if (now == 0) return;   // counter unavailable (process gone)
            var written = now > start ? (long)(now - start) : 0;
            sink.Report(new WorkshopItemProgress(id, WorkshopItemState.Downloading, Math.Min(written, stage), stage));
        }

        private static ulong WriteBytes(Process proc)
        {
            try { return GetProcessIoCounters(proc.Handle, out var c) ? c.WriteTransferCount : 0; }
            catch { return 0; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters counters);

    // ------------------------------------------------------------------ staleness

    public async Task<bool> IsModUpToDateAsync(ArmaModEntry mod, string stagingPath)
    {
        var info = await GetWorkshopModInfoAsync(mod.WorkshopId).ConfigureAwait(false);
        if (info is null)
        {
            Log.Debug("Staleness check for {Id} inconclusive (no metadata) — assuming up to date.", mod.WorkshopId);
            return true; // cannot determine — assume up to date
        }
        var upToDate = mod.LastUpdated >= info.TimeUpdated;
        Log.Debug("Staleness check for {Id}: local={Local:u}, remote={Remote:u} → {Result}.",
            mod.WorkshopId, mod.LastUpdated, info.TimeUpdated, upToDate ? "up to date" : "outdated");
        return upToDate;
    }

    // ------------------------------------------------------------------ credentials

    public string? GetSavedUsername()
    {
        var user = _settings.Settings.SteamUsername;
        return string.IsNullOrWhiteSpace(user) ? null : user;
    }

    public void SaveUsername(string username)
    {
        _settings.Settings.SteamUsername = username ?? string.Empty;
        // Fire-and-forget persist; SaveAsync logs and never throws.
        _ = _settings.SaveAsync();
    }

    public async Task<bool> LoginAsync(string username, string password, IProgress<string> progress,
        CancellationToken ct, Func<CancellationToken, Task<string?>>? steamGuardProvider = null)
    {
        username = (username ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(username))
            throw new ArgumentException("A Steam username is required.", nameof(username));

        // Non-interactive login: the password is passed to SteamCMD for THIS run only and is never stored or
        // logged. SteamCMD caches a session token on success, so later hidden runs (mod download/update) need
        // no credentials. A Steam Guard code, if required, is answered via the same stdin handler used by mods.
        var args = new List<string> { "+login", username };
        if (!string.IsNullOrEmpty(password)) args.Add(password);
        args.Add("+quit");

        var sawSuccess = false;
        var sawFailure = false;
        var sink = new InlineProgress<string>(line =>
        {
            if (line.Contains("Waiting for user info", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Logged in OK", StringComparison.OrdinalIgnoreCase))
                sawSuccess = true;
            if (line.Contains("FAILED login", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Login Failure", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("code mismatch", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Invalid Login", StringComparison.OrdinalIgnoreCase) ||
                // Real SteamCMD output (seen 2026-11-30): "ERROR (Invalid Password)", and for an unapproved
                // mobile-authenticator sign-in "Timed out waiting for confirmation." then "ERROR (Timeout)".
                // The ERROR text often lands on the SAME line as "Logging in user '…' to Steam Public...", so
                // match it anywhere in the line. Any "ERROR (...)" during a login run means it did not log in.
                line.Contains("Invalid Password", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("timed out waiting for confirmation", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ERROR (", StringComparison.OrdinalIgnoreCase))
                sawFailure = true;
            progress.Report(line);
        });

        // Bound the run so a prompt SteamCMD can't surface through the pipe can't hang us forever. The limit
        // starts once SteamCMD actually runs: waiting behind another SteamCMD task must not time the login out.
        Log.Information("Logging in to Steam as {User} via SteamCMD.", username);  // password is never logged
        try
        {
            await RunSteamCmdAsync(args, sink, ct, steamGuardProvider, runTimeout: TimeSpan.FromMinutes(3))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;   // user cancelled
            progress.Report("✖ Login timed out — no response from Steam (check your password / Steam Guard).");
            return false;
        }

        // SteamCMD's success line can race the pipe closing, so treat "no explicit failure" as success — a
        // wrong password or Steam Guard code prints a clear FAILED / mismatch line first.
        var ok = sawSuccess || !sawFailure;
        if (ok) SaveUsername(username);
        return ok;
    }

    /// <summary>An <see cref="IProgress{T}"/> whose callback runs inline on the caller's thread (unlike
    /// <see cref="Progress{T}"/>, which posts asynchronously), so a flag set in the callback is observable
    /// as soon as the producing pump has finished.</summary>
    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _on;
        public InlineProgress(Action<T> on) => _on = on;
        public void Report(T value) => _on(value);
    }

    public void ClearSavedCredentials()
    {
        _settings.Settings.SteamUsername = string.Empty;
        _ = _settings.SaveAsync();

        try
        {
            var dir = AppConstants.SteamCmdDirectory;
            if (!Directory.Exists(dir)) return;

            // SteamCMD caches the session token under config/ and as *.vdf / ssfn* token files.
            var configDir = Path.Combine(dir, "config");
            if (Directory.Exists(configDir))
                Directory.Delete(configDir, recursive: true);

            foreach (var file in Directory.EnumerateFiles(dir, "*.vdf", SearchOption.AllDirectories))
                TryDeleteFile(file);
            foreach (var file in Directory.EnumerateFiles(dir, "ssfn*", SearchOption.AllDirectories))
                TryDeleteFile(file);

            Log.Information("Cleared saved Steam credentials and cached login tokens.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Best-effort clear of SteamCMD cached login files failed.");
        }
    }

    // ------------------------------------------------------------------ Steam Web API

    public async Task<WorkshopModInfo?> GetWorkshopModInfoAsync(ulong workshopId, CancellationToken ct = default)
    {
        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("itemcount", "1"),
                new("publishedfileids[0]", workshopId.ToString()),
            };
            using var content = new FormUrlEncodedContent(form);
            using var resp = await Http.PostAsync(GetPublishedFileDetailsUrl, content, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("response", out var response) ||
                !response.TryGetProperty("publishedfiledetails", out var details) ||
                details.ValueKind != JsonValueKind.Array ||
                details.GetArrayLength() == 0)
            {
                Log.Warning("Workshop metadata response had no details for item {Id}.", workshopId);
                return null;
            }

            var item = details[0];

            // result 1 = OK; 9 = missing/private/deleted.
            if (item.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Number && result.GetInt32() != 1)
            {
                Log.Warning("Workshop item {Id} unavailable (result={Result}).", workshopId, result.GetInt32());
                return null;
            }

            var info = new WorkshopModInfo
            {
                WorkshopId = workshopId,
                Title = GetString(item, "title"),
                Description = GetString(item, "description"),
                PreviewUrl = GetString(item, "preview_url"),
            };

            // file_size is a STRING on this endpoint.
            if (item.TryGetProperty("file_size", out var sizeEl))
            {
                var sizeStr = sizeEl.ValueKind == JsonValueKind.String ? sizeEl.GetString() : sizeEl.GetRawText();
                if (ulong.TryParse(sizeStr, out var size)) info.FileSize = size;
            }

            // time_updated is a numeric unix-epoch (seconds).
            if (item.TryGetProperty("time_updated", out var timeEl) && timeEl.ValueKind == JsonValueKind.Number)
                info.TimeUpdated = DateTimeOffset.FromUnixTimeSeconds(timeEl.GetInt64()).UtcDateTime;

            Log.Debug("Workshop metadata for {Id}: title={Title}, timeUpdated={TimeUpdated:u}, size={Size}.",
                workshopId, info.Title, info.TimeUpdated, info.FileSize);
            return info;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to fetch Workshop metadata for item {Id}.", workshopId);
            return null;
        }
    }

    // ------------------------------------------------------------------ diagnostics / tests

    public async Task<(bool ok, string message)> TestSteamCmdAsync(CancellationToken ct = default)
    {
        try
        {
            var exePath = await GetSteamCmdPathAsync().ConfigureAwait(false);
            if (!File.Exists(exePath))
                return (false, "SteamCMD is not installed. Use Download to install it.");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppConstants.SteamCmdDirectory,
            };
            psi.ArgumentList.Add("+quit");

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return (false, "Failed to start SteamCMD.");

            // First run self-updates, which can take a little while; cap the wait so the UI never hangs.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));

            // Drain stdout/stderr so the child never blocks on a full pipe; capture the tasks so they are
            // always awaited before `proc` is disposed (no use-after-dispose race / unobserved exceptions).
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (true, $"SteamCMD ran successfully (exit code {proc.ExitCode}).");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKillTree(proc);
                return (false, "SteamCMD did not exit within 2 minutes (still updating?). Try again shortly.");
            }
            finally
            {
                try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); }
                catch { /* read errors/cancellation are non-fatal for a diagnostic test */ }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Test SteamCMD failed.");
            return (false, $"SteamCMD test failed: {ex.Message}");
        }
    }

    public async Task<bool> TestApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return false;
        try
        {
            // GetSupportedAPIList returns the full API surface only when called with a valid key; an
            // invalid key yields 403 Forbidden.
            var url = "https://api.steampowered.com/ISteamWebAPIUtil/GetSupportedAPIList/v1/?key="
                      + Uri.EscapeDataString(apiKey.Trim());
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Test Steam API key failed.");
            return false;
        }
    }

    // ------------------------------------------------------------------ SteamCMD process

    /// <summary>
    /// Launches <c>steamcmd.exe</c> with the given argument list, streaming stdout/stderr line-by-line to
    /// <paramref name="progress"/>. When SteamCMD prints a Steam Guard prompt (which arrives without a
    /// trailing newline), the prompt is detected from a rolling buffer of raw stdout and the code returned
    /// by <paramref name="steamGuardProvider"/> is written to stdin.
    /// </summary>
    /// <summary>One SteamCMD run at a time, app-wide. Two runs share one SteamCMD folder (config, login cache, logs)
    /// and each login sends its own Steam mobile approval request — seen 2026-11-30: logins started from a fresh
    /// Mods page (page view models are transient, so their busy flag resets) and from Settings piled up, and
    /// approving one request didn't complete the run ATLAS was waiting on.</summary>
    private static readonly SemaphoreSlim RunGate = new(1, 1);

    /// <inheritdoc/>
    public bool IsBusy => RunGate.CurrentCount == 0;

    /// <param name="runTimeout">Optional limit on the SteamCMD run itself. It starts only once this run holds
    /// <see cref="RunGate"/>, so time spent queued behind another run never counts against it.</param>
    private async Task RunSteamCmdAsync(IReadOnlyList<string> args, IProgress<string> progress, CancellationToken ct,
        Func<CancellationToken, Task<string?>>? steamGuardProvider, WorkshopBatchTracker? tracker = null,
        TimeSpan? runTimeout = null)
    {
        if (!await RunGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            progress.Report("Another SteamCMD task is still running — waiting for it to finish…");
            Log.Information("SteamCMD run queued behind another SteamCMD run.");
            await RunGate.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (runTimeout is { } limit) runCts.CancelAfter(limit);
            await RunSteamCmdCoreAsync(args, progress, runCts.Token, steamGuardProvider, tracker).ConfigureAwait(false);
        }
        finally
        {
            RunGate.Release();
        }
    }

    private async Task RunSteamCmdCoreAsync(IReadOnlyList<string> args, IProgress<string> progress, CancellationToken ct,
        Func<CancellationToken, Task<string?>>? steamGuardProvider, WorkshopBatchTracker? tracker)
    {
        var exePath = await GetSteamCmdPathAsync().ConfigureAwait(false);
        if (!File.Exists(exePath))
            throw new FileNotFoundException("SteamCMD is not installed.", exePath);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppConstants.SteamCmdDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        // SteamCMD holds back its stdout when it is piped (seen 2026-11-30: a "password:" prompt sat unseen for
        // minutes while SteamCMD's own logs\console_log.txt already had it). So also tail that log file: it
        // catches the password prompt (stop instead of hanging) and ERROR lines that never reach the pipe.
        var consoleLog = Path.Combine(psi.WorkingDirectory, "logs", "console_log.txt");
        var consoleLogStart = TryGetLength(consoleLog);
        var connectionLog = Path.Combine(psi.WorkingDirectory, "logs", "connection_log.txt");
        var connectionLogStart = TryGetLength(connectionLog);
        // Copied into the ATLAS log at Debug (user choice, 2026-11-30) so a sent ATLAS log shows what SteamCMD
        // recorded per Workshop item, without asking the user to dig SteamCMD's own logs out of AppData.
        var mirrored = new[] { "workshop_log.txt", "content_log.txt" }
            .Select(f => (Name: Path.GetFileNameWithoutExtension(f), Path: Path.Combine(psi.WorkingDirectory, "logs", f)))
            .Select(m => (m.Name, m.Path, Start: TryGetLength(m.Path)))
            .ToList();

        // ERROR / ⚠ / "Retrying" lines can arrive from both the pipe (source 0) and SteamCMD's log files (source 1).
        // ERROR and ⚠ are reported once per run. "Retrying" can genuinely repeat, so it is counted per source and
        // reported only when one source has seen it more times than the other, i.e. each real retry shows once.
        var seen = new Dictionary<string, int[]>();
        IProgress<string> Dedup(int source) => new InlineProgress<string>(line =>
        {
            var t = line.Trim();
            var isError = t.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) || t.StartsWith('⚠');
            var isRetry = t.StartsWith("Retrying", StringComparison.OrdinalIgnoreCase);
            if (isError || isRetry)
            {
                lock (seen)
                {
                    if (!seen.TryGetValue(t, out var count)) seen[t] = count = new int[2];
                    count[source]++;
                    var duplicate = isError ? count[0] + count[1] > 1 : count[source] <= count[1 - source];
                    if (duplicate) return;
                }
            }
            progress.Report(line);
        });
        var fromPipe = Dedup(0);
        var once = Dedup(1);   // log-file watchers

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new InvalidOperationException("Failed to start SteamCMD.");

        // Read stderr line-by-line (Guard prompts come on stdout, so line buffering is fine here).
        var stderrTask = PumpStderrAsync(proc, fromPipe, ct);
        // Read stdout as a raw char stream so the no-newline Guard prompt is detected.
        // Cancelled as soon as SteamCMD exits (finally below) or the run is cancelled. It also closes an open Steam
        // Guard box: otherwise a box left open after SteamCMD exited (phone approval, timeout, Cancel) kept the
        // stdout pump, and with it the one-at-a-time RunGate, waiting until the user dismissed it.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stdoutTask = PumpStdoutAsync(proc, fromPipe, ct, steamGuardProvider, watchCts.Token);
        tracker?.Attach(proc, watchCts.Token);
        var watchTask = Task.WhenAll(new[]
            {
                WatchConsoleLogAsync(proc, consoleLog, consoleLogStart, once, watchCts.Token, tracker),
                WatchConnectionLogAsync(connectionLog, connectionLogStart, once, watchCts.Token),
            }
            .Concat(mirrored.Select(m => MirrorLogAsync(m.Name, m.Path, m.Start, watchCts.Token, tracker))));

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }
        finally
        {
            // Always await the reader pumps before `proc` is disposed — even on cancellation — so they
            // never read from disposed stream handles (use-after-dispose race / unobserved exceptions).
            watchCts.Cancel();
            try { await Task.WhenAll(stdoutTask, stderrTask, watchTask).ConfigureAwait(false); }
            catch { /* pump exceptions are already logged; cancellation is expected on the cancel path */ }
        }

        // Exit code is unreliable across SteamCMD versions — callers corroborate with on-disk verification.
        Log.Information("SteamCMD exited with code {Code}.", proc.ExitCode);
    }

    private const string NotLoggedInMessage =
        "⚠ Not logged in to Steam — use \"Log in to Steam\" first (no cached session).";

    private static readonly Regex ConsoleLogTimestamp = new(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\]\s?");

    /// <summary>Tails SteamCMD's own <c>logs\console_log.txt</c> from <paramref name="offset"/> while the process
    /// runs. Logs every line at Verbose, forwards ERROR lines, and stops SteamCMD when it sits at a bare
    /// <c>password:</c> prompt (no cached login) — reported with <see cref="NotLoggedInMessage"/> so callers raise
    /// their usual "log in first" flow.</summary>
    private static async Task WatchConsoleLogAsync(Process proc, string logPath, long offset, IProgress<string> progress,
        CancellationToken ct, WorkshopBatchTracker? tracker = null)
    {
        var stopped = false;
        var inputClosed = false;
        try
        {
            await TailNewLinesAsync(logPath, offset,
                async line =>
                {
                    if (IsFiveCharCode(line)) return;          // never log an echoed Steam Guard code
                    Log.Verbose("SteamCMD console_log: {Line}", RedactSteamLine(line));
                    tracker?.OnLogLine("console_log", line);
                    // SteamCMD is shutting down: nothing more can be typed. Seen 2026-11-30: after a phone-approved
                    // login it logged "Unloading Steam API... OK" yet only exited 16 s later — most likely a code
                    // prompt still waiting on its input, released when the user answered the code box. Closing
                    // input here lets it exit straight away now that the notice no longer opens a code box.
                    if (!inputClosed && line.TrimStart().StartsWith("Unloading Steam API", StringComparison.OrdinalIgnoreCase))
                    {
                        inputClosed = true;
                        try { proc.StandardInput.Close(); } catch { /* already closed */ }
                        Log.Debug("SteamCMD is shutting down; closed its input so a pending prompt can't hold it open.");
                    }
                    var t = line.TrimStart();
                    if (t.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
                        t.StartsWith("Retrying", StringComparison.OrdinalIgnoreCase))
                        progress.Report(RedactSteamLine(line));
                    if (!stopped && IsBarePasswordPrompt(line)) { stopped = true; await StopAtPasswordPromptAsync(); }
                },
                // The prompt is written without a newline, so it can sit in the partial line indefinitely.
                async partial =>
                {
                    if (!stopped && IsBarePasswordPrompt(partial)) { stopped = true; await StopAtPasswordPromptAsync(); }
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* run finished */ }
        catch (Exception ex) { Log.Debug(ex, "SteamCMD console_log watcher stopped early."); }

        async Task StopAtPasswordPromptAsync()
        {
            Log.Warning("SteamCMD is waiting for a Steam password (no cached login); stopping it.");
            progress.Report(NotLoggedInMessage);
            try { proc.StandardInput.Close(); } catch { /* already closed */ }
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(ct);
            grace.CancelAfter(TimeSpan.FromSeconds(5));
            try { await proc.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* still running — kill below */ }
            bool exited;
            try { exited = proc.HasExited; } catch (InvalidOperationException) { exited = true; }
            if (!exited) TryKillTree(proc);
        }

        static bool IsBarePasswordPrompt(string s) => s.Trim().Equals("password:", StringComparison.OrdinalIgnoreCase);

        static bool IsFiveCharCode(string s)
        {
            var t = s.Trim();
            return t.Length == 5 && t.All(char.IsLetterOrDigit);
        }
    }

    private const string MobileApprovalMessage =
        "⚠ Steam is waiting for you to approve this sign-in in the Steam mobile app. Approve it there, or enter " +
        "the code from the app's Steam Guard tab if ATLAS asks for one.";

    /// <summary>Tails SteamCMD's <c>logs\connection_log.txt</c>. While a Steam Mobile authenticator sign-in waits for
    /// approval, SteamCMD logs "Waiting for confirmation" there every few seconds and nowhere else (seen
    /// 2026-11-30) — report <see cref="MobileApprovalMessage"/> once so the user knows to act. Lines are not logged
    /// (they carry server and LAN addresses and are very noisy).</summary>
    private static async Task WatchConnectionLogAsync(string logPath, long offset, IProgress<string> progress,
        CancellationToken ct)
    {
        var hinted = false;
        try
        {
            await TailNewLinesAsync(logPath, offset,
                line =>
                {
                    if (!hinted && line.Contains("Waiting for confirmation", StringComparison.OrdinalIgnoreCase))
                    {
                        hinted = true;
                        Log.Information("SteamCMD is waiting for Steam mobile app approval of this sign-in.");
                        progress.Report(MobileApprovalMessage);
                    }
                    return Task.CompletedTask;
                },
                _ => Task.CompletedTask,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* run finished */ }
        catch (Exception ex) { Log.Debug(ex, "SteamCMD connection_log watcher stopped early."); }
    }

    /// <summary>Copies each new line of a SteamCMD log file into the ATLAS log at Debug as
    /// <c>SteamCMD {name}: …</c> for the length of the run.</summary>
    private static async Task MirrorLogAsync(string name, string logPath, long offset, CancellationToken ct,
        WorkshopBatchTracker? tracker = null)
    {
        try
        {
            await TailNewLinesAsync(logPath, offset,
                line =>
                {
                    Log.Debug("SteamCMD {LogName}: {Line}", name, RedactSteamLine(line));
                    tracker?.OnLogLine(name, line);
                    return Task.CompletedTask;
                },
                _ => Task.CompletedTask,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Debug(ex, "SteamCMD {LogName} mirror stopped early.", name); }
    }

    /// <summary>Polls a SteamCMD log file every 500 ms from <paramref name="offset"/>, calling
    /// <paramref name="onLine"/> for each new complete line (timestamp prefix removed, blank lines skipped) and
    /// <paramref name="onPartial"/> with the trailing line that has no newline yet. When cancelled (SteamCMD has
    /// exited) it reads the file ONE more time and returns — SteamCMD writes its final lines (e.g.
    /// "ERROR (Timeout)") a moment before exiting, which a plain stop-on-cancel would miss.</summary>
    private static async Task TailNewLinesAsync(string path, long offset, Func<string, Task> onLine,
        Func<string, Task> onPartial, CancellationToken ct)
    {
        var pending = string.Empty;
        var final = false;
        // One decoder for the whole tail, so a UTF-8 character split across two reads decodes correctly
        // (decoding each read on its own turned "café" into "caf" + two U+FFFD).
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[64 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        while (true)
        {
            try { await Task.Delay(500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { final = true; }

            var chunk = ReadNew();
            if (chunk.Length > 0)
            {
                var lines = (pending + chunk).Split('\n');
                pending = lines[^1];
                foreach (var raw in lines[..^1]) await Emit(raw).ConfigureAwait(false);
            }

            if (final)
            {
                await Emit(pending).ConfigureAwait(false);   // the run is over: a trailing partial line is complete
                return;
            }
            if (chunk.Length > 0) await onPartial(pending).ConfigureAwait(false);
        }

        string ReadNew()
        {
            try
            {
                if (!File.Exists(path)) return string.Empty;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < offset)
                {
                    // Truncated or rotated since the run started: start over, dropping the old partial line.
                    offset = 0;
                    pending = string.Empty;
                    decoder.Reset();
                }
                if (fs.Length == offset) return string.Empty;
                var fromStart = offset == 0;
                fs.Seek(offset, SeekOrigin.Begin);
                var text = new StringBuilder();
                int n;
                while ((n = fs.Read(bytes, 0, bytes.Length)) > 0)
                {
                    text.Append(chars, 0, decoder.GetChars(bytes, 0, n, chars, 0, flush: false));
                    offset += n;
                }
                if (fromStart && text.Length > 0 && text[0] == '﻿') text.Remove(0, 1);   // UTF-8 BOM
                return text.ToString();
            }
            catch (IOException) { return string.Empty; }
        }

        Task Emit(string raw)
        {
            var line = ConsoleLogTimestamp.Replace(raw.TrimEnd('\r'), string.Empty);
            return string.IsNullOrWhiteSpace(line) ? Task.CompletedTask : onLine(line);
        }
    }

    // "Two-factor code: AB12C" / "Steam Guard code:AB12C": a code echoed on the same line as its prompt.
    private static readonly Regex EchoedGuardCode = new(@"(code:\s*)[A-Za-z0-9]{5}\b", RegexOptions.IgnoreCase);
    // SteamID3, e.g. "[U:1:166909946]" in workshop_log: it identifies the Steam account, and users send ATLAS logs.
    private static readonly Regex SteamId3 = new(@"\[U:\d:\d+\]");

    /// <summary>Removes a Steam Guard code echoed after its prompt and the account's SteamID3 from a SteamCMD
    /// line before it is written to the ATLAS log or forwarded as progress.</summary>
    private static string RedactSteamLine(string line) =>
        SteamId3.Replace(EchoedGuardCode.Replace(line, "$1[redacted]"), "[U:…]");

    private static long TryGetLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static async Task PumpStdoutAsync(Process proc, IProgress<string> progress, CancellationToken ct,
        Func<CancellationToken, Task<string?>>? steamGuardProvider, CancellationToken guardCt)
    {
        var reader = proc.StandardOutput;
        var buffer = new char[1024];
        var line = new StringBuilder();
        var rolling = new StringBuilder();

        try
        {
            // If no Guard-code provider was supplied, signal EOF on stdin up front so SteamCMD never
            // blocks waiting for interactive input it will not receive (which would stall WaitForExit).
            if (steamGuardProvider is null) TryCloseStdin(proc);

            int read;
            while ((read = await reader.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        ReportLine(line.ToString());
                        line.Clear();
                    }
                    else if (c != '\r')
                    {
                        line.Append(c);
                    }
                }

                // Maintain a small rolling buffer to catch a prompt emitted without a newline.
                rolling.Append(buffer, 0, read);
                if (rolling.Length > 4096) rolling.Remove(0, rolling.Length - 4096);

                if (steamGuardProvider is not null && IsSteamGuardPrompt(rolling.ToString()))
                {
                    rolling.Clear();
                    line.Clear();
                    progress.Report("Steam Guard code required…");
                    string? code;
                    try { code = await steamGuardProvider(guardCt).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { code = null; }
                    if (!string.IsNullOrEmpty(code) && !guardCt.IsCancellationRequested)
                    {
                        await proc.StandardInput.WriteLineAsync(code).ConfigureAwait(false);
                        await proc.StandardInput.FlushAsync().ConfigureAwait(false);
                    }
                }
                else if (steamGuardProvider is not null && IsPasswordPrompt(rolling.ToString()))
                {
                    // No cached Steam session: SteamCMD wants a password, which ATLAS never sends. Close
                    // stdin so SteamCMD fails immediately instead of blocking WaitForExit forever.
                    rolling.Clear();
                    line.Clear();
                    progress.Report(NotLoggedInMessage);
                    TryCloseStdin(proc);
                }
            }

            if (line.Length > 0) ReportLine(line.ToString());
        }
        catch (OperationCanceledException)
        {
            // Cancellation handled by the caller (process is killed there).
        }
        catch (System.IO.IOException)
        {
            // SteamCMD closed the pipe as it exited — a normal end-of-stream on Windows, not an error.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error reading SteamCMD stdout.");
        }
        finally
        {
            // Reading is done → no more input will be written; send EOF so a stdin-blocked child can exit.
            TryCloseStdin(proc);
        }

        void ReportLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // Defense-in-depth: SteamCMD can echo the typed Steam Guard code back on stdout. A bare
            // 5-character alphanumeric line is the two-factor code format — never forward it to the
            // progress stream (a caller may persist progress). See the remarks on ISteamCmdService.
            if (IsLikelySteamGuardCode(text)) { progress.Report("[redacted Steam Guard code]"); return; }
            text = RedactSteamLine(text);
            Log.Verbose("SteamCMD stdout: {Line}", text);
            progress.Report(text);
        }

        static void TryCloseStdin(Process p)
        {
            try { p.StandardInput.Close(); } catch { /* already closed/disposed */ }
        }

        static bool IsLikelySteamGuardCode(string text)
        {
            var t = text.Trim();
            if (t.Length != 5) return false;
            foreach (var c in t) if (!char.IsLetterOrDigit(c)) return false;
            return true;
        }
    }

    private static async Task PumpStderrAsync(Process proc, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    Log.Verbose("SteamCMD stderr: {Line}", line);
                    progress.Report(line);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancellation handled by the caller.
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error reading SteamCMD stderr.");
        }
    }

    private static bool IsSteamGuardPrompt(string text)
    {
        if (!SteamGuardPrompts.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase))) return false;

        // The mobile-approval notice ("This account is protected by a Steam Guard mobile authenticator. Please
        // confirm the login in the Steam Mobile app on your phone.", seen 2026-11-30) mentions "Steam Guard" but asks
        // for no input. SteamCMD holds stdout back, so it arrived after the user had approved and popped a pointless
        // code box. Only treat it as a prompt if SteamCMD then actually asks for a code.
        if (text.Contains("confirm the login in the Steam Mobile app", StringComparison.OrdinalIgnoreCase) &&
            !text.TrimEnd().EndsWith("code:", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool IsPasswordPrompt(string text)
    {
        foreach (var token in PasswordPrompts)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to kill SteamCMD process tree.");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete file {Path}.", path);
        }
    }
}
