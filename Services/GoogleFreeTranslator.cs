using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// 谷歌免费翻译引擎（免 API Key，自动继承 Windows 系统代理）：
/// 采用双端点自动容错（优先 translate.google.com client=at POST，429/异常自动切 clients5 dict-chrome-ex），
/// 彻底规避共享代理下老版 client=gtx 频繁 429 限流问题。
/// </summary>
public sealed class GoogleFreeTranslator : ITranslator
{
    private readonly IHttpClientFactory _httpFactory;

    public GoogleFreeTranslator(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    public async Task<string> TranslateAsync(string text, string toLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        string tl = NormalizeTargetLang(toLang);
        string query = TextNormalizer.NormalizeForTranslation(text);
        string sl = DetermineSourceLang(query, tl);
        var client = _httpFactory.CreateClient("google-trans");

        var (result, detectedSrc) = await RequestWithFallbackAsync(client, query, sl, tl, ct);

        // 兜底保护：若 sl=auto 被谷歌判成与目标语言相同（原样返回未翻译），且原文仍含对向语言字符，强制指定源语言重译一次
        if (sl == "auto" && IsSameLanguage(detectedSrc, tl))
        {
            string? explicitSl = tl.StartsWith("zh", StringComparison.OrdinalIgnoreCase) && LanguageDetector.CountEnglish(query) > 0
                ? "en"
                : string.Equals(tl, "en", StringComparison.OrdinalIgnoreCase) && LanguageDetector.CountChinese(query) > 0
                    ? "zh-CN"
                    : null;
            if (explicitSl != null)
            {
                Logger.Info("GoogleTrans", $"检测到源语言({detectedSrc})与目标({tl})一致导致未翻译，自动以 sl={explicitSl} 重试");
                (result, _) = await RequestWithFallbackAsync(client, query, explicitSl, tl, ct);
            }
        }

        return result;
    }

    private static async Task<(string Text, string DetectedSrc)> RequestWithFallbackAsync(
        HttpClient client, string query, string sl, string tl, CancellationToken ct)
    {
        // 端点 1（主）：translate.google.com/translate_a/single (client=at&dj=1，POST 表单支持长文本，实测 ~220ms)
        Exception? lastError = null;
        try
        {
            string url1 = $"https://translate.google.com/translate_a/single?client=at&dt=t&dj=1&sl={sl}&tl={tl}";
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("q", query)
            });
            using var resp = await client.PostAsync(url1, content, ct);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                string parsed = ParseAtJsonWithSource(json, out string src);
                if (!string.IsNullOrEmpty(parsed)) return (parsed, src);
            }
            else
            {
                Logger.Warn("GoogleTrans", $"主端点返回 HTTP {(int)resp.StatusCode}，自动切换备用端点");
                lastError = new Exception($"HTTP {(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException ex)
        {
            Logger.Warn("GoogleTrans", "主端点请求超时，切换备用端点");
            lastError = new TimeoutException("连接 translate.google.com 超时（请检查代理规则是否把 OcrTranslator.exe 设为了 DIRECT 直连）", ex);
        }
        catch (Exception ex)
        {
            string root = GetRootMessage(ex);
            Logger.Warn("GoogleTrans", $"主端点异常，切换备用端点: {root}");
            lastError = new Exception(root, ex);
        }

        // 端点 2（备）：clients5.google.com/translate_a/t (dict-chrome-ex，共享代理下抗 429 极强)
        try
        {
            string url2 = $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl={sl}&tl={tl}";
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("q", query)
            });
            using var resp = await client.PostAsync(url2, content, ct);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                string parsed = ParseClients5JsonWithSource(json, out string src);
                if (!string.IsNullOrEmpty(parsed)) return (parsed, src);
            }
            else
            {
                lastError = new Exception($"HTTP {(int)resp.StatusCode}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException ex)
        {
            Logger.Warn("GoogleTrans", "备用端点请求超时");
            lastError = new TimeoutException("连接谷歌翻译超时（请检查代理规则是否把 OcrTranslator.exe 设为了 DIRECT 直连）", ex);
        }
        catch (Exception ex)
        {
            string root = GetRootMessage(ex);
            Logger.Warn("GoogleTrans", $"备用端点异常: {root}");
            lastError = new Exception(root, ex);
        }

        throw new Exception($"谷歌翻译失败：{lastError?.Message}");
    }

    private static string GetRootMessage(Exception ex)
    {
        var cur = ex;
        while (cur.InnerException != null) cur = cur.InnerException;
        return cur.Message;
    }

    public static string NormalizeTargetLang(string toLang)
        => string.Equals(toLang, "zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : toLang;

    /// <summary>
    /// 针对中英混排（如「API密钥\n添加 your Google...」）显式指定源语言，
    /// 避免 Google 在 sl=auto 时因开头含少量汉字把整段误判为 zh-CN 而原样跳过英文部分。
    /// 若包含日文假名或韩文谚文则仍交由 auto 自动识别。
    /// </summary>
    public static string DetermineSourceLang(string query, string tl)
    {
        if (string.IsNullOrWhiteSpace(query) || HasJapaneseOrKorean(query))
            return "auto";

        int cn = LanguageDetector.CountChinese(query);
        int en = LanguageDetector.CountEnglish(query);
        if (cn > 0 && en > 0)
        {
            if (tl.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "en";
            if (string.Equals(tl, "en", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
        }
        return "auto";
    }

    public static bool IsSameLanguage(string? detectedSrc, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(detectedSrc) || string.IsNullOrWhiteSpace(targetLang))
            return false;
        if (string.Equals(detectedSrc, targetLang, StringComparison.OrdinalIgnoreCase))
            return true;
        return detectedSrc.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            && targetLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasJapaneseOrKorean(string text)
    {
        foreach (char c in text)
        {
            if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0xAC00 && c <= 0xD7AF))
                return true;
        }
        return false;
    }

    /// <summary>解析 client=at&amp;dj=1 返回的 {"sentences":[{"trans":"..."}],"src":"..."} JSON。</summary>
    public static string ParseAtJson(string json) => ParseAtJsonWithSource(json, out _);

    public static string ParseAtJsonWithSource(string json, out string detectedSrc)
    {
        detectedSrc = "";
        if (string.IsNullOrWhiteSpace(json)) return "";
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("src", out var srcEl) && srcEl.ValueKind == JsonValueKind.String)
            detectedSrc = srcEl.GetString() ?? "";

        if (!doc.RootElement.TryGetProperty("sentences", out var sentences) || sentences.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (var item in sentences.EnumerateArray())
        {
            if (item.TryGetProperty("trans", out var t) && t.ValueKind == JsonValueKind.String)
                sb.Append(t.GetString());
        }
        return sb.ToString().Trim();
    }

    /// <summary>解析 clients5 dict-chrome-ex 返回的 [["translated", "srcLang"]] 或 ["translated"] JSON。</summary>
    public static string ParseClients5Json(string json) => ParseClients5JsonWithSource(json, out _);

    public static string ParseClients5JsonWithSource(string json, out string detectedSrc)
    {
        detectedSrc = "";
        if (string.IsNullOrWhiteSpace(json)) return "";
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return "";

        var first = doc.RootElement[0];
        if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0 && first[0].ValueKind == JsonValueKind.String)
        {
            if (first.GetArrayLength() > 1 && first[1].ValueKind == JsonValueKind.String)
                detectedSrc = first[1].GetString() ?? "";
            return first[0].GetString()?.Trim() ?? "";
        }
        if (first.ValueKind == JsonValueKind.String)
            return first.GetString()?.Trim() ?? "";
        return "";
    }
}
