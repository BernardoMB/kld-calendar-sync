# Phase A spike, step 5: run the same headless fetch as LocalSystem through a one-shot scheduled task.
# Must be run elevated. Writes %ProgramData%\KldCalendarSync\spike-system.jsonl(+.meta) and removes the task afterwards.
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:ProgramData 'KldCalendarSync'
$out = Join-Path $data 'spike-system.jsonl'
$claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe'
$fetch = Join-Path $PSScriptRoot 'spike-fetch.ps1'
$deny = (Get-Content (Join-Path $data 'spike-deny.txt') -Raw).Trim()
Remove-Item "$out*" -ErrorAction SilentlyContinue

$name = 'KldSpikeAsSystem'
$arg = "-NoProfile -ExecutionPolicy Bypass -File `"$fetch`" -Out `"$out`" -Claude `"$claude`" -Deny `"$deny`""
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arg
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName $name
$deadline = (Get-Date).AddMinutes(5)
do { Start-Sleep -Seconds 2 } while ((Get-ScheduledTask -TaskName $name).State -eq 'Running' -and (Get-Date) -lt $deadline)
$info = Get-ScheduledTaskInfo -TaskName $name
"task result=$($info.LastTaskResult)" | Out-File -Append -Encoding utf8 "$out.meta"
Unregister-ScheduledTask -TaskName $name -Confirm:$false
