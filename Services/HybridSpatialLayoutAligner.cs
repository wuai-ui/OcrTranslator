using System;
using System.Collections.Generic;
using System.Linq;

namespace OcrTranslator.Services;

/// <summary>
/// 在线精度 × 离线空间融合排版器（全局单调 DP + 间隙位置全量替换）：
/// 1. Pass 1（全局单调动态规划）：在「严禁跨行交叉」的数学约束下，用长文本/高相似锚点（如手机号、中文角色名、序号等）
///    锁定全局最优非交叉对应关系（彻底杜绝第 9 行 dsq11 与第 19 行 dsq 互换、yxl 漂移到上一行等贪心错乱）；
/// 2. Pass 2（只留位置，全部替换）：相邻两个锚点之间的间隙内，若云端词数 == 本地框数（即使本地把 ll 认成 1、把 序号 认成 号、相似度很低），
///    直接按位置 1-to-1 全部替换为百度高精度文字、仅保留本地 2D 像素坐标；
/// 3. Pass 3（智能补位）：本地漏检的少数云端词块（如首列「序号」或行间「--」），按左右边距与同行邻居精确插值，不丢字不顶行。
/// </summary>
public static class HybridSpatialLayoutAligner
{
    public static string? AlignAndFormat(
        IReadOnlyList<string> cloudWords,
        IReadOnlyList<TableMarkdownBuilder.OcrTextBox> localBoxes)
    {
        if (cloudWords == null || cloudWords.Count == 0 || localBoxes == null || localBoxes.Count == 0)
            return null;

        // 过滤空云端词但保持原顺序
        var cloud = new List<string>(cloudWords.Count);
        foreach (var w in cloudWords)
        {
            string t = (w ?? "").Trim();
            if (!string.IsNullOrEmpty(t)) cloud.Add(t);
        }
        if (cloud.Count == 0) return null;

        // 本地框严格按视觉阅读顺序（从上到下同行、同行从左到右）排序
        var local = OrderReadingBoxes(localBoxes);
        int n = cloud.Count;
        int m = local.Count;

        // ── Pass 1: 全局严格单调 DP 锚点对齐（杜绝任何跨行交叉） ──
        var matchedLocalIdx = new int[n];
        Array.Fill(matchedLocalIdx, -1);

        var anchors = AlignMonotonicDp(cloud, 0, n, local, 0, m, minSimilarity: 0.55);
        foreach (var (ci, lj) in anchors)
            matchedLocalIdx[ci] = lj;

        // ── Pass 2: 锚点间隙内「只留位置、全部替换」 ──
        var boundaries = new List<(int ci, int lj)>(anchors.Count + 2) { (-1, -1) };
        boundaries.AddRange(anchors);
        boundaries.Add((n, m));

        for (int b = 0; b < boundaries.Count - 1; b++)
        {
            int cStart = boundaries[b].ci + 1;
            int cEnd = boundaries[b + 1].ci;
            int lStart = boundaries[b].lj + 1;
            int lEnd = boundaries[b + 1].lj;

            int cLen = cEnd - cStart;
            int lLen = lEnd - lStart;
            if (cLen <= 0 || lLen <= 0) continue;

            if (cLen == lLen)
            {
                // 云端与本地在两锚点间词块数 1:1 相等：无论本地识错成什么，直接 100% 位置替换！
                for (int k = 0; k < cLen; k++)
                    matchedLocalIdx[cStart + k] = lStart + k;
            }
            else
            {
                // 数量不等时，先在局部小区间内放宽相似度做一次单调子对齐，再对子间隙做 1:1 位置替换
                var subAnchors = AlignMonotonicDp(cloud, cStart, cEnd, local, lStart, lEnd, minSimilarity: 0.25);
                foreach (var (ci, lj) in subAnchors)
                    matchedLocalIdx[ci] = lj;

                var subBounds = new List<(int ci, int lj)>(subAnchors.Count + 2) { (cStart - 1, lStart - 1) };
                subBounds.AddRange(subAnchors);
                subBounds.Add((cEnd, lEnd));
                for (int sb = 0; sb < subBounds.Count - 1; sb++)
                {
                    int sc1 = subBounds[sb].ci + 1, sc2 = subBounds[sb + 1].ci;
                    int sl1 = subBounds[sb].lj + 1, sl2 = subBounds[sb + 1].lj;
                    int scLen = sc2 - sc1, slLen = sl2 - sl1;
                    if (scLen > 0 && scLen == slLen)
                    {
                        for (int k = 0; k < scLen; k++)
                            matchedLocalIdx[sc1 + k] = sl1 + k;
                    }
                    else if (scLen > 0 && slLen > 0 && scLen < slLen)
                    {
                        // 云端词少于本地框（本地多检了噪点）：就近按相对位置取对应本地框
                        for (int k = 0; k < scLen; k++)
                        {
                            int pick = sl1 + (int)Math.Round(k * (double)(slLen - 1) / Math.Max(1, scLen - 1));
                            matchedLocalIdx[sc1 + k] = Math.Clamp(pick, sl1, sl2 - 1);
                        }
                    }
                }
            }
        }

        int totalMatched = matchedLocalIdx.Count(idx => idx >= 0);
        if ((double)totalMatched / n < 0.35)
            return null;

        // ── Pass 3: 为本地完全漏检的少数云端词做边界/同行智能插值 ──
        double medianH = ComputeMedianHeight(local);
        int h = Math.Max(8, (int)Math.Round(medianH));
        double minLeft = local.Min(x => (double)x.Box.X1);

        var alignedLines = new List<OcrLayoutFormatter.TextBoxLine>(n);
        for (int i = 0; i < n; i++)
        {
            string text = cloud[i];
            int lj = matchedLocalIdx[i];
            if (lj >= 0)
            {
                var box = local[lj].Box;
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                    text,
                    (int)Math.Round(box.Y1),
                    (int)Math.Round(box.X1),
                    Math.Max(1, (int)Math.Round(box.Height)),
                    Math.Max(1, (int)Math.Round(box.Width))));
                continue;
            }

            TableMarkdownBuilder.OcrTextBox? prev = null;
            for (int p = i - 1; p >= 0; p--) { if (matchedLocalIdx[p] >= 0) { prev = local[matchedLocalIdx[p]]; break; } }
            TableMarkdownBuilder.OcrTextBox? next = null;
            for (int q = i + 1; q < n; q++) { if (matchedLocalIdx[q] >= 0) { next = local[matchedLocalIdx[q]]; break; } }

            int estW = Math.Max(h, (int)Math.Round(text.Length * h * 0.65));

            if (prev is { } pv && next is { } nx)
            {
                if (Math.Abs(pv.Box.CenterY - nx.Box.CenterY) <= h * 0.65)
                {
                    // 前后都在同一行：放在两者之间同行（如行内本地漏检的「yxl」或「--」）
                    int midX = (int)Math.Round((pv.Box.X2 + nx.Box.X1) * 0.5);
                    int x = Math.Max((int)Math.Round(pv.Box.X2) + Math.Max(4, h / 2), midX - estW / 2);
                    int y = (int)Math.Round((pv.Box.Y1 + nx.Box.Y1) * 0.5);
                    alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, y, x, h, estW));
                }
                else if (nx.Box.X1 - minLeft >= h * 1.3)
                {
                    // 下一行首列缺失（如行号「7」或「9」本地漏检）：补在下一行最左侧同行
                    alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                        text, (int)Math.Round(nx.Box.Y1), (int)Math.Round(minLeft), h, Math.Min(estW, Math.Max(h, (int)(nx.Box.X1 - minLeft - 4)))));
                }
                else
                {
                    // 补在上一行尾部同行
                    alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                        text, (int)Math.Round(pv.Box.Y1), (int)Math.Round(pv.Box.X2 + h * 2.0), h, estW));
                }
            }
            else if (prev is null && next is { } nxFirst)
            {
                if (nxFirst.Box.X1 - minLeft >= h * 1.1)
                {
                    // 表头首列缺失（如「序号」本地未检出，而「用户名」在右侧）：放在表头同一行最左侧，绝不顶到上一行
                    alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                        text, (int)Math.Round(nxFirst.Box.Y1), (int)Math.Round(minLeft), h, Math.Min(estW, Math.Max(h, (int)(nxFirst.Box.X1 - minLeft - 4)))));
                }
                else
                {
                    alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(
                        text, Math.Max(0, (int)Math.Round(nxFirst.Box.Y1 - h * 1.45)), (int)Math.Round(nxFirst.Box.X1), h, estW));
                }
            }
            else if (prev is { } pvLast)
            {
                // 尾部连续词块（如最后一行右侧列）：保持在最后一行顺序排布，绝不丢弃
                int prevIdx = alignedLines.Count - 1;
                int baseX = prevIdx >= 0 ? alignedLines[prevIdx].Right + h * 2 : (int)Math.Round(pvLast.Box.X2 + h * 2);
                int baseY = prevIdx >= 0 ? alignedLines[prevIdx].Top : (int)Math.Round(pvLast.Box.Y1);
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, baseY, baseX, h, estW));
            }
            else
            {
                alignedLines.Add(new OcrLayoutFormatter.TextBoxLine(text, i * (h + 6), 0, h, estW));
            }
        }

        return OcrLayoutFormatter.Format(alignedLines);
    }

    /// <summary>在云端区间 [cStart, cEnd) 与本地区间 [lStart, lEnd) 上执行严格单调全局最优 DP 对齐。</summary>
    private static List<(int ci, int lj)> AlignMonotonicDp(
        List<string> cloud, int cStart, int cEnd,
        List<TableMarkdownBuilder.OcrTextBox> local, int lStart, int lEnd,
        double minSimilarity)
    {
        int rows = cEnd - cStart;
        int cols = lEnd - lStart;
        if (rows <= 0 || cols <= 0) return new List<(int, int)>();

        var dp = new double[rows + 1, cols + 1];
        var trace = new byte[rows + 1, cols + 1]; // 1=match, 2=skip cloud (up), 3=skip local (left)

        for (int i = 1; i <= rows; i++)
        {
            string cText = cloud[cStart + i - 1];
            for (int j = 1; j <= cols; j++)
            {
                double best = dp[i - 1, j];
                byte dir = 2;

                if (dp[i, j - 1] > best)
                {
                    best = dp[i, j - 1];
                    dir = 3;
                }

                double sim = ComputeSimilarity(cText, local[lStart + j - 1].Text);
                if (sim >= minSimilarity)
                {
                    // 长词精确匹配给更高锚点权重（如手机号/长用户名/多字角色名），防止被短数字噪声干扰
                    int minLen = Math.Min(cText.Length, local[lStart + j - 1].Text.Length);
                    double weight = sim * 10.0 + (sim >= 0.999 ? 2.0 : 0.0) + Math.Min(2.5, minLen * 0.35);
                    double cand = dp[i - 1, j - 1] + weight;
                    if (cand > best + 1e-6)
                    {
                        best = cand;
                        dir = 1;
                    }
                }

                dp[i, j] = best;
                trace[i, j] = dir;
            }
        }

        var pairs = new List<(int ci, int lj)>();
        int ci = rows, lj = cols;
        while (ci > 0 && lj > 0)
        {
            byte dir = trace[ci, lj];
            if (dir == 1)
            {
                pairs.Add((cStart + ci - 1, lStart + lj - 1));
                ci--;
                lj--;
            }
            else if (dir == 2) ci--;
            else lj--;
        }
        pairs.Reverse();
        return pairs;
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

    /// <summary>归一化字符相似度（0~1，忽略空白与大小写差异，兼顾单字漏检与轻度 OCR 误差）。</summary>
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
