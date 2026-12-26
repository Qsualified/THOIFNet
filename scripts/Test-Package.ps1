[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$GamePath,[string]$UpgradeFromArchive,[switch]$StartPackagedRuntime,[string]$UpgradeFromGameAssembly)

$ErrorActionPreference='Stop'
$root=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source=(Resolve-Path -LiteralPath $GamePath).Path
$version=([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).SelectSingleNode('//Version').InnerText.Trim()
$release=Join-Path $root "artifacts/$version"
$archive=Join-Path $release "THOIFNet-$version-win64.zip"
$cmd=Join-Path $release 'Install-THOIFNet.cmd'
$evidence=Get-Content -LiteralPath (Join-Path $root "docs/test-results/$version/build.json") -Raw | ConvertFrom-Json
$production=$evidence.Build | Where-Object {$_.Mode -eq 'default'}
$expected=@{'THOIFNet.dll'=$evidence.ModSha256; 'LiteNetLib.dll'=$production.LiteNetLibSha256}

$data=Get-ChildItem -LiteralPath $source -Directory -Filter '*_Data' | Select-Object -First 1
$gameAssembly=Join-Path $data.FullName 'Managed/Assembly-CSharp.dll'
if((Get-FileHash -LiteralPath $gameAssembly -Algorithm SHA256).Hash -ne $evidence.VerifiedGameAssemblySha256) {
    throw 'Source game fixture has the wrong Assembly-CSharp.dll'
}
$app=[IO.File]::ReadAllLines((Join-Path $data.FullName 'app.info'))
$saveRoot=Join-Path $env:USERPROFILE ('AppData/LocalLow/'+$app[0]+'/'+$app[1])
$stage=Join-Path $root ('.cache/package-check-'+[Guid]::NewGuid().ToString('N'))
$package=Join-Path $stage 'package'
$downloads=Join-Path $stage 'Downloads 中文 [离线] & !'
$temp=Join-Path $stage 'temp'
New-Item -ItemType Directory -Path $package,$downloads,$temp | Out-Null
$pluginPath='BepInEx/plugins/THOIFNet'
$newLine=[Environment]::NewLine

function New-GameFixture([string]$Name,[switch]$FullRuntime) {
    $game=Join-Path $stage $Name
    if($FullRuntime) {
        New-Item -ItemType Directory -Path $game | Out-Null
        foreach($folder in @($data.Name,'MonoBleedingEdge','D3D12')) {
            New-Item -ItemType Junction -Path (Join-Path $game $folder) -Target (Join-Path $source $folder) | Out-Null
        }
        $exe=Get-ChildItem -LiteralPath $source -File -Filter '*.exe' | Where-Object Name -NotLike 'Unity*' | Select-Object -First 1
        Copy-Item -LiteralPath $exe.FullName -Destination $game
    } else {
        $managed=Join-Path $game ($data.Name+'/Managed')
        New-Item -ItemType Directory -Path $managed -Force | Out-Null
        Copy-Item -LiteralPath $gameAssembly -Destination $managed
    }
    Copy-Item -LiteralPath (Join-Path $source 'UnityPlayer.dll') -Destination $game
    return $game
}

function Invoke-OfflineSetup([string]$Installer,[string]$InputText,[string]$Name) {
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.FileName=$env:ComSpec
    $start.Arguments='/d /v:off /c ""'+$Installer+'""'
    $start.WorkingDirectory=$stage
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $start.RedirectStandardInput=$true
    $start.RedirectStandardOutput=$true
    $start.RedirectStandardError=$true
    $start.StandardOutputEncoding=[Text.Encoding]::UTF8
    $start.StandardErrorEncoding=[Text.Encoding]::UTF8
    $start.EnvironmentVariables['TMP']=$temp
    $start.EnvironmentVariables['TEMP']=$temp
    $process=[Diagnostics.Process]::Start($start)
    try {
        $output=$process.StandardOutput.ReadToEndAsync()
        $errors=$process.StandardError.ReadToEndAsync()
        $inputBytes=[Text.Encoding]::UTF8.GetBytes($InputText)
        $process.StandardInput.BaseStream.Write($inputBytes,0,$inputBytes.Length)
        $process.StandardInput.Close()
        if(-not $process.WaitForExit(60000)) {
            $process.Kill()
            throw ('Offline setup timed out: '+$Name)
        }
        $log=$output.Result+$errors.Result
        $logPath=Join-Path $stage ($Name+'.log')
        $log | Set-Content -LiteralPath $logPath -Encoding utf8
        if($process.ExitCode -ne 0) {throw ('Offline setup failed: '+$logPath+$newLine+$log)}
        if(Get-ChildItem -LiteralPath $temp -Force) {throw 'Installer did not clean up the extracted payload'}
        return $log
    } finally {
        $process.Dispose()
    }
}

function Assert-Installed([string]$Game) {
    foreach($name in $expected.Keys) {
        $installed=Join-Path $Game ($pluginPath+'/'+$name)
        if((Get-FileHash -LiteralPath $installed -Algorithm SHA256).Hash -ne $expected[$name]) {
            throw ('Installed DLL differs from the final production build: '+$installed)
        }
    }
}

$locks=@()
$before=[ordered]@{}
$runtimeLog=$null
try {
    foreach($file in Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | Sort-Object Name) {
        $locks+=[IO.File]::Open($file.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $before[$file.Name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    if(($before.Keys -join ',') -ne 'Save1.xml,Save2.xml,Save3.xml,Save4.xml') {throw 'Expected four formal Save XML files'}
    $before | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'formal-saves-before.json') -Encoding utf8

    Expand-Archive -LiteralPath $archive -DestinationPath $package
    $installer=Join-Path $package 'scripts/Install.ps1'
    $uninstaller=Join-Path $package 'scripts/Uninstall.ps1'
    $externalCmd=Join-Path $downloads 'Install-THOIFNet.cmd'
    Copy-Item -LiteralPath $cmd -Destination $externalCmd

    # Discovery is read-only on the real Steam library. C redirects installation to a private fixture.
    $outside=New-GameFixture 'game 中文 [外部安装] & !'
    $log=Invoke-OfflineSetup $externalCmd ('C'+$newLine+'"'+$outside+'"'+$newLine+$newLine) 'outside-discovery-and-install'
    if($log -notmatch '游戏目录：([^\r\n]+)' -or $Matches[1] -eq $outside -or
       $log -notmatch [regex]::Escape('游戏目录：'+$outside) -or $log -notmatch "全新安装 v$([regex]::Escape($version))") {
        throw 'The outside installer did not auto-detect a Steam directory and install in the selected fresh fixture'
    }
    Assert-Installed $outside

    $inside=New-GameFixture 'game 中文 [游戏内安装] & !' -FullRuntime:$StartPackagedRuntime
    $insideCmd=Join-Path $inside 'Install-THOIFNet.cmd'
    Copy-Item -LiteralPath $cmd -Destination $insideCmd
    $log=Invoke-OfflineSetup $insideCmd $newLine 'inside-fresh'
    if($log -notmatch [regex]::Escape('游戏目录：'+$inside) -or $log -notmatch "全新安装 v$([regex]::Escape($version))") {
        throw 'The installer did not use the adjacent game directory for a fresh install'
    }
    Assert-Installed $inside
    if($StartPackagedRuntime) {
        # Native startup decrypts saves in place. Launch the installed production
        # DLL with the companion driver redirecting save access to fixture copies.
        $copies=Join-Path $inside 'PackagedStartupSaves'
        New-Item -ItemType Directory -Path $copies | Out-Null
        foreach($name in $before.Keys) {Copy-Item -LiteralPath (Join-Path $saveRoot $name) -Destination $copies}
        $driverProject=Join-Path $root 'tools/ValidationDriver/ValidationDriver.csproj'
        $managed=Join-Path $data.FullName 'Managed'
        dotnet build $driverProject -c Release --nologo "-p:GameManaged=$managed"
        if($LASTEXITCODE) {throw 'Could not build the packaged startup save guard'}
        $driver=Join-Path $root 'tools/ValidationDriver/bin/Release/netstandard2.1/THOIFNet.ValidationDriver.dll'
        Copy-Item -LiteralPath $driver -Destination (Join-Path $inside 'BepInEx/plugins')
        $exe=Get-ChildItem -LiteralPath $inside -File -Filter '*.exe' | Select-Object -First 1
        $runtimeLog=Join-Path $stage 'packaged-runtime.log'
        $launch=[Diagnostics.ProcessStartInfo]::new()
        $launch.FileName=$exe.FullName
        $launch.WorkingDirectory=$inside
        $launch.UseShellExecute=$false
        $launch.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
        $launch.Arguments='--thoifnet-packaged-startup -screen-fullscreen 0 -logFile "'+$runtimeLog+'"'
        $process=[Diagnostics.Process]::Start($launch)
        try {
            $deadline=[DateTime]::UtcNow.AddSeconds(90)
            $loaded='THOIFNet '+$version+' loaded'
            do {
                Start-Sleep -Milliseconds 500
                $log=if(Test-Path -LiteralPath $runtimeLog) {Get-Content -LiteralPath $runtimeLog -Raw -Encoding utf8}
                if($process.HasExited -or $log -match 'PATCHFAIL|Failed to load.*THOIFNet|Sharing violation.*Save[1-4]\.xml') {
                    throw "Packaged game stopped during startup; see $runtimeLog"
                }
                $ready=$log -match [regex]::Escape($loaded) -and $log -match 'Patches applied in' -and
                    $log -match 'PACKAGED STARTUP save isolation ready' -and $log -match 'PACKAGED STARTUP main menu ready'
            } until($ready -or [DateTime]::UtcNow -ge $deadline)
            if(!$ready) {throw "Packaged game did not reach the main menu; see $runtimeLog"}
        } finally {
            if(!$process.HasExited) {
                if(!$process.CloseMainWindow() -or !$process.WaitForExit(5000)) {$process.Kill();$process.WaitForExit()}
            }
            $process.Dispose()
        }
        Assert-Installed $inside
    }

    $upgrade=New-GameFixture 'game 中文 [覆盖升级] & !'
    $old=Join-Path $upgrade $pluginPath
    $priorVersion=$null
    if($UpgradeFromArchive) {
        $prior=Join-Path $stage 'prior-release'
        Expand-Archive -LiteralPath $UpgradeFromArchive -DestinationPath $prior
        # The previous installer checks the previous Steam build. Only this fixture
        # contains a private copy of the game assembly, never a runtime junction.
        if($UpgradeFromGameAssembly) {
            $upgradeAssembly=Join-Path $upgrade ($data.Name+'/Managed/Assembly-CSharp.dll')
            Copy-Item -LiteralPath $UpgradeFromGameAssembly -Destination $upgradeAssembly -Force
        }
        & (Join-Path $prior 'scripts/Install.ps1') -GamePath $upgrade
        if($UpgradeFromGameAssembly) {
            Copy-Item -LiteralPath $gameAssembly -Destination $upgradeAssembly -Force
        }
        $priorVersion=[Reflection.AssemblyName]::GetAssemblyName((Join-Path $old 'THOIFNet.dll')).Version.ToString(3)
        if([version]$priorVersion -ge [version]$version) {throw 'The upgrade fixture must contain an older release'}
    } else {
        # 0.5.4 and 0.5.5 used this BepInEx 5 / Doorstop layout.
        foreach($item in Get-ChildItem -LiteralPath (Join-Path $package 'runtime') -Force) {
            Copy-Item -LiteralPath $item.FullName -Destination $upgrade -Recurse -Force
        }
        New-Item -ItemType Directory -Path $old -Force | Out-Null
        foreach($name in $expected.Keys) {
            [IO.File]::WriteAllText((Join-Path $old $name),'simulated 0.5.5 '+$name)
        }
    }
    $keep=[ordered]@{
        'BepInEx/plugins/OtherMod/OtherMod.dll'='third-party plugin'
        'BepInEx/config/OtherMod.cfg'='third-party config'
        'BepInEx/config/org.dongfang.thoifnet.cfg'='existing THOIFNet config'
        'BepInEx/config/THOIFNet-Hero/identity'='player identity'
        'BepInEx/config/THOIFNet-Hero/players.pair'='pair data'
        'BepInEx/config/THOIFNet-Hero/players.pair.bak'='pair backup'
    }
    $preserved=[ordered]@{}
    foreach($relative in $keep.Keys) {
        $file=Join-Path $upgrade $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $file) -Force | Out-Null
        [IO.File]::WriteAllText($file,$keep[$relative])
        $preserved[$relative]=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    }
    foreach($relative in @('BepInEx/core/BepInEx.dll','doorstop_config.ini','winhttp.dll')) {
        $preserved[$relative]=(Get-FileHash -LiteralPath (Join-Path $upgrade $relative) -Algorithm SHA256).Hash
    }
    $upgradeCmd=Join-Path $upgrade 'Install-THOIFNet.cmd'
    Copy-Item -LiteralPath $cmd -Destination $upgradeCmd
    $log=Invoke-OfflineSetup $upgradeCmd $newLine 'upgrade-from-055-layout'
    if($log -notmatch "检测到旧版 THOIFNet，将覆盖升级至 v$([regex]::Escape($version))") {throw 'Setup did not announce the upgrade'}
    Assert-Installed $upgrade
    foreach($relative in $preserved.Keys) {
        if((Get-FileHash -LiteralPath (Join-Path $upgrade $relative) -Algorithm SHA256).Hash -ne $preserved[$relative]) {
            throw ('Upgrade changed '+$relative)
        }
    }

    & $uninstaller -GamePath $upgrade
    if(Test-Path -LiteralPath $old) {throw 'Uninstall left the THOIFNet plugin directory'}
    foreach($relative in $preserved.Keys) {
        if((Get-FileHash -LiteralPath (Join-Path $upgrade $relative) -Algorithm SHA256).Hash -ne $preserved[$relative]) {
            throw ('Uninstall changed '+$relative)
        }
    }

    $log=Invoke-OfflineSetup $upgradeCmd ('0'+$newLine) 'cancel'
    if($log -notmatch '已取消安装' -or (Test-Path -LiteralPath $old)) {throw 'Cancel installed files'}
    & $installer -GamePath $upgrade
    Assert-Installed $upgrade

    $alternate=New-GameFixture 'alternate-doorstop-proxy'
    Copy-Item -LiteralPath (Join-Path $package 'runtime/BepInEx') -Destination $alternate -Recurse
    Copy-Item -LiteralPath (Join-Path $package 'runtime/doorstop_config.ini') -Destination $alternate
    Add-Content -LiteralPath (Join-Path $alternate 'doorstop_config.ini') -Value '# local comment'
    $alternateProxy=Join-Path $alternate 'version.dll'
    Copy-Item -LiteralPath (Join-Path $package 'runtime/winhttp.dll') -Destination $alternateProxy
    $alternateHash=(Get-FileHash -LiteralPath $alternateProxy -Algorithm SHA256).Hash
    & $installer -GamePath $alternate
    Assert-Installed $alternate
    if((Test-Path -LiteralPath (Join-Path $alternate 'winhttp.dll')) -or
       (Get-FileHash -LiteralPath $alternateProxy -Algorithm SHA256).Hash -ne $alternateHash) {
        throw 'Installer modified the recognized alternate loader'
    }

    foreach($proxyName in 'winhttp.dll','version.dll') {
        $fixture=New-GameFixture ('disabled-'+$proxyName)
        Copy-Item -LiteralPath (Join-Path $package 'runtime/BepInEx') -Destination $fixture -Recurse
        Copy-Item -LiteralPath (Join-Path $package 'runtime/winhttp.dll') -Destination (Join-Path $fixture $proxyName)
        $ini=Join-Path $fixture 'doorstop_config.ini'
        foreach($setting in 'disabled','missing-target') {
            $enabled=if($setting -eq 'disabled') {'false'} else {'true'}
            [IO.File]::WriteAllLines($ini,@('[General]',"enabled=$enabled",'target_assembly=missing.dll'))
            $expectedError=if($setting -eq 'disabled') {'未启用'} else {'不存在'}
            try {& $installer -GamePath $fixture;throw 'Invalid Doorstop configuration accepted'}
            catch {if($_.Exception.Message -notmatch $expectedError) {throw}}
            if(Test-Path -LiteralPath (Join-Path $fixture $pluginPath)) {throw 'Rejected setup wrote the plugin'}
        }
    }

    $rejectionCases=@(
        @{Name='unsupported-game'; Relative=$data.Name+'/Managed/Assembly-CSharp.dll'; Error='不支持当前游戏版本'},
        @{Name='unknown-winhttp'; Relative='winhttp.dll'; Error='未知的 winhttp.dll'},
        @{Name='incompatible-loader'; Relative='BepInEx/core/BepInEx.dll'; Error='不兼容的加载器'},
        @{Name='missing-winhttp'; Relative='BepInEx/core/BepInEx.dll'; Error='缺少 winhttp.dll'},
        @{Name='unknown-alternate-proxy'; Relative='version.dll'; Error='无法确认其他有效的启动方式'}
    )
    foreach($case in $rejectionCases) {
        $fixture=New-GameFixture $case.Name
        $target=Join-Path $fixture $case.Relative
        if($case.Name -ne 'unsupported-game') {
            Copy-Item -LiteralPath (Join-Path $package 'runtime/BepInEx') -Destination $fixture -Recurse
        }
        if($case.Name -eq 'incompatible-loader') {
            Copy-Item -LiteralPath (Join-Path $package 'plugin/THOIFNet.dll') -Destination $target -Force
        } elseif($case.Name -ne 'missing-winhttp') {[IO.File]::WriteAllText($target,$case.Name)}
        $hash=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
        $rejected=$false
        try {& $installer -GamePath $fixture}
        catch {
            if($_.Exception.Message -notmatch $case.Error) {throw}
            $rejected=$true
        }
        if(-not $rejected -or (Test-Path -LiteralPath (Join-Path $fixture $pluginPath)) -or
           (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash -or
           ($case.Name -in @('missing-winhttp','unknown-alternate-proxy') -and
            (Test-Path -LiteralPath (Join-Path $fixture 'winhttp.dll')))) {
            throw ('Installer did not leave rejected fixture untouched: '+$fixture)
        }
    }
} finally {
    try {
        $after=[ordered]@{}
        foreach($file in Get-ChildItem -LiteralPath $saveRoot -File -Filter 'Save*.xml' | Sort-Object Name) {
            $after[$file.Name]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
        $after | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'formal-saves-after.json') -Encoding utf8
        if(($before | ConvertTo-Json -Compress) -ne ($after | ConvertTo-Json -Compress)) {throw 'Formal saves changed'}
    } finally {
        foreach($lock in $locks) {$lock.Dispose()}
    }
}

$report=[ordered]@{
    Passed=$true; Stage=$stage; Version=$version; ModSha256=$expected['THOIFNet.dll']; LiteNetLibSha256=$expected['LiteNetLib.dll']
    OutsideSteamDiscoveryAndManualInstall=$true; InsideFreshInstall=$true
    UpgradeFrom055Layout=(-not $UpgradeFromArchive); UpgradeFromRelease=$priorVersion
    UninstallPreservedPluginsAndConfig=$true; NonInteractiveInstall=$true; Cancelled=$true
    UnsupportedBuildRejected=$true; UnknownWinhttpRejected=$true; IncompatibleLoaderRejected=$true
    MissingWinhttpRejected=$true; UnknownAlternateProxyRejected=$true; AlternateDoorstopProxyPreserved=$true
    AlternateProxyWithIniCommentPreserved=$true; DisabledLoadersRejected=$true; MissingTargetsRejected=$true
    FormalSaveFilesChecked=$before.Count; FormalSavesUnchanged=$true; PackagedRuntimeStarted=[bool]$runtimeLog
    PackagedRuntimeLogSha256=if($runtimeLog) {(Get-FileHash -LiteralPath $runtimeLog).Hash.ToLowerInvariant()}
    PackagedRuntimeSaveIsolation=if($runtimeLog) {'Validation driver redirected native writes to copies; the installed DLLs were verified unchanged'}
}
$report | ConvertTo-Json | Tee-Object -FilePath (Join-Path $stage 'report.json')
