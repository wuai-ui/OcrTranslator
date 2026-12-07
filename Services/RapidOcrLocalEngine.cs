using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;
using RapidOcrNet;
using SkiaSharp;

namespace OcrTranslator.Services;

/// <summary>
/// 本地高精度离线 OCR 引擎（RapidOcrNet 4.2 + 飞桨 PP-OCRv6 ONNX Runtime）：
/// - 纯 C# + SkiaSharp + ONNX Runtime，无 Python / 无 OpenCV 依赖；
/// - 单一多语言模型覆盖简体中文、繁体中文、英文、日文及 46 种拉丁语系；
/// - 支持按需从 ModelScope 自动下载模型、原生内核级 CancellationToken 实时取消；
/// - 输出坐标接入 OcrLayoutFormatter，保持同行抗漂移排版且中文无多余空格。
/// </summary>
public sealed class RapidOcrLocalEngine : IOcrEngine, IDisposable
{
    private readonly SettingsService _settings;
    private readonly OfflineModelManager _models;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private RapidOcr? _engine;
    private string? _loadedTier;
    private bool _disposed;

    /// <summary>模型自动下载/加载进度通知（供主界面内联状态条实时展示）。</summary>
    public event Action<string>? StatusChanged;

    public RapidOcrLocalEngine(SettingsService settings, OfflineModelManager models)
    {
        _settings = settings;
        _models = models;
    }

    public bool IsCurrentTierReady => _models.IsReady(_settings.OfflineOcrTier);

    /// <summary>卸载当前已加载的 ONNX Session（切换模型档位或删除模型后调用）。</summary>
    public void ResetSession()
    {
        _initLock.Wait();
        try
        {
            _engine?.Dispose();
            _engine = null;
            _loadedTier = null;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return "";

        var ocr = await GetOrInitEngineAsync(ct);
        ct.ThrowIfCancellationRequested();

        using var bitmap = SKBitmap.Decode(imageBytes);
        if (bitmap == null)
            throw new Exception("无法解码选区图片字节");

        // 官方强烈建议：PP-OCRv6 必须使用 RapidOcrOptions.PPOCRv6（短边自适应 736 + 无白边），
        // 屏幕截图文字几乎全部正向，关闭 180° 翻转分类器可提速 20%+ 且避免短行误翻转。
        var options = RapidOcrOptions.PPOCRv6 with
        {
            DoAngle = false,
            MostAngle = false,
        };

        StatusChanged?.Invoke($"本地 PP-OCRv6 ({_loadedTier}) 识别中…");
        OcrResult result = await ocr.DetectAsync(bitmap, options, progress: null, cancellationToken: ct);
        if (result == null || result.TextBlocks == null || result.TextBlocks.Length == 0)
            return "";

        var lines = new List<OcrLayoutFormatter.TextBoxLine>(result.TextBlocks.Length);
        foreach (var block in result.TextBlocks)
        {
            string text = block.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(text)) continue;

            var pts = block.BoxPoints;
            if (pts != null && pts.Length >= 4)
            {
                int minTop = pts.Min(p => p.Y);
                int maxBottom = pts.Max(p => p.Y);
                int minLeft = pts.Min(p => p.X);
                int height = Math.Max(1, maxBottom - minTop);
                lines.Add(new OcrLayoutFormatter.TextBoxLine(text, minTop, minLeft, height));
            }
            else
            {
                lines.Add(new OcrLayoutFormatter.TextBoxLine(text, 0, 0, 0));
            }
        }

        return OcrLayoutFormatter.Format(lines);
    }

    private async Task<RapidOcr> GetOrInitEngineAsync(CancellationToken ct)
    {
        string desiredTier = _settings.OfflineOcrTier;
        if (_engine != null && string.Equals(_loadedTier, desiredTier, StringComparison.OrdinalIgnoreCase))
            return _engine;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_engine != null && string.Equals(_loadedTier, desiredTier, StringComparison.OrdinalIgnoreCase))
                return _engine;

            // 若模型尚未下载，自动从 ModelScope 镜像拉取并通过 StatusChanged 实时回显进度
            OfflineModelManager.ModelPaths paths;
            if (!_models.IsReady(desiredTier))
            {
                var progress = new Progress<string>(msg => StatusChanged?.Invoke(msg));
                paths = await _models.EnsureDownloadedAsync(desiredTier, progress, ct);
            }
            else
            {
                paths = OfflineModelManager.ResolvePaths(desiredTier);
            }

            ct.ThrowIfCancellationRequested();
            StatusChanged?.Invoke($"正在加载本地 PP-OCRv6 ({desiredTier}) 推理引擎…");

            _engine?.Dispose();
            _engine = null;
            _loadedTier = null;

            bool isMedium = string.Equals(desiredTier, OfflineModelManager.TierMedium, StringComparison.OrdinalIgnoreCase);
            var preset = isMedium ? RapidOcrModelSet.PPOCRv6Medium : RapidOcrModelSet.PPOCRv6Small;
            var modelSet = preset with
            {
                DetModelPath = paths.DetPath,
                ClsModelPath = paths.ClsPath,
                RecModelPath = paths.RecPath,
                KeysPath = paths.DictPath,
            };

            var ocr = new RapidOcr();
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            using var sessionOptions = RapidOcr.GetDefaultSessionOptions(threads);
            await Task.Run(() => ocr.InitModels(modelSet, sessionOptions), ct);

            _engine = ocr;
            _loadedTier = desiredTier;
            Logger.Info("RapidOcr", $"PP-OCRv6 ({desiredTier}) 初始化完成，推理线程数={threads}");
            return _engine;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine?.Dispose();
        _engine = null;
        _initLock.Dispose();
    }
}
