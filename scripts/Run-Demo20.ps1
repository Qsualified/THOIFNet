param(
    [int]$LatencyMs = 0,
    [int]$Width = 960,
    [int]$Height = 540,
    [ValidateSet('Suika', 'Hero')][string]$Mode = 'Suika',
    [string]$Routes = '5001,10000,1,-1;5002,10001,2,-1'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$buildDir = Join-Path $projectRoot 'src\THOIFNet\bin-test'
$pluginDll = Join-Path $buildDir 'THOIFNet.dll'
$liteNetDll = Join-Path $buildDir 'LiteNetLib.dll'
if (-not (Test-Path -LiteralPath $pluginDll)) {
    throw "Missing test plugin: $pluginDll. Build with -p:THOIFNET_TEST=true -o src/THOIFNet/bin-test first."
}

$managed = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'GamePath.props') -Encoding UTF8 -Raw)).Project.PropertyGroup.GameManaged
$gameRoot = Split-Path (Split-Path $managed -Parent) -Parent
$dataDir = Get-ChildItem -LiteralPath $gameRoot -Directory -Filter '*_Data' | Select-Object -First 1
$gameExe = Get-ChildItem -LiteralPath $gameRoot -File -Filter '*.exe' | Where-Object { $_.Name -notmatch '^Unity' } | Select-Object -First 1

$roles = @('host', 'client')
$procs = @()
$beforeRuns = @{}
$demoLogs = @()
$heroRun = 'hero-demo-' + [Guid]::NewGuid().ToString('N')
$previousFlags = @(Get-ChildItem Env:THOIFNET_* -ErrorAction SilentlyContinue)

function Assert-DemoPath($item) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $($item.FullName)" }
}

function Assert-DemoTree($item) {
    Assert-DemoPath $item
    if ($item.PSIsContainer) {
        foreach ($entry in Get-ChildItem -LiteralPath $item.FullName -Force) { Assert-DemoTree $entry }
    }
}

Assert-DemoPath (Get-Item -LiteralPath (Join-Path $projectRoot '.cache') -Force)

try {
    foreach ($role in $roles) {
        $testRoot = Join-Path $projectRoot ('.cache\test-' + $role)
        New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
        Assert-DemoPath (Get-Item -LiteralPath $testRoot -Force)
        foreach ($child in 'THOIFNet-TestSave', 'BepInEx', 'BepInEx\plugins', 'BepInEx\plugins\THOIFNet') {
            $path = Join-Path $testRoot $child
            if (Test-Path -LiteralPath $path) { Assert-DemoPath (Get-Item -LiteralPath $path -Force) }
        }
        Copy-Item -LiteralPath $gameExe.FullName -Destination $testRoot -Force
        Copy-Item -LiteralPath (Join-Path $gameRoot 'UnityPlayer.dll') -Destination $testRoot -Force
        foreach ($dirName in @($dataDir.Name, 'MonoBleedingEdge', 'D3D12')) {
            $junction = Join-Path $testRoot $dirName
            if (-not (Test-Path -LiteralPath $junction)) {
                New-Item -ItemType Junction -Path $junction -Target (Join-Path $gameRoot $dirName) | Out-Null
            }
        }
        foreach ($item in Get-ChildItem -LiteralPath (Join-Path $projectRoot '.cache\bepinex') -Force) {
            Copy-Item -LiteralPath $item.FullName -Destination $testRoot -Recurse -Force
        }
        $pluginDir = Join-Path $testRoot 'BepInEx\plugins\THOIFNet'
        New-Item -ItemType Directory -Path $pluginDir -Force | Out-Null
        Copy-Item -LiteralPath $pluginDll, $liteNetDll -Destination $pluginDir -Force
        $saveDir = Join-Path $testRoot 'THOIFNet-TestSave'
        $beforeRuns[$role] = @(Get-ChildItem -LiteralPath $saveDir -Directory -Filter 'run-*' -Force -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
    }

    # Do not inherit scripted observation, tracing or input flags.
    Get-ChildItem Env:THOIFNET_* -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item "Env:$($_.Name)" -ErrorAction SilentlyContinue }
    if ($Mode -eq 'Hero') {
        $env:THOIFNET_HERO_DUAL = '1'
        $env:THOIFNET_HERO_DUAL_ROUTES = $Routes
        $env:THOIFNET_FRONTEND_RUN = $heroRun
    } else {
        $env:THOIFNET_MOVEMENT_PILOT = '1'
        $env:THOIFNET_SUIKA_WAVE = 'output-move'
    }
    $env:THOIFNET_DEMO_PLAY = '1'
    $env:THOIFNET_TEST_WIDTH = [string]$Width
    if ($LatencyMs -gt 0) { $env:THOIFNET_DEMO_LATENCY_MS = [string]$LatencyMs }

    if ($Mode -eq 'Hero') {
        Write-Host "勇者模式双人试玩 / Hero Mode interactive demo" -ForegroundColor Cyan
        Write-Host "自动配对进入营地。点击对应窗口操作，主机 P1、客机 P2。手动选关、战斗、选择奖励。"
        Write-Host "Click a window to control P1 (Host) or P2 (Guest). Choose a route in camp. Close either window to exit."
        Write-Host "双端战斗路线 / Dual battle routes: $Routes"
    } else {
        Write-Host "Starting THOIFNet 2.0 Interactive Demo (Suika Normal 2)..." -ForegroundColor Cyan
        Write-Host "  Click either window to control P1 (Host) or P2 (Guest). Press R on Host to restart. Close windows to exit & auto-clean."
    }
    Write-Host "  Window: ${Width}x${Height} x 2 | Simulated RTT: ${LatencyMs}ms | Formal saves untouched"

    foreach ($role in $roles) {
        $testRoot = Join-Path $projectRoot ('.cache\test-' + $role)
        $logPath = Join-Path $testRoot 'unity.log'
        if (Test-Path -LiteralPath $logPath) { throw "Existing Unity log: $logPath" }
        $demoLogs += $logPath
        [IO.File]::WriteAllText($logPath, '')
        $flag = if ($role -eq 'host') { '--thoifnet-hosttest' } else { '--thoifnet-clienttest' }
        $args = @(
            '--thoifnet-isolated', '--thoifnet-loopback', $flag,
            '-screen-fullscreen', '0', '-screen-width', "$Width", '-screen-height', "$Height",
            '-logFile', ('"' + $logPath + '"')
        )
        if ($Mode -eq 'Hero') { $args += '--thoifnet-hero-camp' }
        else { $args += '--thoifnet-fastboot' }
        $exePath = Join-Path $testRoot $gameExe.Name
        $p = Start-Process -FilePath $exePath -WorkingDirectory $testRoot -ArgumentList $args -PassThru
        $procs += $p
        Write-Host ("  Launched {0} PID {1}" -f $role, $p.Id)
        if ($role -eq 'host') { Start-Sleep -Milliseconds 600 }
    }

    # Wait until either process exits, then close the peer cleanly if still open.
    while ($procs | Where-Object { -not $_.HasExited }) {
        $exited = @($procs | Where-Object { $_.HasExited })
        if ($exited.Count -gt 0) {
            Start-Sleep -Seconds 1
            foreach ($p in $procs) {
                if (-not $p.HasExited) {
                    $null = $p.CloseMainWindow()
                    if (-not $p.WaitForExit(3000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
                }
            }
            break
        }
        Start-Sleep -Milliseconds 300
    }
}
finally {
    $cleanupErrors = [Collections.Generic.List[string]]::new()
    foreach ($p in $procs) {
        try {
            if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
            if (-not $p.WaitForExit(5000)) { $cleanupErrors.Add("Process still running: $($p.Id)") }
        } catch { $cleanupErrors.Add($_.Exception.Message) }
    }
    Get-ChildItem Env:THOIFNET_* -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item -LiteralPath "Env:$($_.Name)" }
    foreach ($flag in $previousFlags) { Set-Item -LiteralPath "Env:$($flag.Name)" -Value $flag.Value }
    foreach ($role in $roles) {
        if (-not $beforeRuns.ContainsKey($role)) { continue }
        try {
            $testRoot = Join-Path $projectRoot ('.cache\test-' + $role)
            Assert-DemoPath (Get-Item -LiteralPath $testRoot -Force)
            $logPath = Join-Path $testRoot 'unity.log'
            if ($logPath -in $demoLogs -and (Test-Path -LiteralPath $logPath -PathType Leaf)) {
                Assert-DemoPath (Get-Item -LiteralPath $logPath -Force)
                Remove-Item -LiteralPath $logPath -Force -ErrorAction SilentlyContinue
                if (Test-Path -LiteralPath $logPath) { $cleanupErrors.Add("Log remains: $logPath") }
            }
            $saveDir = Join-Path $testRoot 'THOIFNet-TestSave'
            if (Test-Path -LiteralPath $saveDir) {
                Assert-DemoPath (Get-Item -LiteralPath $saveDir -Force)
                foreach ($dir in Get-ChildItem -LiteralPath $saveDir -Directory -Filter 'run-*' -Force) {
                    if ($dir.Parent.FullName -eq $saveDir -and $dir.Name -match '^run-[0-9a-f]{32}$' -and
                        $dir.FullName -notin $beforeRuns[$role]) {
                        Assert-DemoTree $dir
                        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
                    }
                }
            }
        } catch { $cleanupErrors.Add($_.Exception.Message) }
        foreach ($dirName in @($dataDir.Name, 'MonoBleedingEdge', 'D3D12')) {
            $link = Get-Item -LiteralPath (Join-Path $testRoot $dirName) -Force -ErrorAction SilentlyContinue
            if ($link.LinkType -ne 'Junction') { $cleanupErrors.Add("Missing junction: $testRoot\$dirName") }
        }
    }
    if ($Mode -eq 'Hero') {
        $temp = [IO.Path]::GetTempPath()
        foreach ($marker in Get-ChildItem -LiteralPath $temp -File -Filter "thoif-camp-$heroRun*" -Force) {
            try {
                Assert-DemoPath $marker
                Remove-Item -LiteralPath $marker.FullName -Force
            } catch { $cleanupErrors.Add($_.Exception.Message) }
        }
    }
    if ($cleanupErrors.Count) { throw ($cleanupErrors -join [Environment]::NewLine) }
    Write-Host "Demo exited and temporary run files cleaned up." -ForegroundColor Green
}
