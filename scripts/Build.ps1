param([string]$GamePath,[switch]$Package,[switch]$Test)
$ErrorActionPreference='Stop'
# -Test and -Package are mutually exclusive on purpose. Packaging reads src/THOIFNet/bin/Release,
# which only the production build writes; allowing both would have shipped whatever DLL happened to
# be left there, possibly a test build, while package.py's hash check still passed.
if($Test -and $Package) {throw '-Test builds the verification DLL into bin-test; run -Package from a separate production build.'}
# -Package only runs package.py against the DLL already in src/THOIFNet/bin/Release. It never writes
# GamePath.props and never invokes dotnet, so a stale or rebuilt tree is caught by package.py's
# provenance checks instead of being silently refreshed here.
if($Package) {
    python (Join-Path $PSScriptRoot 'package.py')
    if($LASTEXITCODE -ne 0) {throw 'Packaging failed'}
    return
}
if(-not $GamePath) {throw '-GamePath is required to build the mod: scripts/Build.ps1 -GamePath <game folder>'}
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$gameRoot=(Resolve-Path -LiteralPath $GamePath).Path
$dataDir=Get-ChildItem -LiteralPath $gameRoot -Directory -Filter '*_Data' | Select-Object -First 1
$managed=Join-Path $dataDir.FullName 'Managed'
if(-not(Test-Path -LiteralPath (Join-Path $managed 'Assembly-CSharp.dll'))) {throw 'Game managed assemblies not found'}
$xml=[Security.SecurityElement]::Escape($managed)
('<Project><PropertyGroup><GameManaged>'+ $xml +'</GameManaged></PropertyGroup></Project>') | Set-Content -LiteralPath (Join-Path $root 'GamePath.props') -Encoding utf8
# Test code is compiled only with -Test; the shipped DLL never contains it.
if($Test) {
    dotnet build (Join-Path $root 'src\THOIFNet\THOIFNet.csproj') -c Release --nologo -t:Rebuild -p:THOIFNET_TEST=true -o (Join-Path $root 'src\THOIFNet\bin-test')
} else {
    dotnet build (Join-Path $root 'src\THOIFNet\THOIFNet.csproj') -c Release --nologo -t:Rebuild -p:THOIFNET_TEST=false
}
if($LASTEXITCODE -ne 0) {throw 'Mod build failed'}
if($Test) {
    dotnet run --project (Join-Path $root 'tests\THOIFNet.Tests.csproj') -c Release --nologo -p:THOIFNET_TEST=true
    if($LASTEXITCODE -ne 0) {throw 'Protocol tests failed'}
}
