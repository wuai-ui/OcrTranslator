using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace OcrTranslator.Services;

/// <summary>
/// 全局日志记录器。
/// 日志文件位置：%LOCALAPPDATA%\GeekOCR_v4\logs\app_YYYY-MM-DD.log（v4 独立目录，与 v3 隔离）
/// 写盘策略：Error 级别同步落盘（保证崩溃前可见）；Info/Debug/Warn 进后台队列批量写，
/// 避免 UI 线程频繁同步 IO。退出前调用 Flush() 清空队列。
/// </summary>
public static class Logger
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GeekOCR_v4", "logs");

    private static readonly object _lock = new();
    private static string? _currentLogFile;

    // 后台写盘队列（Info/Debug/Warn）
    private static readonly ConcurrentQueue<string> _pending = new();
    private static readonly AutoResetEvent _signal = new(false);
    private static int _queuedCount; // Interlocked 计数，Flush 等待用

    static Logger()
    {
        try
        {
            if (!Directory.Exists(LogDir))
                Directory.CreateDirectory(LogDir);

            // 启动时清理 30 天前的旧日志
            CleanupOldLogs(30);
        }
        catch { }

        var writer = new Thread(WriteLoop) { IsBackground = true, Name = "LoggerWriter" };
        writer.Start();
    }

    private static void WriteLoop()
    {
        while (_signal.WaitOne())
            DrainPending();
    }

    private static void DrainPending()
    {
        var sb = new StringBuilder();
        int drained = 0;
        while (_pending.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            drained++;
        }
        if (drained > 0)
        {
            try { lock (_lock) { File.AppendAllText(GetLogFile(), sb.ToString()); } }
            catch { }
            Interlocked.Add(ref _queuedCount, -drained);
        }
    }

    /// <summary>等待后台队列写完（进程强杀退出前调用，最多等 3 秒）。</summary>
    public static void Flush()
    {
        long deadline = Environment.TickCount64 + 3000;
        while (Volatile.Read(ref _queuedCount) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(10);
    }

    private static void CleanupOldLogs(int maxAgeDays)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-maxAgeDays);
            foreach (var file in Directory.GetFiles(LogDir, "app_*.log"))
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTime < cutoff)
                {
                    fi.Delete();
                    System.Diagnostics.Debug.WriteLine($"[Logger] 已清理旧日志: {fi.Name}");
                }
            }
        }
        catch { }
    }

    private static string GetLogFile()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (_currentLogFile == null || !_currentLogFile.Contains(today))
        {
            _currentLogFile = Path.Combine(LogDir, $"app_{today}.log");
        }
        return _currentLogFile;
    }

    public static void Log(string level, string category, string message, Exception? ex = null)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append($"[{DateTime.Now:HH:mm:ss.fff}] ");
            sb.Append($"[{level}] ");
            sb.Append($"[{category}] ");
            sb.Append(message);

            if (ex != null)
            {
                sb.AppendLine();
                sb.Append($"  Exception: {ex.GetType().Name}: {ex.Message}");
                if (ex.StackTrace != null)
                {
                    sb.AppendLine();
                    sb.Append($"  StackTrace: {ex.StackTrace}");
                }
            }

            string line = sb.ToString();
            System.Diagnostics.Debug.WriteLine(line);

            if (level == "ERROR")
            {
                // 错误日志同步落盘，确保异常/崩溃现场不丢
                lock (_lock) { File.AppendAllText(GetLogFile(), line + Environment.NewLine); }
            }
            else
            {
                Interlocked.Increment(ref _queuedCount);
                _pending.Enqueue(line);
                _signal.Set();
            }
        }
        catch { }
    }

    public static void Info(string category, string message) => Log("INFO", category, message);
    public static void Debug(string category, string message) => Log("DEBUG", category, message);
    public static void Warn(string category, string message) => Log("WARN", category, message);
    public static void Error(string category, string message, Exception? ex = null) => Log("ERROR", category, message, ex);

    public static string GetLogDirectory() => LogDir;
}
