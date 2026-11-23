# KLD Calendar Sync: final summary (prompt §10.7)

## What was built

- **KldSync.Service**: Windows service `KldCalendarSync` (LocalSystem, Automatic (Delayed Start), restart on crash, no restart after a clean self-stop). It holds the scheduler (default 30 min), the deterministic sync engine, the Claude CLI driver, Google Calendar writes, the SQLite state DB and the named-pipe server `\\.\pipe\KldCalendarSync`.
- **KldSync.Tray**: WinForms tray app (auto-start via `HKLM\...\Run`). Menu: Sync now · Settings… · Open log folder · Pause/Resume · Exit. The tooltip shows state, last sync and counts. It also holds the Settings window and the first-run wizard (Claude → Microsoft 365 → Google → test sync).
- **KldSync.Core**: models, settings, normalization/sort/dedup/hash, diff planner, stream-json parser, Claude CLI wrapper, Google gateway + OAuth (DPAPI token store), SQLite state, and the pipe protocol.
- **KldSync.Tests**: 38 xUnit tests, offline with `FakeM365Source` + `FakeGoogleGateway`, plus an opt-in test against a captured real stream.
- **Installer**: WiX v5 `installer\KldSync.Installer.wixproj` → `calendar-sync\KldCalendarSync.msi` (~77 MB, self-contained, built by `build.ps1`).

## Verified on this machine (2026-11-22/23)

| Check | Result |
|---|---|
| Headless fetch as user and as **SYSTEM** (spike) | 41/41 events, 4 pages, `result=success` |
| `dotnet build` / `dotnet test` | 0 warnings (Core: TreatWarningsAsErrors), 38/38 passed |
| Install (`msiexec /i … /l*v`) | service RUNNING, delayed auto-start, recovery set, user start/stop rights, data folder ACL |
| First real sync | 41 M365 events (next 30 days) → **41 created** in Google calendar "KLD" (created by the app). No attendees, no Teams details |
| Second sync (Sync now, full reconcile) | `insert=0 update=0 delete=0 unchanged=41` → **zero writes** |
| Uninstall | `sc query KldCalendarSync` → 1060; no processes; `C:\Program Files\KLD Calendar Sync` gone; `%ProgramData%\KldCalendarSync` gone; Run key, `HKLM\Software\KldCalendarSync`, Start Menu folder and ARP entry gone. Google calendar kept |
| Reinstall (full UI, "Launch" checkbox) + wizard | Claude login, `get_me` → `$KLD_M365_UPN`, Google consent, test sync: 42 source / 42 in Google / **0 writes** (state rebuilt from the Google tags) |

## Connector tool names and CLI flags

- Connector: `claude.ai Microsoft 365` (`https://microsoft365.mcp.claude.com/mcp`)
- Tools: `mcp__claude_ai_Microsoft_365__outlook_calendar_search` (sync), `mcp__claude_ai_Microsoft_365__get_me` (account check). Both are discovered from the CLI's `system/init` event and stored in settings.
- CLI: Claude Code **2.1.330** standalone, `%USERPROFILE%\.local\bin\claude.exe`
- Environment: `CLAUDE_CONFIG_DIR=C:\ProgramData\KldCalendarSync\claude`, `MCP_CONNECTION_NONBLOCKING=false`, `DISABLE_AUTOUPDATER=1`. Working directory `C:\ProgramData\KldCalendarSync\work`, stdin closed.

```
claude -p "<paging prompt, limit 12>" --output-format stream-json --verbose --model haiku --effort low
  --tools "" --allowedTools mcp__claude_ai_Microsoft_365__outlook_calendar_search
  --no-session-persistence --setting-sources "" --disable-slash-commands --max-turns 10
  --disallowedTools mcp__claude_ai_Gmail mcp__claude_ai_Google_Calendar mcp__claude_ai_Google_Drive mcp__claude_ai_Claude_Docs
                    <the other 48 mcp__claude_ai_Microsoft_365__* tools, cached in settings.deniedTools>
```

Not used: `--bare` (it disables subscription OAuth) and `--strict-mcp-config` (it hides claude.ai connectors). Login: `claude auth login --claudeai`. Status: `claude auth status`. Logout: `claude auth logout`.

## Where everything lives

| Item | Path |
|---|---|
| Program | `C:\Program Files\KLD Calendar Sync\` (`KldSync.Tray.exe`, `service\KldSync.Service.exe`, `uninstall.cmd`, `postinstall.cmd`) |
| Settings | `C:\ProgramData\KldCalendarSync\settings.json` |
| Logs | `C:\ProgramData\KldCalendarSync\logs\service-YYYYMMDD.log` (14 days) |
| State DB | `C:\ProgramData\KldCalendarSync\state.db` |
| **Secret**: Claude login | `C:\ProgramData\KldCalendarSync\claude\.credentials.json` (+ `.claude.json`) |
| **Secret**: Google OAuth client | `C:\ProgramData\KldCalendarSync\google_credentials.json` (source: repo root, git-ignored) |
| **Secret**: Google refresh token | `C:\ProgramData\KldCalendarSync\google_token.bin`, DPAPI LocalMachine + app entropy |

The ACL on `C:\ProgramData\KldCalendarSync` allows SYSTEM (F), Administrators (F) and the installing user (M) only. The service DACL adds start/stop for the installing user.

## LLM calls and tokens per cycle

- **1** `claude -p` call per cycle (the schedule or Sync now). It makes 4 tool calls (pages of 12) for ~41 events, in 5 turns and ~10–14 s.
- Measured: input ~10, output ~950–1,050, cache-create ~69–74k, cache-read ~144–149k tokens. That is about **220k tokens, mostly cached**, ≈ $0.016 API-equivalent (it is billed to the Pro plan, not paid).
- Pro usage: about **+1 %** of the 5-hour window per cycle (observed 0.15 → 0.16). 7-day impact is small. Cycles are skipped automatically above 85 % five-hour use.
- Other LLM calls happen only on *Check Microsoft 365* (one `get_me`, ~1 tool call) and one free tool-discovery start (killed after init) when the deny-list cache is empty.
- Scheduled cycles with an unchanged event list make **zero Google API writes** (and skip reading Google).

## Known limitations

- `claude.exe` lives in your user profile. The service (SYSTEM) uses it through the path the tray stores. If the CLI is moved or removed, the service reports "Not configured" until the path is fixed in Settings.
- The Claude CLI login lasts about 28 days and refreshes itself when used. If it ever lapses, a balloon asks you to log in again.
- If the Google OAuth consent screen is in **Testing** mode, the refresh token expires after 7 days ("Re-authorize Google" balloon). Publish the consent screen to production to avoid this (see README).
- Change detection is a content hash, because the connector doesn't return `lastModified`/`iCalUId`. Same-key duplicates keep the first in sort order.
- Description, attendees and body are never copied unless *Include meeting details* is on, and then only the connector's ~250-character `summary`.
- About 108 events per 30 days is the ceiling with `--max-turns 10` and `limit 12`. More fails the cycle safely (no Google changes). Raise `claudeMaxTurns` in `settings.json` if needed.
- Uninstall also deletes the Claude login in `%ProgramData%`, so a reinstall needs a new Claude login and Google consent. A major upgrade (newer MSI over an older one) keeps all data.
- The CLI's model text is ignored. Only raw tool results are used, so a connector format change shows up as a failed cycle, not as wrong data.
- An unrelated "Work (Synced)" calendar in your Google account (from another tool) is left alone.
