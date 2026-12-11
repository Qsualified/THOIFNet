param(
    [Parameter(Mandatory)][string]$GamePath,
    [Parameter(Mandatory)][string]$PublishedPlugin,
    [Parameter(Mandatory)][string]$RunRoot,
    [int]$Rounds=5,
    [switch]$ColdStartup
)
$ErrorActionPreference='Stop'
$RunRoot=[IO.Path]::GetFullPath($RunRoot)
$PublishedPlugin=(Resolve-Path -LiteralPath $PublishedPlugin).Path
New-Item -ItemType Directory -Path $RunRoot -ErrorAction Stop | Out-Null
$previousMode=$env:THOIFNET_WP0
$previousScenario=$env:THOIFNET_EXPEDITION_SCENARIO
$failed=@()
$GamePath=(Resolve-Path -LiteralPath $GamePath).Path
$gameFolders=@((Get-ChildItem -LiteralPath $GamePath -Directory -Filter '*_Data').Name,'MonoBleedingEdge','D3D12')
try {
    $env:THOIFNET_EXPEDITION_SCENARIO='elevator'
    for($round=1;$round -le $Rounds;$round++) {
        $pairRoot=Join-Path $RunRoot "round-$round"
        New-Item -ItemType Directory -Path $pairRoot | Out-Null
        $install=$GamePath
        if($ColdStartup) {
            # New file identities avoid a warm asset cache. Robocopy /J avoids buffered writes.
            $install=Join-Path $pairRoot 'game'
            New-Item -ItemType Directory -Path $install | Out-Null
            $native=Get-ChildItem -LiteralPath $GamePath -File | Where-Object {$_.Name -eq 'UnityPlayer.dll' -or $_.Extension -eq '.exe'}
            foreach($file in $native) {Copy-Item -LiteralPath $file.FullName -Destination $install}
            foreach($folder in $gameFolders) {
                robocopy (Join-Path $GamePath $folder) (Join-Path $install $folder) /E /J /R:0 /W:0 /NFL /NDL /NJH /NJS /NP
                if($LASTEXITCODE -ge 8) {throw "Could not stage fresh startup isolation: $folder ($LASTEXITCODE)"}
            }
            $runs=@(@{Name='startup-cold';Mode='Smoke'},@{Name='startup-warm';Mode='Smoke'})
        } else {
            $runs=@(@{Name='expedition';Mode='HeroCamp';CampStop='Expedition'},@{Name='settlement';Mode='HeroCamp';CampStop='EndWin'})
        }
        foreach($run in $runs) {
            $env:THOIFNET_WP0=$run.Name
            Write-Output "WP0 round $round $($run.Name)"
            try {
                $scenario=@{Mode=$run.Mode}
                if($run.CampStop) {$scenario.CampStop=$run.CampStop}
                & (Join-Path $PSScriptRoot 'Test-Game.ps1') -GamePath $install @scenario -Width 1920 `
                    -PublishedPlugin $PublishedPlugin -RunRoot $pairRoot -TimeoutSeconds 225 `
                    -ReportPath (Join-Path $pairRoot ($run.Name+'.json')) *> (Join-Path $pairRoot ($run.Name+'.log'))
            } catch {
                $failed+="round $round $($run.Name): $($_.Exception.Message)"
                Write-Warning $failed[-1]
                foreach($role in 'host','client') {
                    Copy-Item -LiteralPath (Join-Path $pairRoot "$role/unity.log") `
                        -Destination (Join-Path $pairRoot "$role/$($run.Name)-failed.log")
                }
            }
        }
    }
    if($failed.Count) {throw ($failed -join [Environment]::NewLine)}
} finally {
    $env:THOIFNET_WP0=$previousMode
    $env:THOIFNET_EXPEDITION_SCENARIO=$previousScenario
}
