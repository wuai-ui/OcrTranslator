using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;

namespace OcrTranslator.Services;

/// <summary>
/// 百度云 OCR 引擎。多模态解析：根据 OcrMode.Category 进入不同 JSON 解析分支。
/// 通用文本走「动态均值抗漂移排版算法」。算法从 v3 BaiduApi 原样搬迁。
/// </summary>
public sealed class BaiduOcrEngine : IOcrEngine
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly IBaiduTokenProvider _tokens;

    public BaiduOcrEngine(IBaiduTokenProvider tokens, IHttpClientFactory httpFactory)
    {
        _tokens = tokens;
        _httpFactory = httpFactory;
    }

    public sealed record BaiduRecognizeOutput(string FormattedText, IReadOnlyList<string>? UnlocatedWords);

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
        => (await RecognizeDetailedAsync(imageBytes, mode, ct)).FormattedText;

    /// <summary>执行百度 OCR 并返回结果；若命中无坐标基础接口（如 general_basic），同时返回原始词序列供离线空间融合排版。</summary>
    public async Task<BaiduRecognizeOutput> RecognizeDetailedAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        // 大截图智能压缩为高质量 JPEG，在零精度损失下将上传载荷降低 60%~85%
        byte[] payloadBytes = OcrImageOptimizer.OptimizeForUpload(imageBytes);
        string base64Image = Convert.ToBase64String(payloadBytes);

        // 支持 Token 失效（110/111）自动刷新重试，以及含位置接口日配额耗尽（17）自动回退对应无坐标基础接口
        string activeApiPath = mode.ApiPath;
        bool tokenRetried = false;
        bool quotaFallbackDone = false;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            string token = await _tokens.GetOcrTokenAsync(ct);
            string url = $"https://aip.baidubce.com/rest/2.0/ocr/v1/{activeApiPath}?access_token={Uri.EscapeDataString(token)}";

            var parameters = new List<KeyValuePair<string, string>>
            {
                new("image", base64Image)
            };
            if (mode.Category == OcrCategory.IdCard)
                parameters.Add(new KeyValuePair<string, string>("id_card_side", "front"));
            // 无坐标基础接口开启段落合并，减少长文/句子被强行逐行拆断
            if (activeApiPath is "general_basic" or "accurate_basic")
                parameters.Add(new KeyValuePair<string, string>("paragraph", "true"));

            using var content = new FormUrlEncodedContent(parameters);
            var client = _httpFactory.CreateClient("baidu-ocr");
            using var response = await client.PostAsync(url, content, ct);
            var jsonStr = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode && !jsonStr.TrimStart().StartsWith('{'))
                throw new Exception($"百度 OCR 服务返回异常 (HTTP {(int)response.StatusCode})");

            using var doc = JsonDocument.Parse(jsonStr);

            if (doc.RootElement.TryGetProperty("error_code", out var errCodeEl))
            {
                int errCode = errCodeEl.ValueKind == JsonValueKind.Number ? errCodeEl.GetInt32() : 0;
                if (!tokenRetried && (errCode == 110 || errCode == 111))
                {
                    tokenRetried = true;
                    Logger.Warn("BaiduOcr", $"Token 失效 (error_code={errCode})，刷新后自动重试");
                    _tokens.InvalidateOcrToken();
                    continue;
                }
                if (!quotaFallbackDone && errCode == 17 && activeApiPath is "general" or "accurate")
                {
                    quotaFallbackDone = true;
                    string fallback = activeApiPath == "accurate" ? "accurate_basic" : "general_basic";
                    Logger.Warn("BaiduOcr", $"含位置接口 {activeApiPath} 今日配额已满 (17)，自动回退 {fallback}");
                    activeApiPath = fallback;
                    continue;
                }
                string errMsg = doc.RootElement.TryGetProperty("error_msg", out var err) ? err.GetString() ?? "未知错误" : $"错误码 {errCode}";
                throw new Exception($"百度API拒绝 ({errCode}): {errMsg}");
            }

            return ParseResultDetailed(doc.RootElement, mode);
        }

        throw new Exception("百度 OCR 鉴权重试失败");
    }

    private static BaiduRecognizeOutput ParseResultDetailed(JsonElement root, OcrMode mode)
    {
        // 分支 1：结构化银行卡
        if (mode.Category == OcrCategory.BankCard)
        {
            if (root.TryGetProperty("result", out var res))
            {
                string bankName = res.TryGetProperty("bank_name", out var bn) ? bn.GetString() ?? "未知银行" : "未知银行";
                string cardNum = res.TryGetProperty("bank_card_number", out var cn) ? cn.GetString() ?? "未识别卡号" : "未识别卡号";
                return new BaiduRecognizeOutput($"[银行卡信息]\n银行: {bankName}\n卡号: {cardNum}", null);
            }
            return new BaiduRecognizeOutput("未提取到有效银行卡数据", null);
        }

        // 分支 2：结构化证件/票据（words_result 是 object → 键值对输出）
        if (!root.TryGetProperty("words_result", out var wordsResult))
            return new BaiduRecognizeOutput("识别结果为空", null);

        if (wordsResult.ValueKind == JsonValueKind.Object)
        {
            var lines = new List<string>();
            foreach (var prop in wordsResult.EnumerateObject())
                if (prop.Value.TryGetProperty("words", out var wordsVal)) lines.Add($"{prop.Name}: {wordsVal.GetString()}");
            return new BaiduRecognizeOutput(lines.Any() ? string.Join("\n", lines) : "未提取到有效数据", null);
        }

        // 分支 3：长文/通用排版（words_result 是 array）
        var linesData = new List<OcrLayoutFormatter.TextBoxLine>();
        bool hasLocation = false;
        foreach (var item in wordsResult.EnumerateArray())
        {
            string words = item.TryGetProperty("words", out var w) ? w.GetString() ?? "" : "";
            if (item.TryGetProperty("location", out var loc))
            {
                hasLocation = true;
                linesData.Add(new OcrLayoutFormatter.TextBoxLine(
                    words,
                    loc.GetProperty("top").GetInt32(),
                    loc.GetProperty("left").GetInt32(),
                    loc.GetProperty("height").GetInt32(),
                    loc.TryGetProperty("width", out var widthProp) ? widthProp.GetInt32() : 0));
            }
            else
            {
                linesData.Add(new OcrLayoutFormatter.TextBoxLine(words, 0, 0, 0, 0));
            }
        }

        if (hasLocation)
            return new BaiduRecognizeOutput(OcrLayoutFormatter.Format(linesData), null);

        var rawWords = linesData.Select(x => x.Text).ToList();

        // 无坐标基础接口若返回了 paragraphs_result，则按百度段落归并作为兜底文本
        if (root.TryGetProperty("paragraphs_result", out var paragraphs) && paragraphs.ValueKind == JsonValueKind.Array)
        {
            string merged = MergeParagraphs(linesData, paragraphs);
            if (!string.IsNullOrEmpty(merged)) return new BaiduRecognizeOutput(merged, rawWords);
        }

        return new BaiduRecognizeOutput(OcrLayoutFormatter.Format(linesData), rawWords);
    }

    private static string MergeParagraphs(List<OcrLayoutFormatter.TextBoxLine> lines, JsonElement paragraphs)
    {
        var paraTexts = new List<string>();
        foreach (var p in paragraphs.EnumerateArray())
        {
            if (!p.TryGetProperty("words_result_idx", out var idxArr) || idxArr.ValueKind != JsonValueKind.Array)
                continue;
            var sb = new System.Text.StringBuilder();
            foreach (var idxEl in idxArr.EnumerateArray())
            {
                if (idxEl.ValueKind != JsonValueKind.Number) continue;
                int idx = idxEl.GetInt32();
                if (idx < 0 || idx >= lines.Count) continue;
                string seg = lines[idx].Text;
                if (string.IsNullOrEmpty(seg)) continue;
                if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(seg[0]))
                {
                    bool bothCjk = sb[^1] >= 0x4E00 && sb[^1] <= 0x9FFF && seg[0] >= 0x4E00 && seg[0] <= 0x9FFF;
                    if (!bothCjk) sb.Append(' ');
                }
                sb.Append(seg);
            }
            if (sb.Length > 0) paraTexts.Add(sb.ToString());
        }
        return string.Join("\n", paraTexts);
    }
}
