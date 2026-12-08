# BabelLens 一键安装脚本（每用户安装，免管理员）
# 安装位置：%LOCALAPPDATA%\Programs\OcrTranslator
# 动作：复制 Release 发布文件 + 创建桌面/开始菜单快捷方式 + 注册"应用和功能"卸载项
# 用法：先运行 publish.ps1 生成 Release，再双击 安装.cmd（或 powershell -File install.ps1 [-SourceDir 目录]）
param(
    [string]$SourceDir = ""   # 发布目录，默认自动探测 bin\x64\Release\net10.0-windows10.0.19041.0
)
$ErrorActionPreference = "Stop"

$appName = "BabelLens"
$appId = "OcrTranslator"
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$repoRoot = Split-Path -Parent $scriptDir

# ── 1. 定位发布目录 ─────────────────────────────────────
if (-not $SourceDir) {
    $candidate = Join-Path $repoRoot "bin\x64\Release\net10.0-windows10.0.19041.0"
    if (Test-Path (Join-Path $candidate "$appId.exe")) { $SourceDir = $candidate }
}
if (-not $SourceDir -or -not (Test-Path (Join-Path $SourceDir "$appId.exe"))) {
    Write-Host "[ERROR] 未找到发布目录。请先运行 publish.ps1 编译 Release，或用 -SourceDir 指定。" -ForegroundColor Red
    exit 1
}

$installDir = Join-Path $env:LOCALAPPDATA "Programs\$appId"

# ── 2. 关闭运行中实例，复制文件 ────────────────────────
Stop-Process -Name $appId -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "[1/4] 复制程序文件 -> $installDir" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Copy-Item -Path (Join-Path $SourceDir "*") -Destination $installDir -Recurse -Force

$exePath = Join-Path $installDir "$appId.exe"
$version = (Get-Item $exePath).VersionInfo.FileVersion

# ── 3. 快捷方式（桌面 + 开始菜单）──────────────────────
Write-Host "[2/4] 创建快捷方式..." -ForegroundColor Cyan
$ws = New-Object -ComObject WScript.Shell
foreach ($lnkPath in @(
    (Join-Path ([Environment]::GetFolderPath("Desktop")) "$appName.lnk"),
    (Join-Path ([Environment]::GetFolderPath("StartMenu")) "Programs\$appName.lnk"))) {
    $lnk = $ws.CreateShortcut($lnkPath)
    $lnk.TargetPath = $exePath
    $lnk.WorkingDirectory = $installDir
    $lnk.IconLocation = "$exePath,0"
    $lnk.Description = "OCR 识别 + 翻译 + 朗读"
    $lnk.Save()
}

# ── 4. 卸载注册（"应用和功能"可见；卸载脚本随程序安装，删仓库也能卸）──
Write-Host "[3/4] 注册卸载信息..." -ForegroundColor Cyan
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$appId"
New-Item -Path $uninstallKey -Force | Out-Null
$uninstallPs1 = Join-Path $installDir "uninstall.ps1"
Copy-Item (Join-Path $scriptDir "uninstall.ps1") $uninstallPs1 -Force
$sizeKb = [math]::Round((Get-ChildItem $installDir -Recurse -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum / 1KB)
Set-ItemProperty $uninstallKey -Name DisplayName     -Value "$appName (OcrTranslator)"
Set-ItemProperty $uninstallKey -Name DisplayVersion  -Value $version
Set-ItemProperty $uninstallKey -Name Publisher       -Value "wuai-ui"
Set-ItemProperty $uninstallKey -Name DisplayIcon     -Value $exePath
Set-ItemProperty $uninstallKey -Name InstallLocation -Value $installDir
Set-ItemProperty $uninstallKey -Name UninstallString -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninstallPs1`""
Set-ItemProperty $uninstallKey -Name NoModify        -Value 1
Set-ItemProperty $uninstallKey -Name NoRepair        -Value 1
Set-ItemProperty $uninstallKey -Name EstimatedSize   -Value $sizeKb

Write-Host "[4/4] 安装完成！" -ForegroundColor Green
Write-Host "  程序   : $exePath"
Write-Host "  版本   : $version"
Write-Host "  桌面   : $appName.lnk"
Write-Host ""
Write-Host "注意：目标机需已安装 .NET 10 Desktop Runtime 与 Windows App SDK 2.5 Runtime" -ForegroundColor Yellow
Write-Host "（首次启动程序会自动检测并提示下载）" -ForegroundColor Yellow
