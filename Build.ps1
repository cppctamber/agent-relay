param()
$ErrorActionPreference='Stop'
$cs=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if(!(Test-Path -LiteralPath $cs)){throw 'Install .NET Framework 4.8 with the 64-bit framework compiler.'}
Push-Location (Join-Path $PSScriptRoot 'src')
try {
  $outputDir=Join-Path $PSScriptRoot 'build'
  if(!(Test-Path -LiteralPath $outputDir)){New-Item -ItemType Directory -Path $outputDir | Out-Null}
  foreach($target in 'exe','winexe'){
    $out=if($target -eq 'exe'){'Relay'}else{'RelayHost'}
    $mode=if($target -eq 'exe'){'CLI'}else{'HOST'}
    & $cs /nologo /codepage:65001 /warn:4 /platform:x64 /optimize+ "/target:$target" "/define:$mode" "/out:$outputDir\$out.exe" /r:System.Web.Extensions.dll /r:System.Core.dll "/r:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationClient.dll" "/r:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF\UIAutomationTypes.dll" "/r:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll" Meter.cs Storage.cs Recovery.cs Work.cs Queue.cs Relay.cs History.cs Program.cs Mcp.cs Tests.cs
    if($LASTEXITCODE){throw "Build failed for $out"}
  }
  Copy-Item -LiteralPath 'Usage.html','SignIn.ps1','board-view.js','activity.mjs','Initialize.ps1','../README.md','../API.md' -Destination $outputDir
  foreach($provider in 'codex','claude'){
    $dest=Join-Path $outputDir "agent/$provider"
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    Copy-Item -LiteralPath "../agent/$provider/README.md" -Destination $dest
  }
  Copy-Item -LiteralPath '../agent/codex/CodexDispatch.ps1' -Destination (Join-Path $outputDir 'agent/codex')
}finally{ Pop-Location }
