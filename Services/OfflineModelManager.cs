using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OcrTranslator.Services;

/// <summary>
/// 本地离线 OCR 模型（飞桨 PP-OCRv6 ONNX）管理器：
/// 负责模型路径解析、就绪检查、ModelScope 国内高速源按需下载（原子落盘防损坏）与清理。
/// 模型存放在 %LOCALAPPDATA%\GeekOCR_v4\models\v6\，程序更新不会丢失已下载模型。
/// </summary>
public sealed class OfflineModelManager
{
    public const string TierSmall = "small";
    public const string TierMedium = "medium";

    private const string ModelScopeBase = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0";

    private readonly IHttpClientFactory _httpFactory;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);

    public OfflineModelManager(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    public static string ModelsRootDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeekOCR_v4", "models", "v6");

    public sealed record ModelFileSpec(string FileName, string Url, long MinValidBytes);

    public sealed record ModelPaths(string DetPath, string ClsPath, string RecPath, string DictPath);

    /// <summary>获取指定档位（small / medium）所需的 4 个模型文件定义。</summary>
    public static IReadOnlyList<ModelFileSpec> GetFileSpecs(string tier)
    {
        bool isMedium = string.Equals(tier, TierMedium, StringComparison.OrdinalIgnoreCase);
        string size = isMedium ? "medium" : "small";

        return new[]
        {
            new ModelFileSpec(
                $"PP-OCRv6_det_{size}.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv6/det/PP-OCRv6_det_{size}.onnx",
                100_000),
            new ModelFileSpec(
                $"PP-OCRv6_rec_{size}.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv6/rec/PP-OCRv6_rec_{size}.onnx",
                500_000),
            new ModelFileSpec(
                $"ppocrv6_{size}_dict.txt",
                $"{ModelScopeBase}/paddle/PP-OCRv6/rec/PP-OCRv6_rec_{size}/ppocrv6_dict.txt",
                10_000),
            new ModelFileSpec(
                "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                100_000),
        };
    }

    /// <summary>解析指定档位的本地模型路径（cls 优先复用程序自带副本）。</summary>
    public static ModelPaths ResolvePaths(string tier)
    {
        var specs = GetFileSpecs(tier);
        string detPath = Path.Combine(ModelsRootDir, specs[0].FileName);
        string recPath = Path.Combine(ModelsRootDir, specs[1].FileName);
        string dictPath = Path.Combine(ModelsRootDir, specs[2].FileName);

        // 方向分类器优先复用 RapidOcrNet 随包拷贝的 models/v5 副本，避免重复下载
        string bundledCls = Path.Combine(AppContext.BaseDirectory, "models", "v5", specs[3].FileName);
        string localCls = Path.Combine(ModelsRootDir, specs[3].FileName);
        string clsPath = File.Exists(bundledCls) ? bundledCls : localCls;

        return new ModelPaths(detPath, clsPath, recPath, dictPath);
    }

    /// <summary>检查指定档位模型是否已全部就绪。</summary>
    public bool IsReady(string tier)
    {
        var specs = GetFileSpecs(tier);
        var paths = ResolvePaths(tier);
        return IsValidFile(paths.DetPath, specs[0].MinValidBytes)
            && IsValidFile(paths.RecPath, specs[1].MinValidBytes)
            && IsValidFile(paths.DictPath, specs[2].MinValidBytes)
            && IsValidFile(paths.ClsPath, specs[3].MinValidBytes);
    }

    /// <summary>获取状态展示文本（如 "已就绪 (31.4 MB)" 或 "未下载"）。</summary>
    public string GetStatusText(string tier)
    {
        if (!IsReady(tier))
            return tier == TierMedium ? "未下载（约 138 MB）" : "未下载（约 31 MB）";

        var paths = ResolvePaths(tier);
        long total = 0;
        foreach (var p in new[] { paths.DetPath, paths.RecPath, paths.DictPath, paths.ClsPath }.Distinct())
        {
            if (File.Exists(p)) total += new FileInfo(p).Length;
        }
        return $"已就绪（{total / (1024.0 * 1024.0):F1} MB）";
    }

    /// <summary>下载缺失的模型文件（支持进度播报、取消、原子写入防残缺）。</summary>
    public async Task<ModelPaths> EnsureDownloadedAsync(string tier, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        await _downloadLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(ModelsRootDir);
            var specs = GetFileSpecs(tier);
            var paths = ResolvePaths(tier);

            var targets = new (ModelFileSpec Spec, string DestPath)[]
            {
                (specs[0], paths.DetPath),
                (specs[1], paths.RecPath),
                (specs[2], paths.DictPath),
                (specs[3], paths.ClsPath),
            };

            var missing = targets.Where(t => !IsValidFile(t.DestPath, t.Spec.MinValidBytes)).ToList();
            if (missing.Count == 0)
            {
                progress?.Report("离线模型已就绪");
                return ResolvePaths(tier);
            }

            var client = _httpFactory.CreateClient("model-download");
            for (int idx = 0; idx < missing.Count; idx++)
            {
                var (spec, destPath) = missing[idx];
                string stepPrefix = $"下载离线模型 ({idx + 1}/{missing.Count}): {spec.FileName}";
                progress?.Report($"{stepPrefix}…");
                Logger.Info("OfflineModel", $"开始下载 {spec.Url} -> {destPath}");

                string tmpPath = destPath + ".tmp";
                try
                {
                    using var response = await client.GetAsync(spec.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();

                    long? totalBytes = response.Content.Headers.ContentLength;
                    await using var src = await response.Content.ReadAsStreamAsync(ct);
                    await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buf = new byte[81920];
                        long downloaded = 0;
                        long lastReportTick = 0;
                        int read;
                        while ((read = await src.ReadAsync(buf, ct)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, read), ct);
                            downloaded += read;

                            long now = Environment.TickCount64;
                            if (now - lastReportTick >= 150)
                            {
                                lastReportTick = now;
                                if (totalBytes is > 0)
                                {
                                    int pct = (int)Math.Min(100, downloaded * 100 / totalBytes.Value);
                                    progress?.Report($"{stepPrefix} ({pct}%)");
                                }
                                else
                                {
                                    progress?.Report($"{stepPrefix} ({downloaded / (1024.0 * 1024.0):F1} MB)");
                                }
                            }
                        }
                    }

                    if (!IsValidFile(tmpPath, spec.MinValidBytes))
                        throw new Exception($"下载的文件体积异常，可能不完整：{spec.FileName}");

                    File.Move(tmpPath, destPath, overwrite: true);
                    Logger.Info("OfflineModel", $"下载完成: {spec.FileName} ({new FileInfo(destPath).Length / 1024} KB)");
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }

            progress?.Report("PP-OCRv6 离线模型下载完成");
            return ResolvePaths(tier);
        }
        finally
        {
            _downloadLock.Release();
        }
    }

    /// <summary>删除指定档位的本地模型文件以释放磁盘空间。</summary>
    public void DeleteModels(string tier)
    {
        var specs = GetFileSpecs(tier);
        foreach (var spec in specs.Take(3)) // 保留通用 cls（只有 ~1MB）
        {
            string p = Path.Combine(ModelsRootDir, spec.FileName);
            try { if (File.Exists(p)) File.Delete(p); }
            catch (Exception ex) { Logger.Warn("OfflineModel", $"删除模型失败 {spec.FileName}: {ex.Message}"); }
        }
    }

    private static bool IsValidFile(string path, long minBytes)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        return new FileInfo(path).Length >= minBytes;
    }
}
