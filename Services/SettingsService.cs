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

    /// <summary>离线 OCR 模型档位：v5-mobile（~20MB 默认推荐）/ v5-server（~83MB 顶配识别）/ v6-tiny / v6-small / v6-medium（~138MB 50语顶配）。</summary>
    public string OfflineOcrTier
    {
        get => OfflineModelManager.NormalizeTier(AppSettings.GetString("OfflineOcrTier", OfflineModelManager.TierV5Mobile));
        set => AppSettings.Set("OfflineOcrTier", OfflineModelManager.NormalizeTier(value));
    }

    /// <summary>本地离线推理硬件加速策略：auto（独显自动 GPU · 无独显走 CPU）/ gpu（优先 GPU）/ cpu（仅 CPU）。</summary>
    public string OfflineAccelMode
    {
        get => HardwareAccelerationService.NormalizeMode(AppSettings.GetString("OfflineAccelMode", HardwareAccelerationService.ModeAuto));
        set => AppSettings.Set("OfflineAccelMode", HardwareAccelerationService.NormalizeMode(value));
    }

    /// <summary>翻译引擎：baidu / openai（支持本地 Ollama 或任意云端 OpenAI 兼容 API）。</summary>
    public string TranslateProvider { get => AppSettings.GetString("TranslateProvider", "baidu") ?? "baidu"; set => AppSettings.Set("TranslateProvider", value); }

    public string OpenAiBaseUrl { get => AppSettings.GetString("OpenAiBaseUrl", "http://127.0.0.1:11434/v1") ?? "http://127.0.0.1:11434/v1"; set => AppSettings.Set("OpenAiBaseUrl", value); }
    public string OpenAiApiKey { get => AppSettings.GetSecret("OpenAiApiKey"); set => AppSettings.SetSecret("OpenAiApiKey", value); }
    public string OpenAiModel { get => AppSettings.GetString("OpenAiModel", "deepseek-flash") ?? "deepseek-flash"; set => AppSettings.Set("OpenAiModel", value); }
    public string OpenAiVisionModel { get => AppSettings.GetString("OpenAiVisionModel", "") ?? ""; set => AppSettings.Set("OpenAiVisionModel", value); }
    /// <summary>视觉模型独立 Base URL（可选，留空复用上方翻译 Base URL；便于翻译走云端而视觉 OCR 单独走本地 Ollama 独显）。</summary>
    public string OpenAiVisionBaseUrl { get => AppSettings.GetString("OpenAiVisionBaseUrl", "") ?? ""; set => AppSettings.Set("OpenAiVisionBaseUrl", value); }

    // ── 百度 API 凭证（DPAPI 本机用户级加密，自动兼容旧明文） ──
    public string OcrApiKey { get => AppSettings.GetSecret("OcrApiKey"); set => AppSettings.SetSecret("OcrApiKey", value); }
    public string OcrSecretKey { get => AppSettings.GetSecret("OcrSecretKey"); set => AppSettings.SetSecret("OcrSecretKey", value); }
    public string VoiceApiKey { get => AppSettings.GetSecret("VoiceApiKey"); set => AppSettings.SetSecret("VoiceApiKey", value); }
    public string VoiceSecretKey { get => AppSettings.GetSecret("VoiceSecretKey"); set => AppSettings.SetSecret("VoiceSecretKey", value); }
    public string TransAppId { get => AppSettings.GetSecret("TransAppId"); set => AppSettings.SetSecret("TransAppId", value); }
    public string TransSecretKey { get => AppSettings.GetSecret("TransSecretKey"); set => AppSettings.SetSecret("TransSecretKey", value); }

    // ── 自动更新 ──────────────────────────────────────────────
    /// <summary>启动时静默联网检查 GitHub 最新版本（默认开启，仅发现新版时温和提示）。</summary>
    public bool AutoCheckUpdate { get => AppSettings.GetBool("AutoCheckUpdate", true); set => AppSettings.Set("AutoCheckUpdate", value); }
    /// <summary>用户忽略或已提示过的远端版本号，避免同一版本反复打扰。</summary>
    public string LastIgnoredUpdateTag { get => AppSettings.GetString("LastIgnoredUpdateTag", "") ?? ""; set => AppSettings.Set("LastIgnoredUpdateTag", value); }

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

    // ── 双栏字体与字号持久化（默认 Segoe UI Variable Text + Microsoft YaHei UI，96 DPI 极锐清晰无晕光） ──
    public const string DefaultCrispFont = "Segoe UI Variable Text";

    public string OriginalFont { get => AppSettings.GetString("OriginalFont", DefaultCrispFont) ?? DefaultCrispFont; set => AppSettings.Set("OriginalFont", value); }
    public string TranslatedFont { get => AppSettings.GetString("TranslatedFont", DefaultCrispFont) ?? DefaultCrispFont; set => AppSettings.Set("TranslatedFont", value); }

    /// <summary>正文编辑器字号（严格整数 12..24，默认 15，避免 96 DPI 下小数字号亚像素模糊）。</summary>
    public int EditorFontSize
    {
        get => System.Math.Clamp(AppSettings.GetInt("EditorFontSize", 15), 12, 24);
        set => AppSettings.Set("EditorFontSize", System.Math.Clamp(value, 12, 24));
    }

    /// <summary>一次性将 v6.23 旧版默认字体（无 96 DPI Hinting 的 HarmonyOS/Noto）平滑迁移至清晰锐利默认，之后严格尊重用户自选。</summary>
    public void EnsureCrispFontMigration()
    {
        if (AppSettings.GetBool("FontClarityMigratedV624", false)) return;
        AppSettings.BeginBatch();
        string orig = OriginalFont;
        string trans = TranslatedFont;
        if (orig is "HarmonyOS Sans SC" or "Noto Sans SC" or "MiSans")
            OriginalFont = DefaultCrispFont;
        if (trans is "HarmonyOS Sans SC" or "Noto Sans SC" or "MiSans")
            TranslatedFont = DefaultCrispFont;
        AppSettings.Set("FontClarityMigratedV624", true);
        AppSettings.EndBatch();
    }

    /// <summary>凭证是否已配置（用于首次启动引导）。</summary>
    public bool HasOcrCredentials => !string.IsNullOrWhiteSpace(OcrApiKey) && !string.IsNullOrWhiteSpace(OcrSecretKey);
    public bool HasTranslateCredentials => !string.IsNullOrWhiteSpace(TransAppId) && !string.IsNullOrWhiteSpace(TransSecretKey);
}
