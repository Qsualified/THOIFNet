param(
    [switch]$UseGhc
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

function Clone-PinnedRepo {
    param(
        [string]$RepoSlug,
        [string]$Destination,
        [string]$Branch
    )
    if ($UseGhc) {
        ghc clone $RepoSlug $Destination --depth 1 --branch $Branch --partial
        if ($LASTEXITCODE -ne 0) { throw "ghc clone $RepoSlug failed" }
    } else {
        $url = "https://github.com/$RepoSlug.git"
        git -c core.autocrlf=false -c core.eol=lf clone --depth 1 --branch $Branch --filter=blob:none $url $Destination
        if ($LASTEXITCODE -ne 0) { throw "git clone $url (branch/tag $Branch) failed" }
    }
}

if ($UseGhc) {
    ghc doctor --json
    if ($LASTEXITCODE -ne 0) { throw 'ghc doctor failed' }
    ghc probe --json
    if ($LASTEXITCODE -ne 0) { throw 'ghc probe failed' }
} elseif (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw 'git is required on PATH to fetch vendor dependencies'
}

$vendor = Join-Path $root 'vendor\LiteNetLib'
if (-not (Test-Path -LiteralPath (Join-Path $vendor 'LiteNetLib\NetManager.cs'))) {
    Clone-PinnedRepo -RepoSlug 'RevenantX/LiteNetLib' -Destination $vendor -Branch '2.1.5'
}

# The downloader verifies the pinned ZIP SHA-256 before saving or extracting it.
$pyArgs = @((Join-Path $PSScriptRoot 'bootstrap-deps.py'))
if ($UseGhc) { $pyArgs += '--use-ghc' }
python @pyArgs
if ($LASTEXITCODE -ne 0) { throw 'BepInEx download or checksum verification failed' }

$doorstop = Join-Path $root 'vendor\UnityDoorstop'
if (-not (Test-Path -LiteralPath (Join-Path $doorstop 'xmake.lua'))) {
    $doorstopVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'third-party-manifest.json') -Raw | ConvertFrom-Json).UnityDoorstop.version
    Clone-PinnedRepo -RepoSlug 'NeighTools/UnityDoorstop' -Destination $doorstop -Branch "v$doorstopVersion"
    # Keep the tagged bytes even when Git for Windows defaults to CRLF checkout.
    git -C $doorstop -c core.autocrlf=false -c core.eol=lf checkout-index --force --all
    if ($LASTEXITCODE -ne 0) { throw 'Doorstop pinned source checkout failed' }
}
