param(
    [Parameter(Mandatory)][string]$GamePath,
    [Parameter(Mandatory)][string]$Candidate,
    [string]$Baseline,
    [Parameter(Mandatory)][string]$RunRoot,
    [ValidateSet('warning','core','b11','b11a','b11b')][string]$Suite='core',
    [ValidateSet('boss-6','boss-9','hero')][string[]]$Scenes=@('boss-6','boss-9','hero'),
    [ValidateRange(1,10)][int]$Rounds=3
)
$ErrorActionPreference='Stop'
if($Suite -eq 'core' -and !$Baseline) {throw 'The core suite requires -Baseline'}
$Candidate=(Resolve-Path -LiteralPath $Candidate).Path
if($Baseline) {$Baseline=(Resolve-Path -LiteralPath $Baseline).Path}
$RunRoot=[IO.Path]::GetFullPath($RunRoot)
New-Item -ItemType Directory -Path $RunRoot | Out-Null
if($Suite -eq 'warning') {$Scenes=@('boss-9')}
$original=@{}
Get-ChildItem Env:THOIFNET* | ForEach-Object {
    $original[$_.Name]=$_.Value
    Remove-Item -LiteralPath ('Env:'+$_.Name)
}
try {
    for($round=1;$round -le $Rounds;$round++) {
        $variants=switch($Suite) {
            core {if($round%2) {'baseline','candidate'} else {'candidate','baseline'}}
            warning {if($round%2) {'warning-on','warning-off'} else {'warning-off','warning-on'}}
            b11 {'candidate','b11a-off','candidate','b11b-off','candidate'}
            default {'candidate',"$Suite-off",'candidate'}
        }
        foreach($scene in $Scenes) {
            $env:THOIFNET_WP0=if($scene -eq 'hero') {'settlement'} else {'expedition'}
            $env:THOIFNET_EXPEDITION_SCENARIO=if($scene -ne 'hero') {'elevator'}
            $env:THOIFNET_WP3_BOSS=if($scene -ne 'hero') {$scene.Substring(5)}
            $env:THOIFNET_WP3_HERO=if($scene -eq 'hero') {'1'}
            $stop=if($scene -eq 'hero') {'EndWin'} else {'Expedition'}
            for($index=0;$index -lt $variants.Count;$index++) {
                $variant=$variants[$index]
                $plugin=if($variant -eq 'baseline') {$Baseline} else {$Candidate}
                $env:THOIFNET_WP0_WARNING_CAPTURE=if($variant -eq 'warning-on') {'1'}
                $env:THOIFNET_WP0_B11_AUDIT=if($Suite -in 'b11','b11a','b11b') {'1'}
                $env:THOIFNET_WP0_B11A_OFF=if($variant -eq 'b11a-off') {'1'}
                $env:THOIFNET_WP0_B11B_OFF=if($variant -eq 'b11b-off') {'1'}
                $passed=$false
                $limit=if($scene -eq 'hero') {6} else {1}
                for($attempt=1;$attempt -le $limit;$attempt++) {
                    $name="$round-$scene-$index-$variant-$attempt"
                    $folder=Join-Path $RunRoot $name
                    New-Item -ItemType Directory -Path $folder | Out-Null
                    $report=Join-Path $folder 'report.json'
                    $dll=@{}
                    foreach($file in 'THOIFNet.dll','LiteNetLib.dll') {
                        $dll[$file]=(Get-FileHash -LiteralPath (Join-Path $plugin $file)).Hash.ToLowerInvariant()
                    }
                    $config=[ordered]@{Round=$round;Scene=$scene;Index=$index;Variant=$variant;DllSha256=$dll;Accepted=$false}
                    Write-Output "$(Get-Date -Format o) START $name"
                    $run=@{GamePath=$GamePath;PublishedPlugin=$plugin;Mode='HeroCamp';CampStop=$stop;Benchmark=$true
                        Width=1920;TimeoutSeconds=310;RunRoot=$folder;ReportPath=$report}
                    try {
                        & (Join-Path $PSScriptRoot 'Test-Game.ps1') @run *> (Join-Path $folder 'harness.log')
                        $passed=$true
                        if($scene -eq 'hero') {
                            $encounter=@(Select-String -LiteralPath (Join-Path $folder 'host/unity.log') -Encoding utf8 -Pattern 'WP3 Hero combat level=(\d+) Boss=(.+)$')
                            if($encounter.Count -ne 1) {throw 'Expected exactly one measured hero encounter'}
                            $match=$encounter[0].Matches[0]
                            $config.Encounter=$match.Value
                            $passed=$match.Groups[1].Value -eq '5002' -and $match.Groups[2].Value -eq '魔理沙A(Clone)'
                        }
                    } catch {
                        $config.Error=$_.Exception.Message
                        $config | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $folder 'case.json') -Encoding utf8
                        throw
                    }
                    $config.Accepted=$passed
                    $config | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $folder 'case.json') -Encoding utf8
                    Write-Output "$(Get-Date -Format o) $(if($passed){'PASS'}else{'EXCLUDE'}) $name"
                    if($passed) {break}
                }
                if(!$passed) {throw "No accepted run for $round/$scene/$variant"}
            }
        }
    }
} finally {
    Get-ChildItem Env:THOIFNET* | ForEach-Object {Remove-Item -LiteralPath ('Env:'+$_.Name)}
    foreach($name in $original.Keys) {Set-Item -LiteralPath "Env:$name" $original[$name]}
}
