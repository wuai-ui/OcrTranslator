using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OcrTranslator.Abstractions;

namespace OcrTranslator.Services;

/// <summary>
/// 百度云 OAuth Token 提供者：OCR 与语音两套 Token 分别缓存，
/// SemaphoreSlim + double-check 防止并发重复鉴权。
/// 从 v3 BaiduApi 的 token 逻辑原样搬迁。
/// </summary>
public sealed class BaiduTokenProvider : IBaiduTokenProvider
{
    private readonly IHttpClientFactory _httpFactory;

    public BaiduTokenProvider(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    private volatile string _ocrApiKey = "";
    private volatile string _ocrSecretKey = "";
    private volatile string _voiceApiKey = "";
    private volatile string _voiceSecretKey = "";

    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private volatile string? _ocrAccessToken;
    private long _ocrTokenExpireTicks;

    private readonly SemaphoreSlim _voiceLock = new(1, 1);
    private volatile string? _voiceAccessToken;
    private long _voiceTokenExpireTicks;

    public void InvalidateOcrToken()
    {
        _ocrAccessToken = null;
        Interlocked.Exchange(ref _ocrTokenExpireTicks, 0);
    }

    public void InvalidateVoiceToken()
    {
        _voiceAccessToken = null;
        Interlocked.Exchange(ref _voiceTokenExpireTicks, 0);
    }

    /// <summary>密钥热更新：任一密钥变化时清空对应缓存 Token 引发重新鉴权（含 SecretKey，否则改密钥要等 29 天过期才生效）。</summary>
    public void UpdateCredentials(string ocrApiKey, string ocrSecretKey, string voiceApiKey, string voiceSecretKey)
    {
        if (_ocrApiKey != ocrApiKey || _ocrSecretKey != ocrSecretKey)
            InvalidateOcrToken();
        if (_voiceApiKey != voiceApiKey || _voiceSecretKey != voiceSecretKey)
            InvalidateVoiceToken();
        _ocrApiKey = ocrApiKey;
        _ocrSecretKey = ocrSecretKey;
        _voiceApiKey = voiceApiKey;
        _voiceSecretKey = voiceSecretKey;
    }

    /// <summary>应用启动后后台静默预热 Token 与 TLS 连接池，失败静默忽略。</summary>
    public async Task WarmupAsync(CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_ocrApiKey) && !string.IsNullOrWhiteSpace(_ocrSecretKey))
                await GetOcrTokenAsync(ct);
            if (!string.IsNullOrWhiteSpace(_voiceApiKey) && !string.IsNullOrWhiteSpace(_voiceSecretKey))
                await GetVoiceTokenAsync(ct);
            Logger.Info("Token", "后台 Token 与连接池预热完成");
        }
        catch (Exception ex)
        {
            Logger.Warn("Token", $"后台预热跳过: {ex.Message}");
        }
    }

    public async Task<string> GetVoiceTokenAsync(CancellationToken ct = default)
    {
        string apiKey = _voiceApiKey;
        string secretKey = _voiceSecretKey;
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(secretKey))
            throw new Exception("请先在控制中心 (设置) 中配置 语音TTS API Key");

        string? cached = _voiceAccessToken;
        if (!string.IsNullOrEmpty(cached) && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _voiceTokenExpireTicks))
            return cached;

        await _voiceLock.WaitAsync(ct);
        try
        {
            cached = _voiceAccessToken;
            if (!string.IsNullOrEmpty(cached) && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _voiceTokenExpireTicks))
                return cached;

            string token = await FetchTokenAsync(apiKey, secretKey, "Voice", ct);
            _voiceAccessToken = token;
            Interlocked.Exchange(ref _voiceTokenExpireTicks, DateTimeOffset.UtcNow.AddDays(29).UtcTicks);
            return token;
        }
        finally { _voiceLock.Release(); }
    }

    public async Task<string> GetOcrTokenAsync(CancellationToken ct = default)
    {
        string apiKey = _ocrApiKey;
        string secretKey = _ocrSecretKey;
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(secretKey))
            throw new Exception("请先在控制中心 (设置) 中配置 OCR API Key");

        string? cached = _ocrAccessToken;
        if (!string.IsNullOrEmpty(cached) && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _ocrTokenExpireTicks))
            return cached;

        await _ocrLock.WaitAsync(ct);
        try
        {
            cached = _ocrAccessToken;
            if (!string.IsNullOrEmpty(cached) && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _ocrTokenExpireTicks))
                return cached;

            string token = await FetchTokenAsync(apiKey, secretKey, "OCR", ct);
            _ocrAccessToken = token;
            Interlocked.Exchange(ref _ocrTokenExpireTicks, DateTimeOffset.UtcNow.AddDays(29).UtcTicks);
            return token;
        }
        finally { _ocrLock.Release(); }
    }

    private async Task<string> FetchTokenAsync(string apiKey, string secretKey, string label, CancellationToken ct)
    {
        string url = $"https://aip.baidubce.com/oauth/2.0/token?grant_type=client_credentials&client_id={Uri.EscapeDataString(apiKey)}&client_secret={Uri.EscapeDataString(secretKey)}";
        var client = _httpFactory.CreateClient("baidu-token");
        using var response = await client.PostAsync(url, null, ct);
        string jsonStr = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode && !jsonStr.TrimStart().StartsWith('{'))
            throw new Exception($"获取 {label} Token 失败 (HTTP {(int)response.StatusCode})");

        using var doc = JsonDocument.Parse(jsonStr);
        if (doc.RootElement.TryGetProperty("access_token", out var tokenProp))
        {
            string? val = tokenProp.GetString();
            if (!string.IsNullOrEmpty(val)) return val;
        }

        string desc = doc.RootElement.TryGetProperty("error_description", out var d) ? $" ({d.GetString()})" : "";
        throw new Exception($"获取 {label} Token 失败{desc}，请检查控制中心里的密钥是否正确");
    }
}
