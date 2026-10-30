using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using OcrTranslator.Abstractions;
using OcrTranslator.Services;
using OcrTranslator.ViewModels;
using OcrTranslator.Views;

namespace OcrTranslator;

/// <summary>
/// 应用入口：构造 DI 容器，注册全部服务/引擎/VM，启动主窗口。
/// </summary>
public partial class App : Application
{
    /// <summary>全局 DI 容器（视图与服务通过它解析依赖）。</summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>主窗体实例指针（供需要全局访问的场合）。</summary>
    public static MainWindow? MainWindowInstance { get; private set; }

    private Window? m_window;

    public App()
    {
        Logger.Info("App", "========================================");
        Logger.Info("App", "凝光 OCR v5.5.5 应用启动");
        Logger.Info("App", $"日志目录: {Logger.GetLogDirectory()}");
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            Logger.Info("App", $"程序路径: {exePath} | 文件版本: {fvi.FileVersion}");
        }
        catch { }
        Logger.Info("App", "========================================");

        // 单实例：第二个实例启动时转发激活，唤出已有主窗口
        try
        {
            Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().Activated += (s, e) =>
            {
                Logger.Info("App", "收到第二实例激活请求，唤出主窗口");
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                    ?.TryEnqueue(() => MainWindowInstance?.BringToFront());
            };
        }
        catch (Exception ex)
        {
            Logger.Warn("App", $"订阅单实例激活事件失败: {ex.Message}");
        }

        // 捕获所有未处理异常并写入日志
        this.UnhandledException += (s, e) =>
        {
            Logger.Error("App", $"未处理异常: {e.Exception?.GetType().FullName}", e.Exception);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Logger.Error("App", $"AppDomain 未处理异常: {(e.ExceptionObject as Exception)?.GetType().FullName}", e.ExceptionObject as Exception);
        };

        try
        {
            this.InitializeComponent();
        }
        catch (Exception ex)
        {
            Logger.Error("App", "InitializeComponent 失败", ex);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 先构建 DI 容器（MainWindow 构造时即从 App.Services 解析依赖）
        Services = ConfigureServices();

        m_window = new MainWindow();
        MainWindowInstance = m_window as MainWindow;
        m_window.Activate();
        Logger.Info("App", "MainWindow 已激活");
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // 命名 HttpClient（IHttpClientFactory 管理连接池）+ 统一重试处理器；
        // 各服务仍注入 HttpClient 单例，行为与之前一致，但获得退避重试能力
        services.AddTransient<RetryHandler>();
        services.AddHttpClient("baidu", c => c.Timeout = TimeSpan.FromSeconds(30))
                .AddHttpMessageHandler<RetryHandler>();
        services.AddSingleton(sp =>
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("baidu"));

        // 基础设施
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ThemeService>();

        // 百度引擎（接口 → 实现，未来可替换为其他引擎）
        services.AddSingleton<IBaiduTokenProvider, BaiduTokenProvider>();
        services.AddSingleton<IOcrEngine, BaiduOcrEngine>();
        services.AddSingleton<ITranslator, BaiduTranslator>();
        services.AddSingleton<ISpeechSynthesizer, BaiduSpeechSynthesizer>();

        // 平台服务
        services.AddSingleton<ScreenCaptureService>();
        services.AddSingleton<ClipboardService>();
        services.AddSingleton<WindowPlacementService>();
        services.AddSingleton<StartupService>();

        // ViewModels
        services.AddSingleton<MainViewModel>();

        return services.BuildServiceProvider();
    }
}
