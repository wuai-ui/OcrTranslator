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

    /// <summary>最近一次实际执行的引擎与模型说明（供主界面原文栏头实显，便于一眼核验模型切换是否生效）。</summary>
    public string LastExecutedLabel { get; private set; } = string.Empty;

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        // 专用模式优先直达对应引擎
        if (mode.Category is OcrCategory.OfflineTableMd or OcrCategory.OfflineTableTsv)
        {
            LastExecutedLabel = mode.Category == OcrCategory.OfflineTableTsv ? "离线表格 Excel" : "离线表格 MD";
            Logger.Info("OcrRouter", $"使用离线表格引擎 ({mode.DisplayName})");
            return await _table.RecognizeAsync(imageBytes, mode, ct);
        }

        if (mode.Category == OcrCategory.VisionMarkdown)
        {
            LastExecutedLabel = "视觉大模型";
            Logger.Info("OcrRouter", "使用视觉大模型 OCR (公式/复杂排版转 Markdown)");
            return await _vision.RecognizeAsync(imageBytes, mode, ct);
        }

        string provider = _settings.OcrProvider;
        string tierName = OfflineModelManager.GetDisplayName(_settings.OfflineOcrTier);

        if (provider == "rapid")
        {
            Logger.Info("OcrRouter", $"使用本地离线 OCR: tier={_settings.OfflineOcrTier} ({tierName})");
            string text = await _rapid.RecognizeAsync(imageBytes, mode, ct);
            LastExecutedLabel = _rapid.IsUsingGpu ? $"本地 {tierName} · GPU" : $"本地 {tierName}";
            return text;
        }

        if (provider == "windows")
        {
            LastExecutedLabel = "Windows 自带";
            Logger.Info("OcrRouter", "使用 Windows 原生离线 OCR");
            return await _windows.RecognizeAsync(imageBytes, mode, ct);
        }

        if (provider == "baidu")
        {
            return await RecognizeBaiduWithSpatialFusionAsync(imageBytes, mode, ct);
        }

        // auto 智能策略：
        if (mode.IsStructured && _settings.HasOcrCredentials)
        {
            LastExecutedLabel = $"百度 {mode.DisplayName}";
            Logger.Info("OcrRouter", $"结构化模式 ({mode.DisplayName})，走百度云端 OCR");
            return await _baidu.RecognizeAsync(imageBytes, mode, ct);
        }

        if (_rapid.IsCurrentTierReady)
        {
            Logger.Info("OcrRouter", $"自动模式：本地离线已就绪，使用 tier={_settings.OfflineOcrTier} ({tierName})");
            string text = await _rapid.RecognizeAsync(imageBytes, mode, ct);
            LastExecutedLabel = _rapid.IsUsingGpu ? $"本地 {tierName} · GPU" : $"本地 {tierName}";
            return text;
        }

        if (_settings.HasOcrCredentials)
            return await RecognizeBaiduWithSpatialFusionAsync(imageBytes, mode, ct);

        LastExecutedLabel = "Windows 自带";
        Logger.Info("OcrRouter", "自动模式：未配置百度密钥且未下载离线模型，降级为 Windows 原生离线 OCR");
        return await _windows.RecognizeAsync(imageBytes, mode, ct);
    }

    /// <summary>
    /// 在线精度 × 离线空间并行融合：
    /// 若调用百度无坐标基础接口（general_basic / accurate_basic / webimage / handwriting / numbers）且本地离线引擎已就绪，
    /// 并发执行百度云端识别与本地 2D 框检测（几乎零额外延迟），把百度高精度文本对齐回本地像素坐标后走统一同行排版。
    /// </summary>
    private async Task<string> RecognizeBaiduWithSpatialFusionAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct)
    {
        bool canFuse = _settings.BaiduUseOfflineLayout
            && !mode.IsStructured
            && mode.Category == OcrCategory.General
            && mode.ApiPath is "general_basic" or "accurate_basic" or "webimage" or "handwriting" or "numbers"
            && _rapid.IsCurrentTierReady;

        if (!canFuse)
        {
            LastExecutedLabel = $"百度 {mode.DisplayName}";
            return await _baidu.RecognizeAsync(imageBytes, mode, ct);
        }

        Logger.Info("OcrRouter", $"百度 {mode.ApiPath} 启动「在线精度 × 离线空间」并行融合排版");
        var baiduTask = _baidu.RecognizeDetailedAsync(imageBytes, mode, ct);
        var localTask = DetectLocalBoxesSafeAsync(imageBytes, ct);

        await Task.WhenAll(baiduTask, localTask);
        var baiduResult = await baiduTask;
        var localBoxes = await localTask;

        if (baiduResult.UnlocatedWords is { Count: > 0 } && localBoxes.Count > 0)
        {
            string? fused = HybridSpatialLayoutAligner.AlignAndFormat(baiduResult.UnlocatedWords, localBoxes);
            if (!string.IsNullOrEmpty(fused))
            {
                LastExecutedLabel = $"百度 {mode.DisplayName} + 离线排版";
                Logger.Info("OcrRouter", $"在线×离线空间融合成功：云端词={baiduResult.UnlocatedWords.Count}，本地框={localBoxes.Count}");
                return fused;
            }
        }

        LastExecutedLabel = $"百度 {mode.DisplayName}";
        return baiduResult.FormattedText;
    }

    private async Task<System.Collections.Generic.IReadOnlyList<TableMarkdownBuilder.OcrTextBox>> DetectLocalBoxesSafeAsync(byte[] imageBytes, CancellationToken ct)
    {
        try
        {
            return await _rapid.DetectBlocksAsync(imageBytes, ct);
        }
        catch (System.OperationCanceledException) { throw; }
        catch (System.Exception ex)
        {
            Logger.Warn("OcrRouter", $"离线空间坐标提取降级跳过（不影响百度识别）: {ex.Message}");
            return System.Array.Empty<TableMarkdownBuilder.OcrTextBox>();
        }
    }
}
