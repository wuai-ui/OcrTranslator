# 极客 OCR v4.0 代码质量优化记录

> 本次优化涵盖 10 个文件、8 类问题，共计 146 行新增 / 117 行删除。所有修改保持功能 100% 不变，仅提升代码质量与健壮性。

---

## 一、问题清单与修复

### 1. OcrModes.ByDisplayName 默认回退错误

| 项 | 内容 |
|---|------|
| 文件 | `Models/OcrMode.cs:60` |
| 问题 | 输入无效模式名时回退到 `All[1]`（"通用-含位置"），与 `SettingsService.DefaultOcrMode` 默认值 "通用-标准" 不一致 |
| 修复 | `return All[1]` → `return All[0]`（"通用-标准"） |

### 2. AppSettings.Set 不必要的 JSON 序列化

| 项 | 内容 |
|---|------|
| 文件 | `Services/AppSettings.cs:107-126` |
| 问题 | 每次 `Set` 都执行 `JsonDocument.Parse(JsonSerializer.Serialize(value))` 再 `.Clone()`，三步变一步即可 |
| 修复 | 统一改为 `JsonSerializer.SerializeToElement(value)`，一步到位 |

### 3. AppSettings 异常静默吞掉

| 项 | 内容 |
|---|------|
| 文件 | `Services/AppSettings.cs:47-50, 67-70` |
| 问题 | 配置文件读取/写入失败时 `catch {}` 完全无日志，用户配置丢失时无任何提示 |
| 修复 | `Load()` 加 `Logger.Warn`，`Save()` 加 `Logger.Error` |

### 4. BaiduTokenProvider 使用 DateTime.Now 做过期判断

| 项 | 内容 |
|---|------|
| 文件 | `Services/BaiduTokenProvider.cs`（6 处） |
| 问题 | `DateTime.Now` 受系统时钟变更影响（用户改时间、夏令时），可能导致 Token 提前过期或永不过期 |
| 修复 | 全部改为 `DateTimeOffset.UtcNow`，字段类型 `DateTime` → `DateTimeOffset` |

### 5. 四个服务各自创建独立 HttpClient 实例

| 项 | 内容 |
|---|------|
| 文件 | `BaiduOcrEngine` / `BaiduTranslator` / `BaiduSpeechSynthesizer` / `BaiduTokenProvider` / `App.xaml.cs` |
| 问题 | 4 个 `private static readonly HttpClient` 各自独立，无法复用 TCP 连接池 |
| 修复 | `App.xaml.cs` 注册单例 `HttpClient`，4 个服务改为构造函数注入共享实例 |

```csharp
// App.xaml.cs
services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
```

### 6. 字体列表每次打开设置页都全量枚举系统 API

| 项 | 内容 |
|---|------|
| 文件 | `Views/SettingsWindow.xaml.cs` / `Views/MainWindow.xaml.cs` |
| 问题 | `System.Drawing.FontFamily.Families` 是系统调用，每次打开设置页或重载配置时重复执行 |
| 修复 | `SettingsWindow` 增加 `static List<string>? _cachedFontNames` + `GetCachedFontNames()`，MainWindow 复用同一缓存 |

### 7. SaveToggleSettings 无批量写盘保护

| 项 | 内容 |
|---|------|
| 文件 | `Views/SettingsWindow.xaml.cs:354-377` |
| 问题 | 虽然外层 `SaveSettings_Click` 包了 `BeginBatch/EndBatch`，但 `SaveToggleSettings` 自身无防护，被单独调用时会频繁写盘 |
| 修复 | 方法内部自带 `BeginBatch/EndBatch` + `try/finally`，嵌套安全（计数式批量，内外层不冲突） |

### 8. SettingsWindow 重复定义 NativeMethods

| 项 | 内容 |
|---|------|
| 文件 | `Views/SettingsWindow.xaml.cs` 底部 / `Platform/Win32/NativeMethods.cs` |
| 问题 | SettingsWindow 内部有一个 `private static class NativeMethods`，包含键盘钩子 4 个 API，与共享类重复 |
| 修复 | 将 `LowLevelKeyboardProc` / `SetWindowsHookEx` / `UnhookWindowsHookEx` / `CallNextHookEx` / `GetModuleHandle` 移入 `Platform/Win32/NativeMethods.cs`，SettingsWindow 中删除私有类，改用 `Platform.Win32.NativeMethods.*` |

### 9. async void 方法缺少全局异常保护

| 项 | 内容 |
|---|------|
| 文件 | `Views/MainWindow.xaml.cs` |
| 问题 | `PlaySpeechButton_Click` 整体无 try-catch，内部任何异常都会导致 UI 状态不一致（IsSpeaking=true 无法恢复）；`PlayNextChunk` 的 `_ttsQueue.Dequeue()` 在 try 块外，异常时丢失 chunk |
| 修复 | `PlaySpeechButton_Click` 整体包裹 try-catch，失败时 `ResetSpeechState()`；`PlayNextChunk` 将 `Dequeue()` 移入 try 块内 |

---

## 二、附带清理

| 项 | 内容 |
|---|------|
| `Views/SettingsWindow.xaml.cs` | 删除未使用的 `_allOcrModes` 字段（17 项字符串数组，从未引用） |
| `Views/MainWindow.xaml.cs` | 移除未使用的 `using System.Linq` 和 `using System.Runtime.InteropServices` |
| `Views/SettingsWindow.xaml.cs` | `#nullable disable` 文件中使用 `List<string>?` 注解，加 `#nullable enable/disable` 局部开关消除 CS8632 警告 |
| `.gitignore` | 添加 `dotnet-install.ps1`（构建辅助脚本，不应入库） |

---

## 三、修改文件清单（10 个）

| 文件 | 改动类型 |
|------|---------|
| `Models/OcrMode.cs` | 默认值修正 |
| `Services/AppSettings.cs` | Set 简化 + 异常日志 |
| `Services/BaiduTokenProvider.cs` | DateTimeOffset + HttpClient 注入 |
| `Services/BaiduOcrEngine.cs` | HttpClient 注入 |
| `Services/BaiduTranslator.cs` | HttpClient 注入 |
| `Services/BaiduSpeechSynthesizer.cs` | HttpClient 注入 |
| `App.xaml.cs` | 共享 HttpClient 注册 |
| `Views/SettingsWindow.xaml.cs` | 字体缓存 + 批量保护 + NativeMethods 去重 + 清理 |
| `Views/MainWindow.xaml.cs` | async void 加固 + 字体缓存复用 + 清理 |
| `Platform/Win32/NativeMethods.cs` | 补充键盘钩子 API |

---

## 四、编译验证

```
dotnet msbuild OcrTranslator.csproj -p:Configuration=Debug -p:Platform=x64 -p:EnableCoreMrtTooling=false
```

结果：**编译成功，0 错误**（8 个预存警告为 CommunityToolkit.Mvvm 的 MVVMTK0045，与本次改动无关）

产物：
- `bin\x64\Debug\net10.0-windows10.0.19041.0\OcrTranslator.exe` (181KB)

---

*2026-06-29 · 极客 OCR v4.0 代码质量优化*

---

# 第二轮优化记录（2026-10-21）

> 两大用户反馈缺陷修复 + 全代码遍历发现的 9 项问题修复。

## 一、缺陷修复（用户反馈）

### 1. 括号开头的识别文本无法翻译

| 项 | 内容 |
|---|------|
| 根因 | `MainViewModel.TranslateCoreAsync` / `MainWindow.TranslateButton_Click` / `PlaySpeechButton_Click` 用 `text.StartsWith("(")` 区分占位符与真实内容，误伤以括号开头的真实文本（静默不翻译） |
| 修复 | 占位符/错误信息不再写入文本框（原文框留空走水印 + InfoBar 提示）；VM 新增 `TranslateFailed` 事件，翻译失败走 View 层 InfoBar；所有前缀判断删除，守卫只保留 `IsNullOrWhiteSpace` |

### 2. OCR 识别后程序焦点不对

| 项 | 内容 |
|---|------|
| 根因 | ① `ForceForeground` 的 AttachThreadInput 在异步 OCR 等待后受 Windows 前台锁制约不可靠；② 无条件 `SW_RESTORE` 会取消最大化；③ `_initialFocusSet` 只在首次激活聚焦原文框，OCR 恢复后键盘焦点丢失；④ QuickTranslate 翻译耗时期间前台切换会误粘贴到错误窗口 |
| 修复 | `ForceForeground` 重写为三级兜底（正常 Activate → 模拟 Alt 键绕前台锁 → AttachThreadInput）；`IsIconic` 时才 SW_RESTORE；OCR 收尾统一 `RestoreAfterOcr`（主窗前台化 → 关 Loading → Dispose 截图窗 → 聚焦原文框）；QuickTranslate 记录目标窗口句柄，粘贴前校验前台未变，变化则只存剪贴板 + InfoBar 提示 |

## 二、遍历发现的问题修复

| # | 文件 | 问题 | 修复 |
|---|------|------|------|
| 1 | `Platform/CaptureWindow.cs` + `MainWindow.xaml.cs` | **GDI 位图泄漏**：`Dispose()` 从未被调用，每次 OCR 泄漏 3 个屏幕大小位图 | 新增 `_closed` 幂等守卫（正常完成不误触 `Cancelled`）；MainWindow 在取消/完成两处调用 `Dispose()` |
| 2 | `Services/BaiduTranslator.cs` | 翻译 API 用 GET 拼 q，长文本超 URL 限制 | 改 `FormUrlEncodedContent` POST |
| 3 | `Services/HotkeyService.cs` | `RegisterHotKey` DllImport 缺 `SetLastError=true`，失败原因误报 | 补上声明 |
| 4 | `Services/BaiduTokenProvider.cs` | `UpdateCredentials` 只比较 ApiKey，改 SecretKey 不清缓存 | ApiKey/SecretKey 任一变化即清对应 Token |
| 5 | `App.xaml.cs` | 共享 HttpClient 15s 超时，高精度 OCR/长文翻译可能超时 | 提至 30s |
| 6 | `Models/OcrMode.cs` | 驾驶证/票据等 9 个键值对结果模式标记为 General，仍会被自动翻译 | 新增 `Structured` 构造参数，证件/车牌/票据全部标记 |
| 7 | `Services/BaiduTranslator.cs` | `SplitByLanguage` 纯标点开头独立成段，白耗按次计费配额 | 标点/数字不切分、不锚定，并入首个语言段 |
| 8 | `Views/SettingsWindow.xaml.cs` | System 模式下跟随系统暗色时 caption 按钮不反色 | 改用根元素 `ActualTheme`（类型 `ElementTheme`）判断 + 监听 `ActualThemeChanged` 实时更新 |
| 9 | 杂项 | `Closed` 处理器 if/else 重复；Logger 全同步写盘占 UI 线程；`AppSettings.Set/Save` 无锁 | Closed 去重；Logger 改混合模式（Error 同步、其余后台队列批量写、退出前 `Flush()`）；AppSettings 加锁（Monitor 可重入，嵌套安全） |

## 三、构建环境修复（本机）

- dotnet SDK 10.0.303 缺 PRI 任务 DLL（v3 时代 10.0.301 的手工补丁未随 SDK 升级迁移）→ 从残留目录复制 `AppxPackage` 修复
- VS Build Tools 2026 装回（winget + bootstrapper modify 补 `VC.Tools.x86.x64`；注意新版 `setup.exe modify` 不认 `--wait`，必须用 bootstrapper）
- BuildTools 的 MSBuild 同样缺 PRI DLL → 同方案复制
- `build.cmd` / `publish.ps1` 的 vswhere 补 `-products *`（否则查不到 BuildTools 产品线）

## 四、编译验证

VS MSBuild 全量重建：**0 错误**（预存 MVVMTK0045 警告与本次改动无关），产物 `bin\x64\Debug\net10.0-windows10.0.19041.0\OcrTranslator.exe`。

---

*2026-10-21 · 极客 OCR v4.0 第二轮优化*

---

# 第三轮优化记录（2026-10-26 ~ 2026-10-29）

## 一、焦点策略重构（2026-10-26）

| 项 | 内容 |
|---|------|
| 问题 | OCR 完成后强制聚焦原文框，光标闪烁、误输入，观感别扭 |
| 约束 | Windows 前台窗口必须有一个焦点元素，无法真正“无焦点” |
| 方案 | 默认聚焦不可见焦点池 `FocusSink`（0×0 `ContentControl`）；设置页新增「OCR 完成后聚焦原文框」开关（默认关） |
| 实现 | `MainWindow.RestoreAfterOcr()` 按 `SettingsService.OcrFocusOriginal` 分流 |

## 二、托盘「控制中心」偶发闪退（2026-10-29）

| 项 | 内容 |
|---|------|
| 现象 | 托盘右键 → 控制中心，偶发进程崩溃（无任何程序日志） |
| 系统日志 | `0xe0434352`（未处理托管异常）+ `0xc000041d`（致命用户回调异常），模块 KERNELBASE，同一进程 2 秒内两次 |
| 根因 | ① 托盘菜单命令在原生飞出回调中**同步创建 Window**，重入 XAML 合成器；② 设置窗构造调用 GDI+ `FontFamily.Families`（原生枚举，间歇性抛异常）；③ `ThemeService` 永久持有已关闭窗口元素 |
| 修复 | ① `DispatcherQueue.TryEnqueue(OpenSettingsWindow)`；② 字体枚举 try/catch + 回退列表；③ `ThemeService.RemoveRoot`（窗口关闭时注销）；④ `OpenSettingsWindow`/`LoadSettings` 全程 try/catch + InfoBar；⑤ 窗口几何值校验 |
| 诊断增强 | 开启 WER LocalDumps → `%LOCALAPPDATA%\GeekOCR_v4\crashdumps` |

## 三、构建工具链与脚本回退（2026-10-29）

- `build.cmd` / `publish.ps1`：优先 `vswhere -products *` 定位 VS MSBuild；缺失时回退 `dotnet build`，并提示 XAML 静默崩溃风险
- VS Build Tools 2026 组件：`ManagedDesktopBuildTools` + `VC.Tools.x86.x64`；仍需手工补 PRI 任务 DLL 到 BuildTools 的 `MSBuild\Microsoft\VisualStudio\v18.0\AppxPackage\`
- 脚本编码：PS 脚本需 UTF-8 **BOM**（PS 5.1 否则按 GBK 解析中文报语法错）；`build.cmd` 转 GBK 适配 cmd.exe
- 新版 VS 安装器 `setup.exe modify` 不支持 `--wait`（exit 87），补装组件须用 bootstrapper

## 四、应用名统一（2026-10-29）

UI 已改名「凝光 OCR」，同步残留的「极客 OCR」：托盘提示、设置窗标题、关于页、启动日志、Bootstrap 错误弹窗。内部标识保持 `OcrTranslator` / `GeekOCR_v4`（配置目录、注册表键、cuid）。

## 五、仓库迁移（2026-10-29）

原 `wuai-ui/OcrTranslator` 随 GitHub 账号停用；本地历史完整保留，迁至 `git@github.com:zfstorm/OcrTranslator.git` 并推送。

---

*2026-10-29 · 凝光 OCR v4.0 第三轮优化*
