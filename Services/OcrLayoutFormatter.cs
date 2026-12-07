using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OcrTranslator.Services;

/// <summary>
/// OCR 文本行排版重组器：
/// 1. 动态均值抗漂移算法：按行平均高度的 60% 判定同一视觉行并按左坐标排序；
/// 2. 智能行内拼接：中文与中文相邻不插入多余空格，英文/数字之间保留空格。
/// </summary>
public static class OcrLayoutFormatter
{
    public readonly record struct TextBoxLine(string Text, int Top, int Left, int Height);

    public static string Format(IReadOnlyList<TextBoxLine> lines)
    {
        if (lines == null || lines.Count == 0) return "";

        if (lines.All(x => x.Height <= 0))
            return string.Join("\n", lines.Select(x => x.Text));

        var ordered = lines.OrderBy(x => x.Top).ToList();
        var groupedLines = new List<string>();
        var currentGroup = new List<TextBoxLine> { ordered[0] };

        for (int i = 1; i < ordered.Count; i++)
        {
            var current = ordered[i];
            double avgTop = currentGroup.Average(x => x.Top);
            double avgHeight = currentGroup.Average(x => x.Height);

            if (Math.Abs(current.Top - avgTop) <= (avgHeight * 0.6))
            {
                currentGroup.Add(current);
            }
            else
            {
                groupedLines.Add(JoinSameLine(currentGroup));
                currentGroup = new List<TextBoxLine> { current };
            }
        }

        if (currentGroup.Count > 0)
            groupedLines.Add(JoinSameLine(currentGroup));

        return string.Join("\n", groupedLines);
    }

    private static string JoinSameLine(List<TextBoxLine> group)
    {
        if (group.Count == 1) return group[0].Text;
        var sorted = group.OrderBy(x => x.Left).ToList();
        var sb = new StringBuilder();
        for (int i = 0; i < sorted.Count; i++)
        {
            string part = sorted[i].Text;
            if (string.IsNullOrEmpty(part)) continue;
            if (sb.Length > 0 && NeedsSpaceBetween(sb[^1], part[0]))
                sb.Append(' ');
            sb.Append(part);
        }
        return sb.ToString();
    }

    private static bool NeedsSpaceBetween(char prev, char next)
    {
        if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next)) return false;
        // 两侧均为汉字/全角中文标点时，不插入多余空格
        if (IsCjkOrFullWidth(prev) && IsCjkOrFullWidth(next)) return false;
        return true;
    }

    private static bool IsCjkOrFullWidth(char c)
        => (c >= 0x4E00 && c <= 0x9FFF)
        || (c >= 0x3000 && c <= 0x303F)
        || (c >= 0xFF00 && c <= 0xFFEF);
}
