namespace OcrTranslator.Services;

/// <summary>
/// 强类型配置访问层：包装 AppSettings，提供语义化属性。
/// 单例，每次读取走 AppSettings 内存缓存。
/// </summary>
public sealed class SettingsService
{
    // ── 引擎路由与离线 OCR / OpenAI 兼容配置 ────────────────
    /// <summary>OCR 引擎：auto（智能：通用优先本地已下模型，结构化走百度，无密钥兜底系统离线）/ rapid（PP-OCRv6 离线）/ baidu / windows。</summary>
    public string OcrProvider { get => AppSettings.GetString("OcrProvider", "auto") ?? "auto"; set => AppSettings.Set("OcrProvider", value); }

    /// <summary>离线 OCR 模型档位：v5-mobile（~20MB，实测 ~114ms 极速推荐）/ v6-small（~31MB，50 语高精度）。</summary>
    public string OfflineOcrTier
    {
        get => OfflineModelManager.NormalizeTier(AppSettings.GetString("OfflineOcrTier", OfflineModelManager.TierV5Mobile));
        set => AppSettings.Set("OfflineOcrTier", OfflineModelManager.NormalizeTier(value));
    }

    /// <summary>翻译引擎：baidu / openai（支持本地 Ollama 或任意云端 OpenAI 兼容 API）。</summary>
    public string TranslateProvider { get => AppSettings.GetString("TranslateProvider", "baidu") ?? "baidu"; set => AppSettings.Set("TranslateProvider", value); }

    public string OpenAiBaseUrl { get => AppSettings.GetString("OpenAiBaseUrl", "http://127.0.0.1:11434/v1") ?? "http://127.0.0.1:11434/v1"; set => AppSettings.Set("OpenAiBaseUrl", value); }
    public string OpenAiApiKey { get => AppSettings.GetSecret("OpenAiApiKey"); set => AppSettings.SetSecret("OpenAiApiKey", value); }
    public string OpenAiModel { get => AppSettings.GetString("OpenAiModel", "deepseek-flash") ?? "deepseek-flash"; set => AppSettings.Set("OpenAiModel", value); }
    public string OpenAiVisionModel { get => AppSettings.GetString("OpenAiVisionModel", "") ?? ""; set => AppSettings.Set("OpenAiVisionModel", value); }

    // ── 百度 API 凭证（DPAPI 本机用户级加密，自动兼容旧明文） ──
    public string OcrApiKey { get => AppSettings.GetSecret("OcrApiKey"); set => AppSettings.SetSecret("OcrApiKey", value); }
    public string OcrSecretKey { get => AppSettings.GetSecret("OcrSecretKey"); set => AppSettings.SetSecret("OcrSecretKey", value); }
    public string VoiceApiKey { get => AppSettings.GetSecret("VoiceApiKey"); set => AppSettings.SetSecret("VoiceApiKey", value); }
    public string VoiceSecretKey { get => AppSettings.GetSecret("VoiceSecretKey"); set => AppSettings.SetSecret("VoiceSecretKey", value); }
    public string TransAppId { get => AppSettings.GetSecret("TransAppId"); set => AppSettings.SetSecret("TransAppId", value); }
    public string TransSecretKey { get => AppSettings.GetSecret("TransSecretKey"); set => AppSettings.SetSecret("TransSecretKey", value); }

    // ── 翻译行为 ──────────────────────────────────────────────
    public bool AutoTranslate { get => AppSettings.GetBool("AutoTranslate", true); set => AppSettings.Set("AutoTranslate", value); }

    // ── OCR 行为 ──────────────────────────────────────────────
    /// <summary>OCR 完成后聚焦原文框（便于立即 Ctrl+C）；默认关闭，焦点落不可见焦点池，无光标。</summary>
    public bool OcrFocusOriginal { get => AppSettings.GetBool("OcrFocusOriginal", false); set => AppSettings.Set("OcrFocusOriginal", value); }

    // ── 热键 ─────────────────────────────────────────────────
    public string OcrHotkey { get => AppSettings.GetString("OcrHotkey", "Shift+S") ?? "Shift+S"; set => AppSettings.Set("OcrHotkey", value); }
    public string TranslateHotkey { get => AppSettings.GetString("TranslateHotkey", "Shift+F") ?? "Shift+F"; set => AppSettings.Set("TranslateHotkey", value); }

    // ── 主题 ─────────────────────────────────────────────────
    public string Theme { get => AppSettings.GetString("Theme", "System") ?? "System"; set => AppSettings.Set("Theme", value); }

    // ── 选中状态记忆 ─────────────────────────────────────────
    public int SelectedMode { get => AppSettings.GetInt("SelectedMode", 1); set => AppSettings.Set("SelectedMode", value); }
    public int SelectedSpeechTarget { get => AppSettings.GetInt("SelectedSpeechTarget", 0); set => AppSettings.Set("SelectedSpeechTarget", value); }
    public int SelectedTtsProtocol { get => AppSettings.GetInt("SelectedTtsProtocol", 0); set => AppSettings.Set("SelectedTtsProtocol", value); }
    public int SelectedVoiceCategory { get => AppSettings.GetInt("SelectedVoiceCategory", 0); set => AppSettings.Set("SelectedVoiceCategory", value); }
    public int SelectedVoice { get => AppSettings.GetInt("SelectedVoice", 0); set => AppSettings.Set("SelectedVoice", value); }

    // ── OCR 模式 / 字体 显隐开关 ─────────────────────────────
    public bool IsModeShown(string modeName) => AppSettings.GetBool($"ShowMode_{modeName}", true);
    public void SetModeShown(string modeName, bool shown) => AppSettings.Set($"ShowMode_{modeName}", shown);
    public bool IsFontShown(string fontName) => AppSettings.GetBool($"ShowFont_{fontName}", true);
    public void SetFontShown(string fontName, bool shown) => AppSettings.Set($"ShowFont_{fontName}", shown);

    // ── 默认 OCR 识别模式（百度云端专用）与本地离线子模式解耦，避免切换引擎时互相覆盖 ──
    public string DefaultOcrMode { get => AppSettings.GetString("DefaultOcrMode", "通用-含位置") ?? "通用-含位置"; set => AppSettings.Set("DefaultOcrMode", value); }
    public string OfflineSubMode { get => AppSettings.GetString("OfflineSubMode", "general") ?? "general"; set => AppSettings.Set("OfflineSubMode", value); }
    /// <summary>百度无坐标接口（通用-标准/高精-标准等）是否借用本地离线 2D 空间坐标进行同行排版；关闭则按百度默认输出。</summary>
    public bool BaiduUseOfflineLayout { get => AppSettings.GetBool("BaiduUseOfflineLayout", false); set => AppSettings.Set("BaiduUseOfflineLayout", value); }

    // ── 双栏字体持久化（默认鸿蒙黑体，清晰饱满；未安装时自动兜底 MiSans / Noto Sans SC / 雅黑） ──
    public string OriginalFont { get => AppSettings.GetString("OriginalFont", "HarmonyOS Sans SC") ?? "HarmonyOS Sans SC"; set => AppSettings.Set("OriginalFont", value); }
    public string TranslatedFont { get => AppSettings.GetString("TranslatedFont", "HarmonyOS Sans SC") ?? "HarmonyOS Sans SC"; set => AppSettings.Set("TranslatedFont", value); }

    /// <summary>凭证是否已配置（用于首次启动引导）。</summary>
    public bool HasOcrCredentials => !string.IsNullOrWhiteSpace(OcrApiKey) && !string.IsNullOrWhiteSpace(OcrSecretKey);
    public bool HasTranslateCredentials => !string.IsNullOrWhiteSpace(TransAppId) && !string.IsNullOrWhiteSpace(TransSecretKey);
}
