using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;

namespace OcrTranslator.Services;

/// <summary>
/// OCR 引擎路由器：支持 4 种策略在「本地 PP-OCRv6」「百度云端 OCR」「Windows 原生离线」间智能分发。
/// </summary>
public sealed class OcrEngineRouter : IOcrEngine
{
    private readonly SettingsService _settings;
    private readonly BaiduOcrEngine _baidu;
    private readonly RapidOcrLocalEngine _rapid;
    private readonly OfflineTableOcrEngine _table;
    private readonly OpenAiVisionOcrEngine _vision;
    private readonly WindowsNativeOcrEngine _windows;

    public OcrEngineRouter(
        SettingsService settings,
        BaiduOcrEngine baidu,
        RapidOcrLocalEngine rapid,
        OfflineTableOcrEngine table,
        OpenAiVisionOcrEngine vision,
        WindowsNativeOcrEngine windows)
    {
        _settings = settings;
        _baidu = baidu;
        _rapid = rapid;
        _table = table;
        _vision = vision;
        _windows = windows;
    }

    public Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        // 专用模式优先直达对应引擎
        if (mode.Category is OcrCategory.OfflineTableMd or OcrCategory.OfflineTableTsv)
        {
            Logger.Info("OcrRouter", $"使用离线表格引擎 ({mode.DisplayName})");
            return _table.RecognizeAsync(imageBytes, mode, ct);
        }

        if (mode.Category == OcrCategory.VisionMarkdown)
        {
            Logger.Info("OcrRouter", "使用视觉大模型 OCR (公式/复杂排版转 Markdown)");
            return _vision.RecognizeAsync(imageBytes, mode, ct);
        }

        string provider = _settings.OcrProvider;

        if (provider == "rapid")
        {
            Logger.Info("OcrRouter", "使用本地高精度离线 OCR (PP-OCRv6)");
            return _rapid.RecognizeAsync(imageBytes, mode, ct);
        }

        if (provider == "windows")
        {
            Logger.Info("OcrRouter", "使用 Windows 原生离线 OCR");
            return _windows.RecognizeAsync(imageBytes, mode, ct);
        }

        if (provider == "baidu")
        {
            return _baidu.RecognizeAsync(imageBytes, mode, ct);
        }

        // auto 智能策略：
        // 1) 证件/银行卡/发票等结构化模式且配置了百度密钥 → 走百度云端提取字段；
        // 2) 通用文本且已下载 PP-OCRv6 → 优先本地毫秒级高精度离线识别（零费用、更低延迟）；
        // 3) 否则有百度密钥走百度，无密钥兜底 Windows 原生离线 OCR。
        if (mode.IsStructured && _settings.HasOcrCredentials)
        {
            Logger.Info("OcrRouter", $"结构化模式 ({mode.DisplayName})，走百度云端 OCR");
            return _baidu.RecognizeAsync(imageBytes, mode, ct);
        }

        if (_rapid.IsCurrentTierReady)
        {
            Logger.Info("OcrRouter", "自动模式：检测到本地 PP-OCRv6 已就绪，优先本地离线识别");
            return _rapid.RecognizeAsync(imageBytes, mode, ct);
        }

        if (_settings.HasOcrCredentials)
            return _baidu.RecognizeAsync(imageBytes, mode, ct);

        Logger.Info("OcrRouter", "自动模式：未配置百度密钥且未下载 PP-OCRv6，降级为 Windows 原生离线 OCR");
        return _windows.RecognizeAsync(imageBytes, mode, ct);
    }
}
