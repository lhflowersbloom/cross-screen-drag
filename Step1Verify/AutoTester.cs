using System.Diagnostics;
using System.Runtime.InteropServices;
using static Step1Verify.NativeMethods;

namespace Step1Verify;

internal static class AutoTester
{
    private const string DummyClassName = "Step1DummyTargetWindow";
    // COLORREF is 0x00BBGGRR:
    // Left half: pure bright red   R=240, G=40,  B=60  -> COLORREF = 0x003C28F0
    // Right half: pure bright blue R=30,  G=130, B=245 -> COLORREF = 0x00F5821E
    private const uint LeftTestColorRef = 0x003C28F0;
    private const uint RightTestColorRef = 0x00F5821E;

    private static WndProcDelegate? _dummyWndProc;

    /// <summary>
    /// 独立子进程模式：创建一个跨进程测试窗口（左红右蓝 + 中间白色水平对齐线），用于父进程自动化实测 DWM 跨进程行为。
    /// </summary>
    public static int RunDummyTargetProcess()
    {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        _dummyWndProc = DummyWndProc;

        nint hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_dummyWndProc),
            hInstance = hInst,
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = DummyClassName
        };
        RegisterClassExW(ref wc);

        // 放在左屏 (600, 600)，大小 600x450，远离 x=3840 双屏中缝，方便独立采样源窗口位置与中缝位置像素
        nint hwnd = CreateWindowExW(
            WS_EX_TOPMOST,
            DummyClassName,
            "CrossProcessDummyTarget",
            WS_POPUP | WS_VISIBLE,
            600, 600, 600, 450,
            0, 0, hInst, 0);

        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        Console.WriteLine($"DUMMY_HWND=0x{hwnd:X}");
        Console.Out.Flush();

        // 最长存活 25 秒自动退出，绝不残留
        using var exitTimer = new Timer(_ => Environment.Exit(0), null, TimeSpan.FromSeconds(25), Timeout.InfiniteTimeSpan);

        while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        return 0;
    }

    private static nint DummyWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_PAINT)
        {
            nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
            GetWindowRect(hWnd, out RECT wr);
            int w = wr.Width;
            int h = wr.Height;

            var leftRect = new RECT { Left = 0, Top = 0, Right = w / 2, Bottom = h };
            var rightRect = new RECT { Left = w / 2, Top = 0, Right = w, Bottom = h };
            var barRect = new RECT { Left = 0, Top = h / 2 - 12, Right = w, Bottom = h / 2 + 12 };

            nint brL = CreateSolidBrush(LeftTestColorRef);
            nint brR = CreateSolidBrush(RightTestColorRef);
            nint brBar = CreateSolidBrush(0x00FFFFFF);

            FillRect(hdc, ref leftRect, brL);
            FillRect(hdc, ref rightRect, brR);
            FillRect(hdc, ref barRect, brBar);

            DeleteObject(brL);
            DeleteObject(brR);
            DeleteObject(brBar);
            EndPaint(hWnd, ref ps);
            return 0;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public static int RunAutomatedSuite(DualMonitorLayout layout, OverlayHost overlayHost)
    {
        Console.WriteLine("[自动化实测] 正在启动独立子进程测试窗口（真实跨进程 PID + DWM 合成屏幕像素回读校验）...");

        int srcSampleX = 720; // 源窗口左半部红色区 (600..900)
        int srcSampleY = 720; // 避开中间白条 (825)

        var bgAtSourceBefore = ReadScreenRgb(srcSampleX, srcSampleY);
        Console.WriteLine($"[基准背景采样] 源位置 ({srcSampleX},{srcSampleY}) 原始桌面像素 = {FormatRgb(bgAtSourceBefore)}");

        string dllPath = typeof(Program).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" --dummy-target")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var child = Process.Start(psi)!;
        nint targetHwnd = 0;

        try
        {
            string? line = child.StandardOutput.ReadLine();
            if (line == null || !line.StartsWith("DUMMY_HWND=0x"))
            {
                Console.WriteLine($"[错误] 子进程未返回 HWND: {line}");
                return 1;
            }

            targetHwnd = (nint)Convert.ToInt64(line["DUMMY_HWND=0x".Length..], 16);
            Thread.Sleep(350); // 等待 DWM 合成上屏

            GetWindowRect(targetHwnd, out RECT rawRect);
            if (DwmGetWindowAttribute(targetHwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT visRect, Marshal.SizeOf<RECT>()) != 0)
                visRect = rawRect;

            var srcVisibleRgb = ReadScreenRgb(srcSampleX, srcSampleY);
            Console.WriteLine($"[跨进程目标窗口] PID={child.Id}, HWND=0x{targetHwnd:X}, Rect={visRect}");
            Console.WriteLine($"[目标窗口可见性] 源位置采样 = {FormatRgb(srcVisibleRgb)} (期望红色 ~R240,G40,B60 -> {(IsRedTestColor(srcVisibleRgb) ? "确认上屏" : "未匹配")})");

            var srcMon = layout.FindMonitorForWindow(targetHwnd);
            var (leftDest, rightDest, split) = layout.ComputeSeamPreviewRects(visRect, srcMon);
            Console.WriteLine($"[中缝物理对齐] 左屏4K目标={leftDest} | 右屏2K目标={rightDest}");
            Console.WriteLine($"  -> 左屏归一化垂直区间: [{(leftDest.Top - layout.Left.Bounds.Top) / (double)layout.Left.Bounds.Height:P2} .. {(leftDest.Bottom - layout.Left.Bounds.Top) / (double)layout.Left.Bounds.Height:P2}]");
            Console.WriteLine($"  -> 右屏归一化垂直区间: [{(rightDest.Top - layout.Right.Bounds.Top) / (double)layout.Right.Bounds.Height:P2} .. {(rightDest.Bottom - layout.Right.Bounds.Top) / (double)layout.Right.Bounds.Height:P2}]");

            // 中缝左右采样点（各取各自半边上方 1/4 处，避开中间水平白条）
            int leftOverlaySampleX = leftDest.Left + leftDest.Width / 2;
            int leftOverlaySampleY = leftDest.Top + leftDest.Height / 4;
            int rightOverlaySampleX = rightDest.Left + rightDest.Width / 2;
            int rightOverlaySampleY = rightDest.Top + rightDest.Height / 4;

            // 中缝中间水平白条采样点（检验左右两屏在物理高度中点是否双双命中白条！）
            int leftBarSampleY = leftDest.Top + leftDest.Height / 2;
            int rightBarSampleY = rightDest.Top + rightDest.Height / 2;

            // ==================== 测试 A ====================
            Console.WriteLine("\n--- [测试 A] DWMWA_CLOAK + DwmRegisterThumbnail ---");
            {
                var snap = SafetyGuard.CaptureIfNeeded(targetHwnd);
                var (hrL, hrR, srcSize) = overlayHost.ShowDwmThumbnailSplit(targetHwnd, rawRect, visRect, leftDest, rightDest, split);
                Thread.Sleep(300);

                var lRgb = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rRgb = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                var lBar = ReadScreenRgb(leftDest.Right - 4, leftBarSampleY);
                var rBar = ReadScreenRgb(rightDest.Left + 4, rightBarSampleY);
                Console.WriteLine($"  [A.1 未隐藏基准] Thumbnail HR=(0x{hrL:X8}, 0x{hrR:X8}), 纹理={srcSize.cx}x{srcSize.cy}");
                Console.WriteLine($"       左屏4K采样={FormatRgb(lRgb)} (红={IsRedTestColor(lRgb)}) | 右屏2K采样={FormatRgb(rRgb)} (蓝={IsBlueTestColor(rRgb)})");
                Console.WriteLine($"       中缝两侧4px白条对齐采样: 左屏X={leftDest.Right - 4},Y={leftBarSampleY}->{FormatRgb(lBar)} | 右屏X={rightDest.Left + 4},Y={rightBarSampleY}->{FormatRgb(rBar)}");

                int cloakVal = 1;
                snap.ModifiedCloak = true;
                int hrCloak = DwmSetWindowAttribute(targetHwnd, DWMWA_CLOAK, ref cloakVal, sizeof(int));
                DwmGetWindowAttribute(targetHwnd, DWMWA_CLOAKED, out int cloakedState, sizeof(int));
                Thread.Sleep(300);

                var srcAfterCloak = ReadScreenRgb(srcSampleX, srcSampleY);
                var lAfterCloak = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rAfterCloak = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                Console.WriteLine($"  [A.2 跨进程Cloak] HRESULT=0x{hrCloak:X8}, DWMWA_CLOAKED={cloakedState}");
                Console.WriteLine($"       源窗口是否隐藏={!IsRedTestColor(srcAfterCloak)} (采样={FormatRgb(srcAfterCloak)}) | 缩略图存活={IsRedTestColor(lAfterCloak) && IsBlueTestColor(rAfterCloak)}");

                overlayHost.HideOverlays();
                SafetyGuard.RestoreWindow(targetHwnd);
                Thread.Sleep(250);
            }

            // ==================== 测试 B ====================
            Console.WriteLine("\n--- [测试 B] WS_EX_LAYERED (Alpha=0 / Alpha=1) + DwmRegisterThumbnail ---");
            {
                var snap = SafetyGuard.CaptureIfNeeded(targetHwnd);
                overlayHost.ShowDwmThumbnailSplit(targetHwnd, rawRect, visRect, leftDest, rightDest, split);
                SetWindowLongPtr(targetHwnd, GWL_EXSTYLE, snap.OriginalExStyle | (nint)WS_EX_LAYERED);
                snap.ModifiedLayered = true;

                SetLayeredWindowAttributes(targetHwnd, 0, 0, LWA_ALPHA);
                Thread.Sleep(300);
                var srcA0 = ReadScreenRgb(srcSampleX, srcSampleY);
                var lA0 = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rA0 = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                Console.WriteLine($"  [B.1 Alpha=0] 源窗口隐藏={!IsRedTestColor(srcA0)} ({FormatRgb(srcA0)}) | " +
                                  $"DWM缩略图是否仍不透明显示={IsRedTestColor(lA0) && IsBlueTestColor(rA0)} (左={FormatRgb(lA0)}, 右={FormatRgb(rA0)})");

                SetLayeredWindowAttributes(targetHwnd, 0, 1, LWA_ALPHA);
                Thread.Sleep(300);
                var srcA1 = ReadScreenRgb(srcSampleX, srcSampleY);
                var lA1 = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rA1 = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                Console.WriteLine($"  [B.2 Alpha=1] 源窗口隐藏={!IsRedTestColor(srcA1)} ({FormatRgb(srcA1)}) | " +
                                  $"DWM缩略图是否仍不透明显示={IsRedTestColor(lA1) && IsBlueTestColor(rA1)} (左={FormatRgb(lA1)}, 右={FormatRgb(rA1)})");

                overlayHost.HideOverlays();
                SafetyGuard.RestoreWindow(targetHwnd);
                Thread.Sleep(250);
            }

            // ==================== 测试 C ====================
            Console.WriteLine("\n--- [测试 C] PrintWindow(PW_RENDERFULLCONTENT) + Alpha=1 隐身 + 双屏 GDI 高清跨缝替身 ---");
            {
                var snap = SafetyGuard.CaptureIfNeeded(targetHwnd);
                var (pwOk, captureMs) = overlayHost.ShowPrintWindowSplit(targetHwnd, rawRect, visRect, leftDest, rightDest, split);
                SetWindowLongPtr(targetHwnd, GWL_EXSTYLE, snap.OriginalExStyle | (nint)WS_EX_LAYERED);
                snap.ModifiedLayered = true;
                SetLayeredWindowAttributes(targetHwnd, 0, 1, LWA_ALPHA);
                Thread.Sleep(300);

                var srcC = ReadScreenRgb(srcSampleX, srcSampleY);
                var lC = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rC = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                Console.WriteLine($"  [C 结果] PrintWindow成功={pwOk}, 抓帧耗时={captureMs:F2} ms");
                Console.WriteLine($"           源窗口隐藏={!IsRedTestColor(srcC)} ({FormatRgb(srcC)}) | " +
                                  $"双屏中缝替身完美显示={IsRedTestColor(lC) && IsBlueTestColor(rC)} (左={FormatRgb(lC)}, 右={FormatRgb(rC)})");

                overlayHost.HideOverlays();
                SafetyGuard.RestoreWindow(targetHwnd);
                Thread.Sleep(250);
            }

            // ==================== 测试 D ====================
            Console.WriteLine("\n--- [测试 D] 源窗口底边 1px 盲区泊车 + DwmRegisterThumbnail 实时合成 ---");
            {
                var snap = SafetyGuard.CaptureIfNeeded(targetHwnd);
                overlayHost.ShowDwmThumbnailSplit(targetHwnd, rawRect, visRect, leftDest, rightDest, split);
                int parkX = layout.Right.Bounds.Left + 100;
                int parkY = layout.Right.Bounds.Bottom - 1;
                snap.ModifiedPosition = true;
                SetWindowPos(targetHwnd, 0, parkX, parkY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                Thread.Sleep(300);

                var srcD = ReadScreenRgb(srcSampleX, srcSampleY);
                var lD = ReadScreenRgb(leftOverlaySampleX, leftOverlaySampleY);
                var rD = ReadScreenRgb(rightOverlaySampleX, rightOverlaySampleY);
                Console.WriteLine($"  [D 结果] 源原位置已清空={!IsRedTestColor(srcD)} ({FormatRgb(srcD)}) | " +
                                  $"DWM实时缩略图完美显示={IsRedTestColor(lD) && IsBlueTestColor(rD)} (左={FormatRgb(lD)}, 右={FormatRgb(rD)})");

                overlayHost.HideOverlays();
                SafetyGuard.RestoreWindow(targetHwnd);
                Thread.Sleep(250);
            }

            var restoredRgb = ReadScreenRgb(srcSampleX, srcSampleY);
            Console.WriteLine($"\n[安全还原校验] 还原后源窗口位置采样 = {FormatRgb(restoredRgb)} (还原成功={IsRedTestColor(restoredRgb)})");
            return 0;
        }
        finally
        {
            overlayHost.HideOverlays();
            if (targetHwnd != 0)
                SafetyGuard.RestoreWindow(targetHwnd);
            try { if (!child.HasExited) child.Kill(); } catch { /* ignore */ }
        }
    }

    private static (byte R, byte G, byte B) ReadScreenRgb(int x, int y)
    {
        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = 1,
                biHeight = -1,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };
        nint dib = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out nint bits, 0, 0);
        nint old = SelectObject(memDc, dib);
        BitBlt(memDc, 0, 0, 1, 1, screenDc, x, y, SRCCOPY);

        uint pixel = (uint)Marshal.ReadInt32(bits);
        byte b = (byte)(pixel & 0xFF);
        byte g = (byte)((pixel >> 8) & 0xFF);
        byte r = (byte)((pixel >> 16) & 0xFF);

        SelectObject(memDc, old);
        DeleteObject(dib);
        DeleteDC(memDc);
        ReleaseDC(0, screenDc);
        return (r, g, b);
    }

    private static bool IsRedTestColor((byte R, byte G, byte B) c) => c.R > 200 && c.G < 90 && c.B < 100;
    private static bool IsBlueTestColor((byte R, byte G, byte B) c) => c.B > 200 && c.R < 80 && c.G > 90 && c.G < 180;
    private static string FormatRgb((byte R, byte G, byte B) c) => $"RGB({c.R},{c.G},{c.B})";
}
