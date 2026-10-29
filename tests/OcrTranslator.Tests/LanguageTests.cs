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
{
    [Fact]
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
