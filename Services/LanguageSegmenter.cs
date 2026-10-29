using System;
using System.Collections.Generic;

namespace OcrTranslator.Services;

/// <summary>
/// 中英混合文本分段：按语言切换点切段，标点/数字不参与切分。
/// 抽离自 BaiduTranslator，便于单元测试与复用。
/// </summary>
public static class LanguageSegmenter
{
    /// <summary>
    /// 将文本拆成（文本, 是否已是目标语言）的列表。
    /// 标点/数字跟随当前段、不独立成段，避免生成微型段落各发一次翻译请求。
    /// </summary>
    public static List<(string text, bool isTargetLang)> Split(string text, string toLang)
    {
        var result = new List<(string text, bool isTargetLang)>();
        if (string.IsNullOrEmpty(text)) return result;

        bool isChineseTarget = toLang == "zh";
        int segStart = 0;
        int currentType = 0; // 0=unknown(尚无语言锚点), 1=chinese, 2=english

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int charType;
            if (c >= 0x4e00 && c <= 0x9fa5) charType = 1;
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) charType = 2;
            else charType = 0;

            if (charType == 0) continue;                        // 标点/数字/空白：不切分
            if (currentType == 0) { currentType = charType; continue; } // 首个语言字符锚定当前段
            if (charType != currentType)                        // 语言切换：在此切段
            {
                string seg = text.Substring(segStart, i - segStart);
                if (!string.IsNullOrWhiteSpace(seg))
                    result.Add((seg, currentType == 1 == isChineseTarget));
                segStart = i;
                currentType = charType;
            }
        }

        if (segStart < text.Length)
        {
            string seg = text.Substring(segStart);
            if (!string.IsNullOrWhiteSpace(seg))
                result.Add((seg, currentType == 1 == isChineseTarget));
        }

        return result;
    }
}
