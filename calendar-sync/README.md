# KLD Calendar Sync

Copies the corporate **Microsoft 365** calendar into the personal **Google Calendar "KLD"** every 30 minutes, for the next 30 days.
M365 is read only through the **claude.ai Microsoft 365 connector**, using the headless Claude Code CLI on a Claude Pro subscription. There is no Graph API, no Azure app and no other MCP server. Google is written directly with the Google Calendar API.

Two processes:

- **KldSync.Service**: Windows service `KldCalendarSync` (LocalSystem, Automatic (Delayed Start)). It holds the scheduler, sync engine, Claude CLI calls, Google writes, SQLite state and a named-pipe server.
- **KldSync.Tray**: tray icon for the logged-on user. It holds the Settings window, the first-run wizard and the interactive logins. It auto-starts via `HKLM\...\Run`.

## Build

Prerequisites: .NET SDK 11, `google_credentials.json` (OAuth client of type *installed*) in the repo root.

```powershell
cd calendar-sync
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This restores, builds, runs the tests, publishes both apps (self-contained win-x64), builds the WiX v5 MSI and copies it to `calendar-sync\KldCalendarSync.msi`. The build fails with a clear message if `google_credentials.json` is missing. Add `-SkipTests` to skip the tests.

### Building on another machine (fresh clone)

1. **Install the .NET 11 SDK.** It's the only tool you need. WiX is pulled in as a NuGet package (`WixToolset.Sdk/5.0.2`) during the build, so there's nothing to install for it. The first build needs internet access to download packages.
2. **Clone the repo:**
   ```powershell
   git clone <your-repo-url> kld-calendar-sync
   ```
3. **Copy `google_credentials.json` into the repo root** (`kld-calendar-sync\google_credentials.json`, next to the `calendar-sync` folder, not inside it). It's git-ignored, so the clone doesn't include it. Copy it from a machine that has it, over a private channel (USB stick, personal cloud drive). Never commit it.
4. **Build:**
   ```powershell
   cd kld-calendar-sync\calendar-sync
   ```
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
   ```
5. The MSI is at `calendar-sync\KldCalendarSync.msi`. It's git-ignored too. **Keep it private: it contains the Google OAuth client secret.** Then follow [Install](#install).

To install on another machine without building, copy just `KldCalendarSync.msi` there. It's self-contained, so that machine needs no .NET.

## Install

1. Install the Claude Code CLI once (as yourself): `irm https://claude.ai/install.ps1 | iex` → `%USERPROFILE%\.local\bin\claude.exe`.
2. Double-click `KldCalendarSync.msi` (or `msiexec /i KldCalendarSync.msi /l*v install.log`) and approve UAC.
   Leave **Launch KLD Calendar Sync** ticked on the last page.

## First run (wizard)

The tray opens the wizard on first start. The service does nothing ("Not configured") until steps 1–3 are green.

1. **Log in to Claude**: a console window opens and runs `claude auth login --claudeai` against the app's own config dir (`%ProgramData%\KldCalendarSync\claude`). Approve in the browser. If the browser shows a code, paste it into the console and press Enter. The wizard then checks `claude auth status` → `loggedIn: true`, and offers *Retry* if not.
2. **Microsoft 365**: *Check Microsoft 365* makes one `get_me` call through Claude and shows the signed-in M365 account. If the connector is missing or not authorized: *Open connectors page* (`https://claude.ai/settings/connectors`), connect **Microsoft 365**, then *Check again*.
3. **Authorize Google**: opens the Google consent page (loopback redirect `http://127.0.0.1:<port>`, scope `calendar`, offline access). Choose your personal Google account. The refresh token is stored DPAPI-encrypted (LocalMachine) in `%ProgramData%\KldCalendarSync\google_token.bin`.
4. **Run test sync**: shows created / updated / deleted / unchanged.

## Tray menu

*Sync now* · *Settings…* · *Open log folder* · *Pause/Resume* · **Exit**. The tooltip shows the state and the last sync time and counts.
**Exit** stops the service (it stops itself on request) and closes the tray. At the next logon the tray starts the service again and resumes.

## Problem alerts

When something needs your attention, a small card appears in the **bottom-right corner of the desktop** and stays there, always on top, without taking focus. It has two buttons: **Go to Settings** (to re-authenticate or fix the issue) and **Dismiss**. At the same time the tray icon gets a **red dot**, and the tooltip and Settings → Status show the problem.

| Problem | Typical fix (in Settings) |
|---|---|
| Microsoft 365 connector not reachable (connector missing/unauthorized in Claude, or the `get_me` check failed) | *Change Microsoft account* / *Check Microsoft 365* |
| Google Calendar not reachable, or Google authorization expired/revoked (`invalid_grant`) | *Re-authorize Google* |
| Claude logged out, or Claude reported an auth/usage-limit error | *Change Claude account* (usage limits clear by themselves) |
| A sync failed for any other reason (incomplete fetch, Google write errors…), no Google changes were made | *Sync now* to retry; check the log |
| The sync service is not running for more than 60 s (the tray also tries to restart it every 30 s) | *Start service* |

- The card disappears by itself as soon as the problem is fixed (the next good sync or a successful check).
- **Dismiss** hides it for that problem. It comes back if a *different* problem appears, if the same problem is fixed and happens again, or after **4 hours** if it is still not fixed. The red dot on the tray icon stays until the problem is fixed.
- Skipping a cycle because the Pro usage window is above 85 % is not a problem and shows no alert.

## Settings

- Google target calendar name (default `KLD`, created if missing), sync interval (5–1440 min, default 30), *Include meeting details (Teams link) in description* (default **off**), path to `claude.exe`.
- **Change Claude account**: `claude auth logout`, then the same visible-console login.
- **Change Microsoft account**: opens claude.ai → Settings → Connectors with instructions (disconnect Microsoft 365, connect again with the other account), then checks with one `get_me` call.
- **Re-authorize Google**: runs the consent again.
- **Status**: Claude logged in (account, login expiry), M365 reachable (account), Google reachable, last sync and counts, next sync, tokens per sync, and both Pro usage windows (5-hour / 7-day).
- *Save* applies immediately (`ReloadSettings` over the pipe; no restart).

## How a sync works

1. Quota guard: skip if the last run reported 5-hour Pro utilization > 85 %.
2. **One** `claude -p` call (Haiku, low effort, only `outlook_calendar_search` loaded and allowed, every other tool denied). The model only pages (`limit 12`, `offset = nextOffset`) and answers `DONE <n>`. The service reads the events from the raw `tool_result` blocks of the `stream-json` output, never from the model's text. The cycle continues only if `result=success`, the last footer has no `nextOffset`, and unique ids == `totalResultCount`. Otherwise it makes **no Google changes**.
3. Normalize (trim, UTC instants, IANA zone), keep events that start in `[now, now+30d)`, sort by (start, key), dedup (same id; same subject+start+end), and drop cancelled ones.
4. SHA-256 over the sorted list. Unchanged since the last good cycle → zero Google writes ("No changes"). *Sync now* always reconciles.
5. Diff against Google events tagged `extendedProperties.private.kldSource=m365` (`kldKey`, `kldHash`): insert / update / delete, and remove duplicates of a key. Writes are batched, and 403/429 are retried with backoff. **Events you add to KLD yourself are never touched.** Attendees are never copied, so Google never sends invitations.

Typical cost: 1 claude call, 4 tool pages for ~41 events, ~10 s, ~220k (mostly cached) input tokens, ~1k output, about 1 % of the Pro 5-hour window.

## Files and secrets

| What | Where |
|---|---|
| Program | `C:\Program Files\KLD Calendar Sync\` (`KldSync.Tray.exe`, `service\`, `uninstall.cmd`, `postinstall.cmd`) |
| Settings | `%ProgramData%\KldCalendarSync\settings.json` |
| Logs (14 days) | `%ProgramData%\KldCalendarSync\logs\service-YYYYMMDD.log` |
| State DB | `%ProgramData%\KldCalendarSync\state.db` (rebuilt from the Google tags if deleted) |
| Claude login | `%ProgramData%\KldCalendarSync\claude\` (`.credentials.json`, `.claude.json`) |
| Google OAuth client | `%ProgramData%\KldCalendarSync\google_credentials.json` |
| Google refresh token | `%ProgramData%\KldCalendarSync\google_token.bin` (DPAPI LocalMachine + app entropy) |

The data folder ACL allows only SYSTEM, Administrators and the installing user.

## Troubleshooting

- **"Not configured"**: open the wizard from Settings → *Run setup wizard…*.
- **Claude logged out / auth error**: Settings → *Change Claude account*. The CLI login lasts about 4 weeks and refreshes itself when used.
- **"M365 connector not available"**: claude.ai → Settings → Connectors → connect Microsoft 365, then Settings → *Check Microsoft 365*.
- **"Re-authorize Google"** balloon (`invalid_grant`): if your Google Cloud OAuth consent screen is in **Testing** mode, refresh tokens expire after **7 days**. Fix it for good: Google Cloud Console → APIs & Services → OAuth consent screen → **Publish app** ("In production"). For a personal app with the calendar scope you can ignore the "unverified app" warning on your own account. Then Settings → *Re-authorize Google*.
- Usage-limit or auth errors back off exponentially (interval × 2, up to 4 h) and show one balloon.
- Logs: tray → *Open log folder*.

## Uninstall

Settings → Apps → Installed apps → *KLD Calendar Sync* → Uninstall. You can also use Control Panel → Programs and Features, Start Menu → *Uninstall KLD Calendar Sync*, or `C:\Program Files\KLD Calendar Sync\uninstall.cmd`.
This stops and deletes the service, closes the tray, removes the Run entry, the shortcuts, all program files **and `%ProgramData%\KldCalendarSync`** (settings, logs, DB, tokens, Claude login).
**The Google calendar "KLD" and its events stay.** They are your data; delete the calendar in Google Calendar if you want it gone.
The Claude Code CLI in `%USERPROFILE%\.local\bin` was installed separately and is not removed.

## Development

`dotnet test tests\KldSync.Tests` runs the engine against `FakeM365Source` and a fake Google gateway (no network).
`KLD_SAMPLE_STREAM=<captured stream-json>` additionally parses a real captured CLI stream. Never commit such a capture, because it contains calendar data.
Spike scripts: `scripts\spike-fetch.ps1`, `scripts\spike-system.ps1` (see `docs\SPIKE.md`).
