using System.Collections.Generic;

namespace OcrTranslator.Models;

/// <summary>
/// OCR 识别结果的结构类型，决定 JSON 解析分支。
/// </summary>
public enum OcrCategory
{
    /// <summary>通用文本：走聚类排版算法</summary>
    General,

    /// <summary>身份证：按 words_result 属性结构化输出</summary>
    IdCard,

    /// <summary>银行卡：按 result 字段结构化输出</summary>
    BankCard,

    /// <summary>本地离线表格识别（SLANet-plus + PP-OCR），输出 Markdown 表格</summary>
    OfflineTableMd,

    /// <summary>本地离线表格识别（SLANet-plus + PP-OCR），输出 TSV 制表符（可直接粘贴进 Excel）</summary>
    OfflineTableTsv,

    /// <summary>视觉大模型 OCR（公式 LaTeX / 复杂多栏排版 / 手写转 Markdown）</summary>
    VisionMarkdown,

}

/// <summary>
/// 一种 OCR 识别模式：显示名 ↔ 百度 API path ↔ 结果类别 ↔ 是否显示位置坐标。
/// </summary>
/// <param name="Structured">结果为键值对/结构化数据（证件、车牌、票据等），无需自动翻译。</param>
public sealed record OcrMode(string DisplayName, string ApiPath, OcrCategory Category, string Quota = "", bool Structured = false)
{
    public bool IsStructured => Structured || Category != OcrCategory.General;
}

/// <summary>
/// 全部 8 种 OCR 模式的静态目录。
/// </summary>
public static class OcrModes
{
    public static readonly IReadOnlyList<OcrMode> All = new[]
    {
        new OcrMode("通用-含位置",         "general",           OcrCategory.General,         "500次/天 · 同行排版"),
        new OcrMode("高精-含位置",         "accurate",          OcrCategory.General,         "50次/天 · 同行排版"),
        new OcrMode("通用-标准",           "general_basic",     OcrCategory.General,         "50000次/天 · 无坐标"),
        new OcrMode("高精-标准",           "accurate_basic",    OcrCategory.General,         "500次/天 · 无坐标"),
        new OcrMode("离线表格 (Markdown)", "offline_table_md",  OcrCategory.OfflineTableMd,  "本地离线 · 免费", Structured: true),
        new OcrMode("离线表格 (粘Excel)",  "offline_table_tsv", OcrCategory.OfflineTableTsv, "本地离线 · 免费", Structured: true),
        new OcrMode("公式/排版 (视觉模型)","vision_markdown",   OcrCategory.VisionMarkdown,  "OpenAI Vision",  Structured: true),
        new OcrMode("网络图",              "webimage",          OcrCategory.General,         "500次/天"),
        new OcrMode("手写识别",     "handwriting",        OcrCategory.General,  "50次/天"),
        new OcrMode("数字识别",     "numbers",            OcrCategory.General,  "200次/天"),
        new OcrMode("身份证",       "idcard",             OcrCategory.IdCard,   "500次/天"),
        new OcrMode("银行卡",       "bankcard",           OcrCategory.BankCard, "500次/天"),
        new OcrMode("驾驶证识别",   "driving_license",    OcrCategory.General,  "200次/天", Structured: true),
        new OcrMode("行驶证识别",   "vehicle_license",    OcrCategory.General,  "200次/天", Structured: true),
        new OcrMode("营业执照识别", "business_license",   OcrCategory.General,  "200次/天", Structured: true),
        new OcrMode("车牌识别",     "license_plate",      OcrCategory.General,  "200次/天", Structured: true),
        new OcrMode("通用票据识别", "receipt",            OcrCategory.General,  "200次/天", Structured: true),
        new OcrMode("增值税发票识别","vat_invoice",       OcrCategory.General,  "500次/天", Structured: true),
        new OcrMode("火车票识别",   "train_ticket",       OcrCategory.General,  "50次/天", Structured: true),
        new OcrMode("出租车票识别", "taxi_ticket",        OcrCategory.General,  "50次/天", Structured: true),
    };

    /// <summary>按显示名查找；找不到时回退到「通用-标准」。</summary>
    public static OcrMode ByDisplayName(string? name)
    {
        foreach (var m in All)
            if (m.DisplayName == name) return m;
        return All[0]; // "通用-标准"
    }
}
