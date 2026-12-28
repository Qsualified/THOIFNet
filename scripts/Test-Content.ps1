[CmdletBinding(DefaultParameterSetName='Run')]
param(
    [Parameter(Mandatory,ParameterSetName='Run')][string]$GamePath,
    [Parameter(Mandatory,ParameterSetName='List')][switch]$ListOnly,
    [int[]]$Boss=@(1),
    [ValidateSet('Normal','Hard','Both')][string]$Variant='Normal',
    [int]$Stage=-1,
    [string]$RunName='content',
    [switch]$Equipment
)
$ErrorActionPreference='Stop'
# Plan once, before creating any directories or starting either client.
if($Stage -lt -1) { throw 'Stage must be -1 (whole battle) or a non-negative stage index.' }
$variants=switch($Variant) { Normal {0} Hard {1} Both {0; 1} }
$cases=@(foreach($bossId in ($Boss | Select-Object -Unique)) {
    if($bossId -notin 1,2,3,4,5,6,7,9) { throw "Unsupported Boss ID $bossId" }
    foreach($hard in $variants) {
        if($bossId -eq 9 -and $hard -eq 1) {continue}
        [pscustomobject]@{Boss=$bossId; Hard=$hard; Stage=$Stage}
    }
})
if(!$cases.Count) { throw 'No playable Boss variants selected. Boss 9 has no Hard variant.' }
if($PSCmdlet.ParameterSetName -eq 'List') { return $cases }

. (Join-Path $PSScriptRoot 'GameTestReport.ps1')
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
# Evidence follows the current version folder; the old hard-coded 0.4.0 path put every later
# run's output beside a release it did not belong to.
$version=([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Raw)).SelectSingleNode('//Version').InnerText.Trim()
$evidenceRoot=Join-Path $projectRoot ('artifacts\validation-'+$version+'\'+$RunName)
New-Item -ItemType Directory -Path $evidenceRoot -Force | Out-Null
$results=@()
$pluginArgs=@{}
foreach($case in $cases) {
    $bossId=$case.Boss
    $hard=$case.Hard
    $caseName='boss-'+$bossId+'-'+$(if($hard) {'hard'} else {'normal'})+'-stage-'+$Stage
    $destination=Join-Path $evidenceRoot $caseName
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $env:THOIFNET_CONTENT_BOSS=[string]$bossId
    $env:THOIFNET_CONTENT_HARD=[string]$hard
    $env:THOIFNET_CONTENT_STAGE=[string]$Stage
    $env:THOIFNET_CONTENT_EQUIPMENT=if($Equipment) {'1'} else {'0'}
    Write-Output ('CONTENT CASE '+$caseName)
    $runs=$null
    $reportPath=Join-Path $destination 'test-report.json'
    try {
        & (Join-Path $PSScriptRoot 'Test-Game.ps1') -GamePath $GamePath -Mode Content -TimeoutSeconds 240 `
            -ReportPath $reportPath -CompletedRuns ([ref]$runs) @pluginArgs
        $pluginArgs.PublishedPlugin=Join-Path $projectRoot 'src/THOIFNet/bin-test'
    }
    finally {
        # Only collect artifacts belonging to this launch, including on failure.
        foreach($entry in $runs) {
            $target=Join-Path $destination $entry.Role
            New-Item -ItemType Directory -Path $target -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $entry.Directory 'unity.log') -Destination $target -Force
            if(!$entry.LatestRun) {continue}
            foreach($file in Get-ChildItem -LiteralPath $entry.LatestRun -File) {
                if($file.Extension -in @('.png','.json') -and $file.Name -notin @('config-map.json','native-warning-config.json')) {
                    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
                }
            }
        }
        if($runs) {
            foreach($name in 'before.json','after.json') {
                Copy-Item -LiteralPath (Join-Path $runs[0].FormalSaveGuard $name) -Destination (Join-Path $destination ('save-'+$name)) -Force
            }
        }
    }
    $currentHost=@($runs | Where-Object { $_.Role -eq 'host' -and $_.Passed })
    if($currentHost.Count -ne 1) {throw "No current host report for $caseName"}
    $path=Join-Path $currentHost[0].LatestRun 'content-result.json'
    $record=Get-Content -LiteralPath $path -Raw -Encoding utf8 | ConvertFrom-Json
    if(!(Test-BossResult $case $record)) {throw "Wrong or incomplete result for $caseName"}
    $results+=@{Case=$caseName;Sha256=$record.ModSha256;Stages=@($record.Stages).Count;Won=$record.Won}
    $results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $evidenceRoot 'summary.json') -Encoding utf8
}
