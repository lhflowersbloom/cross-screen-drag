using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static Step1Verify.NativeMethods;

namespace Step1Verify;

internal sealed class OverlayHost : IDisposable
{
    private const string WindowClassName = "CrossScreenGhostOverlay_Step1";
    private const int EmergencyHotkeyId = 0x5101;

    private readonly Thread _uiThread;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly ConcurrentQueue<Action> _pendingActions = new();
    private readonly Dictionary<nint, nint> _windowBitmaps = new(); // overlayHwnd -> memDC for bitmap paint
    private readonly Dictionary<nint, SIZE> _windowSizes = new();

    private WndProcDelegate? _wndProcDelegate;
    private uint _uiThreadId;
    private bool _hotkeyRegistered;
    private volatile bool _loopRunning;
    private volatile bool _disposed;

    private nint _leftHwnd;
    private nint _rightHwnd;
    private nint _leftThumb;
    private nint _rightThumb;
    private nint _leftMemDc;
    private nint _leftDib;
    private nint _rightMemDc;
    private nint _rightDib;

    public bool HotkeyRegistered => _hotkeyRegistered;

    public OverlayHost()
    {
        _uiThread = new Thread(UiThreadLoop)
        {
            IsBackground = true,
            Name = "OverlayWin32UiThread"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        _readyEvent.Wait();

        SafetyGuard.RegisterOverlayCleanup(() =>
        {
            try { Invoke(DestroyOverlaysInternal); } catch { /* ignore */ }
        });
    }

    private void UiThreadLoop()
    {
        _uiThreadId = GetCurrentThreadId();
        _wndProcDelegate = WndProc;

        nint hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInst,
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = WindowClassName
        };
        RegisterClassExW(ref wc);

        _hotkeyRegistered = RegisterHotKey(
            0,
            EmergencyHotkeyId,
            MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT,
            VK_Q);

        _loopRunning = true;
        _readyEvent.Set();

        try
        {
            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                if (msg.hwnd == 0 && msg.message == WM_HOTKEY && (int)msg.wParam == EmergencyHotkeyId)
                {
                    Console.WriteLine("\n[紧急退出] 捕获全局热键 Ctrl+Alt+Shift+Q，立刻恢复所有窗口！");
                    DestroyOverlaysInternal();
                    _disposed = true;
                    SafetyGuard.RestoreAll("GlobalHotkey Ctrl+Alt+Shift+Q");
                    Environment.Exit(0);
                }

                if (msg.hwnd == 0 && msg.message == WM_APP_INVOKE)
                {
                    DrainPendingActions();
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            _loopRunning = false;
            DestroyOverlaysInternal();
            if (_hotkeyRegistered)
            {
                UnregisterHotKey(0, EmergencyHotkeyId);
            }
        }
    }

    private void DrainPendingActions()
    {
        while (_pendingActions.TryDequeue(out var action))
        {
            action();
        }
    }

    private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_ERASEBKGND)
        {
            if (_windowBitmaps.ContainsKey(hWnd))
                return 1;
        }
        else if (msg == WM_PAINT)
        {
            if (_windowBitmaps.TryGetValue(hWnd, out nint memDc) && _windowSizes.TryGetValue(hWnd, out SIZE sz))
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                StretchBlt(hdc, 0, 0, sz.cx, sz.cy, memDc, 0, 0, sz.cx, sz.cy, SRCCOPY);
                EndPaint(hWnd, ref ps);
                return 0;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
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
        Exception? error = null;
        _pendingActions.Enqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });

        if (!PostThreadMessageW(_uiThreadId, WM_APP_INVOKE, 0, 0))
            return;

        while (!done.Wait(50))
        {
            if (_disposed || !_loopRunning || !_uiThread.IsAlive)
                return;
        }

        if (error != null)
            throw new InvalidOperationException("UI thread invocation failed", error);
    }

    public (int HrLeft, int HrRight, SIZE ThumbSourceSize) ShowDwmThumbnailSplit(
        nint targetHwnd,
        RECT rawWinRect,
        RECT visibleWinRect,
        RECT leftDest,
        RECT rightDest,
        double splitRatio)
    {
        int hrL = 0, hrR = 0;
        SIZE srcSize = default;

        Invoke(() =>
        {
            DestroyOverlaysInternal();

            _leftHwnd = CreateOverlayWindow(leftDest, glassSheet: true);
            _rightHwnd = CreateOverlayWindow(rightDest, glassSheet: true);

            hrL = DwmRegisterThumbnail(_leftHwnd, targetHwnd, out _leftThumb);
            hrR = DwmRegisterThumbnail(_rightHwnd, targetHwnd, out _rightThumb);

            if (hrL == 0 && _leftThumb != 0)
            {
                DwmQueryThumbnailSourceSize(_leftThumb, out srcSize);
            }

            // 判断缩略图纹理坐标系对应 GetWindowRect 还是 DWMWA_EXTENDED_FRAME_BOUNDS
            int insetLeft = visibleWinRect.Left - rawWinRect.Left;
            int insetTop = visibleWinRect.Top - rawWinRect.Top;
            int visW = visibleWinRect.Width;
            int visH = visibleWinRect.Height;

            if (srcSize.cx > 0 && Math.Abs(srcSize.cx - visW) < Math.Abs(srcSize.cx - rawWinRect.Width))
            {
                insetLeft = 0;
                insetTop = 0;
                visW = srcSize.cx;
                visH = srcSize.cy;
            }

            int splitPx = (int)Math.Round(visW * splitRatio);

            if (hrL == 0 && _leftThumb != 0)
            {
                var propsL = new DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = new RECT { Left = 0, Top = 0, Right = leftDest.Width, Bottom = leftDest.Height },
                    rcSource = new RECT
                    {
                        Left = insetLeft,
                        Top = insetTop,
                        Right = insetLeft + splitPx,
                        Bottom = insetTop + visH
                    },
                    opacity = 255,
                    fVisible = 1,
                    fSourceClientAreaOnly = 0
                };
                hrL = DwmUpdateThumbnailProperties(_leftThumb, ref propsL);
            }

            if (hrR == 0 && _rightThumb != 0)
            {
                var propsR = new DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = new RECT { Left = 0, Top = 0, Right = rightDest.Width, Bottom = rightDest.Height },
                    rcSource = new RECT
                    {
                        Left = insetLeft + splitPx,
                        Top = insetTop,
                        Right = insetLeft + visW,
                        Bottom = insetTop + visH
                    },
                    opacity = 255,
                    fVisible = 1,
                    fSourceClientAreaOnly = 0
                };
                hrR = DwmUpdateThumbnailProperties(_rightThumb, ref propsR);
            }

            ShowWindow(_leftHwnd, SW_SHOWNOACTIVATE);
            ShowWindow(_rightHwnd, SW_SHOWNOACTIVATE);
        });

        return (hrL, hrR, srcSize);
    }

    public (bool Success, double CaptureMs) ShowPrintWindowSplit(
        nint targetHwnd,
        RECT rawWinRect,
        RECT visibleWinRect,
        RECT leftDest,
        RECT rightDest,
        double splitRatio)
    {
        bool ok = false;
        double elapsedMs = 0;

        Invoke(() =>
        {
            DestroyOverlaysInternal();

            int rawW = Math.Max(1, rawWinRect.Width);
            int rawH = Math.Max(1, rawWinRect.Height);

            nint screenDc = GetDC(0);
            nint srcDc = CreateCompatibleDC(screenDc);
            nint srcDib = CreateDib32(screenDc, rawW, rawH);
            nint oldSrc = SelectObject(srcDc, srcDib);

            try
            {
                var sw = Stopwatch.StartNew();
                ok = PrintWindow(targetHwnd, srcDc, PW_RENDERFULLCONTENT);
                sw.Stop();
                elapsedMs = sw.Elapsed.TotalMilliseconds;

                int insetLeft = Math.Max(0, visibleWinRect.Left - rawWinRect.Left);
                int insetTop = Math.Max(0, visibleWinRect.Top - rawWinRect.Top);
                int visW = Math.Min(rawW - insetLeft, visibleWinRect.Width);
                int visH = Math.Min(rawH - insetTop, visibleWinRect.Height);
                int splitPx = (int)Math.Round(visW * splitRatio);

                // 生成左屏预缩放位图 (1.5x / 4K)
                (_leftMemDc, _leftDib) = CreateScaledSlice(
                    screenDc, srcDc,
                    insetLeft, insetTop, splitPx, visH,
                    leftDest.Width, leftDest.Height);

                // 生成右屏预缩放位图 (1.0x / 2K)
                (_rightMemDc, _rightDib) = CreateScaledSlice(
                    screenDc, srcDc,
                    insetLeft + splitPx, insetTop, visW - splitPx, visH,
                    rightDest.Width, rightDest.Height);

                _leftHwnd = CreateOverlayWindow(leftDest, glassSheet: false);
                _rightHwnd = CreateOverlayWindow(rightDest, glassSheet: false);

                _windowBitmaps[_leftHwnd] = _leftMemDc;
                _windowSizes[_leftHwnd] = new SIZE { cx = leftDest.Width, cy = leftDest.Height };

                _windowBitmaps[_rightHwnd] = _rightMemDc;
                _windowSizes[_rightHwnd] = new SIZE { cx = rightDest.Width, cy = rightDest.Height };

                ShowWindow(_leftHwnd, SW_SHOWNOACTIVATE);
                ShowWindow(_rightHwnd, SW_SHOWNOACTIVATE);
                InvalidateRect(_leftHwnd, 0, false);
                InvalidateRect(_rightHwnd, 0, false);
            }
            finally
            {
                SelectObject(srcDc, oldSrc);
                DeleteObject(srcDib);
                DeleteDC(srcDc);
                ReleaseDC(0, screenDc);
            }
        });

        return (ok, elapsedMs);
    }

    private static (nint MemDc, nint Dib) CreateScaledSlice(
        nint screenDc, nint srcDc,
        int srcX, int srcY, int srcW, int srcH,
        int dstW, int dstH)
    {
        dstW = Math.Max(1, dstW);
        dstH = Math.Max(1, dstH);
        nint memDc = CreateCompatibleDC(screenDc);
        nint dib = CreateDib32(screenDc, dstW, dstH);
        SelectObject(memDc, dib);
        SetStretchBltMode(memDc, HALFTONE);
        SetBrushOrgEx(memDc, 0, 0, 0);
        StretchBlt(memDc, 0, 0, dstW, dstH, srcDc, srcX, srcY, Math.Max(1, srcW), Math.Max(1, srcH), SRCCOPY);
        return (memDc, dib);
    }

    private static nint CreateDib32(nint hdc, int width, int height)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };
        return CreateDIBSection(hdc, ref bmi, DIB_RGB_COLORS, out _, 0, 0);
    }

    private static nint CreateOverlayWindow(RECT rect, bool glassSheet)
    {
        nint hInst = GetModuleHandleW(null);
        uint exStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;
        nint hwnd = CreateWindowExW(
            exStyle,
            WindowClassName,
            "CrossScreenGhostProxy",
            WS_POPUP,
            rect.Left,
            rect.Top,
            Math.Max(1, rect.Width),
            Math.Max(1, rect.Height),
            0,
            0,
            hInst,
            0);

        SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);

        // 禁用 Win11 自动圆角，保证双屏中缝拼接边 100% 笔直无缺口
        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        if (glassSheet)
        {
            var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }

        return hwnd;
    }

    public void HideOverlays()
    {
        Invoke(DestroyOverlaysInternal);
    }

    private void DestroyOverlaysInternal()
    {
        _windowBitmaps.Clear();
        _windowSizes.Clear();

        if (_leftThumb != 0)
        {
            DwmUnregisterThumbnail(_leftThumb);
            _leftThumb = 0;
        }
        if (_rightThumb != 0)
        {
            DwmUnregisterThumbnail(_rightThumb);
            _rightThumb = 0;
        }

        if (_leftHwnd != 0)
        {
            DestroyWindow(_leftHwnd);
            _leftHwnd = 0;
        }
        if (_rightHwnd != 0)
        {
            DestroyWindow(_rightHwnd);
            _rightHwnd = 0;
        }

        if (_leftMemDc != 0)
        {
            DeleteDC(_leftMemDc);
            _leftMemDc = 0;
        }
        if (_leftDib != 0)
        {
            DeleteObject(_leftDib);
            _leftDib = 0;
        }
        if (_rightMemDc != 0)
        {
            DeleteDC(_rightMemDc);
            _rightMemDc = 0;
        }
        if (_rightDib != 0)
        {
            DeleteObject(_rightDib);
            _rightDib = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Invoke(DestroyOverlaysInternal);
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
