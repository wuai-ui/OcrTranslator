#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;
using OcrTranslator.Services;

namespace OcrTranslator.Platform
{
    /// <summary>
    /// 截图框选窗口 - 纯 Win32 零闪烁双缓冲 Popup 实现
    ///
    /// 零闪烁核心架构（对标 Snipaste）：
    ///   1. 使用普通无边框 Topmost Popup 窗口（去掉易闪的 WS_EX_LAYERED / UpdateLayeredWindow）
    ///   2. 禁用 DWM 窗口过渡动画（DWMWA_TRANSITIONS_FORCEDISABLED）+ SW_SHOWNOACTIVATE 显示，无淡入闪烁
    ///   3. 拦截 WM_ERASEBKGND（返回 1）+ 后台内存 DC 整帧合成 + WM_PAINT 脏区单次 BitBlt 上屏
    ///   4. 在 ShowWindow 之前就完成光标下自动窗口检测与首帧绘制，首帧零亮度跳变
    ///   5. 全程物理像素坐标（PerMonitorV2），直接接管 ScreenCaptureService 物理 HBITMAP
    /// </summary>
    public sealed class CaptureWindow : IDisposable
    {
        public event Action<byte[]> ImageCaptured;
        public event Action Cancelled;

        // 屏幕参数
        private readonly int _screenLeft, _screenTop, _screenW, _screenH;

        // 位图资源
        private IntPtr _hWnd;
        private string _windowClassName;
        private IntPtr _hBitmap;      // 后台双缓冲画布（完整合成帧，供 WM_PAINT 单次 BitBlt）
        private IntPtr _hBitmapOrig;  // 原始截图（直接接管物理像素 HBITMAP）
        private IntPtr _hBitmapDark;  // 压暗截图
        private bool _disposed;

        // 缓存 GDI 资源（避免每帧创建/销毁 DC、字体、画笔）
        private IntPtr _hdcScreen, _hdcDisplay, _hdcOrig, _hdcDark;
        private IntPtr _hInfoFont, _hPenBorder, _hPenHandle, _hBrushHandle, _hNullBrush;
        private IntPtr _hBrushInfoBg, _hPenInfoBorder;
        private int _lastDrawX = -1, _lastDrawY, _lastDrawW, _lastDrawH;

        // 选区状态
        private bool _isDragging, _isMoving, _isResizing;
        private int _resizeHandle;
        private int _startX, _startY, _curX, _curY;
        private int _selX, _selY, _selW, _selH;
        private bool _hasSelection;
        private bool _closed;

        // 自动区域检测（窗口/子控件嵌套）
        private int _autoX, _autoY, _autoW, _autoH;
        private bool _hasAuto;
        private bool _autoClick;
        private int _downX, _downY;
        private int _lastAutoCursorX = int.MinValue, _lastAutoCursorY = int.MinValue;
        private long _lastDetectTicks;
        private readonly uint _selfPid = (uint)Environment.ProcessId;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer _renderTimer;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer _idleTimer;
        private long _lastActivityTicks;
        private bool _dirty;
        private int _tick;
        private int _idleTickCount;

        // 常量
        private const int HANDLE_SIZE = 8;
        private const int MIN_SIZE = 10;
        private const int DARK_ALPHA = 135;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        // 钩子
        private IntPtr _mouseHook, _keyboardHook;
        private N.LowLevelMouseProc _mouseProc;
        private N.LowLevelKeyboardProc _keyProc;
        private N.WndProcDelegate _wndProc;

        // 预加载光标
        private IntPtr _curCross, _curArrow, _curNWSE, _curNESW, _curNS, _curWE, _curMove;

        public CaptureWindow(IntPtr hBitmapOrig, int left, int top, int w, int h)
        {
            _hBitmapOrig = hBitmapOrig;
            _screenLeft = left; _screenTop = top;
            _screenW = w; _screenH = h;

            _curCross = N.LoadCursor(IntPtr.Zero, 32515);
            _curArrow = N.LoadCursor(IntPtr.Zero, 32512);
            _curNWSE = N.LoadCursor(IntPtr.Zero, 32642);
            _curNESW = N.LoadCursor(IntPtr.Zero, 32643);
            _curNS = N.LoadCursor(IntPtr.Zero, 32645);
            _curWE = N.LoadCursor(IntPtr.Zero, 32644);
            _curMove = N.LoadCursor(IntPtr.Zero, 32646);
        }

        public void Show()
        {
            // 1) 构造压暗底图与双缓冲画布（直接复用物理像素 HBITMAP，零整屏 PNG 编解码）
            _hBitmapDark = MakeDarkBitmap(_hBitmapOrig, _screenW, _screenH, DARK_ALPHA);
            _hBitmap = DupBitmap(_hBitmapDark, _screenW, _screenH);

            _hdcScreen = N.GetDC(IntPtr.Zero);
            _hdcDisplay = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcDisplay, _hBitmap);
            _hdcOrig = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcOrig, _hBitmapOrig);
            _hdcDark = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcDark, _hBitmapDark);

            _hInfoFont = N.CreateFont(14, 0, 0, 0, 500, 0, 0, 0, 0, 0, 0, 5, 0, "Segoe UI");
            _hPenBorder = N.CreatePen(0, 2, 0x00EB6325);     // 主强调蓝 #2563EB (COLORREF 为 BGR)
            _hPenHandle = N.CreatePen(0, 1, 0x00EB6325);
            _hBrushHandle = N.CreateSolidBrush(0x00FFFFFF);
            _hBrushInfoBg = N.CreateSolidBrush(0x00201B18);  // 深色实底胶囊 #181B20 (BGR)
            _hPenInfoBorder = N.CreatePen(0, 1, 0x00443832);
            _hNullBrush = N.GetStockObject(5);

            // 2) 关键零闪烁步骤：在显示窗口之前就检测光标下窗口并合成首帧到 _hdcDisplay，
            //    彻底消灭旧版“先整屏闪黑 → 16ms 后窗口突然亮起”的首帧亮度跳变！
            if (N.GetCursorPos(out var cp))
            {
                int ax = cp.x - _screenLeft, ay = cp.y - _screenTop;
                _lastAutoCursorX = ax;
                _lastAutoCursorY = ay;
                UpdateAutoRegion(ax, ay);
            }
            ComposeBackBuffer(out _, out _, out _, out _);
            _dirty = false;

            N.SetCursor(_curCross);
            CreateAndShowWindow();
            DismissShellFlyouts();

            _mouseProc = MouseProc;
            _mouseHook = N.SetWindowsHookEx(14, _mouseProc, N.GetModuleHandle(null), 0);
            _keyProc = KeyProc;
            _keyboardHook = N.SetWindowsHookEx(13, _keyProc, N.GetModuleHandle(null), 0);

            var dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (dq != null)
            {
                _renderTimer = dq.CreateTimer();
                _renderTimer.Interval = TimeSpan.FromMilliseconds(16);
                _renderTimer.IsRepeating = true;
                _renderTimer.Tick += (s, e) => RenderTick();

                _idleTimer = dq.CreateTimer();
                _idleTimer.Interval = TimeSpan.FromMilliseconds(250);
                _idleTimer.IsRepeating = true;
                _idleTimer.Tick += (s, e) => IdleTick();

                _lastActivityTicks = Environment.TickCount64;
                _renderTimer.Start();
            }
            Logger.Info("CaptureWindow", $"零闪烁双缓冲截图窗口已显示: ({_screenLeft},{_screenTop}) {_screenW}x{_screenH}");
        }

        private void ActivateRendering()
        {
            _lastActivityTicks = Environment.TickCount64;
            _idleTimer?.Stop();
            if (_renderTimer != null && !_renderTimer.IsRunning) _renderTimer.Start();
        }

        private void RenderTick()
        {
            if (_closed || _hWnd == IntPtr.Zero) { StopTimers(); return; }
            _tick++;

            if (_tick % 120 == 0)
            {
                N.SetWindowPos(_hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                DismissShellFlyouts();
            }

            TryDetectUnderCursor();
            if (_dirty)
            {
                _dirty = false;
                PresentFrame();
            }

            bool interacting = _hasSelection || _isDragging || _isMoving || _isResizing || _autoClick;
            if (!interacting && !_dirty && Environment.TickCount64 - _lastActivityTicks > 300)
            {
                _renderTimer?.Stop();
                _idleTimer?.Start();
            }
        }

        private void IdleTick()
        {
            if (_closed || _hWnd == IntPtr.Zero) { StopTimers(); return; }

            if (++_idleTickCount % 8 == 0)
            {
                N.SetWindowPos(_hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                DismissShellFlyouts();
            }
            TryDetectUnderCursor();

            if (_dirty)
            {
                _dirty = false;
                PresentFrame();
            }
        }

        private void TryDetectUnderCursor()
        {
            if (_hasSelection || _isDragging || _isMoving || _isResizing || _autoClick) return;
            if (!N.GetCursorPos(out var p)) return;

            int ax = p.x - _screenLeft, ay = p.y - _screenTop;
            if (ax != _lastAutoCursorX || ay != _lastAutoCursorY)
            {
                _lastAutoCursorX = ax; _lastAutoCursorY = ay;
                UpdateAutoRegion(ax, ay);
            }
        }

        private void StopTimers()
        {
            _renderTimer?.Stop(); _renderTimer = null;
            _idleTimer?.Stop(); _idleTimer = null;
        }

        private void CreateAndShowWindow()
        {
            _windowClassName = "OcrCap_" + Guid.NewGuid().ToString("N")[..8];
            _wndProc = WndProc;
            var wc = new N.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<N.WNDCLASSEX>(),
                style = 0, // 不设 CS_HREDRAW/CS_VREDRAW，避免无谓整窗擦除
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = N.GetModuleHandle(null),
                lpszClassName = _windowClassName,
                hCursor = _curCross,
                hbrBackground = IntPtr.Zero // 严禁系统画默认背景色（杜绝白闪/黑闪）
            };
            N.RegisterClassEx(ref wc);

            // WS_EX_TOPMOST (0x8) | WS_EX_TOOLWINDOW (0x80) | WS_EX_NOACTIVATE (0x08000000)
            // 去掉 WS_EX_LAYERED，改用标准不透明双缓冲表面 + WM_PAINT 单次 BitBlt，彻底杜绝分层窗口合成闪烁
            const uint exStyle = 0x08000088;
            const uint style = 0x86000000; // WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN
            _hWnd = N.CreateWindowEx(exStyle, _windowClassName, "", style,
                _screenLeft, _screenTop, _screenW, _screenH, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            // 禁用 Win11 DWM 弹出/隐藏淡入淡出过渡动画，实现瞬时定格零闪屏
            int disableTransitions = 1;
            N.DwmSetWindowAttribute(_hWnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

            // 无激活显示并立即同步触发首帧 WM_PAINT（此时 _hdcDisplay 已包含完整首帧画面）
            N.ShowWindow(_hWnd, SW_SHOWNOACTIVATE);
            N.SetWindowPos(_hWnd, HWND_TOPMOST, _screenLeft, _screenTop, _screenW, _screenH, SWP_NOACTIVATE);
            N.UpdateWindow(_hWnd);
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == 0x0010) { N.DestroyWindow(hWnd); return IntPtr.Zero; } // WM_CLOSE
            if (msg == 0x0014) return (IntPtr)1;                              // WM_ERASEBKGND：彻底禁止背景擦除
            if (msg == 0x000F)                                                // WM_PAINT：仅对脏区执行单次 BitBlt
            {
                IntPtr hdc = N.BeginPaint(hWnd, out var ps);
                if (hdc != IntPtr.Zero && _hdcDisplay != IntPtr.Zero)
                {
                    int x = ps.rcPaint.left;
                    int y = ps.rcPaint.top;
                    int w = ps.rcPaint.right - ps.rcPaint.left;
                    int h = ps.rcPaint.bottom - ps.rcPaint.top;
                    if (w > 0 && h > 0)
                        N.BitBlt(hdc, x, y, w, h, _hdcDisplay, x, y, 0x00CC0020);
                }
                N.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            return N.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        // ── 鼠标钩子 ──────────────────────────────────────────

        private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var pt = Marshal.PtrToStructure<N.MSLLHOOKSTRUCT>(lParam);
                int lx = pt.pt.x - _screenLeft, ly = pt.pt.y - _screenTop;
                switch ((int)wParam)
                {
                    case 0x0201: OnMouseDown(lx, ly); break;
                    case 0x0200: OnMouseMove(lx, ly); break;
                    case 0x0202: OnMouseUp(lx, ly); break;
                }
            }
            return N.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void OnMouseDown(int x, int y)
        {
            ActivateRendering();
            if (_hasSelection)
            {
                int h = HitHandle(x, y);
                if (h >= 0) { _isResizing = true; _resizeHandle = h; _startX = x; _startY = y; return; }
                if (InSel(x, y)) { _isMoving = true; _startX = x; _startY = y; return; }
                _hasSelection = false;
            }

            if (_hasAuto && x >= _autoX && x <= _autoX + _autoW && y >= _autoY && y <= _autoY + _autoH)
            {
                _autoClick = true;
                _downX = x; _downY = y;
                return;
            }

            _hasAuto = false;
            _isDragging = true;
            _startX = _curX = x; _startY = _curY = y;
            _selX = _selY = _selW = _selH = 0;
        }

        private void OnMouseMove(int x, int y)
        {
            ActivateRendering();
            if (_autoClick)
            {
                if (Math.Abs(x - _downX) > 4 || Math.Abs(y - _downY) > 4)
                {
                    _autoClick = false;
                    _hasAuto = false;
                    _isDragging = true;
                    _startX = _downX; _startY = _downY;
                    _curX = x; _curY = y;
                    _selX = Math.Min(_startX, _curX); _selY = Math.Min(_startY, _curY);
                    _selW = Math.Abs(_curX - _startX); _selH = Math.Abs(_curY - _startY);
                    N.SetCursor(_curCross);
                    _dirty = true;
                }
                return;
            }
            if (_isDragging)
            {
                N.SetCursor(_curCross);
                _curX = x; _curY = y;
                _selX = Math.Min(_startX, _curX); _selY = Math.Min(_startY, _curY);
                _selW = Math.Abs(_curX - _startX); _selH = Math.Abs(_curY - _startY);
                _dirty = true;
            }
            else if (_isMoving)
            {
                N.SetCursor(_curMove);
                _selX = Math.Max(0, Math.Min(_selX + x - _startX, _screenW - _selW));
                _selY = Math.Max(0, Math.Min(_selY + y - _startY, _screenH - _selH));
                _startX = x; _startY = y;
                _dirty = true;
            }
            else if (_isResizing)
            {
                Resize(x, y); _startX = x; _startY = y; _dirty = true;
            }
            else if (_hasSelection)
            {
                int h = HitHandle(x, y);
                if (h == 0 || h == 4) N.SetCursor(_curNWSE);
                else if (h == 2 || h == 6) N.SetCursor(_curNESW);
                else if (h == 1 || h == 5) N.SetCursor(_curNS);
                else if (h == 3 || h == 7) N.SetCursor(_curWE);
                else if (InSel(x, y)) N.SetCursor(_curMove);
                else N.SetCursor(_curCross);
            }
            else
            {
                N.SetCursor(_curCross);
            }
        }

        private void OnMouseUp(int x, int y)
        {
            ActivateRendering();
            if (_autoClick)
            {
                _autoClick = false;
                _hasAuto = false;
                _hasSelection = true;
                _selX = _autoX; _selY = _autoY; _selW = _autoW; _selH = _autoH;
                Confirm();
                return;
            }
            if (_isDragging)
            {
                _isDragging = false;
                _curX = x; _curY = y;
                _selX = Math.Min(_startX, _curX); _selY = Math.Min(_startY, _curY);
                _selW = Math.Abs(_curX - _startX); _selH = Math.Abs(_curY - _startY);
                if (_selW > MIN_SIZE && _selH > MIN_SIZE)
                {
                    _hasSelection = true;
                    Confirm();
                    return;
                }
                _selW = _selH = 0;
                _dirty = true;
            }
            else if (_isMoving) _isMoving = false;
            else if (_isResizing) _isResizing = false;
        }

        private bool InSel(int x, int y) => x >= _selX && x <= _selX + _selW && y >= _selY && y <= _selY + _selH;

        private int HitHandle(int x, int y)
        {
            if (!_hasSelection) return -1;
            int[] hx = { _selX, _selX + _selW / 2, _selX + _selW, _selX + _selW, _selX + _selW, _selX + _selW / 2, _selX, _selX };
            int[] hy = { _selY, _selY, _selY, _selY + _selH / 2, _selY + _selH, _selY + _selH, _selY + _selH, _selY + _selH / 2 };
            for (int i = 0; i < 8; i++) if (Math.Abs(x - hx[i]) <= HANDLE_SIZE && Math.Abs(y - hy[i]) <= HANDLE_SIZE) return i;
            return -1;
        }

        private void Resize(int x, int y)
        {
            switch (_resizeHandle)
            {
                case 0: _selW += _selX - x; _selH += _selY - y; _selX = x; _selY = y; break;
                case 1: _selH += _selY - y; _selY = y; break;
                case 2: _selW = x - _selX; _selH += _selY - y; _selY = y; break;
                case 3: _selW = x - _selX; break;
                case 4: _selW = x - _selX; _selH = y - _selY; break;
                case 5: _selH = y - _selY; break;
                case 6: _selW += _selX - x; _selX = x; _selH = y - _selY; break;
                case 7: _selW += _selX - x; _selX = x; break;
            }
            if (_selW < MIN_SIZE) _selW = MIN_SIZE;
            if (_selH < MIN_SIZE) _selH = MIN_SIZE;
        }

        // ── 键盘钩子 ──────────────────────────────────────────

        private IntPtr KeyProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = (int)wParam;
                bool isDown = msg == 0x0100 || msg == 0x0104;
                int vk = Marshal.ReadInt32(lParam);

                if (isDown && vk == 0x1B) { Close(); return (IntPtr)1; }
                if (vk == 0x5B || vk == 0x5C) return (IntPtr)1;
            }
            return N.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // ── 双缓冲绘制（只合成脏区，单次 BitBlt 上屏，彻底零闪屏） ──

        private void PresentFrame()
        {
            if (_hWnd == IntPtr.Zero) return;
            if (!ComposeBackBuffer(out int ux, out int uy, out int uw, out int uh)) return;
            if (uw <= 0 || uh <= 0) return;

            var dirtyRect = new N.RECT { left = ux, top = uy, right = ux + uw, bottom = uy + uh };
            N.InvalidateRect(_hWnd, ref dirtyRect, false);
            N.UpdateWindow(_hWnd);
        }

        private bool ComposeBackBuffer(out int ux, out int uy, out int uw, out int uh)
        {
            ux = uy = uw = uh = 0;

            // 拖动中只要有正宽高就立即亮显选区（消除 4px→10px 空档整屏闪黑）
            bool showSelection = (_hasSelection || _isDragging) && _selW > 0 && _selH > 0;
            bool showAuto = !showSelection && _hasAuto && _autoW > 0 && _autoH > 0;
            if (!showSelection && !showAuto && _lastDrawX < 0) return false;

            int nx = -1, ny = 0, nw = 0, nh = 0;
            if (showSelection)
                GetExpandedRect(_selX, _selY, _selW, _selH, out nx, out ny, out nw, out nh);
            else if (showAuto)
                GetExpandedRect(_autoX, _autoY, _autoW, _autoH, out nx, out ny, out nw, out nh);

            if (_lastDrawW > 0 && nw > 0)
            {
                int left = Math.Min(_lastDrawX, nx);
                int top = Math.Min(_lastDrawY, ny);
                int right = Math.Max(_lastDrawX + _lastDrawW, nx + nw);
                int bottom = Math.Max(_lastDrawY + _lastDrawH, ny + nh);
                ux = left; uy = top; uw = right - left; uh = bottom - top;
            }
            else if (nw > 0) { ux = nx; uy = ny; uw = nw; uh = nh; }
            else { ux = _lastDrawX; uy = _lastDrawY; uw = _lastDrawW; uh = _lastDrawH; }

            // 仅恢复上次脏区为压暗图，再绘制新选区到后台缓冲 _hdcDisplay
            if (_lastDrawW > 0)
                BlitRect(_hdcDark, _hdcDisplay, _lastDrawX, _lastDrawY, _lastDrawW, _lastDrawH);

            if (showSelection)
            {
                BlitRect(_hdcOrig, _hdcDisplay, _selX, _selY, _selW, _selH);
                DrawSelectionFrame(_hdcDisplay, _selX, _selY, _selW, _selH, _hasSelection);
                DrawInfo(_hdcDisplay, _selX, _selY, _selW, _selH);
            }
            else if (showAuto)
            {
                BlitRect(_hdcOrig, _hdcDisplay, _autoX, _autoY, _autoW, _autoH);
                DrawSelectionFrame(_hdcDisplay, _autoX, _autoY, _autoW, _autoH, false);
                DrawInfo(_hdcDisplay, _autoX, _autoY, _autoW, _autoH);
            }

            _lastDrawX = nx; _lastDrawY = ny; _lastDrawW = nw; _lastDrawH = nh;
            return true;
        }

        private static void BlitRect(IntPtr srcDc, IntPtr dstDc, int x, int y, int w, int h)
        {
            if (w > 0 && h > 0) N.BitBlt(dstDc, x, y, w, h, srcDc, x, y, 0x00CC0020);
        }

        private void GetExpandedRect(int x, int y, int w, int h, out int rx, out int ry, out int rw, out int rh)
        {
            rx = Math.Max(0, x - 180);
            ry = Math.Max(0, y - 48);
            int right = Math.Min(_screenW, x + w + 180);
            int bottom = Math.Min(_screenH, y + h + 48);
            rw = Math.Max(0, right - rx);
            rh = Math.Max(0, bottom - ry);
        }

        private void DrawSelectionFrame(IntPtr hdc, int x, int y, int w, int h, bool withHandles)
        {
            IntPtr hOldPen = N.SelectObject(hdc, _hPenBorder);
            IntPtr hOldBrush = N.SelectObject(hdc, _hNullBrush);
            N.Rectangle(hdc, x, y, x + w, y + h);
            N.SelectObject(hdc, hOldPen); N.SelectObject(hdc, hOldBrush);

            if (withHandles)
            {
                IntPtr hOP = N.SelectObject(hdc, _hPenHandle);
                IntPtr hOB = N.SelectObject(hdc, _hBrushHandle);
                int[] hx = { x, x + w / 2, x + w, x + w, x + w, x + w / 2, x, x };
                int[] hy = { y, y, y, y + h / 2, y + h, y + h, y + h, y + h / 2 };
                for (int i = 0; i < 8; i++) N.Rectangle(hdc, hx[i] - 4, hy[i] - 4, hx[i] + 4, hy[i] + 4);
                N.SelectObject(hdc, hOP); N.SelectObject(hdc, hOB);
            }
        }

        private void DrawInfo(IntPtr hdc, int x, int y, int w, int h)
        {
            string label = $"{w} × {h}";
            int pillW = Math.Max(74, label.Length * 8 + 16);
            int pillH = 22;

            // 优先贴在选区左上角外侧（对标 Snipaste），空间不足时放选区左上内侧
            int bx = x;
            int by = y - pillH - 6;
            if (by < 4) by = y + 6;
            if (bx + pillW > _screenW - 4) bx = _screenW - pillW - 4;
            if (bx < 4) bx = 4;

            IntPtr hOldPen = N.SelectObject(hdc, _hPenInfoBorder);
            IntPtr hOldBrush = N.SelectObject(hdc, _hBrushInfoBg);
            N.Rectangle(hdc, bx, by, bx + pillW, by + pillH);
            N.SelectObject(hdc, hOldPen);
            N.SelectObject(hdc, hOldBrush);

            IntPtr hOldFont = N.SelectObject(hdc, _hInfoFont);
            N.SetTextColor(hdc, 0x00F6F4F3); // 亮白文字
            N.SetBkMode(hdc, 1);             // TRANSPARENT
            N.TextOut(hdc, bx + 8, by + 4, label, label.Length);
            N.SelectObject(hdc, hOldFont);
        }

        // ── 自动区域检测（窗口 / 子控件嵌套）──────────────────

        private void DismissShellFlyouts()
        {
            IntPtr fg = N.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != _hWnd)
            {
                N.GetWindowThreadProcessId(fg, out uint fgPid);
                if (fgPid != _selfPid)
                {
                    var fsb = new System.Text.StringBuilder(256);
                    N.GetClassName(fg, fsb, fsb.Capacity);
                    if (IsShellFlyoutClass(fsb.ToString()))
                        TryCloseShellWindow(fg, fgPid);
                }
            }

            uint self = _selfPid;
            N.EnumWindows((h, l) =>
            {
                if (!N.IsWindowVisible(h)) return true;
                N.GetWindowThreadProcessId(h, out uint pid);
                if (pid == self) return true;

                var sb = new System.Text.StringBuilder(256);
                N.GetClassName(h, sb, sb.Capacity);
                if (!IsShellFlyoutClass(sb.ToString())) return true;

                TryCloseShellWindow(h, pid);
                return true;
            }, IntPtr.Zero);
        }

        private static bool IsShellFlyoutClass(string cls)
            => cls is "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow"
                or "MultitaskingViewFrame" or "ForegroundStaging";

        private void TryCloseShellWindow(IntPtr h, uint pid)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                string proc = process.ProcessName;
                if (proc is "StartMenuExperienceHost" or "ShellExperienceHost" or "SearchHost" or "TextInputHost")
                {
                    N.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    N.PostMessage(h, 0x0112, (IntPtr)0xF060, IntPtr.Zero);
                }
            }
            catch { }
        }

        private static bool TryGetBounds(IntPtr h, out N.RECT r)
        {
            r = default;
            if (N.IsHungAppWindow(h)) return false;
            return N.DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf<N.RECT>()) == 0;
        }

        private void UpdateAutoRegion(int lx, int ly)
        {
            long now = Environment.TickCount64;
            if (now - _lastDetectTicks < 25) return;
            _lastDetectTicks = now;

            int sx = lx + _screenLeft, sy = ly + _screenTop;
            IntPtr best = IntPtr.Zero;

            N.EnumWindows((h, l) =>
            {
                if (!N.IsWindowVisible(h)) return true;
                N.GetWindowThreadProcessId(h, out uint pid);
                if (pid == _selfPid) return true;
                if (IsShellWindow(h)) return true;
                if (!TryGetBounds(h, out var r)) return true;
                if (r.right - r.left < 20 || r.bottom - r.top < 20) return true;
                if (sx < r.left || sx >= r.right || sy < r.top || sy >= r.bottom) return true;
                best = h;
                return false;
            }, IntPtr.Zero);

            if (best == IntPtr.Zero)
            {
                if (_hasAuto) { _hasAuto = false; _dirty = true; }
                return;
            }

            TryGetBounds(best, out var wr);
            int ax = wr.left - _screenLeft, ay = wr.top - _screenTop;
            int aw = wr.right - wr.left, ah = wr.bottom - wr.top;

            IntPtr childBest = IntPtr.Zero;
            int childArea = int.MaxValue;
            N.EnumChildWindows(best, (h, l) =>
            {
                if (!N.IsWindowVisible(h)) return true;
                if (!TryGetBounds(h, out var r)) return true;
                if (r.right - r.left < 16 || r.bottom - r.top < 16) return true;
                if (sx < r.left || sx >= r.right || sy < r.top || sy >= r.bottom) return true;
                int area = (r.right - r.left) * (r.bottom - r.top);
                if (area < childArea) { childArea = area; childBest = h; }
                return true;
            }, IntPtr.Zero);

            if (childBest != IntPtr.Zero)
            {
                TryGetBounds(childBest, out var cr);
                ax = cr.left - _screenLeft; ay = cr.top - _screenTop;
                aw = cr.right - cr.left; ah = cr.bottom - cr.top;
            }

            ax = Math.Max(0, ax); ay = Math.Max(0, ay);
            aw = Math.Min(aw, _screenW - ax); ah = Math.Min(ah, _screenH - ay);

            bool changed = !_hasAuto || ax != _autoX || ay != _autoY || aw != _autoW || ah != _autoH;
            _autoX = ax; _autoY = ay; _autoW = aw; _autoH = ah;
            _hasAuto = true;
            if (changed) _dirty = true;
        }

        private static bool IsShellWindow(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(64);
            N.GetClassName(h, sb, sb.Capacity);
            string cls = sb.ToString();
            return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "TaskListThumbnailWnd" or "ForegroundStaging" or "MultitaskingViewFrame";
        }

        // ── 确认 & 裁剪 ──────────────────────────────────────

        private static void NudgeCursor()
        {
            if (!N.GetCursorPos(out var p)) return;
            N.SetCursorPos(p.x + 1, p.y);
            N.SetCursorPos(p.x, p.y);
        }

        private void Confirm()
        {
            if (!_hasSelection || _selW <= 0 || _selH <= 0) return;
            int px = Math.Max(0, Math.Min(_selX, _screenW - 1));
            int py = Math.Max(0, Math.Min(_selY, _screenH - 1));
            int pw = Math.Min(_selW, _screenW - px);
            int ph = Math.Min(_selH, _screenH - py);
            if (pw <= 0 || ph <= 0) { Close(); return; }

            Logger.Info("CaptureWindow", $"裁剪: ({px},{py}) {pw}x{ph}");
            byte[] cropped = CropRegionToPng(px, py, pw, ph);
            Logger.Info("CaptureWindow", $"裁剪完成: {cropped.Length} bytes");

            StopTimers();
            if (_mouseHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }

            N.ShowWindow(_hWnd, SW_HIDE);
            N.PostMessage(_hWnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
            _hWnd = IntPtr.Zero;
            _closed = true;
            NudgeCursor();
            ImageCaptured?.Invoke(cropped);
        }

        private byte[] CropRegionToPng(int px, int py, int pw, int ph)
        {
            IntPtr hCropDC = N.CreateCompatibleDC(_hdcScreen);
            IntPtr hCropBmp = N.CreateCompatibleBitmap(_hdcScreen, pw, ph);
            IntPtr hOld = N.SelectObject(hCropDC, hCropBmp);
            try
            {
                N.BitBlt(hCropDC, 0, 0, pw, ph, _hdcOrig, px, py, 0x00CC0020);
                N.SelectObject(hCropDC, hOld);
                hOld = IntPtr.Zero;

                using var bmp = System.Drawing.Image.FromHbitmap(hCropBmp);
                using var outMs = new MemoryStream();
                bmp.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
                return outMs.ToArray();
            }
            finally
            {
                if (hOld != IntPtr.Zero) N.SelectObject(hCropDC, hOld);
                N.DeleteObject(hCropBmp);
                N.DeleteDC(hCropDC);
            }
        }

        private void Close()
        {
            if (_closed) return;
            _closed = true;
            StopTimers();
            if (_mouseHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_hWnd != IntPtr.Zero)
            {
                N.ShowWindow(_hWnd, SW_HIDE);
                N.PostMessage(_hWnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                _hWnd = IntPtr.Zero;
            }
            NudgeCursor();
            Cancelled?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Close();

            if (_hdcDisplay != IntPtr.Zero) { N.DeleteDC(_hdcDisplay); _hdcDisplay = IntPtr.Zero; }
            if (_hdcOrig != IntPtr.Zero) { N.DeleteDC(_hdcOrig); _hdcOrig = IntPtr.Zero; }
            if (_hdcDark != IntPtr.Zero) { N.DeleteDC(_hdcDark); _hdcDark = IntPtr.Zero; }
            if (_hBitmap != IntPtr.Zero) { N.DeleteObject(_hBitmap); _hBitmap = IntPtr.Zero; }
            if (_hBitmapOrig != IntPtr.Zero) { N.DeleteObject(_hBitmapOrig); _hBitmapOrig = IntPtr.Zero; }
            if (_hBitmapDark != IntPtr.Zero) { N.DeleteObject(_hBitmapDark); _hBitmapDark = IntPtr.Zero; }

            if (_hInfoFont != IntPtr.Zero) { N.DeleteObject(_hInfoFont); _hInfoFont = IntPtr.Zero; }
            if (_hPenBorder != IntPtr.Zero) { N.DeleteObject(_hPenBorder); _hPenBorder = IntPtr.Zero; }
            if (_hPenHandle != IntPtr.Zero) { N.DeleteObject(_hPenHandle); _hPenHandle = IntPtr.Zero; }
            if (_hBrushHandle != IntPtr.Zero) { N.DeleteObject(_hBrushHandle); _hBrushHandle = IntPtr.Zero; }
            if (_hBrushInfoBg != IntPtr.Zero) { N.DeleteObject(_hBrushInfoBg); _hBrushInfoBg = IntPtr.Zero; }
            if (_hPenInfoBorder != IntPtr.Zero) { N.DeleteObject(_hPenInfoBorder); _hPenInfoBorder = IntPtr.Zero; }
            if (_hdcScreen != IntPtr.Zero) { N.ReleaseDC(IntPtr.Zero, _hdcScreen); _hdcScreen = IntPtr.Zero; }

            if (!string.IsNullOrEmpty(_windowClassName))
            {
                N.UnregisterClass(_windowClassName, N.GetModuleHandle(null));
                _windowClassName = null;
            }
        }

        private static IntPtr DupBitmap(IntPtr src, int w, int h)
        {
            IntPtr hS = N.GetDC(IntPtr.Zero);
            IntPtr d1 = N.CreateCompatibleDC(hS); IntPtr o1 = N.SelectObject(d1, src);
            IntPtr dst = N.CreateCompatibleBitmap(hS, w, h);
            IntPtr d2 = N.CreateCompatibleDC(hS); IntPtr o2 = N.SelectObject(d2, dst);
            N.BitBlt(d2, 0, 0, w, h, d1, 0, 0, 0x00CC0020);
            N.SelectObject(d1, o1); N.SelectObject(d2, o2);
            N.DeleteDC(d1); N.DeleteDC(d2); N.ReleaseDC(IntPtr.Zero, hS);
            return dst;
        }

        private static IntPtr MakeDarkBitmap(IntPtr src, int w, int h, byte alpha)
        {
            IntPtr hS = N.GetDC(IntPtr.Zero);
            IntPtr dark = DupBitmap(src, w, h);
            IntPtr black = N.CreateCompatibleBitmap(hS, w, h);
            IntPtr d1 = N.CreateCompatibleDC(hS); IntPtr o1 = N.SelectObject(d1, black);
            N.PatBlt(d1, 0, 0, w, h, 0x00000042);
            IntPtr d2 = N.CreateCompatibleDC(hS); IntPtr o2 = N.SelectObject(d2, dark);
            var blend = new N.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = alpha, AlphaFormat = 0 };
            N.AlphaBlend(d2, 0, 0, w, h, d1, 0, 0, w, h, blend);
            N.SelectObject(d1, o1); N.SelectObject(d2, o2);
            N.DeleteDC(d1); N.DeleteDC(d2); N.DeleteObject(black);
            N.ReleaseDC(IntPtr.Zero, hS);
            return dark;
        }

        // ── Win32 API ─────────────────────────────────────────

        private static class N
        {
            public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
            public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
            public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
            public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

            [StructLayout(LayoutKind.Sequential)] public struct RECT { public int left, top, right, bottom; }
            [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
            [StructLayout(LayoutKind.Sequential)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
            [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct WNDCLASSEX { public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm; }

            [StructLayout(LayoutKind.Sequential)]
            public struct PAINTSTRUCT
            {
                public IntPtr hdc;
                public bool fErase;
                public RECT rcPaint;
                public bool fRestore;
                public bool fIncUpdate;
                [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
                public byte[] rgbReserved;
            }

            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(uint ex, string cls, string wnd, uint style, int x, int y, int w, int h, IntPtr par, IntPtr menu, IntPtr inst, IntPtr param);
            [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);
            [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
            [DllImport("user32.dll")] public static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
            [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
            [DllImport("user32.dll")] public static extern bool UpdateWindow(IntPtr hWnd);
            [DllImport("user32.dll")] public static extern bool InvalidateRect(IntPtr hWnd, ref RECT lpRect, bool bErase);
            [DllImport("user32.dll")] public static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);
            [DllImport("user32.dll")] public static extern bool EndPaint(IntPtr hWnd, [In] ref PAINTSTRUCT lpPaint);
            [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
            [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
            [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
            [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
            [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr l);
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
            [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
            [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int pvAttribute, int cbAttribute);
            [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);
            [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
            [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
            [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, LowLevelMouseProc p, IntPtr m, uint t);
            [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc p, IntPtr m, uint t);
            [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
            [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr w, IntPtr l);
            [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr h, uint id);
            [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr h);
            [DllImport("gdi32.dll")] public static extern int TextOut(IntPtr dc, int x, int y, string s, int c);
            [DllImport("gdi32.dll")] public static extern uint SetTextColor(IntPtr dc, uint c);
            [DllImport("gdi32.dll")] public static extern int SetBkMode(IntPtr dc, int m);
            [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
            [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
            [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
            [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
            [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int dx, int dy, int w, int h, IntPtr s, int sx, int sy, uint op);
            [DllImport("gdi32.dll")] public static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, uint op);
            [DllImport("msimg32.dll")] public static extern bool AlphaBlend(IntPtr d, int dx, int dy, int dw, int dh, IntPtr s, int sx, int sy, int sw, int sh, BLENDFUNCTION bl);
            [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
            [DllImport("gdi32.dll")] public static extern IntPtr CreatePen(int style, int w, uint c);
            [DllImport("gdi32.dll")] public static extern IntPtr CreateSolidBrush(uint c);
            [DllImport("gdi32.dll")] public static extern bool Rectangle(IntPtr dc, int l, int t, int r, int b);
            [DllImport("gdi32.dll")] public static extern IntPtr GetStockObject(int id);
            [DllImport("gdi32.dll")] public static extern IntPtr CreateFont(int h, int w, int esc, int ori, int wt, uint it, uint ul, uint st, uint cs, uint op, uint cl, uint q, uint pf, string face);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        }
    }
}
