using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// 翻译引擎路由器：支持「谷歌免费翻译（免 Key/需代理）」「百度翻译」「OpenAI 兼容 / 本地 Ollama」。
/// </summary>
public sealed class TranslatorRouter : ITranslator
{
    private readonly SettingsService _settings;
    private readonly GoogleFreeTranslator _google;
    private readonly BaiduTranslator _baidu;
    private readonly OpenAiCompatibleTranslator _openAi;

    public TranslatorRouter(
        SettingsService settings,
        GoogleFreeTranslator google,
        BaiduTranslator baidu,
        OpenAiCompatibleTranslator openAi)
    {
        _settings = settings;
        _google = google;
        _baidu = baidu;
        _openAi = openAi;
    }

    public Task<string> TranslateAsync(string text, string toLang, CancellationToken ct = default)
    {
        return _settings.TranslateProvider switch
        {
            "google" => _google.TranslateAsync(text, toLang, ct),
            "openai" => _openAi.TranslateAsync(text, toLang, ct),
            _ => _baidu.TranslateAsync(text, toLang, ct),
        };
    }
}
