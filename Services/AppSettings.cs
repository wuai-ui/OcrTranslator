using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OcrTranslator.Platform.Win32;

namespace OcrTranslator.Services;

/// <summary>
/// 基于 JSON 文件的本地配置存储，替代 ApplicationData.Current.LocalSettings
/// 兼容 WindowsPackageType=None（未打包模式）。
/// 配置路径：%LOCALAPPDATA%\GeekOCR_v4\settings.json（v4 独立，与 v3 隔离）
/// </summary>
public static class AppSettings
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeekOCR_v4");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private static Dictionary<string, JsonElement>? _cache;
    private static readonly object _lock = new();
    private static int _batchDepth; // 批量更新嵌套计数：>0 时只改内存不写盘，归零时一次性落盘

    private static Dictionary<string, JsonElement> Load()
    {
        if (_cache != null) return _cache;

        lock (_lock)
        {
            if (_cache != null) return _cache;

            _cache = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath);
                    var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                    if (doc != null)
                    {
                        foreach (var kvp in doc)
                            _cache[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("AppSettings", $"配置文件读取失败，使用默认值: {ex.Message}");
            }
            return _cache;
        }
    }

    private static void Save()
    {
        if (_batchDepth > 0) return; // 批量模式下延迟写盘
        lock (_lock) // 与 Set 的变更互斥，序列化期间 _cache 不被并发修改
        {
            try
            {
                if (!Directory.Exists(SettingsDir))
                    Directory.CreateDirectory(SettingsDir);

                var options = new JsonSerializerOptions { WriteIndented = true };
                var json = JsonSerializer.Serialize(_cache, options);
                // 原子写盘：先写临时文件再替换，避免异常退出/断电损坏 settings.json
                string tmpPath = SettingsPath + ".tmp";
                File.WriteAllText(tmpPath, json, Encoding.UTF8);
                File.Move(tmpPath, SettingsPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Logger.Error("AppSettings", $"配置文件写入失败: {ex.Message}");
            }
        }
    }

    public static string? GetString(string key, string? defaultValue = null)
    {
        var dict = Load();
        if (dict.TryGetValue(key, out var element))
        {
            if (element.ValueKind == JsonValueKind.String)
                return element.GetString();
            return element.ToString();
        }
        return defaultValue;
    }

    public static bool GetBool(string key, bool defaultValue = true)
    {
        var dict = Load();
        if (dict.TryGetValue(key, out var element))
        {
            if (element.ValueKind == JsonValueKind.True) return true;
            if (element.ValueKind == JsonValueKind.False) return false;
        }
        return defaultValue;
    }

    public static int GetInt(string key, int defaultValue = 0)
    {
        var dict = Load();
        if (dict.TryGetValue(key, out var element))
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int val))
                return val;
        }
        return defaultValue;
    }

    public static void Set(string key, string? value)
    {
        lock (_lock)
        {
            var dict = Load();
            dict[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    public static void Set(string key, bool value)
    {
        lock (_lock)
        {
            var dict = Load();
            dict[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    public static void Set(string key, int value)
    {
        lock (_lock)
        {
            var dict = Load();
            dict[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    public static bool ContainsKey(string key)
    {
        return Load().ContainsKey(key);
    }

    /// <summary>开启批量更新：期间所有 Set 只改内存不写盘，避免大量 Set 频繁 IO（如保存字体列表）。</summary>
    public static void BeginBatch() { _batchDepth++; }

    /// <summary>结束批量模式（支持嵌套，最外层结束时一次性写盘）。</summary>
    public static void EndBatch() { if (_batchDepth > 0 && --_batchDepth == 0) Save(); }

    // ── DPAPI 敏感字段加解密（向后兼容旧明文） ────────────────
    private const string DpapiPrefix = "dpapi:";
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    /// <summary>
    /// 读取敏感配置：若为 dpapi: 前缀则用当前 Windows 用户凭证解密，
    /// 否则兼容直接返回旧版明文（下次保存时会自动升级为密文）。
    /// </summary>
    public static string GetSecret(string key)
    {
        string raw = GetString(key, "") ?? "";
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            return raw;

        try
        {
            byte[] cipher = Convert.FromBase64String(raw[DpapiPrefix.Length..]);
            byte[]? plain = UnprotectBytes(cipher);
            return plain == null ? "" : Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            Logger.Warn("AppSettings", $"密钥 {key} 解密失败（可能更换了系统用户），将视为空: {ex.Message}");
            return "";
        }
    }

    /// <summary>写入敏感配置：使用当前 Windows 用户 DPAPI 加密后落盘。</summary>
    public static void SetSecret(string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Set(key, "");
            return;
        }
        try
        {
            byte[] plain = Encoding.UTF8.GetBytes(value);
            byte[]? cipher = ProtectBytes(plain);
            if (cipher != null)
            {
                Set(key, DpapiPrefix + Convert.ToBase64String(cipher));
                return;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("AppSettings", $"密钥 {key} DPAPI 加密失败，回退保存: {ex.Message}");
        }
        Set(key, value);
    }

    private static byte[]? ProtectBytes(byte[] plain)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(plain.Length);
        NativeMethods.DATA_BLOB outBlob = default;
        try
        {
            Marshal.Copy(plain, 0, inPtr, plain.Length);
            var inBlob = new NativeMethods.DATA_BLOB { cbData = plain.Length, pbData = inPtr };
            if (!NativeMethods.CryptProtectData(ref inBlob, "OcrTranslator", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                return null;
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != IntPtr.Zero) NativeMethods.LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? UnprotectBytes(byte[] cipher)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(cipher.Length);
        NativeMethods.DATA_BLOB outBlob = default;
        try
        {
            Marshal.Copy(cipher, 0, inPtr, cipher.Length);
            var inBlob = new NativeMethods.DATA_BLOB { cbData = cipher.Length, pbData = inPtr };
            if (!NativeMethods.CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                return null;
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != IntPtr.Zero) NativeMethods.LocalFree(outBlob.pbData);
        }
    }
}
