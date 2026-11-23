# Build prompt — KLD Calendar Sync (paste everything below the line into Claude Code, Opus 5.5)

---

You are building, end to end and without stopping to ask me questions, a personal Windows application called **KLD Calendar Sync**. It copies events from my corporate Microsoft 365 calendar into my personal Google Calendar. It is for my own use on my own PC. It will never be distributed.

Work autonomously. When something is ambiguous, pick the most robust option, write the decision down in `calendar-sync/docs/DECISIONS.md`, and keep going. Stop only for things only I can do: interactive logins, consent screens, or UAC prompts. When you hit one, tell me exactly what to click, then continue.

## 0. Ground truth about this machine (checked before this prompt was written)

- OS: Windows 11 Pro (10.0.26200). Shells: PowerShell 5.1 and Git Bash.
- Working directory: `C:\Users\$KLD_WINDOWS_USER\Documents\workspace\kld-calendar-sync` (the "repo root"). It is not a git repo yet. Run `git init` before you start.
- .NET SDK **11.0.100** is installed. Node **v26** is installed.
- **Not installed:** the WiX Toolset and a `claude` CLI on PATH.
- `google_credentials.json` is supposed to be in the repo root. **It was not there when this prompt was written.** If it is still missing, write every other piece of the app, then ask me to drop the file in. Don't fake it.
- Never print, log, or commit the contents of `google_credentials.json` or any token. Add both to `.gitignore`.

## 1. What the app must do

1. Run as a **Windows Service** that syncs on a schedule. The default interval is **30 minutes** and can be changed in Settings.
2. Each cycle reads my **Microsoft 365 corporate calendar** through a **Claude Pro subscription** that uses a **Microsoft 365 MCP server**. Claude is the bridge to M365. Do not call Microsoft Graph directly with your own Azure app registration. My corporate tenant may block third-party app consent, and the whole point of the design is to reuse the M365 access my Claude account already has.
3. Each cycle writes those events to my **personal Google Calendar named "KLD"** using `google_credentials.json`. The target calendar name can be changed in Settings. If no calendar with that name exists, create it.
4. Sync window: from **now** to **now + 30 days**. Nothing outside this window is ever created, changed, or deleted.
5. **Local dedup:** events are normalized, keyed, and **sorted locally** (by start time, then key) before anything is written to Google. Running the sync N times gives the same result as running it once. There are never duplicates.
6. **Use as few LLM calls as possible.** Section 4 has the hard rules.
7. **System-tray icon.** Its right-click menu has: *Sync now*, *Settings…*, *Open log folder*, *Pause/Resume*, and **Exit**. Exit stops the service and closes the tray app. Show the last sync time and result in the tooltip.
8. **Settings window**, opened from the tray, with:
   - Google target calendar name (default `KLD`)
   - Sync interval in minutes (default 30, min 5, max 1440)
   - **Change Claude account**: log out, then start the Claude login flow again
   - **Change Microsoft account**: disconnect M365, then start the Microsoft login flow again
   - **Re-authorize Google**: only if the credential type needs it (see §5)
   - Status panel: Claude logged in yes/no and which account, M365 MCP reachable yes/no, Google reachable yes/no, last sync and counts (created/updated/deleted/unchanged)
   - Save applies the new values to the running service right away. No restart needed.
9. **First-run wizard**, shown by the tray app the first time it starts after install, in this order:
   1. **Log in to Claude** with my Pro subscription
   2. **Log in to Microsoft 365** so the M365 MCP server works
   3. **Authorize Google** if needed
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
3. Log in: open a visible console with that env var and run `claude`, then `/login` and choose the **Claude.ai subscription** login. Ask me to finish it in the browser.
4. Find the M365 MCP route. Try these in order and use the first one that works:
   - **Route 1 (preferred): the claude.ai Microsoft 365 connector.** My claude.ai account already has a working Microsoft 365 connector. Its calendar tool is `outlook_calendar_search`, plus `get_me`. Check that `claude mcp list` shows the claude.ai connectors when logged in with the subscription. Then check that `claude -p` can call the calendar search tool. If it isn't connected, the "Microsoft login" step means opening `https://claude.ai/settings/connectors` so I can connect or reconnect Microsoft 365. "Change Microsoft account" means: disconnect there, then connect again with the other account.
   - **Route 2 (fallback): a local M365 MCP server** such as `@softeria/ms-365-mcp-server`, registered with `--mcp-config` from a JSON file in the config dir, with its token cache moved into `%ProgramData%\KldCalendarSync\`. Its device-code login (`--login`) becomes the "Microsoft login" step. The tray shows the device code and URL in a dialog and opens the browser. "Change Microsoft account" = `--logout` and then log in again.
   - Put the route behind an `IM365Route` interface. Save the choice in settings, with a Settings dropdown labeled "Microsoft 365 source" in case Route 1 breaks later.
5. Prove a single headless call returns my next 30 days of events as JSON (§4). Then confirm the same call works **when run as LocalSystem**. Test that with a scheduled task running as SYSTEM, or `psexec -s` if it's available. If the login doesn't carry over under SYSTEM, look for the cause (usually where credentials are stored) and fix it. Options: copy or point the credential files into `CLAUDE_CONFIG_DIR`, or run the service as my user account with a password collected by the installer. Pick the fix, record it in `DECISIONS.md`, and keep going.

## 4. Use as few LLM calls as possible (hard rules)

- **At most one `claude -p` call per sync cycle.** The schedule is the only trigger, plus *Sync now*. There are no per-event calls and no LLM calls in the tray or settings, except the "test connection" button.
- The call is a narrow extraction job, not a conversation:
  - `--model` set to the cheapest model that works (try `haiku` first).
  - `--output-format json`. Also use `--json-schema` (or whatever the CLI offers for structured output) if available. Otherwise put a strict JSON schema in the prompt and validate the result.
  - `--allowedTools` limited to the calendar-search tool(s) of the chosen route. Disallow everything else, including Bash, file tools, and web.
  - `--max-turns` small (for example 6, enough for paging), a process timeout (for example 5 min), and `--append-system-prompt` that says: call the calendar tool for the window and return **only** the JSON array, unchanged, no commentary.
  - Run with the working directory set to an empty folder, so no project `CLAUDE.md` or settings get loaded.
- The JSON returned per event must include: source id (prefer `iCalUId`, else `id`), subject, start/end with time zone (or UTC), isAllDay, location, showAs, isCancelled, organizer, `seriesMasterId`/occurrence id for recurrences, and lastModified. Recurring events come back **expanded into instances** within the window.
- **Skip work when nothing changed:** take a SHA-256 over the normalized, sorted list. If it matches the last successful cycle, make zero Google writes and log "no changes".
- **Back off on failure:** exponential backoff (interval × 2, capped at 4 h) when Claude reports auth errors or rate/usage limits. Raise a tray balloon *once* that says what to fix. Never retry in a tight loop.
- Log the cost/usage fields the CLI returns in its JSON output, so I can see how much each cycle uses.

## 5. Google side

- Look at `google_credentials.json` and handle whichever type it is:
  - `"installed"` or `"web"` (an OAuth client): the first-run wizard does the installed-app OAuth flow with a loopback redirect, scope `https://www.googleapis.com/auth/calendar`. It saves the refresh token with DPAPI. *Re-authorize Google* in Settings runs this again.
  - `"type": "service_account"`: use it directly. The wizard tells me to share the "KLD" calendar with the service account's `client_email` with "Make changes to events" permission, shows that email with a Copy button, and checks access. If the calendar isn't visible, it explains how to add it with `calendarList.insert`.
- The installer copies `google_credentials.json` into `%ProgramData%\KldCalendarSync\` with a restrictive ACL. The MSI build fails with a clear message if the file is missing from the repo root.
- Use the official `Google.Apis.Calendar.v3` package. Look up the calendar ID by **summary == configured name**. Create the calendar if it's missing (OAuth case only).
- Every event the app creates is tagged with `extendedProperties.private`: `kldSource=m365`, `kldKey=<source key>`, `kldHash=<content hash>`. The app **only ever updates or deletes events that have `kldSource=m365`**. Anything I add to KLD by hand is never touched.
- Event mapping: title = subject, start/end/all-day kept as they are (convert Windows time-zone IDs to IANA with `TimeZoneInfo.TryConvertWindowsIdToIanaId`), location, a description saying it was synced from M365, transparency from `showAs` (free → transparent). Cancelled events are deleted from Google. Never copy attendees, so Google never sends invites.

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
- A `FakeM365Route` and a fake Google gateway, so the full sync runs offline in tests.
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
7. Final summary for me: what was built, which M365 route was used and why, where every file and secret lives, how many LLM calls and tokens one cycle uses, known limitations.

Commit after each step with clear messages.
