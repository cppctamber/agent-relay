#requires -Version 7.2
# One local, read-only relay consumer for the Codex lead. PowerShell 7.
# No credentials, bodies or thread IDs. A dispatch receipt is not a mail read.
param(
    [ValidateRange(0,900)][int]$WaitSeconds=0,
    [string[]]$Agents,
    [string]$RelayHome=(Join-Path $PSScriptRoot '../..'),
    [switch]$IncludeProjectMail,
    [string]$Delivered,
    [long]$Through=0,
    [switch]$SelfTest
)
$ErrorActionPreference='Stop'
function New-DispatchState { @{cursor=0L;queued=@{};files=@{};revision=0L} }
function Add-Signal($state,$to,$key){
    if($to -notin $team -or $state.queued.ContainsKey($key)){return}
    $state.revision++
    $state.queued[$key]=@{to=$to;ticket=$state.revision}
}
function Apply-RelayEvent($state,$entry){
    $d=$entry.details
    if($entry.type -eq 'mail.sent' -and $entry.actor -ne $d.To -and $d.Id){
        Add-Signal $state $d.To ('relay/'+$d.Id)
    }elseif($entry.type -eq 'mail.read'){
        $key='relay/'+$d.Id
        if($state.queued[$key].to -eq $entry.actor){$state.queued.Remove($key)}
    }
}
function Complete-Notice($state,$agent,$ticket){
    foreach($key in @($state.queued.Keys)){
        $q=$state.queued[$key]
        if($q.to -eq $agent -and $q.ticket -le $ticket){$state.queued.Remove($key)}
    }
}
function Add-FileSignals($state,$agent,$hashes){
    if($state.files.ContainsKey($agent)){
        foreach($key in $hashes){
            if($key -notin $state.files[$agent]){Add-Signal $state $agent ('file/'+$agent+'/'+$key)}
        }
    }
    $state.files[$agent]=@($hashes)
}
if($SelfTest){
    $team=@('codex-one','codex-two','codex-three')
    $mock=New-DispatchState
    function Test-DispatchEvent($type,$from,$to,$id){
        Apply-RelayEvent $mock @{type=$type;actor=$from;details=@{To=$to;Id=$id}}
    }
    Test-DispatchEvent work.working codex-one codex-three a
    Test-DispatchEvent mail.sent codex-one codex-one b
    Test-DispatchEvent mail.sent codex-one other c
    if($mock.queued.Count){throw 'unrelated traffic'}
    Test-DispatchEvent mail.sent coordinator codex-one d
    Test-DispatchEvent mail.sent coordinator codex-one d
    if($mock.queued.Count -ne 1){throw 'duplicate'}
    Test-DispatchEvent mail.read codex-three codex-one d
    if(!$mock.queued.Count){throw 'wrong recipient'}
    Test-DispatchEvent mail.read codex-one codex-one d
    if($mock.queued.Count){throw 'read'}
    Add-FileSignals $mock codex-two @('old')
    Add-FileSignals $mock codex-two @('old','new')
    $ticket=$mock.revision
    Test-DispatchEvent mail.sent coordinator codex-two e
    Test-DispatchEvent mail.sent coordinator codex-three f
    $mock=$mock|ConvertTo-Json -Depth 6|ConvertFrom-Json -AsHashtable
    Complete-Notice $mock codex-two $ticket
    if($mock.queued.Count -ne 2 -or !$mock.queued['relay/e'] -or !$mock.queued['relay/f']){throw 'dispatch race'}
    Write-Output 'Passed filtering, duplicate, recipient, read, offline drop, restart and delivery race checks.'
    return
}
$team=@($Agents -split ',' | Sort-Object -Unique -CaseSensitive)
if(!$team.Count -or @($team | Where-Object {$_ -cnotmatch '\Acodex-[a-z][a-z0-9-]{0,38}\z'}).Count){
    throw 'Supply -Agents with one or more valid lowercase Codex IDs'
}
if($Delivered -and $Delivered -cnotin $team){throw 'Unknown recipient'}
$homePath=(Resolve-Path -LiteralPath $RelayHome).ProviderPath
$exe=Join-Path $homePath 'Relay.exe'
$path=Join-Path $homePath 'state/codex-mail-cursor.json'
if(!(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $homePath 'settings.json') -PathType Leaf)){
    throw 'Set -RelayHome to an initialized Relay installation'
}
$settings=Get-Content -LiteralPath (Join-Path $homePath 'settings.json') -Raw | ConvertFrom-Json
if($IncludeProjectMail -and !$settings.ProjectMail){throw 'ProjectMail is not configured'}
if(($Delivered -and $Through -lt 1) -or (!$Delivered -and $Through)){throw 'Use -Delivered and -Through together'}
[void][IO.Directory]::CreateDirectory((Join-Path $homePath 'state'))
$end=[datetime]::UtcNow.AddSeconds($WaitSeconds)
do {
    $guard=[IO.File]::Open($path+'.guard','OpenOrCreate','ReadWrite','None')
    try{
        $before=if(Test-Path -LiteralPath $path){Get-Content -LiteralPath $path -Raw}
        $s=if($before){$before|ConvertFrom-Json -AsHashtable}else{New-DispatchState}
        if($s.team -and ($s.team -join ',') -cne ($team -join ',')){
            throw 'Roster changed. Reconcile inboxes and archive the old cursor before changing teams.'
        }
        $s.team=$team
        $status=& $exe status |ConvertFrom-Json
        if($LASTEXITCODE -or $null -eq $status.cursor){throw 'Relay status unavailable'}
        $restricted=@($settings.Restricted)+@(foreach($person in $status.restricted){
            if($person -is [string]){$person}else{$person.name}
        })
        if($Delivered -and $Delivered -in $restricted){throw 'Restricted recipient'}
        if($status.cursor -lt $s.cursor){throw 'Journal replaced. Recheck inboxes before rebasing.'}
        if($Delivered){
            if($Through -gt $s.revision){throw 'Unknown delivery ticket'}
            Complete-Notice $s $Delivered $Through
        }
        $target=$status.cursor
        while($target -gt $s.cursor){
            $page=& $exe events --after $s.cursor |ConvertFrom-Json
            if($LASTEXITCODE -or !$page.events -or $page.cursor -le $s.cursor){throw 'Relay event gap'}
            foreach($event in $page.events){Apply-RelayEvent $s $event.entry}
            $s.cursor=$page.cursor
        }
        # Legacy project mail only produces relay events for live sessions.
        # Compare filename fingerprints since the last team inbox check.
        if($IncludeProjectMail){
            foreach($agent in $team){
                if($agent -in $restricted){continue}
                $dir=Join-Path $settings.ProjectMail $agent
                $keys=@(if(Test-Path -LiteralPath $dir -PathType Container){
                    foreach($item in Get-ChildItem -LiteralPath $dir -Filter '*.md' -File | Sort-Object Name){
                        if($item.Name -like 'relay-*'){continue}
                        if(@($restricted | Where-Object {$_ -and $item.Name.Contains([string]$_,[StringComparison]::OrdinalIgnoreCase)}).Count){continue}
                        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($item.Name)))
                    }
                })
                Add-FileSignals $s $agent $keys
            }
        }
        $json=$s|ConvertTo-Json -Depth 7 -Compress
        if($json -cne $before){
            [IO.File]::WriteAllText($path+'.tmp',$json)
            [IO.File]::Move($path+'.tmp',$path,$true)
        }
        $ready=@(foreach($agent in $team){
            if($agent -in $restricted){continue}
            $q=@($s.queued.Values|Where-Object to -eq $agent)
            if($q.Count){[ordered]@{agent=$agent;signals=$q.Count;through=($q.ticket|Measure-Object -Maximum).Maximum}}
        })
    }finally{$guard.Dispose()}
    if($ready.Count -or [datetime]::UtcNow -ge $end){
        [ordered]@{cursor=$s.cursor;notify=$ready}|ConvertTo-Json -Compress
        break
    }
    Start-Sleep -Milliseconds ([Math]::Clamp(($end-[datetime]::UtcNow).TotalMilliseconds,0,3000))
}while($true)
