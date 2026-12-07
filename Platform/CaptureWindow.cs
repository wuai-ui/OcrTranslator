#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;
using OcrTranslator.Services;

namespace OcrTranslator.Platform
{
    /// <summary>
    /// 截图框选窗口 - 纯 Win32 分层窗口实现（v4 原样保留，仅迁移命名空间）
    ///
    /// 架构设计：
    ///   - WS_EX_LAYERED 分层窗口 + UpdateLayeredWindow(ULW_OPAQUE) 零闪烁
    ///   - WH_MOUSE_LL 全局鼠标钩子捕获框选
    ///   - WH_KEYBOARD_LL 全局键盘钩子捕获 ESC/Enter
    ///   - 全程物理像素坐标，无 DPI 转换
    ///   - 原始截图副本 + 压暗副本，选区内部恢复原图
    ///
    /// 功能清单：
    ///   1. 鼠标指针立即变为十字准星
    ///   2. 选区外部压暗（AlphaBlend）
    ///   3. 选区边框蓝色实线（2px）
    ///   4. 8个控制点可调整大小
    ///   5. 选区内部可拖动移动
    ///   6. 不同位置显示不同光标
    ///   7. 实时显示选区尺寸和位置
    ///   8. 框选完成自动确认
    ///   9. ESC 取消
    /// </summary>
    public sealed class CaptureWindow : IDisposable
    {
        public event Action<byte[]> ImageCaptured;
        public event Action Cancelled;

        // 屏幕参数
        private readonly int _screenLeft, _screenTop, _screenW, _screenH;

        // 位图资源
        private IntPtr _hWnd;
        private IntPtr _hBitmap;      // 当前显示
        private IntPtr _hBitmapOrig;  // 原始截图（直接接管 ScreenCaptureService 传入的物理像素 HBITMAP）
        private IntPtr _hBitmapDark;  // 压暗截图
        private bool _disposed;

        // 缓存 GDI 资源（避免每帧创建/销毁 DC、字体、画笔）
        private IntPtr _hdcScreen, _hdcDisplay, _hdcOrig, _hdcDark;
        private IntPtr _hInfoFont, _hPenBorder, _hPenHandle, _hBrushHandle, _hNullBrush;
        private IntPtr _pDst, _pSize, _pSrc, _pBlend, _pDirty; // UpdateLayeredWindowIndirect 参数缓冲
        private int _lastDrawX = -1, _lastDrawY, _lastDrawW, _lastDrawH; // 上次绘制区域（含边框/信息）

        // 选区状态
        private bool _isDragging, _isMoving, _isResizing;
        private int _resizeHandle;
        private int _startX, _startY, _curX, _curY;
        private int _selX, _selY, _selW, _selH;
        private bool _hasSelection;
        private bool _lastShowSelection; // 上一次是否处于压暗+选区显示状态（用于跳过无变化的重绘）
        private bool _closed; // 幂等守卫：Confirm/Close/Dispose 只生效一次，防止 Cancelled 重复触发

        // 自动区域检测（窗口/子控件嵌套）
        private int _autoX, _autoY, _autoW, _autoH;
        private bool _hasAuto;
        private bool _autoClick;               // 按下时命中自动区域，松开即确认
        private int _downX, _downY;
        private int _lastAutoCursorX = int.MinValue, _lastAutoCursorY = int.MinValue; // 光标未动时跳过检测
        private long _lastDetectTicks;
        private readonly uint _selfPid = (uint)Environment.ProcessId;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _renderTimer; // 交互时 60fps
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _idleTimer;   // 空闲时 4Hz
        private long _lastActivityTicks;
        private bool _dirty = true;   // 需要重绘
        private int _tick;            // 定时器帧计数（用于降低检测频率）

        // 常量
        private const int HANDLE_SIZE = 8;
        private const int MIN_SIZE = 10;
        private const uint ULW_OPAQUE = 4;
        private const int DARK_ALPHA = 140;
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
            // 直接使用物理像素 HBITMAP，消除整屏 PNG 解码与多余拷贝
            _hBitmapDark = MakeDarkBitmap(_hBitmapOrig, _screenW, _screenH, DARK_ALPHA);
            // 初始显示即为压暗画面：进入截图模式时一次性完成明暗变化，
            // 之后拖动只“挖亮”选区，避免拖动瞬间整屏亮度突变（闪黑）。
            _hBitmap = DupBitmap(_hBitmapDark, _screenW, _screenH);

            // 缓存 GDI 资源：整屏位图 + 三个内存 DC + 字体/画笔
            _hdcScreen = N.GetDC(IntPtr.Zero);
            _hdcDisplay = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcDisplay, _hBitmap);
            _hdcOrig = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcOrig, _hBitmapOrig);
            _hdcDark = N.CreateCompatibleDC(_hdcScreen); N.SelectObject(_hdcDark, _hBitmapDark);
            _hInfoFont = N.CreateFont(14, 0, 0, 0, 400, 0, 0, 0, 0, 0, 0, 0, 0, "Segoe UI");
            _hPenBorder = N.CreatePen(0, 2, 0x00FF7700);
            _hPenHandle = N.CreatePen(0, 1, 0x00FFFFFF);
            _hBrushHandle = N.CreateSolidBrush(0x00FFFFFF);
            _hNullBrush = N.GetStockObject(5);

            _pDst = Marshal.AllocHGlobal(Marshal.SizeOf<N.POINT>());
            _pSize = Marshal.AllocHGlobal(Marshal.SizeOf<N.SIZE>());
            _pSrc = Marshal.AllocHGlobal(Marshal.SizeOf<N.POINT>());
            _pBlend = Marshal.AllocHGlobal(Marshal.SizeOf<N.BLENDFUNCTION>());
            _pDirty = Marshal.AllocHGlobal(Marshal.SizeOf<N.RECT>());

            N.SetCursor(_curCross);
            CreateWindow();
            // 关闭开始菜单/系统弹出层：截图已在进入时完成，画面里已保留它们的样子，
            // 关掉真实窗口不会改变用户看到的冻结画面，却能避免它们盖在遮罩之上。
            DismissShellFlyouts();

            _mouseProc = MouseProc;
            _mouseHook = N.SetWindowsHookEx(14, _mouseProc, N.GetModuleHandle(null), 0);
            _keyProc = KeyProc;
            _keyboardHook = N.SetWindowsHookEx(13, _keyProc, N.GetModuleHandle(null), 0);
            // 进入截图模式即检测光标下的窗口/控件，给出默认选框（类似 Snipaste）
            if (N.GetCursorPos(out var cp))
                UpdateAutoRegion(cp.x - _screenLeft, cp.y - _screenTop);

            // 双定时器：交互时 16ms（60fps），静态空闲时 250ms（4Hz），降低空闲唤醒与 CPU 占用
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
            Logger.Info("CaptureWindow", $"截图窗口已显示: ({_screenLeft},{_screenTop}) {_screenW}x{_screenH}");
        }

        /// <summary>交互开始：恢复 60fps 渲染并停止空闲定时器。</summary>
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
                Draw();
            }

            // 静置 300ms 后切换到低频空闲定时器
            bool interacting = _hasSelection || _isDragging || _isMoving || _isResizing || _autoClick;
            if (!interacting && !_dirty && Environment.TickCount64 - _lastActivityTicks > 300)
            {
                _renderTimer?.Stop();
                _idleTimer?.Start();
            }
        }

        private int _idleTickCount;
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
                Draw();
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

        private void CreateWindow()
        {
            string cls = "OcrCap_" + Guid.NewGuid().ToString("N")[..8];
            _wndProc = WndProc;
            var wc = new N.WNDCLASSEX { cbSize = Marshal.SizeOf<N.WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc), hInstance = N.GetModuleHandle(null), lpszClassName = cls, hCursor = _curCross };
            N.RegisterClassEx(ref wc);
            // WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            // NOACTIVATE/TOOLWINDOW：点击时不激活、不进任务栏，避免激活触发的重绘/合成抖动（点击瞬间黑一下）
            _hWnd = N.CreateWindowEx(0x08080088, cls, "", 0x80000000, _screenLeft, _screenTop, _screenW, _screenH, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            UpdateLayered();
            N.ShowWindow(_hWnd, 5);
            // 显示后再提交一次分层内容，确保首帧即为完整截图（避免显示空窗口的一帧）
            UpdateLayered();
            // 首次置于 Topmost 带最上层
            N.SetWindowPos(_hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void UpdateLayered() => UpdateLayered(0, 0, 0, 0);

        /// <summary>更新分层窗口；传入脏矩形时只上传该区域（显著降低 DWM 开销）。</summary>
        private void UpdateLayered(int x, int y, int w, int h)
        {
            Marshal.StructureToPtr(new N.POINT { x = _screenLeft, y = _screenTop }, _pDst, false);
            Marshal.StructureToPtr(new N.SIZE { cx = _screenW, cy = _screenH }, _pSize, false);
            Marshal.StructureToPtr(new N.POINT { x = 0, y = 0 }, _pSrc, false);
            Marshal.StructureToPtr(new N.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 0 }, _pBlend, false);

            IntPtr dirty = IntPtr.Zero;
            if (w > 0 && h > 0)
            {
                Marshal.StructureToPtr(new N.RECT { left = x, top = y, right = x + w, bottom = y + h }, _pDirty, false);
                dirty = _pDirty;
            }

            var info = new N.UPDATELAYEREDWINDOWINFO
            {
                cbSize = Marshal.SizeOf<N.UPDATELAYEREDWINDOWINFO>(),
                hdcDst = _hdcScreen,
                pptDst = _pDst,
                psize = _pSize,
                hdcSrc = _hdcDisplay,
                pptSrc = _pSrc,
                crKey = 0,
                pblend = _pBlend,
                dwFlags = (int)ULW_OPAQUE,
                prcDirty = dirty
            };

            if (!N.UpdateLayeredWindowIndirect(_hWnd, ref info))
            {
                // 回退：整窗更新
                var dst = new N.POINT { x = _screenLeft, y = _screenTop };
                var sz = new N.SIZE { cx = _screenW, cy = _screenH };
                var src = new N.POINT { x = 0, y = 0 };
                var blend = new N.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 0 };
                N.UpdateLayeredWindow(_hWnd, _hdcScreen, ref dst, ref sz, _hdcDisplay, ref src, 0, ref blend, ULW_OPAQUE);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == 0x0010) { N.DestroyWindow(hWnd); return IntPtr.Zero; }
            // 分层窗口内容完全由 UpdateLayeredWindow 提供：
            // 阻断背景擦除、直接验证绘制区域，避免 DefWindowProc 用黑色刷屏
            if (msg == 0x0014) return (IntPtr)1;          // WM_ERASEBKGND
            if (msg == 0x000F)                            // WM_PAINT
            {
                N.ValidateRect(hWnd, IntPtr.Zero);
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

            // 命中自动检测区域：先记录，若松开前没有拖动则直接采用该区域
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
            // 初始画面已是压暗图，按下本身无需重绘
        }

        private void OnMouseMove(int x, int y)
        {
            ActivateRendering();
            if (_autoClick)
            {
                // 按住后移动超过阈值 → 转为手动框选（从按下点开始）
                if (Math.Abs(x - _downX) > 4 || Math.Abs(y - _downY) > 4)
                {
                    _autoClick = false;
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
                // 单击自动区域 → 直接确认该区域
                _autoClick = false;
                _hasAuto = false;
                _hasSelection = true;
                _selX = _autoX; _selY = _autoY; _selW = _autoW; _selH = _autoH;
                _dirty = true;
                Confirm();
                return;
            }
            if (_isDragging)
            {
                _isDragging = false;
                _curX = x; _curY = y;
                _selX = Math.Min(_startX, _curX); _selY = Math.Min(_startY, _curY);
                _selW = Math.Abs(_curX - _startX); _selH = Math.Abs(_curY - _startY);
                if (_selW > MIN_SIZE && _selH > MIN_SIZE) { _hasSelection = true; _dirty = true; Confirm(); return; }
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
                bool isDown = msg == 0x0100 || msg == 0x0104; // WM_KEYDOWN / WM_SYSKEYDOWN
                int vk = Marshal.ReadInt32(lParam);

                if (isDown && vk == 0x1B) { Close(); return (IntPtr)1; }

                // 截图期间吞掉 Win 键（按下与抬起都吞），防止开始菜单/系统面板盖在遮罩之上
                if (vk == 0x5B || vk == 0x5C) return (IntPtr)1;
            }
            return N.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        // ── 绘制 ──────────────────────────────────────────────

        private void Draw()
        {
            // 只有形成有效选区（达到最小尺寸）才压暗背景：
            // 鼠标按下的瞬间选区还是 0×0，若立即切到压暗位图，整屏会在一帧内突然变暗（闪黑）。
            bool showSelection = (_hasSelection || _isDragging) && _selW >= MIN_SIZE && _selH >= MIN_SIZE;
            bool showAuto = !showSelection && _hasAuto;
            if (!showSelection && !showAuto && _lastDrawX < 0) return;

            // 先算出本次绘制区域，与上次区域合并为脏矩形（只上传变化部分）
            int nx = -1, ny = 0, nw = 0, nh = 0;
            if (showSelection && _selW > 0 && _selH > 0)
                GetExpandedRect(_selX, _selY, _selW, _selH, out nx, out ny, out nw, out nh);
            else if (showAuto && _autoW > 0 && _autoH > 0)
                GetExpandedRect(_autoX, _autoY, _autoW, _autoH, out nx, out ny, out nw, out nh);

            int ux, uy, uw, uh;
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

            // 只清除上一次绘制的区域（扩展范围覆盖边框与尺寸文字），不再整屏 BitBlt
            if (_lastDrawW > 0)
                BlitRect(_hdcDark, _hdcDisplay, _lastDrawX, _lastDrawY, _lastDrawW, _lastDrawH);

            if (showSelection && _selW > 0 && _selH > 0)
            {
                BlitRect(_hdcOrig, _hdcDisplay, _selX, _selY, _selW, _selH);
                DrawSelectionFrame(_hdcDisplay, _selX, _selY, _selW, _selH, _hasSelection);
                DrawInfo(_hdcDisplay, _selX, _selY, _selW, _selH);
            }
            else if (showAuto && _autoW > 0 && _autoH > 0)
            {
                BlitRect(_hdcOrig, _hdcDisplay, _autoX, _autoY, _autoW, _autoH);
                DrawSelectionFrame(_hdcDisplay, _autoX, _autoY, _autoW, _autoH, false);
                DrawInfo(_hdcDisplay, _autoX, _autoY, _autoW, _autoH);
            }

            _lastDrawX = nx; _lastDrawY = ny; _lastDrawW = nw; _lastDrawH = nh;
            UpdateLayered(ux, uy, uw, uh);
        }

        private static void BlitRect(IntPtr srcDc, IntPtr dstDc, int x, int y, int w, int h)
        {
            if (w > 0 && h > 0) N.BitBlt(dstDc, x, y, w, h, srcDc, x, y, 0x00CC0020);
        }

        /// <summary>绘制区域外扩（覆盖边框、控制点与尺寸/坐标文字）。</summary>
        private void GetExpandedRect(int x, int y, int w, int h, out int rx, out int ry, out int rw, out int rh)
        {
            rx = Math.Max(0, x - 170);
            ry = Math.Max(0, y - 70);
            int right = Math.Min(_screenW, x + w + 170);
            int bottom = Math.Min(_screenH, y + h + 70);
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
            string sz = $"{w} × {h}";
            string ps = $"({x}, {y})";
            IntPtr hOld = N.SelectObject(hdc, _hInfoFont);
            N.SetTextColor(hdc, 0x00FFFFFF);
            N.SetBkMode(hdc, 1);
            N.SetBkColor(hdc, 0x00000000);
            int tx = x + w + 5, ty = y + h + 5;
            if (tx + 100 > _screenW) tx = x - 100;
            if (ty + 40 > _screenH) ty = y - 40;
            N.TextOut(hdc, tx, ty, sz, sz.Length);
            N.TextOut(hdc, tx, ty + 16, ps, ps.Length);
            N.SelectObject(hdc, hOld);
        }

        // ── 自动区域检测（窗口 / 子控件嵌套）──────────────────

        /// <summary>
        /// 关闭开始菜单/搜索/系统弹出层。截图已在此前完成，画面中已保留它们的样子，
        /// 关闭真实窗口不会改变冻结画面，可避免系统 UI 盖在遮罩之上。
        /// </summary>
        private void DismissShellFlyouts()
        {
            // 1) 前台窗口：开始菜单/搜索等常为前台，且可能不出现在 EnumWindows 结果中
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

            // 2) 常规枚举（覆盖输入法浮层等）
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
                    N.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero);    // WM_CLOSE
                    N.PostMessage(h, 0x0112, (IntPtr)0xF060, IntPtr.Zero); // WM_SYSCOMMAND / SC_CLOSE
                    Logger.Info("CaptureWindow", $"关闭系统弹出层: {proc}");
                }
            }
            catch { }
        }

        private static bool TryGetBounds(IntPtr h, out N.RECT r)
        {
            r = default;
            if (N.IsHungAppWindow(h)) return false;
            // DWM 扩展边框：不向目标窗口发送消息，避免被无响应程序阻塞
            return N.DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf<N.RECT>()) == 0;
        }

        private void UpdateAutoRegion(int lx, int ly)
        {
            long now = Environment.TickCount64;
            if (now - _lastDetectTicks < 25) return; // 节流，避免高频移动时反复枚举
            _lastDetectTicks = now;

            int sx = lx + _screenLeft, sy = ly + _screenTop;
            IntPtr best = IntPtr.Zero;

            // 1) 顶层窗口：Z 序第一个包含该点的可见窗口（排除自身、桌面、任务栏）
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

            int ax = 0, ay = 0, aw = _screenW, ah = _screenH;
            if (best == IntPtr.Zero)
            {
                // 光标下没有可识别的窗口（桌面/任务栏等）：不显示默认选框，保持手动框选
                if (_hasAuto)
                {
                    _hasAuto = false;
                    _dirty = true;
                }
                return;
            }

            {
                TryGetBounds(best, out var wr);
                ax = wr.left - _screenLeft; ay = wr.top - _screenTop;
                aw = wr.right - wr.left; ah = wr.bottom - wr.top;

                // 2) 子窗口嵌套：取包含该点的最小可见子窗口（经典 Win32 控件）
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
            }

            ax = Math.Max(0, ax); ay = Math.Max(0, ay);
            aw = Math.Min(aw, _screenW - ax); ah = Math.Min(ah, _screenH - ay);

            bool changed = !_hasAuto || ax != _autoX || ay != _autoY || aw != _autoW || ah != _autoH;
            _autoX = ax; _autoY = ay; _autoW = aw; _autoH = ah;
            _hasAuto = true;
            if (changed)
            {
                _dirty = true;
            }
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

        /// <summary>轻推光标 1px 再还原，强制系统刷新光标形状（清掉残留的十字星）。</summary>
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

            // 直接从 _hdcOrig 物理像素 BitBlt 裁剪到选区小位图，只编码一次选区 PNG（避免整屏 PNG 二次解码）
            byte[] cropped = CropRegionToPng(px, py, pw, ph);

            Logger.Info("CaptureWindow", $"裁剪完成: {cropped.Length} bytes");

            // 先停止定时器（否则截图结束后仍会周期性地关闭系统弹层）
            StopTimers();

            // 先解除钩子
            if (_mouseHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            // 立即隐藏遮罩，再延迟销毁：避免残留的置顶窗口拦截鼠标
            //（曾导致 Snipaste 等截图工具 F1 选区卡住）
            N.ShowWindow(_hWnd, 0);
            N.PostMessage(_hWnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
            _hWnd = IntPtr.Zero;
            _closed = true; // 正常完成路径：后续 Dispose 不再触发 Cancelled（那是取消语义）
            NudgeCursor(); // 恢复系统光标（十字星 → 箭头）
            ImageCaptured?.Invoke(cropped);
        }

        // ── 工具方法 ──────────────────────────────────────────

        private void Close()
        {
            if (_closed) return;
            _closed = true;
            StopTimers();
            if (_mouseHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { N.UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_hWnd != IntPtr.Zero)
            {
                N.ShowWindow(_hWnd, 0); // 先隐藏，避免残留窗口拦截鼠标
                N.PostMessage(_hWnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                _hWnd = IntPtr.Zero;
            }
            NudgeCursor(); // 恢复系统光标（十字星 → 箭头）
            Cancelled?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Close();
            // 先释放 DC（其中选着位图），再释放位图
            if (_hdcDisplay != IntPtr.Zero) { N.DeleteDC(_hdcDisplay); _hdcDisplay = IntPtr.Zero; }
            if (_hdcOrig != IntPtr.Zero) { N.DeleteDC(_hdcOrig); _hdcOrig = IntPtr.Zero; }
            if (_hdcDark != IntPtr.Zero) { N.DeleteDC(_hdcDark); _hdcDark = IntPtr.Zero; }
            if (_hBitmap != IntPtr.Zero) { N.DeleteObject(_hBitmap); _hBitmap = IntPtr.Zero; }
            if (_hBitmapOrig != IntPtr.Zero) { N.DeleteObject(_hBitmapOrig); _hBitmapOrig = IntPtr.Zero; }
            if (_hBitmapDark != IntPtr.Zero) { N.DeleteObject(_hBitmapDark); _hBitmapDark = IntPtr.Zero; }

            // 释放缓存的 GDI 资源
            if (_hInfoFont != IntPtr.Zero) { N.DeleteObject(_hInfoFont); _hInfoFont = IntPtr.Zero; }
            if (_hPenBorder != IntPtr.Zero) { N.DeleteObject(_hPenBorder); _hPenBorder = IntPtr.Zero; }
            if (_hPenHandle != IntPtr.Zero) { N.DeleteObject(_hPenHandle); _hPenHandle = IntPtr.Zero; }
            if (_hBrushHandle != IntPtr.Zero) { N.DeleteObject(_hBrushHandle); _hBrushHandle = IntPtr.Zero; }
            if (_hdcScreen != IntPtr.Zero) { N.ReleaseDC(IntPtr.Zero, _hdcScreen); _hdcScreen = IntPtr.Zero; }

            // 释放 UpdateLayeredWindowIndirect 参数缓冲
            if (_pDst != IntPtr.Zero) { Marshal.FreeHGlobal(_pDst); _pDst = IntPtr.Zero; }
            if (_pSize != IntPtr.Zero) { Marshal.FreeHGlobal(_pSize); _pSize = IntPtr.Zero; }
            if (_pSrc != IntPtr.Zero) { Marshal.FreeHGlobal(_pSrc); _pSrc = IntPtr.Zero; }
            if (_pBlend != IntPtr.Zero) { Marshal.FreeHGlobal(_pBlend); _pBlend = IntPtr.Zero; }
            if (_pDirty != IntPtr.Zero) { Marshal.FreeHGlobal(_pDirty); _pDirty = IntPtr.Zero; }
        }

        /// <summary>直接从缓存的原屏 DC 裁剪选区位图并编码为 PNG，零整屏编解码开销。</summary>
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
            [StructLayout(LayoutKind.Sequential)]
            public struct UPDATELAYEREDWINDOWINFO
            {
                public int cbSize;
                public IntPtr hdcDst;
                public IntPtr pptDst;
                public IntPtr psize;
                public IntPtr hdcSrc;
                public IntPtr pptSrc;
                public int crKey;
                public IntPtr pblend;
                public int dwFlags;
                public IntPtr prcDirty;
            }

            [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
            [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
            [StructLayout(LayoutKind.Sequential)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
            [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct WNDCLASSEX { public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm; }

            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(uint ex, string cls, string wnd, uint style, int x, int y, int w, int h, IntPtr par, IntPtr menu, IntPtr inst, IntPtr param);
            [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);
            [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
            [DllImport("user32.dll")] public static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
            [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
            [DllImport("user32.dll")] public static extern bool ValidateRect(IntPtr h, IntPtr rect);
            [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
            [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
            [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
            [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
            [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr l);
            [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
            [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
            [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
            [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);
            [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
            [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcD, ref POINT pD, ref SIZE sz, IntPtr hdcS, ref POINT pS, uint cr, ref BLENDFUNCTION bl, uint fl);
            [DllImport("user32.dll", SetLastError = true)] public static extern bool UpdateLayeredWindowIndirect(IntPtr h, ref UPDATELAYEREDWINDOWINFO info);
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
            [DllImport("gdi32.dll")] public static extern uint SetBkColor(IntPtr dc, uint c);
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
