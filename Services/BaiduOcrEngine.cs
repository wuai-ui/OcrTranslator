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

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        // 大截图智能压缩为高质量 JPEG，在零精度损失下将上传载荷降低 60%~85%
        byte[] payloadBytes = OcrImageOptimizer.OptimizeForUpload(imageBytes);
        string base64Image = Convert.ToBase64String(payloadBytes);

        // 支持 Token 失效（110/111）自动刷新重试一次
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string token = await _tokens.GetOcrTokenAsync(ct);
            string url = $"https://aip.baidubce.com/rest/2.0/ocr/v1/{mode.ApiPath}?access_token={Uri.EscapeDataString(token)}";

            var parameters = new List<KeyValuePair<string, string>>
            {
                new("image", base64Image)
            };
            if (mode.Category == OcrCategory.IdCard)
                parameters.Add(new KeyValuePair<string, string>("id_card_side", "front"));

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
                if (attempt == 0 && (errCode == 110 || errCode == 111))
                {
                    Logger.Warn("BaiduOcr", $"Token 失效 (error_code={errCode})，刷新后自动重试");
                    _tokens.InvalidateOcrToken();
                    continue;
                }
                string errMsg = doc.RootElement.TryGetProperty("error_msg", out var err) ? err.GetString() ?? "未知错误" : $"错误码 {errCode}";
                throw new Exception($"百度API拒绝 ({errCode}): {errMsg}");
            }

            return ParseResult(doc.RootElement, mode);
        }

        throw new Exception("百度 OCR 鉴权重试失败");
    }

    private static string ParseResult(JsonElement root, OcrMode mode)
    {
        // 分支 1：结构化银行卡
        if (mode.Category == OcrCategory.BankCard)
        {
            if (root.TryGetProperty("result", out var res))
            {
                string bankName = res.TryGetProperty("bank_name", out var bn) ? bn.GetString() ?? "未知银行" : "未知银行";
                string cardNum = res.TryGetProperty("bank_card_number", out var cn) ? cn.GetString() ?? "未识别卡号" : "未识别卡号";
                return $"[银行卡信息]\n银行: {bankName}\n卡号: {cardNum}";
            }
            return "未提取到有效银行卡数据";
        }

        // 分支 2：结构化证件/票据（words_result 是 object → 键值对输出）
        if (!root.TryGetProperty("words_result", out var wordsResult))
            return "识别结果为空";

        if (wordsResult.ValueKind == JsonValueKind.Object)
        {
            var lines = new List<string>();
            foreach (var prop in wordsResult.EnumerateObject())
                if (prop.Value.TryGetProperty("words", out var wordsVal)) lines.Add($"{prop.Name}: {wordsVal.GetString()}");
            return lines.Any() ? string.Join("\n", lines) : "未提取到有效数据";
        }

        // 分支 3：长文/通用排版（words_result 是 array）
        var linesData = new List<OcrLayoutFormatter.TextBoxLine>();
        foreach (var item in wordsResult.EnumerateArray())
        {
            string words = item.TryGetProperty("words", out var w) ? w.GetString() ?? "" : "";
            if (item.TryGetProperty("location", out var loc))
                linesData.Add(new OcrLayoutFormatter.TextBoxLine(
                    words,
                    loc.GetProperty("top").GetInt32(),
                    loc.GetProperty("left").GetInt32(),
                    loc.GetProperty("height").GetInt32(),
                    loc.TryGetProperty("width", out var widthProp) ? widthProp.GetInt32() : 0));
            else
                linesData.Add(new OcrLayoutFormatter.TextBoxLine(words, 0, 0, 0, 0));
        }

        return OcrLayoutFormatter.Format(linesData);
    }
}
