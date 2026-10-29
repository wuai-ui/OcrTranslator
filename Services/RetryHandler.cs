using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OcrTranslator.Services;

/// <summary>
/// HTTP 重试处理器：对网络异常、5xx、408、429 做指数退避重试（最多 2 次）。
/// 请求内容会被缓冲以支持重发（本项目请求体均为小型表单/Base64）。
/// </summary>
public sealed class RetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // 缓冲请求体，确保可重发
        byte[]? body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(ct);

        for (int attempt = 0; ; attempt++)
        {
            using var attemptRequest = CloneRequest(request, body);
            try
            {
                var response = await base.SendAsync(attemptRequest, ct);
                if (attempt < MaxRetries && IsTransient(response.StatusCode))
                {
                    Logger.Warn("Http", $"请求返回 {(int)response.StatusCode}，第 {attempt + 1} 次重试");
                    response.Dispose();
                    await Task.Delay(Backoff(attempt), ct);
                    continue;
                }
                return response;
            }
            catch (HttpRequestException ex) when (attempt < MaxRetries)
            {
                Logger.Warn("Http", $"网络异常，第 {attempt + 1} 次重试: {ex.Message}");
                await Task.Delay(Backoff(attempt), ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < MaxRetries)
            {
                Logger.Warn("Http", $"请求超时，第 {attempt + 1} 次重试");
                await Task.Delay(Backoff(attempt), ct);
            }
        }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(300 * Math.Pow(2, attempt));

    private static bool IsTransient(HttpStatusCode code)
        => (int)code >= 500 || code == HttpStatusCode.RequestTimeout || (int)code == 429;

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source, byte[]? body)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri) { Version = source.Version };
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (body != null)
        {
            clone.Content = new ByteArrayContent(body);
            if (source.Content != null)
                foreach (var header in source.Content.Headers)
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }
}
