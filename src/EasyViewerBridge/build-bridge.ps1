# 编译 EasyViewerBridge.dll
# 需要 VS Build Tools 的 C++ 工作负载（cl.exe / link.exe / Windows SDK）
# 用法：powershell -ExecutionPolicy Bypass -File .\build-bridge.ps1
$ErrorActionPreference = 'Stop'

$root      = Split-Path -Parent $PSScriptRoot
$sdkInclude = 'C:\Program Files\AMD\RyzenMasterSDK\include'
$sdkLib     = 'C:\Program Files\AMD\RyzenMasterSDK\lib'
$outDir     = Join-Path $root 'dist\EasyViewer'
$objDir     = Join-Path $PSScriptRoot 'obj'

if (-not (Test-Path (Join-Path $sdkInclude 'ICPUEx.h'))) {
    throw "找不到 AMD SDK 头文件：$sdkInclude"
}

# 定位 VsDevCmd.bat
$vsRoot = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools'
$vsDevCmd = Join-Path $vsRoot 'Common7\Tools\VsDevCmd.bat'
if (-not (Test-Path $vsDevCmd)) {
    $found = Get-ChildItem 'C:\Program Files (x86)\Microsoft Visual Studio' -Filter 'VsDevCmd.bat' -Recurse -ErrorAction SilentlyContinue |
             Select-Object -First 1
    if (-not $found) { throw "找不到 VsDevCmd.bat，请先安装 VS Build Tools 的 C++ 工作负载" }
    $vsDevCmd = $found.FullName
}
Write-Host "VsDevCmd: $vsDevCmd" -ForegroundColor Cyan

New-Item -ItemType Directory -Force $objDir | Out-Null
New-Item -ItemType Directory -Force $outDir | Out-Null

$bat = Join-Path $objDir 'build.bat'
$lines = @(
    '@echo off',
    ('call "{0}" -arch=amd64 -host_arch=amd64' -f $vsDevCmd),
    'if errorlevel 1 exit /b 1',
    ('cd /d "{0}"' -f $PSScriptRoot),
    ('cl /nologo /LD /EHsc /O2 /std:c++17 /D_CRT_SECURE_NO_WARNINGS /I"{0}" Bridge.cpp /link /LIBPATH:"{1}" Platform.lib /OUT:"{2}"' -f $sdkInclude, $sdkLib, (Join-Path $outDir 'EasyViewerBridge.dll'))
)
Set-Content -Path $bat -Value $lines -Encoding ascii

& cmd.exe /c "`"$bat`""
if ($LASTEXITCODE -ne 0) { throw "编译失败（exit=$LASTEXITCODE）" }

# 桥接 DLL 依赖 AMD 的运行时 DLL，必须同目录
foreach ($dll in @('Device.dll', 'Platform.dll')) {
    $src = Join-Path 'C:\Program Files\AMD\RyzenMasterSDK\bin' $dll
    if (Test-Path $src) { Copy-Item $src $outDir -Force; Write-Host "复制 $dll" -ForegroundColor DarkGray }
}

$target = Join-Path $outDir 'EasyViewerBridge.dll'
Get-Item $target | Select-Object FullName, @{n='KB';e={[math]::Round($_.Length/1KB,1)}}
Write-Host "== 桥接 DLL 构建完成 ==" -ForegroundColor Green
