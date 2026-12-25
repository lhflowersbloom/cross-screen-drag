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

    public MonitorDesc Left { get; private set; } = null!;
    public MonitorDesc Right { get; private set; } = null!;
    public IReadOnlyList<MonitorDesc> All { get; private set; } = Array.Empty<MonitorDesc>();
    public bool IsDualMonitor => All.Count >= 2 && Left.Handle != Right.Handle;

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

        if (list.Count == 0)
            return false;

        var ordered = list.OrderBy(m => m.Bounds.Left).ToList();
        All = ordered;
        Left = ordered[0];
        Right = ordered.Count >= 2 ? ordered[1] : ordered[0];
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
        out bool warped)
    {
        warped = false;
        if (!IsDualMonitor)
            return curPx;

        int seamX = SeamPixelX;

        if (trackedSide == ScreenSide.Left)
        {
            bool normalCrossRight = curPx.X >= seamX;
            // 处理左屏顶部(Y < Right.Top)或底部(Y >= Right.Bottom)向右拖动撞到 X = seamX - 1 隐形墙的情况
            bool deadWallHitRight = (curPx.Y < Right.Bounds.Top || curPx.Y >= Right.Bounds.Bottom)
                                    && curPx.X >= seamX - 1
                                    && prevPx.X < seamX - 1;

            if (normalCrossRight || deadWallHitRight)
            {
                // 关键：使用跨缝前仍在左屏坐标系中的 prevPx.Y，避免与 Win11 自带「跨显示器轻松移动光标」发生二次重映射导致 Y 偏移
                int srcY = prevPx.X < seamX ? prevPx.Y : curPx.Y;
                double normY = Math.Clamp((srcY - Left.Bounds.Top) / (double)Left.Bounds.Height, 0.0, 1.0);
                int newY = Right.Bounds.Top + (int)Math.Round(normY * (Right.Bounds.Height - 1));
                newY = Math.Clamp(newY, Right.Bounds.Top, Right.Bounds.Bottom - 1);
                int newX = Math.Max(seamX + 3, curPx.X); // 3px 滞回防慢速抖动

                SetCursorPos(newX, newY);
                trackedSide = ScreenSide.Right;
                warped = true;
                return new POINT { X = newX, Y = newY };
            }
        }
        else // trackedSide == ScreenSide.Right
        {
            if (curPx.X < seamX)
            {
                // 关键：使用跨缝前仍在右屏坐标系中的 prevPx.Y
                int srcY = prevPx.X >= seamX ? prevPx.Y : curPx.Y;
                double normY = Math.Clamp((srcY - Right.Bounds.Top) / (double)Right.Bounds.Height, 0.0, 1.0);
                int newY = Left.Bounds.Top + (int)Math.Round(normY * (Left.Bounds.Height - 1));
                newY = Math.Clamp(newY, Left.Bounds.Top, Left.Bounds.Bottom - 1);
                int newX = Math.Min(seamX - 4, curPx.X); // 3px 滞回防慢速抖动

                SetCursorPos(newX, newY);
                trackedSide = ScreenSide.Left;
                warped = true;
                return new POINT { X = newX, Y = newY };
            }
        }

        return curPx;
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
            double ux = SeamUnifiedX + (pt.X - Right.Bounds.Left) / RightScaleX;
            double uy = (pt.Y - Right.Bounds.Top) / RightScaleY;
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
               && ghost.Left < SeamUnifiedX + marginUnified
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
        if (IsDualMonitor && ghost.Right > SeamUnifiedX)
        {
            double u0 = Math.Max(SeamUnifiedX, ghost.Left);
            double u1 = ghost.Right;
            if (u1 > u0)
            {
                rightFrac0 = Math.Clamp((u0 - ghost.Left) / ghost.Width, 0.0, 1.0);
                rightFrac1 = 1.0;
                rightScreenRect = new RECT
                {
                    Left = u0 <= SeamUnifiedX
                        ? SeamPixelX
                        : Right.Bounds.Left + (int)Math.Round((u0 - SeamUnifiedX) * RightScaleX),
                    Top = Right.Bounds.Top + (int)Math.Round(ghost.Top * RightScaleY),
                    Right = Right.Bounds.Left + (int)Math.Round((u1 - SeamUnifiedX) * RightScaleX),
                    Bottom = Right.Bounds.Top + (int)Math.Round(ghost.Bottom * RightScaleY)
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
        if (!IsDualMonitor || ghost.CenterX < SeamUnifiedX)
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
            int left = Right.Bounds.Left + (int)Math.Round((ghost.Left - SeamUnifiedX) * RightScaleX);
            int top = Right.Bounds.Top + (int)Math.Round(ghost.Top * RightScaleY);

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
