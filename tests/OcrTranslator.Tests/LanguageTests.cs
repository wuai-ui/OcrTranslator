using System.Linq;
using OcrTranslator.Services;
using Xunit;

namespace OcrTranslator.Tests;

public class LanguageSegmenterTests
{
    [Fact]
    public void PureChinese_ReturnsSingleSegment()
    {
        var segs = LanguageSegmenter.Split("你好世界", "en");
        Assert.Single(segs);
        Assert.False(segs[0].isTargetLang); // 目标是英文，中文段需要翻译
    }

    [Fact]
    public void MixedText_SplitsByLanguage()
    {
        var segs = LanguageSegmenter.Split("你好 world 再见", "en");
        Assert.Equal(3, segs.Count);
        Assert.False(segs[0].isTargetLang); // 中文
        Assert.True(segs[1].isTargetLang);  // 英文即目标语言
        Assert.False(segs[2].isTargetLang); // 中文
    }

    [Fact]
    public void LeadingPunctuation_DoesNotCreateTinySegment()
    {
        var segs = LanguageSegmenter.Split("(1) 测试文本", "en");
        Assert.Single(segs);
        Assert.StartsWith("(1)", segs[0].text);
    }

    [Fact]
    public void PurePunctuationAndDigits_ReturnSingleSegment()
    {
        var segs = LanguageSegmenter.Split("123 --- !!!", "en");
        Assert.Single(segs);
        Assert.Equal("123 --- !!!", segs[0].text);
    }

    [Fact]
    public void EmptyInput_ReturnsEmptyList()
    {
        Assert.Empty(LanguageSegmenter.Split("", "en"));
        Assert.Empty(LanguageSegmenter.Split("   ", "zh"));
    }

    [Fact]
    public void ChineseTarget_ChineseSegmentsAreTarget()
    {
        var segs = LanguageSegmenter.Split("你好 world", "zh");
        Assert.Equal(2, segs.Count);
        Assert.True(segs[0].isTargetLang);   // 中文即目标
        Assert.False(segs[1].isTargetLang);  // 英文需要翻译
    }
}

public class LanguageDetectorTests
{    [Fact]
    public void EnglishText_TargetsChinese()
    {
        Assert.Equal("zh", LanguageDetector.TranslateTarget("hello world"));
    }

    [Fact]
    public void ChineseText_TargetsEnglish()
    {
        Assert.Equal("en", LanguageDetector.TranslateTarget("你好世界"));
    }

    [Fact]
    public void MixedText_ChineseMainWithTechTerms_TargetsEnglish()
    {
        // 含技术术语的中文句子：汉字权重大于英文字母，应判为中文译英
        Assert.Equal("en", LanguageDetector.TranslateTarget("开发者集成：使用 DeepSeek API 处理 Markdown/HTML 混排翻译"));
    }

    [Fact]
    public void MixedText_EnglishMainWithFewChinese_TargetsChinese()
    {
        // 英文主干夹少量中文（英文 > 汉字*3）→ 译为中文
        Assert.Equal("zh", LanguageDetector.TranslateTarget("hello world this is a test 你好"));
    }

    [Fact]
    public void SpeechLanguage_ChinesePresent_UsesChinese()
    {
        Assert.Equal("zh", LanguageDetector.SpeechLanguage("hello 你好"));
    }

    [Fact]
    public void SpeechLanguage_PureEnglish_UsesEnglish()
    {
        Assert.Equal("en", LanguageDetector.SpeechLanguage("hello world"));
    }
}

public class TextNormalizerTests
{
    [Fact]
    public void SnakeCase_UnderscoresBecomeSpaces()
        => Assert.Equal("rack row", TextNormalizer.NormalizeForTranslation("rack_row"));

    [Fact]
    public void PascalCase_SplitsWords()
        => Assert.Equal("Screen Capture Service", TextNormalizer.NormalizeForTranslation("ScreenCaptureService"));

    [Fact]
    public void CamelCase_SplitsWords()
        => Assert.Equal("rack Row", TextNormalizer.NormalizeForTranslation("rackRow"));

    [Fact]
    public void NormalSentence_Unchanged()
        => Assert.Equal("hello world", TextNormalizer.NormalizeForTranslation("hello world"));

    [Fact]
    public void ChineseText_Unchanged()
        => Assert.Equal("你好世界", TextNormalizer.NormalizeForTranslation("你好世界"));

    [Fact]
    public void MultipleUnderscores()
        => Assert.Equal("a b c", TextNormalizer.NormalizeForTranslation("a_b_c"));
}

public class OcrLayoutFormatterTests
{
    [Fact]
    public void SameVisualLine_ChinesePiecesJoinWithoutExtraSpace()
    {
        // 紧密相连（gap = 2px < 0.45*20）：中文无缝直连
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("你好", Top: 10, Left: 10, Height: 20, Width: 40),
            new OcrLayoutFormatter.TextBoxLine("世界", Top: 12, Left: 52, Height: 20, Width: 40),
        };
        Assert.Equal("你好世界", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void SameVisualLine_ButtonGroupWithMediumGap_SeparatedByDoubleSpace()
    {
        // 并排按钮/Tab（gap = 22px ≈ 1.1*20）：插入双空格清晰分隔
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("管理单位+监测对象类型", Top: 10, Left: 10, Height: 20, Width: 180),
            new OcrLayoutFormatter.TextBoxLine("管理单位+电压等级", Top: 10, Left: 212, Height: 20, Width: 140),
            new OcrLayoutFormatter.TextBoxLine("监测对象类型+电压等级", Top: 10, Left: 374, Height: 20, Width: 170),
        };
        Assert.Equal("管理单位+监测对象类型  管理单位+电压等级  监测对象类型+电压等级", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void SameVisualLine_TableColumnsWithLargeGap_SeparatedByUniformSpaces()
    {
        // 无边框表格各列（gap = 60px = 3.0*20 >= 1.8H）：用均匀三空格分列，避免 \t 固定 Tab Stop 错位粘连
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("资产类别", Top: 10, Left: 10, Height: 20, Width: 80),
            new OcrLayoutFormatter.TextBoxLine("核心标的", Top: 10, Left: 150, Height: 20, Width: 80),
            new OcrLayoutFormatter.TextBoxLine("最新报价", Top: 10, Left: 300, Height: 20, Width: 80),
        };
        Assert.Equal("资产类别   核心标的   最新报价", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void VerticallyStackedSameColumn_DoesNotMergeIntoOneLine()
    {
        // 同列上下紧挨折行（水平完全重叠）：即使垂直很近也不合并为同行
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("贵金", Top: 10, Left: 10, Height: 20, Width: 40),
            new OcrLayoutFormatter.TextBoxLine("属", Top: 22, Left: 10, Height: 20, Width: 20),
        };
        Assert.Equal("贵金\n属", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void SameVisualLine_EnglishPiecesJoinWithSpace()
    {
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("Hello", Top: 10, Left: 10, Height: 20, Width: 50),
            new OcrLayoutFormatter.TextBoxLine("World", Top: 12, Left: 65, Height: 20, Width: 50),
        };
        Assert.Equal("Hello World", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void DifferentLines_SeparatedByNewline()
    {
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("Line 2", Top: 36, Left: 10, Height: 20, Width: 60),
            new OcrLayoutFormatter.TextBoxLine("Line 1", Top: 10, Left: 10, Height: 20, Width: 60),
        };
        Assert.Equal("Line 1\nLine 2", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void LargeVerticalGap_InsertsBlankLineBetweenParagraphs()
    {
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("标题", Top: 10, Left: 10, Height: 20, Width: 40),
            new OcrLayoutFormatter.TextBoxLine("正文内容", Top: 65, Left: 10, Height: 20, Width: 80),
        };
        Assert.Equal("标题\n\n正文内容", OcrLayoutFormatter.Format(lines));
    }
}

public class LlmOutputCleanerTests
{
    [Fact]
    public void BuildUrl_AppendsV1AndChatCompletions()
        => Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", LlmOutputCleaner.BuildChatCompletionsUrl("http://127.0.0.1:11434"));

    [Fact]
    public void BuildUrl_PreservesExistingV1()
        => Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", LlmOutputCleaner.BuildChatCompletionsUrl("http://127.0.0.1:11434/v1/"));

    [Fact]
    public void BuildUrl_PreservesFullEndpoint()
        => Assert.Equal("https://api.example.com/v1/chat/completions", LlmOutputCleaner.BuildChatCompletionsUrl("https://api.example.com/v1/chat/completions"));

    [Fact]
    public void CleanTranslationOutput_StripsThinkTags()
    {
        string raw = "<think>分析语境与术语…</think>\n你好，世界！";
        Assert.Equal("你好，世界！", LlmOutputCleaner.CleanTranslationOutput(raw));
    }
}

public class GoogleFreeTranslatorParseTests
{
    [Fact]
    public void ParseAtJson_ConcatenatesSentences()
    {
        string json = "{\"sentences\":[{\"trans\":\"Hello \"},{\"trans\":\"World\"}]}";
        Assert.Equal("Hello World", GoogleFreeTranslator.ParseAtJson(json));
    }

    [Fact]
    public void ParseClients5Json_ExtractsNestedArrayText()
    {
        string json = "[[\"Hello World\",\"zh-CN\"]]";
        Assert.Equal("Hello World", GoogleFreeTranslator.ParseClients5Json(json));
    }

    [Fact]
    public void NormalizeTargetLang_MapsZhToZhCn()
    {
        Assert.Equal("zh-CN", GoogleFreeTranslator.NormalizeTargetLang("zh"));
        Assert.Equal("en", GoogleFreeTranslator.NormalizeTargetLang("en"));
    }

    [Fact]
    public void DetermineSourceLang_ExplicitForMixedCnEn_AutoForOthers()
    {
        string mixed = "API密钥\n添加 your Google AI Studio key";
        Assert.Equal("en", GoogleFreeTranslator.DetermineSourceLang(mixed, "zh-CN"));
        Assert.Equal("zh-CN", GoogleFreeTranslator.DetermineSourceLang(mixed, "en"));
        Assert.Equal("auto", GoogleFreeTranslator.DetermineSourceLang("Hello world", "zh-CN"));
        Assert.Equal("auto", GoogleFreeTranslator.DetermineSourceLang("設定を開く Google", "zh-CN"));
    }

    [Fact]
    public void ParseWithSource_ExtractsDetectedSrcAndSameLanguageCheck()
    {
        string atJson = "{\"sentences\":[{\"trans\":\"API密钥\"}],\"src\":\"zh-CN\"}";
        Assert.Equal("API密钥", GoogleFreeTranslator.ParseAtJsonWithSource(atJson, out string src1));
        Assert.Equal("zh-CN", src1);
        Assert.True(GoogleFreeTranslator.IsSameLanguage(src1, "zh-CN"));
        Assert.False(GoogleFreeTranslator.IsSameLanguage("en", "zh-CN"));

        string c5Json = "[[\"Hello\",\"zh-CN\"]]";
        Assert.Equal("Hello", GoogleFreeTranslator.ParseClients5JsonWithSource(c5Json, out string src2));
        Assert.Equal("zh-CN", src2);
    }
}

public class TableMarkdownBuilderTests
{
    [Fact]
    public void Build_MarkdownTable_MatchesCellsCorrectly()
    {
        var tokens = new[] { "<tr>", "<td></td>", "<td></td>", "</tr>", "<tr>", "<td></td>", "<td></td>", "</tr>" };
        var cells = new[]
        {
            new TableMarkdownBuilder.RectF(0, 0, 100, 40),
            new TableMarkdownBuilder.RectF(100, 0, 200, 40),
            new TableMarkdownBuilder.RectF(0, 40, 100, 80),
            new TableMarkdownBuilder.RectF(100, 40, 200, 80),
        };
        var ocr = new[]
        {
            new TableMarkdownBuilder.OcrTextBox("名称", new TableMarkdownBuilder.RectF(10, 10, 60, 30)),
            new TableMarkdownBuilder.OcrTextBox("耗时", new TableMarkdownBuilder.RectF(110, 10, 160, 30)),
            new TableMarkdownBuilder.OcrTextBox("v5", new TableMarkdownBuilder.RectF(10, 50, 50, 70)),
            new TableMarkdownBuilder.OcrTextBox("114ms", new TableMarkdownBuilder.RectF(110, 50, 170, 70)),
        };

        string md = TableMarkdownBuilder.Build(tokens, cells, ocr, asTsv: false);
        Assert.Contains("| 名称 | 耗时 |", md);
        Assert.Contains("| --- | --- |", md);
        Assert.Contains("| v5 | 114ms |", md);

        string tsv = TableMarkdownBuilder.Build(tokens, cells, ocr, asTsv: true);
        Assert.Contains("名称\t耗时", tsv);
        Assert.Contains("v5\t114ms", tsv);
    }

    [Fact]
    public void Build_WithColSpan_ExpandsGrid()
    {
        var tokens = new[] { "<tr>", "<td", " colspan=\"2\"", ">", "</td>", "</tr>", "<tr>", "<td></td>", "<td></td>", "</tr>" };
        var cells = new[]
        {
            new TableMarkdownBuilder.RectF(0, 0, 200, 40),
            new TableMarkdownBuilder.RectF(0, 40, 100, 80),
            new TableMarkdownBuilder.RectF(100, 40, 200, 80),
        };
        var ocr = new[]
        {
            new TableMarkdownBuilder.OcrTextBox("总标题", new TableMarkdownBuilder.RectF(60, 10, 140, 30)),
            new TableMarkdownBuilder.OcrTextBox("A", new TableMarkdownBuilder.RectF(20, 50, 40, 70)),
            new TableMarkdownBuilder.OcrTextBox("B", new TableMarkdownBuilder.RectF(120, 50, 140, 70)),
        };

        string md = TableMarkdownBuilder.Build(tokens, cells, ocr, asTsv: false);
        Assert.Contains("| 总标题 |  |", md);
        Assert.Contains("| A | B |", md);
    }
}

public class HybridSpatialLayoutAlignerTests
{
    [Fact]
    public void AlignAndFormat_BaiduAccuracyWithLocalCoordinates_PreservesRowsAndRepeatedCells()
    {
        // 云端识别精度高（序号 / zjjcity / yxl 完整），但无坐标；本地提供精确 2D 空间坐标（偶有 1 字误差）
        var cloudWords = new[]
        {
            "序号", "用户名", "角色",
            "8", "zjjcity", "管理员",
            "15", "yxl", "管理员",
        };
        var localBoxes = new[]
        {
            new TableMarkdownBuilder.OcrTextBox("号", new TableMarkdownBuilder.RectF(10, 10, 35, 30)),
            new TableMarkdownBuilder.OcrTextBox("用户名", new TableMarkdownBuilder.RectF(90, 10, 150, 30)),
            new TableMarkdownBuilder.OcrTextBox("角色", new TableMarkdownBuilder.RectF(210, 10, 250, 30)),
            new TableMarkdownBuilder.OcrTextBox("8", new TableMarkdownBuilder.RectF(10, 50, 25, 70)),
            new TableMarkdownBuilder.OcrTextBox("zjcity", new TableMarkdownBuilder.RectF(90, 50, 145, 70)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 50, 270, 70)),
            new TableMarkdownBuilder.OcrTextBox("15", new TableMarkdownBuilder.RectF(10, 90, 35, 110)),
            new TableMarkdownBuilder.OcrTextBox("yx", new TableMarkdownBuilder.RectF(90, 90, 120, 110)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 90, 270, 110)),
        };

        string? result = HybridSpatialLayoutAligner.AlignAndFormat(cloudWords, localBoxes);
        Assert.NotNull(result);
        Assert.Equal("序号   用户名   角色\n8   zjjcity   管理员\n15   yxl   管理员", result);
    }

    [Fact]
    public void AlignAndFormat_MonotonicDpAndGapFullSubstitution_NeverCrossSwapsRowsOrDropsHeader()
    {
        // 完整复现真实截图痛点：
        // 1) 表头「序号」本地完全漏检，但「用户名」在右侧 → 必须仍留在表头同行，不能顶到上一行；
        // 2) 第 9 行 (9 dsq11) 与第 19 行 (19 dsq) 绝不跨行互换；
        // 3) 第 14 行本地把「ll」误识成完全不相似的「??」，锚点间隙 1-to-1 直接位置全量替换为百度精准「ll」；
        // 4) 第 15 行「yxl」本地漏检，同行插值在「15」与「管理员」之间，绝不漂移到第 14 行。
        var cloudWords = new[]
        {
            "序号", "用户名", "角色", "联系方式",
            "9", "dsq11", "管理员", "13123564653",
            "14", "ll", "管理员", "13125645689",
            "15", "yxl", "管理员", "18000008000",
            "19", "dsq", "管理员", "13123132111",
        };
        var localBoxes = new[]
        {
            // 表头：故意缺失「序号」
            new TableMarkdownBuilder.OcrTextBox("用户名", new TableMarkdownBuilder.RectF(90, 10, 150, 30)),
            new TableMarkdownBuilder.OcrTextBox("角色", new TableMarkdownBuilder.RectF(210, 10, 250, 30)),
            new TableMarkdownBuilder.OcrTextBox("联系方式", new TableMarkdownBuilder.RectF(330, 10, 410, 30)),
            // 第 9 行：故意缺失「9」
            new TableMarkdownBuilder.OcrTextBox("dsq11", new TableMarkdownBuilder.RectF(90, 50, 140, 70)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 50, 270, 70)),
            new TableMarkdownBuilder.OcrTextBox("13123564653", new TableMarkdownBuilder.RectF(330, 50, 440, 70)),
            // 第 14 行：本地把「ll」错认成完全不相似的「??」
            new TableMarkdownBuilder.OcrTextBox("14", new TableMarkdownBuilder.RectF(10, 90, 32, 110)),
            new TableMarkdownBuilder.OcrTextBox("??", new TableMarkdownBuilder.RectF(90, 90, 110, 110)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 90, 270, 110)),
            new TableMarkdownBuilder.OcrTextBox("13125645689", new TableMarkdownBuilder.RectF(330, 90, 440, 110)),
            // 第 15 行：本地完全漏检「yxl」
            new TableMarkdownBuilder.OcrTextBox("15", new TableMarkdownBuilder.RectF(10, 130, 32, 150)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 130, 270, 150)),
            new TableMarkdownBuilder.OcrTextBox("18000008000", new TableMarkdownBuilder.RectF(330, 130, 440, 150)),
            // 第 19 行
            new TableMarkdownBuilder.OcrTextBox("19", new TableMarkdownBuilder.RectF(10, 170, 32, 190)),
            new TableMarkdownBuilder.OcrTextBox("dsq", new TableMarkdownBuilder.RectF(90, 170, 125, 190)),
            new TableMarkdownBuilder.OcrTextBox("管理员", new TableMarkdownBuilder.RectF(210, 170, 270, 190)),
            new TableMarkdownBuilder.OcrTextBox("13123132111", new TableMarkdownBuilder.RectF(330, 170, 440, 190)),
        };

        string? result = HybridSpatialLayoutAligner.AlignAndFormat(cloudWords, localBoxes);
        Assert.NotNull(result);
        var rows = result!.Split('\n');
        Assert.Equal(5, rows.Length);
        Assert.Equal("序号   用户名   角色   联系方式", rows[0]);
        Assert.Equal("9   dsq11   管理员   13123564653", rows[1]);
        Assert.Equal("14   ll   管理员   13125645689", rows[2]);
        Assert.Equal("15   yxl   管理员   18000008000", rows[3]);
        Assert.Equal("19   dsq   管理员   13123132111", rows[4]);
    }
}

public class OfflineModelManagerTests
{
    [Theory]
    [InlineData(null, OfflineModelManager.TierV5Mobile)]
    [InlineData("v5-mobile", OfflineModelManager.TierV5Mobile)]
    [InlineData("v5-server", OfflineModelManager.TierV5Server)]
    [InlineData("server", OfflineModelManager.TierV5Server)]
    [InlineData("tiny", OfflineModelManager.TierV6Tiny)]
    [InlineData("small", OfflineModelManager.TierV6Small)]
    [InlineData("medium", OfflineModelManager.TierV6Medium)]
    [InlineData("v6-medium", OfflineModelManager.TierV6Medium)]
    public void NormalizeTier_MapsAllSupportedTiersAndAliases(string? input, string expected)
    {
        Assert.Equal(expected, OfflineModelManager.NormalizeTier(input));
    }

    [Fact]
    public void GetFileSpecs_V5Server_KeepsV4TightDetAndUpgradesToV5ServerRec()
    {
        var specs = OfflineModelManager.GetFileSpecs(OfflineModelManager.TierV5Server);
        Assert.Equal(4, specs.Count);
        Assert.Equal("ch_PP-OCRv4_det_mobile.onnx", specs[0].FileName);
        Assert.Equal("ch_PP-OCRv5_rec_server.onnx", specs[1].FileName);
        Assert.Contains("ch_PP-OCRv5_rec_server/ppocrv5_dict.txt", specs[2].Url);
    }

    [Fact]
    public void GetFileSpecs_V6Medium_HasDedicatedMediumModelsAndDict()
    {
        var specs = OfflineModelManager.GetFileSpecs(OfflineModelManager.TierV6Medium);
        Assert.Equal(4, specs.Count);
        Assert.Equal("PP-OCRv6_det_medium.onnx", specs[0].FileName);
        Assert.Equal("PP-OCRv6_rec_medium.onnx", specs[1].FileName);
        Assert.Contains("PP-OCRv6_rec_medium/ppocrv6_dict.txt", specs[2].Url);
    }

    [Fact]
    public void TierDirectories_AreIsolatedAcrossAllFiveTiers()
    {
        var dirs = new[]
        {
            OfflineModelManager.GetTierDirectory(OfflineModelManager.TierV5Mobile),
            OfflineModelManager.GetTierDirectory(OfflineModelManager.TierV5Server),
            OfflineModelManager.GetTierDirectory(OfflineModelManager.TierV6Tiny),
            OfflineModelManager.GetTierDirectory(OfflineModelManager.TierV6Small),
            OfflineModelManager.GetTierDirectory(OfflineModelManager.TierV6Medium),
        };
        Assert.Equal(5, dirs.Distinct().Count());
    }
}

public class AppUpdateServiceTests
{
    [Theory]
    [InlineData("v6.25", "6.24.0", true)]
    [InlineData("v6.24.1", "6.24.0", true)]
    [InlineData("v6.10", "6.9.0", true)]
    [InlineData("v6.24", "6.24.0", false)]
    [InlineData("v6.23", "6.24.0", false)]
    [InlineData("v6.25.0-beta1", "6.24.0", true)]
    [InlineData("invalid", "6.24.0", false)]
    public void IsNewerVersion_ComparesNumerically(string latest, string current, bool expected)
    {
        Assert.Equal(expected, AppUpdateService.IsNewerVersion(latest, current));
    }

    [Fact]
    public void SelectBestZipAsset_PrefersBabelLensX64Zip()
    {
        const string json = """
        [
          { "name": "source.tar.gz", "browser_download_url": "https://example.com/src.tar.gz", "size": 1000 },
          { "name": "OcrTranslator_arm64.zip", "browser_download_url": "https://example.com/arm64.zip", "size": 2000 },
          { "name": "BabelLens_v6.25_x64.zip", "browser_download_url": "https://example.com/x64.zip", "size": 39000000 }
        ]
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var (url, name, size) = AppUpdateService.SelectBestZipAsset(doc.RootElement);
        Assert.Equal("https://example.com/x64.zip", url);
        Assert.Equal("BabelLens_v6.25_x64.zip", name);
        Assert.Equal(39000000, size);
    }
}
