# Phase A spike: one headless claude -p call that pages outlook_calendar_search
# and writes the raw stream-json to a file. Usage:
#   spike-fetch.ps1 -Out <file> [-Claude <path to claude.exe>] [-Limit 12] [-InitOnly]
param(
    [Parameter(Mandatory)] [string] $Out,
    [string] $Claude = "$env:USERPROFILE\.local\bin\claude.exe",
    [int] $Limit = 12,
    [string] $Deny = "",
    [switch] $InitOnly
)
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:ProgramData 'KldCalendarSync'
$env:CLAUDE_CONFIG_DIR = Join-Path $data 'claude'
$env:MCP_CONNECTION_NONBLOCKING = 'false'
$env:DISABLE_AUTOUPDATER = '1'
$work = Join-Path $data 'work'
New-Item -ItemType Directory -Force $work | Out-Null
Set-Location $work

$now = [DateTime]::UtcNow
$start = $now.ToString("yyyy-MM-ddTHH:mm:ssZ")
$end = $now.AddDays(30).ToString("yyyy-MM-ddTHH:mm:ssZ")
$prompt = "Call outlook_calendar_search with query `"*`", afterDateTime `"$start`", beforeDateTime `"$end`", limit $Limit, order `"oldest`", offset 0. If the last item of the result contains nextOffset, call it again with offset = nextOffset. Repeat until there is no nextOffset. Do not summarize or repeat any event data. When finished reply with exactly: DONE <number of calls made>"
if ($InitOnly) { $prompt = "Reply with exactly: OK" }

$denyList = @('mcp__claude_ai_Gmail','mcp__claude_ai_Google_Calendar','mcp__claude_ai_Google_Drive','mcp__claude_ai_Claude_Docs')
if ($Deny) { $denyList += ($Deny -split ',') }

$argList = @('-p', $prompt, '--output-format', 'stream-json', '--verbose', '--model', 'haiku', '--effort', 'low',
    '--tools', '""', '--allowedTools', 'mcp__claude_ai_Microsoft_365__outlook_calendar_search',
    '--disallowedTools') + $denyList + @('--no-session-persistence', '--setting-sources', '""', '--disable-slash-commands', '--max-turns', '10')

$sw = [Diagnostics.Stopwatch]::StartNew()
$null | & $Claude @argList 2>&1 | Out-File -Encoding utf8 $Out
"exit=$LASTEXITCODE elapsed=$($sw.Elapsed.TotalSeconds)s user=$([Security.Principal.WindowsIdentity]::GetCurrent().Name)" | Out-File -Append -Encoding utf8 "$Out.meta"
Remove-Item -Recurse -Force (Join-Path $env:CLAUDE_CONFIG_DIR 'projects\*') -ErrorAction SilentlyContinue
