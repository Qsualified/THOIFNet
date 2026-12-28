param([Parameter(Mandatory=$true)][string]$GamePath,[string]$PublishedPlugin)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot
$profiles=Join-Path $project ('.cache/hero-pair/'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $profiles | Out-Null
foreach($round in 'AB','BA','AC') {
    if($round -eq 'BA') {
        # Simulate B losing its copy, including its backup. Preserve the files
        # outside the active profile so the after-crash state remains auditable.
        $profileB=Join-Path $profiles 'B'
        $saved=Join-Path $profiles 'B-before-loss'
        New-Item -ItemType Directory -Path $saved | Out-Null
        foreach($file in Get-ChildItem -LiteralPath $profileB -Filter '*.pair*') {
            Move-Item -LiteralPath $file.FullName -Destination $saved
        }
        foreach($name in 'parts','bak') {
            $parts=Join-Path $profileB $name
            if(Test-Path -LiteralPath $parts) {Move-Item -LiteralPath $parts -Destination $saved}
        }
    }
    & (Join-Path $PSScriptRoot 'Test-Game.ps1') -GamePath $GamePath -Mode HeroPair -PairProfiles $profiles -PairRound $round -PublishedPlugin $PublishedPlugin -TimeoutSeconds 180
    # Reuse AB's isolated build for BA and AC without invoking the full protocol suite.
    if(!$PublishedPlugin) { $PublishedPlugin=Join-Path $project 'src/THOIFNet/bin-test' }
    Copy-Item -LiteralPath (Join-Path $project '.cache/heropair-test-report.json') -Destination (Join-Path $profiles "$round.json")
    $hostFile=Get-ChildItem -LiteralPath (Join-Path $profiles $round[0].ToString()) -File -Filter '*.pair' |
        Where-Object {Test-Path -LiteralPath (Join-Path (Join-Path $profiles $round[1].ToString()) $_.Name)}
    if(@($hostFile).Count -ne 1) {throw "Expected one shared pair in $round"}
    $guestFile=Join-Path (Join-Path $profiles $round[1].ToString()) $hostFile.Name
    $heads=foreach($path in @($hostFile.FullName,$guestFile)) {
        $header=Get-Content -LiteralPath $path -TotalCount 2
        if($header[0] -eq 'THOIFNet Pair Journal 1') {$header[1]} else {$header[0]}
    }
    if($heads[0] -ne $heads[1]) {throw "Replica mismatch: $round"}
}
Write-Output "HERO PAIR MATRIX PASS $profiles"
