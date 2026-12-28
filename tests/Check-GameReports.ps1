# Exercise the same verdicts as Test-Game.ps1 without launching Unity.
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$scriptDir=Join-Path $root 'scripts'
foreach($file in Get-ChildItem -LiteralPath $scriptDir -Filter '*.ps1' -File) {
    $parseErrors=$null
    [void][System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$null, [ref]$parseErrors)
    if($parseErrors) { throw "$($file.Name) $parseErrors" }
}
. (Join-Path $scriptDir 'GameTestReport.ps1')

function Assert-Result([bool]$Ok, [string]$Reason) {
    if(!$Ok) { throw $Reason }
}

function Test-Passed([string]$Log, [string]$Stop, [string]$Route, [string]$Role='host') {
    $result=Get-GameTestOutcome -Log $Log -Mode HeroCamp -Role $Role -CampStop $Stop -HeroRoute $Route -ExitCode 0
    return $result.ExitPassed -and !$result.MissingMarkers.Count
}

# Only set process variables in this dedicated pwsh invocation.
foreach($flag in Get-ChildItem Env:THOIFNET_*) {
    [Environment]::SetEnvironmentVariable($flag.Name, $null, 'Process')
}
Assert-ActiveGameScenario
foreach($flag in 'THOIFNET_CLOWNPIECE_BASELINE','THOIFNET_WP6_PRESENTATION','THOIFNET_AYA_WIND','THOIFNET_WIND_PROBE','THOIFNET_BATTLE_SAVE_AUDIT') {
    $value=if($flag -eq 'THOIFNET_BATTLE_SAVE_AUDIT') {'before'} else {'1'}
    [Environment]::SetEnvironmentVariable($flag, $value, 'Process')
    $rejected=$false
    try { Assert-ActiveGameScenario } catch { $rejected=$_.Exception.Message -like "Retired diagnostic $flag*" }
    finally { [Environment]::SetEnvironmentVariable($flag, $null, 'Process') }
    Assert-Result $rejected "Obsolete switch $flag was ignored"
}

$content=Join-Path $scriptDir 'Test-Content.ps1'
$single=@(& $content -ListOnly)
Assert-Result ($single.Count -eq 1 -and $single[0].Boss -eq 1 -and $single[0].Hard -eq 0) 'Default Boss batch expanded'
$batch=@(& $content -ListOnly -Boss 1,2,3,4,5,6,7,9,1,9 -Variant Both)
Assert-Result ($batch.Count -eq 15 -and !($batch | Where-Object { $_.Boss -eq 9 -and $_.Hard })) 'Duplicate or invalid Boss case'
$rejected=$false
try { & $content -ListOnly -Boss 9 -Variant Hard } catch { $rejected=$_.Exception.Message -like 'No playable*' }
Assert-Result $rejected 'Empty Hard batch accepted'

$record=Get-Content -Raw -LiteralPath (Join-Path $root 'docs/test-results/2.0.9/extended.json') | ConvertFrom-Json
Assert-Result ($record.Verified -and $record.Game -eq '1.0.99' -and $record.RouteGate.passed) 'Unverified native table'

# The summary stores the selected battle and stage counts, not a raw test report.
# Check the batch against it and exercise the report gate with matching and stale selections.
foreach($case in $batch) {
    $suffix=if($case.Hard) {'h'} else {'n'}
    $id="b$($case.Boss)$suffix"
    $battle=@($record.Boss.Cases | Where-Object { ($_.Battle -split '-')[0] -eq $id })
    Assert-Result ($battle.Count -eq 1 -and $battle[0].Stages -gt 0) "Missing recorded battle $id"
    $result=@{
        Boss=$case.Boss; Challenge=[bool]$case.Hard; Stage=-1; Stages=1..$battle[0].Stages
        ModSha256=$record.TestPluginSha256; Won=$true
    }
    Assert-Result (Test-BossResult $case $result) "Rejected $id"
    foreach($bad in @{Boss=8},@{Challenge=!$result.Challenge},@{Stage=0},@{Stages=@()},@{Won='false'},@{Won=$false}) {
        $changed=$result.Clone()
        foreach($key in $bad.Keys) { $changed[$key]=$bad[$key] }
        Assert-Result (!(Test-BossResult $case $changed)) "Accepted invalid $id result for $($bad.Keys)"
    }
}

# Reuse the measured events and terminal rows. The compact record omits the
# HUD, DLC history and shutdown messages, so supply those explicitly.
$quit='ISOLATED TEST QUIT'
$flow="FLOWTEST COMPLETE  NETTEST host cleanup completed  $quit"
$mode=@{Mode='Flow'; Role='host'; ExitCode=0}
Assert-Result ((Get-GameTestOutcome @mode -Log $flow).MissingMarkers.Count -eq 1) 'Mode guard skipped'
Assert-Result (!(Get-GameTestOutcome @mode -Log "COOP MODE TEST PASS  $flow").MissingMarkers.Count) 'Flow rejected'

$smoke="SMOKETEST main menu ready  $quit"
$mode=@{Mode='Smoke'; Role='smoke'; ExitCode=0}
Assert-Result (!(Get-GameTestOutcome @mode -Log $smoke).MissingMarkers.Count) 'Basic smoke run required optional probes'
$env:THOIFNET_WP7_ART='1'
$env:THOIFNET_STARTUP_SCAN='async'
Assert-Result ((Get-GameTestOutcome @mode -Log $smoke).MissingMarkers.Count -eq 2) 'Missing requested startup probes'
$log="WP7 D04 PASS  STARTUP MENU PASS  $smoke"
Assert-Result (!(Get-GameTestOutcome @mode -Log $log).MissingMarkers.Count) 'Startup evidence rejected'
$env:THOIFNET_WP7_ART=$null
$env:THOIFNET_STARTUP_SCAN=$null

$routes=@{}
foreach($run in $record.HeroRoutes) {
    $name=$run.Variant
    $lines=@($run.Terminals)
    if($run.DarkStage) {
        $lines+="HERO CAMP checked dark encounter hid battle HUD route-$($run.DarkStage)"
        $lines+="HERO CAMP checked dark encounter hid battle HUD retry-$($run.DarkStage)"
    }
    if($name -in 'Dlc','ChallengeDlc') {
        $env:THOIFNET_ROUTE_DLC_DRAW='all'
        $lines+='HERO CAMP checked both DLC histories preserve all three native victory rows'
    }
    $routes[$name]=($run.Events+$lines+$quit) -join [Environment]::NewLine
    Assert-Result (Test-Passed $routes[$name] Route $name) "Host rejected $name"
    Assert-Result (Test-Passed (($lines+$quit) -join [Environment]::NewLine) Route $name client) "Guest rejected $name"
}
Assert-Result ($routes.Count -eq 6) 'Expected the six recorded route variants'
Assert-Result (!(Test-Passed $routes.Dlc Route ChallengeDlc)) 'Normal DLC result accepted as challenge DLC'
Assert-Result (!(Test-Passed ($routes.HiddenEnd.Replace('1,1','1,0')) Route HiddenEnd)) 'Missing P2 hidden clear'
Assert-Result (!(Test-Passed ($routes.Six.Replace('S7 retry row=4','')) Route Six)) 'Missing event retry'
Assert-Result (!(Test-Passed ($routes.Six.Replace('HUD retry-','')) Route Six)) 'Missing dark HUD check'
Assert-Result (!(Test-Passed ($routes.Six.Replace('HUD retry-6','HUD retry-5')) Route Six)) 'Dark HUD retry on wrong floor'
Assert-Result (!(Test-Passed $routes.Challenge Route Normal)) 'Challenge result accepted as normal'
Assert-Result (!(Test-Passed ($routes.Six.Replace($quit,'')) Route Six)) 'Missing orderly shutdown'

$encounter=$record.EndChecks | Where-Object Case -eq 'endencounter-native'
$checks=$encounter.HostChecks | ForEach-Object { "HERO CAMP checked $_" }
$log=($encounter.Events+$checks+$quit) -join [Environment]::NewLine
Assert-Result (Test-Passed $log EndEncounter) 'Encounter log rejected'
Assert-Result (!(Test-Passed ($log.Replace('returned to pool','')) EndEncounter)) 'Missing audio cleanup'
$env:THOIFNET_EFFECT_MATRIX='1'
$env:THOIFNET_EFFECT_SET='2'
$env:THOIFNET_EFFECT_CATALOG='1'
$log="HERO MATRIX CATALOG PASS  HERO MATRIX PASS set=2  HERO CAMP PASS EndRetry  $quit"
Assert-Result (Test-Passed $log EndRetry) 'Effect matrix rejected'
Assert-Result (!(Test-Passed ($log.Replace('set=2','set=20')) EndRetry)) 'Wrong effect set'
Assert-Result (!(Test-Passed ($log.Replace('CATALOG','')) EndRetry)) 'Missing effect catalog'

$env:THOIFNET_BATTLE_SAVE_AUDIT='after'
$combat="HERO CAMP checked same attempt throughout combat sample  HERO CAMP PASS EndBattleCut  $quit"
$hostCombat="HERO CAMP checked no checkpoint writes during combat  $combat"
Assert-Result (Test-Passed $hostCombat EndBattleCut) 'Combat audit rejected'
Assert-Result (Test-Passed $combat EndBattleCut '' client) 'Guest required to count host writes'
Assert-Result (!(Test-Passed $combat EndBattleCut)) 'Combat audit skipped the write check'
Assert-Result (!(Test-Passed ($hostCombat.Replace('same attempt','')) EndBattleCut)) 'Missing attempt check'

$head='a'*64
$other='b'*64
$journal=@('THOIFNet Pair Journal 1',$head,$other)
$legacy=@($head,"$head {}")
Assert-Result (Test-PairReplicaHeads $legacy $journal) 'Matching legacy and journal replicas rejected'
foreach($bad in @(@('',''),@($head),$journal[0..1],@($journal[0],$other,$head),
                 @($journal[0],$head,'invalid'),($journal+'extra'))) {
    Assert-Result (!(Test-PairReplicaHeads $journal $bad)) 'Missing, mismatched or corrupt replica accepted'
    Assert-Result (!(Test-PairReplicaHeads $bad $journal)) 'Invalid host replica accepted'
}
Assert-Result (!(Test-PairReplicaHeads @() @())) 'Two empty replicas accepted'

$pair=@{Mode='HeroPair'; Role='client'; PairRound='AB'; ExitCode=1; InjectedKill=$true}
$marker='HERO PAIR AB CRASH ARMED'
Assert-Result ((Get-GameTestOutcome @pair -Log $marker).MissingMarkers.Count -eq 1) 'Dropped trade ACK missing'
Assert-Result (!(Get-GameTestOutcome @pair -Log "HERO PAIR dropped durable trade ACK  $marker").MissingMarkers.Count) 'ACK loss rejected'
$recovered="HERO PAIR BA recovered P1=28 P2=19  HERO PAIR BA PASS  $quit"
$pair=@{Mode='HeroPair'; Role='host'; PairRound='BA'; ExitCode=0}
Assert-Result (!(Get-GameTestOutcome @pair -Log $recovered).MissingMarkers.Count) 'Restored owners rejected'
Assert-Result ((Get-GameTestOutcome @pair -Log $recovered.Replace('28','19')).MissingMarkers.Count -eq 1) 'Wrong wallet after host swap'

$armed=@{Mode='HeroCamp'; Role='host'; CampStop='EndCrash'; Log='S6 DECISION CRASH ARMED'}
$crash=Get-GameTestOutcome @armed -ExitCode 1 -InjectedKill $true
Assert-Result ($crash.ExitPassed -and !$crash.MissingMarkers.Count) 'Deliberate disconnect rejected'
Assert-Result (!(Get-GameTestOutcome @armed -ExitCode 1).ExitPassed) 'Spontaneous crash accepted'
Assert-Result (!(Get-GameTestOutcome @armed -ExitCode 0 -InjectedKill $true).ExitPassed) 'Normal exit accepted as crash'
$armed.Log=''
Assert-Result ((Get-GameTestOutcome @armed -ExitCode 1 -InjectedKill $true).MissingMarkers.Count -eq 1) 'Unarmed fault accepted'

$menu='InvalidKeyException: Key=Assets/AddressableAssets/Atlas/AutoCopiedSprites/解锁强度点.png, Type=UnityEngine.Sprite'
$fault='[Error : THOIFNet] Equipment warmup failed: System.InvalidOperationException: WP1 injected nested equipment preload failure'
$env:THOIFNET_EXPEDITION_SCENARIO='warm-fault'
$log=@($menu,'ISOLATED TEST START',$menu,$fault,'NullReferenceException: missing',
    'DOTWEEN ► Tween startup failed (NULL target/property)') -join [Environment]::NewLine
$errors=@(Get-GameLogErrors $log HeroCamp Expedition)
Assert-Result (($errors | Where-Object Fatal).Count -eq 3) 'Unexpected exceptions, tween warnings or menu exceptions masked'
Assert-Result (($errors | Where-Object { !$_.Fatal }).Count -eq 2) 'Known startup message or expected injected fault rejected'
Assert-Result (Get-GameLogErrors $fault HeroCamp Route).Fatal 'Wrong scenario accepted the injected exception'
Write-Output 'Game report checks passed (offline)'
