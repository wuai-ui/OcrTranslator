# BabelLens v6.24 一键打包脚本（本地）
# 产出框架依赖的 x64 发布包（目标机需 .NET 10 Desktop Runtime + Windows App SDK 2.5 Runtime）
$ErrorActionPreference = "Stop"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
Set-Location $scriptDir

# 自动定位 VS MSBuild；不存在时回退 dotnet build
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = $null
if (Test-Path $vswhere) {
    $msbuild = (& $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1)
}

Write-Host "[1/4] Cleaning old build..." -ForegroundColor Cyan
Remove-Item -Recurse -Force bin, obj, dist -ErrorAction SilentlyContinue

Write-Host "[2/4] Building (Release x64, framework-dependent)..." -ForegroundColor Cyan
if ($msbuild) {
    Write-Host "  using VS MSBuild: $msbuild" -ForegroundColor DarkGray
    & $msbuild OcrTranslator.csproj -p:Configuration=Release -p:Platform=x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=false -restore
} else {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Host "[ERROR] 未找到 VS MSBuild 与 dotnet SDK。请安装 Visual Studio Build Tools（.NET 桌面开发 + C++ 生成工具）。" -ForegroundColor Red
        exit 1
    }
    Write-Host "  VS MSBuild 未安装，回退 dotnet build（XAML 报错时无 WMC 详情）" -ForegroundColor DarkYellow
    & dotnet build OcrTranslator.csproj -c Release -p:Platform=x64 -p:SelfContained=false -p:WindowsAppSDKSelfContained=false
}
if ($LASTEXITCODE -ne 0) { Write-Host "[FAILED] Build error." -ForegroundColor Red; exit 1 }

$publishDir = "bin\x64\Release\net10.0-windows10.0.19041.0"
if (-not (Test-Path $publishDir)) { Write-Host "[ERROR] Publish dir not found: $publishDir" -ForegroundColor Red; exit 1 }

Write-Host "[3/4] Trimming non-win-x64 runtimes & Zipping..." -ForegroundColor Cyan
$rtDir = Join-Path $publishDir "runtimes"
if (Test-Path $rtDir) {
    Get-ChildItem $rtDir -Directory | Where-Object { $_.Name -notin @("win-x64", "win") } | Remove-Item -Recurse -Force
}
New-Item -ItemType Directory -Path dist -Force | Out-Null
$zip = Join-Path $scriptDir "dist\BabelLens_v6.24_x64.zip"
Compress-Archive -Path "$publishDir\*" -DestinationPath $zip -Force

Write-Host "[4/4] Done!" -ForegroundColor Green
Write-Host "Package : $zip"
Write-Host "Size    : $([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB"
Write-Host ""
Write-Host "Framework-dependent. Target machine needs:" -ForegroundColor Yellow
Write-Host "  - .NET 10.0 Desktop Runtime"
Write-Host "  - Windows App SDK 2.5 Runtime"
Write-Host "  Download: https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads"
