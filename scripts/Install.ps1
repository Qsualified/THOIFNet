[CmdletBinding(DefaultParameterSetName='GamePath')]
param(
    [Parameter(Mandatory=$true,ParameterSetName='GamePath')][string]$GamePath,
    [Parameter(Mandatory=$true,ParameterSetName='Installer')][string]$InstallerPath
)
$ErrorActionPreference='Stop'
$packageRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$plugin=Join-Path $packageRoot 'plugin'
$assemblyHash='3d75ea6939c9c939a94ca8024fae29ed31d0594e90fb52d4cbe3b3b84824a7bb'

function Get-GameAssembly([string]$Root) {
    if(-not(Test-Path -LiteralPath (Join-Path $Root 'UnityPlayer.dll') -PathType Leaf)) {return}
    foreach($dataDir in Get-ChildItem -LiteralPath $Root -Directory -Filter '*_Data') {
        $assembly=Join-Path $dataDir.FullName 'Managed\Assembly-CSharp.dll'
        if(Test-Path -LiteralPath $assembly -PathType Leaf) {return $assembly}
    }
}

function Find-SteamGame {
    $steamRoots=@(
        foreach($key in @('HKCU:\Software\Valve\Steam','HKLM:\SOFTWARE\WOW6432Node\Valve\Steam','HKLM:\SOFTWARE\Valve\Steam')) {
            if(Test-Path -LiteralPath $key) {
                $steam=Get-ItemProperty -LiteralPath $key
                $steam.SteamPath
                $steam.InstallPath
            }
        }
        foreach($drive in [IO.DriveInfo]::GetDrives() | Where-Object {$_.DriveType -eq 'Fixed' -and $_.IsReady}) {
            foreach($path in @('Program Files (x86)\Steam','Program Files\Steam','Steam','SteamLibrary','Games\Steam','Games\SteamLibrary')) {
                Join-Path $drive.RootDirectory.FullName $path
            }
        }
    )
    $libraries=@(
        foreach($steamRoot in $steamRoots | Where-Object {$_} | Select-Object -Unique) {
            if(-not(Test-Path -LiteralPath $steamRoot -PathType Container)) {continue}
            $steamRoot
            $vdf=Join-Path $steamRoot 'steamapps\libraryfolders.vdf'
            if(Test-Path -LiteralPath $vdf -PathType Leaf) {
                # Modern libraries use "path"; older VDFs store the path under a numeric key.
                foreach($entry in [regex]::Matches([IO.File]::ReadAllText($vdf),'(?m)^\s*"(?:path|\d+)"[ \t]+"([^"\r\n]+)"')) {
                    $library=$entry.Groups[1].Value.Replace('\\','\')
                    if($library -match '^(?:[a-z]:[\\/]|\\\\)') {$library}
                }
            }
        }
    )
    foreach($library in $libraries | Select-Object -Unique) {
        if(-not(Test-Path -LiteralPath $library -PathType Container)) {continue}
        $common=Join-Path $library 'steamapps\common'
        if(-not(Test-Path -LiteralPath $common -PathType Container)) {continue}
        foreach($directory in Get-ChildItem -LiteralPath $common -Directory) {
            # \s also matches the non-breaking spaces in Steam's installed directory name.
            if($directory.Name -notmatch '东方冰之勇者记|Touhou\s+Hero\s+of\s+Ice\s+Fairy') {continue}
            $assembly=Get-GameAssembly $directory.FullName
            if($assembly -and (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -eq $assemblyHash) {
                return $directory.FullName
            }
        }
    }
}

function Read-InstallerInput([string]$Prompt) {
    Write-Host $Prompt -NoNewline
    [Console]::ReadLine()
}

function Select-GameDirectory([string]$Current) {
    if([Environment]::UserInteractive -and -not [Console]::IsInputRedirected) {
        Add-Type -AssemblyName System.Windows.Forms
        $dialog=New-Object System.Windows.Forms.FolderBrowserDialog
        try {
            $dialog.Description='请选择《东方冰之勇者记》游戏 EXE 所在的文件夹'
            $dialog.ShowNewFolderButton=$false
            if($Current) {$dialog.SelectedPath=$Current}
            if($dialog.ShowDialog() -eq 'OK') {return $dialog.SelectedPath}
        } catch [InvalidOperationException],[Runtime.InteropServices.COMException] {
            Write-Host ('无法打开文件夹选择窗口，请手动输入路径。'+$_.Exception.Message)
        } finally {
            $dialog.Dispose()
        }
    }
    $entered=Read-InstallerInput '请粘贴游戏 EXE 所在目录，或输入 0 退出：'
    if($null -ne $entered -and $entered.Trim() -ne '0') {return $entered.Trim().Trim('"')}
}

$interactive=$PSCmdlet.ParameterSetName -eq 'Installer'
if($interactive) {
    [Console]::InputEncoding=[Text.Encoding]::UTF8
    $release=[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $plugin 'THOIFNet.dll')).FileVersion
    $release='v'+([version]$release).ToString(3)
    $candidate=[IO.Path]::GetDirectoryName($InstallerPath)
    if(-not(Test-Path -LiteralPath (Join-Path $candidate 'UnityPlayer.dll') -PathType Leaf)) {
        $candidate=Find-SteamGame
        if(-not $candidate) {Write-Host '没有自动找到受支持的 Steam 游戏目录。'}
    }
    while($true) {
        if($null -eq $candidate) {
            $candidate=Select-GameDirectory $gameRoot
            if($null -eq $candidate) {Write-Host '已取消安装。'; return}
        }
        $assembly=if($candidate -and (Test-Path -LiteralPath $candidate -PathType Container)) {Get-GameAssembly $candidate}
        if(-not $assembly) {
            Write-Host '该目录没有完整的游戏文件。请在 Steam 中右键游戏 → 管理 → 浏览本地文件。' -ForegroundColor Yellow
        } elseif((Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -ne $assemblyHash) {
            Write-Host '该目录的游戏版本不受支持。需要 Steam BuildID 23940636 / 游戏 1.0.91。' -ForegroundColor Yellow
        } else {
            $gameRoot=(Resolve-Path -LiteralPath $candidate).Path
            Write-Host ('游戏目录：'+$gameRoot) -ForegroundColor Cyan
            $oldMod=Join-Path $gameRoot 'BepInEx\plugins\THOIFNet\THOIFNet.dll'
            $oldLibrary=Join-Path $gameRoot 'BepInEx\plugins\THOIFNet\LiteNetLib.dll'
            $mode=if(Test-Path -LiteralPath $oldMod -PathType Leaf) {
                if((Get-FileHash -LiteralPath $oldMod -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath (Join-Path $plugin 'THOIFNet.dll') -Algorithm SHA256).Hash) {
                    "重新安装 $release"
                } else {"检测到旧版 THOIFNet，将覆盖升级至 $release"}
            } elseif(Test-Path -LiteralPath $oldLibrary -PathType Leaf) {"检测到旧版 THOIFNet，将覆盖升级至 $release"}
            else {"全新安装 $release"}
            Write-Host $mode -ForegroundColor Cyan
            do {
                $choice=Read-InstallerInput '按回车开始安装，输入 C 重选目录，输入 0 退出：'
                if($null -eq $choice -or $choice.Trim() -eq '0') {Write-Host '已取消安装。'; return}
                $choice=$choice.Trim()
            } while($choice -notin @('','C'))
            if($choice -eq '') {break}
        }
        $candidate=$null
    }
} else {
    $gameRoot=(Resolve-Path -LiteralPath $GamePath).Path
    $assembly=Get-GameAssembly $gameRoot
    if(-not $assembly) {throw '没有找到完整的游戏文件。请选择游戏 EXE 所在的安装目录。'}
    if((Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -ne $assemblyHash) {
        throw '不支持当前游戏版本。此安装包适用于 Steam BuildID 23940636 / 游戏 1.0.91。'
    }
}

$dataName=[IO.Directory]::GetParent($assembly).Parent.Name
$gameName=$dataName.Substring(0,$dataName.Length-5)
while(Get-Process | Where-Object {$_.ProcessName -eq $gameName}) {
    if(-not $interactive) {throw '游戏正在运行。请完全退出游戏后重新安装，Steam 可以保持运行。'}
    do {
        $choice=Read-InstallerInput '游戏正在运行。请完全退出游戏后按回车重新检测，Steam 可以保持运行。输入 0 取消：'
        if($null -eq $choice -or $choice.Trim() -eq '0') {Write-Host '已取消安装。'; return}
    } while($choice.Trim() -ne '')
}

$runtime=Join-Path $packageRoot 'runtime'
$existing=Join-Path $gameRoot 'BepInEx\core\BepInEx.dll'
$proxy=Join-Path $gameRoot 'winhttp.dll'
$versionProxy=Join-Path $gameRoot 'version.dll'
$doorstopConfig=Join-Path $gameRoot 'doorstop_config.ini'
if(Test-Path -LiteralPath $existing) {
    $version=[Reflection.AssemblyName]::GetAssemblyName($existing).Version
    if($version.Major -ne 5) {throw '检测到不兼容的加载器。THOIFNet 需要 BepInEx 5，请先检查现有 Mod。'}
    $proxyHash=(Get-FileHash -LiteralPath (Join-Path $runtime 'winhttp.dll') -Algorithm SHA256).Hash
    if(Test-Path -LiteralPath $proxy) {
        if((Get-FileHash -LiteralPath $proxy -Algorithm SHA256).Hash -ne $proxyHash) {
            throw '检测到未知的 winhttp.dll。为避免覆盖其他加载器，安装已停止，请先检查现有 Mod。'
        }
    } else {
        # This UnityPlayer also imports VERSION.dll. The bundled Doorstop exports both proxy APIs.
        if(-not (Test-Path -LiteralPath $versionProxy -PathType Leaf) -or
           (Get-FileHash -LiteralPath $versionProxy -Algorithm SHA256).Hash -ne $proxyHash) {
            throw '检测到 BepInEx 5 缺少 winhttp.dll，且无法确认其他有效的启动方式。安装已停止，请先检查现有加载器。'
        }
    }
    if(-not (Test-Path -LiteralPath $doorstopConfig -PathType Leaf)) {throw '缺少 Doorstop 配置文件。'}
    # Read the same section, quoting and defaults as the Windows Doorstop loader.
    if(-not ('THOIFNet.DoorstopIni' -as [type])) {
        Add-Type -Namespace THOIFNet -Name DoorstopIni -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
public static extern uint GetPrivateProfileString(string section, string key, string fallback,
    System.Text.StringBuilder value, uint size, string path);
"@
    }
    $value=New-Object Text.StringBuilder 32768
    [void][THOIFNet.DoorstopIni]::GetPrivateProfileString('General','enabled','true',$value,$value.Capacity,$doorstopConfig)
    if($value.ToString() -ne 'true') {throw 'Doorstop 配置未启用。'}
    [void][THOIFNet.DoorstopIni]::GetPrivateProfileString('General','target_assembly','Doorstop.dll',$value,$value.Capacity,$doorstopConfig)
    $preloader=[IO.Path]::Combine($gameRoot,$value.ToString())
    if(-not (Test-Path -LiteralPath $preloader -PathType Leaf)) {throw 'Doorstop 指定的预加载程序集不存在。'}
    $preloaderAssembly=[Reflection.AssemblyName]::GetAssemblyName($preloader)
    if($preloaderAssembly.Name -ne 'BepInEx.Preloader' -or $preloaderAssembly.Version.Major -ne 5) {
        throw 'Doorstop 的启动目标必须是 BepInEx 5 预加载程序集。'
    }
} else {
    if(Test-Path -LiteralPath $proxy) {throw '检测到已有的 winhttp.dll。为避免覆盖其他加载器，安装已停止，请先检查现有 Mod。'}
    if((Test-Path -LiteralPath $versionProxy) -or (Test-Path -LiteralPath $doorstopConfig)) {
        throw '检测到已有的 version.dll 或 Doorstop 配置。请先检查现有加载器，安装已停止。'
    }
    foreach($item in Get-ChildItem -LiteralPath $runtime -Force) {Copy-Item -LiteralPath $item.FullName -Destination $gameRoot -Recurse -Force}
}
$destination=Join-Path $gameRoot 'BepInEx\plugins\THOIFNet'
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$names=@('THOIFNet.dll','LiteNetLib.dll')
$staging=Join-Path $destination ('.install-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
$replaced=@()
try {
    foreach($name in $names) {Copy-Item -LiteralPath (Join-Path $plugin $name) -Destination $staging}
    foreach($name in $names) {
        $target=Join-Path $destination $name
        $incoming=Join-Path $staging $name
        $backup=$incoming+'.old'
        if(Test-Path -LiteralPath $target -PathType Leaf) {[IO.File]::Replace($incoming,$target,$backup)}
        else {[IO.File]::Move($incoming,$target)}
        $replaced+=$name
    }
} catch {
    foreach($name in $replaced) {
        $target=Join-Path $destination $name
        $backup=(Join-Path $staging $name)+'.old'
        if(Test-Path -LiteralPath $backup) {[IO.File]::Replace($backup,$target,[NullString]::Value)}
        else {Remove-Item -LiteralPath $target}
    }
    throw
} finally {
    # Keep any .old file if rollback itself fails.
    foreach($name in $names) {
        $incoming=Join-Path $staging $name
        if(Test-Path -LiteralPath $incoming) {Remove-Item -LiteralPath $incoming}
        if($replaced.Count -eq $names.Count -and (Test-Path -LiteralPath ($incoming+'.old'))) {
            Remove-Item -LiteralPath ($incoming+'.old')
        }
    }
    if(-not (Get-ChildItem -LiteralPath $staging -Force)) {Remove-Item -LiteralPath $staging}
}
Write-Output ('插件已安装到：'+$destination)
Write-Host '安装完成！从 Steam 或直接启动游戏都会加载插件。' -ForegroundColor Green
Write-Output '双方须安装同一份协议 29 构建，原配对档可继续使用。旧启动参数 --thoifnet-force 可保留。'
Write-Output '玩单人请进「勇者模式 → 单人游戏」。入房后需先离房才能看到单人游戏。'
Write-Output '双方从主菜单「勇者模式」进入联机页，用 IP 或域名及 UDP 端口建房和加入。'
Write-Output '双方准备后 3 秒进入首营。房主须先在单人剧情中解锁勇者模式。'
Write-Output 'Boss 战合作：在首营与地图仪交互，队友接受邀请后就地打开罗盘。'
