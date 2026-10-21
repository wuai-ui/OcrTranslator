# WinAppSDK 系统 DLL 冲突解决方案

## 一、问题背景

使用 `WindowsAppSDKSelfContained=true` 打包时，WinAppSDK 会将**系统级 DLL** 一并打入发布目录。这些 DLL 在开发机上是特定 Windows 版本的，目标机器版本不同时会崩溃。

**崩溃码**：`0xc0000602`（STATUS_STACK_BUFFER_OVERRUN）

---

## 二、根因分析

WinAppSDK 自包含模式打包的 DLL 分为两类：

### 2.1 系统 DLL（会导致冲突）

这些 DLL 在 Windows 系统目录（`C:\Windows\System32`）中已存在，WinAppSDK 打包的是**特定 Windows 版本**的副本：

| DLL | 大小 | 说明 |
|-----|------|------|
| `CoreMessagingXP.dll` | 1018 KB | 核心消息通道 |
| `DwmSceneI.dll` | 2310 KB | 桌面窗口管理器场景接口 |
| `dcompi.dll` | 1638 KB | DirectComposition 接口 |
| `dwmcorei.dll` | 2790 KB | DWM 核心接口 |
| `wuceffectsi.dll` | 506 KB | 视觉效果引擎 |
| `Microsoft.DirectManipulation.dll` | 638 KB | 触控/手势交互 |
| `Microsoft.InputStateManager.dll` | 434 KB | 输入状态管理 |

**合计**：约 9.3 MB

### 2.2 WinAppSDK 专属 DLL（不会冲突）

这些是 WinAppSDK 框架独有的，Windows 系统不自带，无版本冲突问题：

| DLL | 大小 | 说明 |
|-----|------|------|
| `Microsoft.ui.xaml.dll` | 14.7 MB | XAML 框架核心 |
| `Microsoft.WinUI.dll` | 7.1 MB | WinUI 入口 |
| `Microsoft.UI.Xaml.Controls.dll` | 6.5 MB | XAML 控件库 |
| `WinUIEdit.dll` | 3.3 MB | 文本编辑控件 |
| `DWriteCore.dll` | 2.9 MB | 文字排版引擎 |
| `Microsoft.WindowsAppRuntime.dll` | 1.9 MB | WinAppSDK 运行时 |
| `Microsoft.UI.Input.dll` | 1.6 MB | 输入处理 |
| 等 7 个 | ~12 MB | 窗口、资源、组件 |

---

## 三、解决方案

### 原理

```
发布目录中存在系统 DLL → 应用加载本地版本（开发机的 Windows 版本）
                        → 目标机器版本不同 → 版本冲突 → 崩溃

删除系统 DLL → 本地找不到 → 应用从 Windows 系统目录加载
            → 系统 DLL 版本一定匹配系统自身 → 不崩
```

### 操作步骤

1. 设置 `WindowsAppSDKSelfContained=true`（打包 WinAppSDK 到本地）
2. 正常发布
3. 发布后删除 7 个系统 DLL：

```powershell
$publishDir = "bin\publish\win-x64"

$systemDlls = @(
    "CoreMessagingXP.dll",
    "DwmSceneI.dll",
    "dcompi.dll",
    "dwmcorei.dll",
    "wuceffectsi.dll",
    "Microsoft.DirectManipulation.dll",
    "Microsoft.InputStateManager.dll"
)

foreach ($dll in $systemDlls) {
    $path = Join-Path $publishDir $dll
    if (Test-Path $path) {
        Remove-Item $path -Force
        Write-Host "  [DEL] $dll" -ForegroundColor Yellow
    }
}
```

4. 最终产物：**零外部依赖**，双击即用

---

## 四、验证清单

| 检查项 | 方法 |
|--------|------|
| 删除后是否能启动 | 在开发机上直接运行发布目录的 exe |
| 不同 Windows 版本测试 | 在 Win10 19041 和 Win11 26100 上分别测试 |
| 功能完整性 | 测试 OCR 截图、翻译、TTS、快捷翻译、系统托盘 |

---

## 五、经验总结

1. **WinAppSDK 自包含 ≠ 纯自包含**：它会带入系统级 DLL，版本与目标机器绑定
2. **系统 DLL 从系统加载是最安全的**：Windows 保证自身 DLL 版本兼容性
3. **发布后删除 = 最简单的解决方案**：不需要改代码、不需要特殊配置
4. **发布脚本路径问题**：MSBuild 的 `PublishDir` 必须用绝对路径拼接 `ScriptDir`，不能依赖当前工作目录
