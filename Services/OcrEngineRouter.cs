using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;

namespace OcrTranslator.Services;

/// <summary>
/// OCR 引擎路由器：按用户配置在「百度云端 OCR」与「Windows 原生离线 OCR」间动态分发。
/// 后续若按需接入 RapidOcrNet (PP-OCRv5/v6 ONNX)，只需新增实现并在此增加分支，主流程零改动。
/// </summary>
public sealed class OcrEngineRouter : IOcrEngine
{
    private readonly SettingsService _settings;
    private readonly BaiduOcrEngine _baidu;
    private readonly WindowsNativeOcrEngine _windows;

    public OcrEngineRouter(SettingsService settings, BaiduOcrEngine baidu, WindowsNativeOcrEngine windows)
    {
        _settings = settings;
        _baidu = baidu;
        _windows = windows;
    }

    public Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        string provider = _settings.OcrProvider;
        if (provider == "windows")
        {
            Logger.Info("OcrRouter", "使用 Windows 原生离线 OCR");
            return _windows.RecognizeAsync(imageBytes, mode, ct);
        }

        if (provider == "auto" && !_settings.HasOcrCredentials)
        {
            Logger.Info("OcrRouter", "未配置百度 OCR 密钥，自动降级为 Windows 原生离线 OCR");
            return _windows.RecognizeAsync(imageBytes, mode, ct);
        }

        return _baidu.RecognizeAsync(imageBytes, mode, ct);
    }
}
