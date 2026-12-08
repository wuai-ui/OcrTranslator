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
    public void MixedText_PrefersMajority()
    {
        // 英文多于中文 → 译为中文
        Assert.Equal("zh", LanguageDetector.TranslateTarget("hello world 你好"));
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
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("你好", Top: 10, Left: 10, Height: 20),
            new OcrLayoutFormatter.TextBoxLine("世界", Top: 14, Left: 80, Height: 20),
        };
        Assert.Equal("你好世界", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void SameVisualLine_EnglishPiecesJoinWithSpace()
    {
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("Hello", Top: 10, Left: 10, Height: 20),
            new OcrLayoutFormatter.TextBoxLine("World", Top: 12, Left: 90, Height: 20),
        };
        Assert.Equal("Hello World", OcrLayoutFormatter.Format(lines));
    }

    [Fact]
    public void DifferentLines_SeparatedByNewline()
    {
        var lines = new[]
        {
            new OcrLayoutFormatter.TextBoxLine("Line 2", Top: 50, Left: 10, Height: 20),
            new OcrLayoutFormatter.TextBoxLine("Line 1", Top: 10, Left: 10, Height: 20),
        };
        Assert.Equal("Line 1\nLine 2", OcrLayoutFormatter.Format(lines));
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
}
