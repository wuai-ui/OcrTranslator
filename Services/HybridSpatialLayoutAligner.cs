using System;
using System.Collections.Generic;
using System.Linq;

namespace OcrTranslator.Services;

/// <summary>
/// 在线精度 × 离线空间融合排版器：
/// 当百度无坐标接口（如 5万次/天 general_basic、500次/天 accurate_basic）返回纯文本序列时，
/// 并发利用本地离线 OCR 提取的 2D 像素坐标框，按字符相似度 + 阅读顺序单调邻近约束将云端高精度文字对齐回真实空间位置，
/// 再交由统一的 OcrLayoutFormatter 输出，实现「云端识别精度 + 离线同款空间同行排版 + 零额外等待」。
/// </summary>
public static class HybridSpatialLayoutAligner
{
    public static string? AlignAndFormat(
        IReadOnlyList<string> cloudWords,
        IReadOnlyList<TableMarkdownBuilder.OcrTextBox> localBoxes)
    {
        if (cloudWords == null || cloudWords.Count == 0 || localBoxes == null || localBoxes.Count == 0)
            return null;

        // 1. 将本地检测框按视觉阅读顺序（从上到下同行、同行从左到右）排序，便于处理重复词（如多行「管理员」）
        var orderedLocal = OrderReadingBoxes(localBoxes);
        bool[] used = new bool[orderedLocal.Count];
        var matchedBox = new TableMarkdownBuilder.OcrTextBox?[cloudWords.Count];

        int lastLocalIdx = -1;
        int matchedCount = 0;

        for (int i = 0; i < cloudWords.Count; i++)
        {
            string cText = (cloudWords[i] ?? "").Trim();
            if (string.IsNullOrEmpty(cText)) continue;

            int bestIdx = -1;
            double bestScore = 0.0;

            for (int j = 0; j < orderedLocal.Count; j++)
            {
                if (used[j]) continue;
                string lText = orderedLocal[j].Text;
                double sim = ComputeSimilarity(cText, lText);
                if (sim < 0.45) continue;

                // 阅读顺序邻近加权：多行出现相同词（如 10 行都有「管理员」）时，优先匹配紧邻上一命中之后的对应行
                int expected = lastLocalIdx + 1;
                int dist = Math.Abs(j - expected);
                double orderBonus = j >= lastLocalIdx
                    ? 0.22 / (1.0 + dist * 0.35)
                    : 0.08 / (1.0 + dist * 0.5);

                double total = sim + orderBonus;
                if (total > bestScore)
                {
                    bestScore = total;
                    bestIdx = j;
                }
            }

            if (bestIdx >= 0)
            {
                used[bestIdx] = true;
                matchedBox[i] = orderedLocal[bestIdx];
                lastLocalIdx = bestIdx;
                matchedCount++;
            }
        }

        // 匹配率过低（如两引擎视角严重不一致）时放弃融合，安全回退云端原始结果
        int nonEmptyCloud = cloudWords.Count(w => !string.IsNullOrWhiteSpace(w));
        if (nonEmptyCloud == 0 || (double)matchedCount / nonEmptyCloud < 0.35)
            return null;

        // 2. 为极少数本地未检出的云端词块，根据前后已匹配邻居插值补位，不丢任何云端文字
        double medianH = ComputeMedianHeight(orderedLocal);
        var alignedLines = new List<OcrLayoutFormatter.TextBoxLine>(cloudWords.Count);

        for (int i = 0; i < cloudWords.Count; i++)
        {
            string text = (cloudWords[i] ?? "").Trim();
            if (string.IsNullOrEmpty(text)) continue;

            if (matchedBox[i] is { } hit)
            {
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                    text,
                    (int)Math.Round(hit.Box.Y1),
                    (int)Math.Round(hit.Box.X1),
                    Math.Max(1, (int)Math.Round(hit.Box.Height)),
                    Math.Max(1, (int)Math.Round(hit.Box.Width))));
                continue;
            }

            // 查找前后最近已匹配邻居进行空间插值
            TableMarkdownBuilder.OcrTextBox? prev = null;
            for (int p = i - 1; p >= 0; p--) { if (matchedBox[p] != null) { prev = matchedBox[p]; break; } }
            TableMarkdownBuilder.OcrTextBox? next = null;
            for (int n = i + 1; n < cloudWords.Count; n++) { if (matchedBox[n] != null) { next = matchedBox[n]; break; } }

            int h = Math.Max(8, (int)Math.Round(medianH));
            int estW = Math.Max(h, (int)Math.Round(text.Length * h * 0.65));

            if (prev is { } pv && next is { } nx && Math.Abs(pv.Box.CenterY - nx.Box.CenterY) <= h * 0.65)
            {
                int midX = (int)Math.Round((pv.Box.X2 + nx.Box.X1) * 0.5);
                int topY = (int)Math.Round((pv.Box.Y1 + nx.Box.Y1) * 0.5);
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, topY, Math.Max((int)pv.Box.X2 + 4, midX - estW / 2), h, estW));
            }
            else if (prev is { } pv2)
            {
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, (int)Math.Round(pv2.Box.Y2 + h * 0.45), (int)Math.Round(pv2.Box.X1), h, estW));
            }
            else if (next is { } nx2)
            {
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, Math.Max(0, (int)Math.Round(nx2.Box.Y1 - h * 1.45)), (int)Math.Round(nx2.Box.X1), h, estW));
            }
            else
            {
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, i * (h + 6), 0, h, estW));
            }
        }

        return OcrLayoutFormatter.Format(alignedLines);
    }

    private static List<TableMarkdownBuilder.OcrTextBox> OrderReadingBoxes(IReadOnlyList<TableMarkdownBuilder.OcrTextBox> boxes)
    {
        var sorted = boxes.OrderBy(b => b.Box.CenterY).ThenBy(b => b.Box.X1).ToList();
        var rows = new List<List<TableMarkdownBuilder.OcrTextBox>>();

        foreach (var item in sorted)
        {
            List<TableMarkdownBuilder.OcrTextBox>? target = null;
            for (int r = rows.Count - 1; r >= Math.Max(0, rows.Count - 4); r--)
            {
                var row = rows[r];
                double avgY = row.Average(x => x.Box.CenterY);
                double avgH = Math.Max(8, row.Average(x => x.Box.Height));
                if (Math.Abs(item.Box.CenterY - avgY) <= avgH * 0.55)
                {
                    target = row;
                    break;
                }
            }
            if (target != null) target.Add(item);
            else rows.Add(new List<TableMarkdownBuilder.OcrTextBox> { item });
        }

        rows.Sort((a, b) => a.Average(x => x.Box.CenterY).CompareTo(b.Average(x => x.Box.CenterY)));
        var ordered = new List<TableMarkdownBuilder.OcrTextBox>(boxes.Count);
        foreach (var row in rows)
            ordered.AddRange(row.OrderBy(x => x.Box.X1));
        return ordered;
    }

    private static double ComputeMedianHeight(List<TableMarkdownBuilder.OcrTextBox> boxes)
    {
        var heights = boxes.Select(b => (double)b.Box.Height).Where(h => h > 1).OrderBy(h => h).ToList();
        return heights.Count > 0 ? heights[heights.Count / 2] : 18.0;
    }

    /// <summary>归一化字符相似度（0~1，忽略空白与大小写差异，兼顾单字漏检与轻度 OCR 误差如 lbyy↔Iby / 序号↔号）。</summary>
    public static double ComputeSimilarity(string a, string b)
    {
        string na = NormalizeForMatch(a);
        string nb = NormalizeForMatch(b);
        if (na.Length == 0 || nb.Length == 0) return 0.0;
        if (na == nb) return 1.0;

        int lcs = LongestCommonSubsequenceLength(na, nb);
        double dice = 2.0 * lcs / (na.Length + nb.Length);
        if (na.Contains(nb) || nb.Contains(na))
            dice = Math.Max(dice, 0.55 + 0.45 * ((double)Math.Min(na.Length, nb.Length) / Math.Max(na.Length, nb.Length)));
        return dice;
    }

    private static string NormalizeForMatch(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        Span<char> buf = s.Length <= 256 ? stackalloc char[s.Length] : new char[s.Length];
        int len = 0;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) continue;
            // 将 OCR 常见易混字母 1/l/I 轻度归一以提升匹配召回，同时最终仍输出云端原字
            char low = char.ToLowerInvariant(c);
            if (low == 'i' || low == 'l') low = '1';
            buf[len++] = low;
        }
        return new string(buf[..len]);
    }

    private static int LongestCommonSubsequenceLength(string a, string b)
    {
        int n = Math.Min(a.Length, 128);
        int m = Math.Min(b.Length, 128);
        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                curr[j] = a[i - 1] == b[j - 1]
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], curr[j - 1]);
            }
            (prev, curr) = (curr, prev);
            Array.Clear(curr);
        }
        return prev[m];
    }
}
