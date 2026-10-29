using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using OcrTranslator.Models;
using OcrTranslator.Services;

namespace OcrTranslator.ViewModels;

/// <summary>设置页数据：OCR 模式与字体显隐列表（虚拟化展示 + 搜索过滤）。</summary>
public partial class SettingsViewModel : ObservableObject
{
    public ObservableCollection<ModeToggleItem> Modes { get; } = new();
    public ObservableCollection<ModeToggleItem> VisibleModes { get; } = new();
    public ObservableCollection<FontToggleItem> AllFonts { get; } = new();
    public ObservableCollection<FontToggleItem> VisibleFonts { get; } = new();

    [ObservableProperty] public partial string FontSearch { get; set; }

    public SettingsViewModel() => FontSearch = string.Empty;

    /// <summary>从配置加载模式与字体列表。</summary>
    public void Load(SettingsService settings, System.Collections.Generic.IEnumerable<string> fontNames)
    {
        Modes.Clear();
        foreach (var mode in OcrModes.All)
            Modes.Add(new ModeToggleItem(mode.DisplayName, mode.ApiPath, mode.Quota, settings.IsModeShown(mode.DisplayName)));
        ApplyModeFilter();

        AllFonts.Clear();
        foreach (var name in fontNames)
            AllFonts.Add(new FontToggleItem(name, settings.IsFontShown(name)));
        ApplyFontFilter();
    }

    public void ApplyModeFilter()
    {
        VisibleModes.Clear();
        foreach (var m in Modes) VisibleModes.Add(m);
    }

    public void ApplyFontFilter()
    {
        VisibleFonts.Clear();
        var keyword = FontSearch?.Trim() ?? "";
        foreach (var f in AllFonts)
            if (keyword.Length == 0 || f.Name.Contains(keyword, System.StringComparison.OrdinalIgnoreCase))
                VisibleFonts.Add(f);
    }

    /// <summary>把显隐开关写回配置（调用方负责 BeginBatch/EndBatch）。</summary>
    public void SaveToggles(SettingsService settings)
    {
        foreach (var m in Modes) settings.SetModeShown(m.Name, m.IsShown);
        foreach (var f in AllFonts) settings.SetFontShown(f.Name, f.IsShown);
    }
}

/// <summary>OCR 模式开关项。</summary>
public sealed partial class ModeToggleItem : ObservableObject
{
    public string Name { get; }
    public string ApiPath { get; }
    public string Quota { get; }

    [ObservableProperty] public partial bool IsShown { get; set; }

    public ModeToggleItem(string name, string apiPath, string quota, bool isShown)
    {
        Name = name;
        ApiPath = apiPath;
        Quota = quota;
        IsShown = isShown;
    }
}

/// <summary>字体开关项。</summary>
public sealed partial class FontToggleItem : ObservableObject
{
    public string Name { get; }

    [ObservableProperty] public partial bool IsShown { get; set; }

    public FontToggleItem(string name, bool isShown)
    {
        Name = name;
        IsShown = isShown;
    }
}
