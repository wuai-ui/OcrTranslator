# 凝光 OCR（OcrTranslator）

Windows 截图 OCR → 翻译 → 朗读的一体化桌面工具。
基于 **WinUI 3 + .NET 10 + Windows App SDK 2.5**，绿色便携、解压即用。

> 最新版本：**v5.6.0** · [下载 Release](https://github.com/zfstorm/OcrTranslator/releases/latest)

---

## 功能

| 模块 | 说明 |
|------|------|
| **智能截图选区** | 纯 Win32 零闪烁双缓冲 Popup 窗口 + 禁用 DWM 过渡动画 + 首帧预绘制；自动检测窗口并高亮选框，单击即选或自由框选，全程物理像素 |
| **OCR 识别** | 多引擎智能路由：**本地高精度离线 OCR（RapidOcrNet + 飞桨 PP-OCRv6，纯 CPU 覆盖中/英/日 + 46 种拉丁语，ModelScope 一键按需下载）** + 百度云端 OCR（17 种模式含证件/票据/手写）+ Windows 系统原生离线兜底 |
| **翻译** | 百度翻译（自动方向、混排限流退避、标识符规范化）+ **OpenAI 兼容接口**（可对接本地 Ollama 如 `translategemma:4b` / `hy-mt` 离线翻译或 DeepSeek 等云端模型） |
| **朗读（TTS）** | 百度语音合成，HTTP + WebSocket 双协议，4 分类 44 音色，支持下一段后台预取与多段合并导出 MP3 |
| **快捷翻译** | `Shift+F`：读取选中文本 → 翻译 → 原地替换（带剪贴板序列号防误翻、目标窗口校验与原剪贴板自动恢复） |
| **系统集成** | 托盘常驻、全局热键（冲突提示 + 可录制）、开机自启、多屏负坐标记忆、置顶、DPAPI 密钥加密 |
| **界面** | 极简纯色分层（去毛玻璃）、三态主题（亮/暗/跟随系统）、双栏独立栏头（字数/方向/耗时/字体/复制/清空）、内联真取消进度条 |

## 下载与运行

1. 从 [Releases](https://github.com/zfstorm/OcrTranslator/releases/latest) 下载 `OcrTranslator_v5.5.7_x64.zip`
2. 解压到任意目录，双击 `OcrTranslator.exe`

**运行依赖**（框架依赖部署，不含运行时）：

- .NET 10 Desktop Runtime
- Windows App SDK 2.5 Runtime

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
| 复制译文 | `Ctrl+Shift+C` |
| 取消识别/翻译 | `ESC` |

快捷键可在「设置 → 快捷键」中重新录制。

## 从源码构建

**依赖**：.NET 10 SDK；Visual Studio 2022+ 或 VS Build Tools 2026（`.NET 桌面生成` + `C++ 生成工具`）

```bat
:: 编译（优先 VS MSBuild，未安装时自动回退 dotnet build）
build.cmd

:: 打包便携版 -> dist\OcrTranslator_v5.5.7_x64.zip
publish.ps1

:: 运行单元测试
dotnet test tests/OcrTranslator.Tests
```

> 注意：`dotnet build` 遇 XAML 语义错误可能静默崩溃（MSB3073 无输出），排障请用 VS MSBuild。

## 技术栈与结构

- **技术栈**：.NET 10 · WinUI 3 · Windows App SDK 2.5.1 · CommunityToolkit.Mvvm · H.NotifyIcon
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
| **v5.6.0** | **零闪烁截图重构**（移除 WS_EX_LAYERED，改纯双缓冲 Popup + 首帧预绘制 + 禁 DWM 过渡动画）；**高精度离线 OCR**（集成 `RapidOcrNet 4.2` + 飞桨 **PP-OCRv6 Small/Medium** ONNX，ModelScope 国内源按需下载 + 后台预热 + 智能路由）；**性能与网络大升级**（物理像素 HBITMAP 零编解码直通、OCR 大图 JPEG 压缩、HTTP/2 + 自动解压 + Token 预热自愈、54003 退避、DPAPI 密钥加密、多屏负坐标恢复）；**极简非毛玻璃 UI**（独立双栏栏头、内联真取消进度条、字体切换持久化、TTS 预取与完整合并导出）+ **OpenAI 兼容 / 本地 Ollama 翻译** |
| v5.5.7 | 截图结束立即隐藏遮罩并恢复光标（修复 F1 等截图工具被拦截）；移除快捷键悬浮提示 |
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
