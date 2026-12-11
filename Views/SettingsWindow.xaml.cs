#nullable disable
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.Graphics;
using OcrTranslator.Models;
using OcrTranslator.Services;
using OcrTranslator.ViewModels;

namespace OcrTranslator.Views
{
    public sealed partial class SettingsWindow : Window
    {
        private readonly SettingsService _settings;
        private readonly StartupService _startup;
        private readonly ThemeService _theme;
        private readonly OfflineModelManager _offlineModels;
        private readonly HardwareAccelerationService _hwAccel;
        private readonly RapidOcrLocalEngine _rapidOcr;
        private readonly OpenAiCompatibleTranslator _openAiTranslator;
        private readonly AppUpdateService _updater;
        private readonly ClipboardService _clipboard;
        private System.Threading.CancellationTokenSource _modelDownloadCts;
        private System.Threading.CancellationTokenSource _updateCts;
        private AppUpdateService.UpdateCheckResult _latestUpdateInfo;

        /// <summary>设置页数据（模式/字体开关、字体搜索）。</summary>
        public SettingsViewModel Vm { get; }

        // 缓存系统字体列表（避免每次打开设置页都调用系统 API）
#nullable enable
        private static List<string>? _cachedFontNames;
#nullable disable
        public static List<string> GetCachedFontNames()
        {
            if (_cachedFontNames == null)
            {
                var list = new List<string>();
                try
                {
                    // GDI+ 原生枚举：字体缓存异常/句柄紧张时可能抛（间歇性，曾致托盘开设置闪退）
                    foreach (var f in System.Drawing.FontFamily.Families)
                        if (!f.Name.StartsWith("@")) list.Add(f.Name);
                }
                catch (Exception ex)
                {
                    Logger.Warn("Settings", $"枚举系统字体失败，使用回退列表: {ex.Message}");
                }
                if (list.Count == 0)
                    list.AddRange(new[] { "Consolas", "Microsoft YaHei UI", "Segoe UI", "SimSun", "SimHei", "KaiTi" });
                _cachedFontNames = list;
            }
            return _cachedFontNames;
        }

        // 快捷键录制状态
        private bool _isRecording = false;
        private string _recordingTarget = ""; // "Ocr" 或 "Translate"
        private string _currentOcrHotkey;
        private string _currentTranslateHotkey;

        private const string DEFAULT_OCR_HOTKEY = "Shift+S";
        private const string DEFAULT_TRANSLATE_HOTKEY = "Shift+F";

        // Win32 键盘钩子用于录制
        private IntPtr _hookId = IntPtr.Zero;
        private Platform.Win32.NativeMethods.LowLevelKeyboardProc _hookProc;

        private bool _shiftPressed = false;
        private bool _ctrlPressed = false;
        private bool _altPressed = false;

        // 录制超时保护（10秒自动停止）
        private DispatcherTimer _recordingTimeoutTimer;

        // 主题加载中标志（避免初始化触发 SelectionChanged）
        private bool _isLoading = false;

        public SettingsWindow()
        {
            _settings = App.Services.GetService<SettingsService>();
            _startup = App.Services.GetService<StartupService>();
            _theme = App.Services.GetService<ThemeService>();
            _offlineModels = App.Services.GetService<OfflineModelManager>();
            _hwAccel = App.Services.GetService<HardwareAccelerationService>();
            _rapidOcr = App.Services.GetService<RapidOcrLocalEngine>();
            _openAiTranslator = App.Services.GetService<OpenAiCompatibleTranslator>();
            _updater = App.Services.GetService<AppUpdateService>();
            _clipboard = App.Services.GetService<ClipboardService>();
            Vm = new SettingsViewModel();

            InitializeComponent();

            // 极简纯色分层表面（去毛玻璃） + 主题同步
            if (this.Content is FrameworkElement root) _theme.ApplyTo(root);

            try
            {
                var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
                if (System.IO.File.Exists(icoPath)) this.AppWindow.SetIcon(icoPath);
            }
            catch { }

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateCaptionColors();
            // 跟随系统暗色实时变化（System 模式下 RequestedTheme 是 Default，需监听 ActualTheme）
            if (this.Content is FrameworkElement themeRoot)
                themeRoot.ActualThemeChanged += (s, e) => UpdateCaptionColors();

            // 恢复窗口几何：校验保存值，避免损坏配置导致 MoveAndResize/Resize 抛 E_INVALIDARG
            int sw = AppSettings.GetInt("SettingsWinW", 0), sh = AppSettings.GetInt("SettingsWinH", 0);
            if (sw >= 400 && sh >= 300)
            {
                this.AppWindow.MoveAndResize(new RectInt32(
                    AppSettings.GetInt("SettingsWinX", 0), AppSettings.GetInt("SettingsWinY", 0), sw, sh));
            }
            else { this.AppWindow.Resize(new SizeInt32(900, 700)); }

            this.Closed += (s, e) => {
                AppSettings.BeginBatch();
                AppSettings.Set("SettingsWinX", this.AppWindow.Position.X);
                AppSettings.Set("SettingsWinY", this.AppWindow.Position.Y);
                AppSettings.Set("SettingsWinW", this.AppWindow.Size.Width);
                AppSettings.Set("SettingsWinH", this.AppWindow.Size.Height);
                AppSettings.EndBatch();

                if (_isRecording)
                {
                    _isRecording = false;
                    _recordingTimeoutTimer?.Stop();
                    _recordingTimeoutTimer = null;
                }
                UnhookKeyboard();

                if (_modelDownloadCts != null)
                {
                    try { _modelDownloadCts.Cancel(); } catch { }
                    _modelDownloadCts.Dispose();
                    _modelDownloadCts = null;
                }

                if (_updateCts != null)
                {
                    try { _updateCts.Cancel(); } catch { }
                    _updateCts.Dispose();
                    _updateCts = null;
                }

                // 从主题服务注销，避免对已关闭窗口的元素设置 RequestedTheme
                if (this.Content is FrameworkElement closedRoot) _theme.RemoveRoot(closedRoot);
            };

            try { LoadSettings(); }
            catch (Exception ex) { Logger.Error("Settings", "加载设置页失败", ex); }
        }

        private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            SystemPanel.Visibility = Visibility.Collapsed;
            ApiPanel.Visibility = Visibility.Collapsed;
            HotkeyPanel.Visibility = Visibility.Collapsed;
            OcrModePanel.Visibility = Visibility.Collapsed;
            FontPanel.Visibility = Visibility.Collapsed;
            AboutPanel.Visibility = Visibility.Collapsed;

            string tag = ((NavigationViewItem)args.SelectedItem).Tag.ToString();
            if (tag == "SystemTab") SystemPanel.Visibility = Visibility.Visible;
            else if (tag == "ApiTab") ApiPanel.Visibility = Visibility.Visible;
            else if (tag == "HotkeyTab") HotkeyPanel.Visibility = Visibility.Visible;
            else if (tag == "OcrModeTab") OcrModePanel.Visibility = Visibility.Visible;
            else if (tag == "FontTab") FontPanel.Visibility = Visibility.Visible;
            else if (tag == "AboutTab") AboutPanel.Visibility = Visibility.Visible;
        }

        /// <summary>供主窗口切换引擎/模型时实时同步已打开的设置页下拉状态，防止两边不一致。</summary>
        public void SyncEngineSelectionFromSettings()
        {
            _isLoading = true;
            try
            {
                SelectComboByTag(OcrProviderComboBox, _settings.OcrProvider, "auto");
                SelectComboByTag(OfflineTierComboBox, _settings.OfflineOcrTier, OfflineModelManager.TierV5Mobile);
                if (BaiduOfflineLayoutSwitch != null) BaiduOfflineLayoutSwitch.IsOn = _settings.BaiduUseOfflineLayout;
                string defMode = _settings.DefaultOcrMode;
                for (int i = 0; i < DefaultOcrModeComboBox.Items.Count; i++)
                {
                    if ((DefaultOcrModeComboBox.Items[i] as ComboBoxItem)?.Content?.ToString() == defMode)
                    { DefaultOcrModeComboBox.SelectedIndex = i; break; }
                }
            }
            finally
            {
                _isLoading = false;
            }
            RefreshOfflineModelStatus();
        }

        private void LoadSettings()
        {
            // 引擎选择
            _isLoading = true;
            SelectComboByTag(OcrProviderComboBox, _settings.OcrProvider, "auto");
            SelectComboByTag(OfflineTierComboBox, _settings.OfflineOcrTier, OfflineModelManager.TierV5Mobile);
            SelectComboByTag(OfflineAccelComboBox, _settings.OfflineAccelMode, HardwareAccelerationService.ModeAuto);
            SelectComboByTag(TranslateProviderComboBox, _settings.TranslateProvider, "baidu");
            if (BaiduOfflineLayoutSwitch != null) BaiduOfflineLayoutSwitch.IsOn = _settings.BaiduUseOfflineLayout;
            _isLoading = false;
            RefreshOfflineModelStatus();
            RefreshHwAccelStatus();

            OpenAiBaseUrlBox.Text = _settings.OpenAiBaseUrl;
            OpenAiModelBox.Text = _settings.OpenAiModel;
            OpenAiVisionBaseUrlBox.Text = _settings.OpenAiVisionBaseUrl;
            OpenAiVisionModelBox.Text = _settings.OpenAiVisionModel;
            OpenAiApiKeyBox.Password = _settings.OpenAiApiKey;

            OcrApiKeyBox.Text = _settings.OcrApiKey;
            OcrSecretKeyBox.Password = _settings.OcrSecretKey;
            VoiceApiKeyBox.Text = _settings.VoiceApiKey;
            VoiceSecretKeyBox.Password = _settings.VoiceSecretKey;
            TransAppIdBox.Text = _settings.TransAppId;
            TransSecretKeyBox.Password = _settings.TransSecretKey;

            AutoTranslateSwitch.IsOn = _settings.AutoTranslate;
            OcrFocusSwitch.IsOn = _settings.OcrFocusOriginal;

            // 主题单选
            _isLoading = true;
            ThemeRadio.SelectedIndex = (int)_theme.Current;
            _isLoading = false;

            // 默认 OCR 模式下拉框
            DefaultOcrModeComboBox.Items.Clear();
            foreach (var mode in OcrModes.All)
                DefaultOcrModeComboBox.Items.Add(new ComboBoxItem { Content = mode.DisplayName });
            string currentDefaultMode = _settings.DefaultOcrMode;
            int defaultModeIdx = 0;
            for (int i = 0; i < DefaultOcrModeComboBox.Items.Count; i++)
            {
                if ((DefaultOcrModeComboBox.Items[i] as ComboBoxItem)?.Content?.ToString() == currentDefaultMode)
                { defaultModeIdx = i; break; }
            }
            if (DefaultOcrModeComboBox.Items.Count > 0) DefaultOcrModeComboBox.SelectedIndex = defaultModeIdx;

            // 模式与字体开关（虚拟化列表，避免一次性创建 175 个控件）
            Vm.Load(_settings, GetCachedFontNames());

            // 快捷键
            _currentOcrHotkey = _settings.OcrHotkey;
            _currentTranslateHotkey = _settings.TranslateHotkey;
            OcrHotkeyBtn.Content = _currentOcrHotkey;
            TranslateHotkeyBtn.Content = _currentTranslateHotkey;

            // 开机自启与自动更新状态
            StartupSwitch.IsOn = _startup.IsEnabled();
            if (AutoCheckUpdateSwitch != null)
                AutoCheckUpdateSwitch.IsOn = _settings.AutoCheckUpdate;
            if (AboutVersionBadge != null)
                AboutVersionBadge.Text = $"v{AppUpdateService.GetCurrentVersionString()}";
        }

        /// <summary>供主窗口发现新版本时直达「关于」页并预填最新更新信息。</summary>
        public void NavigateToAboutAndShowUpdate(AppUpdateService.UpdateCheckResult preloaded = null)
        {
            foreach (var item in SettingsNav.MenuItems)
            {
                if (item is NavigationViewItem navItem && navItem.Tag?.ToString() == "AboutTab")
                {
                    SettingsNav.SelectedItem = navItem;
                    break;
                }
            }

            if (preloaded != null)
                RenderUpdateCheckResult(preloaded);
        }

        private void RenderUpdateCheckResult(AppUpdateService.UpdateCheckResult info)
        {
            _latestUpdateInfo = info;
            if (info.HasUpdate)
            {
                string sizeStr = info.AssetSizeBytes > 0 ? $"（{info.AssetSizeBytes / 1048576.0:F1} MB）" : "";
                UpdateStatusText.Text = $"发现新版本 {info.LatestTag}{sizeStr}（当前 v{info.CurrentVersion}），支持一键自动下载并热更新重启。";
                ApplyUpdateBtn.Content = $"下载并更新至 {info.LatestTag}";
                ApplyUpdateBtn.Visibility = string.IsNullOrWhiteSpace(info.DownloadUrl) ? Visibility.Collapsed : Visibility.Visible;
                UpdateNotesText.Text = info.ReleaseNotes;
                UpdateNotesBox.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = $"当前已是最新版本（v{info.CurrentVersion}，GitHub 最新：{info.LatestTag}）。";
                ApplyUpdateBtn.Visibility = Visibility.Collapsed;
                UpdateNotesBox.Visibility = Visibility.Collapsed;
            }
        }

        private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_updater == null) return;
            CheckUpdateBtn.IsEnabled = false;
            ApplyUpdateBtn.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = "正在连接 GitHub 检查最新版本…";
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                var info = await _updater.CheckForUpdateAsync(cts.Token);
                RenderUpdateCheckResult(info);
            }
            catch (Exception ex)
            {
                UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
            }
            finally
            {
                CheckUpdateBtn.IsEnabled = true;
            }
        }

        private async void ApplyUpdateBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_updater == null || _latestUpdateInfo == null || !_latestUpdateInfo.HasUpdate) return;

            if (_updateCts != null)
            {
                try { _updateCts.Cancel(); } catch { }
                return;
            }

            _updateCts = new System.Threading.CancellationTokenSource();
            var cts = _updateCts;
            CheckUpdateBtn.IsEnabled = false;
            ApplyUpdateBtn.Content = "取消下载";
            UpdateDownloadProgress.Value = 0;
            UpdateDownloadProgress.IsIndeterminate = false;
            UpdateDownloadProgress.Visibility = Visibility.Visible;

            var progress = new Progress<AppUpdateService.DownloadProgressInfo>(p =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateDownloadProgress.IsIndeterminate = p.TotalBytes <= 0 && p.Percent < 100;
                    UpdateDownloadProgress.Value = p.Percent;
                    UpdateStatusText.Text = p.StatusText;
                });
            });

            try
            {
                string stagingDir = await _updater.DownloadAndStageUpdateAsync(_latestUpdateInfo, progress, cts.Token);
                UpdateStatusText.Text = "校验完成，正在应用更新并自动重启 BabelLens…";
                _updater.LaunchApplyUpdateScript(stagingDir);
                App.MainWindowInstance?.GracefulExitForUpdate();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                UpdateStatusText.Text = "已取消下载更新。";
            }
            catch (Exception ex)
            {
                Logger.Error("Settings", "自动更新失败", ex);
                UpdateStatusText.Text = $"更新失败：{ex.Message}（可点击右侧「查看 Release 页面」手动下载）";
            }
            finally
            {
                if (ReferenceEquals(_updateCts, cts))
                    _updateCts = null;
                cts.Dispose();
                CheckUpdateBtn.IsEnabled = true;
                UpdateDownloadProgress.Visibility = Visibility.Collapsed;
                if (_latestUpdateInfo != null && _latestUpdateInfo.HasUpdate)
                    ApplyUpdateBtn.Content = $"下载并更新至 {_latestUpdateInfo.LatestTag}";
            }
        }

        private void OpenReleasePageBtn_Click(object sender, RoutedEventArgs e)
            => AppUpdateService.OpenExternalUrl(_latestUpdateInfo?.HtmlUrl ?? AppUpdateService.ReleasesUrl);

        private void StarGithubBtn_Click(object sender, RoutedEventArgs e)
            => AppUpdateService.OpenExternalUrl(AppUpdateService.RepoUrl);

        private void OpenGithubIssuesBtn_Click(object sender, RoutedEventArgs e)
            => AppUpdateService.OpenExternalUrl(AppUpdateService.IssuesUrl);

        private void CopyRepoUrlBtn_Click(object sender, RoutedEventArgs e)
        {
            _clipboard?.SetText(AppUpdateService.RepoUrl);
            CopyRepoUrlBtn.Content = "已复制链接";
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (s, ev) => { t.Stop(); CopyRepoUrlBtn.Content = "复制仓库地址"; };
            t.Start();
        }

        private void FontSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            Vm.ApplyFontFilter();
        }

        private void ThemeRadio_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            AppTheme theme = ThemeRadio.SelectedIndex switch
            {
                0 => AppTheme.Light,
                1 => AppTheme.Dark,
                _ => AppTheme.System,
            };
            _theme.Apply(theme);
            UpdateCaptionColors();
        }

        /// <summary>设置 caption 按钮（最小化/最大化/关闭）颜色，确保在 Mica 背景下清晰可见。</summary>
        private void UpdateCaptionColors()
        {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var titleBar = this.AppWindow.TitleBar;
            // 用实际主题判断（System 模式下跟随系统暗色，而非只看三态开关）
            bool isDark = (this.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
            var fg = isDark ? Microsoft.UI.Colors.White : Microsoft.UI.ColorHelper.FromArgb(255, 30, 30, 30);
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(40, 128, 128, 128);
            titleBar.ButtonPressedBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(80, 128, 128, 128);
            titleBar.ButtonForegroundColor = fg;
            titleBar.ButtonHoverForegroundColor = fg;
        }

        // ── 开机自启 ──────────────────────────────────────────

        private void StartupSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (StartupSwitch.IsOn != _startup.IsEnabled())
                _startup.SetEnabled(StartupSwitch.IsOn);
        }

        // ── OCR 快捷键录制 ────────────────────────────────────

        private void OcrHotkeyBtn_Click(object sender, RoutedEventArgs e)
        {
            Logger.Info("Settings", "开始录制 OCR 快捷键...");
            if (_isRecording) StopRecording();
            _recordingTarget = "Ocr";
            _isRecording = true;
            OcrHotkeyBtn.Content = "请按下组合键...";
            OcrHotkeyBtn.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
            StartRecording();
        }

        private void TranslateHotkeyBtn_Click(object sender, RoutedEventArgs e)
        {
            Logger.Info("Settings", "开始录制翻译快捷键...");
            if (_isRecording) StopRecording();
            _recordingTarget = "Translate";
            _isRecording = true;
            TranslateHotkeyBtn.Content = "请按下组合键...";
            TranslateHotkeyBtn.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
            StartRecording();
        }

        private void OcrHotkeyReset_Click(object sender, RoutedEventArgs e)
        {
            _currentOcrHotkey = DEFAULT_OCR_HOTKEY;
            OcrHotkeyBtn.Content = _currentOcrHotkey;
        }

        private void TranslateHotkeyReset_Click(object sender, RoutedEventArgs e)
        {
            _currentTranslateHotkey = DEFAULT_TRANSLATE_HOTKEY;
            TranslateHotkeyBtn.Content = _currentTranslateHotkey;
        }

        private void StartRecording()
        {
            _shiftPressed = false;
            _ctrlPressed = false;
            _altPressed = false;
            _hookProc = HookCallback;
            _hookId = SetHook(_hookProc);

            _recordingTimeoutTimer?.Stop();
            _recordingTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _recordingTimeoutTimer.Tick += (s, e) =>
            {
                _recordingTimeoutTimer.Stop();
                if (_isRecording)
                {
                    StopRecording();
                    Logger.Warn("Settings", "快捷键录制超时，自动停止");
                }
            };
            _recordingTimeoutTimer.Start();
        }

        private void StopRecording()
        {
            _isRecording = false;
            _recordingTimeoutTimer?.Stop();
            _recordingTimeoutTimer = null;
            UnhookKeyboard();
            _recordingTarget = "";

            DispatcherQueue.TryEnqueue(() =>
            {
                OcrHotkeyBtn.Content = _currentOcrHotkey;
                TranslateHotkeyBtn.Content = _currentTranslateHotkey;
            });
        }

        private IntPtr SetHook(Platform.Win32.NativeMethods.LowLevelKeyboardProc proc)
        {
            var curModule = System.Diagnostics.Process.GetCurrentProcess().MainModule;
            return Platform.Win32.NativeMethods.SetWindowsHookEx(13, proc, Platform.Win32.NativeMethods.GetModuleHandle(curModule.ModuleName), 0);
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vkCode = Marshal.ReadInt32(lParam);
                bool isKeyDown = wParam == (IntPtr)0x0100;
                bool isKeyUp = wParam == (IntPtr)0x0101;

                // ESC 取消录制
                if (isKeyDown && vkCode == 0x1B)
                {
                    StopRecording();
                    return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                }

                // 追踪修饰键状态
                if (vkCode == 0x10 || vkCode == 0xA0 || vkCode == 0xA1)
                {
                    if (isKeyDown) _shiftPressed = true;
                    else if (isKeyUp) _shiftPressed = false;
                    return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                }
                if (vkCode == 0x11 || vkCode == 0xA2 || vkCode == 0xA3)
                {
                    if (isKeyDown) _ctrlPressed = true;
                    else if (isKeyUp) _ctrlPressed = false;
                    return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                }
                if (vkCode == 0x12 || vkCode == 0xA4 || vkCode == 0xA5)
                {
                    if (isKeyDown) _altPressed = true;
                    else if (isKeyUp) _altPressed = false;
                    return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                }
                if (vkCode == 0x5B || vkCode == 0x5C)
                {
                    return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                }

                // 普通键按下时，尝试录制快捷键
                if (isKeyDown && _isRecording)
                {
                    // 单功能键（F1-F12、PrintScreen 等）可独立作为快捷键，无需修饰键
                    bool isFunctionKey = (vkCode >= 0x70 && vkCode <= 0x7B)  // F1-F12
                        || vkCode == 0x2C   // PrintScreen
                        || vkCode == 0x13   // Pause
                        || vkCode == 0x91   // ScrollLock
                        || vkCode == 0x90;  // NumLock

                    var parts = new List<string>();
                    if (_ctrlPressed) parts.Add("Ctrl");
                    if (_altPressed) parts.Add("Alt");
                    if (_shiftPressed) parts.Add("Shift");
                    parts.Add(GetKeyName(vkCode));

                    string hotkey = string.Join("+", parts);

                    // 允许：组合键（修饰键+普通键）或 单功能键
                    if (parts.Count >= 2 || (parts.Count == 1 && isFunctionKey))
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_recordingTarget == "Ocr")
                            {
                                _currentOcrHotkey = hotkey;
                                OcrHotkeyBtn.Content = hotkey;
                            }
                            else if (_recordingTarget == "Translate")
                            {
                                _currentTranslateHotkey = hotkey;
                                TranslateHotkeyBtn.Content = hotkey;
                            }
                            StopRecording();
                        });
                        return (IntPtr)1; // 吞掉已录制的键
                    }
                    else
                    {
                        // 普通键无修饰：提示并继续等待（不停止录制，可继续按）
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            string hint = "请按 组合键 或 功能键(F1-F12)";
                            if (_recordingTarget == "Ocr")
                                OcrHotkeyBtn.Content = hint;
                            else if (_recordingTarget == "Translate")
                                TranslateHotkeyBtn.Content = hint;
                        });
                        // 重置修饰键状态，避免残留导致后续判断异常
                        _shiftPressed = false;
                        _ctrlPressed = false;
                        _altPressed = false;
                        return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
                    }
                }
            }
            return Platform.Win32.NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void UnhookKeyboard()
        {
            if (_hookId != IntPtr.Zero)
            {
                Platform.Win32.NativeMethods.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }

        private string GetKeyName(int vkCode)
        {
            return vkCode switch
            {
                0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause",
                0x14 => "CapsLock", 0x1B => "Esc", 0x20 => "Space",
                0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End", 0x24 => "Home",
                0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
                0x2C => "PrintScreen", 0x2D => "Insert", 0x2E => "Delete",
                0x5B => "LWin", 0x5C => "RWin",
                0x60 => "Num0", 0x61 => "Num1", 0x62 => "Num2", 0x63 => "Num3",
                0x64 => "Num4", 0x65 => "Num5", 0x66 => "Num6", 0x67 => "Num7",
                0x68 => "Num8", 0x69 => "Num9",
                0x6A => "Num*", 0x6B => "Num+", 0x6D => "Num-", 0x6E => "Num.", 0x6F => "Num/",
                0x70 => "F1", 0x71 => "F2", 0x72 => "F3", 0x73 => "F4",
                0x74 => "F5", 0x75 => "F6", 0x76 => "F7", 0x77 => "F8",
                0x78 => "F9", 0x79 => "F10", 0x7A => "F11", 0x7B => "F12",
                0x90 => "NumLock", 0x91 => "ScrollLock",
                0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-",
                0xBE => ".", 0xBF => "/", 0xC0 => "`",
                0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
                _ => ((char)vkCode).ToString().ToUpper()
            };
        }

        private static void SelectComboByTag(ComboBox combo, string tag, string fallbackTag)
        {
            if (combo == null) return;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if ((combo.Items[i] as ComboBoxItem)?.Tag?.ToString() == tag)
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if ((combo.Items[i] as ComboBoxItem)?.Tag?.ToString() == fallbackTag)
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private string GetSelectedOfflineTier()
            => (OfflineTierComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? OfflineModelManager.TierV5Mobile;

        private void RefreshOfflineModelStatus()
        {
            if (OfflineModelStatusText == null || _offlineModels == null) return;
            string tier = GetSelectedOfflineTier();
            bool ready = _offlineModels.IsReady(tier);
            OfflineModelStatusText.Text = _offlineModels.GetStatusText(tier);
            if (DownloadModelBtn != null)
                DownloadModelBtn.Content = ready ? "已就绪" : "下载模型";
            if (DeleteModelBtn != null)
                DeleteModelBtn.IsEnabled = ready;
        }

        private void OfflineTierComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            RefreshOfflineModelStatus();
        }

        private async void DownloadModelBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_modelDownloadCts != null)
            {
                // 再次点击即取消下载
                try { _modelDownloadCts.Cancel(); } catch { }
                return;
            }

            string tier = GetSelectedOfflineTier();
            if (_offlineModels.IsReady(tier))
            {
                RefreshOfflineModelStatus();
                return;
            }

            _modelDownloadCts = new System.Threading.CancellationTokenSource();
            var cts = _modelDownloadCts;
            DownloadModelBtn.Content = "取消下载";
            DeleteModelBtn.IsEnabled = false;
            OfflineTierComboBox.IsEnabled = false;

            var progress = new Progress<string>(msg =>
            {
                DispatcherQueue.TryEnqueue(() => OfflineModelStatusText.Text = msg);
            });

            try
            {
                await _offlineModels.EnsureDownloadedAsync(tier, progress, cts.Token);
                _settings.OfflineOcrTier = tier;
                _rapidOcr.ResetSession();
                RefreshOfflineModelStatus();
            }
            catch (OperationCanceledException)
            {
                OfflineModelStatusText.Text = "已取消下载";
            }
            catch (Exception ex)
            {
                Logger.Error("Settings", "下载 PP-OCRv6 模型失败", ex);
                OfflineModelStatusText.Text = $"下载失败：{ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(_modelDownloadCts, cts))
                    _modelDownloadCts = null;
                cts.Dispose();
                OfflineTierComboBox.IsEnabled = true;
                RefreshOfflineModelStatus();
            }
        }

        private void DeleteModelBtn_Click(object sender, RoutedEventArgs e)
        {
            string tier = GetSelectedOfflineTier();
            _rapidOcr.ResetSession();
            _offlineModels.DeleteModels(tier);
            RefreshOfflineModelStatus();
        }

        private string GetSelectedAccelMode()
            => (OfflineAccelComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? HardwareAccelerationService.ModeAuto;

        private void RefreshHwAccelStatus()
        {
            if (HwAccelStatusText == null || _hwAccel == null) return;
            HwAccelStatusText.Text = _hwAccel.GetHardwareSummary(GetSelectedAccelMode());
        }

        private void OfflineAccelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading) return;
            RefreshHwAccelStatus();
        }

        private async void PrepareGpuEpBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_hwAccel == null) return;
            PrepareGpuEpBtn.IsEnabled = false;
            HwAccelStatusText.Text = "正在检测并准备 Windows ML 显卡加速插件…";
            try
            {
                var progress = new Progress<string>(msg => DispatcherQueue.TryEnqueue(() => HwAccelStatusText.Text = msg));
                string result = await _hwAccel.EnsureCertifiedProvidersAsync(progress);
                _rapidOcr.ResetSession();
                HwAccelStatusText.Text = $"{result} · {_hwAccel.GetHardwareSummary(GetSelectedAccelMode())}";
            }
            catch (Exception ex)
            {
                Logger.Warn("Settings", $"准备 GPU 加速插件失败: {ex.Message}");
                HwAccelStatusText.Text = $"准备失败（不影响 CPU 使用）：{ex.Message}";
            }
            finally
            {
                PrepareGpuEpBtn.IsEnabled = true;
            }
        }

        private void OllamaVisionPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string modelName) return;
            OpenAiVisionBaseUrlBox.Text = "http://127.0.0.1:11434/v1";
            OpenAiVisionModelBox.Text = modelName;
            OpenAiTestResultText.Text = $"已填充本地 Ollama 视觉模型预设：{modelName}（请先在本机执行 ollama pull {modelName}，点「保存并应用」后即可在主界面选用「公式/排版 (视觉模型)」）";
        }

        private async void TestOpenAiBtn_Click(object sender, RoutedEventArgs e)
        {
            TestOpenAiBtn.IsEnabled = false;
            OpenAiTestResultText.Text = "正在测试连通性…";
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                string result = await _openAiTranslator.TestConnectionAsync(
                    OpenAiBaseUrlBox.Text, OpenAiModelBox.Text, OpenAiApiKeyBox.Password, cts.Token);
                sw.Stop();
                OpenAiTestResultText.Text = $"连接成功 ({sw.ElapsedMilliseconds}ms)：Hello → {result}";
            }
            catch (Exception ex)
            {
                OpenAiTestResultText.Text = ex.Message;
            }
            finally
            {
                TestOpenAiBtn.IsEnabled = true;
            }
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            Logger.Info("Settings", "保存设置...");
            AppSettings.BeginBatch(); // 批量模式：避免大量 Set 频繁写盘导致卡顿

            if (OcrProviderComboBox.SelectedItem is ComboBoxItem ocrProv && ocrProv.Tag != null)
                _settings.OcrProvider = ocrProv.Tag.ToString();
            string newTier = GetSelectedOfflineTier();
            if (_settings.OfflineOcrTier != newTier)
            {
                _settings.OfflineOcrTier = newTier;
                _rapidOcr.ResetSession();
            }
            string newAccel = GetSelectedAccelMode();
            if (_settings.OfflineAccelMode != newAccel)
            {
                _settings.OfflineAccelMode = newAccel;
                _rapidOcr.ResetSession();
            }
            if (TranslateProviderComboBox.SelectedItem is ComboBoxItem transProv && transProv.Tag != null)
                _settings.TranslateProvider = transProv.Tag.ToString();
            if (BaiduOfflineLayoutSwitch != null)
                _settings.BaiduUseOfflineLayout = BaiduOfflineLayoutSwitch.IsOn;

            _settings.OpenAiBaseUrl = OpenAiBaseUrlBox.Text;
            _settings.OpenAiModel = OpenAiModelBox.Text;
            _settings.OpenAiVisionBaseUrl = OpenAiVisionBaseUrlBox.Text;
            _settings.OpenAiVisionModel = OpenAiVisionModelBox.Text;
            _settings.OpenAiApiKey = OpenAiApiKeyBox.Password;

            _settings.OcrApiKey = OcrApiKeyBox.Text;
            _settings.OcrSecretKey = OcrSecretKeyBox.Password;
            _settings.VoiceApiKey = VoiceApiKeyBox.Text;
            _settings.VoiceSecretKey = VoiceSecretKeyBox.Password;
            _settings.TransAppId = TransAppIdBox.Text;
            _settings.TransSecretKey = TransSecretKeyBox.Password;

            _settings.AutoTranslate = AutoTranslateSwitch.IsOn;
            _settings.OcrFocusOriginal = OcrFocusSwitch.IsOn;
            if (AutoCheckUpdateSwitch != null)
                _settings.AutoCheckUpdate = AutoCheckUpdateSwitch.IsOn;

            // 保存默认 OCR 模式
            if (DefaultOcrModeComboBox.SelectedItem is ComboBoxItem selectedMode)
                _settings.DefaultOcrMode = selectedMode.Content.ToString();

            Vm.SaveToggles(_settings);

            _settings.OcrHotkey = _currentOcrHotkey;
            _settings.TranslateHotkey = _currentTranslateHotkey;
            Logger.Info("Settings", $"保存快捷键: OCR={_currentOcrHotkey}, Translate={_currentTranslateHotkey}");

            AppSettings.EndBatch(); // 一次性写盘
            Logger.Info("Settings", "设置保存完成");
            this.Close();
        }
    }
}
