param([Parameter(Mandatory=$true)][string]$GamePath)
$ErrorActionPreference='Stop'
$gameRoot=(Resolve-Path -LiteralPath $GamePath).Path
$prefix=$gameRoot.TrimEnd([IO.Path]::DirectorySeparatorChar)+[IO.Path]::DirectorySeparatorChar
$pluginDir=[IO.Path]::GetFullPath((Join-Path $gameRoot 'BepInEx/plugins/THOIFNet'))
if(-not($pluginDir.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase))) {throw 'Unexpected uninstall target'}
foreach($relative in @('BepInEx','BepInEx/plugins','BepInEx/plugins/THOIFNet')) {
    $path=Join-Path $gameRoot $relative
    if(Test-Path -LiteralPath $path) {
        if(((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Plugin path contains a directory link; inspect it before uninstalling'
        }
    }
}
if(Test-Path -LiteralPath $pluginDir) {Remove-Item -LiteralPath $pluginDir -Recurse -Force}
Write-Output 'THOIFNet removed. Shared BepInEx runtime was preserved.'
