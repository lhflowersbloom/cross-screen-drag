using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

internal enum DragMode
{
    Undetermined,
    Move,
    Resize,
    Aborted,
    Cancelled
}

internal sealed class DragSession
{
    public required nint Hwnd { get; init; }
    public DragMode Mode { get; set; } = DragMode.Undetermined;
    public bool WasZoomed { get; set; }
    public bool HadUnsnapSizeChange { get; set; }
    public int ConsecutiveResizeFrames { get; set; }
    public bool StartedNearBorder { get; init; }

    public RECT PrevRawRect { get; set; }
    public nint PrevMonitorHandle { get; set; }
    public POINT PrevCursorPx { get; set; }
    public ScreenSide TrackedCursorSide;

    public double GrabRatioX { get; set; }
    public double GrabRatioY { get; set; }
    public double LockedUnifiedW { get; set; }
    public double LockedUnifiedH { get; set; }

    public bool ProxyActive { get; set; }
    public UnifiedRect LastGhostRect { get; set; }
    public UnifiedRect LastRenderedGhostRect { get; set; }
    public SIZE LastRenderedRawSize { get; set; }
    public long MouseReleasedAtTick64 { get; set; }
    public bool IsSimulatedTest { get; init; }
}

/// <summary>
/// 跨屏拖动协调器：
/// 运行于单一 STA Win32 消息线程，零锁竞争整合：
/// 1. SetWinEventHook (MOVESIZESTART / LOCATIONCHANGE / MOVESIZEEND / CAPTUREEND / DESTROY)
/// 2. 拖动期 4ms 高频帧同步与鼠标跨缝水平对齐补偿（闲置时完全停表 0% CPU）
/// 3. Move vs Resize 精确几何判别、最大化/贴靠撕下自动重锚定、Esc 取消兼容、双阶段 DPI 校准落位
/// </summary>
internal sealed class DragCoordinator : IDisposable
{
    private const int EmergencyHotkeyId = 0x5201;
    private const nuint DragTickTimerId = 0x2001;

    private readonly MonitorMapper _mapper;
    private readonly Thread _uiThread;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly ConcurrentQueue<Action> _pendingActions = new();

    private WndProcDelegate? _wndProcDelegate;
    private WinEventDelegate? _winEventDelegate;
    private GhostOverlayCanvas? _canvas;

    private uint _uiThreadId;
    private nint _hookMoveSize;
    private nint _hookLocation;
    private nint _hookDestroy;
    private bool _timerRunning;
    private volatile bool _loopRunning;
    private volatile bool _disposed;
    private DragSession? _session;

    public bool HotkeyRegistered { get; private set; }
    public bool HooksInstalled { get; private set; }

    public DragCoordinator(MonitorMapper mapper)
    {
        _mapper = mapper;
        _uiThread = new Thread(UiLoop)
        {
            IsBackground = true,
            Name = "CrossScreenDrag_Win32Thread"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        _readyEvent.Wait();

        SafetyGuard.RegisterCleanup(() =>
        {
            try { Invoke(() => _canvas?.EndSession()); } catch { /* ignore */ }
        });
    }

    private void UiLoop()
    {
        _uiThreadId = GetCurrentThreadId();
        _wndProcDelegate = CanvasWndProc;
        _winEventDelegate = OnWinEvent;

        _canvas = new GhostOverlayCanvas(_mapper, _wndProcDelegate);

        HotkeyRegistered = RegisterHotKey(
            0,
            EmergencyHotkeyId,
            MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT,
            VK_Q);

        uint hookFlags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        _hookMoveSize = SetWinEventHook(
            EVENT_SYSTEM_CAPTUREEND,
            EVENT_SYSTEM_MOVESIZEEND,
            0,
            _winEventDelegate,
            0,
            0,
            hookFlags);

        _hookLocation = SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE,
            EVENT_OBJECT_LOCATIONCHANGE,
            0,
            _winEventDelegate,
            0,
            0,
            hookFlags);

        _hookDestroy = SetWinEventHook(
            EVENT_OBJECT_DESTROY,
            EVENT_OBJECT_DESTROY,
            0,
            _winEventDelegate,
            0,
            0,
            hookFlags);

        HooksInstalled = _hookMoveSize != 0 && _hookLocation != 0;
        _loopRunning = true;
        _readyEvent.Set();

        try
        {
            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                if (msg.hwnd == 0 && msg.message == WM_HOTKEY && (int)msg.wParam == EmergencyHotkeyId)
                {
                    Console.WriteLine("\n[紧急退出] 捕获全局热键 Ctrl+Alt+Shift+Q，正在恢复所有窗口并退出！");
                    StopDragTimer();
                    _canvas?.EndSession();
                    _session = null;
                    _disposed = true;
                    SafetyGuard.RestoreAll("GlobalHotkey Ctrl+Alt+Shift+Q", revertPosition: false);
                    Environment.Exit(0);
                }

                if (msg.hwnd == 0 && msg.message == WM_APP_INVOKE)
                {
                    while (_pendingActions.TryDequeue(out var act))
                    {
                        act();
                    }
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            _loopRunning = false;
            StopDragTimer();
            if (_hookMoveSize != 0) UnhookWinEvent(_hookMoveSize);
            if (_hookLocation != 0) UnhookWinEvent(_hookLocation);
            if (_hookDestroy != 0) UnhookWinEvent(_hookDestroy);
            if (HotkeyRegistered) UnregisterHotKey(0, EmergencyHotkeyId);
            _canvas?.Dispose();
        }
    }

    private nint CanvasWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_TIMER && wParam == DragTickTimerId)
        {
            OnDragStep();
            return 0;
        }

        if (msg == WM_DISPLAYCHANGE && _canvas != null && hWnd == _canvas.LeftCanvasHwnd)
        {
            Console.WriteLine("[显示器变更] 检测到分辨率/DPI布局变化，正在刷新双屏映射与玻璃画布...");
            AbortCurrentSession("DisplayChange");
            _mapper.Refresh();
            _canvas.RebuildCanvases();
            return 0;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == 0)
            return;

        switch (eventType)
        {
            case EVENT_SYSTEM_MOVESIZESTART:
                BeginTrackingWindow(hwnd, simulatedTest: false);
                break;

            case EVENT_OBJECT_LOCATIONCHANGE:
                if (_session != null && hwnd == _session.Hwnd && idObject == OBJID_WINDOW && idChild == CHILDID_SELF)
                {
                    OnDragStep();
                }
                break;

            case EVENT_SYSTEM_MOVESIZEEND:
                if (_session != null && hwnd == _session.Hwnd)
                {
                    FinalizeSession("EVENT_SYSTEM_MOVESIZEEND");
                }
                break;

            case EVENT_SYSTEM_CAPTUREEND:
                // 注意：CAPTUREEND 通常早于 MOVESIZEEND 触发，不能立刻落位以免与系统模态拖动收尾冲突；
                // 此处仅做状态记录，统一交给 MOVESIZEEND 或 90ms MouseUpWatchdog 安全收尾。
                break;

            case EVENT_OBJECT_DESTROY:
                if (_session != null && hwnd == _session.Hwnd && idObject == OBJID_WINDOW && idChild == CHILDID_SELF)
                {
                    AbortCurrentSession("WindowDestroyed");
                }
                break;
        }
    }

    public void BeginTrackingWindow(nint hwnd, bool simulatedTest)
    {
        if (_session != null)
        {
            FinalizeSession("NewDragSupersedingOld");
        }

        if (!IsEligibleTopLevelWindow(hwnd))
            return;

        GetWindowRect(hwnd, out RECT rawRect);
        GetVisibleRect(hwnd, rawRect, out RECT visRect);
        GetCursorPos(out POINT cursorPx);

        bool wasZoomed = IsZoomed(hwnd);
        bool nearBorder = !wasZoomed && IsPointNearResizeBorder(cursorPx, visRect, marginPx: 10);

        var session = new DragSession
        {
            Hwnd = hwnd,
            WasZoomed = wasZoomed,
            StartedNearBorder = nearBorder,
            PrevRawRect = rawRect,
            PrevMonitorHandle = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST),
            PrevCursorPx = cursorPx,
            TrackedCursorSide = _mapper.GetSideForPixelX(cursorPx.X),
            IsSimulatedTest = simulatedTest
        };

        if (!wasZoomed)
        {
            CaptureAnchor(session, visRect, cursorPx);
            if (simulatedTest)
            {
                session.Mode = DragMode.Move;
            }
        }

        _session = session;
        if (!simulatedTest)
        {
            StartDragTimer();
        }
    }

    private void CaptureAnchor(DragSession session, RECT visRect, POINT cursorPx)
    {
        var srcMon = _mapper.FindMonitorForWindow(session.Hwnd);
        var (uW, uH) = _mapper.WindowSizeToUnified(visRect, srcMon);
        session.LockedUnifiedW = Math.Max(60, uW);
        session.LockedUnifiedH = Math.Max(40, uH);

        session.GrabRatioX = visRect.Width > 0
            ? Math.Clamp((cursorPx.X - visRect.Left) / (double)visRect.Width, 0.0, 1.0)
            : 0.5;
        session.GrabRatioY = visRect.Height > 0
            ? Math.Clamp((cursorPx.Y - visRect.Top) / (double)visRect.Height, 0.0, 1.0)
            : 0.05;
    }

    public void OnDragStep()
    {
        var s = _session;
        if (s == null || _canvas == null)
            return;

        if (!IsWindow(s.Hwnd))
        {
            AbortCurrentSession("InvalidWindow");
            return;
        }

        // 检测 Esc 取消拖动：立即撤除覆盖层并交还系统原生 Esc 复位
        if (!s.IsSimulatedTest && (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
        {
            if (s.ProxyActive)
            {
                _canvas.EndSession();
                SafetyGuard.RestoreWindow(s.Hwnd, revertPosition: false);
                s.ProxyActive = false;
                Console.WriteLine("[取消拖动] 检测到 Esc，已恢复真实窗口并交还系统复位。");
            }
            s.Mode = DragMode.Cancelled;
            return;
        }

        // 鼠标松开看门狗（防止极端情况下漏掉 MOVESIZEEND）
        if (!s.IsSimulatedTest)
        {
            bool mouseDown = ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) != 0;
            if (!mouseDown)
            {
                long now = Environment.TickCount64;
                if (s.MouseReleasedAtTick64 == 0)
                {
                    s.MouseReleasedAtTick64 = now;
                }
                else if (now - s.MouseReleasedAtTick64 >= 90)
                {
                    FinalizeSession("MouseUpWatchdog");
                    return;
                }
            }
            else
            {
                s.MouseReleasedAtTick64 = 0;
            }
        }

        if (s.Mode is DragMode.Resize or DragMode.Aborted or DragMode.Cancelled)
            return;

        bool nowZoomed = IsZoomed(s.Hwnd);
        if (nowZoomed)
        {
            s.WasZoomed = true;
            return;
        }

        GetWindowRect(s.Hwnd, out RECT curRaw);
        GetVisibleRect(s.Hwnd, curRaw, out RECT curVis);
        GetCursorPos(out POINT curCursor);

        // 从最大化状态撕下为浮动窗口瞬间：锁定还原后的真实几何与抓取点
        if (s.WasZoomed)
        {
            s.WasZoomed = false;
            s.PrevRawRect = curRaw;
            s.PrevMonitorHandle = MonitorFromWindow(s.Hwnd, MONITOR_DEFAULTTONEAREST);
            CaptureAnchor(s, curVis, curCursor);
            s.Mode = DragMode.Move;
        }

        // 尚未激活替身时，精确甄别 Move vs Resize（以及从 Win11 半屏贴靠撕下的情况）
        if (!s.ProxyActive && !s.IsSimulatedTest)
        {
            int dL = curRaw.Left - s.PrevRawRect.Left;
            int dT = curRaw.Top - s.PrevRawRect.Top;
            int dR = curRaw.Right - s.PrevRawRect.Right;
            int dB = curRaw.Bottom - s.PrevRawRect.Bottom;
            int dW = curRaw.Width - s.PrevRawRect.Width;
            int dH = curRaw.Height - s.PrevRawRect.Height;
            nint curMon = MonitorFromWindow(s.Hwnd, MONITOR_DEFAULTTONEAREST);
            bool sameMonitor = curMon == s.PrevMonitorHandle;

            if (dL != 0 || dT != 0 || dR != 0 || dB != 0)
            {
                if (dW == 0 && dH == 0)
                {
                    if (s.HadUnsnapSizeChange)
                    {
                        CaptureAnchor(s, curVis, curCursor);
                        s.HadUnsnapSizeChange = false;
                    }
                    s.Mode = DragMode.Move;
                    s.ConsecutiveResizeFrames = 0;
                }
                else if (sameMonitor)
                {
                    // 任何边框/边角拖拽调大小时，必有至少一条对边锚定不动
                    bool anchoredEdge = (dL == 0 || dR == 0) && (dT == 0 || dB == 0);
                    if (anchoredEdge)
                    {
                        s.ConsecutiveResizeFrames++;
                        if (s.StartedNearBorder || s.ConsecutiveResizeFrames >= 2)
                        {
                            s.Mode = DragMode.Resize;
                            return;
                        }
                    }
                    else
                    {
                        // 四边同时变化（典型如从 Win11 Aero Snap 半屏贴靠撕下恢复原大小）
                        s.HadUnsnapSizeChange = true;
                    }
                }

                s.PrevRawRect = curRaw;
                s.PrevMonitorHandle = curMon;
            }
        }

        if (s.Mode != DragMode.Move)
            return;

        // 先用当前鼠标位置试算替身是否已靠近中缝（靠近或已接管时启用跨缝鼠标水平对齐补偿）
        var preSide = _mapper.GetSideForPixelX(curCursor.X);
        var (preUx, preUy) = _mapper.CursorPixelToUnified(curCursor, preSide);
        var preGhost = new UnifiedRect(
            preUx - s.GrabRatioX * s.LockedUnifiedW,
            preUy - s.GrabRatioY * s.LockedUnifiedH,
            s.LockedUnifiedW,
            s.LockedUnifiedH);

        if (s.ProxyActive || _mapper.TouchesSeam(preGhost, marginUnified: 48.0))
        {
            curCursor = _mapper.WarpCursorAcrossSeamIfNeeded(
                curCursor,
                s.PrevCursorPx,
                ref s.TrackedCursorSide,
                out _);
        }
        else
        {
            s.TrackedCursorSide = preSide;
        }
        s.PrevCursorPx = curCursor;

        var (uCurX, uCurY) = _mapper.CursorPixelToUnified(curCursor, s.TrackedCursorSide);
        var ghost = new UnifiedRect(
            uCurX - s.GrabRatioX * s.LockedUnifiedW,
            uCurY - s.GrabRatioY * s.LockedUnifiedH,
            s.LockedUnifiedW,
            s.LockedUnifiedH);
        s.LastGhostRect = ghost;

        if (!s.ProxyActive)
        {
            if (!_mapper.TouchesSeam(ghost, marginUnified: 8.0))
                return;

            // 1. 先点亮双屏 DWM 缩略图覆盖层并刷出一帧，再将真实窗口设为 Alpha=1，确保切换瞬间 0 空帧闪烁
            if (!_canvas.BeginSession(s.Hwnd, curRaw, curVis))
            {
                s.Mode = DragMode.Aborted;
                return;
            }

            RenderGhostFrame(s, ghost, curRaw);
            DwmFlush();

            if (!SafetyGuard.TryHideWindowForProxy(s.Hwnd, out string? failReason))
            {
                _canvas.EndSession();
                s.Mode = DragMode.Aborted;
                Console.WriteLine($"[跳过接管] {DescribeWindow(s.Hwnd)} -> {failReason}");
                return;
            }

            s.ProxyActive = true;
            Console.WriteLine($"[跨缝接管] {DescribeWindow(s.Hwnd)} | 锁定物理尺寸={s.LockedUnifiedW:0}x{s.LockedUnifiedH:0}");
            return;
        }

        // 已处于替身接管状态：仅在替身坐标或源窗口尺寸(WM_DPICHANGED)变化时提交更新
        var curRawSize = new SIZE { cx = curRaw.Width, cy = curRaw.Height };
        if (ghost != s.LastRenderedGhostRect || curRawSize.cx != s.LastRenderedRawSize.cx || curRawSize.cy != s.LastRenderedRawSize.cy)
        {
            RenderGhostFrame(s, ghost, curRaw);
        }
    }

    private void RenderGhostFrame(DragSession s, UnifiedRect ghost, RECT curRaw)
    {
        _mapper.ComputeMonitorSlices(
            ghost,
            out bool hasLeft,
            out RECT leftRect,
            out double lFrac0,
            out double lFrac1,
            out bool hasRight,
            out RECT rightRect,
            out double rFrac0,
            out double rFrac1);

        _canvas!.UpdateSlices(
            hasLeft, leftRect, lFrac0, lFrac1,
            hasRight, rightRect, rFrac0, rFrac1);

        s.LastRenderedGhostRect = ghost;
        s.LastRenderedRawSize = new SIZE { cx = curRaw.Width, cy = curRaw.Height };
    }

    public void FinalizeSession(string trigger)
    {
        StopDragTimer();
        var s = _session;
        _session = null;

        if (s == null || _canvas == null)
            return;

        if (!s.ProxyActive)
            return;

        try
        {
            if (IsWindow(s.Hwnd))
            {
                if (!IsZoomed(s.Hwnd))
                {
                    ApplyPrecisionLanding(s);
                }

                // 先把已就位的真实窗口恢复不透明并等待 DWM 合成一帧，再撤掉覆盖层 -> 落位 0 闪烁
                SafetyGuard.RestoreWindow(s.Hwnd, revertPosition: false);
                DwmFlush();
            }
        }
        finally
        {
            _canvas.EndSession();
            SafetyGuard.RestoreWindow(s.Hwnd, revertPosition: false);
        }

        if (IsWindow(s.Hwnd))
        {
            GetWindowRect(s.Hwnd, out RECT rawFinal);
            GetVisibleRect(s.Hwnd, rawFinal, out RECT visFinal);
            var finalMon = _mapper.FindMonitorForWindow(s.Hwnd);
            Console.WriteLine($"[无缝落位] -> {finalMon.DeviceName} ({finalMon.Scale * 100:0}%) | 可见矩形={visFinal} | 触发={trigger}");
        }
    }

    private void ApplyPrecisionLanding(DragSession s)
    {
        var (targetMon, targetSide, targetVis) = _mapper.ComputeLandingVisibleRect(s.LastGhostRect);

        GetWindowRect(s.Hwnd, out RECT rawBefore);
        GetVisibleRect(s.Hwnd, rawBefore, out RECT visBefore);

        // 若用户在目标屏幕最边缘触发了 Win11 原生分屏贴靠（如窗口高度已被系统自动拉伸为工作区全高），尊重系统贴靠结果
        double expectedTargetH = s.LockedUnifiedH * (targetSide == ScreenSide.Left ? _mapper.LeftScaleY : _mapper.RightScaleY);
        bool cursorAtSnapEdge = s.PrevCursorPx.X <= _mapper.Left.Bounds.Left + 8
                                || s.PrevCursorPx.X >= _mapper.Right.Bounds.Right - 8
                                || s.PrevCursorPx.Y <= targetMon.Bounds.Top + 8;
        if (cursorAtSnapEdge && Math.Abs(visBefore.Height - targetMon.WorkArea.Height) <= 16 && Math.Abs(expectedTargetH - targetMon.WorkArea.Height) > 40)
        {
            return;
        }

        // 第 1 步：先把仍处于 Alpha=1 的真实窗口移到目标显示器内部，确保跨屏时同步触发目标屏 WM_DPICHANGED
        nint prevMon = MonitorFromWindow(s.Hwnd, MONITOR_DEFAULTTONEAREST);
        SetWindowPos(
            s.Hwnd,
            0,
            targetVis.Left,
            targetVis.Top,
            0,
            0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

        if (prevMon != targetMon.Handle)
        {
            DwmFlush();
        }

        // 第 2 步：读取目标屏 DPI 下的不可见边框厚度并严格钳位（防止 DWMWA_EXTENDED_FRAME_BOUNDS 跨 DPI 延迟/失配导致窗口尺寸爆炸）
        GetWindowRect(s.Hwnd, out RECT rawAfter);
        GetVisibleRect(s.Hwnd, rawAfter, out RECT visAfter);

        int rawDiffW = rawAfter.Width - visAfter.Width;
        int rawDiffH = rawAfter.Height - visAfter.Height;
        int insetL, insetT, extraW, extraH;

        if (rawDiffW >= 0 && rawDiffW <= 48 && rawDiffH >= 0 && rawDiffH <= 32)
        {
            insetL = Math.Clamp(visAfter.Left - rawAfter.Left, 0, 24);
            insetT = Math.Clamp(visAfter.Top - rawAfter.Top, 0, 24);
            extraW = rawDiffW;
            extraH = rawDiffH;
        }
        else
        {
            // 若跨 DPI 瞬间 GetWindowRect 与 EXTENDED_FRAME_BOUNDS 差值异常，回退到标准 Win11 边框估算值，绝不放大窗口
            int stdBorder = (int)Math.Round(7 * targetMon.Scale);
            insetL = stdBorder;
            insetT = 0;
            extraW = stdBorder * 2;
            extraH = stdBorder;
        }

        int finalRawX = targetVis.Left - insetL;
        int finalRawY = targetVis.Top - insetT;
        int finalRawW = targetVis.Width + extraW;
        int finalRawH = targetVis.Height + extraH;

        bool resizable = (GetWindowLongPtr(s.Hwnd, GWL_STYLE) & (nint)WS_THICKFRAME) != 0;
        if (resizable)
        {
            SetWindowPos(
                s.Hwnd,
                0,
                finalRawX,
                finalRawY,
                Math.Max(80, finalRawW),
                Math.Max(50, finalRawH),
                SWP_NOZORDER | SWP_NOACTIVATE);
        }
        else
        {
            SetWindowPos(
                s.Hwnd,
                0,
                finalRawX,
                finalRawY,
                0,
                0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    private void AbortCurrentSession(string reason)
    {
        StopDragTimer();
        var s = _session;
        _session = null;
        _canvas?.EndSession();
        if (s != null)
        {
            SafetyGuard.RestoreWindow(s.Hwnd, revertPosition: false);
        }
    }

    private void StartDragTimer()
    {
        if (_timerRunning || _canvas == null || _canvas.LeftCanvasHwnd == 0)
            return;
        timeBeginPeriod(1);
        SetTimer(_canvas.LeftCanvasHwnd, DragTickTimerId, 4, 0);
        _timerRunning = true;
    }

    private void StopDragTimer()
    {
        if (!_timerRunning)
            return;
        if (_canvas != null && _canvas.LeftCanvasHwnd != 0)
        {
            KillTimer(_canvas.LeftCanvasHwnd, DragTickTimerId);
        }
        timeEndPeriod(1);
        _timerRunning = false;
    }

    private bool IsEligibleTopLevelWindow(nint hwnd)
    {
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        if (_canvas != null && (hwnd == _canvas.LeftCanvasHwnd || hwnd == _canvas.RightCanvasHwnd))
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return false;

        nint style = GetWindowLongPtr(hwnd, GWL_STYLE);
        if ((style & (nint)WS_CHILD) != 0)
            return false;

        string cls = GetClassNameStr(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or GhostOverlayCanvas.CanvasClassName)
            return false;

        return true;
    }

    private static bool IsPointNearResizeBorder(POINT pt, RECT visRect, int marginPx)
    {
        bool nearLeftOrRight = Math.Abs(pt.X - visRect.Left) <= marginPx || Math.Abs(pt.X - visRect.Right) <= marginPx;
        bool nearBottom = Math.Abs(pt.Y - visRect.Bottom) <= marginPx;
        bool nearTopEdge = Math.Abs(pt.Y - visRect.Top) <= 5;
        return nearLeftOrRight || nearBottom || nearTopEdge;
    }

    private static void GetVisibleRect(nint hwnd, RECT fallbackRaw, out RECT visRect)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out visRect, Marshal.SizeOf<RECT>()) != 0)
        {
            visRect = fallbackRaw;
        }
    }

    private static string DescribeWindow(nint hwnd)
    {
        string title = GetWindowTitleStr(hwnd);
        string cls = GetClassNameStr(hwnd);
        return $"\"{title}\" ({cls}, 0x{hwnd:X})";
    }

    private static string GetWindowTitleStr(nint hwnd)
    {
        char[] buf = new char[256];
        int len = GetWindowTextW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : "";
    }

    private static string GetClassNameStr(nint hwnd)
    {
        char[] buf = new char[128];
        int len = GetClassNameW(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : "";
    }

    public void Invoke(Action action)
    {
        if (_disposed || !_loopRunning || !_uiThread.IsAlive)
            return;

        if (GetCurrentThreadId() == _uiThreadId)
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        Exception? err = null;
        _pendingActions.Enqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { err = ex; }
            finally { done.Set(); }
        });

        if (!PostThreadMessageW(_uiThreadId, WM_APP_INVOKE, 0, 0))
            return;

        while (!done.Wait(50))
        {
            if (_disposed || !_loopRunning || !_uiThread.IsAlive)
                return;
        }

        if (err != null)
            throw new InvalidOperationException("UI invoke error", err);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Invoke(() => AbortCurrentSession("Dispose"));
        }
        catch
        {
            // ignore
        }
        finally
        {
            _disposed = true;
            try
            {
                PostThreadMessageW(_uiThreadId, WM_QUIT, 0, 0);
                _uiThread.Join(500);
            }
            catch
            {
                // ignore
            }
        }
    }
}
