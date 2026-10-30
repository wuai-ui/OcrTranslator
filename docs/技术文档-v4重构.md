# 凝光 OCR v5.3 技术文档

> 从 v3.0 到 v4.0：架构现代化（分层 + DI + MVVM）与 UI 前沿化（Mica + 三态主题 + Token 化）的完整重构记录。本文档沉淀全过程的问题、思路、方案与产物，供后续维护与同类项目参考。

> **当前状态（2026-10-29）**
> - 版本：v5.5.7（便携目录 `D:\OcrTranslator_V5.3`，发布包 `OcrTranslator_v5.3_x64.zip`）
> - 仓库：`git@github.com:zfstorm/OcrTranslator.git`（原账号仓库已失效，迁至新账号）
> - 分发：绿色便携（解压即用）；`installer/` 提供可选的每用户安装/卸载脚本
> - 构建：`build.cmd` / `publish.ps1` 优先 VS MSBuild（Build Tools 2026），缺失时自动回退 `dotnet build`

---

## 一、项目背景与重构目标

### 1.1 重构动机

v3.0 的技术栈选型已经是前沿（`.NET 10` + `WinUI 3` + `Windows App SDK 1.7` + 未打包便携部署），但存在三个核心问题：

| 维度 | v3 现状 | 问题 |
|------|---------|------|
| UI 主题 | 强制 `RequestedTheme="Light"` | 违背 2026「跟随系统暗色」主流 |
| UI 材质 | 无 Mica/Acrylic，纯白卡片 | 没用上 Win11 招牌视觉 |
| 样式管理 | 全部内联，硬编码 `#FFxxxxxx` | 无法换肤、无法适配暗色 |
| 架构 | 无 MVVM、无 DI、过程式 + 全 `static` | `MainWindow.xaml.cs` 沦为 861 行上帝类 |
| API 层 | `BaiduApi` 硬耦合百度 | 换引擎需大改 |
| 安全 | `BaiduApi.cs` 硬编码翻译密钥 | 泄露风险 |

**结论**：框架选型已最优，问题在「形似而神不至」——升级的本质是**兑现框架的现代能力**，而非推倒重来。截图引擎（纯 Win32 分层窗口）是优秀实现，应保留。

### 1.2 目标

在 `OcrTranslator_v4.0` 新建项目，**100% 保留全部现有功能**，仅升级架构与 UI。不动 v3.0/v2.0 等任何现有文件。

### 1.3 已确认决策

1. 主题：**跟随系统 + 三态切换**（亮 / 暗 / 自动）
2. 架构：**单项目内命名空间分层**（不拆类库，沿用未打包部署稳定性）
3. 范围：**纯重构 + 架构前瞻**（接口抽象铺路，不新增引擎）

---

## 二、技术选型与架构

### 2.1 目标目录结构

```
OcrTranslator_v4.0\
├── OcrTranslator.csproj      # v3 风格 csproj + MVVM/DI 包
├── app.manifest              # PerMonitorV2 DPI
├── Program.cs                # Bootstrap 显式入口
├── App.xaml(.cs)             # DI 容器 + 主题初始化
├── Abstractions/             # IOcrEngine / ITranslator / ISpeechSynthesizer / IBaiduTokenProvider
├── Models/                   # OcrMode / VoiceInfo / VoiceCatalog / AppTheme
├── Services/                 # 百度三引擎 + Token + 设置 + 主题 + 热键 + 剪贴板 + 截图 + 自启 + 窗口位置
├── Platform/                 # CaptureWindow（纯 Win32 截图）+ Win32/NativeMethods
├── ViewModels/               # MainViewModel（CommunityToolkit.Mvvm）
├── Views/                    # MainWindow / SettingsWindow / LoadingWindow
└── Styles/                   # Colors / Controls / Fonts / Theme
```

### 2.2 接口抽象（解耦百度，为换引擎铺路）

```csharp
IOcrEngine.RecognizeAsync(byte[] image, OcrMode mode) → string
ITranslator.TranslateAsync(string text, string toLang) → string
ISpeechSynthesizer.SynthesizeAsync(string text, VoiceInfo voice, ...) → byte[]
IBaiduTokenProvider          # OCR/Voice token 双检锁缓存
```

未来插 PaddleOCR 本地引擎、DeepL、Edge-TTS 只需新增实现类，DI 注册切换。

### 2.3 依赖注入

`App.xaml.cs` 建 `IServiceProvider`，挂 `App.Services` 静态属性。三个引擎接口 → 百度实现（单例），平台服务单例，ViewModel 瞬态。`OnLaunched` 解析 MainWindow。

### 2.4 渐进式 MVVM（CommunityToolkit.Mvvm）

**分工原则：可测试的纯状态/业务进 ViewModel，平台互操作留 View。**

- `MainViewModel`：`[ObservableProperty]` 文本/耗时/朗读状态 + `[RelayCommand]` 翻译
- View code-behind：截图 OCR 工作流、热键、剪贴板、TTS 播放、滚动同步（这些是 Win32/MediaPlayer 互操作）

---

## 三、UI 现代化方案

### 3.1 Mica 云母材质

```csharp
SystemBackdrop = new MicaBackdrop();  // 主窗口/设置窗口
SystemBackdrop = new DesktopAcrylicBackdrop();  // Loading 弹层（Glassmorphism 2.0）
```

### 3.2 三态主题切换

`ThemeService` 维护多窗口根元素列表，`Apply(theme)` 在所有根元素设 `RequestedTheme`（WinUI 运行时即时生效，无需重启）。持久化到 settings。

### 3.3 样式 Token 化

`Styles/Colors.xaml` 用 `ThemeDictionaries` 定义亮/暗双色值（AccentBrush / CardBackgroundBrush / TextPrimaryBrush 等），`Controls.xaml` 定义命名样式，**消灭所有硬编码 `#FFxxxxxx`**。

---

## 四、★ 核心问题与解决方案

### 4.1 dotnet CLI XamlCompiler 静默崩溃（最大坑，耗时约 2 小时）

**现象**：`dotnet build` 编译 v4，报：
```
error MSB3073: 命令"XamlCompiler.exe input.json output.json"已退出，代码为 1
```
**无任何错误输出，不生成 output.json。** 极易误判为环境/打包/SDK 版本问题。

**错误排查路径（全部排除）**：
- ✗ x:Bind 绑定 ViewModel 属性 → 移除仍崩
- ✗ App.xaml 引用外部 ResourceDictionary（ms-appx）→ 移除仍崩
- ✗ XAML 子文件夹 → 根目录仍崩
- ✗ x:Class 子命名空间 → 根命名空间仍崩
- ✗ CommunityToolkit.Mvvm / DI 包 → 注释仍崩
- ✗ csproj 的 None Remove / Page Update → 加了仍崩
- ✗ 对比 v3/v4 的 input.json → 结构完全一致

**转折点**：用户提示看历史文档，发现 **「dotnet CLI 不含 WinUI 3 的 PRI 编译任务」**。改用 **VS MSBuild** 编译，立刻报出真错：
```
XamlCompiler error WMC0011: Unknown member 'Columns' on element 'RadioButtons'
```

**根因**：`dotnet build` 自带的精简版 MSBuild + XamlCompiler，遇到 XAML 语义错误时**不报告而是直接崩溃**。只有 VS 完整 MSBuild 才正确报 `WMCxxxx` 错误。v3 能用 dotnet build 是因为它的 XAML 恰好无错。

**解决方案**：WinUI 3 项目**优先用 VS MSBuild 编译**：
```
"C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\MSBuild.exe" 项目.csproj -p:Configuration=Debug -p:Platform=x64
```
用 `vswhere -products *` 自动定位（Build Tools 产品线默认不在查询范围内）。本项目提供 `build.cmd` 双击编译；VS 缺失时自动回退 `dotnet build`（能编译，但 XAML 报错无 WMC 详情）。

**Build Tools 补充**：`ManagedDesktopBuildTools` 工作负载**不自带** PRI 任务 DLL，需把
`Microsoft\VisualStudio\v18.0\AppxPackage` 从完整 VS 或 dotnet SDK 目录复制到
`BuildTools\MSBuild\Microsoft\VisualStudio\v18.0\`；另需 `VC.Tools.x86.x64` 组件（XamlCompiler 会探测 `VC\Tools\MSVC`）。
dotnet SDK 侧同样缺该 DLL，复制到 `dotnet\sdk\<版本>\Microsoft\VisualStudio\v18.0\AppxPackage\` 后 `dotnet build` 才可用（SDK 升级后需重做）。

**教训**：手动运行 `XamlCompiler.exe input.json output.json` 若 `exit=1` 无输出，几乎肯定是 XAML 错误被 dotnet 吞了 → 换 VS MSBuild。

### 4.2 XAML/C# 编译错误（VS MSBuild 暴露后的批量修复）

| 错误 | 根因 | 修复 |
|------|------|------|
| `RadioButtons.Columns` 不存在 (WMC0011) | WinUI 控件属性名错 | 改 `MaxColumns` |
| `MicaKind` 命名空间不可用 (CS0234) | WinAppSDK 1.7 该版本 `MicaBackdrop.Kind` 不可用 | `new MicaBackdrop()`（不设 Kind）|
| `IServiceProvider.GetService<T>` 非泛型 (CS0308) | 缺扩展方法 using | 加 `using Microsoft.Extensions.DependencyInjection` |
| `HttpClientHandler.Timeout` 不存在 (CS0117) | Timeout 是 HttpClient 的属性 | `new HttpClient { Timeout = ... }` |
| `JsonElement.ArrayEnumerator.Select` 缺失 (CS1061) | 缺 Linq | 加 `using System.Linq` |
| `MainViewModel.TranslateAsync` 不可访问 (CS0122) | `[RelayCommand] private` 生成私有 | 改调 public `TranslateTextAsync` |
| `IReadOnlyList<>` 找不到 (CS0246) | 缺 using | 加 `using System.Collections.Generic` |
| `x:Class` 与 cs namespace 不匹配 | 改 x:Class 没同步改 cs | 两边统一命名空间 |

### 4.3 写盘卡顿 → 计数式批量

**现象**：点保存按钮卡一下；用户要求全面排查写盘。

**排查**：grep 所有 `AppSettings.Set` / `SettingsService` setter，定位写盘点：

| 位置 | 写盘次数 | 原因 |
|------|---------|------|
| SaveToggleSettings（字体循环）| 上百次 | 每个字体 toggle 一次写盘 |
| MainWindow 关闭 | 9 次 | 5 下拉框 + 4 窗口位置 |
| SettingsWindow 关闭 | 4 次 | 窗口位置 |
| WindowPlacementService.Save | 4 次 | 通用方法 |

**根因**：`AppSettings.Set` 每次都 `Save()`（整个 JSON 序列化写盘）。

**解决方案**：
1. AppSettings 加**计数式批量**（支持嵌套，内外层不冲突）：
```csharp
private static int _batchDepth;
public static void BeginBatch() { _batchDepth++; }
public static void EndBatch() { if (_batchDepth > 0 && --_batchDepth == 0) Save(); }
private static void Save() { if (_batchDepth > 0) return; ... }
```
2. 所有保存点包裹 `BeginBatch/EndBatch`（含 `WindowPlacementService.Save` 内部自带，任何调用方都安全）。

**效果**：字体上百次写盘 → 1 次；MainWindow 关闭 9 次 → 1 次。

### 4.4 下载提示覆盖译文 → InfoBar

**问题**：下载成功/失败用 `Vm.TranslatedText = "..."` 显示，覆盖译文。

**方案评估**：

| 方案 | 侵入性 | 成本 | 结论 |
|------|--------|------|------|
| InfoBar（WinUI 横幅）| 非侵入、自动消失 | 中 | ✅ 选此 |
| 底部状态栏 | 占常驻空间 | 低 | 占行 |
| ContentDialog | 弹窗打断 | 低 | 太重 |
| TeachingTip | 气泡指向控件 | 高 | 复杂 |

**实现**：MainWindow 底部加 `InfoBar`（Grid.Row=3，折叠时不占空间），`ShowInfo(severity, message)` 显示后 3.5 秒自动关。下载成功/失败、翻译空、朗读空、音频错误**全部走 InfoBar**，译文区永不被覆盖。

---

## 五、其他问题与修复

### 5.1 翻译慢 → 分段并行

`SplitByLanguage` 把中英混合文本分段，原串行 `foreach await`（每段一次 HTTP 往返）。改 `Task.WhenAll` 并行：
```csharp
var tasks = segments.Select(seg => seg.isTargetLang
    ? Task.FromResult(seg.text)
    : TranslateRawAsync(seg.text, "auto", toLang, ct)).ToArray();
return string.Concat(await Task.WhenAll(tasks));
```
多段时大幅加速。注：单段纯文本仍受百度 API 网络延迟限制（不可控）。

### 5.2 译文框不可编辑 → TwoWay

去掉 `IsReadOnly="True"`，绑定改 `Mode=TwoWay, UpdateSourceTrigger=PropertyChanged`。

### 5.3 快捷键录入

- 允许**单功能键**（F1-F12、PrintScreen、Pause 等）独立录制，不强制辅助键
- 修复按错卡死：失败时重置修饰键状态 + 不停止录制，可继续按

### 5.4 设置页 TAB 重排 + 快捷键独立

新顺序：① 系统设置 → ② API → ③ 快捷键 → ④ OCR 模式 → ⑤ 字体 → ⑥ 关于。快捷键从系统设置拆出独立 TAB。

### 5.5 左下角空白设置按钮

NavigationView 内置 Settings 齿轮（没绑定内容）。设 `IsSettingsVisible="False"` 隐藏。

### 5.6 按钮颜色

- 置顶按钮：去掉强制灰色 Foreground，ToggleButton 按下态自动反色
- 左/右字体按钮：颜色改与下拉框一致（继承默认）

### 5.7 启动焦点

首次激活时焦点到原文输入框（`FocusState.Programmatic`），不再落在右上角主题按钮。

### 5.8 设置页 caption 按钮

foreground 跟随主题（亮深暗白）+ hover 半透明背景，主题切换时 `UpdateCaptionColors()` 同步。

### 5.9 软件图标

PowerShell + System.Drawing 代码生成：蓝色渐变圆角 + 白色「OCR」，6 尺寸（16/32/48/64/128/256），手写 ICO 二进制（PNG 嵌入）。应用到 exe/任务栏/窗口/托盘。脚本 `gen-icon.ps1` 保留可调。

**踩坑**：PowerShell `DrawString` 把 `Rectangle` 当 `PointF`（重载解析），改用 `RectangleF` 明确类型。

---

## 六、功能保真清单（100% 保留）

| 功能 | v4 落点 |
|------|---------|
| 8 种 OCR 模式 + 结构化解析（银行卡/身份证/抗漂移排版）| BaiduOcrEngine + OcrModes |
| 智能中英方向 + 混合分段翻译 | BaiduTranslator + LanguageDetector |
| 4 分类 44 音色 TTS（HTTP+WS 双协议）| VoiceCatalog + BaiduSpeechSynthesizer |
| 文本切分排队播放 + 流释放 | MainWindow + MediaPlayer |
| 快捷翻译原地替换（Ctrl+C→译→Ctrl+V）| ClipboardService + QuickTranslate |
| Shift+S/F 系统热键 + 子类化 | HotkeyService |
| 托盘 / 开机自启 / 快捷键录制 | MainWindow / StartupService / SettingsWindow |
| 纯 Win32 截图选区（零闪烁/8 控制点）| Platform/CaptureWindow（原样保留）|
| OCR/翻译耗时统计 / 双栏滚动同步 / 字体切换 / 窗口位置记忆 / 强制前置 | 全部保留 |

---

## 七、最终产物结构

```
OcrTranslator/
├── 源码 ~35 文件（Abstractions/Models/Services/Platform/ViewModels/Views/Styles）
├── Assets/        app.ico（v4 生成）+ 6 尺寸 PNG
├── installer/     可选安装/卸载脚本（每用户安装，免管理员）
├── gen-icon.ps1   图标生成脚本（可调）
├── build.cmd      双击编译（VS MSBuild 优先，dotnet 回退）
├── publish.ps1    一键打包 Release → dist\OcrTranslator_v5.3_x64.zip
├── 依赖说明.md     终端用户运行时依赖 + 开发者编译依赖
├── OPTIMIZATION_LOG.md  代码质量优化记录（含历轮修复）
└── 历史版本记录/   v1~v3 开发过程与打包问题归档
```

---

## 八、编译与运行

**编译**（推荐 VS MSBuild；无 VS 时脚本自动回退 dotnet）：
```bash
# 方式1：双击 build.cmd（自动选择工具链）
# 方式2：命令行（VS Build Tools）
"C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\MSBuild.exe" ^
  OcrTranslator.csproj -p:Configuration=Debug -p:Platform=x64
# 方式3：无 VS 时
dotnet build OcrTranslator.csproj -c Debug -p:Platform=x64
```

**运行**：`bin\x64\Debug\net10.0-windows10.0.19041.0\OcrTranslator.exe`

**打包**：`publish.ps1` → `dist\OcrTranslator_v5.3_x64.zip`（框架依赖，约 16 MB）

**部署模式**：框架依赖（`SelfContained=false` + `WindowsAppSDKSelfContained=false`），依赖本机 .NET 10 Desktop Runtime + Windows App SDK 1.7 Runtime，不附带运行时（与 v3 一致）。

**编译时 exe 被占用**：直接 `powershell.exe -Command "Stop-Process -Name OcrTranslator -Force"` 关闭运行实例再编译（已授权，不用 taskkill 因 bash 转义 /F）。

---

## 九、与 v3 的完全隔离

| 项 | v3 | v4 |
|----|----|-----|
| 配置 | `%LOCALAPPDATA%\GeekOCR` | `%LOCALAPPDATA%\GeekOCR_v4` |
| 日志 | `GeekOCR\logs` | `GeekOCR_v4\logs` |
| 开机自启注册表键 | `GeekOCR` | `GeekOCR_v4` |
| TTS cuid | `geek_ocr` | `geek_ocr_v4` |

v4 首次启动为空配置，需重新填 API 密钥。两者可共存。

**安全修复**：清除了 v3 `BaiduApi.cs` 硬编码的翻译 AppID/SecretKey，全部走配置。

---

## 十、经验总结（供复用）

1. **WinUI 3 编译必须用 VS MSBuild**，`dotnet build` 的 XamlCompiler 遇 XAML 错误静默崩溃，不报告。这是本项目最耗时的一坑。
2. **`dotnet build` 静默崩（MSB3073 无输出）= XAML 语义错误被吞**，换 VS MSBuild 立见真错。
3. **配置存储的 Set 要批量**：循环里调 Set 会频繁写盘卡顿，用计数式 BeginBatch/EndBatch 兜底。
4. **提示消息不要覆盖业务内容**：用 InfoBar 非侵入横幅，而非塞进文本框。
5. **v3 → v4 重构**：框架已最优时，升级=兑现框架现代能力（Mica/主题/token/DI/MVVM/接口），而非换框架。
6. **未打包 WinUI 3 部署**：`WindowsPackageType=None` + `WindowsAppSDKSelfContained=false` + 显式 Bootstrap + JSON 配置（替代 ApplicationData.Current）。
7. **PowerShell DrawString**：用 `RectangleF` 而非 `Rectangle`（避免重载解析当 PointF）。
8. **Git Bash 的 taskkill**：`/F` 被转义成路径，改用 PowerShell `Stop-Process`。

---

## 十一、后续迭代记录（v4.0 交付后）

### 11.1 仓库部署
- **现行仓库**：`git@github.com:zfstorm/OcrTranslator.git`（2026-10-29 迁至新账号；SSH 认证账号 `zfstorm`）
- 原 `wuai-ui/OcrTranslator` 随账号停用，本地 `.git` 保留全部历史，可随时推送到新远端
- v4 独立 git 仓库（`.gitignore` 排除 bin/obj/dist/.vs）
- git 身份：`wuai-ui <1258392094@qq.com>`（历史提交保留；本机原配置为 `wanlonglong@cet-electric.com`，上一使用者遗留）

### 11.2 API KEY 安全验证
- v3 `BaiduApi.cs` 曾硬编码百度 OCR 密钥（值已脱敏，不再记录）→ v4 **彻底清除**
- KEY 只存 `%LOCALAPPDATA%\GeekOCR_v4\settings.json`（项目目录外，物理上不进 git）
- 四重验证：源码无硬编码 ✓ / 仓库无 settings.json ✓ / launchSettings.json 无 KEY ✓ / .gitignore 排除 ✓

### 11.3 DPI 多屏兼容性（继承 v3 物理像素方案）
- `app.manifest` 声明 `PerMonitorV2`
- `ScreenCaptureService`：Win32 `BitBlt` 取物理像素，刻意避免 `System.Drawing` 的 DPI 自动缩放
- `CaptureWindow`：纯 Win32 分层窗口，全物理像素坐标（原样保留自 v3）
- 多屏：`MonitorFromPoint` 定位鼠标所在显示器 + `GetMonitorInfo` 物理区域
- 结论：双屏/单屏/不同分辨率/不同 DPI 混搭均兼容

### 11.4 启动依赖检测 + 自动下载
- `Program.cs` Bootstrap 检测 WinAppSDK 1.7，缺失 → 弹友好框 + `ShellExecute` 自动打开下载页
- .NET 10 缺失 → 系统 apphost 自动提示
- 详见 `依赖说明.md`

### 11.5 打包与发布
- `publish.ps1`：本地一键打包（VS MSBuild Release x64 → `dist\OcrTranslator_v5.3_x64.zip`）
- `.github/workflows/release.yml`：GitHub Actions 在线编译 + artifact + tag 触发自动 Release
- 框架依赖部署：~180KB exe，目标机需 .NET 10 Desktop Runtime + Windows App SDK 1.7 Runtime

### 11.6 其他修复
- 翻译分段并行（`Task.WhenAll`）/ 译文框可编辑（TwoWay）
- 快捷键允许单功能键（F1-F12）+ 修复按错卡死
- 设置页 TAB 重排 + 快捷键独立 + 隐藏内置设置齿轮
- 写盘计数式批量（所有保存点）/ InfoBar 提示（不覆盖译文）
- 启动焦点到原文输入框 / 设置页 caption 按钮跟随主题
- v4 专属图标（PowerShell 生成）

### 11.7 第二轮优化（2026-10-21）

| 类别 | 修复 |
|------|------|
| **括号文本无法翻译** | 删除翻译/朗读路径所有 `StartsWith("(")` 前缀判断；占位符改走 InfoBar + 水印；失败提示不再写进译文框（VM 改抛 `TranslateFailed` 事件） |
| **OCR 后焦点异常** | `ForceForeground` 三级兜底（Activate → 模拟 Alt → AttachThreadInput）；仅最小化时 SW_RESTORE（不再取消最大化）；OCR 收尾聚焦原文框 |
| GDI 泄漏 | `CaptureWindow.Dispose()` 真正被调用（每次 OCR 曾泄漏 3 个屏幕位图）+ `_closed` 幂等守卫 |
| 翻译请求 | GET 拼 URL → POST 表单（长文本不再超限）；标点/数字不切段（省配额） |
| 其他 | 热键 `SetLastError`；Token 缓存含 SecretKey 失效；HttpClient 30s；证件/车牌/票据 9 模式标记 `Structured` 不自动翻译；Logger 混合写盘；AppSettings 加锁；caption 跟随实际主题 |

详见 `OPTIMIZATION_LOG.md`。

### 11.8 焦点池（2026-10-26）

Windows 前台窗口必须有焦点元素，无法真正“无焦点”。改为默认把焦点引到不可见的 `FocusSink`（0×0 `ContentControl`）：窗口置前但不显示光标、不会误输入；设置页新增「OCR 完成后聚焦原文框」开关（默认关闭），需要立即 Ctrl+A/Ctrl+C 时可开启。

### 11.9 托盘「控制中心」闪退修复（2026-10-29）

**现象**：托盘右键 → 控制中心偶发崩溃（`0xe0434352` + `0xc000041d`，异常从原生回调穿出，`Application.UnhandledException` 兜不住）。

**修复**：
- 托盘菜单命令改为 `DispatcherQueue.TryEnqueue(OpenSettingsWindow)`，避免在飞出回调里同步创建 Window 重入 XAML
- `GetCachedFontNames()` 的 GDI+ 原生枚举加 try/catch + 回退字体列表
- `ThemeService` 关闭窗口时注销根元素（`RemoveRoot`）
- `OpenSettingsWindow` / `LoadSettings` 全程 try/catch（异常记日志 + InfoBar，不再终止进程）；窗口几何值校验
- 已开启 WER LocalDumps：`%LOCALAPPDATA%\GeekOCR_v4\crashdumps`

### 11.10 构建工具链与回退（2026-10-29）

- `build.cmd` / `publish.ps1`：优先 `vswhere -products *` 找 VS MSBuild；未安装则自动回退 `dotnet build`（并提示 XAML 错误无 WMC 详情）
- Build Tools 2026 安装组合：`Microsoft.VisualStudio.Workload.ManagedDesktopBuildTools` + `Microsoft.VisualStudio.Component.VC.Tools.x86.x64`
- 仍缺 PRI 任务 DLL，需手工复制 `AppxPackage` 到 BuildTools MSBuild 目录（见第四章 4.1）
- 注意：新版 VS 安装器 `setup.exe modify` 不认 `--wait`（exit 87），补装组件必须用 bootstrapper（`vs_BuildTools.exe`）

### 11.11 分发形态（2026-10-29）

- **默认绿色便携**：`publish.ps1` 产出的 zip 解压即用；运行目录 `D:\OcrTranslator_V5.0`
- `installer/` 保留可选的每用户安装/卸载脚本（`%LOCALAPPDATA%\Programs\OcrTranslator` + 快捷方式 + 「应用和功能」注册）。当前不使用，用户明确偏好解压即用
- 应用显示名统一为「凝光 OCR」（设置页标题/关于/托盘/启动日志/错误弹窗），内部标识仍为 `OcrTranslator` / `GeekOCR_v4`

### 11.12 迁移备份（2026-10-26）

桌面 `项目打包_2026-10-26\` 按项目分子目录保存迁移备份：`OcrTranslator\`、`GoldBoard\`、`AutoNetGuard\`、`testcase-generate\`、`typora_ACE\`。各包均含完整 `.git` 历史并做过解压还原验证；签名密钥按安全策略不入包。

### 11.13 技术升级评估（2026-10-29）

详见 **[docs/技术升级评估-2026-10.md](docs/技术升级评估-2026-10.md)**。核心结论：

- 架构方向正确（.NET 10 + WinUI 3 + DI + MVVM），但 **WinAppSDK 1.7 已停止支持**，应升级到 2.5.x
- 优先项：SDK 升级 + Bootstrap 同步、单实例、MVVM partial 属性、设置页 SettingsCard 重构（现在每次打开创建 175 个 ToggleSwitch）
- UI 现代化：TitleBar 控件、CommandBar 瘦身、SystemBackdropElement、KeyboardAccelerator、首启配置向导
- 暂缓：Native AOT（WinUI AOT 仍预览）、换框架

---

*最后更新：2026-10-29 · 凝光 OCR v5.3 · github.com/zfstorm/OcrTranslator*

### 11.14 v5.3 全量升级实施（2026-10-29）

按《技术升级评估》完成第一轮全量升级：

| 项 | 实施内容 |
|----|---------|
| SDK | Windows App SDK **1.7 → 2.5.1**；Windows SDK BuildTools → 10.0.26100.4654；Bootstrap `0x00020005` |
| 依赖 | H.NotifyIcon 2.4.1、CommunityToolkit.Mvvm 8.4.2、SettingsControls 8.2.251219；移除未用 Lottie |
| 单实例 | `AppInstance.FindOrRegisterForKey` + 激活转发，第二实例唤出已有窗口后退出 |
| MVVM | `[ObservableProperty]` 字段 → partial 属性，MVVMTK0045 清零 |
| 设置页 | `SettingsCard` 布局 + 模式/字体列表虚拟化 + 字体搜索 + 密钥改 PasswordBox |
| 工具栏 | 语音相关 4 个下拉框收进「语音」Flyout |
| 快捷键 | 新增 Ctrl+, 打开控制中心；Ctrl+Enter 翻译 |
| HTTP | `IHttpClientFactory` 命名客户端 + `RetryHandler`（网络异常/5xx/408/429 退避重试） |
| 测试 | 新增 `tests/OcrTranslator.Tests`（xUnit），语言分段/方向判定 11 项用例全部通过 |
| 验证 | Debug/Release 构建 0 错误；单实例、设置页、托盘、热键运行验证通过 |

第二轮（待办）：内置 `TitleBar` 控件替换手写标题栏、`SystemBackdropElement` 卡片材质、首启 API Key 向导、可访问性细化、Native AOT 评估。

### 11.15 v5.4 智能选区（2026-10-29）

- **自动区域检测**：进入截图模式即检测光标下的窗口（经典 Win32 应用可下钻到子控件），显示蓝色默认选框；单击直接采用该区域，拖动则改为手动框选（超过 4px 阈值）
- 检测在 **120ms 独立定时器**中执行（绝不在鼠标钩子内调用外部窗口 API，避免被无响应程序阻塞）；使用 `DwmGetWindowAttribute` 取边框，`IsHungAppWindow` 跳过卡死窗口
- 压暗强度 100 → 140（约 55%），更接近主流截图工具观感
- 修复拖动瞬间整屏闪变：进入截图模式即显示压暗画面，拖动只"挖亮"选区
- 已知限制：WinUI/UWP 应用只暴露顶层 HWND，检测粒度到窗口级；元素级（如 Snipaste 的 Tab 切换）需 UI Automation，列为后续增强

### 11.16 v5.5 标识符翻译与 Win 键拦截（2026-10-29）

- **下划线/驼峰标识符可翻译**：翻译前用 `TextNormalizer` 规范化（`rack_row` → `rack row`、`ScreenCaptureService` → `Screen Capture Service`），避免百度翻译把代码 token 原样返回；新增 6 项单元测试
- **截图期间拦截 Win 键**：键盘钩子吞掉 LWIN/RWIN 的按下与抬起，开始菜单/系统面板不再盖在选区遮罩之上

### 11.17 v5.5.7 钩子瘦身（2026-10-29）

- 鼠标/键盘钩子内不再做任何绘制：只更新坐标状态并置脏标记
- 绘制、Topmost 重申、自动选区检测统一由 16ms `DispatcherQueueTimer` 执行
- 根因：钩子内整屏 BitBlt + UpdateLayeredWindow 超过 LowLevelHooksTimeout，Windows 会静默移除钩子，导致 Win 键拦截失效
- 效果：钩子始终快速返回，Win 键在截图期间可稳定拦截；拖动渲染限帧 60fps

### 11.18 v5.5.7 渲染性能优化（2026-10-30）

- 置顶/收弹层降到 ~480ms 一次，窗口检测 ~256ms 且光标未动时跳过（原每 16ms 强制 SetWindowPos，导致 DWM 持续重排）
- 缓存 GDI 资源（三个内存 DC、字体、画笔），不再每帧创建/销毁
- 绘制改为局部重绘：只清除上次选区区域，不再每帧整屏 BitBlt（8MB）
- `UpdateLayeredWindowIndirect` + 脏矩形：只向 DWM 上传变化的区域
- 鼠标/键盘钩子只记录状态，渲染由 16ms 定时器统一调度
