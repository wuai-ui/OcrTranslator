using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// OpenAI 兼容接口翻译引擎：
/// - 填本地地址（如 Ollama http://127.0.0.1:11434/v1 + translategemma:4b / hy-mt / qwen3:4b）即享真·高质量离线翻译；
/// - 填云端地址（DeepSeek / 硅基流动 / OpenAI 等）即享大模型高质量翻译；
/// 零额外 NuGet 依赖，不增加便携安装包体积。
/// </summary>
public sealed class OpenAiCompatibleTranslator : ITranslator
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly SettingsService _settings;

    public OpenAiCompatibleTranslator(SettingsService settings, IHttpClientFactory httpFactory)
    {
        _settings = settings;
        _httpFactory = httpFactory;
    }

    public async Task<string> TranslateAsync(string text, string toLang, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return await SendChatTranslationAsync(
            _settings.OpenAiBaseUrl,
            _settings.OpenAiModel,
            _settings.OpenAiApiKey,
            text,
            toLang,
            ct);
    }

    /// <summary>供设置页「测试连接」验证 Base URL / 模型 / Key 是否可用。</summary>
    public Task<string> TestConnectionAsync(string baseUrl, string model, string apiKey, CancellationToken ct = default)
        => SendChatTranslationAsync(baseUrl, model, apiKey, "Hello", "zh", ct);

    private async Task<string> SendChatTranslationAsync(
        string baseUrl, string rawModel, string apiKey, string text, string toLang, CancellationToken ct)
    {
        string endpoint = LlmOutputCleaner.BuildChatCompletionsUrl(baseUrl);
        string model = (rawModel ?? "").Trim();
        if (string.IsNullOrWhiteSpace(model))
            throw new Exception("请先在控制中心填写模型名称（如 translategemma:4b / deepseek-chat）");

        string targetDesc = toLang == "zh" ? "简体中文" : "English";
        string systemPrompt =
            $"你是专业翻译引擎。请将用户输入准确、自然地翻译为{targetDesc}。" +
            "要求：只输出译文正文，不要解释、不要寒暄、不要加引号；保留原有换行、数字、代码标识符与专有名词结构。";

        var payload = new
        {
            model,
            temperature = 0.2,
            stream = false,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = text }
            }
        };

        string jsonBody = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        var client = _httpFactory.CreateClient("openai-trans");
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(req, ct);
        }
        catch (HttpRequestException ex)
        {
            string host = Uri.TryCreate(endpoint, UriKind.Absolute, out var u) ? $"{u.Host}:{u.Port}" : endpoint;
            bool isLocal = host.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                        || host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
            if (isLocal)
                throw new Exception($"无法连接本地模型服务 ({host})：请确认已启动 Ollama/LM Studio，或到「控制中心 → API 与密钥」将翻译引擎切回「百度翻译」", ex);
            throw new Exception($"无法连接到翻译接口 ({host})：{ex.Message}", ex);
        }

        using (response)
        {
            string respStr = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                string detail = ExtractErrorMessage(respStr);
                throw new Exception($"模型接口返回 HTTP {(int)response.StatusCode}: {detail}");
            }

            using var doc = JsonDocument.Parse(respStr);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var msg)
                    && msg.TryGetProperty("content", out var content))
                {
                    return LlmOutputCleaner.CleanTranslationOutput(content.GetString());
                }
            }

            throw new Exception("模型接口响应格式异常，未包含 choices[0].message.content");
        }
    }

    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "空响应";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m))
                    return m.GetString() ?? body;
                return err.ToString();
            }
        }
        catch { }
        return body.Length > 160 ? body[..160] + "…" : body;
    }
}
