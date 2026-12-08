using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;
using OcrTranslator.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace OcrTranslator.Services;

/// <summary>
/// Windows 系统原生离线 OCR 引擎（零额外依赖、零安装包体积增量）。
/// 优先使用已安装的简体中文语言包（兼顾中英混排），自动修复 Windows.Media.Ocr 汉字间插空格问题。
/// </summary>
public sealed class WindowsNativeOcrEngine : IOcrEngine
{
    private readonly object _initLock = new();
    private OcrEngine? _engine;
    private bool _initialized;

    private OcrEngine? GetOrCreateEngine()
    {
        if (_initialized) return _engine;
        lock (_initLock)
        {
            if (_initialized) return _engine;
            _initialized = true;

            try
            {
                // 优先选择简体中文语言包（对中英混排截图兼容最好）
                var langs = OcrEngine.AvailableRecognizerLanguages;
                var zhLang = langs.FirstOrDefault(l =>
                    l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)
                    || l.LanguageTag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase));

                if (zhLang != null)
                {
                    _engine = OcrEngine.TryCreateFromLanguage(zhLang);
                    Logger.Info("WinOcr", $"已初始化 Windows 原生离线 OCR（语言: {zhLang.LanguageTag}）");
                }

                if (_engine == null)
                {
                    _engine = OcrEngine.TryCreateFromUserProfileLanguages();
                    Logger.Info("WinOcr", $"已回退用户默认语言初始化 Windows 离线 OCR（可用={_engine != null}）");
                }

                if (_engine == null && langs.Count > 0)
                {
                    _engine = OcrEngine.TryCreateFromLanguage(langs[0]);
                    Logger.Info("WinOcr", $"已回退首个可用语言包: {langs[0].LanguageTag}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("WinOcr", "初始化 Windows 原生 OCR 失败", ex);
            }

            return _engine;
        }
    }

    public async Task<string> RecognizeAsync(byte[] imageBytes, OcrMode mode, CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return "";

        var engine = GetOrCreateEngine();
        if (engine == null)
            throw new Exception("系统未安装可用的 Windows OCR 语言包，请在 Windows「设置 → 时间和语言 → 语言」中安装中文或英文语言包，或切换为百度云端 OCR");

        ct.ThrowIfCancellationRequested();

        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(imageBytes);
            await writer.StoreAsync().AsTask(ct);
        }
        ras.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(ct);

        ct.ThrowIfCancellationRequested();
        var ocrResult = await engine.RecognizeAsync(softwareBitmap).AsTask(ct);
        if (ocrResult == null || ocrResult.Lines.Count == 0) return "";

        // 按行坐标交给 OcrLayoutFormatter 排版，并智能去除 Windows.Media.Ocr 在中文单字间插入的多余空格
        var lines = new List<OcrLayoutFormatter.TextBoxLine>(ocrResult.Lines.Count);
        foreach (var line in ocrResult.Lines)
        {
            string lineText = JoinWordsCleanly(line.Words);
            if (string.IsNullOrWhiteSpace(lineText)) continue;

            if (line.Words.Count > 0)
            {
                int minTop = (int)line.Words.Min(w => w.BoundingRect.Y);
                int minLeft = (int)line.Words.Min(w => w.BoundingRect.X);
                int maxRight = (int)line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                int maxH = Math.Max(1, (int)line.Words.Max(w => w.BoundingRect.Height));
                lines.Add(new OcrLayoutFormatter.TextBoxLine(lineText, minTop, minLeft, maxH, Math.Max(0, maxRight - minLeft)));
            }
            else
            {
                lines.Add(new OcrLayoutFormatter.TextBoxLine(lineText, 0, 0, 0, 0));
            }
        }

        return OcrLayoutFormatter.Format(lines);
    }

    private static string JoinWordsCleanly(IReadOnlyList<OcrWord> words)
    {
        if (words.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var word in words)
        {
            string t = word.Text;
            if (string.IsNullOrEmpty(t)) continue;
            if (sb.Length > 0 && NeedsSpace(sb[^1], t[0]))
                sb.Append(' ');
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static bool NeedsSpace(char prev, char next)
    {
        if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next)) return false;
        if (IsCjkOrFullWidth(prev) || IsCjkOrFullWidth(next)) return false;
        return true;
    }

    private static bool IsCjkOrFullWidth(char c)
        => (c >= 0x4E00 && c <= 0x9FFF)
        || (c >= 0x3000 && c <= 0x303F)
        || (c >= 0xFF00 && c <= 0xFFEF);
}
