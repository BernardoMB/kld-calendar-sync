# Microsoft 365 connector: test results (2026-11-22)

These are live test results from the claude.ai Microsoft 365 connector, run from a Claude Code desktop session on this PC. The build prompt (`inception-single-shot-prompt.md`) relies on these facts. Treat them as ground truth.

## 1. Connection and identity

| Check | Result |
|---|---|
| `get_me` | OK. Corporate account `$KLD_M365_UPN` (UPN), mail `$KLD_M365_MAIL`. The tenant is $KLD_M365_TENANT. |
| `get_granted_scopes` | OK. Includes **`Calendars.Read`** and `Calendars.Read.Shared`. All scopes are **read-only**, so the connector can't write to M365. That's fine, the app only reads. |
| `outlook_calendar_search` (next 30 days) | OK. **41 events** between 2026-11-22 and 2026-12-22. |

In this session the tools are named `mcp__<connector-uuid>__outlook_calendar_search` and `mcp__<connector-uuid>__get_me`. The connector UUID here was `1f2a565a-1e60-4be2-9f53-c94a4f06ace0`. **Under the headless `claude` CLI the prefix may differ.** Find it at runtime by matching the `outlook_calendar_search` suffix in the CLI's `init` event (`--output-format stream-json --verbose` lists every tool name in its first `system/init` message).

## 2. `outlook_calendar_search` contract (observed)

Arguments that work for a sync:

```json
{ "query": "*", "afterDateTime": "<now ISO>", "beforeDateTime": "<now+30d ISO>",
  "limit": 25, "offset": 0, "order": "oldest" }
```

- **At most 25 events per call.** Paging: the **last element** of the result is a footer object, not an event:
  - more pages: `{"moreResults":true,"nextOffset":25,"totalResultCount":41,"note":"..."}`
  - last page: `{"totalResultCount":41}`
  - Keep calling with `offset = nextOffset` until there is no `nextOffset`. My 30 days needed **2 calls** (offset 0 and 25).
- Paging is stable. Running the same query again returns the same ids in the same order.
- The MCP result is a list of text content blocks, **one JSON object per block** (one block per event, plus the footer block).

Fields on each event object (all 41 had all of them):

| Field | Example / notes | Use in sync |
|---|---|---|
| `id` | `AAkBOQAICN9I9Leig...AAAOmTuEAABA=` | **Primary key.** Stable across calls. It is the **occurrence id**: each instance of a recurring meeting has its own id. |
| `uri` | `calendar:///events/<url-encoded id>` | ignore |
| `subject` | `"Platform Daily"` | title |
| `start` / `end` | `{"dateTime":"2026-11-23T14:30:00.0000000","timeZone":"UTC"}` | Wall-clock time in the named zone. Here it was **always `UTC`**, but parse the `timeZone` field in general (Windows or IANA name). 7 fractional digits, no `Z`. |
| `isAllDay` | bool | all-day handling |
| `isCancelled` | bool | cancelled → delete from Google |
| `showAs` | `"tentative"`, `"busy"`, `"free"`, `"oof"`, `"workingElsewhere"` | transparency |
| `location` | string, often `"Microsoft Teams Meeting"` | location |
| `summary` | First ~250 chars of the body as plain text. **Contains the Teams join URL, meeting ID and passcode.** | Optional description (see privacy note) |
| `organizer`, `organizerName`, `attendees[]`, `namedAttendees[]`, `isOrganizer`, `importance`, `categories`, `calendarName`, `webLink`, `offset` | — | **Not needed.** Drop them. |
| `recurrence` | **always `null`** in search results, even for daily meetings | Recurring series come back **already expanded into instances**. Don't try to rebuild series. |

**Not available from search:** `iCalUId`, `seriesMasterId`, `lastModifiedDateTime`, `type`. Getting them would need `read_resource` on each event, which is one extra tool call per event and a large HTML body, so **don't call `read_resource` in the sync**. Detect changes with a **content hash** over (subject, start, end, timeZone, isAllDay, showAs, location, isCancelled), and use `id` as the key.

## 3. Size and cost (important for "use as few LLM calls as possible")

- Each event object is **~2.7–3.2 KB** of JSON. Most of it is attendee lists and the summary. One page of 25 events ≈ **80 KB** (~20k tokens).
- 41 events ≈ **~120 KB of tool output per sync** (~30k input tokens). At a 30-minute interval that is 48 syncs/day, roughly **1.5M input tokens/day** against the Pro plan. That can run into Pro usage limits.
- What follows from that:
  1. **Never have the model re-type the events.** Run `claude -p --output-format stream-json --verbose` and have the service **read the raw `tool_result` blocks from the stream** (the `user` messages that carry `tool_result` for `outlook_calendar_search`). The model's final answer is just `DONE <pages>` or `ERROR <reason>`. Output tokens are then close to zero, and the data can't be mangled by the model.
  2. Use the cheapest model (`--model haiku`), `--max-turns` ≈ 2 + pages, low effort, `--no-session-persistence`, `--setting-sources ""`, `--disable-slash-commands`, and `--tools ""` so no built-in tools load. Let only the connector's search tool through `--allowedTools`.
  3. Settings should show "approx. tokens per sync" (from the CLI's `result` event usage) so I can raise the interval if I hit limits.
  4. Back off on usage-limit errors (see the main prompt).

## 4. Privacy note

`summary` holds Teams join links and passcodes, and `attendees` holds colleagues' email addresses. My Google calendar is personal. Default: **don't copy attendees ever, and don't copy `summary`**. Add a Settings checkbox "Include meeting details (Teams link) in description" (default **off**). When it's on, copy only `summary`.

## 5. Headless CLI facts on this PC

- No `claude` on PATH. The Claude desktop app bundles one at
  `C:\Users\$KLD_WINDOWS_USER\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\claude-code\2.1.326\d31a4581af92\claude.exe` (version **2.1.326**). This path is versioned and changes when the app updates. **The app must not depend on it.** Install the official standalone CLI (`irm https://claude.ai/install.ps1 | iex`) and set its path in Settings, with auto-detection: `where claude`, `%USERPROFILE%\.local\bin\claude.exe`, then npm global.
- The standalone CLI is **not logged in** by default (`claude auth status` → `loggedIn:false`). The desktop app's login isn't shared with it.
- Login command: `claude auth login --claudeai`, with `CLAUDE_CONFIG_DIR` pointing at the app's config dir. It opens the browser. If the browser can't hand the code back, it prints a URL and waits for `Paste code here if prompted >` on stdin, so the tray must run it in a **visible console window**, not hidden. The OAuth scopes it asks for include **`user:mcp_servers`**, which is what makes claude.ai connectors (Microsoft 365) available to the CLI.
- Status check: `claude auth status` prints JSON (`loggedIn`, `authMethod`, `configDirectory`, ...). Use it for the Settings status panel. Logout: `claude auth logout`.
- Other useful commands: `claude mcp list`, `claude mcp login <name>` (it can authenticate a claude.ai connector), `claude setup-token` (long-lived token; **don't use it**, because it may not carry connector access).
- Relevant `-p` flags in 2.1.326: `--output-format json|stream-json`, `--verbose`, `--json-schema`, `--model`, `--fallback-model`, `--allowedTools`, `--disallowedTools`, `--tools`, `--append-system-prompt`, `--system-prompt`, `--max-budget-usd` (API only), `--no-session-persistence`, `--setting-sources`, `--strict-mcp-config` (**don't use it**: it would hide the claude.ai connectors), `--permission-mode`, `--effort`.
- `--bare` is **unusable**: it disables OAuth, so a subscription login can't be used.

## 6. Headless end-to-end test: PASSED (2026-11-22)

Setup: standalone CLI 2.1.326, a fresh isolated `CLAUDE_CONFIG_DIR`, `claude auth login --claudeai`. The login needed the **"Paste code here" step**: the browser shows a code and I pasted it into the console. The first attempt failed silently when the console closed before the code was pasted. That left `oauthAccount` in `.claude.json` but **no `.credentials.json`**, and `auth status` said `loggedIn:false`. The wizard must check `claude auth status` → `loggedIn:true` after the login console exits, and offer "Try again" when it's false.

After login:
- `claude auth status` → `loggedIn:true`, `authMethod:"claude.ai"`, `subscriptionType:"pro"`, **`loginExpiresAt` ≈ 28 days out**. The CLI refreshes the token on its own when it's used. The status panel shows this date, and the service raises a tray balloon if `auth status` ever says `loggedIn:false`.
- Credentials are stored as **plain files in `CLAUDE_CONFIG_DIR`**: `.credentials.json` (token) and `.claude.json` (account and settings). They are not in Windows Credential Manager. So pointing the LocalSystem service at the same `CLAUDE_CONFIG_DIR` should work. ACL that folder to SYSTEM + Administrators + my user. (**Not yet tested as SYSTEM.** The build must still check this, see the main prompt §3.5.)
- `claude mcp list` shows the claude.ai connectors with no extra setup: `claude.ai Microsoft 365: https://microsoft365.mcp.claude.com/mcp - ✔ Connected` (plus Claude Docs, Google Calendar, Gmail, Google Drive).
- **Headless tool name: `mcp__claude_ai_Microsoft_365__outlook_calendar_search`.** That's different from the desktop app's UUID prefix. Read it from the `system/init` event and don't hard-code it.

### Gotchas found (each one broke a test run)

| # | Problem | Fix |
|---|---|---|
| 1 | In `-p` mode claude.ai connectors connect **asynchronously**. The first run started with `mcp_servers: status "pending"`, **0 tools**, and the model said the tool didn't exist. | Set env **`MCP_CONNECTION_NONBLOCKING=false`**. Then init shows `Microsoft 365=connected` and the tools are present. Also check the init event: if the search tool is missing, fail the cycle with "M365 connector not available" and don't send the prompt. |
| 2 | **`limit 25` is too big.** One page is ~80 KB, and the CLI swaps the result for an error (`exceeds maximum allowed tokens`) or a `<persisted-output>` file pointer. The model can't see `nextOffset` and gives up. `MAX_MCP_OUTPUT_TOKENS=60000` did **not** help, because a separate ~50 KB inline limit applies. | Use **`limit 12`**. A page of 15 measured 48 KB, right at the edge, so 12 leaves room for meetings with long notes. If any `tool_result` still contains `persisted-output` or `exceeds maximum`, the service retries the whole cycle once with `limit 8`. |
| 3 | All connector tools load by default (98 tools; 50 after denying the other servers). Their definitions inflate every turn's input. | Pass `--disallowedTools` with the other servers' prefixes (`mcp__claude_ai_Gmail`, `mcp__claude_ai_Google_Calendar`, `mcp__claude_ai_Google_Drive`, `mcp__claude_ai_Claude_Docs`) **and every other `mcp__claude_ai_Microsoft_365__*` tool**, taken from the init list. Then init shows **only** `outlook_calendar_search`. Doing that discovery per run costs a second process, so cache the list of names to deny in settings and refresh it only when init shows tools you haven't seen before. |
| 4 | Without `< /dev/null` (no stdin), the CLI waits 3 s and prints a warning. | Start the process with stdin redirected and closed. |
| 5 | `--no-session-persistence` still leaves `projects\<cwd-slug>\` folders in `CLAUDE_CONFIG_DIR`. | Always run from one fixed empty working dir (`%ProgramData%\KldCalendarSync\work`) and delete `CLAUDE_CONFIG_DIR\projects\*` after each cycle. |

### Measured cost per sync (41 events, 30-day window, `haiku`)

| Run | Settings | Calls | Turns | Cache-create tokens | Cache-read tokens | Output tokens | Equivalent $ | Time |
|---|---|---|---|---|---|---|---|---|
| run2 | limit 25 then the model fell back to 10; 50 tools loaded | 6 | 7 | 73,706 | 483,443 | 1,866 | 0.044 | 21 s |
| **run4** | **limit 15, only the search tool, `--effort low`** | **3** | **4** | **71,376** | **95,842** | **746** | **0.016** | **13 s** |

The Pro plan's `rate_limit_event` (in the stream) showed **5-hour utilization 0.18 → 0.19** and 7-day utilization unchanged at 0.40 across four test runs. So at 48 runs/day the cost is acceptable. The service should log `rate_limit_info.unifiedWindows` from each run, show it in Settings, and **skip a cycle when five_hour utilization > 0.85** so it never uses up my interactive quota.

All 41 events arrived as individual JSON text blocks inside the `tool_result` content of `user` messages, with **41 unique ids**. The page footers (`nextOffset` 15 → 30 → none, `totalResultCount` 41) were in the same place as in the interactive test. The model's final text was just `DONE 3`.

### The command that worked (template for the service)

```
env: CLAUDE_CONFIG_DIR=%ProgramData%\KldCalendarSync\claude
     MCP_CONNECTION_NONBLOCKING=false
cwd: %ProgramData%\KldCalendarSync\work   (empty)
stdin: closed

claude -p "<paging prompt with ISO window, limit 12>"
  --output-format stream-json --verbose
  --model haiku --effort low
  --tools ""
  --allowedTools mcp__claude_ai_Microsoft_365__outlook_calendar_search
  --disallowedTools mcp__claude_ai_Gmail mcp__claude_ai_Google_Calendar mcp__claude_ai_Google_Drive mcp__claude_ai_Claude_Docs <every other mcp__claude_ai_Microsoft_365__* tool>
  --no-session-persistence --setting-sources "" --disable-slash-commands
  --max-turns 10
```

Paging prompt that worked:

> Call outlook_calendar_search with query "*", afterDateTime "<startZ>", beforeDateTime "<endZ>", limit 12, order "oldest", offset 0. If the last item of the result contains nextOffset, call it again with offset = nextOffset. Repeat until there is no nextOffset. Do not summarize or repeat any event data. When finished reply with exactly: DONE <number of calls made>

Rules for parsing the stream (service side): read the stream line by line as JSON. Take the `system/init` event (tools, mcp_servers status), each `assistant` `tool_use`, each `user` `tool_result` (each text block is one JSON object: an event if it has `id`, otherwise the paging footer), `rate_limit_event`, and the final `result` (`subtype`, `num_turns`, `usage`, `total_cost_usd`). The cycle **succeeds only if** `result.subtype == "success"`, every footer chain ends without `nextOffset`, and the number of unique event ids == `totalResultCount`. Otherwise make **no Google changes** in that cycle. Above all, never delete Google events based on a partial fetch.

### Side discovery

The CLI also sees a **claude.ai Google Calendar** connector. Don't use it. Google writes go through `google_credentials.json` and the Google API directly, so they cost no LLM calls.
