using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;
using OcrTranslator.Platform;
using OcrTranslator.Platform.Win32;
using OcrTranslator.Services;
using OcrTranslator.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace OcrTranslator.Views
{
    public sealed partial class MainWindow : Window
    {
        // ── 注入服务 ──────────────────────────────────────────
        private readonly SettingsService _settings;
        private readonly ThemeService _theme;
        private readonly IOcrEngine _ocrEngine;
        private readonly RapidOcrLocalEngine _rapidOcr;
        private readonly OfflineTableOcrEngine _tableOcr;
        private readonly ITranslator _translator;
        private readonly ISpeechSynthesizer _speech;
        private readonly ScreenCaptureService _screenCapture;
        private readonly ClipboardService _clipboard;
        private readonly WindowPlacementService _windowPlacement;
        private readonly IBaiduTokenProvider _tokenProvider;
        private readonly AppUpdateService _updater;
        private AppUpdateService.UpdateCheckResult? _pendingUpdate;

        // ── ViewModel（x:Bind 目标，须在 InitializeComponent 前赋值） ──
        public MainViewModel Vm { get; }

        // ── 热键系统 ──────────────────────────────────────────
        private HotkeyService _hotkeyManager;

        // ── 截图 & OCR 取消状态 ───────────────────────────────
        private bool _isCapturing;
        private CaptureWindow? _captureWindow;
        private CancellationTokenSource? _ocrCts;
        private CancellationTokenSource? _trayTrimCts;

        // ── TTS（支持下一段预取 + 完整分片合并下载） ───────────
        private CancellationTokenSource? _ttsCts;
        private bool _isTtsCoolingDown;
        private readonly MediaPlayer _mediaPlayer = new();
        private readonly Queue<string> _ttsQueue = new();
        private readonly List<byte[]> _recordedAudioChunks = new();
        private Task<byte[]>? _prefetchedAudioTask;
        private int _currentTtsVoice;
        private string _currentTtsLan = "zh";
        private bool _currentTtsIsWebSocket;
        private InMemoryRandomAccessStream? _previousAudioStream;

        // ── UI ────────────────────────────────────────────────
        private ScrollViewer? _originalScroll, _translatedScroll;
        private bool _isSyncing;
        private bool _initialFocusSet;
        private bool _isForceExiting;
        private bool _isSyncingEngineUi;
        private SettingsWindow? _settingsWindow;

        private sealed record EngineSubOption(OcrMode Mode, string? OfflineTier = null);

        // ── 托盘命令 ──────────────────────────────────────────
        public ICommand ShowWindowCommand { get; }
        public ICommand TrayCaptureCommand { get; }
        public ICommand MenuExitCommand { get; }
        public ICommand MenuSettingsCommand { get; }

        public MainWindow()
        {
            // 取 DI 服务（须先于 InitializeComponent，x:Bind Vm 依赖）
            _settings = App.Services.GetService<SettingsService>()!;
            _theme = App.Services.GetService<ThemeService>()!;
            _ocrEngine = App.Services.GetService<IOcrEngine>()!;
            _rapidOcr = App.Services.GetService<RapidOcrLocalEngine>()!;
            _tableOcr = App.Services.GetService<OfflineTableOcrEngine>()!;
            _translator = App.Services.GetService<ITranslator>()!;
            _speech = App.Services.GetService<ISpeechSynthesizer>()!;
            _screenCapture = App.Services.GetService<ScreenCaptureService>()!;
            _clipboard = App.Services.GetService<ClipboardService>()!;
            _windowPlacement = App.Services.GetService<WindowPlacementService>()!;
            _tokenProvider = App.Services.GetService<IBaiduTokenProvider>()!;
            _updater = App.Services.GetService<AppUpdateService>()!;
            Vm = App.Services.GetService<MainViewModel>()!;

            Vm.TranslateFailed += msg => ShowInfo(InfoBarSeverity.Error, $"翻译失败：{msg}");
            _rapidOcr.StatusChanged += msg => DispatcherQueue.TryEnqueue(() =>
            {
                if (Vm.IsRecognizing) Vm.OcrStatusText = msg;
            });
            _tableOcr.StatusChanged += msg => DispatcherQueue.TryEnqueue(() =>
            {
                if (Vm.IsRecognizing) Vm.OcrStatusText = msg;
            });

            // 托盘命令
            ShowWindowCommand = new RelayCommand(ForceForeground);
            TrayCaptureCommand = new RelayCommand(() => DispatcherQueue.TryEnqueue(StartOCR));
            MenuSettingsCommand = new RelayCommand(() => DispatcherQueue.TryEnqueue(OpenSettingsWindow));
            MenuExitCommand = new RelayCommand(GracefulExitForUpdate);

            this.InitializeComponent();
            this.Bindings.Update();

            // 快捷键用 PreviewKeyDown 处理（Ctrl+, / Ctrl+Enter / Ctrl+Shift+C / ESC）
            if (this.Content is FrameworkElement accelRoot)
            {
                accelRoot.PreviewKeyDown += MainRoot_PreviewKeyDown;
                accelRoot.ActualThemeChanged += (s, e) => UpdateCaptionColors();
            }

            // 托盘图标 + 窗口图标
            try
            {
                var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
                TrayIcon.Icon = new System.Drawing.Icon(icoPath);
                this.AppWindow.SetIcon(icoPath);
            }
            catch (Exception ex) { Logger.Error("MainWindow", "图标加载失败", ex); }

            // 主题应用到根元素 + 同步菜单选中态
            if (this.Content is FrameworkElement root)
                _theme.ApplyTo(root);
            UpdateThemeMenu();

            // 一次性将 v6.23 无 Hinting 默认字体平滑迁至 96 DPI 清晰锐利默认（之后严格保留用户自选）
            _settings.EnsureCrispFontMigration();

            PopulateVoiceList();
            ReloadSettingsFromLocal();
            RestoreComboBoxState();

            // 自定义标题栏：纯净 38px 标题栏配标准高度系统按钮，标题栏内仅承载标识与窗口控制
            ExtendsContentIntoTitleBar = true;
            if (AppWindowTitleBar.IsCustomizationSupported())
                this.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            SetTitleBar(AppTitleBar);
            UpdateCaptionColors();

            _windowPlacement.Restore(this, "MainWindow", 1160, 720);

            this.AppWindow.Closing += (s, e) =>
            {
                if (!_isForceExiting)
                {
                    e.Cancel = true;
                    SaveComboBoxState();
                    _windowPlacement.Save(this, "MainWindow");
                    this.AppWindow.Hide();
                    ScheduleTrayMemoryTrim();
                }
            };
            this.Activated += MainWindow_Activated;

            // 初始化热键系统
            Logger.Info("MainWindow", "正在初始化热键系统...");
            IntPtr hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _hotkeyManager = new HotkeyService(hWnd);
            _hotkeyManager.HotkeyPressed += OnHotkeyPressed;
            RegisterCustomHotkeys();

            _mediaPlayer.MediaEnded += (s, e) => { DispatcherQueue.TryEnqueue(PlayNextChunk); };

            // 启动后仅静默预热轻量百度 Token（不常驻加载 ONNX 模型，改为按 Shift+S 框选瞬间后台零感预热，大幅降低开机后台内存）
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);
                await _tokenProvider.WarmupAsync();
                if (_settings.AutoCheckUpdate)
                {
                    await Task.Delay(3000);
                    await CheckUpdateSilentlyAsync();
                }
            });

            Logger.Info("MainWindow", "MainWindow 初始化完成");
        }

        // ── 标题栏与主题同步 ──────────────────────────────────

        private void UpdateCaptionColors()
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var titleBar = this.AppWindow.TitleBar;
            bool isDark = (this.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
            var fg = isDark
                ? Microsoft.UI.ColorHelper.FromArgb(255, 226, 230, 238)
                : Microsoft.UI.ColorHelper.FromArgb(255, 24, 28, 36);
            var inactiveFg = isDark
                ? Microsoft.UI.ColorHelper.FromArgb(255, 109, 119, 136)
                : Microsoft.UI.ColorHelper.FromArgb(255, 122, 134, 153);
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonHoverBackgroundColor = isDark
                ? Microsoft.UI.ColorHelper.FromArgb(32, 255, 255, 255)
                : Microsoft.UI.ColorHelper.FromArgb(20, 0, 0, 0);
            titleBar.ButtonPressedBackgroundColor = isDark
                ? Microsoft.UI.ColorHelper.FromArgb(56, 255, 255, 255)
                : Microsoft.UI.ColorHelper.FromArgb(38, 0, 0, 0);
            titleBar.ButtonForegroundColor = fg;
            titleBar.ButtonHoverForegroundColor = fg;
            titleBar.ButtonInactiveForegroundColor = inactiveFg;
        }

        private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, ThemeLightItem)) _theme.Apply(AppTheme.Light);
            else if (ReferenceEquals(sender, ThemeDarkItem)) _theme.Apply(AppTheme.Dark);
            else _theme.Apply(AppTheme.System);
            UpdateThemeMenu();
            UpdateCaptionColors();
        }

        private void UpdateThemeMenu()
        {
            ThemeLightItem.IsChecked = _theme.Current == AppTheme.Light;
            ThemeDarkItem.IsChecked = _theme.Current == AppTheme.Dark;
            ThemeSystemItem.IsChecked = _theme.Current == AppTheme.System;
        }

        // ── 热键管理 ──────────────────────────────────────────

        public void RegisterCustomHotkeys()
        {
            _hotkeyManager.ClearAll();
            var failed = new List<string>();

            string ocrHotkey = _settings.OcrHotkey;
            if (OriginalTextBox != null)
                OriginalTextBox.PlaceholderText = $"按快捷键 ({ocrHotkey}) 开始截图识别，也可直接粘贴文本…";
            if (OcrHotkeyKbdText != null)
                OcrHotkeyKbdText.Text = ocrHotkey;
            if (_hotkeyManager.RegisterHotkey(ocrHotkey, "OCR"))
                Logger.Info("MainWindow", $"注册 OCR 热键: {ocrHotkey}");
            else
            {
                Logger.Warn("MainWindow", $"OCR 热键注册失败: {ocrHotkey}");
                failed.Add($"截图 ({ocrHotkey})");
            }

            string translateHotkey = _settings.TranslateHotkey;
            if (_hotkeyManager.RegisterHotkey(translateHotkey, "Translate"))
                Logger.Info("MainWindow", $"注册翻译热键: {translateHotkey}");
            else
            {
                Logger.Warn("MainWindow", $"翻译热键注册失败: {translateHotkey}");
                failed.Add($"快捷翻译 ({translateHotkey})");
            }

            if (failed.Count > 0)
                ShowInfo(InfoBarSeverity.Warning, $"热键已被其他程序占用：{string.Join("、", failed)}，请在「设置 → 快捷键」中更换");
        }

        private void OnHotkeyPressed(string name)
        {
            Logger.Info("MainWindow", $"热键触发: {name}");
            switch (name)
            {
                case "OCR":
                    DispatcherQueue.TryEnqueue(StartOCR);
                    break;
                case "Translate":
                    DispatcherQueue.TryEnqueue(QuickTranslate);
                    break;
            }
        }

        // ── OCR 截图与内联识别流程（告别抢焦点的独立 LoadingWindow） ──

        private void CancelOcrButton_Click(object sender, RoutedEventArgs e) => CancelActiveOcr();

        private void CancelActiveOcr()
        {
            var cts = Interlocked.Exchange(ref _ocrCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
            Vm.IsRecognizing = false;
            Vm.OcrStatusText = string.Empty;
        }

        private void ScheduleTrayMemoryTrim()
        {
            CancelTrayMemoryTrim();
            var cts = new CancellationTokenSource();
            _trayTrimCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), cts.Token);
                    if (cts.IsCancellationRequested || _isCapturing || Vm.IsRecognizing) return;
                    _rapidOcr.UnloadIfIdle("窗口隐藏至托盘 15 秒瘦身");
                    _tableOcr.UnloadIfIdle("窗口隐藏至托盘 15 秒瘦身");
                    NativeMethods.TrimProcessWorkingSet();
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch { }
            });
        }

        private void CancelTrayMemoryTrim()
        {
            var old = Interlocked.Exchange(ref _trayTrimCts, null);
            if (old != null)
            {
                try { old.Cancel(); } catch { }
                old.Dispose();
            }
        }

        private async void StartOCR()
        {
            Logger.Info("MainWindow", $"StartOCR, _isCapturing={_isCapturing}");
            if (_isCapturing) { Logger.Warn("MainWindow", "正在截图中，忽略"); return; }
            _isCapturing = true;
            CancelTrayMemoryTrim();

            // 用户拖框通常需要 0.6~1.5s，此时后台异步静默预热本地 ONNX 会话（~180ms），松手即识别零冷启动等待
            _ = Task.Run(() => _rapidOcr.WarmupIfReadyAsync());

            try
            {
                // 如果是从主窗口点击按钮触发，先禁用 DWM 淡出动画瞬间隐藏再截屏，消除残影与闪烁
                bool wasVisible = this.AppWindow.IsVisible;
                if (wasVisible)
                {
                    IntPtr selfHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                    int disable = 1;
                    NativeMethods.DwmSetWindowAttribute(selfHwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));
                    this.AppWindow.Hide();
                    await Task.Delay(20);
                    disable = 0;
                    NativeMethods.DwmSetWindowAttribute(selfHwnd, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));
                }

                using var screen = _screenCapture.CaptureAtCursor();

                // 直接移交物理像素 HBITMAP，零整屏 PNG 编解码
                _captureWindow = new CaptureWindow(screen.DetachBitmap(), screen.Left, screen.Top, screen.Width, screen.Height);
                _captureWindow.ImageCaptured += OnImageCaptured;
                _captureWindow.Cancelled += () =>
                {
                    _isCapturing = false;
                    var cw = _captureWindow;
                    _captureWindow = null;
                    cw?.Dispose();
                    Logger.Info("MainWindow", "截图已取消");
                };
                _captureWindow.Show();
            }
            catch (Exception ex)
            {
                Logger.Error("MainWindow", "截图过程出错", ex);
                _isCapturing = false;
                ForceForeground();
                ShowInfo(InfoBarSeverity.Error, $"截图失败：{ex.Message}");
            }
        }

        private void OnImageCaptured(byte[] imageBytes)
        {
            Logger.Info("MainWindow", $"收到选区图片: {imageBytes.Length} bytes");

            DispatcherQueue.TryEnqueue(async () =>
            {
                // 立即释放截图资源并置前主窗口，用主窗口内联进度条承载识别过程（消除独立弹窗闪烁与焦点抖动）
                var cw = _captureWindow;
                _captureWindow = null;
                cw?.Dispose();
                _isCapturing = false;

                ForceForeground();

                var selectedSub = (ModeComboBox.SelectedItem as ComboBoxItem)?.Tag as EngineSubOption;
                OcrMode mode = selectedSub?.Mode ?? OcrModes.ByDisplayName(_settings.DefaultOcrMode);

                CancelActiveOcr();
                Vm.CancelTranslation();

                // 新一次识别开始瞬间立即清空上次的原文/译文/耗时与残留提示，避免先展示旧内容
                Vm.OriginalText = string.Empty;
                Vm.TranslatedText = string.Empty;
                Vm.OcrElapsed = string.Empty;
                Vm.TranslateElapsed = string.Empty;
                Vm.TranslateDirection = string.Empty;
                StatusInfoBar.IsOpen = false;

                var cts = new CancellationTokenSource();
                _ocrCts = cts;
                Vm.IsRecognizing = true;
                string activeSubText = (ModeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? mode.DisplayName;
                Vm.OcrStatusText = $"正在识别（{activeSubText}）…";

                string? recognizedForTranslate = null;
                try
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    string ocrResult = await Task.Run(() => _ocrEngine.RecognizeAsync(imageBytes, mode, cts.Token), cts.Token);
                    sw.Stop();
                    if (cts.IsCancellationRequested) return;

                    string executedTag = (_ocrEngine as OcrEngineRouter)?.LastExecutedLabel ?? activeSubText;
                    Logger.Info("MainWindow", $"OCR完成 [{executedTag}], 长度={ocrResult?.Length ?? 0}, 耗时={sw.ElapsedMilliseconds}ms");
                    Vm.OriginalText = ocrResult ?? string.Empty;
                    Vm.OcrElapsed = $"{executedTag} · {sw.ElapsedMilliseconds} ms";

                    if (string.IsNullOrEmpty(ocrResult))
                        ShowInfo(InfoBarSeverity.Warning, "未检测到有效字符");

                    ApplyPostOcrFocus();

                    if (_settings.AutoTranslate && !string.IsNullOrEmpty(ocrResult) && !mode.IsStructured)
                        recognizedForTranslate = ocrResult;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    Logger.Info("MainWindow", "用户取消了 OCR 识别");
                    ShowInfo(InfoBarSeverity.Informational, "已取消识别");
                }
                catch (Exception ex)
                {
                    if (cts.IsCancellationRequested) return;
                    Logger.Error("MainWindow", "OCR过程出错", ex);
                    Vm.OcrElapsed = string.Empty;
                    ShowInfo(InfoBarSeverity.Error, $"OCR 识别失败：{ex.Message}");
                }
                finally
                {
                    // OCR 一结束立刻关闭左栏「正在识别」进度条，绝不拖到翻译完成后才关闭
                    if (ReferenceEquals(_ocrCts, cts))
                    {
                        _ocrCts = null;
                        Vm.IsRecognizing = false;
                        Vm.OcrStatusText = string.Empty;
                    }
                    cts.Dispose();
                }

                // 自动翻译完全解耦为独立异步流程（仅驱动右栏翻译进度条）
                if (recognizedForTranslate != null)
                    _ = Vm.TranslateTextAsync(recognizedForTranslate);
            });
        }

        private void ApplyPostOcrFocus()
        {
            if (_settings.OcrFocusOriginal)
                OriginalTextBox?.Focus(FocusState.Programmatic);
            else
                FocusSink?.Focus(FocusState.Programmatic);
        }

        // ── 快捷翻译（Ctrl+C 读取 → 翻译 → Ctrl+V 原地替换 + 剪贴板保护） ──

        private async void QuickTranslate()
        {
            string? backupClipboard = null;
            bool shouldRestoreClipboard = false;
            try
            {
                IntPtr selfWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                IntPtr targetWnd = NativeMethods.GetForegroundWindow();
                bool guardTarget = targetWnd != IntPtr.Zero && targetWnd != selfWnd;

                backupClipboard = _clipboard.GetText();
                uint seqBefore = _clipboard.GetSequenceNumber();

                this.AppWindow.Hide();
                await Task.Delay(120);

                _clipboard.SendCopy();
                bool copied = false;
                for (int i = 0; i < 15; i++)
                {
                    await Task.Delay(20);
                    if (_clipboard.GetSequenceNumber() != seqBefore) { copied = true; break; }
                }

                string? text = copied ? _clipboard.GetText() : null;
                Logger.Info("MainWindow", $"快捷翻译: copied={copied}, len={text?.Length ?? 0}");
                if (string.IsNullOrWhiteSpace(text))
                {
                    ShowInfo(InfoBarSeverity.Warning, "未检测到选中文本，请先选中文字再按快捷翻译");
                    ForceForeground();
                    return;
                }

                string toLang = LanguageDetector.TranslateTarget(text);
                string translated = await _translator.TranslateAsync(text, toLang);
                if (string.IsNullOrWhiteSpace(translated)) { ForceForeground(); return; }

                if (guardTarget && NativeMethods.GetForegroundWindow() != targetWnd)
                {
                    _clipboard.SetText(translated);
                    ForceForeground();
                    ShowInfo(InfoBarSeverity.Warning, "翻译期间焦点已切换，已取消原地替换，译文已复制到剪贴板");
                    return;
                }

                _clipboard.SetText(translated);
                shouldRestoreClipboard = backupClipboard != null;
                await Task.Delay(40);
                _clipboard.SendPaste();
                Logger.Info("MainWindow", "快捷翻译完成");

                if (shouldRestoreClipboard && backupClipboard != null)
                {
                    await Task.Delay(180);
                    _clipboard.SetText(backupClipboard);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("MainWindow", "快捷翻译失败", ex);
                ShowInfo(InfoBarSeverity.Error, $"快捷翻译失败：{ex.Message}");
            }
        }

        // ── 栏头快捷操作（复制 / 清空 / 朗读译文 / 字体切换持久化） ──

        private void CopyOriginalButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(Vm.OriginalText))
            {
                ShowInfo(InfoBarSeverity.Warning, "原文为空");
                return;
            }
            _clipboard.SetText(Vm.OriginalText);
            ShowInfo(InfoBarSeverity.Success, "已复制原文");
        }

        private void CopyTranslatedButton_Click(object sender, RoutedEventArgs e) => CopyTranslatedText();

        private void CopyTranslatedText()
        {
            if (string.IsNullOrEmpty(Vm.TranslatedText))
            {
                ShowInfo(InfoBarSeverity.Warning, "译文为空");
                return;
            }
            _clipboard.SetText(Vm.TranslatedText);
            ShowInfo(InfoBarSeverity.Success, "已复制译文");
        }

        private void ClearAllButton_Click(object sender, RoutedEventArgs e)
        {
            CancelActiveOcr();
            Vm.CancelTranslation();
            Vm.OriginalText = string.Empty;
            Vm.TranslatedText = string.Empty;
            Vm.OcrElapsed = string.Empty;
            Vm.TranslateElapsed = string.Empty;
            Vm.TranslateDirection = string.Empty;
        }

        private void SpeakTranslatedButton_Click(object sender, RoutedEventArgs e)
        {
            if (SpeechTargetComboBox != null) SpeechTargetComboBox.SelectedIndex = 1;
            PlaySpeechButton_Click(sender, e);
        }

        private async void ReverseDirectionButton_Click(object sender, RoutedEventArgs e)
        {
            await Vm.ReverseAndRetranslateAsync();
        }

        // ── 设置 & UI ─────────────────────────────────────────

        private void EngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingEngineUi || EngineComboBox?.SelectedItem is not ComboBoxItem item || item.Tag is not string provider)
                return;

            if (_settings.OcrProvider != provider)
                _settings.OcrProvider = provider;

            _isSyncingEngineUi = true;
            try
            {
                PopulateSubModelCombo(provider);
                UpdateOfflineLayoutCheckBox();
                UpdateEngineStatusFooter();
            }
            finally
            {
                _isSyncingEngineUi = false;
            }

            // 若设置窗口同时处于打开状态，实时同步其下拉选项
            _settingsWindow?.SyncEngineSelectionFromSettings();
        }

        private void OfflineLayoutCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_isSyncingEngineUi || OfflineLayoutCheckBox == null) return;
            bool enabled = OfflineLayoutCheckBox.IsChecked == true;
            if (_settings.BaiduUseOfflineLayout != enabled)
            {
                _settings.BaiduUseOfflineLayout = enabled;
                Logger.Info("MainWindow", $"百度离线空间排版开关 -> {(enabled ? "开启" : "关闭")}");
            }
            UpdateEngineStatusFooter();
            _settingsWindow?.SyncEngineSelectionFromSettings();
        }

        private void UpdateOfflineLayoutCheckBox()
        {
            if (OfflineLayoutCheckBox == null) return;
            var opt = (ModeComboBox?.SelectedItem as ComboBoxItem)?.Tag as EngineSubOption;
            bool supportsHybrid = _settings.OcrProvider == "baidu"
                && opt != null
                && !opt.Mode.IsStructured
                && opt.Mode.Category == OcrCategory.General
                && opt.Mode.ApiPath is "general_basic" or "accurate_basic" or "webimage" or "handwriting" or "numbers";

            OfflineLayoutCheckBox.Visibility = supportsHybrid ? Visibility.Visible : Visibility.Collapsed;
            OfflineLayoutCheckBox.IsChecked = _settings.BaiduUseOfflineLayout;
        }

        private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingEngineUi || ModeComboBox?.SelectedItem is not ComboBoxItem item || item.Tag is not EngineSubOption opt)
                return;

            string provider = _settings.OcrProvider;
            if (provider is "rapid" or "auto")
            {
                if (!string.IsNullOrEmpty(opt.OfflineTier))
                {
                    // 选中离线通用模型档位：同步 OfflineOcrTier 并将离线子模式复位为 general，防止残留表格模式
                    _settings.OfflineSubMode = "general";
                    if (_settings.OfflineOcrTier != opt.OfflineTier)
                    {
                        _settings.OfflineOcrTier = opt.OfflineTier;
                        _rapidOcr.ResetSession();
                        Logger.Info("MainWindow", $"首页切换离线模型档位 -> {opt.OfflineTier}");
                    }
                }
                else
                {
                    _settings.OfflineSubMode = opt.Mode.ApiPath;
                    if (provider == "auto" && opt.Mode.IsStructured)
                        _settings.DefaultOcrMode = opt.Mode.DisplayName;
                    Logger.Info("MainWindow", $"首页切换离线/智能子模式 -> {opt.Mode.DisplayName}");
                }
            }
            else if (provider == "baidu")
            {
                if (_settings.DefaultOcrMode != opt.Mode.DisplayName)
                {
                    _settings.DefaultOcrMode = opt.Mode.DisplayName;
                    Logger.Info("MainWindow", $"首页切换百度模式 -> {opt.Mode.DisplayName} ({opt.Mode.ApiPath})");
                }
            }

            _isSyncingEngineUi = true;
            try { UpdateOfflineLayoutCheckBox(); }
            finally { _isSyncingEngineUi = false; }

            UpdateEngineStatusFooter();
            _settingsWindow?.SyncEngineSelectionFromSettings();
        }

        private void PopulateSubModelCombo(string provider)
        {
            if (ModeComboBox == null) return;
            ModeComboBox.Items.Clear();

            if (provider == "windows")
            {
                var general = OcrModes.ByDisplayName("通用-含位置");
                ModeComboBox.Items.Add(new ComboBoxItem
                {
                    Content = "Windows 原生离线 (免下载)",
                    Tag = new EngineSubOption(general),
                });
                ModeComboBox.SelectedIndex = 0;
                ModeComboBox.IsEnabled = false;
                return;
            }

            ModeComboBox.IsEnabled = true;

            if (provider == "rapid")
            {
                var general = OcrModes.ByDisplayName("通用-含位置");
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "v4+v5 融合 (20M · 推荐)", Tag = new EngineSubOption(general, OfflineModelManager.TierV5Mobile) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "v4+v5 高精 Server (83M · 建议GPU)", Tag = new EngineSubOption(general, OfflineModelManager.TierV5Server) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "PP-OCRv6 超轻 (6M · 极快)", Tag = new EngineSubOption(general, OfflineModelManager.TierV6Tiny) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "PP-OCRv6 多语 (31M · 50语)", Tag = new EngineSubOption(general, OfflineModelManager.TierV6Small) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "PP-OCRv6 顶配多语 (138M · 建议GPU)", Tag = new EngineSubOption(general, OfflineModelManager.TierV6Medium) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "离线表格 → Markdown", Tag = new EngineSubOption(OcrModes.ByDisplayName("离线表格 (Markdown)")) });
                ModeComboBox.Items.Add(new ComboBoxItem { Content = "离线表格 → Excel", Tag = new EngineSubOption(OcrModes.ByDisplayName("离线表格 (粘Excel)")) });

                bool hasVision = (!string.IsNullOrWhiteSpace(_settings.OpenAiVisionBaseUrl) || !string.IsNullOrWhiteSpace(_settings.OpenAiBaseUrl))
                    && (!string.IsNullOrWhiteSpace(_settings.OpenAiVisionModel) || !string.IsNullOrWhiteSpace(_settings.OpenAiModel));
                if (hasVision)
                    ModeComboBox.Items.Add(new ComboBoxItem { Content = "公式/排版 (视觉模型)", Tag = new EngineSubOption(OcrModes.ByDisplayName("公式/排版 (视觉模型)")) });

                string curTier = _settings.OfflineOcrTier;
                string curSub = _settings.OfflineSubMode;
                int sel = 0;
                if (curSub is "offline_table_md" or "offline_table_tsv" or "vision_markdown")
                {
                    for (int i = 0; i < ModeComboBox.Items.Count; i++)
                        if (((ModeComboBox.Items[i] as ComboBoxItem)?.Tag as EngineSubOption)?.Mode.ApiPath == curSub)
                        { sel = i; break; }
                }
                else
                {
                    for (int i = 0; i < ModeComboBox.Items.Count; i++)
                        if (((ModeComboBox.Items[i] as ComboBoxItem)?.Tag as EngineSubOption)?.OfflineTier == curTier)
                        { sel = i; break; }
                }
                ModeComboBox.SelectedIndex = sel;
                return;
            }

            if (provider == "baidu")
            {
                foreach (var m in OcrModes.All)
                {
                    if (m.Category is OcrCategory.OfflineTableMd or OcrCategory.OfflineTableTsv or OcrCategory.VisionMarkdown)
                        continue;
                    if (!_settings.IsModeShown(m.DisplayName)) continue;
                    string label = m.ApiPath switch
                    {
                        "general" => "通用-含位置 (500次/天)",
                        "accurate" => "高精-含位置 (50次/天)",
                        "general_basic" => "通用-标准 (5万次/天)",
                        "accurate_basic" => "高精-标准 (500次/天)",
                        _ => m.DisplayName,
                    };
                    ModeComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = new EngineSubOption(m) });
                }

                // 严格尊重用户当前选择的百度模式，不再静默篡改
                string curMode = _settings.DefaultOcrMode;
                int sel = 0;
                for (int i = 0; i < ModeComboBox.Items.Count; i++)
                {
                    var opt = (ModeComboBox.Items[i] as ComboBoxItem)?.Tag as EngineSubOption;
                    if (opt != null && opt.Mode.DisplayName == curMode) { sel = i; break; }
                }
                if (ModeComboBox.Items.Count > 0) ModeComboBox.SelectedIndex = sel;
                return;
            }

            // auto（智能路由）：离线主力模型 + 高精可选档 + 表格 + 百度票据证件
            var autoGeneral = OcrModes.ByDisplayName("通用-含位置");
            ModeComboBox.Items.Add(new ComboBoxItem { Content = "智能 · v4+v5 融合 (20M)", Tag = new EngineSubOption(autoGeneral, OfflineModelManager.TierV5Mobile) });
            ModeComboBox.Items.Add(new ComboBoxItem { Content = "智能 · v4+v5 高精 Server (83M)", Tag = new EngineSubOption(autoGeneral, OfflineModelManager.TierV5Server) });
            ModeComboBox.Items.Add(new ComboBoxItem { Content = "智能 · PP-OCRv6 超轻 (6M)", Tag = new EngineSubOption(autoGeneral, OfflineModelManager.TierV6Tiny) });
            ModeComboBox.Items.Add(new ComboBoxItem { Content = "智能 · PP-OCRv6 多语 (31M)", Tag = new EngineSubOption(autoGeneral, OfflineModelManager.TierV6Small) });
            ModeComboBox.Items.Add(new ComboBoxItem { Content = "智能 · PP-OCRv6 顶配多语 (138M)", Tag = new EngineSubOption(autoGeneral, OfflineModelManager.TierV6Medium) });
            foreach (var m in OcrModes.All)
            {
                if (m.ApiPath is "general" or "accurate" or "general_basic" or "accurate_basic") continue;
                if (!_settings.IsModeShown(m.DisplayName)) continue;
                ModeComboBox.Items.Add(new ComboBoxItem { Content = m.DisplayName, Tag = new EngineSubOption(m) });
            }
            string autoTier = _settings.OfflineOcrTier;
            int autoSel = 0;
            for (int i = 0; i < ModeComboBox.Items.Count; i++)
                if (((ModeComboBox.Items[i] as ComboBoxItem)?.Tag as EngineSubOption)?.OfflineTier == autoTier)
                { autoSel = i; break; }
            if (ModeComboBox.Items.Count > 0) ModeComboBox.SelectedIndex = autoSel;
        }

        public void ReloadSettingsFromLocal()
        {
            _isSyncingEngineUi = true;
            try
            {
                string provider = _settings.OcrProvider;
                if (EngineComboBox != null)
                {
                    int engIdx = 0;
                    for (int i = 0; i < EngineComboBox.Items.Count; i++)
                    {
                        if ((EngineComboBox.Items[i] as ComboBoxItem)?.Tag?.ToString() == provider)
                        { engIdx = i; break; }
                    }
                    EngineComboBox.SelectedIndex = engIdx;
                }
                PopulateSubModelCombo(provider);
                UpdateOfflineLayoutCheckBox();
            }
            finally
            {
                _isSyncingEngineUi = false;
            }

            // 未配置百度语音密钥时自动收起百度专属的朗读/语音按钮，避免离线/纯翻译场景工具栏冗余
            bool hasTtsKeys = !string.IsNullOrWhiteSpace(_settings.VoiceApiKey)
                && !string.IsNullOrWhiteSpace(_settings.VoiceSecretKey);
            var ttsVis = hasTtsKeys ? Visibility.Visible : Visibility.Collapsed;
            if (PlaySpeechButton != null) PlaySpeechButton.Visibility = ttsVis;
            if (SpeakTranslatedBtn != null) SpeakTranslatedBtn.Visibility = ttsVis;

            if (LeftFontFlyout != null && RightFontFlyout != null)
            {
                LeftFontFlyout.Items.Clear();
                RightFontFlyout.Items.Clear();

                // 顶部：整数字号快捷调节子菜单（严格整数像素，消除 96 DPI 亚像素模糊）
                int currentSize = _settings.EditorFontSize;
                void AddFontSizeSubMenu(MenuFlyout targetFlyout)
                {
                    var sizeSub = new MenuFlyoutSubItem { Text = $"正文字号（当前 {currentSize} px）" };
                    int[] sizes = [13, 14, 15, 16, 18, 20];
                    foreach (int sz in sizes)
                    {
                        var szItem = new ToggleMenuFlyoutItem
                        {
                            Text = sz == 15 ? $"{sz} px（默认）" : $"{sz} px",
                            IsChecked = sz == currentSize,
                        };
                        int capturedSize = sz;
                        szItem.Click += (s, e) =>
                        {
                            _settings.EditorFontSize = capturedSize;
                            ApplyEditorFontSize(capturedSize);
                            ReloadSettingsFromLocal();
                            ShowInfo(InfoBarSeverity.Informational, $"双栏正文字号已调整为 {capturedSize} px");
                        };
                        sizeSub.Items.Add(szItem);
                    }
                    targetFlyout.Items.Add(sizeSub);
                    targetFlyout.Items.Add(new MenuFlyoutSeparator());
                }

                AddFontSizeSubMenu(LeftFontFlyout);
                AddFontSizeSubMenu(RightFontFlyout);

                var allFonts = SettingsWindow.GetCachedFontNames();
                var installedSet = new HashSet<string>(allFonts, StringComparer.OrdinalIgnoreCase);

                void AddFontMenuItem(string fontName, string? displayLabel = null)
                {
                    var leftItem = new ToggleMenuFlyoutItem
                    {
                        Text = displayLabel ?? fontName,
                        IsChecked = string.Equals(_settings.OriginalFont, fontName, StringComparison.OrdinalIgnoreCase),
                    };
                    leftItem.Click += (s, e) =>
                    {
                        _settings.OriginalFont = fontName;
                        ApplyFont(OriginalTextBox, fontName);
                        ReloadSettingsFromLocal();
                        ShowInfo(InfoBarSeverity.Informational, $"原文字体已切换为：{displayLabel ?? fontName}");
                    };
                    LeftFontFlyout.Items.Add(leftItem);

                    var rightItem = new ToggleMenuFlyoutItem
                    {
                        Text = displayLabel ?? fontName,
                        IsChecked = string.Equals(_settings.TranslatedFont, fontName, StringComparison.OrdinalIgnoreCase),
                    };
                    rightItem.Click += (s, e) =>
                    {
                        _settings.TranslatedFont = fontName;
                        ApplyFont(TranslatedTextBox, fontName);
                        ReloadSettingsFromLocal();
                        ShowInfo(InfoBarSeverity.Informational, $"译文字体已切换为：{displayLabel ?? fontName}");
                    };
                    RightFontFlyout.Items.Add(rightItem);
                }

                // 置顶精选：首推 96 DPI 清晰锐利系统组合（Segoe UI Variable + 微软雅黑 UI），其次高分屏精选字体
                AddFontMenuItem(SettingsService.DefaultCrispFont, "★ 清晰锐利（100% 屏推荐 · Segoe + 雅黑 UI）");
                (string Name, string Label)[] curated =
                [
                    ("Microsoft YaHei UI", "微软雅黑 UI（96 DPI 像素对齐）"),
                    ("HarmonyOS Sans SC", "HarmonyOS Sans SC（2K/4K 高分屏推荐）"),
                    ("MiSans", "MiSans（高分屏现代黑体）"),
                    ("霞鹜文楷 屏幕阅读版", "霞鹜文楷 屏幕阅读版"),
                    ("Cascadia Mono", "Cascadia Mono（代码等宽）"),
                ];
                var pinnedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SettingsService.DefaultCrispFont };
                foreach (var (name, label) in curated)
                {
                    if (installedSet.Contains(name))
                    {
                        AddFontMenuItem(name, label);
                        pinnedSet.Add(name);
                    }
                }

                LeftFontFlyout.Items.Add(new MenuFlyoutSeparator());
                RightFontFlyout.Items.Add(new MenuFlyoutSeparator());

                foreach (var fontName in allFonts)
                {
                    if (!pinnedSet.Contains(fontName) && _settings.IsFontShown(fontName))
                        AddFontMenuItem(fontName);
                }
            }

            ApplyFont(OriginalTextBox, _settings.OriginalFont);
            ApplyFont(TranslatedTextBox, _settings.TranslatedFont);
            ApplyEditorFontSize(_settings.EditorFontSize);

            _tokenProvider.UpdateCredentials(
                _settings.OcrApiKey, _settings.OcrSecretKey,
                _settings.VoiceApiKey, _settings.VoiceSecretKey);

            UpdateEngineStatusFooter();
        }

        private void UpdateEngineStatusFooter()
        {
            if (EngineStatusText == null) return;
            string curSub = (ModeComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
            string baiduSuffix = _settings.OcrProvider == "baidu"
                && OfflineLayoutCheckBox?.Visibility == Visibility.Visible
                && _settings.BaiduUseOfflineLayout
                ? " + 离线排版"
                : "";
            string ocrDesc = _settings.OcrProvider switch
            {
                "rapid" => $"本地离线 · {curSub}",
                "baidu" => $"在线百度 · {curSub}{baiduSuffix}",
                "windows" => "Windows 系统离线",
                _ => $"智能路由 · {curSub}",
            };
            string transDesc = _settings.TranslateProvider switch
            {
                "baidu" => "百度翻译",
                "openai" => $"OpenAI 兼容 ({(string.IsNullOrWhiteSpace(_settings.OpenAiModel) ? "未填模型" : _settings.OpenAiModel)})",
                _ => "谷歌免费翻译",
            };
            EngineStatusText.Text = $"{ocrDesc}  ·  {transDesc}";
        }

        private void ApplyFont(TextBox? target, string fontName)
        {
            if (target == null || string.IsNullOrWhiteSpace(fontName)) return;
            // 默认系统清晰组合：西文走 Segoe UI Variable Text，中文走带完整 96 DPI Hinting 的 Microsoft YaHei UI
            string chain = string.Equals(fontName, SettingsService.DefaultCrispFont, StringComparison.OrdinalIgnoreCase)
                ? "Segoe UI Variable Text, Microsoft YaHei UI"
                : $"{fontName}, Segoe UI Variable Text, Microsoft YaHei UI";
            target.FontFamily = new FontFamily(chain);
        }

        private void ApplyEditorFontSize(int size)
        {
            double px = Math.Clamp(size, 12, 24);
            if (OriginalTextBox != null) OriginalTextBox.FontSize = px;
            if (TranslatedTextBox != null) TranslatedTextBox.FontSize = px;
        }

        private void SaveComboBoxState()
        {
            AppSettings.BeginBatch();
            if (SpeechTargetComboBox != null) _settings.SelectedSpeechTarget = SpeechTargetComboBox.SelectedIndex;
            if (TtsProtocolComboBox != null) _settings.SelectedTtsProtocol = TtsProtocolComboBox.SelectedIndex;
            if (VoiceCategoryComboBox != null) _settings.SelectedVoiceCategory = VoiceCategoryComboBox.SelectedIndex;
            if (VoiceComboBox != null) _settings.SelectedVoice = VoiceComboBox.SelectedIndex;
            AppSettings.EndBatch();
        }

        private void RestoreComboBoxState()
        {
            if (SpeechTargetComboBox != null && AppSettings.ContainsKey("SelectedSpeechTarget"))
            {
                int idx = _settings.SelectedSpeechTarget;
                if (idx >= 0 && idx < SpeechTargetComboBox.Items.Count) SpeechTargetComboBox.SelectedIndex = idx;
            }
            if (TtsProtocolComboBox != null && AppSettings.ContainsKey("SelectedTtsProtocol"))
            {
                int idx = _settings.SelectedTtsProtocol;
                if (idx >= 0 && idx < TtsProtocolComboBox.Items.Count) TtsProtocolComboBox.SelectedIndex = idx;
            }
            if (VoiceCategoryComboBox != null && AppSettings.ContainsKey("SelectedVoiceCategory"))
            {
                int idx = _settings.SelectedVoiceCategory;
                if (idx >= 0 && idx < VoiceCategoryComboBox.Items.Count) VoiceCategoryComboBox.SelectedIndex = idx;
            }
            if (VoiceComboBox.Items.Count > 0 && AppSettings.ContainsKey("SelectedVoice"))
            {
                int idx = _settings.SelectedVoice;
                if (idx >= 0 && idx < VoiceComboBox.Items.Count) VoiceComboBox.SelectedIndex = idx;
            }
        }

        /// <summary>优雅释放热键、托盘图标、ONNX 会话并退出（供托盘退出与自动热更新共用）。</summary>
        public void GracefulExitForUpdate()
        {
            _isForceExiting = true;
            CancelTrayMemoryTrim();
            try
            {
                SaveComboBoxState();
                _windowPlacement.Save(this, "MainWindow");
            }
            catch { }
            _hotkeyManager?.Dispose();
            if (TrayIcon != null) { TrayIcon.Visibility = Visibility.Collapsed; TrayIcon.Dispose(); }
            _previousAudioStream?.Dispose();
            _mediaPlayer.Dispose();
            CancelActiveOcr();
            _rapidOcr.Dispose();
            _tableOcr.Dispose();
            _ttsCts?.Cancel();
            _ttsCts?.Dispose();
            Vm.CancelTranslation();
            Logger.Flush();
            Environment.Exit(0);
        }

        private async Task CheckUpdateSilentlyAsync()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var info = await _updater.CheckForUpdateAsync(cts.Token);
                if (!info.HasUpdate) return;

                _pendingUpdate = info;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (UpdateAvailableBadgeText != null)
                        UpdateAvailableBadgeText.Text = $"发现新版 {info.LatestTag}";
                    if (UpdateAvailableBadgeBtn != null)
                        UpdateAvailableBadgeBtn.Visibility = Visibility.Visible;

                    if (!string.Equals(_settings.LastIgnoredUpdateTag, info.LatestTag, StringComparison.OrdinalIgnoreCase))
                    {
                        _settings.LastIgnoredUpdateTag = info.LatestTag;
                        ShowInfo(InfoBarSeverity.Informational, $"发现 BabelLens 新版本 {info.LatestTag}，可点击底栏胶囊或「控制中心 → 关于」一键更新");
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Info("Updater", $"静默检查更新跳过: {ex.Message}");
            }
        }

        private void GithubStarFooterBtn_Click(object sender, RoutedEventArgs e)
            => AppUpdateService.OpenExternalUrl(AppUpdateService.RepoUrl);

        private void UpdateAvailableBadgeBtn_Click(object sender, RoutedEventArgs e)
        {
            OpenSettingsWindow();
            _settingsWindow?.NavigateToAboutAndShowUpdate(_pendingUpdate);
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsWindow();

        /// <summary>
        /// 窗口内快捷键（不用 KeyboardAccelerator，避免悬浮提示出现快捷键）：
        /// ESC 取消识别/翻译；Ctrl+, 控制中心；Ctrl+Enter 翻译；Ctrl+Shift+C 复制译文。
        /// </summary>
        private void MainRoot_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                if (Vm.IsRecognizing)
                {
                    e.Handled = true;
                    CancelActiveOcr();
                    return;
                }
                if (Vm.IsTranslating)
                {
                    e.Handled = true;
                    Vm.CancelTranslation();
                    ShowInfo(InfoBarSeverity.Informational, "已取消翻译");
                    return;
                }
            }

            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            bool ctrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            if (!ctrlDown) return;

            var shiftState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
            bool shiftDown = (shiftState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

            if (e.Key == (Windows.System.VirtualKey)188) // OemComma
            {
                e.Handled = true;
                DispatcherQueue.TryEnqueue(OpenSettingsWindow);
            }
            else if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                _ = TranslateCurrentAsync();
            }
            else if (shiftDown && e.Key == Windows.System.VirtualKey.C)
            {
                e.Handled = true;
                CopyTranslatedText();
            }
        }

        private void OpenSettingsWindow()
        {
            Logger.Info("MainWindow", "打开设置窗口");
            try
            {
                if (_settingsWindow == null)
                {
                    var win = new SettingsWindow();
                    _settingsWindow = win;
                    win.Closed += (s, ev) =>
                    {
                        _settingsWindow = null;
                        try
                        {
                            ReloadSettingsFromLocal();
                            RegisterCustomHotkeys();
                        }
                        catch (Exception ex) { Logger.Error("MainWindow", "设置关闭后重载失败", ex); }
                    };
                    win.Activate();
                }
                else _settingsWindow.Activate();
            }
            catch (Exception ex)
            {
                _settingsWindow = null;
                Logger.Error("MainWindow", "打开设置窗口失败", ex);
                ShowInfo(InfoBarSeverity.Error, $"打开设置失败：{ex.Message}");
            }
        }

        private void PinButton_Click(object sender, RoutedEventArgs e)
        {
            var presenter = this.AppWindow.Presenter as OverlappedPresenter;
            if (presenter != null) presenter.IsAlwaysOnTop = PinButton.IsChecked == true;
        }

        private void PopulateVoiceList()
        {
            if (VoiceComboBox == null || VoiceCategoryComboBox == null) return;
            var category = VoiceCatalog.CategoryFromIndex(VoiceCategoryComboBox.SelectedIndex);
            var voices = VoiceCatalog.OfCategory(category);

            VoiceComboBox.Items.Clear();
            foreach (var voice in voices)
                VoiceComboBox.Items.Add(new ComboBoxItem { Content = voice.Name, Tag = voice.Id });

            int defaultIdx = 0;
            for (int i = 0; i < VoiceComboBox.Items.Count; i++)
            {
                if ((int)((ComboBoxItem)VoiceComboBox.Items[i]).Tag == VoiceCatalog.DefaultVoiceId)
                { defaultIdx = i; break; }
            }
            if (VoiceComboBox.Items.Count > 0) VoiceComboBox.SelectedIndex = defaultIdx;
        }

        private void VoiceCategoryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            PopulateVoiceList();
            SaveComboBoxState();
        }

        /// <summary>第二实例启动时唤出主窗口（含托盘隐藏状态）。</summary>
        public void BringToFront()
        {
            ForceForeground();
            ApplyPostOcrFocus();
        }

        private void ForceForeground()
        {
            CancelTrayMemoryTrim();
            this.AppWindow.Show();
            IntPtr hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            if (NativeMethods.IsIconic(hWnd)) NativeMethods.ShowWindow(hWnd, NativeMethods.SW_RESTORE);

            this.Activate();
            NativeMethods.BringWindowToTop(hWnd);

            IntPtr foregroundWnd = NativeMethods.GetForegroundWindow();
            if (foregroundWnd == hWnd) return;

            NativeMethods.GetWindowThreadProcessId(foregroundWnd, out uint fgPid);
            if (foregroundWnd == IntPtr.Zero || fgPid == (uint)Environment.ProcessId)
            {
                NativeMethods.SetForegroundWindow(hWnd);
                return;
            }

            NativeMethods.SetForegroundWindow(hWnd);
            if (NativeMethods.GetForegroundWindow() == hWnd) return;

            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.SetForegroundWindow(hWnd);
            if (NativeMethods.GetForegroundWindow() == hWnd) return;

            foregroundWnd = NativeMethods.GetForegroundWindow();
            uint foregroundThread = NativeMethods.GetWindowThreadProcessId(foregroundWnd, out _);
            uint currentThread = NativeMethods.GetCurrentThreadId();
            if (foregroundThread != currentThread)
            {
                NativeMethods.AttachThreadInput(foregroundThread, currentThread, true);
                NativeMethods.SetForegroundWindow(hWnd);
                NativeMethods.AttachThreadInput(foregroundThread, currentThread, false);
            }
        }

        // ── 翻译按钮 ──────────────────────────────────────────

        private async void TranslateButton_Click(object sender, RoutedEventArgs e) => await TranslateCurrentAsync();

        private async Task TranslateCurrentAsync()
        {
            if (string.IsNullOrWhiteSpace(Vm.OriginalText))
            {
                ShowInfo(InfoBarSeverity.Warning, "原文为空，请先 OCR 识别或粘贴文本后再翻译");
                return;
            }
            await Vm.TranslateTextAsync(Vm.OriginalText);
        }

        // ── TTS 朗读（预取下一段 + 长文本分片合并下载 + 硬切保护） ──

        private void PlaySpeechSplitButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
            => PlaySpeechButton_Click(sender, new RoutedEventArgs());

        private async void PlaySpeechButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isTtsCoolingDown) return;
            try
            {
                if (Vm.IsSpeaking)
                {
                    _isTtsCoolingDown = true;
                    _mediaPlayer.Pause();
                    _ttsCts?.Cancel();
                    _ttsCts?.Dispose();
                    _ttsCts = null;
                    _ttsQueue.Clear();
                    _prefetchedAudioTask = null;
                    ResetSpeechState();
                    await Task.Delay(300);
                    _isTtsCoolingDown = false;
                    return;
                }

                int targetIdx = SpeechTargetComboBox != null ? SpeechTargetComboBox.SelectedIndex : 0;
                string text = targetIdx == 0 ? Vm.OriginalText : Vm.TranslatedText;
                if (string.IsNullOrWhiteSpace(text))
                {
                    ShowInfo(InfoBarSeverity.Warning, "没有可朗读的文本，请先识别或翻译");
                    return;
                }

                Vm.IsSpeaking = true;
                _isTtsCoolingDown = true;
                PlayIcon.Glyph = "\uE71A"; // 停止方块图标
                if (PlayText != null) PlayText.Text = "停止";
                ToolTipService.SetToolTip(PlaySpeechButton, "停止朗读");

                _recordedAudioChunks.Clear();
                _prefetchedAudioTask = null;
                _ttsCts = new CancellationTokenSource();
                _currentTtsLan = LanguageDetector.SpeechLanguage(text);
                _currentTtsVoice = VoiceComboBox.SelectedItem != null
                    ? (int)((ComboBoxItem)VoiceComboBox.SelectedItem).Tag!
                    : VoiceCatalog.DefaultVoiceId;
                _currentTtsIsWebSocket = TtsProtocolComboBox != null && TtsProtocolComboBox.SelectedIndex == 1;

                EnqueueTextChunks(text);
                PlayNextChunk();
                _isTtsCoolingDown = false;
            }
            catch (Exception ex)
            {
                Logger.Error("MainWindow", "朗读启动失败", ex);
                ResetSpeechState();
                _isTtsCoolingDown = false;
            }
        }

        private void EnqueueTextChunks(string text)
        {
            _ttsQueue.Clear();
            const int MaxChunkLen = 300;
            var sentences = Regex.Split(text, @"(?<=[。！？；\n\r.!?;])");
            string chunk = "";
            foreach (var raw in sentences)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string s = raw;
                // 超长无标点单句硬切，防止单段超过百度 TTS 300 字上限
                while (s.Length > MaxChunkLen)
                {
                    if (!string.IsNullOrWhiteSpace(chunk)) { _ttsQueue.Enqueue(chunk); chunk = ""; }
                    _ttsQueue.Enqueue(s[..MaxChunkLen]);
                    s = s[MaxChunkLen..];
                }
                if (chunk.Length + s.Length > MaxChunkLen)
                {
                    if (!string.IsNullOrWhiteSpace(chunk)) _ttsQueue.Enqueue(chunk);
                    chunk = s;
                }
                else chunk += s;
            }
            if (!string.IsNullOrWhiteSpace(chunk)) _ttsQueue.Enqueue(chunk);
        }

        private Task<byte[]> SynthesizeChunkAsync(string chunk, CancellationToken ct)
        {
            var category = VoiceCatalog.CategoryFromIndex(VoiceCategoryComboBox?.SelectedIndex ?? 0);
            var voice = new VoiceInfo("", _currentTtsVoice, category);
            return Task.Run(() => _speech.SynthesizeAsync(chunk, voice, _currentTtsLan, _currentTtsIsWebSocket, ct), ct);
        }

        private async void PlayNextChunk()
        {
            var cts = _ttsCts;
            if (cts == null || cts.IsCancellationRequested) { ResetSpeechState(); return; }

            Task<byte[]> currentTask;
            if (_prefetchedAudioTask != null)
            {
                currentTask = _prefetchedAudioTask;
                _prefetchedAudioTask = null;
            }
            else if (_ttsQueue.Count > 0)
            {
                currentTask = SynthesizeChunkAsync(_ttsQueue.Dequeue(), cts.Token);
            }
            else
            {
                ResetSpeechState();
                return;
            }

            try
            {
                byte[] audio = await currentTask;
                if (audio.Length > 0 && !cts.IsCancellationRequested)
                {
                    _recordedAudioChunks.Add(audio);

                    // 播放当前段的同时预取下一段，消除多段朗读时的网络停顿
                    if (_ttsQueue.Count > 0 && !cts.IsCancellationRequested)
                        _prefetchedAudioTask = SynthesizeChunkAsync(_ttsQueue.Dequeue(), cts.Token);

                    if (_previousAudioStream != null)
                    {
                        _previousAudioStream.Dispose();
                        _previousAudioStream = null;
                    }

                    var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(audio);
                        await writer.StoreAsync();
                    }
                    stream.Seek(0);
                    _previousAudioStream = stream;
                    _mediaPlayer.Source = MediaSource.CreateFromStream(stream, "audio/mp3");
                    _mediaPlayer.Play();
                }
                else ResetSpeechState();
            }
            catch (OperationCanceledException) { ResetSpeechState(); }
            catch (Exception ex) { ResetSpeechState(); ShowInfo(InfoBarSeverity.Error, $"音频错误：{ex.Message}"); }
        }

        private void ResetSpeechState()
        {
            Vm.IsSpeaking = false;
            PlayIcon.Glyph = "\uE768";
            if (PlayText != null) PlayText.Text = "朗读";
            ToolTipService.SetToolTip(PlaySpeechButton, "朗读文本");
            _prefetchedAudioTask = null;
            _ttsCts?.Dispose();
            _ttsCts = null;
        }

        /// <summary>导出本次朗读的全部 MP3 音频（多段自动合并，不再只保存最后一段）。</summary>
        private async void DownloadSpeechButton_Click(object sender, RoutedEventArgs e)
        {
            if (_recordedAudioChunks.Count == 0)
            {
                ShowInfo(InfoBarSeverity.Warning, "没有可导出的音频，请先点击朗读生成音频");
                return;
            }

            try
            {
                int totalLen = 0;
                foreach (var c in _recordedAudioChunks) totalLen += c.Length;
                byte[] merged = new byte[totalLen];
                int offset = 0;
                foreach (var c in _recordedAudioChunks)
                {
                    System.Buffer.BlockCopy(c, 0, merged, offset, c.Length);
                    offset += c.Length;
                }

                var picker = new Windows.Storage.Pickers.FileSavePicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary;
                picker.FileTypeChoices.Add("MP3 音频", new List<string> { ".mp3" });
                picker.SuggestedFileName = $"BabelLens_{DateTime.Now:yyyyMMdd_HHmmss}";

                var file = await picker.PickSaveFileAsync();
                if (file != null)
                {
                    await Windows.Storage.FileIO.WriteBytesAsync(file, merged);
                    ShowInfo(InfoBarSeverity.Success, $"音频已导出（{_recordedAudioChunks.Count} 段合并）：{file.Path}");
                }
            }
            catch (Exception ex)
            {
                ShowInfo(InfoBarSeverity.Error, $"导出失败：{ex.Message}");
            }
        }

        // ── 状态提示横幅（非侵入，自动消失，不覆盖译文） ──────
        private DispatcherTimer? _infoBarTimer;
        private void ShowInfo(InfoBarSeverity severity, string message)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _infoBarTimer?.Stop();
                StatusInfoBar.Severity = severity;
                StatusInfoBar.Message = message;
                StatusInfoBar.IsOpen = true;
                _infoBarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
                _infoBarTimer.Tick += (s, e) => { _infoBarTimer!.Stop(); StatusInfoBar.IsOpen = false; };
                _infoBarTimer.Start();
            });
        }

        // ── 滚动同步 ──────────────────────────────────────────

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (!_initialFocusSet && args.WindowActivationState != WindowActivationState.Deactivated)
            {
                _initialFocusSet = true;
                DispatcherQueue.TryEnqueue(() => OriginalTextBox?.Focus(FocusState.Programmatic));
            }

            if (_originalScroll == null && OriginalTextBox != null)
            {
                _originalScroll = FindVisualChild<ScrollViewer>(OriginalTextBox);
                _translatedScroll = FindVisualChild<ScrollViewer>(TranslatedTextBox);
                if (_originalScroll != null && _translatedScroll != null)
                {
                    _originalScroll.ViewChanged += (s, e) => SyncScroll(_originalScroll, _translatedScroll);
                    _translatedScroll.ViewChanged += (s, e) => SyncScroll(_translatedScroll, _originalScroll);
                }
            }
        }

        private void SyncScroll(ScrollViewer source, ScrollViewer target)
        {
            if (_isSyncing) return;
            _isSyncing = true;
            target.ChangeView(null, source.VerticalOffset, null, true);
            _isSyncing = false;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed) return typed;
                var result = FindVisualChild<T>(child);
                if (result != null) return result;
            }
            return null;
        }
    }
}
