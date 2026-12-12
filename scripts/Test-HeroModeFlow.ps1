param(
    [Parameter(Mandatory)][string]$GamePath,
    [Parameter(Mandatory)][string]$TestPluginPath,
    [switch]$SeedFromFormalSave,
    [string]$SeedFromIsolatedSave,
    [switch]$KeepIsolatedSave,
    [switch]$ControlledDamage,
    [switch]$ControlledInput,
    [switch]$RetryOrder,
    [int]$TimeoutSeconds = 900
)

$ErrorActionPreference = 'Stop'
if ($RetryOrder) { $ControlledInput = $true }
if ($SeedFromFormalSave -and $SeedFromIsolatedSave) {
    throw 'Choose either a formal save copy or a prior isolated save copy.'
}
$gameRoot = (Resolve-Path -LiteralPath $GamePath).Path
$pluginPath = (Resolve-Path -LiteralPath $TestPluginPath).Path
$testDll = Join-Path $pluginPath 'THOIFNet.dll'
if (-not [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($testDll)).Contains('HeroModeFlowTest')) {
    throw "Test probe missing from $testDll. Build with -p:THOIFNET_TEST=true."
}
$gameExe = Get-ChildItem -LiteralPath $gameRoot -File -Filter '*.exe' |
    Where-Object Name -NotMatch '^Unity' | Select-Object -First 1
$dataDir = Get-ChildItem -LiteralPath $gameRoot -Directory -Filter '*_Data' | Select-Object -First 1
$managed = Join-Path $dataDir.FullName 'Managed'
$gameHash = (Get-FileHash -LiteralPath (Join-Path $managed 'Assembly-CSharp.dll')).Hash
if ($gameHash -ne '3D75EA6939C9C939A94CA8024FAE29ED31D0594E90FB52D4CBE3B3B84824A7BB') {
    throw "Unsupported game assembly: $gameHash"
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$evidenceRoot = Join-Path $projectRoot '.cache/evidence/hero-flow'
$saveNames = 1..4 | ForEach-Object { "Save$_.xml" }
if ($SeedFromIsolatedSave) {
    $SeedFromIsolatedSave = (Get-Item -LiteralPath $SeedFromIsolatedSave).FullName
    $sourceContainer = Split-Path -Parent $SeedFromIsolatedSave
    if ((Split-Path -Leaf $sourceContainer) -ne 'THOIFNet-TestSave' -or
        (Split-Path -Leaf $SeedFromIsolatedSave) -notmatch '^run-[0-9a-f]{32}$') {
        throw '-SeedFromIsolatedSave must point to a run directory inside THOIFNet-TestSave.'
    }
    $sourceRoot = Split-Path -Parent $sourceContainer
    $sourceExe = Join-Path $sourceRoot $gameExe.Name
    if (Get-Process | Where-Object Path -EQ $sourceExe) {
        throw "Cannot seed from a running isolated game: $sourceRoot"
    }
    $sourceEvidence = Get-ChildItem -LiteralPath $evidenceRoot -Directory -Filter 'run-*' | Where-Object {
        $manifest = Join-Path $_.FullName 'run.json'
        (Test-Path -LiteralPath $manifest -PathType Leaf) -and
            ((Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).IsolatedGameRoot -eq $sourceRoot)
    }
    if (-not $sourceEvidence -or -not (Test-Path -LiteralPath (Join-Path $sourceEvidence.FullName 'after.json') -PathType Leaf)) {
        throw "Isolated seed has no completed run record: $sourceRoot"
    }
    $sourceBefore = Get-Content -LiteralPath (Join-Path $sourceEvidence.FullName 'before.json') -Raw
    $sourceAfter = Get-Content -LiteralPath (Join-Path $sourceEvidence.FullName 'after.json') -Raw
    if ($sourceBefore -ne $sourceAfter) {
        throw "Isolated seed run failed formal save verification: $sourceRoot"
    }
}
$appInfo = Get-Content -LiteralPath (Join-Path $dataDir.FullName 'app.info') -Encoding utf8
$saveRoot = Join-Path $env:USERPROFILE ('AppData/LocalLow/' + $appInfo[0] + '/' + $appInfo[1])
$evidence = Join-Path $evidenceRoot ('run-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $evidence -Force | Out-Null
# Unity's native AssetBundle loader rejects some long paths, including paths through junctions.
$run = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('hero-' + [guid]::NewGuid().ToString('N').Substring(0,8)))
$stage = Join-Path $run.FullName 'seed'
$isolatedSaves = Join-Path $run.FullName 'THOIFNet-TestSave'
$locks = @()
$before = $null
$after = $null
$process = $null
$completed = $false
$verified = $false
try {
    $formalFiles = Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | Sort-Object Name
    foreach ($file in $formalFiles) { $locks += [IO.File]::Open($file.FullName, 'Open', 'Read', 'Read') }
    $before = @($formalFiles | ForEach-Object { [ordered]@{ Name = $_.Name; SHA256 = (Get-FileHash -LiteralPath $_.FullName).Hash } })
    ConvertTo-Json -InputObject $before | Set-Content -LiteralPath (Join-Path $evidence 'before.json') -Encoding utf8

    $seedRoot = if ($SeedFromFormalSave) { $saveRoot } else { $SeedFromIsolatedSave }
    if ($seedRoot) {
        $seedFiles = $saveNames | ForEach-Object { Join-Path $seedRoot $_ }
        foreach ($file in $seedFiles) {
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Required seed file missing: $file" }
        }
        if ($SeedFromIsolatedSave) {
            foreach ($file in $seedFiles) { $locks += [IO.File]::Open($file, 'Open', 'Read', 'Read') }
        }
        New-Item -ItemType Directory -Path $stage | Out-Null
        foreach ($file in $seedFiles) {
            $copy = Join-Path $stage (Split-Path -Leaf $file)
            Copy-Item -LiteralPath $file -Destination $copy
            if ((Get-FileHash -LiteralPath $file).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
                throw "Seed copy hash mismatch: $file"
            }
        }
    }

    Copy-Item -LiteralPath $gameExe.FullName,(Join-Path $gameRoot 'UnityPlayer.dll') -Destination $run.FullName
    foreach ($dir in @($dataDir.Name, 'MonoBleedingEdge', 'D3D12')) {
        New-Item -ItemType Junction -Path (Join-Path $run.FullName $dir) -Target (Join-Path $gameRoot $dir) | Out-Null
    }
    foreach ($item in Get-ChildItem -LiteralPath (Join-Path $projectRoot '.cache/bepinex') -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $run.FullName -Recurse
    }
    $plugins = New-Item -ItemType Directory -Force -Path (Join-Path $run.FullName 'BepInEx/plugins/THOIFNet')
    Copy-Item -LiteralPath (Join-Path $pluginPath 'THOIFNet.dll'),(Join-Path $pluginPath 'LiteNetLib.dll') -Destination $plugins.FullName
    $log = Join-Path $evidence 'unity.log'
    $env:THOIFNET_HERO_RETRY_ORDER = if ($RetryOrder) { '1' } else { '0' }
    $env:THOIFNET_HERO_FLOW = '1'
    $env:THOIFNET_HERO_CONTROLLED_DAMAGE = if ($ControlledDamage) { '1' } else { '0' }
    $env:THOIFNET_HERO_COMMAND = if ($ControlledInput) { Join-Path $evidence 'command.txt' } else { '' }
    $env:THOIFNET_HERO_SEED = if ($seedRoot) { $stage } else { '' }
    $process = Start-Process -FilePath (Join-Path $run.FullName $gameExe.Name) -WorkingDirectory $run.FullName -WindowStyle $(if ($RetryOrder -or $env:THOIFNET_HERO_MENU_CONTROL -eq '1') { 'Hidden' } else { 'Normal' }) -PassThru -ArgumentList @(
        '--thoifnet-isolated', '--thoifnet-vanilla-test', '-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720',
        '-logFile', ('"' + $log + '"')
    )
    [ordered]@{ ProcessId = $process.Id; AssemblySHA256 = $gameHash
        TestPluginSHA256 = (Get-FileHash -LiteralPath (Join-Path $plugins.FullName 'THOIFNet.dll')).Hash
        SeedFromFormalSave = [bool]$SeedFromFormalSave; SeedFromIsolatedSave = $SeedFromIsolatedSave
        KeepIsolatedSave = [bool]$KeepIsolatedSave
        ControlledDamage = [bool]$ControlledDamage; ControlledInput = [bool]$ControlledInput; IsolatedGameRoot = $run.FullName
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'run.json') -Encoding utf8
    Write-Output "Hero observation PID $($process.Id). Evidence $evidence"
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while (-not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
    if (-not $process.HasExited) { throw "Hero observation timed out. Evidence $evidence" }
    if ($process.ExitCode -ne 0) { throw "Game exited $($process.ExitCode). Evidence $evidence" }
    if (-not (Select-String -LiteralPath $log -Pattern 'HERO isolation=' -SimpleMatch -Quiet)) {
        throw "Hero isolation marker missing. Evidence $evidence"
    }
    if ($RetryOrder -and ((Select-String -LiteralPath $log -Pattern 'at PatrolMoveAI.FixedUpdate' -SimpleMatch -Quiet) -or
        -not (Select-String -LiteralPath $log -Pattern 'HERO RETRY ORDER PASS' -SimpleMatch -Quiet))) {
        throw "Retry order evidence missing: $log"
    }
    $completed = $true
}
finally {
    try {
        if ($process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id
            $process.WaitForExit()
        }
        if ($null -ne $before) {
            $after = @(Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | Sort-Object Name |
                ForEach-Object { [ordered]@{ Name = $_.Name; SHA256 = (Get-FileHash -LiteralPath $_.FullName).Hash } })
            if ((ConvertTo-Json -InputObject $before -Compress) -ne (ConvertTo-Json -InputObject $after -Compress)) {
                throw "Formal save list or hashes changed. Evidence $evidence"
            }
            Write-Output 'Formal save names and SHA256 verified unchanged.'
        }
        if (Test-Path -LiteralPath $isolatedSaves) {
            $config = Get-ChildItem -LiteralPath $isolatedSaves -Filter config -Directory -Recurse
            if ($config) { Copy-Item -LiteralPath $config.FullName -Destination $evidence -Recurse }
        }
        $verified = $true
    }
    finally {
        foreach ($lock in $locks) { $lock.Dispose() }
        $cleanup = @($stage)
        if (-not ($KeepIsolatedSave -and $completed -and $verified)) { $cleanup += $isolatedSaves }
        foreach ($path in $cleanup) {
            if (Test-Path -LiteralPath $path) {
                $target = Get-Item -LiteralPath $path
                if ($target.Parent.FullName -ne $run.FullName -or ($target.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Unexpected test cleanup directory: $path"
                }
                Remove-Item -LiteralPath $target.FullName -Recurse -Force
            }
        }
        if ($null -ne $after) {
            ConvertTo-Json -InputObject $after | Set-Content -LiteralPath (Join-Path $evidence 'after.json') -Encoding utf8
        }
    }
}
