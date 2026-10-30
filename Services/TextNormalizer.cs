using System.Text.RegularExpressions;

namespace OcrTranslator.Services;

/// <summary>
/// 翻译前的文本规范化：把代码标识符拆成自然语言词，避免翻译引擎把
/// snake_case / camelCase 当作不可翻译的代码 token 原样返回。
/// 例：rack_row → rack row；ScreenCaptureService → Screen Capture Service。
/// </summary>
public static class TextNormalizer
{
    private static readonly Regex SnakeCase = new(@"(?<=[A-Za-z0-9])_(?=[A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex CamelCase = new(@"(?<=[a-z0-9])(?=[A-Z])", RegexOptions.Compiled);

    public static string NormalizeForTranslation(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string result = SnakeCase.Replace(text, " ");
        result = CamelCase.Replace(result, " ");
        return result;
    }
}
