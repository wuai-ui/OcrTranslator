using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;
using OcrTranslator.Platform.Win32;
using SkiaSharp;

namespace OcrTranslator.Services;

/// <summary>
/// 纯 C# 离线表格识别引擎（飞桨 SLANet-plus 7.4MB ONNX + RapidOcrLocalEngine 并行推理）：
/// - 首次使用时自动从 ModelScope 按需下载 slanet-plus.onnx（7.4MB，内置结构词表）；
/// - 表格结构推理（~105ms）与文字识别（~120ms）并行执行，总耗时 ~200ms；
/// - 输出标准 Markdown 表格或可直接 Ctrl+V 粘进 Excel 的 TSV 制表符。
/// </summary>
public sealed class OfflineTableOcrEngine : IOcrEngine, IDisposable
{
    private const string ModelUrl = "https://www.modelscope.cn/models/RapidAI/RapidTable/resolve/v2.0.0/slanet-plus.onnx";
    private const int TargetSize = 488;
    private const long MinValidBytes = 1_000_000;

    private static readonly string ModelPath = Path.Combine(
        OfflineModelManager.ModelsBaseDir, "table", "slanet-plus.onnx");

    private static readonly TimeSpan IdleUnloadDelay = TimeSpan.FromMinutes(2);

    private readonly IHttpClientFactory _httpFactory;
    private readonly RapidOcrLocalEngine _textOcr;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly Timer _idleTimer;

    private InferenceSession? _session;
    private List<string>? _vocab;
    private string _inputName = "x";
    private int _activeInferences;
    private bool _disposed;

    public event Action<string>? StatusChanged;

    public OfflineTableOcrEngine(IHttpClientFactory httpFactory, RapidOcrLocalEngine textOcr)
    {
        _httpFactory = httpFactory;
        _textOcr = textOcr;
        _idleTimer = new Timer(_ => UnloadIfIdle("闲置 2 分钟自动释放"), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void UnloadIfIdle(string reason = "后台闲置释放")
    {
        if (_disposed || _session == null || Volatile.Read(ref _activeInferences) > 0) return;
        if (!_initLock.Wait(0)) return;
        bool unloaded = false;
        try
        {
            if (_session != null && Volatile.Read(ref _activeInferences) == 0)
            {
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _session.Dispose();
                _session = null;
                _vocab = null;
                unloaded = true;
                Logger.Info("OfflineTable", $"已卸载 SLANet-plus 表格会话：{reason}");
            }
        }
        finally
        {
            _initLock.Release();
        }
        if (unloaded)
            NativeMethods.TrimProcessWorkingSet();
    }

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return "";

        bool asTsv = mode.Category == OcrCategory.OfflineTableTsv;

        // 1) 并行运行：SLANet-plus 表格结构识别 + PP-OCR 本地文字块识别
        var structTask = DetectTableStructureAsync(imageBytes, ct);
        var textTask = _textOcr.DetectBlocksAsync(imageBytes, ct);

        await Task.WhenAll(structTask, textTask);
        var (tokens, cellBoxes) = await structTask;
        var ocrBoxes = await textTask;

        return TableMarkdownBuilder.Build(tokens, cellBoxes, ocrBoxes, asTsv);
    }

    private async Task<(List<string> Tokens, List<TableMarkdownBuilder.RectF> CellBoxes)> DetectTableStructureAsync(
        byte[] imageBytes, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeInferences);
        _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            var (session, vocab, inputName) = await GetOrInitSessionAsync(ct);
            ct.ThrowIfCancellationRequested();

            return await Task.Run(() =>
            {
                using var bmp = SKBitmap.Decode(imageBytes);
                if (bmp == null) throw new Exception("无法解码表格截图");

                float scale = (float)TargetSize / Math.Max(bmp.Width, bmp.Height);
                int newW = Math.Max(1, (int)Math.Round(bmp.Width * scale));
                int newH = Math.Max(1, (int)Math.Round(bmp.Height * scale));

                using var resized = bmp.Resize(
                    new SKImageInfo(newW, newH, SKColorType.Bgra8888),
                    new SKSamplingOptions(SKFilterMode.Linear));

                var tensor = new DenseTensor<float>(new[] { 1, 3, TargetSize, TargetSize });
                float[] mean = [0.485f, 0.456f, 0.406f];
                float[] std = [0.229f, 0.224f, 0.225f];
                var pixels = resized.Pixels;

                for (int y = 0; y < newH; y++)
                {
                    int rowOff = y * newW;
                    for (int x = 0; x < newW; x++)
                    {
                        var c = pixels[rowOff + x];
                        tensor[0, 0, y, x] = (c.Blue / 255f - mean[0]) / std[0];
                        tensor[0, 1, y, x] = (c.Green / 255f - mean[1]) / std[1];
                        tensor[0, 2, y, x] = (c.Red / 255f - mean[2]) / std[2];
                    }
                }

                using var runOptions = new RunOptions();
                using var reg = ct.Register(() => { try { runOptions.Terminate = true; } catch { } });
                using var results = session.Run(
                    new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) },
                    session.OutputNames,
                    runOptions);

                var outList = results.ToList();
                var locTensor = outList[0].AsTensor<float>();    // [1, seq, 8]
                var structTensor = outList[1].AsTensor<float>(); // [1, seq, vocab]
                int seqLen = structTensor.Dimensions[1];
                int vocabSize = structTensor.Dimensions[2];

                var tokens = new List<string>();
                var cellBoxes = new List<TableMarkdownBuilder.RectF>();

                for (int t = 0; t < seqLen; t++)
                {
                    int bestIdx = 0;
                    float bestVal = float.NegativeInfinity;
                    for (int v = 0; v < vocabSize; v++)
                    {
                        float val = structTensor[0, t, v];
                        if (val > bestVal) { bestVal = val; bestIdx = v; }
                    }
                    if (bestIdx == 0) continue;           // sos
                    if (bestIdx == vocabSize - 1) break;  // eos

                    string tok = bestIdx < vocab.Count ? vocab[bestIdx] : "";
                    tokens.Add(tok);

                    if (tok == "<td></td>" || tok == "<td" || tok == "<td>")
                    {
                        float x1 = Math.Min(Math.Min(locTensor[0, t, 0], locTensor[0, t, 2]), Math.Min(locTensor[0, t, 4], locTensor[0, t, 6])) * TargetSize / scale;
                        float y1 = Math.Min(Math.Min(locTensor[0, t, 1], locTensor[0, t, 3]), Math.Min(locTensor[0, t, 5], locTensor[0, t, 7])) * TargetSize / scale;
                        float x2 = Math.Max(Math.Max(locTensor[0, t, 0], locTensor[0, t, 2]), Math.Max(locTensor[0, t, 4], locTensor[0, t, 6])) * TargetSize / scale;
                        float y2 = Math.Max(Math.Max(locTensor[0, t, 1], locTensor[0, t, 3]), Math.Max(locTensor[0, t, 5], locTensor[0, t, 7])) * TargetSize / scale;
                        cellBoxes.Add(new TableMarkdownBuilder.RectF(x1, y1, x2, y2));
                    }
                }

                return (tokens, cellBoxes);
            }, ct);
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeInferences) == 0 && !_disposed)
                _idleTimer.Change(IdleUnloadDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task<(InferenceSession Session, List<string> Vocab, string InputName)> GetOrInitSessionAsync(CancellationToken ct)
    {
        if (_session != null && _vocab != null)
            return (_session, _vocab, _inputName);

        await _initLock.WaitAsync(ct);
        try
        {
            if (_session != null && _vocab != null)
                return (_session, _vocab, _inputName);

            if (!File.Exists(ModelPath) || new FileInfo(ModelPath).Length < MinValidBytes)
                await DownloadModelAsync(ct);

            ct.ThrowIfCancellationRequested();
            StatusChanged?.Invoke("正在加载本地表格模型 (SLANet-plus)…");

            await Task.Run(() =>
            {
                using var opt = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
                    EnableMemoryPattern = false,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                var sess = new InferenceSession(ModelPath, opt);
                var rawChars = sess.ModelMetadata.CustomMetadataMap["character"]
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var vocab = new List<string>(rawChars.Length + 2) { "sos" };
                vocab.AddRange(rawChars);
                vocab.Add("eos");

                _session = sess;
                _vocab = vocab;
                _inputName = sess.InputNames[0];
            }, ct);

            Logger.Info("OfflineTable", $"SLANet-plus 初始化完成（词表={_vocab!.Count}）");
            return (_session!, _vocab!, _inputName);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task DownloadModelAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ModelPath)!);
        StatusChanged?.Invoke("首次下载离线表格模型 SLANet-plus (7.4 MB)…");
        string tmpPath = ModelPath + ".tmp";
        try
        {
            var client = _httpFactory.CreateClient("model-download");
            using var resp = await client.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await src.CopyToAsync(dst, ct);
            }
            if (new FileInfo(tmpPath).Length < MinValidBytes)
                throw new Exception("表格模型下载不完整，请重试");
            File.Move(tmpPath, ModelPath, overwrite: true);
            Logger.Info("OfflineTable", "SLANet-plus 下载完成");
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer.Dispose();
        _session?.Dispose();
        _session = null;
        _initLock.Dispose();
    }
}
