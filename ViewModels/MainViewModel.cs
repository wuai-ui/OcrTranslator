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
/// 主窗口视图模型：承载可测试的翻译业务与 UI 状态。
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
        OriginalText = string.Empty;
        TranslatedText = string.Empty;
        OcrElapsed = string.Empty;
        TranslateElapsed = string.Empty;
        SpeakLabel = "朗读";
        _settings = settings;
    }

    /// <summary>OCR 原文（可编辑，TwoWay 绑定）。</summary>
    [ObservableProperty] public partial string OriginalText { get; set; }

    /// <summary>翻译译文（只读显示）。</summary>
    [ObservableProperty] public partial string TranslatedText { get; set; }

    /// <summary>翻译失败通知（错误消息走 View 层 InfoBar，不写入译文框）。</summary>
    public event Action<string>? TranslateFailed;

    /// <summary>OCR 耗时标签。</summary>
    [ObservableProperty] public partial string OcrElapsed { get; set; }

    /// <summary>翻译耗时标签。</summary>
    [ObservableProperty] public partial string TranslateElapsed { get; set; }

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

    /// <summary>翻译指定文本（供 OCR 自动翻译复用）。</summary>
    public async Task TranslateTextAsync(string text)
    {
        await TranslateCoreAsync(text);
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
    }

    private async Task TranslateCoreAsync(string text)
    {
        // 守卫只判空：占位符/错误信息不再写入文本框（走 InfoBar），
        // 真实内容（含括号开头）一律允许翻译
        if (string.IsNullOrWhiteSpace(text)) return;

        // 取消前一次尚未返回的翻译，避免旧结果晚到覆盖最新译文
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _translateCts, cts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }

        TranslatedText = "翻译中...";
        TranslateElapsed = string.Empty;
        try
        {
            string toLang = LanguageDetector.TranslateTarget(text);
            var sw = Stopwatch.StartNew();
            string trans = await _translator.TranslateAsync(text, toLang, cts.Token);
            sw.Stop();
            if (cts.IsCancellationRequested) return;
            TranslatedText = trans ?? string.Empty;
            TranslateElapsed = $"{sw.ElapsedMilliseconds} ms";
            if (string.IsNullOrEmpty(trans))
                TranslateFailed?.Invoke("无翻译结果");
        }
        catch (OperationCanceledException)
        {
            // 被新翻译请求取代或主动取消，不提示错误
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            TranslatedText = string.Empty;
            TranslateElapsed = string.Empty;
            TranslateFailed?.Invoke(ex.Message);
        }
    }
}
