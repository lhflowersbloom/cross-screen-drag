using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

internal static class Program
{
    private const string DummyClassName = "CrossScreenDrag_SelfTestDummy";
    private static WndProcDelegate? _dummyWndProc;

    private static int Main(string[] args)
    {
        if (args.Contains("--dummy-window", StringComparer.OrdinalIgnoreCase))
        {
            return RunDummyTargetProcess();
        }

        Console.OutputEncoding = Encoding.UTF8;
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        SafetyGuard.Initialize();

        Console.WriteLine("================================================================");
        Console.WriteLine("  跨屏无缝拖动原型 · CrossScreenDrag (Wayland-Style Ghost Proxy)");
        Console.WriteLine("================================================================");

        var mapper = MonitorMapper.Detect();
        if (mapper == null)
        {
            Console.WriteLine("[错误] 无法读取显示器信息！");
            return 1;
        }

        for (int i = 0; i < mapper.All.Count; i++)
        {
            var m = mapper.All[i];
            Console.WriteLine(
                $"  屏幕 #{i + 1}: {m.DeviceName} {(m.IsPrimary ? "[主屏]" : "      ")} | " +
                $"{m.Bounds} | DPI={m.DpiX} ({m.Scale * 100:0}%)");
        }

        if (mapper.IsDualMonitor)
        {
            Console.WriteLine($"  统一物理坐标空间: 左屏 [0..2560, 0..1440] ({mapper.LeftScaleX:F2}x) <-> " +
                              $"中缝 X={mapper.SeamPixelX} <-> 右屏 [2560..5120, 0..1440] ({mapper.RightScaleX:F2}x, Y偏移={mapper.Right.Bounds.Top}px 已消除)");
        }

        using var coordinator = new DragCoordinator(mapper);
        Console.WriteLine($"  全局紧急恢复退出热键 [Ctrl + Alt + Shift + Q]: {(coordinator.HotkeyRegistered ? "已就绪" : "注册失败")}");
        Console.WriteLine($"  WinEvent 拖动钩子监听: {(coordinator.HooksInstalled ? "已挂载 (0% 闲置 CPU)" : "挂载失败")}");
        Console.WriteLine("----------------------------------------------------------------");

        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            int code = RunEndToEndSelfTest(mapper, coordinator);
            SafetyGuard.RestoreAll("SelfTestExit", revertPosition: false);
            return code;
        }

        Console.WriteLine(">>> 后台跨屏拖动代理正在运行中！");
        Console.WriteLine("    现在你可以随便用鼠标按住任意窗口标题栏，在左屏(4K)与右屏(2K)之间来回跨缝拖动测试。");
        Console.WriteLine("    - 紧急退出并还原所有窗口：随时按 [Ctrl + Alt + Shift + Q]，或在本窗口按 [Ctrl + C]。");
        Console.WriteLine();

        using var quitEvent = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            quitEvent.Set();
        };

        quitEvent.Wait();
        SafetyGuard.RestoreAll("CleanShutdown", revertPosition: false);
        return 0;
    }

    /// <summary>
    /// 端到端自动化仿真测试：
    /// 启动独立跨进程窗口 (左屏 900x600 @ 150% -> 统一尺寸 600x400)，
    /// 模拟从左屏平滑拖过中缝 X=3840 到右屏并松手落位，校验：
    /// 1) 跨中缝时左右两屏 DWM 缩略图同时显示且物理高度 100% 对齐；
    /// 2) 穿过中缝时鼠标 Y 坐标自动从左屏比例平滑映射到右屏 (补偿 Y=405 偏移)；
    /// 3) 松手落位到右屏 (2K 100%) 后，真实窗口自动缩放修正为 600x400 且完全恢复不透明！
    /// </summary>
    private static int RunEndToEndSelfTest(MonitorMapper mapper, DragCoordinator coordinator)
    {
        Console.WriteLine("[端到端自检] 启动跨进程模拟窗口，测试「左屏 4K -> 跨中缝拼接 -> 右屏 2K 落位尺寸校准」全链路...");

        GetCursorPos(out POINT savedUserCursor);
        string dllPath = typeof(Program).Assembly.Location;
        using var child = Process.Start(new ProcessStartInfo("dotnet", $"\"{dllPath}\" --dummy-window")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        nint hwnd = 0;
        try
        {
            string? line = child.StandardOutput.ReadLine();
            if (line == null || !line.StartsWith("HWND=0x"))
            {
                Console.WriteLine($"[自检失败] 子进程未输出窗口句柄: {line}");
                return 1;
            }

            hwnd = (nint)Convert.ToInt64(line["HWND=0x".Length..], 16);
            Thread.Sleep(300);

            // 初始窗口在左屏 (2600, 600)，大小 900x600 (4K 150% 下对应统一尺寸 600x400)
            // 把鼠标放到标题栏正中 (3050, 630) 开始拖动
            SetCursorPos(3050, 630);
            Thread.Sleep(30);
            coordinator.Invoke(() => coordinator.BeginTrackingWindow(hwnd, simulatedTest: true));

            // 阶段 1：拖动到正跨中缝位置（鼠标移至左屏 X=3839, Y=630 前 -> X=3540, Y=630 时窗口右半已跨入右屏！）
            // 当鼠标在左屏 (3810, 630) 时：unifiedCursor=(2540, 420)，窗口 grabRatioX=0.5 (宽600) -> 替身左=2240, 右=2840（完美横跨 2560 中缝！）
            SetCursorPos(3810, 630);
            coordinator.Invoke(coordinator.OnDragStep);
            Thread.Sleep(250);

            var leftSeamRgb = ReadScreenRgb(3700, 750);  // 左屏替身左半部 (应为红色)
            var rightSeamRgb = ReadScreenRgb(3950, 895); // 右屏替身右半部 (应为蓝色)
            var realOriginRgb = ReadScreenRgb(2750, 750); // 左屏原窗口位置 (应已隐身，不再是测试红色 RGB(240,40,60))
            bool originHidden = !(realOriginRgb.R > 200 && realOriginRgb.G < 90 && realOriginRgb.B < 100);
            bool leftRed = leftSeamRgb.R > 200 && leftSeamRgb.G < 90 && leftSeamRgb.B < 100;
            bool rightBlue = rightSeamRgb.B > 200 && rightSeamRgb.R < 80;
            bool seamOk = originHidden && leftRed && rightBlue;
            Console.WriteLine($"  [1. 跨缝期校验] 原位已隐身={originHidden} ({Fmt(realOriginRgb)}) | 左屏4K替身={Fmt(leftSeamRgb)} | 右屏2K替身={Fmt(rightSeamRgb)} -> {(seamOk ? "PASS" : "FAIL")}");

            // 阶段 2：鼠标跨过 X=3840 进入右屏 (3845, 630)，验证鼠标 Y 是否自动补偿到右屏同等物理高度 (~405 + 630/1.5 = 825)
            SetCursorPos(3845, 630);
            coordinator.Invoke(coordinator.OnDragStep);
            GetCursorPos(out POINT warpedCursor);
            bool warpOk = Math.Abs(warpedCursor.Y - 825) <= 3;
            Console.WriteLine($"  [2. 鼠标跨缝水平补偿] 输入(3845,630) -> 补偿后({warpedCursor.X},{warpedCursor.Y}) (期望 Y≈825) -> {(warpOk ? "PASS" : "FAIL")}");

            // 阶段 3：测试【正骑在两块屏幕中缝松手】（模拟用户反馈的异常放大场景）
            // 鼠标在右屏 (3900, 825) 时，窗口中心刚过中缝在右屏，左边缘原本还伸在左屏 -> 应干净贴齐右屏左边缘 X=3840 且宽高保持 ~600x400 绝不爆炸！
            SetCursorPos(3900, 825);
            coordinator.Invoke(coordinator.OnDragStep);
            Thread.Sleep(60);
            coordinator.Invoke(() => coordinator.FinalizeSession("SimulatedDropOnSeam"));
            Thread.Sleep(250);

            GetWindowRect(hwnd, out RECT landedRect);
            var landedLeftHalfRgb = ReadScreenRgb(landedRect.Left + 100, landedRect.Top + 100);
            bool sizeOk = Math.Abs(landedRect.Width - 600) <= 4 && Math.Abs(landedRect.Height - 400) <= 4;
            bool seamClampedOk = landedRect.Left >= mapper.Right.Bounds.Left - 16;
            bool visibleOk = landedLeftHalfRgb.R > 200;
            Console.WriteLine($"  [3. 中缝松手防爆炸与校准] 落位矩形={landedRect} (期望宽高 ~600x400, 贴齐右屏) | 恢复不透明采样={Fmt(landedLeftHalfRgb)} -> {(sizeOk && seamClampedOk && visibleOk ? "PASS" : "FAIL")}");

            return (seamOk && warpOk && sizeOk && seamClampedOk && visibleOk) ? 0 : 2;
        }
        finally
        {
            SetCursorPos(savedUserCursor.X, savedUserCursor.Y);
            if (hwnd != 0)
                SafetyGuard.RestoreWindow(hwnd, revertPosition: false);
            try { if (!child.HasExited) child.Kill(); } catch { /* ignore */ }
        }
    }

    private static int RunDummyTargetProcess()
    {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        _dummyWndProc = (hWnd, msg, wParam, lParam) =>
        {
            if (msg == WM_PAINT)
            {
                nint hdc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                GetWindowRect(hWnd, out RECT wr);
                var rL = new RECT { Left = 0, Top = 0, Right = wr.Width / 2, Bottom = wr.Height };
                var rR = new RECT { Left = wr.Width / 2, Top = 0, Right = wr.Width, Bottom = wr.Height };
                nint bL = CreateSolidBrush(0x003C28F0);
                nint bR = CreateSolidBrush(0x00F5821E);
                FillRect(hdc, ref rL, bL);
                FillRect(hdc, ref rR, bR);
                DeleteObject(bL);
                DeleteObject(bR);
                EndPaint(hWnd, ref ps);
                return 0;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        };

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

        nint hwnd = CreateWindowExW(
            WS_EX_TOPMOST,
            DummyClassName,
            "SelfTestResizableDummy",
            WS_POPUP | WS_THICKFRAME | WS_VISIBLE,
            2600, 600, 900, 600,
            0, 0, hInst, 0);

        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        Console.WriteLine($"HWND=0x{hwnd:X}");
        Console.Out.Flush();

        using var exitTimer = new Timer(_ => Environment.Exit(0), null, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
        while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        return 0;
    }

    private static (byte R, byte G, byte B) ReadScreenRgb(int x, int y)
    {
        nint sdc = GetDC(0);
        nint mdc = CreateCompatibleDC(sdc);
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
        nint dib = CreateDIBSection(sdc, ref bmi, DIB_RGB_COLORS, out nint bits, 0, 0);
        nint old = SelectObject(mdc, dib);
        BitBlt(mdc, 0, 0, 1, 1, sdc, x, y, SRCCOPY);
        uint px = (uint)Marshal.ReadInt32(bits);
        SelectObject(mdc, old);
        DeleteObject(dib);
        DeleteDC(mdc);
        ReleaseDC(0, sdc);
        return ((byte)((px >> 16) & 0xFF), (byte)((px >> 8) & 0xFF), (byte)(px & 0xFF));
    }

    private static string Fmt((byte R, byte G, byte B) c) => $"RGB({c.R},{c.G},{c.B})";
}
