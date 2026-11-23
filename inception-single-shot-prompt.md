# Inception single-shot prompt — KLD Calendar Sync (paste everything below the line into Claude Code, Opus 5.5)

---

You are building, end to end and without stopping to ask me questions, a personal Windows application called **KLD Calendar Sync**. It copies events from my corporate Microsoft 365 calendar into my personal Google Calendar. It is for my own use on my own PC. It will never be distributed.

Work autonomously. When something is ambiguous, pick the most robust option, write the decision down in `calendar-sync/docs/DECISIONS.md`, and keep going. Stop only for things only I can do: interactive logins, consent screens, or UAC prompts. When you hit one, tell me exactly what to click, then continue.

## 0. Ground truth about this machine (checked before this prompt was written)

- OS: Windows 11 Pro (10.0.26200). Shells: PowerShell 5.1 and Git Bash.
- Working directory: `C:\Users\$KLD_WINDOWS_USER\Documents\workspace\kld-calendar-sync` (the "repo root"). It is not a git repo yet. Run `git init` before you start.
- .NET SDK **11.0.100** is installed. Node **v26** is installed.
- **Not installed:** the WiX Toolset and a `claude` CLI on PATH.
- `google_credentials.json` is in the repo root. It is a **Google OAuth client of type `"installed"`** (desktop app: `client_id`, `client_secret`, `redirect_uris`). It is not a service account. So a one-time browser consent for my personal Google account is needed, and the app stores the refresh token it gets.
- **The headless path is proven.** A standalone `claude -p` (2.1.326) logged in with my Pro subscription in an isolated `CLAUDE_CONFIG_DIR`, called `mcp__claude_ai_Microsoft_365__outlook_calendar_search`, and returned all 41 events for the next 30 days. That took 3 tool calls, about 13 s, and about 1% of the 5-hour Pro window. The working command line, the env vars (`MCP_CONNECTION_NONBLOCKING=false`), page size (`limit 12`), the tool-pruning flags, and the stream-parsing rules are in `m365-connector-findings.md` §6. **Copy them exactly.** The only thing not yet tested is running it as LocalSystem.
- **Read `m365-connector-findings.md` in the repo root before anything else.** It has live test results for the connector: the exact tool contract, paging, the fields that are present and missing, the stable id to use as a key, token cost per sync, the CLI flags that exist in the installed version, and the login commands. Where it disagrees with this prompt, the findings file wins.
- **The claude.ai Microsoft 365 connector is already connected and confirmed working.** I have read events from my corporate calendar through it. Its calendar tool is `outlook_calendar_search`, and it also exposes `get_me`. In Claude Code these tools show up under an `mcp__<connector-id>__` prefix. Find the exact names with `claude mcp list` / `/mcp`; don't hard-code a guessed ID.
- Never print, log, or commit the contents of `google_credentials.json` or any token. Add both to `.gitignore`.

## 1. What the app must do

1. Run as a **Windows Service** that syncs on a schedule. The default interval is **30 minutes** and can be changed in Settings.
2. Each cycle reads my **Microsoft 365 corporate calendar** through my **Claude Pro subscription** and its **Microsoft 365 connector (MCP)**, which already works. Claude is the bridge to M365. Do not call Microsoft Graph directly. Do not register an Azure app. Do not add a different M365 MCP server. My corporate tenant may block third-party app consent, and the whole point of the design is to reuse the M365 access my Claude account already has.
3. Each cycle writes those events to my **personal Google Calendar named "KLD"** using `google_credentials.json`. The target calendar name can be changed in Settings. If no calendar with that name exists, create it.
4. Sync window: from **now** to **now + 30 days**. Nothing outside this window is ever created, changed, or deleted.
5. **Local dedup:** events are normalized, keyed, and **sorted locally** (by start time, then key) before anything is written to Google. Running the sync N times gives the same result as running it once. There are never duplicates.
6. **Use as few LLM calls as possible.** Section 4 has the hard rules.
7. **System-tray icon.** Its right-click menu has: *Sync now*, *Settings…*, *Open log folder*, *Pause/Resume*, and **Exit**. Exit stops the service and closes the tray app. Show the last sync time and result in the tooltip.
8. **Settings window**, opened from the tray, with:
   - Google target calendar name (default `KLD`)
   - Sync interval in minutes (default 30, min 5, max 1440)
   - **Change Claude account**: log out, then start the Claude login flow again
   - **Change Microsoft account**: opens `https://claude.ai/settings/connectors` with instructions to disconnect the Microsoft 365 connector and connect it again with the other account. Then it checks the result with one `get_me` call and shows the signed-in M365 account.
   - **Re-authorize Google**: runs the Google OAuth consent again (see §5)
   - Status panel: Claude logged in yes/no and which account, M365 MCP reachable yes/no, Google reachable yes/no, last sync and counts (created/updated/deleted/unchanged)
   - Save applies the new values to the running service right away. No restart needed.
9. **First-run wizard**, shown by the tray app the first time it starts after install, in this order:
   1. **Log in to Claude** with my Pro subscription
   2. **Log in to Microsoft 365** so the M365 connector works. Check with one `get_me` call through Claude. If the connector is missing or not authorized, open `https://claude.ai/settings/connectors`, tell me to connect Microsoft 365, and give me a *Check again* button.
   3. **Authorize Google** (OAuth consent in the browser)
   4. Run a test sync and show the result

   The service must not attempt a sync until all three are green. It just idles and reports "not configured".
10. **MSI installer** in `calendar-sync\` installs everything. Uninstall from **Settings → Apps → Installed apps** or **Control Panel → Programs and Features** must remove everything: stop and delete the service, kill the tray process, remove the autostart entry, and delete every file it installed **plus** its data folder in `%ProgramData%`. Also put an `Uninstall KLD Calendar Sync` shortcut in the Start Menu folder and an `uninstall.cmd` (`msiexec /x {ProductCode}`) in the install directory in `C:\Program Files\KLD Calendar Sync\`. That way I can uninstall by browsing to Program Files.

## 2. Architecture (required, because of a hard Windows constraint)

A Windows service runs in **Session 0** and **cannot show a tray icon or windows**. So build **two processes**, both from one solution:

| Component | Project | Runs as | Responsibility |
|---|---|---|---|
| `KldSync.Service` | .NET Worker Service (`UseWindowsService`) | Windows Service `KldCalendarSync`, LocalSystem, Automatic (Delayed Start), recovery = restart on failure | Scheduler, sync engine, Claude CLI invocation, Google writes, SQLite state, named-pipe server |
| `KldSync.Tray` | WinForms on `net11.0-windows` (WinForms gives you `NotifyIcon` natively) | Logged-on user, auto-starts via `HKLM\...\Run` | Tray icon, Settings window, first-run wizard, interactive logins, named-pipe client |
| `KldSync.Core` | Class library | — | Shared models, settings, pipe protocol (JSON messages), event normalization/hashing |
| `KldSync.Installer` | WiX v5+ SDK-style `.wixproj` (`WixToolset.Sdk`, built by `dotnet build`) | — | MSI |
| `KldSync.Tests` | xUnit | — | Unit tests (see §8) |

- IPC: a **named pipe** `KldCalendarSync` with an ACL that lets SYSTEM and the interactive user in. The messages are: `GetStatus`, `SyncNow`, `Pause`, `Resume`, `ReloadSettings`, `Shutdown`, and a `StatusChanged` push.
- **Exit** in the tray sends `Shutdown`. The service then stops itself. The service has to be allowed to stop itself, but an ordinary user can't stop a LocalSystem service. So the service handles `Shutdown` from the pipe by calling its own host `StopApplication()`, and it sets recovery so that a *clean* exit is not restarted (use `sc failureflag` / `failureactionsonnonfailures` = 0). The tray then exits. On the next logon the tray starts again and sends `Resume`, which starts the service. Starting the service needs rights, so the installer grants the interactive user start/stop rights on this one service with `sc sdset`. Add the right SDDL in the WiX custom action and document it.
- Settings: `%ProgramData%\KldCalendarSync\settings.json`. Logs: `%ProgramData%\KldCalendarSync\logs\` (Serilog rolling file, 14 days). State DB: `%ProgramData%\KldCalendarSync\state.db` (SQLite). ACL the whole folder to SYSTEM + Administrators + my user only.
- Secrets (Google refresh token and anything else sensitive) are encrypted with **DPAPI, LocalMachine scope**, with an app-specific entropy, so both the service (SYSTEM) and the tray (me) can read them.

## 3. Claude Pro subscription + Microsoft 365 MCP: how to make it work headless

The service drives Claude through the **Claude Code CLI in headless mode** (`claude -p`). That CLI is the supported way to use a Pro/Max subscription from a program. **Do not** use an Anthropic API key. **Do not** scrape claude.ai.

**Phase A: spike first. Prove it works before you write the app.** Write the commands and results to `docs/SPIKE.md`.

1. Install the Claude Code CLI if it's missing. Use the official native Windows installer (`irm https://claude.ai/install.ps1 | iex`). If that fails, use `npm i -g @anthropic-ai/claude-code`. Record the resolved path to `claude.exe`. Run `claude --help` and `claude mcp --help`, and **build every flag in this design from the help output, not from memory.**
2. Isolated config dir: set `CLAUDE_CONFIG_DIR=%ProgramData%\KldCalendarSync\claude`. The service uses this, the tray's login flow uses it too, and so does every spike command. That's how the service (LocalSystem) shares the login I do interactively.
3. Log in: open a **visible** console with that env var and run `claude auth login --claudeai`. I approve in the browser, then paste the code shown there into the console (`Paste code here if prompted >`). Afterwards check with `claude auth status` that `loggedIn` is `true`. If it isn't, offer to retry, because a closed console leaves a half-finished login behind. *Change Claude account* = `claude auth logout`, then the same login flow.
4. Use the **claude.ai Microsoft 365 connector**. It is already connected and confirmed working, so there is no route to choose. claude.ai connectors load into Claude Code when it is logged in with the subscription account. Check that `claude mcp list` (with the isolated `CLAUDE_CONFIG_DIR`) shows the Microsoft 365 connector. Write down the exact fully qualified tool names for `outlook_calendar_search` and `get_me`, and save them in settings so the service doesn't depend on a hard-coded connector ID. If tool names change later, the service finds them again automatically by matching the `outlook_calendar_search` suffix.
   - The env var `MCP_CONNECTION_NONBLOCKING=false` is **required** for claude.ai connectors to load in headless `-p` mode (tested). Set it in the service process environment.
   - Put M365 access behind an `IM365Source` interface (`ClaudeConnectorM365Source` + `FakeM365Source` for tests). Don't build any other M365 path.
5. Prove a single headless call returns my next 30 days of events as JSON (§4). Then confirm the same call works **when run as LocalSystem**. Test that with a scheduled task running as SYSTEM, or `psexec -s` if it's available. If the login doesn't carry over under SYSTEM, look for the cause (usually where credentials are stored) and fix it. Options: copy or point the credential files into `CLAUDE_CONFIG_DIR`, or run the service as my user account with a password collected by the installer. Pick the fix, record it in `DECISIONS.md`, and keep going.

## 4. Use as few LLM calls as possible (hard rules)

- **At most one `claude -p` call per sync cycle.** The schedule is the only trigger, plus *Sync now*. There are no per-event calls and no LLM calls in the tray or settings, except the "test connection" button.
- The call is a narrow extraction job, not a conversation:
  - `--model haiku --effort low`. Both are tested and work.
  - Before each cycle, check the Pro quota: read `rate_limit_info.unifiedWindows` from the previous run's `rate_limit_event`, and skip the cycle if five-hour utilization is above 0.85. Show both windows in Settings.
  - `--output-format stream-json --verbose` (see the next bullet), `--no-session-persistence`, `--setting-sources ""`, `--disable-slash-commands`, `--tools ""` (no built-in tools). **Do not** use `--bare` (it disables subscription OAuth). **Do not** use `--strict-mcp-config` (it hides claude.ai connectors).
  - `--allowedTools` limited to the connector's `outlook_calendar_search` tool. Disallow everything else, including Bash, file tools, web, and every other connector tool (especially anything that sends mail or creates, updates, or deletes events). The app must be **read-only** on M365.
  - `--max-turns 10` (one turn per page of 12 events, plus headroom), a process timeout (for example 5 min), and the tested paging prompt from the findings file (§6), which ends with `DONE <calls>`. The event data is read from the stream, never from the model's text.
  - Run with the working directory set to an empty folder, so no project `CLAUDE.md` or settings get loaded.
- **The model never re-types the event data.** Run with `--output-format stream-json --verbose`. The service parses the raw `tool_result` blocks of `outlook_calendar_search` straight from the stream: one JSON object per text block, and the last block is the paging footer. The model's final answer is only `DONE <pages>` or `ERROR <reason>`. The model's only job is to page: `offset` 0, 25, 50… until the footer has no `nextOffset`. The service checks that the number of events collected equals `totalResultCount`.
- Key = the event `id`. It is a stable occurrence id, and recurring meetings come back already expanded into instances. `iCalUId`, `seriesMasterId` and `lastModified` are **not** in the search results. Never call `read_resource` to get them. Detect changes with a content hash (see the findings file).
- **Skip work when nothing changed:** take a SHA-256 over the normalized, sorted list. If it matches the last successful cycle, make zero Google writes and log "no changes".
- **Back off on failure:** exponential backoff (interval × 2, capped at 4 h) when Claude reports auth errors or rate/usage limits. Raise a tray balloon *once* that says what to fix. Never retry in a tight loop.
- Log the cost/usage fields the CLI returns in its JSON output, so I can see how much each cycle uses.

## 5. Google side

- `google_credentials.json` is an `"installed"` OAuth client. The first-run wizard (run by the **tray**, because it needs a browser) does the installed-app OAuth flow with a loopback redirect (`http://127.0.0.1:<random port>`), `access_type=offline`, `prompt=consent`, scope `https://www.googleapis.com/auth/calendar`. It saves the refresh token with DPAPI (LocalMachine) into `%ProgramData%\KldCalendarSync\`, where the service reads it. *Re-authorize Google* in Settings runs this again.
- If the OAuth consent screen is in "Testing" mode, refresh tokens expire after 7 days. Detect `invalid_grant`, raise a tray balloon that says "Re-authorize Google", and explain in the README how to publish the consent screen to "In production" so tokens don't expire.
- The installer copies `google_credentials.json` into `%ProgramData%\KldCalendarSync\` with a restrictive ACL. The MSI build fails with a clear message if the file is missing from the repo root.
- Use the official `Google.Apis.Calendar.v3` package. Look up the calendar ID by **summary == configured name**. Create the calendar if it's missing.
- Every event the app creates is tagged with `extendedProperties.private`: `kldSource=m365`, `kldKey=<source key>`, `kldHash=<content hash>`. The app **only ever updates or deletes events that have `kldSource=m365`**. Anything I add to KLD by hand is never touched.
- Event mapping: title = subject, start/end/all-day kept as they are (convert Windows time-zone IDs to IANA with `TimeZoneInfo.TryConvertWindowsIdToIanaId`), location, a description saying it was synced from M365, transparency from `showAs` (free → transparent). Cancelled events are deleted from Google. Never copy attendees, so Google never sends invites. Don't copy the M365 `summary`, which contains Teams links and passcodes, unless the Settings checkbox "Include meeting details (Teams link) in description" is on (default off).

## 6. Sync and dedup algorithm (deterministic, no LLM)

1. Fetch the M365 events (one Claude call). Normalize them: trim strings, convert times to UTC instants (and keep the original zone), and drop events outside [now, now+30d].
2. **Sort locally** by (startUtc, key). Collapse items with the same `key` (keep the newest `lastModified`). Then collapse "same subject + same start + same end" duplicates across different keys (keep the first in sort order).
3. List the Google events in the same window filtered by `privateExtendedProperty=kldSource=m365`. Index them by `kldKey`. Also index the local SQLite `mappings(key, googleEventId, hash, lastSeen)`. The Google tags are the source of truth, so if the DB is deleted it rebuilds itself from Google.
4. Diff: new key → insert. Hash differs → patch. Key missing from source (inside the window) → delete. Duplicate Google events with the same key → keep one, delete the rest.
5. Use batched Google requests where possible. Respect 403/429 with backoff. Record per-cycle counts in SQLite and push `StatusChanged` to the tray.
6. A Google outage does not lose state. A cycle that fails halfway can be repeated safely.

## 7. MSI (WiX)

- Install the WiX tooling locally (`dotnet tool install --global wix`, and use the `WixToolset.Sdk` MSBuild SDK in the `.wixproj`). Also add `WixToolset.Util.wixext`.
- `dotnet publish` both apps as **self-contained, win-x64**, so the target machine doesn't need a .NET runtime. Single-file is fine for the Tray. For the Service, publish to a folder. Harvest the published output into the MSI.
- Per-machine install to `C:\Program Files\KLD Calendar Sync\`. Fixed `UpgradeCode`, `MajorUpgrade`, and a version stamped from one `Directory.Build.props`.
- `ServiceInstall` and `ServiceControl` (start on install, stop + remove on uninstall). Set the service description, delayed auto-start, and failure actions.
- `HKLM\Software\Microsoft\Windows\CurrentVersion\Run` value for the tray. Launch the tray at the end of install with a "Launch KLD Calendar Sync" checkbox on the exit dialog.
- Uninstall: `util:CloseApplication` (or a deferred custom action `taskkill /IM KldSync.Tray.exe /F`) to close the tray. Use `util:RemoveFolderEx` to delete `%ProgramData%\KldCalendarSync` (settings, logs, DB, tokens, and the Claude config dir). Remove the Run key. Remove the shortcuts. After uninstall nothing of the app is left on disk or in the service list. **The Google calendar and its events stay** (they're my data). Document that.
- Add-or-Remove-Programs entry with an icon and publisher "Personal". Include the Start-menu uninstall shortcut and the `uninstall.cmd` described in §1.10.
- Also create a simple app icon (generate a multi-size `.ico` in code or with a script; it doesn't need to be fancy) and use it for the tray, the exe, and ARP.

## 8. Quality gates (must pass before you say you're done)

- `dotnet build` and `dotnet test` pass with zero warnings treated as errors in Core.
- Unit tests cover: normalization, sort + dedup (same key, cross-key duplicates, recurrence instances), hash stability, the diff planner (insert/update/delete/no-op, never touching untagged events), the window boundary, the Claude JSON parser (valid, extra prose around JSON, malformed → error), and settings round-trip.
- A `FakeM365Source` and a fake Google gateway, so the full sync runs offline in tests.
- **Real end-to-end run on this machine:** build the MSI, install it (`msiexec /i ... /l*v install.log`), go through the wizard with me, run *Sync now*, and show me counts that match what's in Outlook for the next 30 days. Run *Sync now* a second time and confirm zero writes. Then **uninstall** and verify: service gone (`sc query KldCalendarSync` fails), no process, Program Files folder gone, ProgramData folder gone, Run key gone. Then **install again**, so I end up with a working install.

## 9. Deliverables: everything goes in `calendar-sync\` under the repo root

```
calendar-sync\
  KldCalendarSync.sln
  Directory.Build.props
  src\KldSync.Core\ ...
  src\KldSync.Service\ ...
  src\KldSync.Tray\ ...
  installer\KldSync.Installer.wixproj + *.wxs
  tests\KldSync.Tests\ ...
  build.ps1            # one command: restore, test, publish, build MSI, copy MSI to calendar-sync\
  KldCalendarSync.msi  # final output, copied here by build.ps1
  README.md            # install, first run, settings, how each login works, troubleshooting, uninstall
  docs\DECISIONS.md
  docs\SPIKE.md
```

`google_credentials.json` stays in the repo root (do not move it). `build.ps1` reads it from there.

## 10. Order of work

1. `git init`, `.gitignore`, scaffold the solution.
2. **Phase A spike (§3)**. Don't build the app until one headless Claude call returns real M365 events from my calendar, and does it under SYSTEM.
3. Core and tests (sync engine against fakes).
4. Service, then Tray + wizard + settings, then IPC.
5. Installer + `build.ps1`.
6. Install, run end to end, uninstall, reinstall (§8).
7. Final summary for me: what was built, the exact connector tool names and CLI flags used, where every file and secret lives, how many LLM calls and tokens one cycle uses, known limitations.

Commit after each step with clear messages.
