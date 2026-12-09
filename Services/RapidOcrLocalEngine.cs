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
/// 本地高精度离线 OCR 引擎（RapidOcrNet 4.2 + 飞桨 PP-OCRv5 Mobile / PP-OCRv6 Small）：
/// - 默认主力 PP-OCRv5 Mobile（纯 CNN 架构，桌面 CPU 实测 ~114ms，中英混排/代码/标点精准）；
/// - 可选 PP-OCRv6 Small（单模型覆盖 50 种语言）；
/// - 原生内核级 CancellationToken 支持按 ESC 立即中止推理；
/// - 坐标接入 OcrLayoutFormatter 排版，保持同行抗漂移且中文无多余空格。
/// </summary>
public sealed class RapidOcrLocalEngine : IOcrEngine, IDisposable
{
    private readonly SettingsService _settings;
    private readonly OfflineModelManager _models;
    private readonly HardwareAccelerationService _hwAccel;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private RapidOcr? _engine;
    private string? _loadedTier;
    private string? _loadedAccelMode;
    private bool _usingGpu;
    private string _activeBackend = "CPU";
    private bool _disposed;

    public event Action<string>? StatusChanged;

    public RapidOcrLocalEngine(SettingsService settings, OfflineModelManager models, HardwareAccelerationService hwAccel)
    {
        _settings = settings;
        _models = models;
        _hwAccel = hwAccel;
    }

    public bool IsCurrentTierReady => _models.IsReady(_settings.OfflineOcrTier);
    public bool IsUsingGpu => _usingGpu;
    public string ActiveBackend => _activeBackend;

    public async Task WarmupIfReadyAsync(CancellationToken ct = default)
    {
        try
        {
            if (_settings.OcrProvider is not ("rapid" or "auto")) return;
            if (!IsCurrentTierReady) return;
            await GetOrInitEngineAsync(ct);
            Logger.Info("RapidOcr", $"后台本地离线引擎 ({_loadedTier}) 预热完成");
        }
        catch (Exception ex)
        {
            Logger.Warn("RapidOcr", $"后台本地引擎预热跳过: {ex.Message}");
        }
    }

    public void ResetSession()
    {
        _initLock.Wait();
        try
        {
            _engine?.Dispose();
            _engine = null;
            _loadedTier = null;
            _loadedAccelMode = null;
            _usingGpu = false;
            _activeBackend = "CPU";
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        var blocks = await DetectBlocksAsync(imageBytes, ct);
        if (blocks.Count == 0) return "";

        var lines = blocks.Select(b => new OcrLayoutFormatter.TextBoxLine(
            b.Text,
            (int)b.Box.Y1,
            (int)b.Box.X1,
            Math.Max(1, (int)b.Box.Height),
            Math.Max(0, (int)b.Box.Width))).ToList();
        return OcrLayoutFormatter.Format(lines);
    }

    /// <summary>返回每个识别文本块及其像素外接框（供通用排版与离线表格单元格对齐复用）。</summary>
    public async Task<IReadOnlyList<TableMarkdownBuilder.OcrTextBox>> DetectBlocksAsync(byte[] imageBytes, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return Array.Empty<TableMarkdownBuilder.OcrTextBox>();

        var ocr = await GetOrInitEngineAsync(ct);
        ct.ThrowIfCancellationRequested();

        using var bitmap = SKBitmap.Decode(imageBytes);
        if (bitmap == null)
            throw new Exception("无法解码选区图片字节");

        // 小图/窄选区自适应无振铃双线性放大 + 背景色边缘缓冲，避免 DBNet 在紧贴边缘或极窄长条上截断尾部/漏识别
        using var workBitmap = PreprocessForDetection(bitmap, out float scale, out int padX, out int padY);

        // GPU 推理使用单队列避免多行并行争抢设备锁；纯 CPU 保持原有 2..4 线程多行并行识别
        int recParallelism = _usingGpu ? 1 : Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        RapidOcrOptions options;
        if (_loadedTier is OfflineModelManager.TierV6Small or OfflineModelManager.TierV6Tiny or OfflineModelManager.TierV6Medium)
        {
            int longSide = Math.Max(workBitmap.Width, workBitmap.Height);
            bool isLargeDense = longSide > 1400;
            options = RapidOcrOptions.PPOCRv6 with
            {
                DoAngle = false,
                MostAngle = false,
                Padding = 0,
                LimitSideLen = isLargeDense ? 736 : 512,
                MaxSideLen = isLargeDense ? 2176 : 1280,
                RecMaxDegreeOfParallelism = recParallelism,
            };
        }
        else
        {
            // v4_det + v5_rec：放宽短单元格阈值、并行多行识别，小图/表格与窄长条均不压缩长边
            int preLong = Math.Max(workBitmap.Width, workBitmap.Height);
            int origMin = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height));
            int origMax = Math.Max(bitmap.Width, bitmap.Height);
            bool isNarrowOrSmall = scale > 1.0f || origMax >= origMin * 6;
            options = RapidOcrOptions.Default with
            {
                DoAngle = false,
                MostAngle = false,
                Padding = 0,
                ImgResize = isNarrowOrSmall ? Math.Clamp(preLong, 1024, 2176) : Math.Clamp(preLong, 1024, 1600),
                WidthHeightRatio = -1,
                BoxThresh = 0.22f,
                BoxScoreThresh = 0.30f,
                UnClipRatio = 1.65f,
                TextScore = 0.30f,
                RecMaxDegreeOfParallelism = recParallelism,
            };
        }

        StatusChanged?.Invoke($"本地 {OfflineModelManager.GetDisplayName(_loadedTier)} 识别中…");
        OcrResult result = await ocr.DetectAsync(workBitmap, options, progress: null, cancellationToken: ct);
        if (result == null || result.TextBlocks == null || result.TextBlocks.Length == 0)
            return Array.Empty<TableMarkdownBuilder.OcrTextBox>();

        var blocks = new List<TableMarkdownBuilder.OcrTextBox>(result.TextBlocks.Length);
        foreach (var block in result.TextBlocks)
        {
            string text = block.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(text)) continue;

            var pts = block.BoxPoints;
            if (pts != null && pts.Length >= 4)
            {
                // 将预处理坐标系映射回原图物理像素坐标，确保排版算法与离线表格对齐精确一致
                float x1 = Math.Clamp((pts.Min(p => p.X) - padX) / scale, 0, bitmap.Width);
                float y1 = Math.Clamp((pts.Min(p => p.Y) - padY) / scale, 0, bitmap.Height);
                float x2 = Math.Clamp((pts.Max(p => p.X) - padX) / scale, 0, bitmap.Width);
                float y2 = Math.Clamp((pts.Max(p => p.Y) - padY) / scale, 0, bitmap.Height);
                blocks.Add(new TableMarkdownBuilder.OcrTextBox(text, new TableMarkdownBuilder.RectF(x1, y1, x2, y2)));
            }
            else
            {
                blocks.Add(new TableMarkdownBuilder.OcrTextBox(text, new TableMarkdownBuilder.RectF(0, 0, 0, 0)));
            }
        }
        return blocks;
    }

    /// <summary>
    /// 检测前自适应预处理：
    /// 1. 窄小选区及 1280px 以内的常规桌面/表格截图按双线性无振铃放大（1.5x~2.0x），把 12px 小字提升至最佳识别高度；
    /// 2. 四边分别采样边缘中位背景色无缝延展 48px 缓冲（灰底表头上方延展灰色、白底正文下方延展白色、暗色模式延展深色），
    ///    消除边缘色差跳变导致的表头漏检（如左上角「序号」/「姓名」）与极端长条尾部截断。
    /// </summary>
    private static SKBitmap PreprocessForDetection(SKBitmap src, out float scale, out int padX, out int padY)
    {
        int minSide = Math.Min(src.Width, src.Height);
        int maxSide = Math.Max(src.Width, src.Height);
        float aspect = (float)maxSide / Math.Max(1, minSide);

        if (minSide < 64)
            scale = Math.Clamp(96f / Math.Max(1, minSide), 1.5f, 2.0f);
        else if (maxSide <= 1280 || (minSide < 120 && aspect >= 4f))
            scale = 1.5f;
        else
            scale = 1.0f;

        const float maxScaledLongSide = 2048f;
        if (maxSide * scale > maxScaledLongSide)
            scale = Math.Max(1.0f, maxScaledLongSide / maxSide);

        int sw = Math.Max(1, (int)Math.Round(src.Width * scale));
        int sh = Math.Max(1, (int)Math.Round(src.Height * scale));

        padX = 48;
        padY = 48;
        if (sw > sh * 10)
        {
            int targetH = Math.Min(224, Math.Max(sh + padY * 2, sw / 10));
            padY = Math.Max(padY, (targetH - sh) / 2);
        }
        else if (sh > sw * 10)
        {
            int targetW = Math.Min(224, Math.Max(sw + padX * 2, sh / 10));
            padX = Math.Max(padX, (targetW - sw) / 2);
        }

        int dw = sw + padX * 2;
        int dh = sh + padY * 2;
        var dst = new SKBitmap(dw, dh, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(dst);

        // 四边按行段无缝延展背景色：避免灰底表头左侧被白底截断出竖向色差缝（修复左上角「序号」掉「序」）
        var topBg = SampleHorizontalEdgeMedian(src, 0);
        var bottomBg = SampleHorizontalEdgeMedian(src, Math.Max(0, src.Height - 1));
        var leftBg = SampleVerticalEdgeMedian(src, 0);
        var rightBg = SampleVerticalEdgeMedian(src, Math.Max(0, src.Width - 1));

        canvas.Clear(bottomBg);
        using (var p = new SKPaint { Color = leftBg })
            canvas.DrawRect(0, padY, padX, sh, p);
        using (var p = new SKPaint { Color = rightBg })
            canvas.DrawRect(padX + sw, padY, padX, sh, p);
        // 若顶部 1~40px 为独立表头底色，将其延展至左右外缘，彻底消除表头首字左侧的色阶边界
        int headerBand = Math.Min(sh, (int)Math.Round(44 * scale));
        bool hasDistinctHeader = Math.Abs(topBg.Red - bottomBg.Red) + Math.Abs(topBg.Green - bottomBg.Green) + Math.Abs(topBg.Blue - bottomBg.Blue) >= 12;
        using (var p = new SKPaint { Color = topBg })
            canvas.DrawRect(0, 0, dw, padY + (hasDistinctHeader ? headerBand : Math.Min(sh, 4)), p);

        using var img = SKImage.FromBitmap(src);
        var sampling = scale > 1.0f
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)
            : SKSamplingOptions.Default;
        canvas.DrawImage(img, new SKRect(padX, padY, padX + sw, padY + sh), sampling);
        return dst;
    }

    private static SKColor SampleHorizontalEdgeMedian(SKBitmap src, int y)
    {
        int w = src.Width;
        var samples = new SKColor[7];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = src.GetPixel(Math.Clamp((int)((w - 1) * (i / 6.0)), 0, Math.Max(0, w - 1)), y);
        return PickLuminanceMedian(samples);
    }

    private static SKColor SampleVerticalEdgeMedian(SKBitmap src, int x)
    {
        int h = src.Height;
        var samples = new SKColor[7];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = src.GetPixel(x, Math.Clamp((int)((h - 1) * (i / 6.0)), 0, Math.Max(0, h - 1)));
        return PickLuminanceMedian(samples);
    }

    private static SKColor PickLuminanceMedian(SKColor[] samples)
    {
        Array.Sort(samples, (a, b) =>
            (a.Red * 299 + a.Green * 587 + a.Blue * 114).CompareTo(b.Red * 299 + b.Green * 587 + b.Blue * 114));
        var med = samples[samples.Length / 2];
        return new SKColor(med.Red, med.Green, med.Blue, 255);
    }

    private async Task<RapidOcr> GetOrInitEngineAsync(CancellationToken ct)
    {
        string desiredTier = OfflineModelManager.NormalizeTier(_settings.OfflineOcrTier);
        string desiredAccel = HardwareAccelerationService.NormalizeMode(_settings.OfflineAccelMode);
        if (_engine != null
            && string.Equals(_loadedTier, desiredTier, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_loadedAccelMode, desiredAccel, StringComparison.OrdinalIgnoreCase))
            return _engine;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_engine != null
                && string.Equals(_loadedTier, desiredTier, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_loadedAccelMode, desiredAccel, StringComparison.OrdinalIgnoreCase))
                return _engine;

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
            if (desiredAccel != HardwareAccelerationService.ModeCpu)
                await _hwAccel.RegisterReadyProvidersAsync(ct);

            ct.ThrowIfCancellationRequested();
            StatusChanged?.Invoke($"正在加载本地 {OfflineModelManager.GetDisplayName(desiredTier)} 引擎…");

            _engine?.Dispose();
            _engine = null;
            _loadedTier = null;
            _loadedAccelMode = null;
            _usingGpu = false;
            _activeBackend = "CPU";

            var basePreset = desiredTier switch
            {
                OfflineModelManager.TierV6Tiny => RapidOcrModelSet.PPOCRv6Tiny,
                OfflineModelManager.TierV6Small => RapidOcrModelSet.PPOCRv6Small,
                OfflineModelManager.TierV6Medium => RapidOcrModelSet.PPOCRv6Medium,
                _ => RapidOcrModelSet.PPOCRv5Latin,
            };

            var modelSet = basePreset with
            {
                DetModelPath = paths.DetPath,
                ClsModelPath = paths.ClsPath,
                RecModelPath = paths.RecPath,
                KeysPath = paths.DictPath,
            };

            // 配合 RecMaxDegreeOfParallelism=2..4 并行识别多行文本，单会话设 1~2 线程避免核间抢占（多单元格表格耗时降约 40%）
            int threads = Environment.ProcessorCount >= 8 ? 2 : 1;
            var ocr = new RapidOcr();
            bool usingGpu = false;
            string backend = "CPU";

            await Task.Run(() =>
            {
                using var sessionOptions = _hwAccel.CreateSessionOptions(desiredAccel, threads, out usingGpu, out backend);
                try
                {
                    ocr.InitModels(modelSet, sessionOptions);
                }
                catch (Exception ex) when (usingGpu)
                {
                    // GPU 会话算子或驱动不兼容时，立即无感回退到纯 CPU 重新初始化
                    Logger.Warn("RapidOcr", $"GPU({backend}) 加载 {desiredTier} 失败，自动回退 CPU: {ex.Message}");
                    ocr.Dispose();
                    ocr = new RapidOcr();
                    usingGpu = false;
                    backend = "CPU";
                    using var cpuOpt = RapidOcr.GetDefaultSessionOptions(threads);
                    ocr.InitModels(modelSet, cpuOpt);
                }
            }, ct);

            _engine = ocr;
            _loadedTier = desiredTier;
            _loadedAccelMode = desiredAccel;
            _usingGpu = usingGpu;
            _activeBackend = backend;
            Logger.Info("RapidOcr", $"本地引擎 {desiredTier} 初始化完成，后端={backend}，GPU={usingGpu}，CPU线程={threads}");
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
