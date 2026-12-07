---
name: ocr-translator-dev
description: 凝光 OCR v5.6（WinUI 3 + .NET 10）项目开发规范、极简 UI 审美指南与新增功能手册。触发：在本项目新增功能、修改代码、优化界面或了解架构与规范时。
---

# 凝光 OCR v5.6 开发与 UI 规范指南

本 skill 指导如何在此项目中正确开发，避免重蹈已知坑。完整背景见仓库 `README.md`。

## 一、项目概览

- 技术栈：.NET 10 + WinUI 3 + Windows App SDK 2.5.1 + 未打包便携部署（`WindowsPackageType=None`，框架依赖）
- 架构：单项目内分层 + DI 容器 + 渐进式 MVVM（CommunityToolkit.Mvvm）+ 多引擎路由（`OcrEngineRouter` / `TranslatorRouter`）
- 配置/日志：`%LOCALAPPDATA%\GeekOCR_v4`（密钥使用 Windows DPAPI 当前用户加密，原子写盘）
- 目录：`Abstractions / Models / Services / Platform / ViewModels / Views / Styles`

## 二、★ 编译铁律（最重要）

**必须用 VS MSBuild，禁止 `dotnet build`**：
```bash
# 方式1：双击 build.cmd
# 方式2：命令行
"C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" OcrTranslator.csproj -p:Configuration=Debug -p:Platform=x64
```

**原因**：`dotnet build` 的 XamlCompiler 遇 XAML 语义错误会**静默崩溃**（`MSB3073` 退出 1、无任何输出、不生成 output.json），极易误判为环境问题。VS MSBuild 才报真实 `WMCxxxx` 错误。

**exe 被占用**：`powershell.exe -Command "Stop-Process -Name OcrTranslator -Force"`（用户已授权直接 kill，不用问；勿用 `taskkill /F`，bash 会转义）。

## 三、代码规范

1. **C# nullable 启用**（`<Nullable>enable</Nullable>`）。新代码 nullable 安全；搬 v3 旧代码可加 `#nullable disable` 文件头零风险保真。
2. **命名空间分层**：`OcrTranslator.Abstractions/Models/Services/Platform/ViewModels/Views`。**Views 的 `x:Class` 必须与 cs namespace 完全一致**（不一致会触发 XamlCompiler 崩溃）。
3. **字符串字面量用单引号**（Windows 中文引号变异坑，见全局 AGENTS.md）。
4. **DI 注入**：服务在 `App.xaml.cs` 的 `ConfigureServices()` 注册（接口→实现用单例，ViewModel 用瞬态）。View 在构造内 `InitializeComponent` **之前**从 `App.Services.GetService<T>()` 取服务（x:Bind 依赖此时序）。
5. **配置读写**：用 `SettingsService` 强类型属性（底层 `AppSettings`），勿直接散用 `AppSettings.Set`。
6. **写盘批量**：循环里调 `Set` 必须 `AppSettings.BeginBatch()`/`EndBatch()` 包裹（计数式，支持嵌套）。典型：保存字体列表、窗口关闭保存多个状态。
7. **用户提示用 InfoBar**（`ShowInfo(InfoBarSeverity, msg)`），**禁止把提示塞进译文/原文文本框**覆盖业务内容。
8. **极简去毛玻璃 UI 审美规范（v5.6 起）**：
   - **禁止毛玻璃**：不使用 `MicaBackdrop` / `DesktopAcrylicBackdrop`，统一使用 `Styles/Colors.xaml` 定义的纯色分层表面（Canvas → Card → PaneHeader）+ 1px 精细边框建立层级；
   - **克制配色**：全窗口仅主操作 CTA（截图识别）使用单一主强调色（`AccentBrush`），禁止把次要工具栏按钮做成五颜六色的彩色药丸；低频系统/栏头操作统一用 `GhostIconButton` / `GhostToggleButton`；
   - **非侵入反馈与真取消**：长耗时操作一律走主窗口内联进度条（`ProgressBar`）+ 真 `CancellationTokenSource` 支持 `ESC` 取消，禁止再引入独立的模态/置顶 LoadingWindow 弹窗抢焦点；
   - **标题栏规范**：拖拽区与右侧操作按钮分列隔离，仅对拖拽区调 `SetTitleBar(...)`，且标题栏系统按钮颜色必须监听 `ActualThemeChanged` 实时同步。
9. **主题跟随系统**：`ThemeService` 管理三态（亮/暗/自动），勿在某元素强制 `RequestedTheme="Light"`。
10. **Win32 PInvoke 与物理像素截图**：PInvoke 集中于 `Platform/Win32/NativeMethods.cs`；截图链路采用原生 `HBITMAP` 零整屏 PNG 编解码直通（`ScreenCaptureService` → `CaptureWindow`），仅在选区确认时对裁剪区编码一次。
11. **安全与配置**：API 密钥走 `AppSettings.GetSecret/SetSecret`（Windows DPAPI 本机用户级加密，兼容老明文）并原子写盘，**严禁硬编码**。

## 四、如何新增功能（场景化）

### 场景 A：新增 OCR/翻译/TTS 引擎（如本地 PaddleOCR、DeepL、Edge-TTS）
1. `Services/` 新增实现类，实现 `IOcrEngine` / `ITranslator` / `ISpeechSynthesizer`
2. `App.xaml.cs` 的 `ConfigureServices()` 注册：`s.AddSingleton<IOcrEngine, PaddleOcrEngine>()`
3. 设置页加引擎选择 UI（存配置）
4. **无需改 View**（接口已解耦，这就是分层的好处）

### 场景 B：新增一个设置项
1. `SettingsService` 加属性（get/set 走 AppSettings，带默认值）
2. `Views/SettingsWindow.xaml` 加控件 + `.xaml.cs` 加 LoadSettings 读取 / SaveSettings_Click 保存
3. 保存路径若涉及多个 Set，用 `BeginBatch/EndBatch`
4. 主窗口需响应：`SettingsWindow.Closed` 回调里调 `ReloadSettingsFromLocal()`

### 场景 C：新增一个 UI 窗口（Window）
1. `Views/` 加 `XxxWindow.xaml(.cs)`：`x:Class="OcrTranslator.Views.XxxWindow"`，cs `namespace OcrTranslator.Views`
2. csproj 加：
   ```xml
   <None Remove="Views\XxxWindow.xaml" />
   <Page Update="Views\XxxWindow.xaml"><Generator>MSBuild:Compile</Generator></Page>
   ```
3. **用 VS MSBuild 编译**验证（dotnet 会静默崩）
4. 颜色用 token，主题 `_theme.ApplyTo(this.Content)`

### 场景 D：新增/改快捷键
- 录制逻辑在 `SettingsWindow.xaml.cs` 的 `HookCallback`（已支持单功能键 F1-F12 + 组合键，失败自动重置可继续录）
- 注册在 `HotkeyService.RegisterHotkey`（系统级 RegisterHotKey + 子类化）
- 默认值在 `SettingsService.OcrHotkey` / `TranslateHotkey`

### 场景 E：用 WinUI 控件属性（易踩坑）
- 不确定属性名 → **VS MSBuild 编译看 WMC 错误**
- `RadioButtons` 用 `MaxColumns`（不是 `Columns`）
- `MicaBackdrop` 不要设 `Kind`（直接 `new MicaBackdrop()`，`MicaKind` 在 WinAppSDK 1.7 不可用）
- `IServiceProvider.GetService<T>()` 需 `using Microsoft.Extensions.DependencyInjection`

## 五、常见坑速查

| 现象 | 原因 | 解决 |
|------|------|------|
| MSB3073 XamlCompiler 退出 1 无输出 | dotnet build 静默崩 | 换 VS MSBuild |
| exe 复制失败（文件锁定）| 程序运行中 | `powershell Stop-Process -Name OcrTranslator -Force` |
| 保存按钮卡顿 | 循环 Set 频繁写盘 | BeginBatch/EndBatch |
| 提示覆盖了译文 | `Vm.Text = msg` | 用 `ShowInfo` (InfoBar) |
| 截图 DPI 错位/模糊 | System.Drawing 自动缩放 | 用 Win32 BitBlt 物理像素（已实现）|
| x:Class 编译崩 | 与 cs namespace 不一致 | 两边统一命名空间 |
| 手动 XamlCompiler exit=1 无输出 | XAML 错被吞 | 换 VS MSBuild 看 WMC |
| PowerShell DrawString 报 PointF | Rectangle 重载解析 | 用 `RectangleF` |
| MSB4062 找不到 Pri.Tasks.dll | dotnet SDK/BuildTools 精简版缺 PRI 任务 | 从完整 VS 或旧 SDK 目录复制 `Microsoft\VisualStudio\v18.0\AppxPackage` 到对应 MSBuild/SDK 目录（v3/v4 都踩过）|
| vswhere 找不到 MSBuild（装的是 BuildTools）| 默认不查 BuildTools 产品线 | vswhere 加 `-products *` |
| setup.exe modify 报 exit 87 | 新版安装器不认 `--wait` | 用 bootstrapper（vs_BuildTools.exe）传 `--wait` |
| VS MSBuild 报 GetLatestMSVCVersion 失败 | 缺 VC 工具集 | 装 `Microsoft.VisualStudio.Component.VC.Tools.x86.x64` |
| CS0103 ActualTheme 不存在 | WinAppSDK 1.7 无该枚举名 | 属性类型是 `ElementTheme`，比较用 `ElementTheme.Dark` |
| 打包 zip 丢 `.git`（隐藏目录）| `Compress-Archive` 通配符与 .NET Fx `ZipFile.CreateFromDirectory` 都跳过隐藏项 | 用 `[IO.Compression.ZipArchive]` 自行遍历 `Get-ChildItem -Force` 写入 |
| 备份 zip 解压后 git 报 not a repository | 只写文件条目，`.git\refs` 等空目录丢失 | 打包时**同时写入目录条目**（`CreateEntry(rel + '/')`），压完解压跑 `git log` 验证 |
| bsdtar 压业务目录崩溃 (0xC0000005) | 含特定 Office 文档的目录触发 | 改用 ZipArchive 遍历方案，勿依赖 tar |

## 六、目录约定

| 视角/目录 | 说明 |
|---|---|
| `Abstractions/` | 接口（`IOcrEngine`/`ITranslator`/`ISpeechSynthesizer`/`IBaiduTokenProvider`） |
| `Models/` | 数据（`OcrMode`/`VoiceInfo`/`VoiceCatalog`/`AppTheme`） |
| `Services/` | 百度三引擎、Windows 原生离线 OCR、OpenAI 兼容翻译、引擎路由器（`OcrEngineRouter`/`TranslatorRouter`）、图片压缩与排版、Token/Settings/Theme/Hotkey/Clipboard/ScreenCapture/Startup/WindowPlacement/AppSettings/Logger/LanguageDetector |
| `Platform/` | Win32（`CaptureWindow` 物理像素分层截图引擎 + `Win32/NativeMethods`） |
| `ViewModels/` | MVVM（`MainViewModel`/`SettingsViewModel`，`[ObservableProperty]`/`[RelayCommand]`） |
| `Views/` | XAML 窗口（`MainWindow`/`SettingsWindow`） |
| `Styles/` | `Colors`/`Controls`/`Fonts`/`Theme` 极简纯色分层资源字典 |
| `Assets/` | 图标（`app.ico` + 6 尺寸 PNG） |

## 七、提交与发布

```bash
git add . && git commit -m "<type>: <说明>" && git push origin main
```
- type：`feat`(新功能) / `fix`(修复) / `docs`(文档) / `refactor`(重构)
- 提交者：`wuai-ui <1258392094@qq.com>`（已配，勿改回旧值）

**发 Release**：
```bash
git tag v4.x
git push origin v4.x
```
GitHub Actions 自动编译 + 创建 Release + 附 x64 zip。

---

*遇到新坑请补充到本 skill 的「常见坑速查」，避免重复踩。*
