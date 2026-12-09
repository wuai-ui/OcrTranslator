using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OcrTranslator.Abstractions;
using OcrTranslator.Services;

namespace OcrTranslator.ViewModels;

/// <summary>
/// 主窗口视图模型：承载可测试的翻译业务与全部 UI 状态（耗时/字数/方向/内联加载进度）。
/// 平台互操作（截图/热键/剪贴板/TTS 播放）留在 View code-behind，
/// 通过更新本 VM 的属性驱动 UI（x:Bind 双向绑定）。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly ITranslator _translator;
    private readonly SettingsService _settings;
    private CancellationTokenSource? _translateCts;

    public MainViewModel(ITranslator translator, SettingsService settings)
    {
        _translator = translator;
        _settings = settings;
        OriginalText = string.Empty;
        TranslatedText = string.Empty;
        OcrElapsed = string.Empty;
        TranslateElapsed = string.Empty;
        TranslateDirection = string.Empty;
        OriginalStats = string.Empty;
        TranslatedStats = string.Empty;
        OcrStatusText = string.Empty;
        SpeakLabel = "朗读";
    }

    /// <summary>OCR 原文（可编辑，TwoWay 绑定）。</summary>
    [ObservableProperty] public partial string OriginalText { get; set; }

    /// <summary>翻译译文（可编辑，TwoWay 绑定）。</summary>
    [ObservableProperty] public partial string TranslatedText { get; set; }

    /// <summary>原文变化时自动更新字数统计。</summary>
    partial void OnOriginalTextChanged(string value)
        => OriginalStats = FormatStats(value);

    /// <summary>译文变化时自动更新字数统计。</summary>
    partial void OnTranslatedTextChanged(string value)
        => TranslatedStats = FormatStats(value);

    /// <summary>翻译失败通知（错误消息走 View 层 InfoBar，不写入译文框）。</summary>
    public event Action<string>? TranslateFailed;

    /// <summary>OCR 耗时徽章文本（如 "本地 v4+v5 融合 · 185 ms"）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOcrElapsed))]
    public partial string OcrElapsed { get; set; }

    public bool HasOcrElapsed => !string.IsNullOrEmpty(OcrElapsed);

    /// <summary>翻译耗时徽章文本（如 "240 ms"）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslateElapsed))]
    public partial string TranslateElapsed { get; set; }

    public bool HasTranslateElapsed => !string.IsNullOrEmpty(TranslateElapsed);

    /// <summary>翻译方向徽章（如 "EN → ZH"）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslateDirection))]
    public partial string TranslateDirection { get; set; }

    public bool HasTranslateDirection => !string.IsNullOrEmpty(TranslateDirection);

    /// <summary>原文字数统计。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOriginalStats))]
    public partial string OriginalStats { get; set; }

    public bool HasOriginalStats => !string.IsNullOrEmpty(OriginalStats);

    /// <summary>译文字数统计。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslatedStats))]
    public partial string TranslatedStats { get; set; }

    public bool HasTranslatedStats => !string.IsNullOrEmpty(TranslatedStats);

    /// <summary>是否正在执行 OCR 识别（驱动原文栏内联进度条与取消条）。</summary>
    [ObservableProperty] public partial bool IsRecognizing { get; set; }

    /// <summary>OCR 进行中的状态描述。</summary>
    [ObservableProperty] public partial string OcrStatusText { get; set; }

    /// <summary>是否正在翻译（驱动译文栏内联进度条，不再向译文框写入脏文字）。</summary>
    [ObservableProperty] public partial bool IsTranslating { get; set; }

    /// <summary>是否正在朗读。</summary>
    [ObservableProperty] public partial bool IsSpeaking { get; set; }

    /// <summary>朗读按钮文字（朗读 / 停止）。</summary>
    [ObservableProperty] public partial string SpeakLabel { get; set; }

    /// <summary>手动翻译（翻译按钮命令）。</summary>
    [RelayCommand]
    private async Task TranslateAsync()
    {
        await TranslateCoreAsync(OriginalText);
    }

    /// <summary>翻译指定文本（供 OCR 自动翻译复用，可选强制指定目标语言）。</summary>
    public async Task TranslateTextAsync(string text, string? overrideToLang = null)
    {
        await TranslateCoreAsync(text, overrideToLang);
    }

    /// <summary>反转当前翻译方向并重新翻译原文。</summary>
    public async Task ReverseAndRetranslateAsync()
    {
        if (string.IsNullOrWhiteSpace(OriginalText)) return;
        string nextLang = TranslateDirection == "EN → ZH" ? "en" : "zh";
        await TranslateCoreAsync(OriginalText, nextLang);
    }

    /// <summary>取消正在进行中的翻译任务。</summary>
    public void CancelTranslation()
    {
        var old = Interlocked.Exchange(ref _translateCts, null);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
        IsTranslating = false;
    }

    private async Task TranslateCoreAsync(string text, string? overrideToLang = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // 取消前一次尚未返回的翻译，避免旧结果晚到覆盖最新译文
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _translateCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }

        string toLang = string.IsNullOrWhiteSpace(overrideToLang)
            ? LanguageDetector.TranslateTarget(text)
            : overrideToLang;
        TranslateDirection = toLang == "zh" ? "EN → ZH" : "ZH → EN";
        TranslateElapsed = string.Empty;
        IsTranslating = true;

        try
        {
            var sw = Stopwatch.StartNew();
            string trans = await _translator.TranslateAsync(text, toLang, cts.Token);
            sw.Stop();
            if (cts.IsCancellationRequested) return;
            TranslatedText = trans ?? string.Empty;
            TranslateElapsed = $"{sw.ElapsedMilliseconds} ms";
            if (string.IsNullOrEmpty(trans))
                TranslateFailed?.Invoke("无翻译结果");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 仅在真正被新请求或用户主动取消时静默
        }
        catch (TaskCanceledException)
        {
            if (cts.IsCancellationRequested) return;
            TranslateElapsed = string.Empty;
            Logger.Warn("MainViewModel", "翻译请求超时");
            TranslateFailed?.Invoke("请求超时，请检查网络连接或代理分流规则");
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            TranslateElapsed = string.Empty;
            Logger.Warn("MainViewModel", $"翻译失败: {ex.Message}");
            TranslateFailed?.Invoke(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_translateCts, cts))
                IsTranslating = false;
        }
    }

    private static string FormatStats(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int chars = 0;
        int lines = 1;
        foreach (char c in text)
        {
            if (c == '\n') lines++;
            else if (!char.IsWhiteSpace(c)) chars++;
        }
        if (chars == 0) return string.Empty;
        return lines > 1 ? $"{chars} 字 · {lines} 行" : $"{chars} 字";
    }
}
