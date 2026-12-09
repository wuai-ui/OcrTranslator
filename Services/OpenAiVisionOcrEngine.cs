using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;

namespace OcrTranslator.Services;

/// <summary>
/// 视觉大模型 OCR 引擎（OpenAI 兼容 Vision API）：
/// 复用控制中心的 Base URL / API Key，用于数学公式（转 LaTeX）、复杂多栏论文、合并单元格表格、潦草手写转 Markdown。
/// 既可接云端多模态模型（如硅基流动 Qwen2.5-VL / Gemini / GPT），也可接本地 Ollama 视觉模型实现高阶离线识别。
/// </summary>
public sealed class OpenAiVisionOcrEngine : IOcrEngine
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly SettingsService _settings;

    public OpenAiVisionOcrEngine(SettingsService settings, IHttpClientFactory httpFactory)
    {
        _settings = settings;
        _httpFactory = httpFactory;
    }

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return "";

        string rawBaseUrl = string.IsNullOrWhiteSpace(_settings.OpenAiVisionBaseUrl)
            ? _settings.OpenAiBaseUrl
            : _settings.OpenAiVisionBaseUrl;
        string endpoint = LlmOutputCleaner.BuildChatCompletionsUrl(rawBaseUrl);
        string model = string.IsNullOrWhiteSpace(_settings.OpenAiVisionModel)
            ? _settings.OpenAiModel.Trim()
            : _settings.OpenAiVisionModel.Trim();

        if (string.IsNullOrWhiteSpace(model))
            throw new Exception("请先在「控制中心 → API 与密钥」填写视觉模型名称（如本地 Ollama 的 glm-ocr / paddleocr-vl 或云端 Qwen2.5-VL）");

        byte[] payloadBytes = OcrImageOptimizer.OptimizeForUpload(imageBytes);
        string mime = IsPng(payloadBytes) ? "image/png" : "image/jpeg";
        string dataUri = $"data:{mime};base64,{Convert.ToBase64String(payloadBytes)}";

        const string prompt =
            "请精确提取图片中的全部内容并输出为干净的 Markdown：" +
            "1) 数学公式使用标准 LaTeX（行内用 $...$，独立公式块用 $$...$$）；" +
            "2) 表格使用标准 Markdown 表格语法还原；" +
            "3) 多栏/代码/标题保留原有逻辑阅读顺序；" +
            "4) 只输出提取的正文内容，不要寒暄、不要解释、不要包裹多余说明。";

        var payload = new
        {
            model,
            temperature = 0.1,
            stream = false,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = dataUri } }
                    }
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        // 独立配置本地 Ollama（127.0.0.1 / localhost）时不附带云端翻译 API Key，避免本地服务拒绝或密钥外泄
        bool isLoopbackVision = !string.IsNullOrWhiteSpace(_settings.OpenAiVisionBaseUrl)
            && Uri.TryCreate(endpoint, UriKind.Absolute, out var epUri)
            && epUri.IsLoopback;
        string apiKey = isLoopbackVision ? "" : _settings.OpenAiApiKey;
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
            throw new Exception($"无法连接视觉模型接口 ({host})：请检查本地 Ollama 或云端 Base URL 配置（{ex.Message}）", ex);
        }

        using (response)
        {
            string respStr = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                string detail = respStr.Length > 180 ? respStr[..180] + "…" : respStr;
                throw new Exception($"视觉模型返回 HTTP {(int)response.StatusCode}: {detail}");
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

            throw new Exception("视觉模型响应格式异常，未包含识别内容");
        }
    }

    private static bool IsPng(byte[] bytes)
        => bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
}
