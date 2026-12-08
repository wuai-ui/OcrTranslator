---
name: ocr-translator-dev
description: BabelLens（原凝光 OCR，v6.23 · WinUI 3 + .NET 10）项目开发规范、Fluent 2 UI 规范、混合 OCR 架构指南与常见坑速查。触发：在本项目新增功能、修改代码、优化界面或了解架构与规范时。
---

# BabelLens v6.23 开发与架构规范指南

本 skill 指导如何在此项目中正确开发与排障，避免重蹈已知坑。完整架构与演进详见 `README.md` 与 `docs/技术文档-v6.23架构与演进.md`。

## 一、项目概览

- 品牌与版本：**BabelLens v6.23**（内部程序集与 exe 沿用 `OcrTranslator`，配置/日志/模型目录沿用 `%LOCALAPPDATA%\GeekOCR_v4`，老版本零迁移成本）
- 技术栈：`.NET 10` + `WinUI 3` + `Windows App SDK 2.5.1` + 未打包便携部署（`WindowsPackageType=None`，框架依赖，x64 精简包约 37.5 MB）
- 架构：单项目内分层 + DI 容器 + MVVM（CommunityToolkit.Mvvm）+ 多引擎路由（`OcrEngineRouter` / `TranslatorRouter`）+ 在线×离线并行空间融合（`HybridSpatialLayoutAligner`）
- 目录：`Abstractions / Models / Services / Platform / ViewModels / Views / Styles / docs / tests`

## 二、★ 编译与打包铁律（最重要）

1. **必须用 VS MSBuild，禁止 `dotnet build` 编译主项目**：
   ```powershell
   & "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\MSBuild.exe" OcrTranslator.csproj -p:Configuration=Release -p:Platform=x64 -nologo -v:minimal
   ```
   原因：`dotnet build` 的 XamlCompiler 遇 XAML 语义错误会静默崩溃（`MSB3073` 无输出）。纯逻辑单测用 `dotnet test tests/OcrTranslator.Tests/OcrTranslator.Tests.csproj -c Release`。
2. **文件锁定处理**：编译前若 `OcrTranslator.exe` 在运行，先执行 `Stop-Process -Name OcrTranslator -Force -ErrorAction SilentlyContinue`。
3. **打包必须裁剪非 `win-x64` 运行时**：`RapidOcrNet`/`OnnxRuntime`/`SkiaSharp` 会带入 `ios`/`android`/`osx-*`/`linux-*`/`win-arm64`/`win-x86`（~190 MB 冗余）；`publish.ps1` 与 `.github/workflows/release.yml` 均需删除 `runtimes/` 中除 `win-x64` 与 `win` 外的目录。
4. **切勿在隔离终端桌面启动 GUI**：若终端运行在 Windows 隔离桌面（`exebox-...`），启动 `OcrTranslator.exe` 会把窗口跑在不可见桌面并霸占单实例锁 `OcrTranslator.Main`，导致真实桌面无法打开程序。

## 三、核心架构与开发规范

1. **C# nullable 启用**（`<Nullable>enable</Nullable>`），严格遵循分层命名空间（Views 的 `x:Class` 必须与 cs namespace 一致）。
2. **DI 与配置**：服务在 `App.xaml.cs` 注册；View 须在 `InitializeComponent` 前从 `App.Services` 解析依赖；配置走 `SettingsService` 强类型属性，循环写入必须包裹 `AppSettings.BeginBatch()`/`EndBatch()`；API 密钥必须走 `AppSettings.GetSecret/SetSecret`（Windows DPAPI）。
3. **OCR 路由与混合融合规范**：
   - 本地主力为 `ch_PP-OCRv4_det_mobile.onnx + ch_PP-OCRv5_rec_mobile.onnx`（紧框检测 + 高精识别），搭配 `PreprocessForDetection`（双线性无振铃放大 + 四边独立背景色延展）与 `RecMaxDegreeOfParallelism = 2..4`；
   - 离线子模式（`OfflineSubMode`）与百度默认模式（`DefaultOcrMode`）必须解耦保存，避免切引擎互相覆盖；
   - 百度无坐标接口是否启用离线空间融合由可选开关 `BaiduUseOfflineLayout` 控制（默认关闭），融合算法统一走 `HybridSpatialLayoutAligner`（全局单调 DP + 锚点间隙 1-to-1 全量位置替换 + 边距补位），最终全部汇入 `OcrLayoutFormatter`（普通模式禁 `\t` 改用均匀空格）。
4. **Fluent 2 极简 UI 与字体规范**：
   - 禁止毛玻璃（`MicaBackdrop` / `DesktopAcrylicBackdrop`），统一使用 `Styles/Colors.xaml` 纯色层级 + 1px 细线；
   - 纯净 40px 标题栏（矢量标识，不用模糊 32px PNG 和微软雅黑伪 `SemiBold`）与 50px 统一 32px 高度命令栏分层清晰；
   - 全局覆写 `ContentControlThemeFontFamily` 为 `HarmonyOS Sans SC, MiSans, Noto Sans SC, Segoe UI Variable Text, Microsoft YaHei UI`，正文默认 `15px`、`22×16` 留白；
   - 非侵入提示统一走 `ShowInfo(InfoBarSeverity, msg)`，禁止把提示写入译文/原文框；长耗时操作走内联进度条 + 真 `CancellationTokenSource` (`ESC`)；
   - **禁止给通用 `ComboBox` Style 写固定 `Height`**（带 `Header` 的 ComboBox 会在 Flyout 中被压成 6px 细条）；`Style` 内也不可写 `<Setter Property="Resources">`（XAML 编译报错）。
5. **异步与异常规范**：
   - 捕获 `OperationCanceledException` 时必须加 `when (ct.IsCancellationRequested)` 守卫，防止 `HttpClient` 超时（`TaskCanceledException`）被当作用户取消静默吞掉；
   - `AppInstance.Activated` 等后台 RPC 回调必须派发到 `MainWindowInstance?.DispatcherQueue.TryEnqueue(...)`，禁止调用 `DispatcherQueue.GetForCurrentThread()`（后台线程恒为 `null`）。

## 四、常见坑速查

| 现象 | 原因 | 解决 |
|------|------|------|
| MSB3073 XamlCompiler 退出 1 无输出 | `dotnet build` 静默崩 | 换 VS MSBuild 看 `WMCxxxx` |
| Flyout 里带 Header 的 ComboBox 被压成细条 | Style 里写了固定 `Height="30"` | 改用 `MinHeight="32"`，固定高度仅加在无 Header 的单个控件上 |
| 最小化托盘后双击 exe 唤不出窗口 | `AppInstance.Activated` 跑在后台线程，`GetForCurrentThread()` 为 `null` | 改用 `MainWindowInstance?.DispatcherQueue.TryEnqueue(...)` |
| 谷歌翻译超时没有任何错误提示 | `catch (OperationCanceledException)` 误吞了 `TaskCanceledException` 超时 | 加 `when (ct.IsCancellationRequested)` 守卫区分超时与主动取消 |
| 谷歌翻译中英混排原样返回不译成中文 | `sl=auto` 因开头少量汉字误判 `src=zh-CN` 直接透传 | 混排显式指定 `sl=en`/`sl=zh-CN`，并做 `IsSameLanguage` 兜底重试 |
| 普通 OCR 结果短词粘连（`hx管理员`）或异常缩进 | WinUI `TextBox` 中 `\t` 吸附固定 8 字符 Tab Stop | 普通排版改用均匀空格（2/3 空格），`\t` 仅用于 Excel TSV 模式 |
| 窄选区截断尾部 / 12px 灰字漏字母 | `Padding=16` 不足、`ImgResize=1024` 压扁宽条、`CatmullRom` 振铃光晕 | 双线性无振铃 `1.5x-2.0x` 放大 + 四边独立背景延展 `48px` + `v4_det` 紧框检测 |
| 便携 zip 体积高达 228 MB | NuGet 带入 iOS/Android/macOS/Linux/ARM64 原生库 | 打包前清理 `runtimes/` 仅保留 `win-x64` 与 `win`（降至 37.5 MB） |
| 隔离桌面运行 exe 占住单实例锁 | `exebox-...` 隔离桌面启动的 GUI 在真实桌面不可见 | 不在隔离终端拉起 GUI；发版后清空开发目录 `bin`/`dist` 避免双实例冲突 |
