using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using OcrTranslator.Platform.Win32;

namespace OcrTranslator.Services;

/// <summary>
/// 窗口位置/大小记忆服务：按前缀持久化主窗口、设置窗口的几何信息。
/// </summary>
public sealed class WindowPlacementService
{
    /// <summary>保存窗口当前位置与大小。</summary>
    public void Save(Window window, string prefix)
    {
        AppSettings.BeginBatch();
        try
        {
            var pos = window.AppWindow.Position;
            var size = window.AppWindow.Size;
            AppSettings.Set($"{prefix}X", pos.X);
            AppSettings.Set($"{prefix}Y", pos.Y);
            AppSettings.Set($"{prefix}W", size.Width);
            AppSettings.Set($"{prefix}H", size.Height);
        }
        catch { }
        finally { AppSettings.EndBatch(); }
    }

    /// <summary>
    /// 恢复窗口位置与大小；无记录时使用默认尺寸并可居中。
    /// </summary>
    public void Restore(Window window, string prefix, int defaultW, int defaultH, bool centerIfNone = true)
    {
        int savedW = AppSettings.GetInt($"{prefix}W", 0);
        int savedH = AppSettings.GetInt($"{prefix}H", 0);

        if (savedW >= 400 && savedH >= 300)
        {
            window.AppWindow.Resize(new SizeInt32(savedW, savedH));
            if (AppSettings.ContainsKey($"{prefix}X") && AppSettings.ContainsKey($"{prefix}Y"))
            {
                int savedX = AppSettings.GetInt($"{prefix}X", 0);
                int savedY = AppSettings.GetInt($"{prefix}Y", 0);
                // 多屏支持（含副屏负坐标）+ 外接屏断开保护：校验窗口中心是否落在有效显示器工作区内
                var centerPt = new PointInt32(savedX + savedW / 2, savedY + savedH / 2);
                var display = DisplayArea.GetFromPoint(centerPt, DisplayAreaFallback.None);
                if (display != null)
                {
                    var wa = display.WorkArea;
                    int clampedX = System.Math.Clamp(savedX, wa.X - savedW + 120, wa.X + wa.Width - 120);
                    int clampedY = System.Math.Clamp(savedY, wa.Y, wa.Y + wa.Height - 80);
                    window.AppWindow.Move(new PointInt32(clampedX, clampedY));
                }
                else
                {
                    Center(window);
                }
            }
            else
            {
                Center(window);
            }
        }
        else
        {
            window.AppWindow.Resize(new SizeInt32(defaultW, defaultH));
            if (centerIfNone) Center(window);
        }
    }

    /// <summary>窗口居中到主显示器工作区。</summary>
    public void Center(Window window)
    {
        var displayArea = DisplayArea.GetFromPoint(new PointInt32(0, 0), DisplayAreaFallback.Primary);
        if (displayArea == null) return;
        var workArea = displayArea.WorkArea;
        var windowSize = window.AppWindow.Size;
        int x = (workArea.Width - windowSize.Width) / 2 + workArea.X;
        int y = (workArea.Height - windowSize.Height) / 2 + workArea.Y;
        window.AppWindow.Move(new PointInt32(x, y));
    }
}
