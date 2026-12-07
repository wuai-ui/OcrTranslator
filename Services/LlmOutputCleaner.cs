using System;
using System.Text.RegularExpressions;

namespace OcrTranslator.Services;

/// <summary>
/// OpenAI 兼容接口的 URL 规范化与模型输出清洗（纯逻辑，便于单元测试）：
/// 1. 自动补全 /v1/chat/completions 或 /chat/completions；
/// 2. 剥离推理模型（如 Qwen3 / DeepSeek-R1）偶发输出的 &lt;think&gt;...&lt;/think&gt; 标签；
/// 3. 去除首尾多余空白。
/// </summary>
public static class LlmOutputCleaner
{
    private static readonly Regex ThinkBlockRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>把用户填写的 Base URL 规范化为完整的 chat/completions 端点。</summary>
    public static string BuildChatCompletionsUrl(string baseUrl)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("请先在控制中心配置 OpenAI 兼容接口的 Base URL");

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/chat/completions";

        return trimmed + "/v1/chat/completions";
    }

    /// <summary>清理推理标签与多余空行，保留纯译文内容。</summary>
    public static string CleanTranslationOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string cleaned = ThinkBlockRegex.Replace(raw, string.Empty);
        return cleaned.Trim();
    }
}
