using System.Runtime.InteropServices;
using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

internal enum ScreenSide
{
    Left,
    Right
}

internal readonly record struct UnifiedRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public double CenterX => Left + Width * 0.5;
}

internal sealed record MonitorDesc(
    nint Handle,
    string DeviceName,
    RECT Bounds,
    RECT WorkArea,
    uint DpiX,
    uint DpiY,
    bool IsPrimary)
{
    public double Scale => DpiX / 96.0;
}

/// <summary>
/// 双屏统一物理逻辑坐标映射器：
/// 将两块相同物理尺寸（27寸）但分辨率/缩放/Y偏移不同的屏幕，
/// 统一映射为对齐的 5120 x 1440 连续物理空间：
/// - 左屏：[0 .. 2560, 0 .. 1440]
/// - 右屏：[2560 .. 5120, 0 .. 1440]
/// - 中缝：X_unified = 2560.0
/// </summary>
internal sealed class MonitorMapper
{
    public const double UnitWidth = 2560.0;
    public const double UnitHeight = 1440.0;
    public const double SeamUnifiedX = UnitWidth;
    // 默认按 27 英寸 16:9 屏估算；Refresh() 会优先从 GDI HORZSIZE/VERTSIZE 自动读取实际物理毫米尺寸。
    internal static readonly double DefaultUnitsPerMm = Math.Sqrt(UnitWidth * UnitWidth + UnitHeight * UnitHeight) / (27 * 25.4);
    private Preferences _calibration = new();
    public int PhysicalWidthMm { get; private set; } = 598;
    public int PhysicalHeightMm { get; private set; } = 336;
    public double DetectedDiagonalInches => Math.Sqrt(PhysicalWidthMm * PhysicalWidthMm + PhysicalHeightMm * PhysicalHeightMm) / 25.4;
    public double UnitsPerMm { get; private set; } = DefaultUnitsPerMm;
    public double RightOriginX { get; private set; } = UnitWidth;
    public double RightOriginY { get; private set; }
    public void Calibrate(Preferences settings)
    {
        _calibration = settings;
        RightOriginX = UnitWidth + settings.GapMm * UnitsPerMm;
        RightOriginY = settings.OffsetMm * UnitsPerMm;
    }

    public MonitorDesc Left { get; private set; } = null!;
    public MonitorDesc Right { get; private set; } = null!;
    public IReadOnlyList<MonitorDesc> All { get; private set; } = Array.Empty<MonitorDesc>();
    public bool IsDualMonitor => All.Count == 2 && Left.Bounds.Right == Right.Bounds.Left &&
        Math.Max(Left.Bounds.Top, Right.Bounds.Top) < Math.Min(Left.Bounds.Bottom, Right.Bounds.Bottom);

    public int SeamPixelX => Left.Bounds.Right;

    public double LeftScaleX => Left.Bounds.Width / UnitWidth;
    public double LeftScaleY => Left.Bounds.Height / UnitHeight;
    public double RightScaleX => Right.Bounds.Width / UnitWidth;
    public double RightScaleY => Right.Bounds.Height / UnitHeight;

    private MonitorMapper() { }

    public static MonitorMapper? Detect()
    {
        var mapper = new MonitorMapper();
        return mapper.Refresh() ? mapper : null;
    }

    public bool Refresh()
    {
        var list = new List<MonitorDesc>();
        EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref RECT _, nint _) =>
        {
            var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) != 0)
                {
                    dpiX = dpiY = 96;
                }
                list.Add(new MonitorDesc(
                    hMon,
                    mi.szDevice,
                    mi.rcMonitor,
                    mi.rcWork,
                    dpiX,
                    dpiY,
                    (mi.dwFlags & 1) != 0));
            }
            return true;
        }, 0);

        if (list.Count == 0) { All = list; return false; }

        var ordered = list.OrderBy(m => m.Bounds.Left).ToList();
        All = ordered;
        Left = ordered[0];
        Right = ordered.Count >= 2 ? ordered[1] : ordered[0];

        int wMm = 0, hMm = 0;
        nint hdc = CreateDCW(null, Left.DeviceName, null, 0);
        if (hdc != 0)
        {
            try
            {
                wMm = GetDeviceCaps(hdc, HORZSIZE);
                hMm = GetDeviceCaps(hdc, VERTSIZE);
            }
            finally { DeleteDC(hdc); }
        }
        if (wMm is >= 200 and <= 2000 && hMm is >= 120 and <= 1200)
        {
            PhysicalWidthMm = wMm;
            PhysicalHeightMm = hMm;
            UnitsPerMm = UnitWidth / wMm;
        }
        else
        {
            PhysicalWidthMm = 598;
            PhysicalHeightMm = 336;
            UnitsPerMm = DefaultUnitsPerMm;
        }
        Calibrate(_calibration);
        return true;
    }

    public MonitorDesc FindMonitorForWindow(nint hwnd)
    {
        nint hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        return All.FirstOrDefault(m => m.Handle == hMon) ?? Left;
    }

    public ScreenSide GetSideForPixelX(int pixelX)
        => pixelX < SeamPixelX ? ScreenSide.Left : ScreenSide.Right;

    /// <summary>
    /// 拖动过程中鼠标跨越中缝时自动补偿 Y=405 与 1.5x/1.0x 垂直物理高度差，并消除 4K 屏上下角盲区挡墙：
    /// 让鼠标指针本身在两块 27 寸屏之间也沿纯水平直线物理穿过！
    /// </summary>
    public POINT WarpCursorAcrossSeamIfNeeded(
        POINT curPx,
        POINT prevPx,
        ref ScreenSide trackedSide,
        out bool warped, bool simulate = false)
    {
        warped = false;
        if (!IsDualMonitor)
            return curPx;

        int seamX = SeamPixelX;

        bool fromLeft = trackedSide == ScreenSide.Left;
        bool wall = fromLeft && curPx.X == seamX - 1 && prevPx.X < curPx.X
                    && (curPx.Y < Right.Bounds.Top || curPx.Y >= Right.Bounds.Bottom);
        var actualSide = GetSideForPixelX(curPx.X);
        if (!wall && actualSide == trackedSide) return curPx;

        // 重叠区里 Windows 保留桌面 Y，沿用本次采样才不会丢掉斜拖的纵向位移。
        // 从盲区跳入另一屏时 Windows 可能已经推过光标，只有此时回退到源屏样本。
        var source = fromLeft ? Left.Bounds : Right.Bounds;
        var target = fromLeft ? Right.Bounds : Left.Bounds;
        bool pushed = !wall && GetSideForPixelX(prevPx.X) == trackedSide &&
            (prevPx.Y < target.Top || prevPx.Y >= target.Bottom);
        int srcY = pushed ? prevPx.Y : curPx.Y;
        double ratio = (srcY - source.Top) / (double)source.Height + (fromLeft ? -RightOriginY : RightOriginY) / UnitHeight;
        int y = Math.Clamp(target.Top + (int)Math.Round(ratio * target.Height), target.Top, target.Bottom - 1);
        int x = wall ? seamX : curPx.X;
        warped = simulate || SetCursorPos(x, y);
        trackedSide = warped ? GetSideForPixelX(x) : actualSide;
        return warped ? new POINT { X = x, Y = y } : curPx;
    }

    public (double X, double Y) CursorPixelToUnified(POINT pt, ScreenSide side)
    {
        if (!IsDualMonitor || side == ScreenSide.Left)
        {
            double ux = (pt.X - Left.Bounds.Left) / LeftScaleX;
            double uy = (pt.Y - Left.Bounds.Top) / LeftScaleY;
            return (ux, uy);
        }
        else
        {
            double ux = RightOriginX + (pt.X - Right.Bounds.Left) / RightScaleX;
            double uy = RightOriginY + (pt.Y - Right.Bounds.Top) / RightScaleY;
            return (ux, uy);
        }
    }

    public (double Width, double Height) WindowSizeToUnified(RECT visibleRect, MonitorDesc sourceMon)
    {
        double scaleX = sourceMon.Bounds.Width / UnitWidth;
        double scaleY = sourceMon.Bounds.Height / UnitHeight;
        return (visibleRect.Width / scaleX, visibleRect.Height / scaleY);
    }

    public bool TouchesSeam(UnifiedRect ghost, double marginUnified = 6.0)
    {
        return IsDualMonitor
               && ghost.Left < RightOriginX + marginUnified
               && ghost.Right > SeamUnifiedX - marginUnified;
    }

    /// <summary>
    /// 将统一逻辑物理坐标系中的替身矩形切分为左屏（4K）与右屏（2K）两半各自的屏幕像素矩形和源纹理水平裁剪区间 [Frac0, Frac1]。
    /// </summary>
    public void ComputeMonitorSlices(
        UnifiedRect ghost,
        out bool hasLeft,
        out RECT leftScreenRect,
        out double leftFrac0,
        out double leftFrac1,
        out bool hasRight,
        out RECT rightScreenRect,
        out double rightFrac0,
        out double rightFrac1)
    {
        hasLeft = false;
        leftScreenRect = default;
        leftFrac0 = 0;
        leftFrac1 = 0;

        hasRight = false;
        rightScreenRect = default;
        rightFrac0 = 0;
        rightFrac1 = 0;

        if (ghost.Width <= 1 || ghost.Height <= 1)
            return;

        // 左屏切片：仅在中缝 X_unified = 2560 处精确截断
        if (ghost.Left < SeamUnifiedX)
        {
            double u0 = ghost.Left;
            double u1 = Math.Min(SeamUnifiedX, ghost.Right);
            if (u1 > u0)
            {
                leftFrac0 = 0.0;
                leftFrac1 = Math.Clamp((u1 - ghost.Left) / ghost.Width, 0.0, 1.0);
                leftScreenRect = new RECT
                {
                    Left = Left.Bounds.Left + (int)Math.Round(u0 * LeftScaleX),
                    Top = Left.Bounds.Top + (int)Math.Round(ghost.Top * LeftScaleY),
                    Right = u1 >= SeamUnifiedX
                        ? SeamPixelX
                        : Left.Bounds.Left + (int)Math.Round(u1 * LeftScaleX),
                    Bottom = Left.Bounds.Top + (int)Math.Round(ghost.Bottom * LeftScaleY)
                };
                hasLeft = leftScreenRect.Width > 0 && leftScreenRect.Height > 0;
            }
        }

        // 右屏切片：仅在中缝 X_unified = 2560 处精确截断
        if (IsDualMonitor && ghost.Right > RightOriginX)
        {
            double u0 = Math.Max(RightOriginX, ghost.Left);
            double u1 = ghost.Right;
            if (u1 > u0)
            {
                rightFrac0 = Math.Clamp((u0 - ghost.Left) / ghost.Width, 0.0, 1.0);
                rightFrac1 = 1.0;
                rightScreenRect = new RECT
                {
                    Left = Right.Bounds.Left + (int)Math.Round((u0 - RightOriginX) * RightScaleX),
                    Top = Right.Bounds.Top + (int)Math.Round((ghost.Top - RightOriginY) * RightScaleY),
                    Right = Right.Bounds.Left + (int)Math.Round((u1 - RightOriginX) * RightScaleX),
                    Bottom = Right.Bounds.Top + (int)Math.Round((ghost.Bottom - RightOriginY) * RightScaleY)
                };
                hasRight = rightScreenRect.Width > 0 && rightScreenRect.Height > 0;
            }
        }
    }

    /// <summary>
    /// 松开鼠标时，根据替身中心所在屏幕，计算真实窗口最终落位的物理可见矩形（DWMWA_EXTENDED_FRAME_BOUNDS 目标）。
    /// </summary>
    public (MonitorDesc TargetMonitor, ScreenSide Side, RECT TargetVisibleRect) ComputeLandingVisibleRect(UnifiedRect ghost)
    {
        if (!IsDualMonitor || ghost.CenterX < (SeamUnifiedX + RightOriginX) / 2)
        {
            int w = (int)Math.Round(ghost.Width * LeftScaleX);
            int h = (int)Math.Round(ghost.Height * LeftScaleY);
            int left = Left.Bounds.Left + (int)Math.Round(ghost.Left * LeftScaleX);
            int top = Left.Bounds.Top + (int)Math.Round(ghost.Top * LeftScaleY);

            // 若松手时窗口仍骑在中缝上，将其干净贴齐到主落位屏（左屏）一侧，彻底避免 Windows 混合 DPI 跨缝静止错乱
            if (IsDualMonitor && left + w > Left.Bounds.Right)
            {
                left = Left.Bounds.Right - w;
            }

            var rect = new RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
            return (Left, ScreenSide.Left, rect);
        }
        else
        {
            int w = (int)Math.Round(ghost.Width * RightScaleX);
            int h = (int)Math.Round(ghost.Height * RightScaleY);
            int left = Right.Bounds.Left + (int)Math.Round((ghost.Left - RightOriginX) * RightScaleX);
            int top = Right.Bounds.Top + (int)Math.Round((ghost.Top - RightOriginY) * RightScaleY);

            // 若松手时窗口仍骑在中缝上，将其干净贴齐到主落位屏（右屏）一侧
            if (left < Right.Bounds.Left)
            {
                left = Right.Bounds.Left;
            }

            var rect = new RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
            return (Right, ScreenSide.Right, rect);
        }
    }
}
