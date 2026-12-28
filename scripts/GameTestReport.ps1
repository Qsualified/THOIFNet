# Log and exit checks only. No game, plugin, save files or process handles are needed.
# The supported game emits this native menu sprite error at startup. Retain it in the report.
$nativeMenuSprite='^(?:UnityEngine\.AddressableAssets\.)?InvalidKeyException: .*Key=Assets/AddressableAssets/Atlas/AutoCopiedSprites/解锁强度点\.png, Type=UnityEngine\.Sprite$'

# The journal has three lines. Older pair files place a head before the commit log.
# Read at most four lines from each profile. HeroPairStore validates the full chain.
function Test-PairReplicaHeads([string[]]$First, [string[]]$Second) {
    function Get-Head([string[]]$Lines) {
        if($Lines.Count -lt 2) { return }
        if($Lines[0] -ceq 'THOIFNet Pair Journal 1') {
            if($Lines.Count -ne 3 -or $Lines[2] -cnotmatch '^[0-9a-f]{64}$') { return }
            return $Lines[1]
        }
        if($Lines[1] -cmatch '^[0-9a-f]{64} .+') { return $Lines[0] }
    }
    $head=Get-Head $First
    return $head -cmatch '^[0-9a-f]{64}$' -and $head -ceq (Get-Head $Second)
}

# Never turn a retired comparison into a passing run of a different scenario.
function Assert-ActiveGameScenario {
    foreach($flag in 'THOIFNET_CLOWNPIECE_BASELINE','THOIFNET_WP6_PRESENTATION','THOIFNET_AYA_WIND','THOIFNET_WIND_PROBE') {
        if([Environment]::GetEnvironmentVariable($flag) -eq '1') {
            throw "Retired diagnostic $flag. See docs/VALIDATION.md for the archived test drivers."
        }
    }
    if($env:THOIFNET_BATTLE_SAVE_AUDIT -eq 'before') { throw 'Retired diagnostic THOIFNET_BATTLE_SAVE_AUDIT=before' }
}

function Test-BossResult($Case, $Record) {
    return $Record.Won -is [bool] -and $Record.Won -and
        $Record.Challenge -is [bool] -and $Record.Challenge -eq [bool]$Case.Hard -and
        $Record.Boss -eq $Case.Boss -and $Record.Stage -eq $Case.Stage -and
        $Record.ModSha256 -match '^[0-9a-f]{64}$' -and $Record.Stages.Count -gt 0
}

function Get-BossReturnFault {
    switch($env:THOIFNET_EXPEDITION_SCENARIO) {
        'boss-fault-timeout' {'System\.TimeoutException: Expedition return did not finish loading A999'}
        'boss-fault-load' {'System\.IO\.IOException: WP1 injected asynchronous camp load failure'}
        'boss-fault-bindings' {'System\.InvalidOperationException: WP1 injected CheckBindings failure'}
    }
}

function Get-GameLogErrors([string]$Log, [string]$Mode, [string]$CampStop) {
    $bossReturnFault=Get-BossReturnFault
    $started=$false
    foreach($line in ($Log -split '\r?\n')) {
        if($line -match 'ISOLATED TEST START|Starting isolated cooperative|LOADOUTTEST START|HERO CAMP wait pair') {$started=$true}
        if(!$started -and $line -match $nativeMenuSprite) {
            [pscustomobject]@{Category='NativeMenuSprite';Line=$line;Fatal=$false}
        } elseif((($Mode -eq 'HeroCamp' -and $CampStop -eq 'Expedition' -and $env:THOIFNET_EXPEDITION_SCENARIO -eq 'warm-fault') -or
                 ($Mode -eq 'Network' -and $env:THOIFNET_MOVEMENT_PILOT -eq '1' -and $env:THOIFNET_MOVEMENT_CASE -eq 'recovery')) -and
                 $line -match '^\[Error\s*:.*\] Equipment warmup failed: System\.InvalidOperationException: WP1 injected nested equipment preload failure$') {
            [pscustomobject]@{Category='ExpectedEquipmentFault';Line=$line;Fatal=$false}
        } elseif($Mode -eq 'HeroCamp' -and $CampStop -eq 'Expedition' -and $bossReturnFault -and
                 $line -match ('^\[Error\s*:.*\] Boss return to camp failed: '+$bossReturnFault+'$')) {
            [pscustomobject]@{Category='ExpectedBossReturnFault';Line=$line;Fatal=$false}
        } elseif($line -match 'DOTWEEN.*Tween startup failed \(NULL target/property') {
            [pscustomobject]@{Category='DestroyedTweenTarget';Line=$line;Fatal=$true}
        } elseif($line -match 'stage failed:|ExitRoom failed:|Cooperative leave timed out') {
            [pscustomobject]@{Category='StageOrCleanup';Line=$line;Fatal=$true}
        } elseif($line -match '^\[(?:Error|Fatal)\s*:|PATCHFAIL|HarmonyException|Isolated verification aborted|Error loading \[THOIFNet|Failed to load.*THOIFNet|Rejected network packet:|Battle visual was not preloaded') {
            [pscustomobject]@{Category='LoggedError';Line=$line;Fatal=$true}
        } elseif($line -match '^\s*(?:[\w+]+\.)*\w*(?:Exception|Error):') {
            [pscustomobject]@{Category='Exception';Line=$line;Fatal=$true}
        }
    }
}

function Get-HeroCompletionMarkers([string]$CampStop, [string]$HeroRoute, [string]$Role) {
    if($env:THOIFNET_CAMP_PRESENTATION -eq '1') { return 'HERO CAMP PASS presentation\b' }
    if($env:THOIFNET_PHASE6_OBS -eq '1') { return 'HERO CAMP PASS Phase6Obs\b' }
    if($CampStop -eq 'EndRetry' -and $role -eq 'host' -and $env:THOIFNET_EFFECT_MATRIX -eq '1') {
        $set=if($env:THOIFNET_EFFECT_SET) {[int]$env:THOIFNET_EFFECT_SET} else {0}
        "HERO MATRIX PASS set=$set\b"
        if($env:THOIFNET_EFFECT_CATALOG -eq '1') {'HERO MATRIX CATALOG PASS\b'}
    }
    if($CampStop -eq 'EndBattleCut' -and $env:THOIFNET_BATTLE_SAVE_AUDIT -eq 'after') {
        if($Role -eq 'host') { 'HERO CAMP checked no checkpoint writes during combat' }
        'HERO CAMP checked same attempt throughout combat sample'
    }
    if($CampStop -eq 'EndEncounter' -and $role -eq 'host') {
        'HERO CAMP checked native sound returned to pool after scene change'
        'HERO CAMP checked normal scene transition destroyed the old chasing spirit'
    }
    if($CampStop -like 'End*') { return "HERO CAMP PASS $CampStop\b" }
    if($CampStop -ne 'Route') { return 'HERO CAMP PASS\b' }
    if($env:THOIFNET_REWARD_WAIT_EVIDENCE) { return 'HERO CAMP PASS RewardWait\b' }
    if($env:THOIFNET_POST_BATTLE -eq '1') { return 'HERO CAMP PASS PostBattle\b' }
    if($HeroRoute -eq 'Sources') { return 'HERO CAMP PASS Sources\b' }
    if($env:THOIFNET_ROUTE_DLC_DRAW -eq 'all' -and $HeroRoute -in @('Dlc','ChallengeDlc')) {
        $rows=if($HeroRoute -eq 'Dlc') {'22,21,20'} else {'29,28,27'}
        'HERO CAMP checked both DLC histories preserve all three native victory rows'
        return "HERO CAMP PASS Route $HeroRoute rows=$rows\b"
    }
    'HERO CAMP PASS Route fights='
    switch($HeroRoute) {
        'Six' {
            'S7 terminal row=7 fights=7 hiddenClears=0,0\b'
            # Darkness can be drawn on different floors. Require the same floor on retry.
            '(?s)HERO CAMP checked dark encounter hid battle HUD route-([1-6])\b.*?HERO CAMP checked dark encounter hid battle HUD retry-\1\b'
            if($role -eq 'host') {
                foreach($row in 0..5) {
                    "S7 running event row=$row\b"
                    "S7 retry row=$row\b"
                }
            }
        }
        'Normal' {'S7 terminal row=7 fights=7 hiddenClears=0,0\b'}
        'Challenge' {'S7 terminal row=14 fights=7 hiddenClears=0,0\b'}
        'Extra' {'S7 terminal row=15 fights=\d+ hiddenClears=0,0\b'}
        'Hidden' {'S7 terminal row=16 fights=\d+ hiddenClears=1,1\b'}
        'ExtraEnd' {'S7 terminal row=15 fights=1 hiddenClears=0,0\b'}
        'HiddenEnd' {'S7 terminal row=16 fights=1 hiddenClears=1,1\b'}
    }
}

function Get-GameTestOutcome {
    param(
        [string]$Log, [string]$Mode, [string]$Role, [int]$ExitCode, [bool]$InjectedKill,
        [string]$CampStop, [string]$HeroRoute, [string]$PairRound, [string]$DisconnectRole,
        [switch]$Validation, [string]$ValidationScenario
    )
    $bossReturnFault=Get-BossReturnFault
    $expectedExit=0
    $completion=@()
    $cleanup=@()
    if($DisconnectRole) {
        if($role -eq $DisconnectRole) {$completion=@('CONSOLIDATION DISCONNECT ARMED');$expectedExit=$null}
        else {$completion=@('DISCONNECT CLEANUP PASS.*pauseCleared=True')}
    } elseif($Mode -eq 'HeroPair') {
        if($PairRound -eq 'AB') {
            $completion=@('HERO PAIR AB CRASH ARMED')
            if($Role -eq 'client') { $completion+='HERO PAIR dropped durable trade ACK' }
            $expectedExit=$null
        } else {
            $completion=@("HERO PAIR $PairRound PASS\b")
            if($PairRound -eq 'BA') { $completion+='HERO PAIR BA recovered P1=28 P2=19\b' }
        }
    } elseif($CampStop -eq 'EndCrash') {
        $completion=@('S6 DECISION CRASH ARMED');$expectedExit=$null
    } elseif($CampStop -eq 'EndHostCrash') {
        if($role -eq 'host') {$completion=@('S6 HOST CRASH ARMED');$expectedExit=$null}
        else {$completion=@('HERO CAMP PASS pending after host crash')}
    } elseif($Validation -and $ValidationScenario -eq 'room') {
        $completion=@('ROOMTEST PASS return to preparation, switch Boss, new epoch, leave and restore')
        if($role -eq 'host') {$completion+='ROOMTEST PASS held shooting resumes after pause'}
    } elseif($env:THOIFNET_CONSOLIDATION -and $Mode -notin @('Smoke','Dual','Loadout','HeroCamp','HeroLifecycle')) {
        $completion=@('CONSOLIDATION COMPLETE')
        $cleanup=@('CONSOLIDATION LEAVE PASS')
    } else {
        $completion=@(switch($Mode) {
            'Smoke' {
                'SMOKETEST main menu ready'
                if($env:THOIFNET_WP7_ART -eq '1') { 'WP7 D04 PASS' }
                if($env:THOIFNET_STARTUP_SCAN) { 'STARTUP MENU PASS' }
            }
            'Dual' {'DUALTEST HP P1='}
            'Loadout' {'LOADOUTTEST PASS'}
            'Frontend' {'FRONTENDTEST PASS'}
            'Lobby' {
                if($role -eq 'third') {'LOBBY PASS third connection rejected on a full room'}
                else {
                    if($role -eq 'host') {'LOBBY PASS room leave returns to the main menu like pause leave'}
                    'LOBBY PASS room page closes and native camp loads'
                    'LOBBY PASS pause settings toggle outlines independently'
                    'LOBBY PASS both clients leave camp safely'
                    'LOBBY PASS failed leave keeps both room entry paths locked'
                }
            }
            'HeroCamp' {
                Get-HeroCompletionMarkers $CampStop $HeroRoute $role
                if($CampStop -eq 'Expedition' -and $env:THOIFNET_EXPEDITION_SCENARIO -eq 'warm-fault') {
                    'F02 WARMUP RECOVERY PASS'
                }
                if($CampStop -eq 'Expedition' -and $bossReturnFault) {
                    'F03 BOSS RETURN '+$env:THOIFNET_EXPEDITION_SCENARIO.Substring('boss-fault-'.Length)+' PASS'
                }
                if($CampStop -eq 'Compass') {
                    'camp 2 native unequip succeeds without combat alert'
                    'camp 2 native equip succeeds without combat alert'
                }
                if($CampStop -eq 'Expedition' -and (!$env:THOIFNET_EXPEDITION_SCENARIO -or $env:THOIFNET_EXPEDITION_SCENARIO -eq 'rounds')) {
                    1..8 | ForEach-Object { "HERO EXPEDITION ROUND PASS boss=\d+ round=$_\b" }
                    4..8 | ForEach-Object { "HERO EXPEDITION RESUME PASS round=$_\b" }
                }
                if($CampStop -eq 'Expedition' -and $env:THOIFNET_EXPEDITION_SCENARIO -eq 'elevator') {
                    if($env:THOIFNET_WP0 -eq 'expedition' -and $env:THOIFNET_WP3_BOSS) {
                        'HERO CAMP PASS WP3 projectile expedition'
                    } else {
                        'HERO CAMP checked post-Boss elevator reached visible first-floor combat'
                        if($env:THOIFNET_WP0 -ne 'expedition') {
                            'HERO CAMP checked post-Boss elevator accepts local movement'
                            if($role -eq 'host') {"HERO CAMP checked post-Boss elevator accepts both players' fire"}
                        }
                        'HERO CAMP PASS Expedition elevator'
                    }
                }
                if($CampStop -eq 'Expedition' -and $env:THOIFNET_EXPEDITION_SCENARIO -eq 'polish') {
                    'HERO CAMP PASS Expedition polish'
                }
            }
            'HeroLifecycle' {'HERO LIFECYCLE PASS'}
            default {
                if($role -eq 'client') {'NETTEST client passed=True'}
                switch($Mode) {
                    'Flow' {if($role -eq 'host') {'COOP MODE TEST PASS';'FLOWTEST COMPLETE'}}
                    'Content' {if($role -eq 'host') {'CONTENTTEST COMPLETE'}}
                    'Equipment' {if($role -eq 'host') {'EQUIPMENTTEST COMPLETE'}}
                    'Response' {'RESPONSETEST '+$role.ToUpperInvariant()+' PASS'}
                    'MotionShadow' {'MOTION SHADOW '+$role.ToUpperInvariant()+' PASS'}
                    'FireStartup' {'FIRE STARTUP '+$role.ToUpperInvariant()+' PASS'}
                    'Input' {if($role -eq 'host') {'INPUTTEST COMPLETE'}}
                    'Visual' {if($role -eq 'host') {'VISUALTEST COMPLETE'}}
                    'Laser' {if($role -eq 'host') {'LASERTEST COMPLETE'}}
                }
            }
        })
        $cleanup=@(switch($Mode) {
            'Frontend' {'FRONTENDTEST EXIT READY'}
            {$_ -in @('Network','Flow','Equipment','Response','MotionShadow','FireStartup','Input','Visual','Laser','Content')} {"NETTEST $role cleanup completed"}
        })
        if($env:THOIFNET_REVIVE_PAUSE_MENU -eq '1') {
            if($role -eq 'host') {
                $completion+=@('REVIVEAUDIT PAUSE OWNER PASS P1','REVIVEAUDIT PAUSE OWNER PASS P2','REVIVEAUDIT HOST COMPLETE',
                    'JUMP result edge=\d+ status=Accepted mode=Jump')
            } else {
                $completion+=@('REVIVEAUDIT guest spectator hiddenMs=','REVIVEAUDIT guest movement replicaMs=','REVIVEAUDIT guest sprint renderMs=','REVIVEAUDIT guest jump-visible ms=')
            }
        }
    }
    if($null -ne $expectedExit) {$cleanup+=@('ISOLATED TEST QUIT')}
    $missing=@(($completion+$cleanup) | Where-Object {$log -notmatch $_})
    $exitPassed=if($null -eq $expectedExit) {$InjectedKill -and $ExitCode -ne 0} else {$ExitCode -eq $expectedExit}
    [pscustomobject]@{
        ExitPassed=$exitPassed
        ExpectedFaultInjection=$null -eq $expectedExit
        MissingMarkers=$missing
    }
}
