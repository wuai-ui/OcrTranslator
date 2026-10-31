# 凝光 OCR（OcrTranslator）

Windows 截图 OCR → 翻译 → 朗读的一体化桌面工具。
基于 **WinUI 3 + .NET 10 + Windows App SDK 1.8**，绿色便携、解压即用。

> 最新版本：**v5.5.8** · [下载 Release](https://github.com/zfstorm/OcrTranslator/releases/latest)

---

## 功能

| 模块 | 说明 |
|------|------|
| **智能截图选区** | 热键进入截图即压暗屏幕；自动检测光标下的窗口并给出蓝色默认选框，单击即选；也可自由框选、拖动、8 点调整大小 |
| **OCR 识别** | 百度 OCR，17 种模式：通用/高精、含位置、网络图、手写、数字、身份证、银行卡、驾驶证、行驶证、营业执照、车牌、票据、发票、火车票等 |
| **翻译** | 中英自动方向判断；中英混排分段并行翻译；`snake_case` / `camelCase` 标识符可正常翻译 |
| **朗读（TTS）** | 百度语音合成，HTTP + WebSocket 双协议，4 分类 44 音色，支持下载 MP3 |
| **快捷翻译** | `Shift+F`：读取选中文本 → 翻译 → 原地替换（带目标窗口校验，避免误粘贴） |
| **系统集成** | 托盘常驻、全局热键（可录制）、开机自启、窗口位置记忆、置顶 |
| **界面** | Mica 材质、三态主题（亮/暗/跟随系统）、双栏滚动同步、OCR/翻译耗时统计、非侵入 InfoBar 提示 |

## 下载与运行

1. 从 [Releases](https://github.com/zfstorm/OcrTranslator/releases/latest) 下载 `OcrTranslator_v5.5.8_x64.zip`
2. 解压到任意目录，双击 `OcrTranslator.exe`

**运行依赖**（框架依赖部署，不含运行时）：

- .NET 10 Desktop Runtime
- Windows App SDK 1.8 Runtime

缺少依赖时程序会自动弹窗并打开下载页。

## 首次使用

打开「设置 → API 与密钥」，填写百度智能云的三组密钥：

- OCR：API Key / Secret Key
- 语音合成（TTS）：API Key / Secret Key
- 翻译：APP ID / 密钥

> 🔒 密钥仅保存在本机 `%LOCALAPPDATA%\GeekOCR_v4\settings.json`，不随仓库或安装包分发。

## 快捷键

| 操作 | 默认快捷键 |
|------|-----------|
| 截图识别 | `Shift+S` |
| 快捷翻译 | `Shift+F` |
| 打开控制中心 | `Ctrl+,` |
| 翻译当前原文 | `Ctrl+Enter` |
| 取消截图 | `ESC` |

快捷键可在「设置 → 快捷键」中重新录制。

## 从源码构建

**依赖**：.NET 10 SDK；Visual Studio 2022+ 或 VS Build Tools 2026（`.NET 桌面生成` + `C++ 生成工具`）

```bat
:: 编译（优先 VS MSBuild，未安装时自动回退 dotnet build）
build.cmd

:: 打包便携版 -> dist\OcrTranslator_v5.5.8_x64.zip
publish.ps1

:: 运行单元测试
dotnet test tests/OcrTranslator.Tests
```

> 注意：`dotnet build` 遇 XAML 语义错误可能静默崩溃（MSB3073 无输出），排障请用 VS MSBuild。

## 技术栈与结构

- **技术栈**：.NET 10 · WinUI 3 · Windows App SDK 1.8 · CommunityToolkit.Mvvm · H.NotifyIcon
- **架构**：单项目分层 + DI + MVVM

```
Abstractions/   引擎接口（IOcrEngine / ITranslator / ISpeechSynthesizer）
Models/         OcrMode / VoiceInfo / VoiceCatalog / AppTheme
Services/       百度 OCR/翻译/TTS、Token、设置、主题、热键、剪贴板、截图、日志
Platform/       纯 Win32 分层窗口截图引擎 + P/Invoke 集中声明
ViewModels/     MainViewModel / SettingsViewModel
Views/          MainWindow / SettingsWindow / LoadingWindow
Styles/         Colors / Controls / Fonts / Theme 资源字典
tests/          xUnit 单元测试
```

**截图引擎**：`WS_EX_LAYERED` 分层窗口 + `UpdateLayeredWindowIndirect` 脏矩形上传，全程物理像素（PerMonitorV2），多屏/混合 DPI 无错位、拖动无闪烁。

## 版本记录

| 版本 | 内容 |
|------|------|
| **v5.5.8** | 运行时依赖回退到 Windows App SDK 1.8（规避 2.6.4 在 Windows 10 上的窗口拖动延迟回归）；版本号与文档同步 |
| **v5.5.7** | 截图结束立即隐藏遮罩并恢复光标（修复 F1 等截图工具被拦截）；移除快捷键悬浮提示 |
| v5.5.6 | 空闲降频渲染、脏矩形上传、GDI 资源缓存等性能优化 |
| v5.5.5 | 标识符（下划线/驼峰）翻译；截图期间拦截 Win 键 |
| v5.5 | 加载弹窗/焦点等交互打磨 |
| v5.4 | 智能选区（窗口自动检测）、更深压暗 |
| v5.3 | WinAppSDK 2.5.1 升级、单实例、设置页重构、单元测试 |

更早的完整重构记录见 [docs/技术文档-v4重构.md](docs/技术文档-v4重构.md)；升级评估见 [docs/技术升级评估-2026-10.md](docs/技术升级评估-2026-10.md)。

## 已知限制

- WinUI/UWP 应用的自动选区为**窗口级**（元素级检测需 UI Automation，暂未实现）
- 截图基于 GDI BitBlt，HDR 屏幕内容可能偏色

## 说明

- 本仓库不包含任何 API 密钥
- 依赖百度智能云服务，使用前请自行申请并遵守其服务条款

---

*by.ACCE · 2026-10-30*
