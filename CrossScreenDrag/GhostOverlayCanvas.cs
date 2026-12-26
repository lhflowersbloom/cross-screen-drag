using System.Runtime.InteropServices;
using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

/// <summary>
/// 双屏静态全屏穿透玻璃画布：
/// 左、右屏各预创建一块静止不动的透明穿透 DWM 画布（外侧非中缝边外扩 1px 以规避 Windows 全屏独占游戏检测）。
/// 拖动过程中【零窗口 Resize】，每帧仅向 DWM 提交两次 DwmUpdateThumbnailProperties（耗时 < 0.08ms）。
/// </summary>
internal sealed class GhostOverlayCanvas : IDisposable
{
    public const string CanvasClassName = "CrossScreenDrag_GlassCanvas_V2";

    private readonly MonitorMapper _mapper;
    private nint _leftHwnd;
    private nint _rightHwnd;
    private RECT _leftCanvasBounds;
    private RECT _rightCanvasBounds;

    private nint _leftThumb;
    private nint _rightThumb;
    private bool _sessionActive;
    private bool _leftVisible;
    private bool _rightVisible;
    private byte _lastOpacity = 255;
    private double _borderFracL;
    private double _borderFracT;
    private double _borderFracR;
    private double _borderFracB;

    public nint LeftCanvasHwnd => _leftHwnd;
    public nint RightCanvasHwnd => _rightHwnd;

    public GhostOverlayCanvas(MonitorMapper mapper, WndProcDelegate sharedWndProc)
    {
        _mapper = mapper;

        nint hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(sharedWndProc),
            hInstance = hInst,
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = CanvasClassName
        };
        RegisterClassExW(ref wc);

        RebuildCanvases();
    }

    public void RebuildCanvases()
    {
        EndSession();
        DestroyCanvases();

        // 左屏画布：左外侧外扩 1px (Width+1 防止触发 Windows 全屏通知免打扰/任务栏隐藏)，右边界严格对齐中缝 SeamPixelX
        _leftCanvasBounds = new RECT
        {
            Left = _mapper.Left.Bounds.Left - 1,
            Top = _mapper.Left.Bounds.Top,
            Right = _mapper.Left.Bounds.Right,
            Bottom = _mapper.Left.Bounds.Bottom
        };
        _leftHwnd = CreateGlassWindow(_leftCanvasBounds);

        if (_mapper.IsDualMonitor)
        {
            // 右屏画布：左边界严格对齐中缝 SeamPixelX，右外侧外扩 1px
            _rightCanvasBounds = new RECT
            {
                Left = _mapper.Right.Bounds.Left,
                Top = _mapper.Right.Bounds.Top,
                Right = _mapper.Right.Bounds.Right + 1,
                Bottom = _mapper.Right.Bounds.Bottom
            };
            _rightHwnd = CreateGlassWindow(_rightCanvasBounds);
        }
    }

    private static nint CreateGlassWindow(RECT bounds)
    {
        nint hInst = GetModuleHandleW(null);
        uint exStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT;
        nint hwnd = CreateWindowExW(
            exStyle,
            CanvasClassName,
            "CrossScreenGhostCanvas",
            WS_POPUP,
            bounds.Left,
            bounds.Top,
            Math.Max(1, bounds.Width),
            Math.Max(1, bounds.Height),
            0,
            0,
            hInst,
            0);

        SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);

        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        uint borderNone = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(uint));

        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);

        return hwnd;
    }

    public bool BeginSession(nint targetHwnd, RECT initialRawRect, RECT initialVisRect)
    {
        EndSession();

        if (_leftHwnd == 0 || _rightHwnd == 0)
            return false;

        // 仅在窗口完整位于单屏的拖动起点计算不可见阴影边框比例（并做安全上限钳位），
        // 避免跨缝慢拖期间隐藏真窗口跨越 DPI 边界时 GetWindowRect 与 DWMWA_EXTENDED_FRAME_BOUNDS 瞬间失配导致纵向拉伸！
        _borderFracL = 0;
        _borderFracT = 0;
        _borderFracR = 0;
        _borderFracB = 0;
        if (initialRawRect.Width > 0 && initialRawRect.Height > 0)
        {
            int bL = Math.Clamp(initialVisRect.Left - initialRawRect.Left, 0, 24);
            int bT = Math.Clamp(initialVisRect.Top - initialRawRect.Top, 0, 24);
            int bR = Math.Clamp(initialRawRect.Right - initialVisRect.Right, 0, 24);
            int bB = Math.Clamp(initialRawRect.Bottom - initialVisRect.Bottom, 0, 24);
            _borderFracL = Math.Min(0.06, bL / (double)initialRawRect.Width);
            _borderFracT = Math.Min(0.06, bT / (double)initialRawRect.Height);
            _borderFracR = Math.Min(0.06, bR / (double)initialRawRect.Width);
            _borderFracB = Math.Min(0.06, bB / (double)initialRawRect.Height);
        }

        int hrL = DwmRegisterThumbnail(_leftHwnd, targetHwnd, out _leftThumb);
        if (hrL != 0 || _leftThumb == 0)
        {
            EndSession();
            return false;
        }

        if (_rightHwnd != 0)
        {
            int hrR = DwmRegisterThumbnail(_rightHwnd, targetHwnd, out _rightThumb);
            if (hrR != 0 || _rightThumb == 0)
            {
                EndSession();
                return false;
            }
        }

        _sessionActive = true;
        _lastOpacity = 255;
        SetWindowPos(_leftHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        if (_rightHwnd != 0)
        {
            SetWindowPos(_rightHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        return true;
    }

    public bool UpdateSlices(
        bool hasLeft,
        RECT leftScreenRect,
        double leftFrac0,
        double leftFrac1,
        bool hasRight,
        RECT rightScreenRect,
        double rightFrac0,
        double rightFrac1,
        byte opacity = 255)
    {
        if (!_sessionActive || _leftThumb == 0 || _rightThumb == 0 || (!hasLeft && !hasRight) ||
            DwmQueryThumbnailSourceSize(_leftThumb, out SIZE srcSize) != 0 || srcSize.cx <= 0 || srcSize.cy <= 0)
            return false;

        // 直接基于 DWM 实际纹理尺寸应用安全钳位的边框裁剪，彻底杜绝跨缝期间 rcSource 比例畸变
        int insetL = (int)Math.Round(srcSize.cx * _borderFracL);
        int insetT = (int)Math.Round(srcSize.cy * _borderFracT);
        int insetR = (int)Math.Round(srcSize.cx * _borderFracR);
        int insetB = (int)Math.Round(srcSize.cy * _borderFracB);
        int visW = Math.Max(1, srcSize.cx - insetL - insetR);
        int visH = Math.Max(1, srcSize.cy - insetT - insetB);

        // 单屏期间，另一侧只在从显示变为隐藏时提交一次。
        if (hasLeft || _leftVisible)
        {
            var propsL = BuildThumbProps(
                hasLeft,
                leftScreenRect,
                _leftCanvasBounds,
                insetL,
                insetT,
                visW,
                visH,
                leftFrac0,
                leftFrac1,
                opacity);
            if (DwmUpdateThumbnailProperties(_leftThumb, ref propsL) != 0) return false;
            _leftVisible = hasLeft;
        }

        // 更新右屏缩略图切片
        if (hasRight || _rightVisible)
        {
            var propsR = BuildThumbProps(
                hasRight,
                rightScreenRect,
                _rightCanvasBounds,
                insetL,
                insetT,
                visW,
                visH,
                rightFrac0,
                rightFrac1,
                opacity);
            if (DwmUpdateThumbnailProperties(_rightThumb, ref propsR) != 0) return false;
            _rightVisible = hasRight;
        }
        _lastOpacity = opacity;
        return true;
    }

    private static DWM_THUMBNAIL_PROPERTIES BuildThumbProps(
        bool visible,
        RECT screenDest,
        RECT canvasBounds,
        int insetL,
        int insetT,
        int visW,
        int visH,
        double frac0,
        double frac1,
        byte opacity)
    {
        if (!visible || frac1 <= frac0)
        {
            return new DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = DWM_TNP_VISIBLE,
                fVisible = 0
            };
        }

        int srcX0 = insetL + (int)Math.Round(visW * frac0);
        int srcX1 = insetL + (int)Math.Round(visW * frac1);
        if (srcX1 <= srcX0)
            srcX1 = srcX0 + 1;

        var clientDest = new RECT
        {
            Left = screenDest.Left - canvasBounds.Left,
            Top = screenDest.Top - canvasBounds.Top,
            Right = screenDest.Right - canvasBounds.Left,
            Bottom = screenDest.Bottom - canvasBounds.Top
        };

        return new DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_RECTSOURCE | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = clientDest,
            rcSource = new RECT
            {
                Left = srcX0,
                Top = insetT,
                Right = srcX1,
                Bottom = insetT + visH
            },
            opacity = opacity,
            fVisible = 1,
            fSourceClientAreaOnly = 0
        };
    }

    public void EndSession()
    {
        _sessionActive = false;
        _leftVisible = _rightVisible = false;
        _lastOpacity = 255;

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
            ShowWindow(_leftHwnd, SW_HIDE);
        if (_rightHwnd != 0)
            ShowWindow(_rightHwnd, SW_HIDE);
    }

    private void DestroyCanvases()
    {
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
    }

    public void Dispose()
    {
        EndSession();
        DestroyCanvases();
    }
}
