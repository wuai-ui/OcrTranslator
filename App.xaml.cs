using System;
using System.Net;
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
        Logger.Info("App", "BabelLens v6.24 应用启动");
        Logger.Info("App", $"日志目录: {Logger.GetLogDirectory()}");
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            Logger.Info("App", $"程序路径: {exePath} | 文件版本: {fvi.FileVersion}");
        }
        catch { }
        Logger.Info("App", "========================================");

        // 单实例：第二个实例启动时转发激活，唤出已有主窗口（Activated 在后台线程触发，必须派发到主窗口 UI 线程的 DispatcherQueue）
        try
        {
            Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().Activated += (s, e) =>
            {
                Logger.Info("App", "收到第二实例激活请求，唤出主窗口");
                MainWindowInstance?.DispatcherQueue.TryEnqueue(() => MainWindowInstance?.BringToFront());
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

        // 分服务命名 HttpClient（SocketsHttpHandler 启用 GZip/Brotli 解压、连接池轮换、HTTP/2 并发）+ 统一重试处理器
        services.AddTransient<RetryHandler>();
        static SocketsHttpHandler CreatePrimaryHandler() => new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            EnableMultipleHttp2Connections = true,
            MaxConnectionsPerServer = 8
        };

        void RegisterBaiduClient(string name, TimeSpan timeout)
        {
            services.AddHttpClient(name, c =>
            {
                c.Timeout = timeout;
                c.DefaultRequestVersion = HttpVersion.Version20;
                c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            })
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler)
            .AddHttpMessageHandler<RetryHandler>();
        }

        RegisterBaiduClient("baidu-token", TimeSpan.FromSeconds(10));
        RegisterBaiduClient("baidu-ocr", TimeSpan.FromSeconds(30));
        RegisterBaiduClient("baidu-trans", TimeSpan.FromSeconds(12));
        RegisterBaiduClient("baidu-tts", TimeSpan.FromSeconds(15));
        RegisterBaiduClient("openai-trans", TimeSpan.FromSeconds(60));
        // 谷歌免费翻译：实测 HTTP/1.1 极速稳定；GoogleFreeTranslator 内置主备双端点容错，不叠加 RetryHandler 避免超时被放大到 30 秒
        services.AddHttpClient("google-trans", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(8);
            c.DefaultRequestVersion = HttpVersion.Version11;
            c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectTimeout = TimeSpan.FromSeconds(4),
        });
        services.AddHttpClient("model-download", c =>
        {
            c.Timeout = TimeSpan.FromMinutes(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("BabelLens/6.24");
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
        services.AddHttpClient("github-update", c =>
        {
            c.Timeout = TimeSpan.FromSeconds(12);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("BabelLens/6.24");
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);

        // 基础设施
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<OfflineModelManager>();
        services.AddSingleton<HardwareAccelerationService>();
        services.AddSingleton<AppUpdateService>();

        // 引擎实现 + 动态路由（支持 PP-OCRv6 高精度本地离线 / 百度云端 / Windows 原生离线 / OpenAI 兼容翻译）
        services.AddSingleton<IBaiduTokenProvider, BaiduTokenProvider>();
        services.AddSingleton<BaiduOcrEngine>();
        services.AddSingleton<RapidOcrLocalEngine>();
        services.AddSingleton<OfflineTableOcrEngine>();
        services.AddSingleton<OpenAiVisionOcrEngine>();
        services.AddSingleton<WindowsNativeOcrEngine>();
        services.AddSingleton<IOcrEngine, OcrEngineRouter>();

        services.AddSingleton<GoogleFreeTranslator>();
        services.AddSingleton<BaiduTranslator>();
        services.AddSingleton<OpenAiCompatibleTranslator>();
        services.AddSingleton<ITranslator, TranslatorRouter>();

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
