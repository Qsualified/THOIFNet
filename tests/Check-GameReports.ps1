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
$content=Join-Path $scriptDir 'Test-Content.ps1'
$single=@(& $content -ListOnly)
Assert-Result ($single.Count -eq 1 -and $single[0].Boss -eq 1 -and $single[0].Hard -eq 0) 'Default Boss batch expanded'
$batch=@(& $content -ListOnly -Boss 1,2,3,4,5,6,7,9,1,9 -Variant Both)
Assert-Result ($batch.Count -eq 15 -and !($batch | Where-Object { $_.Boss -eq 9 -and $_.Hard })) 'Duplicate or invalid Boss case'
$rejected=$false
try { & $content -ListOnly -Boss 9 -Variant Hard } catch { $rejected=$_.Exception.Message -like 'No playable*' }
Assert-Result $rejected 'Empty Hard batch accepted'

$record=Get-Content -Raw -LiteralPath (Join-Path $root 'docs/test-results/2.0.9/extended.json') | ConvertFrom-Json
$fixture=Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'hero-routes-1.0.99.json') | ConvertFrom-Json
foreach($key in 'routes','types','excludedTasks') {
    $actual=ConvertTo-Json -InputObject $fixture.$key -Depth 6 -Compress
    $expected=ConvertTo-Json -InputObject $record.RouteGate.$key -Depth 6 -Compress
    Assert-Result ($expected -and $actual -eq $expected) "Route fixture differs from the native table at $key"
}

# Reuse the measured events and terminal rows. The compact record omits the
# HUD, DLC history and shutdown messages, so supply those explicitly.
$quit='ISOLATED TEST QUIT'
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
