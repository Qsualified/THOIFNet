param(
    [Parameter(Mandatory)][string]$GamePath,
    [Parameter(Mandatory)][string]$Worktree,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$Worktree=[IO.Path]::GetFullPath($Worktree)
$Output=[IO.Path]::GetFullPath($Output)
$game=(Resolve-Path -LiteralPath $GamePath).Path
$managed=Join-Path (Get-ChildItem -LiteralPath $game -Directory -Filter '*_Data' | Select-Object -First 1).FullName 'Managed'
$core=(Resolve-Path -LiteralPath (Join-Path $root '.cache/bepinex/BepInEx/core')).Path
git -C $root worktree add --detach $Worktree 9a0dc1dbbfa728a5c70358866bc45deed38ee0ce
if($LASTEXITCODE) {throw 'Could not stage the WP0 source'}
git -C $Worktree -c core.whitespace=cr-at-eol apply (Join-Path $PSScriptRoot 'fixtures/wp0-gate8.patch')
if($LASTEXITCODE) {throw 'Could not apply the exact WP0 test fixture'}

# Use the checked-out vendor object store. The baseline uses its own pinned gitlink.
$vendor=Join-Path $Worktree 'vendor/LiteNetLib'
$revision=git -C $Worktree rev-parse HEAD:vendor/LiteNetLib
git clone --shared --no-checkout (Join-Path $root 'vendor/LiteNetLib') $vendor
if($LASTEXITCODE) {throw 'Could not stage the local LiteNetLib object store'}
git -C $vendor checkout --detach $revision
if($LASTEXITCODE) {throw 'The baseline LiteNetLib revision is missing locally'}

dotnet build (Join-Path $Worktree 'src/THOIFNet/THOIFNet.csproj') -c Release --nologo -t:Rebuild -p:THOIFNET_TEST=true "-p:GameManaged=$managed" "-p:BepInExCore=$core" -o $Output
if($LASTEXITCODE) {throw 'WP0 build failed'}
