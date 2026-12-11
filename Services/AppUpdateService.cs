using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OcrTranslator.Services;

/// <summary>
/// GitHub Releases 联网自动更新服务（零第三方依赖 · 支持便携目录热替换重启）：
/// 1. 优先调用 GitHub Releases API；遭遇未登录 403 限流时自动回退至 releases/latest 重定向探测；
/// 2. 严格使用 System.Version 数值对比，避免字符串比较误判；
/// 3. 流式下载 zip + 大小与 Zip 结构校验（确认含 OcrTranslator.exe）+ 独立 staging 解压；
/// 4. 生成短生命周期 PowerShell 脚本等待本进程退出后覆盖安装目录并自动拉起新版，用户配置/密钥/模型留在 %LOCALAPPDATA% 零丢失。
/// </summary>
public sealed class AppUpdateService
{
    public const string RepoOwner = "wuai-ui";
    public const string RepoName = "OcrTranslator";
    public const string RepoUrl = "https://github.com/wuai-ui/OcrTranslator";
    public const string IssuesUrl = "https://github.com/wuai-ui/OcrTranslator/issues";
    public const string ReleasesUrl = "https://github.com/wuai-ui/OcrTranslator/releases";
    private const string LatestApiUrl = "https://api.github.com/repos/wuai-ui/OcrTranslator/releases/latest";
    private const string LatestPageUrl = "https://github.com/wuai-ui/OcrTranslator/releases/latest";

    private readonly IHttpClientFactory _httpFactory;

    public AppUpdateService(IHttpClientFactory httpFactory) => _httpFactory = httpFactory;

    public sealed record UpdateCheckResult(
        bool HasUpdate,
        string CurrentVersion,
        string LatestTag,
        string LatestVersion,
        string ReleaseName,
        string ReleaseNotes,
        string HtmlUrl,
        string? DownloadUrl,
        string? AssetName,
        long AssetSizeBytes);

    public sealed record DownloadProgressInfo(int Percent, long DownloadedBytes, long TotalBytes, string StatusText);

    /// <summary>获取当前运行程序集版本号（例如 "6.24.0"）。</summary>
    public static string GetCurrentVersionString()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver == null) return "6.24.0";
        return ver.Build >= 0 ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : $"{ver.Major}.{ver.Minor}.0";
    }

    /// <summary>将 "v6.24" / "6.24.1" / "v6.24.0-beta" 规范化解析为可精确数值比较的 Version。</summary>
    public static Version? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = raw.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];
        int dash = cleaned.IndexOfAny(['-', '+', ' ']);
        if (dash > 0) cleaned = cleaned[..dash];

        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 4) return null;
        int[] nums = new int[3];
        for (int i = 0; i < Math.Min(3, parts.Length); i++)
        {
            if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0) return null;
        }
        return new Version(nums[0], nums[1], nums[2]);
    }

    public static bool IsNewerVersion(string? latestTagOrVer, string? currentVer)
    {
        var latest = ParseVersion(latestTagOrVer);
        var current = ParseVersion(currentVer);
        if (latest == null || current == null) return false;
        return latest > current;
    }

    /// <summary>从 Release 资产列表中挑出最匹配的 x64 zip 安装包。</summary>
    public static (string? Url, string? Name, long Size) SelectBestZipAsset(JsonElement assetsElement)
    {
        if (assetsElement.ValueKind != JsonValueKind.Array)
            return (null, null, 0);

        string? bestUrl = null;
        string? bestName = null;
        long bestSize = 0;
        int bestScore = -1;

        foreach (var item in assetsElement.EnumerateArray())
        {
            string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            string url = item.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
            long size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long s) ? s : 0;

            if (string.IsNullOrWhiteSpace(url) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                continue;

            int score = 1;
            if (name.Contains("x64", StringComparison.OrdinalIgnoreCase)) score += 10;
            if (name.Contains("BabelLens", StringComparison.OrdinalIgnoreCase)) score += 5;
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = url;
                bestName = name;
                bestSize = size;
            }
        }

        return (bestUrl, bestName, bestSize);
    }

    /// <summary>联网检查 GitHub 最新 Release。</summary>
    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        string curVer = GetCurrentVersionString();
        var client = _httpFactory.CreateClient("github-update");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await client.SendAsync(req, ct);

            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "") : "";
                string relName = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? tag) : tag;
                string body = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";
                string htmlUrl = root.TryGetProperty("html_url", out var hEl) ? (hEl.GetString() ?? ReleasesUrl) : ReleasesUrl;
                var (dlUrl, assetName, assetSize) = root.TryGetProperty("assets", out var aEl)
                    ? SelectBestZipAsset(aEl)
                    : (null, null, 0L);

                string normLatest = ParseVersion(tag)?.ToString(3) ?? tag.TrimStart('v', 'V');
                bool hasUpdate = IsNewerVersion(tag, curVer);

                Logger.Info("Updater", $"检查更新完成：当前={curVer}，最新={tag}，可更新={hasUpdate}");
                return new UpdateCheckResult(hasUpdate, curVer, tag, normLatest, relName, CleanReleaseNotes(body), htmlUrl, dlUrl, assetName, assetSize);
            }

            // 遇 API 403/429 限流（常见于共享代理出口 IP）时，自动回退至 releases/latest 重定向探测（不受 API 配额限制）
            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Logger.Warn("Updater", $"GitHub API 限流 ({(int)resp.StatusCode})，自动切换页面重定向探测");
                return await CheckViaRedirectFallbackAsync(client, curVer, ct);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new Exception("GitHub 仓库或 Release 暂不可公开访问（HTTP 404），请确认仓库公开状态及账号未被隐藏限制。");

            throw new Exception($"GitHub 返回 HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new Exception($"无法连接 GitHub 检查更新（请检查网络或代理设置）：{ex.Message}", ex);
        }
    }

    private static async Task<UpdateCheckResult> CheckViaRedirectFallbackAsync(HttpClient client, string curVer, CancellationToken ct)
    {
        using var resp = await client.GetAsync(LatestPageUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new Exception("GitHub 仓库或 Release 暂不可公开访问（HTTP 404），请确认仓库公开状态及账号未被隐藏限制。");
        resp.EnsureSuccessStatusCode();
        string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? ReleasesUrl;
        var m = Regex.Match(finalUrl, @"/releases/tag/([^/?#]+)", RegexOptions.IgnoreCase);
        if (!m.Success)
            throw new Exception("无法从 GitHub Release 页面解析最新版本号");

        string tag = Uri.UnescapeDataString(m.Groups[1].Value);
        string normLatest = ParseVersion(tag)?.ToString(3) ?? tag.TrimStart('v', 'V');
        bool hasUpdate = IsNewerVersion(tag, curVer);
        string expectedAsset = $"BabelLens_{tag}_x64.zip";
        string dlUrl = $"{RepoUrl}/releases/download/{tag}/{expectedAsset}";

        return new UpdateCheckResult(
            hasUpdate, curVer, tag, normLatest, $"BabelLens {tag}",
            "点击「下载并更新」自动获取最新版，或打开 GitHub 查看完整更新日志。",
            finalUrl, dlUrl, expectedAsset, 0);
    }

    /// <summary>
    /// 下载更新包、校验完整度并解压到独立 staging 目录，返回 staging 路径（原安装目录全程未触碰，绝对安全）。
    /// </summary>
    public async Task<string> DownloadAndStageUpdateAsync(
        UpdateCheckResult info,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            throw new Exception("该版本未附带可自动更新的 x64 压缩包，请打开 GitHub 页面手动下载。");

        string safeTag = Regex.Replace(string.IsNullOrWhiteSpace(info.LatestTag) ? "latest" : info.LatestTag, @"[^\w\.-]", "_");
        string updateRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeekOCR_v4", "updates");
        string verDir = Path.Combine(updateRoot, safeTag);
        string zipTmp = Path.Combine(verDir, "package.zip.tmp");
        string zipPath = Path.Combine(verDir, "package.zip");
        string stagingDir = Path.Combine(verDir, "staging");

        Directory.CreateDirectory(verDir);
        if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);

        var client = _httpFactory.CreateClient("model-download");
        progress?.Report(new DownloadProgressInfo(0, 0, info.AssetSizeBytes, $"正在连接下载 {info.AssetName ?? info.LatestTag}…"));
        Logger.Info("Updater", $"开始下载更新包: {info.DownloadUrl}");

        try
        {
            using var resp = await client.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var dst = new FileStream(zipTmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buf = new byte[81920];
                long downloaded = 0;
                long lastTick = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    downloaded += read;

                    long now = Environment.TickCount64;
                    if (now - lastTick >= 120)
                    {
                        lastTick = now;
                        int pct = total > 0 ? (int)Math.Min(99, downloaded * 100 / total) : 0;
                        string status = total > 0
                            ? $"正在下载 {info.LatestTag}：{downloaded / 1048576.0:F1} / {total / 1048576.0:F1} MB ({pct}%)"
                            : $"正在下载 {info.LatestTag}：{downloaded / 1048576.0:F1} MB…";
                        progress?.Report(new DownloadProgressInfo(pct, downloaded, total, status));
                    }
                }
            }

            var fi = new FileInfo(zipTmp);
            if (fi.Length < 1_000_000 || (info.AssetSizeBytes > 0 && Math.Abs(fi.Length - info.AssetSizeBytes) > 1024))
                throw new Exception("下载的安装包体积校验未通过，可能网络中断，请重试。");

            File.Move(zipTmp, zipPath, overwrite: true);

            progress?.Report(new DownloadProgressInfo(100, fi.Length, fi.Length, "正在校验并解压新版本…"));

            // 校验压缩包内确实包含 OcrTranslator.exe，防错包覆盖破坏本地安装
            await Task.Run(() =>
            {
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    bool hasExe = archive.Entries.Any(e =>
                        string.Equals(Path.GetFileName(e.FullName), "OcrTranslator.exe", StringComparison.OrdinalIgnoreCase));
                    if (!hasExe)
                        throw new Exception("更新包内容校验失败：未找到 OcrTranslator.exe。");
                }

                Directory.CreateDirectory(stagingDir);
                ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true);
            }, ct);

            // 兼容 zip 内套了一层单目录的情况
            string effectiveStaging = stagingDir;
            if (!File.Exists(Path.Combine(effectiveStaging, "OcrTranslator.exe")))
            {
                var subDirs = Directory.GetDirectories(stagingDir);
                if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "OcrTranslator.exe")))
                    effectiveStaging = subDirs[0];
                else
                    throw new Exception("解压目录结构异常，未定位到新版主程序。");
            }

            Logger.Info("Updater", $"更新包校验解压完成: {effectiveStaging}");
            return effectiveStaging;
        }
        catch
        {
            try { if (File.Exists(zipTmp)) File.Delete(zipTmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 启动独立的 PowerShell 热更新脚本（等待当前进程退出 → 覆盖安装目录 → 清理临时文件 → 自动重启新版）。
    /// 调用成功后上层应立即退出当前进程。
    /// </summary>
    public void LaunchApplyUpdateScript(string stagingDir)
    {
        string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string exeName = Path.GetFileName(Environment.ProcessPath ?? "OcrTranslator.exe");
        int currentPid = Environment.ProcessId;
        string updateRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GeekOCR_v4", "updates");
        Directory.CreateDirectory(updateRoot);

        string scriptPath = Path.Combine(updateRoot, "apply_update.ps1");
        string verDir = Directory.GetParent(stagingDir)?.FullName ?? stagingDir;

        // 判断安装目录是否需要管理员权限（如安装在 Program Files）
        bool needsElevation = !CanWriteDirectory(targetDir);

        string psContent = $$"""
            param(
                [int]$AppPid,
                [string]$StagingDir,
                [string]$TargetDir,
                [string]$ExeName,
                [string]$CleanupDir
            )
            $ErrorActionPreference = 'SilentlyContinue'
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $AppPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 250
            }
            if (Get-Process -Id $AppPid -ErrorAction SilentlyContinue) {
                Stop-Process -Id $AppPid -Force -ErrorAction SilentlyContinue
                Start-Sleep -Milliseconds 400
            }

            $copied = $false
            for ($retry = 0; $retry -lt 8; $retry++) {
                try {
                    Copy-Item -Path (Join-Path $StagingDir '*') -Destination $TargetDir -Recurse -Force -ErrorAction Stop
                    $copied = $true
                    break
                } catch {
                    Start-Sleep -Milliseconds 400
                }
            }

            $exePath = Join-Path $TargetDir $ExeName
            if (Test-Path $exePath) {
                Start-Process -FilePath $exePath -WorkingDirectory $TargetDir
            }
            if ($copied -and (Test-Path $CleanupDir)) {
                Remove-Item -Path $CleanupDir -Recurse -Force -ErrorAction SilentlyContinue
            }
            """;

        File.WriteAllText(scriptPath, psContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        string args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                      $"-AppPid {currentPid} -StagingDir \"{stagingDir}\" -TargetDir \"{targetDir}\" " +
                      $"-ExeName \"{exeName}\" -CleanupDir \"{verDir}\"";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = args,
            UseShellExecute = needsElevation,
            CreateNoWindow = !needsElevation,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        if (needsElevation) psi.Verb = "runas";

        Logger.Info("Updater", $"启动热更新替换脚本 (elevated={needsElevation}) -> target={targetDir}");
        Process.Start(psi);
    }

    public static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn("Updater", $"打开外部链接失败 ({url}): {ex.Message}");
        }
    }

    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string CleanReleaseNotes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "包含最新功能优化与问题修复，详见 GitHub Release 页面。";
        string trimmed = raw.Trim();
        return trimmed.Length > 420 ? trimmed[..420] + "…" : trimmed;
    }
}
