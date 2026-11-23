# Phase A spike — headless Claude CLI + claude.ai Microsoft 365 connector

Date: 2026-11-22. Machine: Windows 11 Pro 10.0.26200. Scripts: `scripts/claude-login.ps1`, `scripts/spike-fetch.ps1`, `scripts/spike-system.ps1`.

## 1. Install the CLI

```
irm https://claude.ai/install.ps1 | iex
```

Result: Claude Code **2.1.330** native build at `C:\Users\$KLD_WINDOWS_USER\.local\bin\claude.exe` (not on PATH; the app auto-detects it and stores the path in settings).
Flags confirmed from `claude --help` (2.1.330): `-p`, `--output-format stream-json`, `--verbose`, `--model`, `--effort`,
`--tools`, `--allowedTools`, `--disallowedTools`, `--no-session-persistence`, `--setting-sources`, `--disable-slash-commands`.
`--max-turns` is not listed in help but is accepted (worked in every run). `claude auth login --claudeai|--console|--sso|--email`, `claude auth status`, `claude auth logout`.

## 2–3. Isolated config dir + login

`CLAUDE_CONFIG_DIR=C:\ProgramData\KldCalendarSync\claude`, visible console, `claude auth login --claudeai` → browser → paste code.
`claude auth status` → `loggedIn: true`, `authMethod: claude.ai`, `subscriptionType: pro`, `loginExpiresAt` ≈ 29 days out.
Files created: `.credentials.json`, `.claude.json` (plain files in the config dir).

## 4. Connector

`claude mcp list` (same config dir):

```
claude.ai Microsoft 365: https://microsoft365.mcp.claude.com/mcp - ✔ Connected
```

(+ Claude Docs, Google Calendar, Google Drive, Gmail.) Exact tool names from the `system/init` event:

- `mcp__claude_ai_Microsoft_365__outlook_calendar_search`
- `mcp__claude_ai_Microsoft_365__get_me`

The M365 server exposes 50 tools; the app denies the 49 it doesn't use (learned from init, cached in settings).

### Tool discovery without a model turn

`claude -p "Reply with exactly: OK" --output-format stream-json --verbose ...` → the first line is `system/init` with all tool
names. The service reads that line and kills the process (no completion needed). A full one-turn run costs ~$0.001.

## 5. Headless fetch (as the user)

Command (exactly what the service runs):

```
env: CLAUDE_CONFIG_DIR=C:\ProgramData\KldCalendarSync\claude  MCP_CONNECTION_NONBLOCKING=false  DISABLE_AUTOUPDATER=1
cwd: C:\ProgramData\KldCalendarSync\work   stdin: closed
claude -p "<paging prompt, limit 12>" --output-format stream-json --verbose --model haiku --effort low --tools ""
  --allowedTools mcp__claude_ai_Microsoft_365__outlook_calendar_search
  --disallowedTools mcp__claude_ai_Gmail mcp__claude_ai_Google_Calendar mcp__claude_ai_Google_Drive mcp__claude_ai_Claude_Docs <49 other M365 tools>
  --no-session-persistence --setting-sources "" --disable-slash-commands --max-turns 10
```

Result: `result/success`, `num_turns=5`, final text `DONE 4`, **4 tool calls, 41 events, 41 unique ids == totalResultCount 41**, 14 s.
Usage: input 8, output 1,048, cache-create 71,723, cache-read 81,033 tokens; equivalent cost $0.0157.
Init showed only `outlook_calendar_search`.

`rate_limit_event` shape (camelCase `resetsAt`, epoch seconds):

```json
{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795401600,"rateLimitType":"five_hour",
 "unifiedWindows":{"five_hour":{"utilization":0.32,"resetsAt":1795401600,"status":"allowed"},
                   "seven_day":{"utilization":0.42,"resetsAt":1795482000,"status":"allowed"}}}}
```

The C# parser (`ClaudeStreamParser`) was run against the captured stream (`RealStreamTests`, gated by `KLD_SAMPLE_STREAM`): 4 pages, 41 events, complete.

## 6. Same call as LocalSystem — PASSED

`scripts/spike-system.ps1` (elevated) registered a one-shot scheduled task running as `SYSTEM` with the same script and
config dir. Meta: `exit=0 elapsed=16.6s user=NT AUTHORITY\SYSTEM`, task result 0. Stream: `result/success`, **41/41 events**, 4 pages.

So the login done interactively by the user in `C:\ProgramData\KldCalendarSync\claude` carries over to LocalSystem
unchanged — credentials are plain files in `CLAUDE_CONFIG_DIR`, not in Credential Manager, and the CLI binary in the
user's profile is readable by SYSTEM. No fallback (running the service as the user) is needed.
