using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// 翻译引擎路由器：按用户配置在「百度翻译」与「OpenAI 兼容接口（本地 Ollama / 云端大模型）」之间切换。
/// </summary>
public sealed class TranslatorRouter : ITranslator
{
    private readonly SettingsService _settings;
    private readonly BaiduTranslator _baidu;
    private readonly OpenAiCompatibleTranslator _openAi;

    public TranslatorRouter(SettingsService settings, BaiduTranslator baidu, OpenAiCompatibleTranslator openAi)
    {
        _settings = settings;
        _baidu = baidu;
        _openAi = openAi;
    }

    public Task<string> TranslateAsync(string text, string toLang, CancellationToken ct = default)
    {
        if (_settings.TranslateProvider == "openai")
            return _openAi.TranslateAsync(text, toLang, ct);

        return _baidu.TranslateAsync(text, toLang, ct);
    }
}
