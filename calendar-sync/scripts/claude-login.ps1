# Interactive Claude login into the app's isolated config dir.
$env:CLAUDE_CONFIG_DIR = Join-Path $env:ProgramData 'KldCalendarSync\claude'
$claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe'
Write-Host "CLAUDE_CONFIG_DIR = $env:CLAUDE_CONFIG_DIR"
Write-Host "Approve in the browser. If asked, paste the code shown there below and press Enter."
& $claude auth login --claudeai
& $claude auth status
