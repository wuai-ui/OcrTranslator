using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// 百度翻译引擎。
/// 保留 v3 的两项优化：
///   1. 智能语言方向：from=auto，按目标语言分段
///   2. 混合语言分段翻译：文本按中/英切段，只翻译非目标语言部分
/// 翻译密钥（AppId/SecretKey）实时从 SettingsService 读取，设置页修改后立即生效。
/// </summary>
public sealed class BaiduTranslator : ITranslator
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly SettingsService _settings;
    // 限制并发度为 2，防止中英混排多段瞬间并发触发百度 54003 QPS 限流
    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);

    public BaiduTranslator(SettingsService settings, IHttpClientFactory httpFactory)
    {
        _settings = settings;
        _httpFactory = httpFactory;
    }

    public async Task<string> TranslateAsync(string text, string toLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        // 混合语言分割翻译：将文本按中/英文分段，只翻译非目标语言的部分（受控并发，兼顾速度与 QPS 限制）
        var segments = LanguageSegmenter.Split(text, toLang);
        if (segments.Count > 1)
        {
            var tasks = segments.Select(seg => seg.isTargetLang
                ? Task.FromResult(seg.text)
                : TranslateThrottledAsync(seg.text, "auto", toLang, ct)).ToArray();
            var results = await Task.WhenAll(tasks);
            return string.Concat(results);
        }

        return await TranslateThrottledAsync(text, "auto", toLang, ct);
    }

    private async Task<string> TranslateThrottledAsync(string text, string fromLang, string toLang, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct);
        try
        {
            return await TranslateRawAsync(text, fromLang, toLang, ct);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<string> TranslateRawAsync(string text, string fromLang, string toLang, CancellationToken ct)
    {
        string appId = _settings.TransAppId;
        string secretKey = _settings.TransSecretKey;
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(secretKey))
            throw new Exception("请先在控制中心 (设置) 中配置 翻译 APP ID 和密钥");

        string query = TextNormalizer.NormalizeForTranslation(text);
        var client = _httpFactory.CreateClient("baidu-trans");

        // 百度翻译 QPS 限流（54003）通过 HTTP 200 + JSON error_code 返回，此处做指数退避重试
        int[] retryDelaysMs = [350, 800, 1500];
        for (int attempt = 0; ; attempt++)
        {
            string salt = Random.Shared.Next(32768, 65536).ToString();
            string signStr = appId + query + salt + secretKey;
            string sign = GetMd5Hash(signStr);

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["q"] = query,
                ["from"] = fromLang,
                ["to"] = toLang,
                ["appid"] = appId,
                ["salt"] = salt,
                ["sign"] = sign,
            });
            using var response = await client.PostAsync("https://fanyi-api.baidu.com/api/trans/vip/translate", content, ct);
            response.EnsureSuccessStatusCode();
            var jsonStr = await response.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(jsonStr);
            if (doc.RootElement.TryGetProperty("trans_result", out var transResult))
            {
                var dsts = transResult.EnumerateArray().Select(x => x.GetProperty("dst").GetString());
                return string.Join("\n", dsts);
            }

            if (doc.RootElement.TryGetProperty("error_code", out var errCodeEl))
            {
                string code = errCodeEl.ToString();
                if (code == "54003" && attempt < retryDelaysMs.Length)
                {
                    Logger.Warn("BaiduTrans", $"触发 QPS 限流 (54003)，{retryDelaysMs[attempt]}ms 后第 {attempt + 1} 次重试");
                    await Task.Delay(retryDelaysMs[attempt], ct);
                    continue;
                }
                string msg = doc.RootElement.TryGetProperty("error_msg", out var errorMsg) ? errorMsg.GetString() ?? code : code;
                throw new Exception($"翻译失败 ({code}): {msg}");
            }

            return "";
        }
    }

    private static string GetMd5Hash(string input)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
