param(
    [Parameter(Mandatory=$true)][string]$GamePath,
    [ValidateSet('Smoke','Dual','Network','Flow','Loadout','Equipment','Response','MotionShadow','FireStartup','Input','Visual','Laser','Content','Frontend','HeroLifecycle','HeroPair','HeroCamp','Lobby')][string]$Mode='Network',
    [int]$TimeoutSeconds=100,
    [ValidateSet('AB','BA','AC')][string]$PairRound,
    [string]$PairProfiles,
    [ValidateSet('Before','After','AfterStale','TwoBattles','RewardCut','CampCut','Trade','TradeResume','TradeCut','TradeNpc','EndRetry','EndEmpty','EndCrash','EndRecover','EndBattleCut','EndDeath','EndHidden','EndHiddenCut','EndWin','EndHostCrash','EndSettings','EndRetryCut','EndPauseCut','EndEncounter','EndHazards','EndIntroCut','Route','Experience','Stability','Playtest','Interactions','PairHistory','Visual','Compass','Expedition')][string]$CampStop,
    [ValidateSet('Normal','Challenge','Dlc','ChallengeDlc','Extra','Hidden','Six','Sources','ExtraEnd','HiddenEnd')][string]$HeroRoute='Normal',
    [switch]$Benchmark,
    [string]$PublishedPlugin,
    [ValidateSet('default','laser','room','aya-slash')][string]$ValidationScenario='default',
    [int]$Width=1920,
    [switch]$Validation,
    [switch]$ValidationCapture,
    [ValidateSet('host','client')][string]$DisconnectRole,
    [string]$ReportPath,
    [string]$RunRoot,
    [switch]$FastBoot
)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'GameTestReport.ps1')
# Never turn a retired comparison into a passing run of a different scenario.
if($env:THOIFNET_CLOWNPIECE_BASELINE -eq '1' -or $env:THOIFNET_WP6_PRESENTATION -eq '1' -or
    $env:THOIFNET_BATTLE_SAVE_AUDIT -eq 'before') {
    throw 'Retired diagnostic requested. See docs/VALIDATION.md for the archived test drivers.'
}
$pilotRun=$Mode -eq 'Network' -and $env:THOIFNET_MOVEMENT_PILOT -eq '1' -and !$Benchmark -and !$Validation
if($FastBoot -and !$pilotRun) {throw 'FastBoot requires an isolated Network movement pilot without benchmarking or validation'}
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$gameRoot=(Resolve-Path -LiteralPath $GamePath).Path
$dataDir=Get-ChildItem -LiteralPath $gameRoot -Directory -Filter '*_Data' | Select-Object -First 1
$assembly=Join-Path $dataDir.FullName 'Managed/Assembly-CSharp.dll'
if((Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -ne '80cb9821baea5df435ad1708d90372dfc0254af451ffb7a4006d2cc6f2e1974b') {
    throw 'Unsupported game Assembly-CSharp.dll SHA256'
}
$gameExe=Get-ChildItem -LiteralPath $gameRoot -File -Filter '*.exe' | Where-Object {$_.Name -notmatch '^Unity'} | Select-Object -First 1
$buildDir=Join-Path $projectRoot 'src\THOIFNet\bin-test'
if($PublishedPlugin) {$buildDir=(Resolve-Path -LiteralPath $PublishedPlugin).Path}
else {
    # These runs drive *Test.cs hooks, so the test configuration is required.
    $managed=Join-Path $dataDir.FullName 'Managed'
    dotnet build (Join-Path $projectRoot 'src\THOIFNet\THOIFNet.csproj') -c Release --nologo "-p:GameManaged=$managed" -p:THOIFNET_TEST=true -o $buildDir
    if($LASTEXITCODE -ne 0) {throw 'Build failed'}
}
if($Validation) {
    dotnet build (Join-Path $projectRoot 'tools\ValidationDriver\ValidationDriver.csproj') -c Release --nologo
    if($LASTEXITCODE -ne 0) {throw 'Validation driver build failed'}
    $env:THOIFNET_VALIDATION_SCENARIO=$ValidationScenario
    $env:THOIFNET_VALIDATION_WIDTH=[string]$Width
    $env:THOIFNET_VALIDATION_CAPTURE=if($ValidationCapture) {'1'} else {'0'}
}
[string[]]$roles=if($Mode -in @('Network','Flow','Equipment','Response','MotionShadow','FireStartup','Input','Visual','Laser','Content','Frontend','HeroLifecycle','HeroPair','HeroCamp')) {@('host','client')} else {@($Mode.ToLowerInvariant())}
if($Mode -eq 'Smoke' -and $env:THOIFNET_WP0 -in @('startup-cold','startup-warm')) {$roles=@('host','client')}
$env:THOIFNET_TEST_WIDTH=if($PSBoundParameters.ContainsKey('Width')) { [string]$Width } else { $null }
$env:THOIFNET_FRONTEND_RUN=[Guid]::NewGuid().ToString("N")
if($Mode -eq 'Lobby') {
    $roles=@('host','guest','third')
    $lobbyRoot=Join-Path ([IO.Path]::GetTempPath()) ('thoif-lobby-'+$env:THOIFNET_FRONTEND_RUN.Substring(0,8))
    $env:THOIFNET_LOBBY_TEST=$lobbyRoot
    $portProbe=[Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback,0))
    $env:THOIFNET_LOBBY_PORT=[string]$portProbe.Client.LocalEndPoint.Port
    $portProbe.Dispose()
}
if($CampStop -eq 'Interactions') {
    $env:THOIFNET_INTERACTION_EVIDENCE=Join-Path $projectRoot ('.cache/evidence/v102-visuals/'+$env:THOIFNET_FRONTEND_RUN)
}
if($CampStop -eq 'Route') {$env:THOIFNET_ROUTE=$HeroRoute}
if($DisconnectRole -and $Mode -ne 'Network') {throw 'DisconnectRole requires the Network scenario'}
if($DisconnectRole) {$env:THOIFNET_EXPECT_DISCONNECT='1';$env:THOIFNET_DISCONNECT_PAUSED='1'}
if($CampStop -in @('EndCrash','EndRecover','EndHostCrash') -and !$PairProfiles) {throw 'Decision crash and recovery need the same PairProfiles directory'}
$injectedDisconnect=$false
$injectedKills=@()
$processes=@()
$testRoots=@()
$saveRoot=Join-Path $env:USERPROFILE ('AppData\LocalLow\GAMEPULSE\'+$dataDir.Name.Substring(0,$dataDir.Name.Length-5))
$guardRoot=Join-Path $projectRoot ('.cache\formal-save-guards\'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')+'-'+$PID)
New-Item -ItemType Directory -Path $guardRoot -Force | Out-Null
$saveLocks=@()
$testGameRoots=@()
$installLocks=@()
$saveBefore=@()
$saveGuardReady=$false
$formalSavesUnchanged=$false
$report=@()
try {
    $formalFiles=@(Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | Sort-Object Name)
    if(($formalFiles.Name -join ',') -ne 'Save1.xml,Save2.xml,Save3.xml,Save4.xml') {
        throw 'Expected Save1.xml through Save4.xml in the formal save directory'
    }
    foreach($file in $formalFiles) {
        # Hold read-only sharing for the full test: native startup cannot write/delete formal saves.
        $saveLocks+=[IO.File]::Open($file.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    }
    foreach($file in $formalFiles) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $guardRoot $file.Name)
        $saveBefore+=@{Name=$file.Name;Sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
    }
    $saveGuardReady=$true
    $saveBefore | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $guardRoot 'before.json') -Encoding utf8
$testStartedAt=[DateTime]::UtcNow
foreach($role in $roles) {
    $testRoot=Join-Path $projectRoot ('.cache\test-'+$role)
    $logRoot=$testRoot
    if($Mode -eq 'Lobby') {
        $testRoot=Join-Path $lobbyRoot $role
        $logRoot=$testRoot
        $env:THOIFNET_LOBBY_ROLE=$role
    }
    if($RunRoot -and $Mode -ne 'Lobby') {
        $testRoot=Join-Path ([IO.Path]::GetFullPath($RunRoot)) $role
        $logRoot=$testRoot
    } elseif ($CampStop -in @('Compass','Expedition')) {
        $testRoot=Join-Path ([IO.Path]::GetTempPath()) (('THOIFNet-'+$CampStop+'-')+$env:THOIFNET_FRONTEND_RUN+'\'+$role)
        $logRoot=$testRoot
    } elseif ($Mode -in @('HeroLifecycle','HeroPair','HeroCamp')) {
        $testRoot=Join-Path ([IO.Path]::GetTempPath()) ("THOIFNet-HeroTest\"+$role)
        $logRoot=Join-Path $projectRoot ('.cache\evidence\hero-games\'+$env:THOIFNET_FRONTEND_RUN+'\'+$role)
        New-Item -ItemType Directory -Path $testRoot,$logRoot -Force | Out-Null
    }
    New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
    $installLocks+=[IO.File]::Open((Join-Path $testRoot 'test.lock'),'OpenOrCreate','ReadWrite','None')
    $testRoots+=$logRoot
    $testGameRoots+=$testRoot
    Copy-Item -LiteralPath $gameExe.FullName -Destination $testRoot -Force
    Copy-Item -LiteralPath (Join-Path $gameRoot 'UnityPlayer.dll') -Destination $testRoot -Force
    foreach($dirName in @($dataDir.Name,'MonoBleedingEdge','D3D12')) {
        $junction=Join-Path $testRoot $dirName
        if(-not(Test-Path -LiteralPath $junction)) {New-Item -ItemType Junction -Path $junction -Target (Join-Path $gameRoot $dirName) | Out-Null}
    }
    foreach($item in Get-ChildItem -LiteralPath (Join-Path $projectRoot '.cache\bepinex') -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $testRoot -Recurse -Force
    }
    $pluginDir=Join-Path $testRoot 'BepInEx\plugins\THOIFNet'
    New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $buildDir 'THOIFNet.dll'),(Join-Path $buildDir 'LiteNetLib.dll') -Destination $pluginDir -Force
    $driverPath=Join-Path $pluginDir 'THOIFNet.ValidationDriver.dll'
    if($Validation) {Copy-Item -LiteralPath (Join-Path $projectRoot 'tools\ValidationDriver\bin\Release\netstandard2.1\THOIFNet.ValidationDriver.dll') -Destination $driverPath -Force}
    elseif(Test-Path -LiteralPath $driverPath) {Remove-Item -LiteralPath $driverPath}
    $flag=switch($role) {'host' {'--thoifnet-hosttest'} 'client' {'--thoifnet-clienttest'} 'dual' {'--thoifnet-dualtest'} 'smoke' {'--thoifnet-smoke'} 'loadout' {'--thoifnet-loadouttest'}}
    if($Mode -eq 'Smoke') {$flag='--thoifnet-smoke'}
    $logPath=Join-Path $logRoot 'unity.log'
    [IO.File]::WriteAllText($logPath,'')
    $arguments=@('--thoifnet-isolated','--thoifnet-loopback',$flag,'-screen-fullscreen','0','-screen-width','2560','-screen-height','1440','-logFile',('"'+$logPath+'"'))
    if($PSBoundParameters.ContainsKey('Width')) {
        $arguments[[array]::IndexOf($arguments,'-screen-width')+1]="$Width"
        $arguments[[array]::IndexOf($arguments,'-screen-height')+1]="$($Width*9/16)"
    }
    if($Mode -eq 'Lobby') {
        $lobbyWidth=@{host=1920;guest=1280;third=2560}[$role]
        $arguments=@('--thoifnet-isolated','--thoifnet-loopback','--thoifnet-lobby-test','-screen-fullscreen','0',
            '-screen-width',"$lobbyWidth",'-screen-height',"$($lobbyWidth*9/16)",'-logFile',('"'+$logPath+'"'))
    }
    if(!$PSBoundParameters.ContainsKey('Width') -and ($CampStop -in @('Route','Experience','Playtest','Interactions','Visual') -or $env:THOIFNET_VISUAL_REPAIR -eq '1')) {
        $arguments[[array]::IndexOf($arguments,'-screen-width')+1]='1600'
        $arguments[[array]::IndexOf($arguments,'-screen-height')+1]='900'
    }
    if($Mode -eq 'HeroPair') {
        if(!$PairRound -or !$PairProfiles) {throw 'HeroPair requires PairRound and PairProfiles'}
        $env:THOIFNET_PAIR_ROUND=$PairRound
        $env:THOIFNET_PAIR_PROFILE=Join-Path $PairProfiles ($PairRound[([int]($role -eq 'client'))].ToString())
        $arguments+='--thoifnet-hero-pair-test'
    }
    if ($Mode -eq 'HeroCamp' -and !$PairProfiles) { $env:THOIFNET_PAIR_PROFILE=$null }
    if ($Mode -eq 'HeroCamp' -and $PairProfiles) {
        $member=if (($role -eq 'host') -eq ($CampStop -notin @('TradeResume','EndRecover'))) {'A'} else {'B'}
        $env:THOIFNET_PAIR_PROFILE=Join-Path $PairProfiles $member
    }
    if($Mode -eq 'HeroCamp') {$env:THOIFNET_CAMP_STOP=$CampStop; $arguments+='--thoifnet-hero-camp'}
    if($Mode -eq 'HeroLifecycle') {$arguments+='--thoifnet-hero-lifecycle'}
    if($Mode -eq 'Flow') {$arguments+='--thoifnet-flowtest'}
    if($Mode -eq 'Response') {$arguments+='--thoifnet-responsetest'}
    if($Mode -eq 'MotionShadow') {$arguments+='--thoifnet-motion-shadow-test'}
    if($Mode -eq 'FireStartup') {$arguments+='--thoifnet-fire-startup-test'}
    if($Mode -eq 'Equipment') {$arguments+='--thoifnet-equipmenttest'}
    if($Mode -eq 'Input') {$arguments+='--thoifnet-inputtest'}
    if($Mode -eq 'Visual') {$arguments+='--thoifnet-visualtest'}
    if($Mode -eq 'Laser') {$arguments+='--thoifnet-lasertest'}
    if($Mode -eq 'Content') {$arguments+='--thoifnet-contenttest'}
    if($Mode -eq 'Frontend') {$arguments+='--thoifnet-frontendtest'}
    if($Benchmark) {$arguments+='--thoifnet-benchmark'}
    if($pilotRun) {
        if($FastBoot) {$arguments+='--thoifnet-fastboot'}
        if($role -eq 'host') {$bootTicks=[DateTime]::UtcNow.Ticks}
        $arguments+="--thoifnet-boot-ticks=$bootTicks"
    }
    $process=Start-Process -FilePath (Join-Path $testRoot $gameExe.Name) -WorkingDirectory $testRoot -ArgumentList $arguments -WindowStyle Hidden -PassThru
    $processes+=$process
    Write-Output ($role+' PID '+$process.Id)
}
$hasErrors=$false
$deadline=(Get-Date).AddSeconds($TimeoutSeconds)
while(@($processes | Where-Object {-not $_.HasExited}).Count -gt 0 -and (Get-Date) -lt $deadline) {
    foreach($testRoot in $testRoots) {
        $startupLog=Get-Content -Encoding utf8 -LiteralPath (Join-Path $testRoot 'unity.log') -Raw
        if(@((Get-GameLogErrors $startupLog $Mode $CampStop) | Where-Object Fatal).Count) {$hasErrors=$true;break}
    }
    if($hasErrors) {break}
    if($CampStop -eq 'EndHostCrash' -and !$injectedDisconnect -and
        @($testRoots | Where-Object {(Get-Content -Encoding utf8 -LiteralPath (Join-Path $_ 'unity.log') -Raw) -match 'S6 HOST CRASH ARMED'}).Count -eq 2) {
        $processes[0].Kill()
        $injectedKills=@(0)
        $injectedDisconnect=$true
    }
    if($CampStop -eq 'EndCrash' -and !$injectedDisconnect -and
        @($testRoots | Where-Object {(Get-Content -Encoding utf8 -LiteralPath (Join-Path $_ 'unity.log') -Raw) -match 'S6 DECISION CRASH ARMED'}).Count -eq 2) {
        foreach ($process in $processes) { $process.Kill() }
        $injectedKills=@(0,1)
        $injectedDisconnect=$true
    }
    if($Mode -eq 'HeroPair' -and $PairRound -eq 'AB' -and !$injectedDisconnect -and
        @($testRoots | Where-Object {(Get-Content -Encoding utf8 -LiteralPath (Join-Path $_ 'unity.log') -Raw) -match 'HERO PAIR AB CRASH ARMED'}).Count -eq 2) {
        foreach ($process in $processes) { $process.Kill() }
        $injectedKills=@(0,1)
        $injectedDisconnect=$true
    }
    if($DisconnectRole -and !$injectedDisconnect -and @($testRoots | Where-Object {
        (Get-Content -LiteralPath (Join-Path $_ 'unity.log') -Raw) -match 'CONSOLIDATION DISCONNECT ARMED'
    }).Count -eq 2) {
        $endpoint=$processes[[Array]::IndexOf($roles,$DisconnectRole)]
        if($endpoint.HasExited) {throw 'Disconnected process exited before fault injection'}
        Stop-Process -Id $endpoint.Id
        $endpoint.WaitForExit()
        $injectedKills=@([Array]::IndexOf($roles,$DisconnectRole))
        $injectedDisconnect=$true
        Write-Output ('Injected paused disconnect: '+$DisconnectRole+' PID '+$endpoint.Id)
    }
    Start-Sleep -Milliseconds 500
}
$remaining=@($processes | Where-Object {-not $_.HasExited})
$timedOut=!$hasErrors -and $remaining.Count -gt 0
foreach($process in $remaining) {$process.Kill();$process.WaitForExit()}
$report=for($i=0;$i -lt $processes.Count;$i++) {
    $testRoot=$testRoots[$i]
    $installedRoot=$testGameRoots[$i]
    $log=Get-Content -Encoding utf8 -LiteralPath (Join-Path $testRoot 'unity.log') -Raw
    $markers=@([regex]::Matches($log,'(?m)^\[(?:Info|Warning|Error)[^\r\n]*THOIFNet[^\r\n]*\r?$') | ForEach-Object Value)
    $errors=@(Get-GameLogErrors $log $Mode $CampStop)
    $fatal=@($errors | Where-Object Fatal)
    $runRoot=Join-Path $installedRoot 'THOIFNet-TestSave'
    $run=if(Test-Path -LiteralPath $runRoot) {
        Get-ChildItem -LiteralPath $runRoot -Directory |
            Where-Object CreationTimeUtc -ge $testStartedAt | Sort-Object CreationTimeUtc -Descending | Select-Object -First 1
    }
    $role=$roles[$i]
    $process=$processes[$i]
    $outcome=Get-GameTestOutcome -Log $log -Mode $Mode -Role $role -ExitCode $process.ExitCode `
        -InjectedKill ($i -in $injectedKills) -CampStop $CampStop -HeroRoute $HeroRoute -PairRound $PairRound `
        -DisconnectRole $DisconnectRole -Validation:$Validation -ValidationScenario $ValidationScenario
    [ordered]@{Role=$role;Directory=$testRoot;GameRoot=$installedRoot;Markers=$markers;Errors=$errors;
        BattleErrors=@($fatal | ForEach-Object Line);LatestRun=$run.FullName;Timeout=$timedOut;
        ExitCode=$process.ExitCode;ExitPassed=$outcome.ExitPassed;ExpectedFaultInjection=$outcome.ExpectedFaultInjection;
        MissingMarkers=$outcome.MissingMarkers;FormalSaveGuard=$guardRoot}
}
if(!$ReportPath) {
    $reportName=$Mode.ToLowerInvariant()
    if ($Mode -eq 'HeroCamp' -and $env:THOIFNET_TEST_REMOTE_PORT) { $reportName+='-impaired' }
    if ($CampStop) { $reportName+='-'+$CampStop.ToLowerInvariant() }
    if ($CampStop -eq 'Route') { $reportName+='-'+$HeroRoute.ToLowerInvariant() }
    $ReportPath=Join-Path $projectRoot ('.cache\'+$reportName+'-test-report.json')
}
foreach($entry in $report) {$entry.Markers}
if($timedOut) {throw 'Game test timed out'}
if(@($report | Where-Object {-not $_.ExitPassed -or !$_.LatestRun -or $_.MissingMarkers.Count -or $_.BattleErrors.Count}).Count) {
    throw ('Game test gate failed. Inspect exit codes, missing markers and classified errors in '+$ReportPath)
}

} finally {
    foreach($process in $processes) {if(-not $process.HasExited) {Stop-Process -Id $process.Id; $process.WaitForExit()}}
    foreach($stream in $installLocks) {$stream.Dispose()}
    try {
        $saveAfter=@(Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | ForEach-Object {@{Name=$_.Name;Sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}})
        $saveAfter | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $guardRoot 'after.json') -Encoding utf8
        if($saveGuardReady) {
            if($saveAfter.Count -ne $saveBefore.Count) {throw ('Formal save file list changed; inspect '+$guardRoot)}
            foreach($entry in $saveBefore) {if(@($saveAfter | Where-Object {$_.Name -eq $entry.Name -and $_.Sha256 -eq $entry.Sha256}).Count -ne 1) {throw ('Formal save hash changed; inspect '+$guardRoot)}}
            $formalSavesUnchanged=$true
            Write-Output ('Formal saves verified unchanged. Backup: '+$guardRoot)
        }
    } finally {
        foreach($stream in $saveLocks) {$stream.Dispose()}
        if($report.Count) {
            foreach($entry in $report) {
                $entry.FormalSavesUnchanged=$formalSavesUnchanged
                $entry.Passed=$formalSavesUnchanged -and !$entry.Timeout -and $entry.ExitPassed -and
                    $entry.LatestRun -and !$entry.MissingMarkers.Count -and !$entry.BattleErrors.Count
            }
            $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8
            Write-Output ('Report: '+$ReportPath)
        }
    }
}
