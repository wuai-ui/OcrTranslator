# BabelLens（OcrTranslator）

Windows 截图 OCR → 翻译 → 朗读的一体化桌面工具。
基于 **WinUI 3 + .NET 10 + Windows App SDK 2.5**，绿色便携、解压即用。

> 最新版本：**v6.23** · [下载 Release](https://github.com/zfstorm/OcrTranslator/releases/latest)

---

## 功能

| 模块 | 说明 |
|------|------|
| **智能截图选区** | 纯 Win32 零闪烁双缓冲 Popup 窗口 + 禁用 DWM 过渡动画 + 首帧预绘制 + 窗口矩形快照即时绘制；自动检测窗口并高亮选框，单击即选或自由框选，全程物理像素 |
| **OCR 识别** | 多引擎智能路由：**本地高精度离线 OCR（RapidOcrNet + 飞桨 PP-OCRv5 Mobile / PP-OCRv6 Small·Tiny，纯 CPU 约 100ms，ModelScope 一键按需下载）** + **离线表格结构识别（SLANet-plus ONNX，支持 Markdown 与 Excel 制表符）** + **视觉大模型 OCR（公式 LaTeX / 复杂排版）** + 百度云端 OCR + Windows 系统原生离线兜底；内置空间感知智能排版 |
| **翻译** | **谷歌免费翻译**（双端点免 Key 容错，支持代理直通）+ 百度翻译（自动方向、混排限流退避、标识符规范化）+ **OpenAI 兼容接口**（可对接本地 Ollama 或 DeepSeek 等云端模型），OCR 与翻译全异步解耦 |
| **朗读（TTS）** | 百度语音合成，HTTP + WebSocket 双协议，4 分类 44 音色，支持下一段后台预取与多段合并导出 MP3 |
| **快捷翻译** | `Shift+F`：读取选中文本 → 翻译 → 原地替换（带剪贴板序列号防误翻、目标窗口校验与原剪贴板自动恢复） |
| **系统集成** | 托盘常驻、全局热键（冲突提示 + 可录制）、开机自启、多屏负坐标记忆、置顶、DPAPI 密钥加密 |
| **界面** | 极简纯色分层（去毛玻璃）、三态主题（亮/暗/跟随系统）、双栏独立栏头（字数/方向/耗时/字体/复制/清空）、内联真取消进度条 |

## 下载与运行

1. 从 [Releases](https://github.com/zfstorm/OcrTranslator/releases/latest) 下载 `BabelLens_v6.23_x64.zip`
2. 解压到任意目录，双击 `OcrTranslator.exe`

**运行依赖**（框架依赖部署，不含运行时）：

- .NET 10 Desktop Runtime
- Windows App SDK 2.5 Runtime

缺少依赖时程序会自动弹窗并打开下载页。

## 首次使用

打开「设置 → API 与密钥」，按需选择引擎：

- **免密钥开箱方案**：本地离线 OCR（一键下载 `PP-OCRv5 Mobile` 模型）+ 谷歌免费翻译（需网络代理）
- **云端 / 大模型方案**：可选填 OpenAI 兼容接口（如 DeepSeek / 硅基流动 / 本地 Ollama）或百度智能云 OCR / 翻译 / TTS 密钥

> 🔒 所有密钥均经 Windows DPAPI 加密后仅保存在本机 `%LOCALAPPDATA%\GeekOCR_v4\settings.json`，不随仓库或安装包分发。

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

:: 打包便携版 -> dist\BabelLens_v6.23_x64.zip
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
Services/       本地离线 OCR / 表格结构 / 视觉大模型 / 百度 OCR·翻译·TTS / 谷歌免费翻译 / OpenAI 兼容 / 智能排版 / 截图 / 设置等
Platform/       纯 Win32 双缓冲 Popup 截图引擎 + P/Invoke 集中声明
ViewModels/     MainViewModel / SettingsViewModel
Views/          MainWindow / SettingsWindow
Styles/         Colors / Controls / Fonts / Theme 资源字典
tests/          xUnit 单元测试
```

**截图引擎**：纯 Win32 无分层双缓冲 Popup 窗口 + 禁用 DWM 过渡动画 + 首帧预绘制 + 窗口矩形快照即时命中检测，全程物理像素（PerMonitorV2），多屏/混合 DPI 无错位、选区跟手零闪烁。

## 版本记录

| 版本 | 内容 |
|------|------|
| **v6.23** | **品牌升级为 BabelLens**；**在线精度 × 离线 2D 空间坐标并行融合**（全局单调 DP + 锚点间隙 1-to-1 位置全量替换，百度无坐标接口可选「离线排版」勾选框自由开关）；**离线 OCR 精度大跃升**（切换 `v4_det_mobile + v5_rec_mobile` 融合组合 + 窄小/大表格自适应 1.5x–2.0x 无振铃放大 + 四边独立背景延展 + 多行并行识别）；**首页双向同步级联命令栏**（移除冗余截图按钮，一级选引擎、二级选模型/模式并与设置页实时双向同步，朗读/语音合并为标准 `SplitButton`）；**饱满字体与 Fluent 2 界面打磨**（支持鸿蒙黑体 / MiSans / 霞鹜文楷屏幕版全局字体栈、纯矢量图标、修复单实例二次激活唤窗与谷歌中英混排透传 Bug） |
| v5.6.0 | **零闪烁零掉帧截图重构**（移除 WS_EX_LAYERED，改纯双缓冲 Popup + 首帧预绘制 + 窗口矩形快照即时绘制）；**多引擎离线 OCR 与表格/公式能力**（集成 `RapidOcrNet 4.2` + 飞桨 `PP-OCRv5 Mobile` 默认 ~100ms / `PP-OCRv6 Small·Tiny`、纯 C# `SLANet-plus` 离线表格转 Markdown/Excel、视觉大模型公式/排版识别、空间感知智能排版）；**多引擎翻译与异步解耦**（新增谷歌免费翻译双端点免 Key 容错 + OpenAI 兼容 / 本地 Ollama + 方向点击切换与超时处理）；**性能与安全升级**（HBITMAP 零编解码直通、大图 JPEG 压缩、HTTP/2 与 Token 预热自愈、DPAPI 密钥加密、多屏负坐标恢复）；**极简非毛玻璃 UI**（独立双栏栏头、内联真取消进度条、字体持久化、TTS 预取与合并导出） |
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
