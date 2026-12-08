# BabelLens（OcrTranslator）

Windows 桌面端极速 **截图 OCR → 空间智能排版 → 多引擎翻译 → 语音朗读** 一体化工具。
基于 **.NET 10 + WinUI 3 + Windows App SDK 2.5**，绿色便携（x64 精简包仅 **37.5 MB**）、解压即用。

> 最新版本：**v6.23** · [下载 Release](https://github.com/zfstorm/OcrTranslator/releases/tag/v6.23) · [完整架构与 v6.23 技术演进文档](docs/技术文档-v6.23架构与演进.md)

---

## 核心特性

| 模块 | 能力与实现亮点 |
|------|----------------|
| **零闪烁零掉帧截图** | 纯 Win32 无分层双缓冲 Popup + 禁用 DWM 过渡动画 + 首帧预绘制 + 原生 `HBITMAP` 零整屏 PNG 编解码直通；`Show()` 一次性构建窗口矩形快照，鼠标选区纯内存命中（`~0.001 ms`）+ 即时 `BitBlt` 重绘，全程物理像素（PerMonitorV2） |
| **本地高精度离线 OCR** | 纯 C#（`RapidOcrNet 4.2` + `ONNX Runtime 1.29` + `SkiaSharp`，零 OpenCV）；主力采用 **`v4_det_mobile + v5_rec_mobile` 融合组合**（约 20.5 MB），内置窄小/大表格 `1.5x–2.0x` 无振铃放大、四边独立中位背景延展、多行并行识别（`RecMaxDegreeOfParallelism = 2..4`），ModelScope 国内源一键按需下载 |
| **在线 × 离线混合空间融合** | 选用百度高额度无坐标接口（5万次/天 `通用-标准`、500次/天 `高精-标准`）时，可自由勾选顶栏 **`离线排版`** 复选框：后台**并发**提取本地 2D 物理像素框（几乎零额外延迟），通过**全局严格单调 DP + 锚点间隙 1-to-1 全量位置替换**算法，把云端高精度文字精准贴回真实 2D 坐标并走统一同行排版；取消勾选则纯走百度默认输出 |
| **离线表格与视觉大模型** | 内置纯 C# **`SLANet-plus` ONNX**（7.4 MB，~105 ms）离线表格结构识别，支持导出 **Markdown 表格**或直接粘贴进 **Excel（TSV）**；支持对接 OpenAI 兼容多模态视觉模型（如 Gemini / Qwen2.5-VL）识别数学公式 LaTeX 与复杂版面 |
| **空间感知智能排版** | 结合垂直中心距、垂直重叠率与水平不重叠防串行约束，普通识别禁用易错位的 `\t` 改用均匀空格分层分隔，大段距自动保留空行 |
| **多引擎异步翻译** | **谷歌免费翻译**（`client=at` + `clients5` 双端点容错、免 Key、HTTP/1.1 稳连、中英混排自动显式源语）+ **百度翻译**（混排切段、`54003` 指数退避、标识符拆词）+ **OpenAI 兼容**（DeepSeek / Gemini / 硅基流动 / 本地 Ollama + `<think>` 清洗）；OCR 与翻译全异步解耦，支持点击方向徽章一键反转重译 |
| **快捷翻译与语音朗读** | `Shift+F` 划词原地替换（剪贴板序列号防误翻 + 原剪贴板无损恢复）；百度 TTS 双协议 44 音色、300 字硬分片 + 后台下一段预取 + 完整合并导出 `.mp3`（未配语音密钥时自动隐藏语音按钮） |
| **Fluent 2 界面与饱满字体** | 40px 纯净矢量标识标题栏 + 50px 统一 32px 级联命令栏（**识别引擎 › 具体模型**与控制中心双向实时同步）+ 1px 通栏宽裕双栏 + 实时引擎状态底栏；支持 **HarmonyOS Sans SC 鸿蒙黑体 / MiSans / 霞鹜文楷屏幕阅读版 / Cascadia Mono** 全局字体栈与置顶精选菜单 |
| **安全与多屏可靠性** | Windows DPAPI 当前用户级密钥加密 + `.tmp` 原子落盘、多屏负坐标记忆与断屏钳位、热键冲突提示、单实例跨线程可靠唤窗、内联进度条 + 真 `ESC` 取消 |

---

## 系统架构与技术原理

### 整体分层架构

```mermaid
flowchart LR
    A["Views / ViewModels<br/>Fluent 2 双栏工作台 + 级联命令栏"] --> B["Platform 零闪烁截图<br/>HBITMAP 直通 + 窗口快照"]
    A --> C["OcrEngineRouter<br/>4 策略智能路由"]
    A --> D["TranslatorRouter<br/>全异步独立状态机"]
    C --> E["本地离线引擎<br/>v4_det+v5_rec / v6 / SLANet-plus"]
    C --> F["云端与兜底引擎<br/>Baidu OCR / OpenAI Vision / Windows OCR"]
    C --> G["HybridSpatialLayoutAligner<br/>在线精度 × 离线 2D 坐标并行融合"]
    E & F & G --> H["OcrLayoutFormatter<br/>统一空间感知同行排版"]
    D --> I["Google Free / Baidu / OpenAI 兼容"]
```

### 核心技术要点速览

1. **为什么本地离线升级为 `v4_det_mobile + v5_rec_mobile` + 自适应预处理？**
   - 真机 1:1 表格对比实测表明，原 `v5_det_mobile` 对 12–13px 桌面网页小字框选过胖（易吞入表格线并压扁横向长宽比，导致长数字丢尾和 2 字符短单元格漏检），而 `v4_det_mobile` 框选紧贴清晰；
   - 配合双线性无振铃 `1.5x–2.0x` 放大、四边独立中位色 `48px` 延展（含灰底表头外延）与 `RecMaxDegreeOfParallelism = 2..4` 并行行识别，窄条与 16 行大表格精度大幅跃升且速度更快。
2. **「在线精度 × 本地离线空间」混合模式如何实现？**
   - 当选用百度无坐标基础接口（`general_basic` 5万次/天、`accurate_basic` 500次/天）并勾选「离线排版」时，系统并发触发百度云端识别与本地 2D 框检测（本地推理在网络等待窗口内完成，几乎零额外耗时）；
   - 通过 [HybridSpatialLayoutAligner.cs](Services/HybridSpatialLayoutAligner.cs) 执行三段式对齐：**Pass 1 全局严格单调 DP**（数学约束 `i1 < i2 ⇒ j1 < j2`，彻底杜绝跨行互换）→ **Pass 2 锚点间隙 1-to-1 全量位置替换**（不依赖文本相似度，直接用百度精准文字替换本地误识字、只保留本地 2D 坐标）→ **Pass 3 边距与同行智能补位**（解决首列「序号」等本地漏检词不顶行），最后统一送入 `OcrLayoutFormatter` 输出。
3. **本轮重点修复的存量与历史遗留问题**：
   - 修复单实例二次激活在后台 RPC 线程调用 `DispatcherQueue.GetForCurrentThread()` 为 `null` 导致托盘无法唤窗；
   - 修复谷歌翻译请求超时被误判为用户取消静默吞掉、中英混排被 `sl=auto` 判成 `zh-CN` 原样透传；
   - 修复普通识别输出 `\t` 在 WinUI `TextBox` 中造成短词粘连与缩进错乱；
   - 修复语音弹窗内带 `Header` 下拉框因固定高度被压扁，合并为原生 `SplitButton`；
   - 解耦离线子模式与百度默认模式，消除切换引擎/模型互相覆盖，并在栏头与底栏实时显示本次真正执行的引擎与模型；
   - 裁剪 NuGet 带入的 `ios`/`android`/`osx`/`linux`/`win-arm64`/`win-x86` 冗余原生运行时，便携包体积从 **228.7 MB 瘦身至 37.5 MB**。

> 以上每一项架构决策、踩坑过程、实测数据与完整修复清单详见：**[docs/技术文档-v6.23架构与演进.md](docs/技术文档-v6.23架构与演进.md)**。

---

## 下载与运行

1. 从 [Releases](https://github.com/zfstorm/OcrTranslator/releases/latest) 下载 `BabelLens_v6.23_x64.zip`（约 37.5 MB）
2. 解压到任意目录（例如 `D:\BabelLens`），双击 `OcrTranslator.exe`

**运行依赖**（框架依赖部署，不含运行时）：
- .NET 10 Desktop Runtime
- Windows App SDK 2.5 Runtime

缺少依赖时程序会自动弹窗并打开官方下载页。

---

## 首次使用

打开「控制中心 (`Ctrl+,`) → API 与密钥」，按需选择方案：

- **免密钥开箱方案**：本地离线 OCR（一键下载 20.5 MB `v4+v5 融合` 模型）+ 谷歌免费翻译（需网络代理）
- **云端 / 混合方案**：可选填百度智能云 OCR（开启「离线排版」即可让 5 万次/天基础接口拥有离线同款同行排版）、百度翻译/TTS 或 OpenAI 兼容接口（DeepSeek / Gemini / 本地 Ollama）

> 🔒 所有密钥均经 Windows DPAPI 加密后仅保存在本机 `%LOCALAPPDATA%\GeekOCR_v4\settings.json`，不随仓库或安装包分发。老版本（凝光 OCR）用户升级至 BabelLens 自动继承原有配置与已下载模型。

---

## 快捷键

| 操作 | 默认快捷键 |
|------|-----------|
| 截图识别 | `Shift+S` |
| 快捷翻译（划词原地替换） | `Shift+F` |
| 打开控制中心 | `Ctrl+,` |
| 翻译当前原文 | `Ctrl+Enter` |
| 复制译文 | `Ctrl+Shift+C` |
| 取消识别/翻译 | `ESC` |

快捷键可在「控制中心 → 快捷键」中重新录制。

---

## 从源码构建

**依赖**：.NET 10 SDK；Visual Studio 2022+ 或 VS Build Tools 2026（`.NET 桌面开发` + `C++ 生成工具`）

```bat
:: 编译（必须优先使用 VS MSBuild）
build.cmd

:: 打包精简便携版（自动裁剪非 win-x64 运行时）-> dist\BabelLens_v6.23_x64.zip
powershell -ExecutionPolicy Bypass -File publish.ps1

:: 运行单元测试（38 项纯逻辑测试）
dotnet test tests/OcrTranslator.Tests/OcrTranslator.Tests.csproj -c Release
```

> 注意：`dotnet build` 遇 WinUI 3 XAML 语义错误可能静默崩溃（`MSB3073` 无输出），排障与发版请务必使用 VS MSBuild。

---

## 项目目录结构

```text
Abstractions/   核心接口（IOcrEngine / ITranslator / ISpeechSynthesizer / IBaiduTokenProvider）
Models/         OcrMode / VoiceInfo / VoiceCatalog / AppTheme
Services/       多引擎 OCR（离线 v4+v5·v6 / 离线表格 / 视觉大模型 / 百度 / 系统原生）
                在线×离线空间融合（HybridSpatialLayoutAligner）与统一排版（OcrLayoutFormatter）
                多引擎翻译（谷歌双端点 / 百度 / OpenAI 兼容）与语音合成、安全配置、截图、剪贴板等
Platform/       纯 Win32 零闪烁双缓冲 Popup 截图引擎（CaptureWindow）+ 集中 P/Invoke
ViewModels/     MainViewModel / SettingsViewModel
Views/          MainWindow / SettingsWindow
Styles/         Colors / Controls / Fonts / Theme（Fluent 2 + 鸿蒙/MiSans/霞鹜文楷字体栈）
docs/           完整架构与版本演进技术文档
tests/          xUnit 单元测试（38 项）
```

---

## 版本记录

| 版本 | 内容 |
|------|------|
| **v6.23** | **品牌升级为 BabelLens**；**在线精度 × 离线 2D 空间坐标并行融合**（可选「离线排版」勾选框，全局单调 DP + 锚点间隙 1-to-1 全量位置替换，兼得 5 万次/天额度、云端精度与同行排版）；**离线 OCR 精度大跃升**（切换 `v4_det + v5_rec` 融合组合 + 1.5x–2.0x 无振铃放大 + 四边独立背景延展 + 多行并行识别）；**首页级联命令栏 & 双向同步**（去冗余截图按钮，一级选引擎、二级选模型与设置页实时联动，栏头实显实际生效引擎，朗读/语音合并为原生 `SplitButton`）；**饱满字体与 Fluent 2 打磨**（纯矢量标识、鸿蒙黑体/MiSans/霞鹜文楷全局字体栈与置顶精选）；**根治单实例二次激活、谷歌混排透传/超时吞错、普通排版 Tab 错位、语音下拉压扁等存量缺陷**；**精简跨平台冗余运行时使便携包从 228.7 MB 瘦身至 37.5 MB** |
| v5.6.0 | 零闪烁零掉帧纯双缓冲 Popup 截图重构；集成 `RapidOcrNet 4.2` 本地离线 OCR、`SLANet-plus` 离线表格 Markdown/Excel、OpenAI 视觉大模型公式排版；新增谷歌免费双端点翻译与 OpenAI 兼容 / 本地 Ollama 翻译；全链路 HBITMAP 零编解码、大图压缩、DPAPI 加密、多屏负坐标、内联进度条真取消与 TTS 预取合并导出 |
| v5.5.7 | 截图结束立即隐藏遮罩并恢复光标；移除快捷键悬浮提示 |
| v5.5.6 | 空闲降频渲染、脏矩形上传、GDI 资源缓存等性能优化 |
| v5.5.5 | 标识符（下划线/驼峰）翻译；截图期间拦截 Win 键 |
| v5.4 | 智能选区（窗口自动检测）、更深压暗 |
| v5.3 | WinAppSDK 2.5.1 升级、单实例、设置页重构、单元测试 |

详细技术实现与问题复盘请阅读：
- [docs/技术文档-v6.23架构与演进.md](docs/技术文档-v6.23架构与演进.md)（本轮完整架构、算法原理与全量缺陷根治记录）
- [docs/技术文档-v4重构.md](docs/技术文档-v4重构.md)（早期 v4/v5 重构记录）

---

## 已知限制

- WinUI/UWP 应用的自动选区为**窗口级**（元素级检测需 UI Automation，暂未实现）
- 截图基于 GDI BitBlt，HDR 屏幕内容可能偏色

## 说明

- 本仓库不包含任何 API 密钥
- 百度云端 / OpenAI 兼容服务需自行申请并遵守对应服务条款

---

*by.ACCE · 2026-12-08*
