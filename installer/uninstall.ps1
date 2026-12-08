# BabelLens 卸载脚本
# 既支持从安装目录内运行（"应用和功能"卸载入口），也支持从仓库 installer 目录运行
$ErrorActionPreference = "Continue"

$appName = "BabelLens"
$appId = "OcrTranslator"
$installDir = Join-Path $env:LOCALAPPDATA "Programs\$appId"

# 1. 关闭运行中实例
Stop-Process -Name $appId -Force -ErrorAction SilentlyContinue

# 2. 移除快捷方式
foreach ($p in @(
    (Join-Path ([Environment]::GetFolderPath("Desktop")) "$appName.lnk"),
    (Join-Path ([Environment]::GetFolderPath("StartMenu")) "Programs\$appName.lnk"))) {
    Remove-Item $p -Force -ErrorAction SilentlyContinue
}

# 3. 移除卸载注册与开机自启键（StartupService 用 GeekOCR_v4 键名）
Remove-Item "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$appId" -Recurse -ErrorAction SilentlyContinue
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "GeekOCR_v4" -ErrorAction SilentlyContinue

# 4. 删除程序目录（若本脚本在安装目录内，延迟自删避免文件占用）
if (Test-Path $installDir) {
    if ($PSCommandPath -and $PSCommandPath.StartsWith($installDir, [System.StringComparison]::OrdinalIgnoreCase)) {
        $cmd = "ping 127.0.0.1 -n 3 > nul & rmdir /s /q `"$installDir`""
        Start-Process cmd.exe -ArgumentList "/c", $cmd -WindowStyle Hidden
    }
    else {
        Remove-Item $installDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "已卸载 $appName。" -ForegroundColor Green
