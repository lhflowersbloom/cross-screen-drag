using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static CrossScreenDrag.NativeMethods;
using Timer = System.Threading.Timer;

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
    public required DpiAwareness Awareness { get; init; }
    public DragMode Mode { get; set; } = DragMode.Undetermined;
    public bool WasZoomed { get; set; }
    public bool HadUnsnapSizeChange { get; set; }
    public int ConsecutiveResizeFrames { get; set; }
    public bool StartedNearBorder { get; init; }
    public bool StartedSnapped { get; init; }

    public RECT PrevRawRect { get; set; }
    public nint PrevMonitorHandle { get; set; }
    public nint InitialMonitorHandle { get; init; }
    public uint InitialDpi { get; init; }
    public bool UnarrangedDuringDrag { get; set; }
    public bool TouchedTopSnapBar { get; set; }
    public POINT PrevCursorPx { get; set; }
    public ScreenSide TrackedCursorSide;

    public double GrabRatioX { get; set; }
    public double GrabRatioY { get; set; }
    public double LockedUnifiedW { get; set; }
    public double LockedUnifiedH { get; set; }
    public double LockedLogicalW { get; set; }
    public double LockedLogicalH { get; set; }
    public SIZE NativeSize { get; set; }

    public bool ProxyActive { get; set; }
    public UnifiedRect LastGhostRect { get; set; }
    public UnifiedRect LastRenderedGhostRect { get; set; }
    public byte LastRenderedOpacity { get; set; } = 255;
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
    private const uint DragTickMessage = WM_APP_INVOKE + 1;

    private readonly MonitorMapper _mapper;
    private Preferences _settings = new();
    private bool _paused;
    private const uint RefreshMessage = WM_APP_INVOKE + 2;
    private bool _refreshPending;

    public void Configure(Preferences settings, bool paused) => Invoke(() =>
    {
        if (_session != null) AbortCurrentSession("SettingsChanged");
        _paused = paused;
        _settings = settings;
        _mapper.Calibrate(settings);
    });

    public void RefreshScreens() => Invoke(RebuildDisplays);

    private void RebuildDisplays()
    {
        AbortCurrentSession("DisplayChange");
        if (_mapper.Refresh()) _canvas?.RebuildCanvases();
        _refreshPending = false;
        DisplaysChanged?.Invoke();
    }
    public event Action? DisplaysChanged;
    private readonly bool _trace;
    private readonly bool _selfTest;
    internal POINT TestCursor;
    internal nint InputTestWindow { get; set; }
    internal DragSession? ActiveDrag => _session;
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
    private Timer? _dragTimer;
    private int _tickPending;
    internal Action? FrameSubmitted { get; set; }
    private volatile bool _loopRunning;
    private volatile bool _disposed;
    private DragSession? _session;

    public bool HotkeyRegistered { get; private set; }
    public bool HooksInstalled { get; private set; }

    public DragCoordinator(MonitorMapper mapper, bool trace = false, bool selfTest = false)
    {
        _mapper = mapper;
        _trace = trace;
        _selfTest = selfTest;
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
            EVENT_SYSTEM_MOVESIZESTART,
            EVENT_SYSTEM_MOVESIZEEND,
            0,
            _winEventDelegate,
            0,
            0,
            hookFlags);

        // 空闲时不订阅全桌面的窗口位置变化。拖动期再监听目标进程，定时器也会检查窗口有效性。
        HooksInstalled = _hookMoveSize != 0;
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

                if (msg.hwnd == 0 && msg.message == RefreshMessage)
                {
                    RebuildDisplays();
                    continue;
                }

                if (msg.hwnd == 0 && msg.message == DragTickMessage)
                {
                    Interlocked.Exchange(ref _tickPending, 0);
                    if (_dragTimer != null) OnDragStep();
                    continue;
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
            if (HotkeyRegistered) UnregisterHotKey(0, EmergencyHotkeyId);
            _canvas?.Dispose();
        }
    }

    private nint CanvasWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg is WM_DISPLAYCHANGE or 0x02E0 /* WM_DPICHANGED */ && _canvas != null &&
            (hWnd == _canvas.LeftCanvasHwnd || hWnd == _canvas.RightCanvasHwnd))
        {
            if (!_refreshPending) _refreshPending = PostThreadMessageW(_uiThreadId, RefreshMessage, 0, 0);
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
        if (_paused || hwnd == 0 || (_selfTest && hwnd != InputTestWindow))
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
                    if ((GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0)
                    {
                        AbortCurrentSession("Escape");
                        break;
                    }
                    FinalizeSession("EVENT_SYSTEM_MOVESIZEEND");
                }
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

        if (_paused || !_mapper.IsDualMonitor || !IsEligibleTopLevelWindow(hwnd))
            return;

        if (!GetWindowRect(hwnd, out RECT rawRect) || rawRect.Width <= 0 || rawRect.Height <= 0) return;
        GetVisibleRect(hwnd, rawRect, out RECT visRect);
        POINT cursorPx = TestCursor;
        if (!simulatedTest && (!GetCursorPos(out cursorPx) ||
            ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) == 0)) return;

        bool wasZoomed = IsZoomed(hwnd);
        bool arranged = IsWindowArranged(hwnd);
        var work = _mapper.FindMonitorForWindow(hwnd).WorkArea;
        bool nearBorder = !wasZoomed && IsPointNearResizeBorder(cursorPx, visRect, marginPx: 10);
        nint initMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

        var session = new DragSession
        {
            Hwnd = hwnd,
            Awareness = GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd)),
            WasZoomed = wasZoomed,
            StartedNearBorder = nearBorder,
            StartedSnapped = arranged || ((Math.Abs(visRect.Top - work.Top) <= 16 || Math.Abs(visRect.Bottom - work.Bottom) <= 16)
                && (Math.Abs(visRect.Left - work.Left) <= 16 || Math.Abs(visRect.Right - work.Right) <= 16 || Math.Abs(visRect.Height - work.Height) <= 16)),
            PrevRawRect = rawRect,
            PrevMonitorHandle = initMon,
            InitialMonitorHandle = initMon,
            InitialDpi = GetDpiForWindow(hwnd),
            UnarrangedDuringDrag = !arranged,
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
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                _hookLocation = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, _winEventDelegate!, pid, 0, WINEVENT_OUTOFCONTEXT);
                _hookDestroy = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_DESTROY, 0, _winEventDelegate!, pid, 0, WINEVENT_OUTOFCONTEXT);
            }
            StartDragTimer();
        }
    }

    private void CaptureAnchor(DragSession session, RECT visRect, POINT cursorPx)
    {
        var srcMon = _mapper.FindMonitorForWindow(session.Hwnd);
        if (_trace) Console.WriteLine($"[锚点] {srcMon.DeviceName} {visRect} cursor={cursorPx.X},{cursorPx.Y} unsnap={session.HadUnsnapSizeChange}");
        if (session.Awareness is DpiAwareness.System or DpiAwareness.Unaware)
        {
            // 起拖时 System 上下文读回的尺寸可能仍是右屏物理像素。使用 PMv2 物理矩形与源屏 DPI 明确换算。
            uint dpi = GetDpiForWindow(session.Hwnd);
            if (dpi > 0 && srcMon.DpiX > 0 && srcMon.DpiY > 0 && GetWindowRect(session.Hwnd, out var raw))
            {
                session.NativeSize = new SIZE
                {
                    cx = (int)Math.Round(raw.Width * (double)dpi / srcMon.DpiX),
                    cy = (int)Math.Round(raw.Height * (double)dpi / srcMon.DpiY)
                };
            }
        }
        var (uW, uH) = _mapper.WindowSizeToUnified(visRect, srcMon);
        session.LockedUnifiedW = Math.Max(60, uW);
        session.LockedUnifiedH = Math.Max(40, uH);
        uint winDpi = GetDpiForWindow(session.Hwnd);
        if (winDpi > 0)
        {
            session.LockedLogicalW = visRect.Width * 96.0 / winDpi;
            session.LockedLogicalH = visRect.Height * 96.0 / winDpi;
        }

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

        if (!IsWindow(s.Hwnd) || !IsWindowVisible(s.Hwnd))
        {
            AbortCurrentSession("WindowHiddenOrInvalid");
            return;
        }
        if (!IsWindowArranged(s.Hwnd)) s.UnarrangedDuringDrag = true;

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

        if (!GetWindowRect(s.Hwnd, out RECT curRaw) || IsIconic(s.Hwnd))
        {
            AbortCurrentSession("WindowUnavailable");
            return;
        }
        RECT curVis = default;
        if (!s.ProxyActive || s.WasZoomed) GetVisibleRect(s.Hwnd, curRaw, out curVis);
        POINT curCursor = TestCursor;
        if (!s.IsSimulatedTest && !GetCursorPos(out curCursor)) return;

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
                        // 跨屏切换也可能同时改变四条边；贴靠撕下或仍在起点屏（同 DPI）发生的尺寸变化才重新取锚点。
                        if (s.StartedSnapped || (curMon == s.InitialMonitorHandle && GetDpiForWindow(s.Hwnd) == s.InitialDpi))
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

        // 仅在翻越边界或撞到盲区时需要补偿，普通帧只换算一次。
        var rawCursor = curCursor;
        var preSide = _mapper.GetSideForPixelX(curCursor.X);
        bool crossed = preSide != s.TrackedCursorSide;
        if (crossed || curCursor.X == _mapper.SeamPixelX - 1)
        {
            curCursor = _mapper.WarpCursorAcrossSeamIfNeeded(
                curCursor,
                s.PrevCursorPx,
                ref s.TrackedCursorSide,
                out _, simulate: s.IsSimulatedTest);
            if (s.IsSimulatedTest) TestCursor = curCursor;
        }
        s.PrevCursorPx = curCursor;

        var (uCurX, uCurY) = _mapper.CursorPixelToUnified(curCursor, s.TrackedCursorSide);
        var ghost = new UnifiedRect(
            uCurX - s.GrabRatioX * s.LockedUnifiedW,
            uCurY - s.GrabRatioY * s.LockedUnifiedH,
            s.LockedUnifiedW,
            s.LockedUnifiedH);
        s.LastGhostRect = ghost;
        if (_trace)
            Console.WriteLine($"[帧 {Environment.TickCount64}] {s.Awareness} 鼠标=({rawCursor.X},{rawCursor.Y})->({curCursor.X},{curCursor.Y}) 替身=({ghost.Left:F2},{ghost.Top:F2}) {ghost.Width:F2}x{ghost.Height:F2} 真窗={curRaw}");

        if (!s.ProxyActive)
        {
            if (!crossed && !_mapper.TouchesSeam(ghost, marginUnified: 8.0))
                return;

            // 1. 先点亮双屏 DWM 缩略图覆盖层并刷出一帧，再将真实窗口设为 Alpha=1，确保切换瞬间 0 空帧闪烁
            if (!_canvas.BeginSession(s.Hwnd, curRaw, curVis))
            {
                s.Mode = DragMode.Aborted;
                return;
            }

            if (!RenderGhostFrame(s, ghost, curRaw) || DwmFlush() != 0)
            {
                AbortCurrentSession("DwmUnavailable");
                return;
            }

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

        // 已处于替身接管状态：检测贴靠区半透明让位、拖动中逻辑尺寸变化，并按需提交更新
        bool inSnapZone = !s.IsSimulatedTest && !_mapper.TouchesSeam(ghost, 2.0) && IsInSnapTriggerZone(s, curCursor);
        if (s.Awareness == DpiAwareness.PerMonitor && !inSnapZone && !IsWindowArranged(s.Hwnd))
        {
            var liveMon = _mapper.FindMonitorForWindow(s.Hwnd);
            uint liveDpi = GetDpiForWindow(s.Hwnd);
            if (liveDpi == liveMon.DpiX && liveDpi > 0 && curRaw.Left >= liveMon.Bounds.Left && curRaw.Right <= liveMon.Bounds.Right)
            {
                GetVisibleRect(s.Hwnd, curRaw, out RECT liveVis);
                double logW = liveVis.Width * 96.0 / liveDpi;
                double logH = liveVis.Height * 96.0 / liveDpi;
                if (s.LockedLogicalW > 0 && (Math.Abs(logW - s.LockedLogicalW) > Math.Max(36, s.LockedLogicalW * 0.15)
                    || Math.Abs(logH - s.LockedLogicalH) > Math.Max(36, s.LockedLogicalH * 0.15)))
                {
                    s.LockedLogicalW = logW;
                    s.LockedLogicalH = logH;
                    (s.LockedUnifiedW, s.LockedUnifiedH) = _mapper.WindowSizeToUnified(liveVis, liveMon);
                    ghost = new UnifiedRect(
                        uCurX - s.GrabRatioX * s.LockedUnifiedW,
                        uCurY - s.GrabRatioY * s.LockedUnifiedH,
                        s.LockedUnifiedW,
                        s.LockedUnifiedH);
                    s.LastGhostRect = ghost;
                }
            }
        }
        byte targetOpacity = inSnapZone ? (byte)105 : (byte)255;
        var curRawSize = new SIZE { cx = curRaw.Width, cy = curRaw.Height };
        if (ghost != s.LastRenderedGhostRect || targetOpacity != s.LastRenderedOpacity ||
            curRawSize.cx != s.LastRenderedRawSize.cx || curRawSize.cy != s.LastRenderedRawSize.cy)
        {
            if (!RenderGhostFrame(s, ghost, curRaw, targetOpacity)) AbortCurrentSession("DwmUpdateFailed");
        }
    }

    private bool IsInSnapTriggerZone(DragSession s, POINT pt)
    {
        var mon = s.TrackedCursorSide == ScreenSide.Left ? _mapper.Left : _mapper.Right;
        bool atTop = pt.Y <= mon.Bounds.Top + 12;
        bool atOuterX = (s.TrackedCursorSide == ScreenSide.Left && pt.X <= _mapper.Left.Bounds.Left + 12)
                        || (s.TrackedCursorSide == ScreenSide.Right && pt.X >= _mapper.Right.Bounds.Right - 12);
        int centerX = (mon.Bounds.Left + mon.Bounds.Right) / 2;
        int halfBarW = (int)Math.Round(240 * mon.Scale);
        int flyoutH = (int)Math.Round(175 * mon.Scale);
        if (atTop && Math.Abs(pt.X - centerX) <= halfBarW) s.TouchedTopSnapBar = true;
        else if (pt.Y > mon.Bounds.Top + flyoutH || Math.Abs(pt.X - centerX) > (int)(halfBarW * 1.4)) s.TouchedTopSnapBar = false;
        return atTop || atOuterX || s.TouchedTopSnapBar;
    }

    private bool RenderGhostFrame(DragSession s, UnifiedRect ghost, RECT curRaw, byte opacity = 255)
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

        if (!_canvas!.UpdateSlices(
            hasLeft, leftRect, lFrac0, lFrac1,
            hasRight, rightRect, rFrac0, rFrac1, opacity)) return false;

        s.LastRenderedGhostRect = ghost;
        s.LastRenderedOpacity = opacity;
        FrameSubmitted?.Invoke();
        s.LastRenderedRawSize = new SIZE { cx = curRaw.Width, cy = curRaw.Height };
        return true;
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
            if (IsWindow(s.Hwnd) && IsWindowVisible(s.Hwnd))
            {
                if (!IsZoomed(s.Hwnd) && !IsIconic(s.Hwnd))
                {
                    ApplyPrecisionLanding(s);
                    AlignGhostForHandoff(s);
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

    private void AlignGhostForHandoff(DragSession s)
    {
        var ghost = s.LastGhostRect;
        if (ghost.Left >= _mapper.RightOriginX || ghost.Right <= MonitorMapper.SeamUnifiedX ||
            !GetWindowRect(s.Hwnd, out var raw)) return;
        var (target, side, expected) = _mapper.ComputeLandingVisibleRect(ghost);
        GetVisibleRect(s.Hwnd, raw, out var actual);
        // 贴靠、应用自行改尺寸、DWM 仍给出旧矩形时不插入过渡帧。
        if (Math.Abs(actual.Left - expected.Left) > 12 || Math.Abs(actual.Top - expected.Top) > 12 ||
            Math.Abs(actual.Width - expected.Width) > 12 || Math.Abs(actual.Height - expected.Height) > 12) return;
        var (x, y) = _mapper.CursorPixelToUnified(new POINT { X = actual.Left, Y = actual.Top }, side);
        var (w, h) = _mapper.WindowSizeToUnified(actual, target);
        var end = new UnifiedRect(x, y, w, h);
        // 按合成帧推进，最多两帧；低刷新率或忙碌时直接切到落点。
        if (_settings.Animate && Math.Abs(x - ghost.Left) > 40 && !s.IsSimulatedTest && (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (double fraction in new[] { 0.50, 0.85 })
            {
                RenderGhostFrame(s, ghost with { Left = ghost.Left + (x - ghost.Left) * fraction }, raw);
                if (DwmFlush() != 0 || System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 15 ||
                    (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) break;
            }
        }
        RenderGhostFrame(s, end, raw);
    }

    private void ApplyPrecisionLanding(DragSession s)
    {
        var (targetMon, targetSide, targetVis) = _mapper.ComputeLandingVisibleRect(s.LastGhostRect);

        if (!GetWindowRect(s.Hwnd, out RECT rawBefore)) return;
        GetVisibleRect(s.Hwnd, rawBefore, out RECT visBefore);

        // 若用户在目标屏幕触发了 Win11 原生分屏贴靠或 Snap Layouts（含顶中三栏），尊重系统贴靠结果
        if (s.UnarrangedDuringDrag && IsWindowArranged(s.Hwnd))
        {
            Console.WriteLine($"[保留贴靠] IsWindowArranged {DescribeWindow(s.Hwnd)}");
            return;
        }
        bool cursorAtSnapEdge = s.PrevCursorPx.X <= _mapper.Left.Bounds.Left + 8
                                || s.PrevCursorPx.X >= _mapper.Right.Bounds.Right - 8
                                || s.PrevCursorPx.Y <= targetMon.Bounds.Top + 8;
        var actualMon = _mapper.FindMonitorForWindow(s.Hwnd);
        var work = actualMon.WorkArea;
        bool fullWorkH = Math.Abs(visBefore.Top - work.Top) <= 12 && Math.Abs(visBefore.Bottom - work.Bottom) <= 12;
        bool cornerOrHalf = (Math.Abs(visBefore.Top - work.Top) <= 12 || Math.Abs(visBefore.Bottom - work.Bottom) <= 12)
                            && (Math.Abs(visBefore.Left - work.Left) <= 12 || Math.Abs(visBefore.Right - work.Right) <= 12)
                            && (Math.Abs(visBefore.Height - work.Height / 2) <= 20 || Math.Abs(visBefore.Width - work.Width) <= 20);
        double expW = s.LockedUnifiedW * (actualMon.Handle == _mapper.Left.Handle ? _mapper.LeftScaleX : _mapper.RightScaleX);
        double expH = s.LockedUnifiedH * (actualMon.Handle == _mapper.Left.Handle ? _mapper.LeftScaleY : _mapper.RightScaleY);
        bool sizeChangedBySnap = Math.Abs(visBefore.Width - expW) > 36 || Math.Abs(visBefore.Height - expH) > 36;
        bool cursorNearSnap = s.PrevCursorPx.X <= _mapper.Left.Bounds.Left + 16
                              || s.PrevCursorPx.X >= _mapper.Right.Bounds.Right - 16
                              || s.PrevCursorPx.Y <= actualMon.Bounds.Top + (int)Math.Round(180 * actualMon.Scale)
                              || Math.Abs(s.PrevCursorPx.X - _mapper.SeamPixelX) <= 16;
        if ((fullWorkH || cornerOrHalf) && sizeChangedBySnap && cursorNearSnap)
        {
            Console.WriteLine($"[保留贴靠] {DescribeWindow(s.Hwnd)} | {visBefore}");
            return;
        }

        // System/Unaware 的位图缩放交给 Windows，禁止将物理尺寸写回虚拟坐标。
        if (s.Awareness != DpiAwareness.PerMonitor)
        {
            uint dpi = GetDpiForWindow(s.Hwnd);
            if (dpi == 0 || targetMon.DpiX == 0 || targetMon.DpiY == 0) return;
            var source = _mapper.FindMonitorForWindow(s.Hwnd);
            double insetX = Math.Clamp(visBefore.Left - rawBefore.Left, 0, 24) / source.Scale;
            double insetY = Math.Clamp(visBefore.Top - rawBefore.Top, 0, 24) / source.Scale;
            int x = (int)Math.Round((targetVis.Left / (double)targetMon.DpiX - insetX / 96) * dpi);
            int y = (int)Math.Round((targetVis.Top / (double)targetMon.DpiY - insetY / 96) * dpi);
            nint previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(s.Hwnd));
            if (previous == 0) return;
            try
            {
                if (!SetWindowPos(s.Hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE))
                {
                    Console.WriteLine($"[落位失败] {s.Awareness} Win32={Marshal.GetLastWin32Error()}");
                    return;
                }
                // WinUI 可能在原生拖动循环中自行改变大小。只在目标窗口自身的坐标系内比较和恢复。
                var locked = s.NativeSize;
                if (!cursorAtSnapEdge && locked.cx > 0 && locked.cy > 0 && !IsZoomed(s.Hwnd) &&
                    (GetWindowLongPtr(s.Hwnd, GWL_STYLE) & (nint)WS_THICKFRAME) != 0 &&
                    GetWindowRect(s.Hwnd, out var actual) &&
                    (Math.Abs(actual.Width - locked.cx) > 3 || Math.Abs(actual.Height - locked.cy) > 3))
                {
                    Console.WriteLine($"[还原异常尺寸] {actual.Width}x{actual.Height} -> {locked.cx}x{locked.cy}");
                    if (!SetWindowPos(s.Hwnd, 0, x, y, locked.cx, locked.cy, SWP_NOZORDER | SWP_NOACTIVATE))
                        Console.WriteLine($"[尺寸还原失败] Win32={Marshal.GetLastWin32Error()}");
                }
            }
            finally { SetThreadDpiAwarenessContext(previous); }
            return;
        }

        // 第 1 步：先把仍处于 Alpha=1 的真实窗口完全移入目标显示器内部，确保跨屏时同步触发目标屏 WM_DPICHANGED
        nint prevMon = MonitorFromWindow(s.Hwnd, MONITOR_DEFAULTTONEAREST);
        int step1X = Math.Clamp(targetVis.Left, targetMon.Bounds.Left,
            Math.Max(targetMon.Bounds.Left, targetMon.Bounds.Right - Math.Min(rawBefore.Width, targetMon.Bounds.Width)));
        int step1Y = Math.Clamp(targetVis.Top, targetMon.Bounds.Top,
            Math.Max(targetMon.Bounds.Top, targetMon.Bounds.Bottom - Math.Min(rawBefore.Height, targetMon.Bounds.Height)));
        SetWindowPos(
            s.Hwnd,
            0,
            step1X,
            step1Y,
            0,
            0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

        if (prevMon != targetMon.Handle || GetDpiForWindow(s.Hwnd) != targetMon.DpiX)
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

            // 若目标应用因 WM_GETMINMAXINFO 最小宽度限制导致右侧/左侧仍探出中缝，重新钳回目标屏内
            if (_mapper.IsDualMonitor && GetWindowRect(s.Hwnd, out RECT rawPost))
            {
                GetVisibleRect(s.Hwnd, rawPost, out RECT visPost);
                if (targetSide == ScreenSide.Left && visPost.Right > _mapper.Left.Bounds.Right)
                {
                    int clampedLeft = Math.Max(_mapper.Left.Bounds.Left, _mapper.Left.Bounds.Right - visPost.Width) - (visPost.Left - rawPost.Left);
                    SetWindowPos(s.Hwnd, 0, clampedLeft, rawPost.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                else if (targetSide == ScreenSide.Right && visPost.Left < _mapper.Right.Bounds.Left)
                {
                    int clampedLeft = _mapper.Right.Bounds.Left - (visPost.Left - rawPost.Left);
                    SetWindowPos(s.Hwnd, 0, clampedLeft, rawPost.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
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
        if (_dragTimer != null || _canvas == null || _canvas.LeftCanvasHwnd == 0)
            return;
        timeBeginPeriod(1);
        // USER32 SetTimer 最小 10ms。线程池只投递消息，所有窗口操作仍在 STA 线程执行。
        _dragTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _tickPending, 1) == 0 &&
                !PostThreadMessageW(_uiThreadId, DragTickMessage, 0, 0))
                Interlocked.Exchange(ref _tickPending, 0);
        }, null, 4, 4);
    }

    private void StopDragTimer()
    {
        if (_hookLocation != 0) { UnhookWinEvent(_hookLocation); _hookLocation = 0; }
        if (_hookDestroy != 0) { UnhookWinEvent(_hookDestroy); _hookDestroy = 0; }
        if (_dragTimer == null) return;
        _dragTimer.Dispose();
        _dragTimer = null;
        timeEndPeriod(1);
    }

    private bool IsEligibleTopLevelWindow(nint hwnd)
    {
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        if (_canvas != null && (hwnd == _canvas.LeftCanvasHwnd || hwnd == _canvas.RightCanvasHwnd))
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return false;

        if (_settings.Excluded.Length != 0)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                if (_settings.Excluded.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase)) return false;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }

        nint style = GetWindowLongPtr(hwnd, GWL_STYLE);
        if ((style & (nint)WS_CHILD) != 0)
            return false;

        nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        if ((exStyle & (nint)(WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) != 0)
            return false;

        string cls = GetClassNameStr(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland"
            or "Windows.UI.Core.CoreWindow" or "MultitaskingViewFrame" or "ForegroundStaging"
            or GhostOverlayCanvas.CanvasClassName)
            return false;

        if (!IsZoomed(hwnd) && (style & (nint)WS_CAPTION) == 0 && GetWindowRect(hwnd, out RECT wr))
        {
            var mon = _mapper.FindMonitorForWindow(hwnd);
            if (wr.Left <= mon.Bounds.Left && wr.Top <= mon.Bounds.Top &&
                wr.Right >= mon.Bounds.Right && wr.Bottom >= mon.Bounds.Bottom)
                return false;
        }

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
        string cls = GetClassNameStr(hwnd);
        return $"{cls} (0x{hwnd:X})";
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
