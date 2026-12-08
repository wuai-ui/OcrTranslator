using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OcrTranslator.Services;

/// <summary>
/// 表格结构重建与格式化器（纯逻辑，支持单元测试）：
/// 将 SLANet-plus 输出的 HTML 结构词元 + 单元格坐标框与 OCR 文本块精准对齐，
/// 自动展开 colspan/rowspan 网格，输出标准 Markdown 表格或 Excel 制表符（TSV）。
/// </summary>
public static class TableMarkdownBuilder
{
    public readonly record struct RectF(float X1, float Y1, float X2, float Y2)
    {
        public float Width => Math.Max(0, X2 - X1);
        public float Height => Math.Max(0, Y2 - Y1);
        public float CenterX => (X1 + X2) * 0.5f;
        public float CenterY => (Y1 + Y2) * 0.5f;
    }

    public readonly record struct OcrTextBox(string Text, RectF Box);

    private readonly record struct ParsedCell(int RowSpan, int ColSpan, string Text);

    private static readonly Regex ColSpanRegex = new(@"colspan=""(\d+)""", RegexOptions.Compiled);
    private static readonly Regex RowSpanRegex = new(@"rowspan=""(\d+)""", RegexOptions.Compiled);

    /// <summary>将结构词元、单元格框、OCR 文本块组装为 Markdown 表格或 Excel 制表符。</summary>
    public static string Build(
        IReadOnlyList<string> structureTokens,
        IReadOnlyList<RectF> cellBoxes,
        IReadOnlyList<OcrTextBox> ocrBoxes,
        bool asTsv)
    {
        if (structureTokens.Count == 0 || cellBoxes.Count == 0)
            return FallbackPlainText(ocrBoxes);

        // 1) 把每个 OCR 文本框分配给重叠面积最大（或中心点落入）的单元格
        var cellTexts = new List<OcrTextBox>[cellBoxes.Count];
        for (int i = 0; i < cellBoxes.Count; i++) cellTexts[i] = new List<OcrTextBox>();

        foreach (var ocr in ocrBoxes)
        {
            if (string.IsNullOrWhiteSpace(ocr.Text)) continue;
            int bestCell = FindBestCellIndex(ocr.Box, cellBoxes);
            if (bestCell >= 0) cellTexts[bestCell].Add(ocr);
        }

        string[] mergedCellStrings = new string[cellBoxes.Count];
        for (int i = 0; i < cellBoxes.Count; i++)
        {
            if (cellTexts[i].Count == 0) { mergedCellStrings[i] = ""; continue; }
            var lines = cellTexts[i].Select(b => new OcrLayoutFormatter.TextBoxLine(
                b.Text,
                (int)b.Box.Y1,
                (int)b.Box.X1,
                Math.Max(1, (int)b.Box.Height))).ToList();
            mergedCellStrings[i] = OcrLayoutFormatter.Format(lines);
        }

        // 2) 解析结构词元为行列表（支持 <td></td> 与 <td colspan="2" rowspan="2"></td>）
        var rows = new List<List<ParsedCell>>();
        List<ParsedCell>? currentRow = null;
        int cellCursor = 0;

        for (int i = 0; i < structureTokens.Count; i++)
        {
            string tok = structureTokens[i];
            if (tok == "<tr>")
            {
                currentRow = new List<ParsedCell>();
                rows.Add(currentRow);
            }
            else if (tok == "</tr>")
            {
                currentRow = null;
            }
            else if (tok == "<td></td>" || tok == "<td>")
            {
                currentRow ??= EnsureRow(rows);
                string text = cellCursor < mergedCellStrings.Length ? mergedCellStrings[cellCursor++] : "";
                currentRow.Add(new ParsedCell(1, 1, text));
            }
            else if (tok == "<td")
            {
                currentRow ??= EnsureRow(rows);
                int rowSpan = 1, colSpan = 1;
                // 扫描后续属性词元直到 ">" 或 "</td>"
                while (i + 1 < structureTokens.Count)
                {
                    string next = structureTokens[++i];
                    var cm = ColSpanRegex.Match(next);
                    if (cm.Success && int.TryParse(cm.Groups[1].Value, out int cs)) colSpan = Math.Max(1, cs);
                    var rm = RowSpanRegex.Match(next);
                    if (rm.Success && int.TryParse(rm.Groups[1].Value, out int rs)) rowSpan = Math.Max(1, rs);
                    if (next.Contains('>')) break;
                }
                string text = cellCursor < mergedCellStrings.Length ? mergedCellStrings[cellCursor++] : "";
                currentRow.Add(new ParsedCell(rowSpan, colSpan, text));
            }
        }

        if (rows.Count == 0) return FallbackPlainText(ocrBoxes);

        // 3) 展开 colspan/rowspan 为规则二维网格
        var grid = ExpandToGrid(rows);
        if (grid.Count == 0) return FallbackPlainText(ocrBoxes);

        int maxCols = grid.Max(r => r.Count);
        if (maxCols == 0) return FallbackPlainText(ocrBoxes);

        if (asTsv) return RenderTsv(grid, maxCols);
        return RenderMarkdown(grid, maxCols);
    }

    private static List<ParsedCell> EnsureRow(List<List<ParsedCell>> rows)
    {
        var r = new List<ParsedCell>();
        rows.Add(r);
        return r;
    }

    private static List<List<string>> ExpandToGrid(List<List<ParsedCell>> rows)
    {
        var grid = new List<List<string>>();
        var occupied = new HashSet<(int r, int c)>();

        for (int r = 0; r < rows.Count; r++)
        {
            while (grid.Count <= r) grid.Add(new List<string>());
            int col = 0;
            foreach (var cell in rows[r])
            {
                while (occupied.Contains((r, col))) col++;

                for (int dr = 0; dr < cell.RowSpan; dr++)
                {
                    int rr = r + dr;
                    while (grid.Count <= rr) grid.Add(new List<string>());
                    for (int dc = 0; dc < cell.ColSpan; dc++)
                    {
                        int cc = col + dc;
                        while (grid[rr].Count <= cc) grid[rr].Add("");
                        occupied.Add((rr, cc));
                        // 仅左上主格放文本，其余合并占位留空
                        if (dr == 0 && dc == 0) grid[rr][cc] = cell.Text;
                    }
                }
                col += cell.ColSpan;
            }
        }
        return grid;
    }

    private static string RenderMarkdown(List<List<string>> grid, int maxCols)
    {
        var sb = new StringBuilder();
        for (int r = 0; r < grid.Count; r++)
        {
            sb.Append('|');
            for (int c = 0; c < maxCols; c++)
            {
                string val = c < grid[r].Count ? grid[r][c] : "";
                val = val.Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>");
                sb.Append(' ').Append(val).Append(" |");
            }
            sb.AppendLine();

            if (r == 0)
            {
                sb.Append('|');
                for (int c = 0; c < maxCols; c++) sb.Append(" --- |");
                sb.AppendLine();
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string RenderTsv(List<List<string>> grid, int maxCols)
    {
        var sb = new StringBuilder();
        for (int r = 0; r < grid.Count; r++)
        {
            for (int c = 0; c < maxCols; c++)
            {
                if (c > 0) sb.Append('\t');
                string val = c < grid[r].Count ? grid[r][c] : "";
                // Excel 粘贴规则：含换行或制表符时用双引号包裹
                if (val.Contains('\n') || val.Contains('\t') || val.Contains('"'))
                    val = "\"" + val.Replace("\"", "\"\"") + "\"";
                sb.Append(val);
            }
            if (r < grid.Count - 1) sb.AppendLine();
        }
        return sb.ToString();
    }

    private static int FindBestCellIndex(RectF ocrBox, IReadOnlyList<RectF> cells)
    {
        int bestIdx = -1;
        float bestArea = 0f;
        float ocrArea = Math.Max(1f, ocrBox.Width * ocrBox.Height);

        for (int i = 0; i < cells.Count; i++)
        {
            var cb = cells[i];
            float ix1 = Math.Max(ocrBox.X1, cb.X1);
            float iy1 = Math.Max(ocrBox.Y1, cb.Y1);
            float ix2 = Math.Min(ocrBox.X2, cb.X2);
            float iy2 = Math.Min(ocrBox.Y2, cb.Y2);
            if (ix2 > ix1 && iy2 > iy1)
            {
                float inter = (ix2 - ix1) * (iy2 - iy1);
                if (inter > bestArea)
                {
                    bestArea = inter;
                    bestIdx = i;
                }
            }
        }

        if (bestIdx >= 0 && bestArea / ocrArea >= 0.15f)
            return bestIdx;

        // 兜底：选中心点距离最近的单元格
        float minDist = float.MaxValue;
        for (int i = 0; i < cells.Count; i++)
        {
            float dx = ocrBox.CenterX - cells[i].CenterX;
            float dy = ocrBox.CenterY - cells[i].CenterY;
            float d = dx * dx + dy * dy;
            if (d < minDist) { minDist = d; bestIdx = i; }
        }
        return bestIdx;
    }

    private static string FallbackPlainText(IReadOnlyList<OcrTextBox> ocrBoxes)
    {
        var lines = ocrBoxes.Select(b => new OcrLayoutFormatter.TextBoxLine(
            b.Text, (int)b.Box.Y1, (int)b.Box.X1, Math.Max(1, (int)b.Box.Height))).ToList();
        return OcrLayoutFormatter.Format(lines);
    }
}
