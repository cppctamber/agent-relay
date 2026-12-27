# Per-user sign-in only. No elevation, service installation, shell profile or registry changes.
[CmdletBinding()]
param([ValidateSet('Enable','Disable','Check')][string]$Action='Check')
$ErrorActionPreference='Stop'
$startup=[Environment]::GetFolderPath([Environment+SpecialFolder]::Startup)
if(!$startup -or !(Test-Path -LiteralPath $startup)){throw 'Windows Startup folder unavailable.'}
$link=Join-Path $startup 'Agent Relay - private.lnk'
$target=(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'RelayHost.exe')).FullName
$shell=New-Object -ComObject WScript.Shell
$exists=Test-Path -LiteralPath $link
if($exists){
    $current=$shell.CreateShortcut($link)
    if($current.TargetPath -ne $target -or $current.Arguments){throw 'A different shortcut already has this name. It was left untouched.'}
}
if($Action -eq 'Enable' -and !$exists){
    $s=$shell.CreateShortcut($link)
    $s.TargetPath=$target
    $s.WorkingDirectory=$PSScriptRoot
    $s.Description='Local agent registry, mail and resource coordination'
    $s.Save()
}
if($Action -eq 'Disable' -and $exists){Remove-Item -LiteralPath $link}
$enabled=Test-Path -LiteralPath $link
if($enabled){
    $s=$shell.CreateShortcut($link)
    if($s.TargetPath -ne $target -or $s.Arguments -or $s.WorkingDirectory -ne $PSScriptRoot){throw 'Shortcut validation failed'}
}
[pscustomobject]@{AtUserSignIn=$enabled;Shortcut=$link;Target=$target}
