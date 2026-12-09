using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OcrTranslator.Services;

/// <summary>
/// 本地离线 OCR 模型管理器（ModelScope 国内高速源按需下载 + 原子落盘）：
/// - v5-mobile（默认极速主力，约 20 MB，中英混排实测 ~114ms，精度与速度最佳平衡）
/// - v6-small（50 语多语言档，约 31 MB，实测 ~650ms，适合日/韩/欧洲多语混排）
/// 模型存放在 %LOCALAPPDATA%\GeekOCR_v4\models\，程序更新不会丢失。
/// </summary>
public sealed class OfflineModelManager
{
    public const string TierV5Mobile = "v5-mobile";
    public const string TierV5Server = "v5-server";
    public const string TierV6Tiny = "v6-tiny";
    public const string TierV6Small = "v6-small";
    public const string TierV6Medium = "v6-medium";

    private const string ModelScopeBase = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0";

    private readonly IHttpClientFactory _httpFactory;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);

    public OfflineModelManager(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    public static string ModelsBaseDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeekOCR_v4", "models");

    public sealed record ModelFileSpec(string FileName, string Url, long MinValidBytes);

    public sealed record ModelPaths(string DetPath, string ClsPath, string RecPath, string DictPath);

    /// <summary>规范化档位标识：兼容旧配置，支持 v5-mobile / v5-server / v6-tiny / v6-small / v6-medium。</summary>
    public static string NormalizeTier(string? tier)
    {
        if (string.Equals(tier, TierV5Server, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tier, "server", StringComparison.OrdinalIgnoreCase))
            return TierV5Server;

        if (string.Equals(tier, TierV6Tiny, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tier, "tiny", StringComparison.OrdinalIgnoreCase))
            return TierV6Tiny;

        if (string.Equals(tier, TierV6Small, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tier, "small", StringComparison.OrdinalIgnoreCase))
            return TierV6Small;

        if (string.Equals(tier, TierV6Medium, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tier, "medium", StringComparison.OrdinalIgnoreCase))
            return TierV6Medium;

        return TierV5Mobile;
    }

    public static string GetDisplayName(string? tier) => NormalizeTier(tier) switch
    {
        TierV5Server => "v4+v5 高精 Server",
        TierV6Tiny => "PP-OCRv6 超轻",
        TierV6Small => "PP-OCRv6 多语",
        TierV6Medium => "PP-OCRv6 顶配多语",
        _ => "v4+v5 融合离线",
    };

    public static string GetTierDirectory(string? tier) => NormalizeTier(tier) switch
    {
        TierV5Server => Path.Combine(ModelsBaseDir, "v5-server"),
        TierV6Tiny => Path.Combine(ModelsBaseDir, "v6-tiny"),
        TierV6Small => Path.Combine(ModelsBaseDir, "v6"),
        TierV6Medium => Path.Combine(ModelsBaseDir, "v6-medium"),
        _ => Path.Combine(ModelsBaseDir, "v5"),
    };

    /// <summary>获取指定档位所需的 4 个模型文件定义。</summary>
    public static IReadOnlyList<ModelFileSpec> GetFileSpecs(string? tier)
    {
        string norm = NormalizeTier(tier);
        if (norm == TierV5Server)
        {
            // 高精融合档（约 83 MB，建议独显 GPU 加速）：
            // 保留 v4_det_mobile 对 12-14px 表格与细小 UI 字体的紧框检测优势，搭配顶配 PP-OCRv5 Server 识别头显著提升复杂汉字、模糊小字与易混英数准确率。
            return new[]
            {
                new ModelFileSpec(
                    "ch_PP-OCRv4_det_mobile.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv4/det/ch_PP-OCRv4_det_mobile.onnx",
                    100_000),
                new ModelFileSpec(
                    "ch_PP-OCRv5_rec_server.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_server.onnx",
                    1_000_000),
                new ModelFileSpec(
                    "ppocrv5_dict.txt",
                    $"{ModelScopeBase}/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_server/ppocrv5_dict.txt",
                    10_000),
                new ModelFileSpec(
                    "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    100_000),
            };
        }

        if (norm == TierV6Medium)
        {
            // PP-OCRv6 顶配多语档（约 138 MB，50 语高精度，建议独显 GPU 加速）
            return new[]
            {
                new ModelFileSpec(
                    "PP-OCRv6_det_medium.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/det/PP-OCRv6_det_medium.onnx",
                    500_000),
                new ModelFileSpec(
                    "PP-OCRv6_rec_medium.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/rec/PP-OCRv6_rec_medium.onnx",
                    1_000_000),
                new ModelFileSpec(
                    "ppocrv6_medium_dict.txt",
                    $"{ModelScopeBase}/paddle/PP-OCRv6/rec/PP-OCRv6_rec_medium/ppocrv6_dict.txt",
                    10_000),
                new ModelFileSpec(
                    "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    100_000),
            };
        }

        if (norm == TierV6Tiny)
        {
            return new[]
            {
                new ModelFileSpec(
                    "PP-OCRv6_det_tiny.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/det/PP-OCRv6_det_tiny.onnx",
                    100_000),
                new ModelFileSpec(
                    "PP-OCRv6_rec_tiny.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/rec/PP-OCRv6_rec_tiny.onnx",
                    300_000),
                new ModelFileSpec(
                    "ppocrv6_tiny_dict.txt",
                    $"{ModelScopeBase}/paddle/PP-OCRv6/rec/PP-OCRv6_rec_tiny/ppocrv6_tiny_dict.txt",
                    10_000),
                new ModelFileSpec(
                    "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    100_000),
            };
        }

        if (norm == TierV6Small)
        {
            return new[]
            {
                new ModelFileSpec(
                    "PP-OCRv6_det_small.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx",
                    100_000),
                new ModelFileSpec(
                    "PP-OCRv6_rec_small.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx",
                    500_000),
                new ModelFileSpec(
                    "ppocrv6_small_dict.txt",
                    $"{ModelScopeBase}/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt",
                    10_000),
                new ModelFileSpec(
                    "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                    100_000),
            };
        }

        // 默认主力：PP-OCRv4 Det + PP-OCRv5 Rec 黄金组合（约 20.5 MB，纯 CNN，桌面 CPU 实测 ~60-260ms）：
        // 实测 v4_det_mobile 对 12-14px 网页表格/细小 UI 字符的框选紧贴度显著优于 v5_det_mobile（不会吞并表格线或漏检 2 字短单元格），
        // 搭配 v5_rec_mobile 兼顾中英日/标点/数字高精度与极速响应。
        return new[]
        {
            new ModelFileSpec(
                "ch_PP-OCRv4_det_mobile.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv4/det/ch_PP-OCRv4_det_mobile.onnx",
                100_000),
            new ModelFileSpec(
                "ch_PP-OCRv5_rec_mobile.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx",
                500_000),
            new ModelFileSpec(
                "ppocrv5_dict.txt",
                $"{ModelScopeBase}/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt",
                10_000),
            new ModelFileSpec(
                "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                $"{ModelScopeBase}/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                100_000),
        };
    }

    /// <summary>解析指定档位的本地模型路径（cls 优先复用程序随包副本）。</summary>
    public static ModelPaths ResolvePaths(string? tier)
    {
        string dir = GetTierDirectory(tier);
        var specs = GetFileSpecs(tier);
        string detPath = Path.Combine(dir, specs[0].FileName);
        string recPath = Path.Combine(dir, specs[1].FileName);
        string dictPath = Path.Combine(dir, specs[2].FileName);

        string bundledCls = Path.Combine(AppContext.BaseDirectory, "models", "v5", specs[3].FileName);
        string localCls = Path.Combine(dir, specs[3].FileName);
        string clsPath = File.Exists(bundledCls) ? bundledCls : localCls;

        return new ModelPaths(detPath, clsPath, recPath, dictPath);
    }

    public bool IsReady(string? tier)
    {
        var specs = GetFileSpecs(tier);
        var paths = ResolvePaths(tier);
        return IsValidFile(paths.DetPath, specs[0].MinValidBytes)
            && IsValidFile(paths.RecPath, specs[1].MinValidBytes)
            && IsValidFile(paths.DictPath, specs[2].MinValidBytes)
            && IsValidFile(paths.ClsPath, specs[3].MinValidBytes);
    }

    public string GetStatusText(string? tier)
    {
        string norm = NormalizeTier(tier);
        if (!IsReady(norm))
            return norm switch
            {
                TierV5Server => "未下载（约 83 MB · v4 紧框 + v5 Server 顶配识别 · 建议 GPU）",
                TierV6Tiny => "未下载（约 6 MB · 超轻极快）",
                TierV6Small => "未下载（约 31 MB · 50 语高精度）",
                TierV6Medium => "未下载（约 138 MB · 50 语顶配精度 · 建议 GPU）",
                _ => "未下载（约 20.5 MB · v4 检测 + v5 识别，表格/小字优化）",
            };

        var paths = ResolvePaths(norm);
        long total = 0;
        foreach (var p in new[] { paths.DetPath, paths.RecPath, paths.DictPath, paths.ClsPath }.Distinct())
        {
            if (File.Exists(p)) total += new FileInfo(p).Length;
        }
        string detail = norm switch
        {
            TierV5Server => "检测 ch_PP-OCRv4_det + 识别 ch_PP-OCRv5_rec_server",
            TierV6Tiny => "PP-OCRv6_det_tiny + rec_tiny",
            TierV6Small => "PP-OCRv6_det_small + rec_small",
            TierV6Medium => "PP-OCRv6_det_medium + rec_medium",
            _ => "检测 ch_PP-OCRv4_det + 识别 ch_PP-OCRv5_rec",
        };
        return $"已就绪（{total / (1024.0 * 1024.0):F1} MB · {detail}）";
    }

    public async Task<ModelPaths> EnsureDownloadedAsync(string? tier, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        string norm = NormalizeTier(tier);
        await _downloadLock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(GetTierDirectory(norm));
            var specs = GetFileSpecs(norm);
            var paths = ResolvePaths(norm);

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
                return ResolvePaths(norm);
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

            progress?.Report($"{GetDisplayName(norm)} 模型下载完成");
            return ResolvePaths(norm);
        }
        finally
        {
            _downloadLock.Release();
        }
    }

    public void DeleteModels(string? tier)
    {
        string norm = NormalizeTier(tier);
        string dir = GetTierDirectory(norm);
        var specs = GetFileSpecs(norm);
        foreach (var spec in specs.Take(3))
        {
            string p = Path.Combine(dir, spec.FileName);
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
