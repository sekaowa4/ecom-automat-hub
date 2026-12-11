param([string]$PackageSource='https://api.nuget.org/v3/index.json',[string]$BridgeExecutable,[string]$BridgeConfigDirectory)
$ErrorActionPreference='Stop'
$taskRoot=Split-Path $PSScriptRoot -Parent
$taskVersion='0.05'
Set-Location -LiteralPath $taskRoot
& "$PSScriptRoot\check.ps1"
if($LASTEXITCODE){throw '回归检查未通过，禁止发布'}
$taskNuGetConfig=Join-Path $taskRoot '.tools\appdata\NuGet\NuGet.Config'
$taskRestoreRootConfigDirectory=$taskRoot
if(Test-Path -LiteralPath $taskNuGetConfig){& "$PSScriptRoot\dotnet.ps1" restore server/Repricing.Api.csproj -r win-x64 --source $PackageSource '-p:NuGetAudit=false' "-p:RestoreRootConfigDirectory=$taskRestoreRootConfigDirectory" "-p:RestoreConfigFile=$taskNuGetConfig" --verbosity quiet}else{& "$PSScriptRoot\dotnet.ps1" restore server/Repricing.Api.csproj -r win-x64 --source $PackageSource '-p:NuGetAudit=false' "-p:RestoreRootConfigDirectory=$taskRestoreRootConfigDirectory" --verbosity quiet}
if($LASTEXITCODE){throw '发布依赖恢复失败'}
$taskDist=Join-Path $taskRoot "dist\MercadoRepricing-$taskVersion"
$taskAssetDir=Join-Path $taskDist 'wwwroot\assets'
if(Test-Path -LiteralPath $taskAssetDir){
    $taskExpectedAssets=@(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'server\wwwroot\assets') -File | ForEach-Object {$_.Name})
    $taskAssetPrefix=[IO.Path]::GetFullPath($taskAssetDir)+[IO.Path]::DirectorySeparatorChar
    Get-ChildItem -LiteralPath $taskAssetDir -File | ForEach-Object {
        $taskAssetPath=[IO.Path]::GetFullPath($_.FullName)
        if(!$taskAssetPath.StartsWith($taskAssetPrefix,[StringComparison]::OrdinalIgnoreCase)){throw '资源清理路径越界'}
        $taskSourceName=$_.Name -replace '\.(br|gz)$',''
        if($taskSourceName -notin $taskExpectedAssets){Remove-Item -LiteralPath $taskAssetPath -Force}
    }
}
& "$PSScriptRoot\dotnet.ps1" publish server/Repricing.Api.csproj -c Release -r win-x64 --self-contained true --no-restore -o $taskDist --verbosity quiet '-p:DebugType=None' '-p:DebugSymbols=false'
if($LASTEXITCODE){throw '程序发布失败'}
Copy-Item -LiteralPath (Join-Path $taskRoot 'samples') -Destination $taskDist -Recurse -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\同事使用说明.txt') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\混合调价使用说明.md') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\标签剪裁使用说明.md') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\箱唛裁切与标签预览.md') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\周末活动报名与验证日志.md') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\数据看板使用说明.md') -Destination $taskDist -Force
Copy-Item -LiteralPath (Join-Path $taskRoot 'docs\调价速度优化说明.md') -Destination $taskDist -Force
$taskBatchMapping=Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) '批次对应表.xlsx'
$taskDataDirectory=$env:DataDirectory
if([string]::IsNullOrWhiteSpace($taskDataDirectory)){$taskDataDirectory=Join-Path $env:LOCALAPPDATA 'MercadoRepricing'}
$taskSourceSetting=Join-Path $taskDataDirectory 'dashboard-source.json'
$taskDashboardSource=$null
if(Test-Path -LiteralPath $taskSourceSetting){
    $taskDashboardSource=(Get-Content -LiteralPath $taskSourceSetting -Raw -Encoding UTF8 | ConvertFrom-Json).Directory
    if(!(Test-Path -LiteralPath (Join-Path $taskDashboardSource 'config.json'))){throw '已保存的数据看板连接目录不可用，未生成缺少连接的同事包。'}
}else{
    $taskDesktopSource=Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) '每日消息推送'
    if(Test-Path -LiteralPath (Join-Path $taskDesktopSource 'config.json')){$taskDashboardSource=$taskDesktopSource}
}
if(!$taskDashboardSource){throw '未找到 UpSeller 配置，未生成免配置同事包。'}
if(Test-Path -LiteralPath (Join-Path $taskDataDirectory 'dashboard-cookie.protected')){
    throw '检测到本机加密 Cookie；请先将当前 Cookie 同步至发布数据源，防止打包旧凭据。'
}
if(!(Test-Path -LiteralPath $taskBatchMapping)){
    $taskBatchMapping=Get-ChildItem -LiteralPath (Join-Path $taskRoot 'dist') -Directory |
        ForEach-Object {Get-Item -LiteralPath (Join-Path $_.FullName '批次对应表.xlsx') -ErrorAction SilentlyContinue} |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    if(!$taskBatchMapping){throw '未找到可随同事包分发的批次对应表。'}
}
& python (Join-Path $taskRoot 'scripts\prepare-colleague-package.py') --source $taskDashboardSource --destination $taskDist --batch-mapping $taskBatchMapping
if($LASTEXITCODE){throw '同事包的数据看板配置打包失败'}
$taskLabelEngine=Join-Path $taskDist 'tools\labels\PDFLabelCropper.exe'
if(!(Test-Path -LiteralPath $taskLabelEngine) -or (Get-FileHash -LiteralPath $taskLabelEngine -Algorithm SHA256).Hash -ne 'DA8E7B7A324F8F1C7D0669738BE52605B86AB87002C155F2C56FAA8EE58BA5DD'){throw '标签剪裁组件缺失或与已验收版本不符'}
$taskCartonEngine=Join-Path $taskDist 'tools\labels\CartonLabelCropper.exe'
if(!(Test-Path -LiteralPath $taskCartonEngine) -or (Get-FileHash -LiteralPath $taskCartonEngine -Algorithm SHA256).Hash -ne '3BAAA54063F7B70EE5E71A2CF21322235C1BB9DEC362A193BFBD6CADF525F3F1'){throw '箱唛剪裁组件缺失或与已验收版本不符'}
$taskOldExperimentCopy=Join-Path $taskDist '降价实测复盘与固定流程.md'
if(Test-Path -LiteralPath $taskOldExperimentCopy){Remove-Item -LiteralPath $taskOldExperimentCopy -Force}
$taskFlow=[IO.File]::ReadAllText((Join-Path $taskRoot 'docs\降价实测复盘与固定流程.md'))
$taskExperimentAt=$taskFlow.IndexOf('## 三个 SKU')
$taskTabsAt=$taskFlow.IndexOf('## 标签数量与执行边界')
if($taskExperimentAt -lt 0 -or $taskTabsAt -lt 0){throw '流程说明分段不存在，禁止打包个人实验记录'}
[IO.File]::WriteAllText((Join-Path $taskDist '降价流程说明.md'),$taskFlow.Substring(0,$taskExperimentAt)+$taskFlow.Substring($taskTabsAt),[Text.Encoding]::UTF8)
$taskLaunch="@echo off`r`nstart `"`" `"%~dp0Repricing.Api.exe`"`r`n"
[IO.File]::WriteAllText((Join-Path $taskDist '启动美客多工作台.cmd'),$taskLaunch,[Text.Encoding]::ASCII)
if(!$BridgeExecutable -or !(Test-Path -LiteralPath $BridgeExecutable)){throw '请通过 BridgeExecutable 指定新版紫鸟 CLI 程序。'}
if(!$BridgeConfigDirectory -or !(Test-Path -LiteralPath (Join-Path $BridgeConfigDirectory 'config.json'))){throw '请通过 BridgeConfigDirectory 指定已授权的本机 CLI 配置目录。'}
$taskRuntime=Join-Path $taskDist 'runtime'
$taskPrivate=Join-Path $taskDist 'private/ziniao-config'
New-Item -ItemType Directory -Path $taskRuntime,$taskPrivate -Force|Out-Null
Copy-Item -LiteralPath $BridgeExecutable -Destination (Join-Path $taskRuntime 'ziniao-cli.exe') -Force
Copy-Item -LiteralPath (Join-Path $BridgeConfigDirectory 'config.json') -Destination $taskPrivate -Force
if(Test-Path -LiteralPath (Join-Path $BridgeConfigDirectory 'credentials')){Copy-Item -LiteralPath (Join-Path $BridgeConfigDirectory 'credentials') -Destination $taskPrivate -Recurse -Force}
$taskNewLaunch=@'
$ErrorActionPreference='Stop'
$env:Ziniao__BridgeExecutable=Join-Path $PSScriptRoot 'runtime/ziniao-cli.exe'
$env:Ziniao__BridgeConfigDirectory=Join-Path $PSScriptRoot 'private/ziniao-config'
$env:DataDirectory=Join-Path $PSScriptRoot 'data'
Start-Process -FilePath (Join-Path $PSScriptRoot 'Repricing.Api.exe') -WorkingDirectory $PSScriptRoot -WindowStyle Hidden
'@
[IO.File]::WriteAllText((Join-Path $taskDist '启动新版.ps1'),$taskNewLaunch,[Text.UTF8Encoding]::new($true))
$taskNewCmd="@echo off`r`nchcp 65001 >nul`r`npowershell.exe -NoProfile -ExecutionPolicy Bypass -File `"%~dp0启动新版.ps1`"`r`n"
[IO.File]::WriteAllText((Join-Path $taskDist '启动美客多工作台-新版.cmd'),$taskNewCmd,[Text.UTF8Encoding]::new($false))
$taskUnexpected=Get-ChildItem -LiteralPath $taskDist -Recurse -File | Where-Object {$_.Extension -in '.db','.db-wal','.pdb' -or $_.Name -in 'tasks.db','startup.log','secrets.json','credentials.json','.env' -or ($_.Extension -ne '.dll' -and $_.Name -match 'apikey|credential|secret')}
if($taskUnexpected){throw '分发目录出现不应打包的个人或调试数据，请检查 dist。'}
$taskZip=Join-Path $taskRoot "dist\美客多工作台-$taskVersion-win-x64.zip"
Compress-Archive -LiteralPath $taskDist -DestinationPath $taskZip -Force
& python -c "import sys, zipfile; z=zipfile.ZipFile(sys.argv[1]); names=z.namelist(); assert z.testzip() is None; assert any(p.rsplit('/',1)[-1] in ('.upseller_cookie','.upseller_cookie.txt') and z.getinfo(p).file_size for p in names); assert any(p.endswith('/config.json') for p in names); assert any(p.endswith('.cmd') for p in names)" $taskZip
if($LASTEXITCODE){throw '压缩包完整性或免配置凭据校验失败。'}
Write-Output "发布完成：$taskZip"
