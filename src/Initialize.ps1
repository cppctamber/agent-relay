# Run only in the build folder. Never overwrite an existing installation.
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'RelayHost.exe'))) {
    throw 'Run Build.ps1 first, then build/Initialize.ps1.'
}
$state = Join-Path $PSScriptRoot 'state'
$settings = [ordered]@{
    OperatorName = 'operator'
    ProjectMail = Join-Path $state 'inbox'
    ExportProjectMail = $false
    Restricted = @()
    Leads = @()
    Roles = @{}
    GpuLock = Join-Path $state 'gpu.lock'
    GpuProviders = @()
    MaxSeconds = 120
    LongTurnSeconds = 600
    RefreshMinutes = 0
    NodePath = ''
    CodexSessions = @{}
    ClaudeProject = ''
    ClaudeTitles = @()
}
foreach ($item in @{'settings.json'=($settings | ConvertTo-Json);'goals.json'='[]';'roster.json'='{"agents":[]}';'activity.js'='window.activity=null;';'codex.js'='window.codex=null;';'claude.js'='window.claude=null;';'board.js'='window.relay=null;'}.GetEnumerator()) {
    $file = Join-Path $PSScriptRoot $item.Key
    if (!(Test-Path -LiteralPath $file)) {
        New-Item -ItemType File -Path $file -Value $item.Value | Out-Null
    }
}
Write-Output 'Ready. Check settings.json before starting the host.'
