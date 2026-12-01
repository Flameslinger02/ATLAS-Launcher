# Changelog

All notable changes to ATLAS are documented here. This project adheres to [Semantic Versioning](https://semver.org).

## [0.4.18] — 2026-11-30

### Fixed
- **Browsing for the mission folder showed no missions.** The folder picker Windows provides can't show
  files, so your .pbo missions looked missing. Browse now opens a picker that shows .pbo files and unpacked
  missions' mission.sqm. Pick any mission and its folder is used, or open a folder and press Open without
  picking a file to use that folder.
- **Unlisted Workshop mods still showed as "Workshop 1234567890".** Steam doesn't give out the names of
  unlisted or private items, so ATLAS now reads the name from the downloaded mod's own files (meta.cpp or
  mod.cpp) before asking Steam. The Mods page library list now fills in these names too.

## [0.4.17] — 2026-11-30

### Fixed
- **Mods added by Workshop ID showed as "Workshop 1234567890" instead of their name** on the profile Mods tab
  and in mod presets. ATLAS now looks up the mod's name when you add it, and fills in the names of mods
  already added this way when a profile or preset opens (from the mod library, or from the Steam Workshop).
  Saving a profile could also overwrite a mod's real name with "Workshop …"; that no longer happens.
- **Force kill could take a long time.** Pressing it while the server was already stopping (or still
  starting) waited for that to finish first. Force kill now ends the server process straight away.
- Accented characters in SteamCMD log lines copied into the ATLAS log no longer come out garbled.
- "Retrying..." from SteamCMD is shown once per retry instead of twice.

### Changed
- SteamCMD log lines copied into the ATLAS log no longer include your Steam account ID, and a Steam Guard code
  echoed after its prompt is removed. ATLAS logs are safer to send for support.

## [0.4.16] — 2026-11-30

### Fixed
- **Mod download progress was wrong.** SteamCMD reserves each mod's full size on disk before it downloads it,
  so the old "done" count and GB figure jumped around (0 of 40, then 1 of 40, then back) and sizes appeared
  long before anything had downloaded. ATLAS now reads SteamCMD's own per-mod log lines, so a mod only counts
  as done once SteamCMD says it finished, and failed mods are counted separately.
- **The Steam Guard code box appeared even after you approved the sign-in on your phone.** The "confirm the
  login in the Steam Mobile app" notice no longer opens the code box; it only opens if SteamCMD then actually
  asks for a code.
- **SteamCMD could stay open after it had finished** while waiting on a leftover code prompt. ATLAS now closes
  SteamCMD's input as soon as SteamCMD has shut down Steam.
- The update-check progress bar kept animating after the "update available" or "up to date" message had
  already appeared. It now disappears as soon as the check finishes.
- **A Steam login queued behind a mod download could fail with "Login timed out"** without ever reaching
  Steam. The 3-minute login limit now starts only once SteamCMD actually runs.
- **An open Steam Guard code box could hold up every other SteamCMD task** after SteamCMD had already
  finished (phone approval, timeout or Cancel) until you closed it. The box now closes by itself when the
  SteamCMD run ends.
- **Scheduled Update & Restart stopped the server and then waited for another SteamCMD task**, such as a mod
  download from the Mods page, leaving the server down meanwhile. It now waits for that task to finish
  before stopping the server.

### Changed
- **Mod download status line**, printed as a new line every 5 seconds: how many mods are done of the total,
  GB done of the total, how many failed, the mod currently downloading with an estimated percentage and how
  long it has been running, and the total time. The percentage is an estimate from how much SteamCMD has
  written to disk; it stops at 99% until SteamCMD confirms the mod finished.
- Progress bars have a new look, and the "checking" bar now slides instead of filling.
- SteamCMD's `workshop_log` and `content_log` are copied into the ATLAS log at Debug level, so they show on
  the Console page and in logs you send for support.

## [0.4.15] — 2026-11-30

### Fixed
- **A Steam login that timed out waiting for phone approval was reported as a success.** The next mod
  download then asked you to log in again. SteamCMD prints its error on the same line as the login text,
  and ATLAS only noticed errors at the start of a line. It also stopped reading SteamCMD's log the moment
  SteamCMD exited, so the final error could be missed. Both are fixed: any login error now fails the login.
- **Several Steam logins could run at once.** Leaving the Mods page and coming back, or logging in from
  Settings, could start a second SteamCMD while the first was still waiting. Each one sends its own approval
  request to your phone, so approving one might not finish the login ATLAS was waiting on. ATLAS now runs one
  SteamCMD task at a time; a second one waits and says so.

### Added
- **A prompt to approve the sign-in on your phone.** For accounts that use the Steam Mobile authenticator,
  ATLAS now tells you within a few seconds that Steam is waiting for approval in the mobile app. Before,
  nothing appeared until SteamCMD had already given up.
- The Steam Guard code box now says where to find the code (Steam mobile app → Steam Guard tab) and that
  approving the sign-in in the app works too.

## [0.4.14] — 2026-11-30

### Fixed
- **Mod downloads and updates could hang forever with no output** when there was no saved Steam login.
  SteamCMD stopped to ask for a password, but that prompt never reached ATLAS, so the Mods page sat on
  "Updating N mod(s)" indefinitely. ATLAS now also watches SteamCMD's own log file during every run. If it
  stops at a password prompt, ATLAS says you're not logged in, stops SteamCMD and asks you to log in.
- **A wrong Steam password was reported as a successful login.** SteamCMD's "Invalid Password" error wasn't
  recognised, so ATLAS saved the login and the next download hung (see above). Any login error now fails the
  login.
- **The server could start without most of its mods, with no warning.** If mods weren't in the mod download
  folder, deploy skipped them and the server launched anyway, so players saw only some of the mods. Starting
  from the Dashboard or a profile now lists the mods that weren't found, says which folder ATLAS looked in,
  and asks before starting. Scheduled, Discord, tray and auto-restarts can't ask, so they log an error listing
  the missing mods.

### Added
- **Download progress on the Mods page.** SteamCMD prints nothing while a Workshop mod downloads, so ATLAS
  now shows how much has arrived every 5 seconds (for example "12.3 GB received so far") while mods are
  downloading or updating.
- **Select All, Select Workshop and Clear Selection** buttons on the Mods page. Select Workshop ticks every
  Workshop mod (the ones Update Selected can update) and unticks local ones.

## [0.4.13] — 2026-09-08

### Fixed
- **"Update All" for mods could loop, repeatedly claiming an update was still needed even right after
  finishing.** Checking each mod's Workshop metadata straight after a batch download (one network call per
  mod, back-to-back, with no delay) could occasionally fail for one or more mods — a rate limit or a
  transient network hiccup. When that happened, ATLAS still marked the mod "up to date" without actually
  confirming it, so the next "Check for Updates" compared against a stale timestamp and flagged it outdated
  again, even though SteamCMD had already finished downloading it correctly. Updating mods one at a time via
  right-click worked fine, since a single metadata call is far less likely to hit the same hiccup. ATLAS now
  only clears a mod's "needs update" flag once its metadata is actually confirmed current.

### Changed
- **Much more detailed logging throughout the app**, at Debug/Verbose levels (Settings → Log Level). This
  includes, for the first time, every raw line SteamCMD prints during a download/update — previously nothing
  below a summary line was captured anywhere, which made a case like the bug above hard to diagnose after
  the fact. Server lifecycle (launch/stop/crash/auto-restart), database schema migrations, the Discord bot,
  the scheduler, and RCON traffic all get the same treatment now. No passwords, API keys, tokens, or other
  secrets are ever included. "Help the developer" diagnostic reports are unaffected — their privacy filtering
  is unchanged.

## [0.4.12] — 2026-09-06

### Fixed
- **"Help the developer" reports could still leak a player's name and admin login activity.** The v0.4.11
  privacy fix blocked known patterns like connect/disconnect and kicks, but the very next real report showed
  two shapes it didn't anticipate: RCON admin login lines, and a BattlEye warning that names a player with no
  fixed keyword around it. Both got through. The report generator no longer tries to guess every way the
  server might mention someone — each question ATLAS asks now only keeps the answer to that specific
  question (performance numbers, mission names) and quietly drops everything else the server says during
  that moment, whatever it contains.

### Added
- **A "Send raw, unfiltered data" option** next to Help the developer, off by default. If you personally know
  and trust who you're sending a report to, turning it on includes everything the server said during each
  probe as-is — useful for a closer look, at the cost of the filtering above.

## [0.4.11] — 2026-09-05

### Fixed
- **"Help the developer" diagnostics could leak RCON chat while an admin was connected.** The report's
  8-second listening window recorded the raw BattlEye message stream, including admin-login lines, even
  though the report's own header promised no player names, GUIDs, or IP addresses. It only looked clean
  before because the test server had no one connected. Player/admin connect, disconnect, kick, and ban
  lines are now dropped entirely (with a count of how many were removed), and any IP address, BattlEye
  GUID, or Steam ID left in the remaining lines is masked before the report is written.
- **`#mpmissions` always came back empty in the report.** Like `#monitords`, it's a "#" server command that
  answers on the async message stream rather than as a direct reply — the report was only listening around
  the `#monitords` call, so `#mpmissions`'s real answer was discarded before this fix. Each probe now keeps
  its own listening window, so both mission-list commands are captured for comparison.

## [0.4.10] — 2026-08-29

### Fixed
- **"Error while stopping the server" on every restart.** Each scheduled restart logged an alarming error
  even though the restart worked — ATLAS was checking on the server process a moment after it had already
  gone. The stop is now reported correctly, so a real problem stopping the server is no longer buried in
  identical noise.
- **"Help the developer" never produced a report.** The diagnostics were waiting for an RCON connection that
  only exists after you click Connect, which never happens on a server left running on its own, so the Logs
  folder stayed empty with no explanation. ATLAS now makes its own short-lived connection (retrying while
  BattlEye finishes starting up), and if it still can't run it writes the reason to the ATLAS log instead of
  failing silently. Turning the setting on now also produces a report from the server that is already
  running, rather than waiting for the next restart.

### Added
- **RCON now connects automatically** whenever a BattlEye-enabled server is running, so the player list,
  bans and quick actions are ready without pressing Connect first.

### Changed
- **Settings checkboxes save the moment you click them** — no need to press Save afterwards. Typed and
  numeric fields still wait for Save, so a half-typed value is never stored.

## [0.4.9] — 2026-07-30

### Added
- **Arma 3 v2.22 server options.** New settings on the profile: a separate **console timestamp** format
  (`none`/`short`/`full`, independent of the log-file one), **CPU affinity** and **main-thread affinity**
  masks, and **extra key folders** for loading mod `.bikey` files from outside the game's own Keys folder.
- **Advanced server options that ATLAS never exposed before** — a new ADVANCED OPTIONS card covering
  "object not found" logging, skipping `description.ext` parsing (much faster mission lists when you have
  many missions, at the cost of showing filenames instead of mission names), ignoring mission load errors,
  and the message-queue logging threshold for tracking down network spam.
- **Load base-game DLC folders** toggle — Bohemia's official workaround for the v2.22 issue where a
  standalone server loads add-ons from the wrong installation. Off by default; it changes mod load order.
- **"Help the developer" diagnostics (opt-in, off by default).** Settings gained a checkbox that, when
  enabled, has ATLAS ask your running server a few harmless questions once per start and save the answers
  to a text file in its Logs folder, plus an **Open Log Folder** button to find it. Nothing is uploaded —
  the file stays on your PC until you choose to send it, it contains no player names, Steam IDs or IP
  addresses, and you can read it first.

### Changed
- **Console is now one "ATLAS Console" tab.** The separate Updates tab is gone: the ATLAS Launcher and
  Arma 3 Server update controls sit side by side at the top, and below them a single console shows ATLAS's
  own log and live SteamCMD output together, with SteamCMD lines tagged so you can tell them apart. The
  search box, level filter, Pause, Clear and Export now cover both — so you can search a download for
  errors, or pause mid-update. Server RPT remains its own tab.
- ATLAS now writes a `class AdvancedOptions` block into `server.cfg`. Its values match the game's own
  defaults unless you change them, so existing servers behave exactly as before.

## [0.4.8] — 2026-07-30

### Added
- **ATLAS now watches for updates while it's open.** Previously a new release was only noticed at startup;
  now ATLAS re-checks periodically and raises the same update banner the moment one is published, with no
  restart needed. Dismissing the banner won't nag you about that version again — but a newer one will still
  come through.
- **Settings → Updates: "Also check every N minutes while open"** (default 5, set to 0 to check only on
  startup). Changes take effect immediately, no restart. Keep it at a few minutes or more: GitHub allows
  60 checks per hour from one network, so 5 minutes uses 12 of them.

## [0.4.7] — 2026-07-30

### Fixed
- **Server-only mods are no longer advertised to players.** A mod with **Server** ticked and **Client**
  unticked is now correctly launched with `-serverMod=`, so Arma never sends it to joining clients. Until
  now the Client checkbox had no effect on the launch command, so those mods were still passed with `-mod=`
  and the Arma 3 Launcher listed them as required — prompting players to download server-side-only content
  before they could join. Server-only mods are also excluded from headless clients.

### Changed
- **The redundant "Srv-only" column is gone** from the profile Mods tab and the Mods hub library. Whether a
  mod is server-only is now decided purely by the role checkboxes: **Server** ticked with **Client** unticked
  means server-only. Any mod previously flagged with the old "Srv-only" box is migrated automatically and
  keeps behaving exactly as before (its Client box is unticked for you).

## [0.4.6] — 2026-07-22

### Added
- **RPT analyzer now recognizes Nexus Admin** — the Server RPT analyzer gained a set of rules for the Nexus
  Admin mod, so its log messages are grouped with a plain-English explanation and a fix instead of showing up
  as unexplained noise. Covers license/enforcement shutdowns, licensing-server-unreachable and
  build-entitlement problems, admin-menu open failures, whitelist/permission and plan-feature rejections
  (bans, framework tools, spawner, audit), RCON/transport and sync failures (ban sync, whitelist sync,
  command poll, audit/report posts), the built-in anti-cheat auto-kick, "admin online but client mod not
  loaded" notices, missing-userconfig info, and routine startup output. Each is severity-rated
  (Critical/Warning/Info) and tagged so it never masks or is masked by the existing generic rules.

## [0.4.5] — 2026-07-21

### Fixed
- **RCON page no longer errors on open** — the players list crashed with "A TwoWay or OneWayToSource
  binding cannot work on the read-only property 'Verified'". The "Verified" column (a BattlEye
  GUID-validation indicator) is now correctly read-only.
- **Public reachability check is more robust** — if a server isn't found under the expected Steam app id,
  ATLAS now falls back to matching it by address and port across Steam's full server list, so a working
  server no longer risks showing as "Local" instead of "Public". A safeguard also prevents an unrelated
  game sharing the same public IP and port from being mistaken for your Arma server.

## [0.4.4] — 2026-07-21

### Fixed
- **BattlEye RCON now actually works** — the generated `beserver_x64.cfg` (RCON password/port) was written
  to the server's `BattlEye` folder but the BattlEye service never loaded it, so the RCON port never opened
  and connections failed with "closed by host". The launch command now pins BattlEye's config folder with
  `-bepath`, and stale `beserver_x64_active_*.cfg` leftovers (from a crashed server) are cleared before each
  launch so they can't shadow the fresh config. You can confirm the config loaded: while the server runs,
  BattlEye renames it to `beserver_x64_active_####.cfg` (and back on a clean stop).

## [0.4.3] — 2026-07-13

### Added
- **Public reachability check on the Dashboard** — the server status indicator is now a three-state
  **Down / Local / Public** light. *Down* means nothing is answering on this machine; *Local* means the
  server's Steam layer is up locally but Steam's public server list doesn't show it (your ports are likely
  not forwarded / UPnP hasn't opened them); *Public* means Steam lists your server at your public IP, so it
  is reachable from the internet and appears in the in-game server browser. The public check uses the Steam
  Web API server list, so it needs a **Steam Web API key** (Settings) and can take a minute or two to flip
  to *Public* after launch. Click the status line to re-check immediately.
- **Public IP (optional)** field on a profile's Network settings — leave blank to auto-detect your public
  IP for the reachability check, or set it explicitly for a VPS or a machine with multiple public IPs. It
  is used only for that indicator and is never written to any server config.

### Changed
- The database schema was upgraded (to v12) to store the optional public-IP override. Existing profiles
  are migrated automatically on first launch.

## [0.4.2] — 2026-07-09

### Changed
- **Dashboard performance now shows whole-computer load by default** — the CPU and Memory tiles and their
  graphs report the total usage of the machine (all processes plus the OS), matching what Task Manager
  shows, so you can see how taxed the box is while the server runs. Memory is a percentage of total
  installed RAM, on the same fixed 0–100% scale as CPU.
- **Server / System scope toggle** — a small switch next to the **PERFORMANCE (LAST 5 MIN)** header flips
  the CPU and Memory readouts between **System** (whole computer) and **Server** (just the Arma server
  process's share of the machine). Both scopes are recorded continuously, so switching redraws the full
  five-minute history instantly rather than starting over.
- **Performance history keeps running while the server is stopped** — the graphs no longer reset when the
  server is off or restarting, so the timeline persists and you can watch usage jump when the server
  starts and settle when it stops.

## [0.4.1] — 2026-07-08

### Added
- **Update & Restart** — a one-click maintenance action that stops the server, updates the Arma 3 server
  and the profile's Workshop mods (SteamCMD), then restarts it. Available as an **"Update & Restart Now"**
  button on **Console → Updates**, and as a **scheduled task type** (with the same optional RCON countdown
  warnings as a plain restart). This replaces the separate "mod update" and "server update" scheduled task
  types; existing ones keep working and now run the combined action.
- **Mod details on selection** — clicking a mod in the **Mods → Mod Library** grid shows a card with its
  Steam Workshop preview image, title, size, last-updated date and description, plus a "View on Workshop"
  link. Local or unlisted mods (no Workshop ID) show a short placeholder instead.

### Changed
- **Friendlier schedule editor** — scheduled tasks are now set up with a simple **Daily / Weekly / Every
  N hours** chooser (with day-of-week toggles and a time picker) instead of hand-writing a cron expression.
  An **Advanced** mode still exposes the raw cron field, and existing schedules open in the matching mode.

## [0.4.0] — 2026-07-08

### Added
- **Re-attach to a running server** — if you close ATLAS while a server is still running, ATLAS finds
  that server again when you reopen it (and its profile is active) and picks up where it left off:
  live status, uptime, Stop/Restart/Force-kill, the RPT log tail and crash detection all work again.
  Performance history starts fresh. This also works across a higher-privilege server started as
  administrator.

### Changed
- **Dashboard layout** — the uptime/players/CPU/memory/crashes tiles now sit in a compact column on the
  left with the performance graphs beside them, and the server log / headless-client panels get more
  room; the whole top area is height-capped so everything stays visible without maximising the window.
- **Performance graphs** — the rolling window is now 5 minutes with a fixed time axis (1m–5m) and
  round-value Y ticks, and the graphs are always shown (drawing an empty grid when the server is
  stopped) instead of appearing only while running.
- **Mods Library grid** — column widths and resizing now match the Presets grid (drag a divider and the
  neighbours give way; columns keep their width).

### Fixed
- **RPT analyzer no longer cries wolf on missing addons** — the "you cannot play/edit this mission…"
  / "requires addon" warning is a common, usually-harmless engine message (often from stale entries in
  a mission's `mission.sqm`, especially for vanilla `a3_*` content) and is now reported as a Warning
  with clearer guidance, not a Critical. A true "Cannot load mission" is still flagged Critical.
- **Unreadable text in some pop-up windows** — the Mission Dependencies, Add-from-Library, RPT Analysis
  and Headless-Client-Log windows now use the app theme's text colour, so their text is readable in the
  dark theme (previously some controls rendered black-on-dark).

## [0.3.15] — 2026-07-08

### Changed
- **Performance graphs now have axes** — the Dashboard's CPU, memory and player charts show value labels
  (with units) on the Y axis and the time span (oldest → now) on the X axis, with light gridlines.
- **Mission Dependencies hides vanilla by default** — the dependencies window now lists only mod-provided
  addons; a "Show vanilla (A3_)" toggle reveals the base-game/DLC entries, and the header shows the split.
- **Clearer Steam status wording** — the Dashboard's Steam check is relabeled to make explicit that it is a
  local query confirming the server's Steam layer is answering on this machine; it does not verify that
  your ports are forwarded or that the server is reachable from the internet.

## [0.3.14] — 2026-07-08

### Added
- **More server.cfg options** — an admin UID whitelist (`admins[]`, for password-less `#login`), an idle
  FPS limit (caps server FPS only when no players are connected), lobby and role-selection timeouts,
  a chat/command anti-flood section, and a mission whitelist that limits which missions an admin can
  switch to (your checked rotation missions are always included).
- **Missing-mod warning on start** — before launching, ATLAS checks the rotation mission(s)' required
  addons against your enabled mods and warns you (with a "Start Anyway" option) if something's missing.
- **Steam visibility check** — the Dashboard shows a live Steam query of the running server, confirming
  it is up and answering the server browser (independent of RCON).
- **RPT analyzer** — an **Analyze** button on the Console's Server RPT tab scans the log for known issues
  (missing addons, signature kicks, script errors, crashes, and harmless noise) and groups them with
  plain-language guidance.
- **Backup / restore** — snapshot a profile's configs, keys and mission folders to a timestamped zip and
  restore them later, from buttons in the profile header.
- **Performance graphs** — rolling 30-minute CPU, memory and player-count charts on the Dashboard.

### Fixed
- **autoInit now actually works.** `-autoInit` is a startup parameter, not a `server.cfg` setting; ATLAS
  was writing it into `server.cfg` where the game ignored it, so the mission never auto-initialized. It
  is now passed on the launch command line (and still forces `persistent = 1`, which the game requires).

## [0.3.12] — 2026-07-07

### Added
- **"Add from Library" for mod presets** — pick mods ATLAS already knows about from a filterable,
  multi-select list instead of re-pasting Workshop IDs. Presets → Add from Library.
- **Mission Dependencies** — a **Dependencies** button on the Missions tab reads a mission's `mission.sqm`
  (packed `.pbo` or unpacked folder, plain-text or binarized) and shows its required addons, with Copy All.

### Changed
- **Stop / Force Kill now work while the server is still starting up.** Previously both were disabled (or
  silently queued) for the whole ~20s startup window; a stop now aborts an in-progress launch immediately.
- **Log views auto-scroll properly.** Every log/output view (ATLAS Log, Server RPT, Updates output, RCON
  console, Mods output, headless-client logs, Dashboard log tail) now opens at the bottom, follows new
  output, and only stops following when you scroll up — scrolling back to the bottom resumes it.
- The **autoInit** checkbox now explains its requirements in a tooltip (forces `persistent=1`; the mission
  needs base/instant respawn to keep running with 0 players; disables mission Parameters).

## [0.3.10] — 2026-06-22

### Added
- **Unpacked missions** — the mission scanner now lists unpacked mission folders (a folder containing
  `mission.sqm`) under `MPMissions`/`Missions`, not just packed `.pbo` files.
- **Whole mod library in each profile** — a profile's **Mods** tab now lists every mod in your library;
  the **Server / Client / Headless** checkboxes decide which are active for that profile. Adding a mod
  (Workshop or local) adds it to the library and activates it for the current profile.
- **Server file patching** — a dedicated Config-tab toggle for the server's `-filePatching` switch
  (separate from the client-facing *allowed file patching* setting); required to load unpacked missions.

### Changed
- **In-place, app-aware server update** — ATLAS now updates the Steam app actually installed in the target
  folder: your **Arma 3** install (the dedicated server ships with the game) when that's what's there,
  otherwise the **standalone dedicated server** — instead of always installing the standalone server app.
  No separate folder required, and it never installs a different app on top of an existing one.
- The startup **update banner** now opens directly to the **Console → Updates** tab.
- **autoInit** now also sets `persistent = 1` (autoInit has no effect in Arma without it).
- **Headless clients** now get the same creator-DLC folders as the server in their `-mod=` line, so
  DLC-dependent missions load on the headless client.
- Network tuning keys (`MaxMsgSend`, max message sizes, bandwidth, error-to-send) are written to
  `basic.cfg` only (no longer duplicated into `server.cfg`).
- `voteMissionPlayers` is written as a whole number.

### Fixed
- **Fresh installs could fail to create their database** (`duplicate column name: MissionQueue`), leaving
  a brand-new user unable to start. New databases now initialize cleanly.
- The server updater no longer risks **overwriting/corrupting an existing Arma 3 game install**.

## [0.3.6] — 2026-06-22

### Changed
- The startup "update available" banner button is now **Update** (was "View Release") and opens the
  in-app updater on the Console page instead of the GitHub releases page — so you can download and apply
  the update without leaving ATLAS.

## [0.3.5] — 2026-06-21

### Added
- **Global Mods hub** — a single **Mods** page with two tabs: a **Library** of every mod ATLAS knows about
  (across all profiles and presets) and your **Presets**. From the Library you can add and download Workshop
  items, check the Workshop for updates and batch-update, deploy a chosen profile's mods, sync BattlEye keys,
  and check for duplicate-key conflicts — all with live output. The standalone Mod Presets page is folded in.
- **In-app Steam login** — log in to Steam from inside ATLAS (Mods or Settings). Your username and password are
  entered in a masked prompt; the password is used **once** to establish SteamCMD's cached session and is
  **never stored**. Steam Guard codes are prompted when required, and downloads/updates log you in automatically
  if the cached session is missing or expired.
- **Mod download directory** — choose where SteamCMD downloads Workshop mods. Point it at your existing Steam
  install and ATLAS reuses the mods already on disk instead of downloading duplicates.

### Changed
- **Clean Stale Links** now reports exactly what it scanned, removed, and left untouched (real copied folders are
  never deleted) instead of finishing silently.

### Fixed
- **Mod paths** — deploy and download now resolve Workshop folders correctly whether the mod directory points at
  your Steam root, `steamapps`, `…\workshop`, or `…\content\107410`; fixes a "source folder missing" error and a
  duplicated `steamapps\workshop` tree.
- **Logs** — the log file under `%AppData%\ATLAS\Logs` is now flushed to disk during the session and on exit, so
  it stays current for troubleshooting (previously it could appear frozen).

## [0.3.1] — 2026-06-21

### Added
- **In-app updater** (Console → Updates) — install or update the **Arma 3 dedicated server** via SteamCMD with
  live output and a cancel button, alongside an **Update ATLAS** button.
- **ATLAS self-update** — ATLAS can download the latest release, replace itself, and relaunch, with no manual
  copying. Also available from **Settings → Check for updates → Update & Restart**.
- **Creator DLC toggles** — enable Contact, Global Mobilization, S.O.G. Prairie Fire, CSLA Iron Curtain,
  Western Sahara, Spearhead 1944, Reaction Forces, and Expeditionary Forces per profile; enabled DLC is added to
  the server launch command.
- **Granular difficulty editor** — a full custom-difficulty grid plus **AI skill/precision** and optional view
  distance / terrain grid, written to an `*.Arma3Profile`; load a built-in preset as a starting point.
- **More server.cfg settings** — `requiredBuild`, VoN codec type, three-state file patching
  (none / headless only / all), and scripting callbacks (`serverCommandPassword`, `onUserConnected` /
  `onUserDisconnected`, `onHackedData`, `onDifferentData`, `onUnsignedData`, `onUserKicked`).
- **More network + mission settings** — max packet size and max custom file size; auto-select mission, random
  mission order, and skip lobby.
- **Mission rotation** — check multiple missions in the Missions tab to build a server rotation
  (`server.cfg` `class Missions`), played in order and cycled; "Randomize mission order" shuffles it.
- **Uninstall** (Settings → danger zone) — removes ATLAS and its regenerable files, with an optional checkbox to
  also wipe your settings and profiles database; it reports anything it could not remove.

### Changed
- **Profiles are now the hub.** The sidebar lists your profiles — click one to make it active and edit it in a
  full-width workspace with **Profile / Mods / Missions / Config / Network** tabs and a single Save. Server
  Config, Mods, and Missions are no longer separate top-level pages, and a new overview page lists every profile
  with quick actions.
- **Console split in two** — **Console** (ATLAS log + Server RPT + Updates) and **RCON** (live player/ban
  management and command console) are now separate sidebar entries.
- **Data grids restyled** app-wide — sort arrows, clearer column edges and resize handles, and columns that keep
  their dragged width and push their neighbours.

### Fixed
- Drop-down menus render as a single bordered box around the selected text and arrow (previously the arrow could
  appear as a separate boxed button), and no longer collapse to just the selected value.
- Settings page content is centered in the window instead of pinned to the sidebar.
- The mod **Name** column is read-only (it was accidentally editable).
- Mods grid column widths and padding tightened for readability.
- Fixed a crash that could occur when setting the active mission.

## [0.2.0] — 2026-06-21

### Added
- **UPnP** — optional toggle (Server Config → Network) that writes `upnp = 1;` to `server.cfg`, letting the
  dedicated server map its own ports via a UPnP/IGD router. Off by default.
- **Arma install auto-detection** — Settings → Arma 3 Server locates the dedicated-server install from your
  Steam libraries; new profiles pre-fill their server path from it (still fully editable).
- **Custom mission folder** — an optional per-profile mission folder override (Server Config → Mission); when
  blank, ATLAS scans the server's `MPMissions` / `Missions` as before.

### Changed
- **Profiles** moved to the second sidebar position; the sidebar is narrower.
- **Mods grid** — per-column minimum widths, columns keep their dragged width (resizing pushes the neighbouring
  columns), and header divider lines mark the resize handles.
- Larger minimum window width.

### Fixed
- Drop-down (ComboBox) menus were hard to read (light-grey text on a white popup); they are now themed correctly
  in both the light and dark themes.

## [0.1.0] — 2026-06-16

First public release. ATLAS is a single-file, self-contained, **portable** Windows x64 application (.NET 8 / WPF) —
no installer and no .NET runtime required; just run `ATLAS.exe`.

### Added
- **Server profiles** — `server.cfg` / `basic.cfg` generation, live launch-command preview, JSON import/export.
- **Mods** — SteamCMD download/update, mod presets, Arma 3 Launcher `.html` preset import, junction-point
  deployment with BattlEye key handling, per-mod headless-client targeting.
- **Missions** — `MPMissions` scanning and active-mission/parameter selection.
- **Server process management** — launch/stop/restart, crash detection with optional auto-restart, live RPT log
  streaming, and CPU/memory sampling on the Dashboard.
- **Headless clients** — 1–10 instances with per-instance profiles, logs, and auto-restart.
- **Console / RCON** — BattlEye BERCon client with a live player list (kick/ban/unban/PM), bans manager, command
  console with history, quick actions, and a Server RPT viewer.
- **Scheduler** — cron-based restarts, RCON broadcasts, and mod/server updates, with pre-restart countdown warnings.
- **Discord bot** — embedded bot with 22 `/atlas …` slash commands (role-gated), crash/join/leave notifications,
  and a pinned live status embed.
- **Settings** — SteamCMD setup + tests, Steam Web API key (stored encrypted), GitHub update checker (Octokit),
  runtime light/dark theme switch, live log-level control, and a guarded "danger zone".
- **System tray** — minimize-to-tray, tooltip (server name / state / players), context menu, and balloon
  notifications on crash and restart.
- **Window state** — size and position are remembered between sessions.
- Secrets are stored encrypted and never written to source control; no Steam password is ever stored.
