using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OcrTranslator.Services;

/// <summary>
/// 空间感知智能排版重组器：
/// 1. 同行判定：结合垂直中心距、垂直重叠率与「水平不重叠」防串行约束，防止多列/紧凑折行上下行混拼；
/// 2. 水平像素间距自适应分隔（以当前行字高 H 为基准，普通文本模式绝不使用制表符 \t，避免固定 Tab Stop 造成列粘连或参差缩进）：
///    - 紧密片段 (gap &lt; 0.45H)：中文无缝直连，英文单空格；
///    - 中等间隔 (0.45H ~ 1.8H，如并排按钮/Tab/词组)：插入双空格 "  "；
///    - 大列间距 (&gt;= 1.8H，如表格各列/键值两栏)：插入三空格 "   " 均匀分隔（需要真 \t 粘贴 Excel 请用「离线表格 (粘Excel)」模式）；
/// 3. 垂直段距感知：行间空白明显大于单倍行高（&gt; 1.15H）时保留空行分段。
/// </summary>
public static class OcrLayoutFormatter
{
    public readonly record struct TextBoxLine(string Text, int Top, int Left, int Height, int Width = 0)
    {
        public int Bottom => Top + Height;
        public int Right => Left + Width;
        public double CenterY => Top + Height * 0.5;
    }

    public static string Format(IReadOnlyList<TextBoxLine> lines)
    {
        if (lines == null || lines.Count == 0) return "";

        if (lines.All(x => x.Height <= 0))
            return string.Join("\n", lines.Select(x => x.Text));

        // 按垂直中心排序（比单纯 Top 更抗字体大小差异）
        var ordered = lines.OrderBy(x => x.CenterY).ThenBy(x => x.Left).ToList();
        var rowGroups = new List<List<TextBoxLine>>();

        foreach (var item in ordered)
        {
            List<TextBoxLine>? matchedRow = null;
            double bestCenterDiff = double.MaxValue;

            // 仅检查最近若干行，找垂直对齐最佳且水平不重叠的目标行
            for (int r = rowGroups.Count - 1; r >= Math.Max(0, rowGroups.Count - 6); r--)
            {
                var row = rowGroups[r];
                if (!BelongsToSameRow(row, item, out double centerDiff))
                    continue;

                if (centerDiff < bestCenterDiff)
                {
                    bestCenterDiff = centerDiff;
                    matchedRow = row;
                }
            }

            if (matchedRow != null)
                matchedRow.Add(item);
            else
                rowGroups.Add(new List<TextBoxLine> { item });
        }

        // 最终按每行的平均垂直中心从上到下排序
        rowGroups.Sort((a, b) => a.Average(x => x.CenterY).CompareTo(b.Average(x => x.CenterY)));

        var sb = new StringBuilder();
        double prevBottom = 0;
        double prevHeight = 0;

        for (int i = 0; i < rowGroups.Count; i++)
        {
            var row = rowGroups[i];
            string lineText = JoinSameLine(row);
            double curTop = row.Min(x => x.Top);
            double curBottom = row.Max(x => x.Bottom);
            double curHeight = Math.Max(1, row.Average(x => x.Height));

            if (i > 0)
            {
                sb.Append('\n');
                // 垂直段距明显大于正常行距时补一个空行，视觉层次更清晰
                double vGap = curTop - prevBottom;
                double refH = (prevHeight + curHeight) * 0.5;
                if (vGap > refH * 1.15 && !string.IsNullOrWhiteSpace(lineText))
                    sb.Append('\n');
            }

            sb.Append(lineText);
            prevBottom = curBottom;
            prevHeight = curHeight;
        }

        return sb.ToString();
    }

    private static bool BelongsToSameRow(List<TextBoxLine> row, TextBoxLine item, out double centerDiff)
    {
        double avgCenterY = row.Average(x => x.CenterY);
        double avgHeight = Math.Max(1, row.Average(x => x.Height));
        centerDiff = Math.Abs(item.CenterY - avgCenterY);

        // 垂直中心偏差必须 <= 行高的 55%（且至少与行内某一块有明显垂直重叠）
        if (centerDiff > avgHeight * 0.55)
            return false;

        bool hasVerticalOverlap = false;
        foreach (var existing in row)
        {
            int ovY = Math.Min(existing.Bottom, item.Bottom) - Math.Max(existing.Top, item.Top);
            int minH = Math.Max(1, Math.Min(existing.Height, item.Height));
            if (ovY >= minH * 0.35) hasVerticalOverlap = true;

            // 防串行：如果两块都带精确 Width 且水平投影重叠超过较小宽度的 45%，说明是同列上下两行，绝不合并！
            if (existing.Width > 0 && item.Width > 0)
            {
                int ovX = Math.Min(existing.Right, item.Right) - Math.Max(existing.Left, item.Left);
                int minW = Math.Max(1, Math.Min(existing.Width, item.Width));
                if (ovX > minW * 0.45)
                    return false;
            }
        }

        return hasVerticalOverlap;
    }

    private static string JoinSameLine(List<TextBoxLine> group)
    {
        if (group.Count == 1) return group[0].Text;
        var sorted = group.OrderBy(x => x.Left).ToList();
        var sb = new StringBuilder();
        TextBoxLine? prevBox = null;

        for (int i = 0; i < sorted.Count; i++)
        {
            var cur = sorted[i];
            string part = cur.Text;
            if (string.IsNullOrEmpty(part)) continue;

            if (sb.Length > 0 && prevBox.HasValue)
            {
                string sep = DetermineSeparator(prevBox.Value, cur, sb[^1], part[0]);
                sb.Append(sep);
            }

            sb.Append(part);
            prevBox = cur;
        }
        return sb.ToString();
    }

    private static string DetermineSeparator(TextBoxLine prev, TextBoxLine next, char prevChar, char nextChar)
    {
        if (char.IsWhiteSpace(prevChar) || char.IsWhiteSpace(nextChar))
            return "";

        // 具备精确 Width 时，优先按真实水平像素间隙决定分隔符
        if (prev.Width > 0)
        {
            double gap = next.Left - prev.Right;
            double avgH = Math.Max(8.0, (prev.Height + next.Height) * 0.5);
            double ratio = gap / avgH;

            if (ratio >= 1.8)
                return "   ";  // 大列间距用均匀三空格（禁用 \t，避免 WinUI TextBox 固定 Tab Stop 导致短词粘连与错位缩进）

            if (ratio >= 0.45)
                return "  ";   // 中等间隔（并排按钮/Tab/独立短语）→ 双空格清晰分开
        }

        // 紧密相连（ratio < 0.45 或无 Width 信息）：中文无缝直连，英文/数字留单空格
        if (IsCjkOrFullWidth(prevChar) && IsCjkOrFullWidth(nextChar))
            return "";

        return " ";
    }

    private static bool IsCjkOrFullWidth(char c)
        => (c >= 0x4E00 && c <= 0x9FFF)
        || (c >= 0x3000 && c <= 0x303F)
        || (c >= 0xFF00 && c <= 0xFFEF);
}
