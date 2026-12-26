# EasyViewer 绿色版打包脚本
# 用法：.\build.ps1            （框架依赖，体积小，需目标机装 .NET 10 Desktop Runtime）
#       .\build.ps1 -Zip       （额外打成 zip）
#       .\build.ps1 -Install   （发布后复制到 %LOCALAPPDATA%\Programs\EasyViewer）
param(
    [switch]$Zip,
    [switch]$Install
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\EasyViewer\EasyViewer.csproj'
$dist = Join-Path $root 'dist\EasyViewer'

# 沙箱/受限环境下 dotnet 的缓存目录需重定向到仓库内，正常机器上无副作用
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet'
$env:NUGET_PACKAGES = Join-Path $root '.nuget\packages'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

Write-Host "== 清理 dist ==" -ForegroundColor Cyan
if (Test-Path $dist) {
    try {
        Remove-Item $dist -Recurse -Force -ErrorAction Stop
    }
    catch {
        # 典型原因：用户正在运行 dist 里的程序（且通常以管理员身份，普通权限删不掉）
        $dist = Join-Path $root ('dist\EasyViewer_' + (Get-Date -Format 'HHmmss'))
        Write-Warning "目标目录被占用（程序可能正在运行），改用：$dist"
    }
}
New-Item -ItemType Directory -Force $dist | Out-Null

Write-Host "== 发布 ==" -ForegroundColor Cyan
& dotnet publish $project -c Release --nologo -o $dist
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（exit=$LASTEXITCODE）" }

# 发布产物里的调试符号不需要
Get-ChildItem $dist -Filter '*.pdb' | Remove-Item -Force -ErrorAction SilentlyContinue

$readme = @'
EasyViewer — 任务栏 CPU/GPU 温度

运行
  双击 EasyViewer.exe。需要管理员权限（读取 AMD 驱动传感器），会弹一次 UAC。

使用
  任务栏右侧（托盘图标左边）显示 CPU / GPU 温度。
  托盘图标右键：设置 / 显示隐藏 / 开机自启 / 退出。
  单击托盘图标也可以切换显示。

配置
  同目录 config\settings.json。若该目录不可写，自动改用 %AppData%\EasyViewer\settings.json。
  删掉该文件即可恢复默认。

卸载
  托盘菜单退出后，删除整个文件夹。
  若开启过开机自启，请先在设置里关闭（会删除计划任务 EasyViewer AutoStart）。

日志
  同目录 log.txt（不可写时落到 %TEMP%\EasyViewer.log）。

系统要求
  Windows 10/11 x64
  .NET 10 Desktop Runtime
  AMD 显卡驱动（ADLX）与 Ryzen Master 驱动服务（CPU 温度）
'@
Set-Content -Path (Join-Path $dist 'README.txt') -Value $readme -Encoding utf8

$exe = Join-Path $dist 'EasyViewer.exe'
Write-Host ("== 完成：{0} ({1:N0} 字节) ==" -f $exe, (Get-Item $exe).Length) -ForegroundColor Green
Get-ChildItem $dist | Select-Object Name, @{n = 'KB'; e = { [math]::Round($_.Length / 1KB, 1) } } | Format-Table -AutoSize

if ($Install) {
    # 为什么需要这一步：如果构建目录被沙箱/安全软件打了 Low 完整性标签，
    # 从里面启动的 exe 会被降为低完整性级别，读驱动、写 Temp、建计划任务都会被拒。
    # 复制到用户目录后文件继承目标目录的 Medium 标签，才能正常提权运行。
    $target = Join-Path $env:LOCALAPPDATA 'Programs\EasyViewer'
    Write-Host "== 安装到 $target ==" -ForegroundColor Cyan
    if (Test-Path $target) {
        # 保留 config（用户设置）和 log.txt，只覆盖程序文件
        Get-ChildItem $target -Exclude 'config','log.txt' | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item (Join-Path $dist '*') $target -Recurse -Force
    Write-Host "== 已安装（若程序在运行，请从托盘退出后重新启动）==" -ForegroundColor Green
}

if ($Zip) {
    $zipPath = Join-Path $root 'dist\EasyViewer.zip'
    # 注意：文件不存在时 Remove-Item -ErrorAction Stop 会抛异常，必须先判存在，否则会误触发改名分支
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force -ErrorAction SilentlyContinue }
    Compress-Archive -Path (Join-Path $dist '*') -DestinationPath $zipPath -Force
    Write-Host ("== 已打包：{0} ({1:N1} MB) ==" -f $zipPath, ((Get-Item $zipPath).Length / 1MB)) -ForegroundColor Green
}
