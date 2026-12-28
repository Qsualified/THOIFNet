# Evaluate the two actual project configurations without resolving game DLLs or building the mod.
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$source=Join-Path $root 'src/THOIFNet'
$project=Join-Path $source 'THOIFNet.csproj'
$managed=Join-Path $PSScriptRoot 'no-game-dependencies'

function Get-Inputs([bool]$Isolated) {
    $data=dotnet msbuild $project -nologo "-p:GameManaged=$managed" "-p:THOIFNET_TEST=$Isolated" `
        -p:Configuration=Release '-getProperty:DefineConstants' '-getItem:Compile,EmbeddedResource'
    if($LASTEXITCODE) { throw "Could not evaluate THOIFNET_TEST=$Isolated" }
    $result=($data -join [Environment]::NewLine) | ConvertFrom-Json
    $defines=$result.Properties.DefineConstants -split ';'
    if(($defines -ccontains 'THOIFNET_TEST') -ne $Isolated) { throw "Wrong symbols for THOIFNET_TEST=$Isolated" }
    return $result.Items
}

$release=Get-Inputs $false
$isolated=Get-Inputs $true
$tests=@(Get-ChildItem -LiteralPath $source -File -Filter '*Test.cs')
if(!$tests.Count -or !$release.Compile.Count) { throw 'Missing plugin sources' }
if($release.Compile.Identity -like '*Test.cs') { throw 'Test code included in the release plugin' }
$expected=@($release.Compile.FullPath)+$tests.FullName
$difference=Compare-Object $expected $isolated.Compile.FullPath
if($difference) { throw "Unexpected plugin compile items: $($difference.InputObject -join ', ')" }

$build=Get-Content -LiteralPath (Join-Path $root 'docs/test-results/2.0.9/build.json') -Raw | ConvertFrom-Json -AsHashtable
$art=@($build.Sources.Keys | Where-Object { $_ -like 'src/THOIFNet/Art/*' })
if(($art -like '*.rgba').Count -ne 2) { throw 'Expected both player arrows' }
foreach($inputs in $release,$isolated) {
    $resources=@($inputs.EmbeddedResource | ForEach-Object {
        [IO.Path]::GetRelativePath($root,$_.FullPath).Replace('\','/')
    })
    if(Compare-Object $art $resources -CaseSensitive) { throw 'Embedded resources differ from the pinned art set' }
}
foreach($path in $art) {
    $file=Get-Item -LiteralPath (Join-Path $root $path)
    if($file.Extension -eq '.rgba' -and $file.Length -ne 96 * 56 * 4) { throw "Bad arrow dimensions: $path" }
    if((Get-FileHash -LiteralPath $file.FullName).Hash -ne $build.Sources[$path]) { throw "Changed embedded art: $path" }
}
Write-Output "Plugin inputs verified. $($tests.Count) isolated sources, $($art.Count) embedded assets."
