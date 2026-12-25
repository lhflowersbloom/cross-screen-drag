using static Step1Verify.NativeMethods;

namespace Step1Verify;

internal sealed record MonitorDesc(
    nint Handle,
    string DeviceName,
    RECT Bounds,
    uint DpiX,
    uint DpiY,
    bool IsPrimary)
{
    public double Scale => DpiX / 96.0;
}

/// <summary>
/// 将两块物理尺寸相同（27寸）、分辨率/DPI 不同的显示器映射到统一对齐的 2560x1440 逻辑物理坐标系。
/// 左屏：[0..2560, 0..1440] -> 物理像素 Left.Bounds
/// 右屏：[2560..5120, 0..1440] -> 物理像素 Right.Bounds（自动消除 Y=405 像素错位）
/// </summary>
internal sealed class DualMonitorLayout
{
    public const double UnifiedScreenWidth = 2560.0;
    public const double UnifiedScreenHeight = 1440.0;

    public MonitorDesc Left { get; }
    public MonitorDesc Right { get; }
    public IReadOnlyList<MonitorDesc> All { get; }

    private DualMonitorLayout(IReadOnlyList<MonitorDesc> all, MonitorDesc left, MonitorDesc right)
    {
        All = all;
        Left = left;
        Right = right;
    }

    public static DualMonitorLayout? Detect()
    {
        var list = new List<MonitorDesc>();
        EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref RECT _, nint _) =>
        {
            var mi = new MONITORINFOEXW { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEXW>() };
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
                    dpiX,
                    dpiY,
                    (mi.dwFlags & 1) != 0));
            }
            return true;
        }, 0);

        var ordered = list.OrderBy(m => m.Bounds.Left).ToList();
        if (ordered.Count < 2)
            return ordered.Count == 1 ? new DualMonitorLayout(ordered, ordered[0], ordered[0]) : null;

        return new DualMonitorLayout(ordered, ordered[0], ordered[1]);
    }

    public MonitorDesc FindMonitorForWindow(nint hwnd)
    {
        nint hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        return All.FirstOrDefault(m => m.Handle == hMon) ?? Left;
    }

    /// <summary>
    /// 计算把源窗口正居中骑在双屏中缝（X_unified = 2560）时，左右两屏各自对应的物理像素目标矩形与源裁剪比例。
    /// </summary>
    public (RECT LeftDest, RECT RightDest, double SplitRatio) ComputeSeamPreviewRects(RECT visibleWindowRect, MonitorDesc sourceMonitor)
    {
        // 源窗口在所在屏幕归一化到 2560x1440 逻辑物理空间的宽高
        double srcUnitScaleX = sourceMonitor.Bounds.Width / UnifiedScreenWidth;
        double srcUnitScaleY = sourceMonitor.Bounds.Height / UnifiedScreenHeight;

        double unifiedW = Math.Clamp(visibleWindowRect.Width / srcUnitScaleX, 200, 2200);
        double unifiedH = Math.Clamp(visibleWindowRect.Height / srcUnitScaleY, 120, 1300);

        // 保持源窗口在当前屏幕上的相对垂直高度（上沿到顶边框的物理比例一致！）
        double srcRelTop = (visibleWindowRect.Top - sourceMonitor.Bounds.Top) / srcUnitScaleY;
        double unifiedTop = Math.Clamp(srcRelTop, 40, UnifiedScreenHeight - unifiedH - 40);

        double splitRatio = 0.5; // 50% 在左屏，50% 在右屏
        double leftUnifiedW = unifiedW * splitRatio;
        double rightUnifiedW = unifiedW * (1.0 - splitRatio);

        double leftScaleX = Left.Bounds.Width / UnifiedScreenWidth;
        double leftScaleY = Left.Bounds.Height / UnifiedScreenHeight;

        double rightScaleX = Right.Bounds.Width / UnifiedScreenWidth;
        double rightScaleY = Right.Bounds.Height / UnifiedScreenHeight;

        var leftDest = new RECT
        {
            Left = Left.Bounds.Right - (int)Math.Round(leftUnifiedW * leftScaleX),
            Top = Left.Bounds.Top + (int)Math.Round(unifiedTop * leftScaleY),
            Right = Left.Bounds.Right,
            Bottom = Left.Bounds.Top + (int)Math.Round((unifiedTop + unifiedH) * leftScaleY)
        };

        var rightDest = new RECT
        {
            Left = Right.Bounds.Left,
            Top = Right.Bounds.Top + (int)Math.Round(unifiedTop * rightScaleY),
            Right = Right.Bounds.Left + (int)Math.Round(rightUnifiedW * rightScaleX),
            Bottom = Right.Bounds.Top + (int)Math.Round((unifiedTop + unifiedH) * rightScaleY)
        };

        return (leftDest, rightDest, splitRatio);
    }
}
