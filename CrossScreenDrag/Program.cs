using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static CrossScreenDrag.NativeMethods;
using Timer = System.Threading.Timer;

namespace CrossScreenDrag;

internal static partial class Program
{
    private const string DummyClassName = "CrossScreenDrag_SelfTestDummy";
    private static WndProcDelegate? _dummyWndProc;
    internal static string Executable => Environment.ProcessPath ?? throw new InvalidOperationException("未找到程序文件");
    private static ProcessStartInfo DummyStart(string flags = "")
    {
        string args = $"--dummy-window {flags}";
        if (Path.GetFileNameWithoutExtension(Executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            args = $"\"{Path.Combine(AppContext.BaseDirectory, "CrossScreenDrag.dll")}\" {args}";
        return new ProcessStartInfo(Executable, args) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--dummy-window", StringComparer.OrdinalIgnoreCase))
        {
            return RunDummyTargetProcess(args.Contains("--system") ? -2 : args.Contains("--unaware") ? -1 : DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }

        Console.OutputEncoding = Encoding.UTF8;
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        bool selfTest = args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);
        bool inputTest = args.Contains("--input-test");
        bool tray = !selfTest && !inputTest && !args.Contains("--console") && !args.Contains("--trace");
        bool first = false;
        Mutex? instance = null;
        try { instance = new Mutex(false, selfTest ? null : @"Local\CrossScreenDrag.Desktop.v1", out first); }
        catch (UnauthorizedAccessException) { /* 已有更高权限的实例 */ }
        using var single = instance;
        if (!first && !selfTest)
        {
            if (tray) MessageBox.Show("跨屏拖动已运行。请在任务栏的隐藏图标中找到双屏图标。", "SeamDrag");
            return 3;
        }
        using var sessionLog = tray ? new SessionLog() : null;
        if (tray)
        {
            Console.SetOut(sessionLog!);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }
        SafetyGuard.Initialize();

        Console.WriteLine("================================================================");
        Console.WriteLine("  SeamDrag 0.3 · 跨屏拖动");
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

        using var coordinator = new DragCoordinator(mapper, args.Contains("--trace"), selfTest || inputTest);
        if (inputTest)
        {
            if (!args.Contains("--log-input")) return RunInputTest(mapper, coordinator);
            var output = Console.Out;
            using var log = new StreamWriter(Path.Combine(AppContext.BaseDirectory,"input-results.log"),false) { AutoFlush = true };
            Console.SetOut(log);
            try { return RunInputTest(mapper, coordinator); }
            finally { Console.SetOut(output); }
        }
        Console.WriteLine($"  全局紧急恢复退出热键 [Ctrl + Alt + Shift + Q]: {(coordinator.HotkeyRegistered ? "已就绪" : "注册失败")}");
        Console.WriteLine($"  WinEvent 拖动钩子监听: {(coordinator.HooksInstalled ? "已挂载" : "挂载失败")}");
        Console.WriteLine("----------------------------------------------------------------");

        if (selfTest)
        {
            if (!mapper.IsDualMonitor || mapper.SeamPixelX != 3840 || mapper.Right.Bounds.Top != 405)
            {
                Console.WriteLine("自检需要项目所用的 4K + 2K 双屏布局。");
                return 1;
            }
            int code = RunEndToEndSelfTest(mapper, coordinator);
            foreach (var awareness in new[] { DpiAwareness.System, DpiAwareness.Unaware })
                if (!TestRepeatedLanding(mapper, coordinator, awareness)) code = 2;
            if (!TestRepeatedLanding(mapper, coordinator, DpiAwareness.System, large: true)) code = 2;
            if (!TestCalibration(mapper, coordinator)) code = 2;
            if (!TestPauseAndExclusion(coordinator)) code = 2;
            if (!TrayApp.SmokeTest(coordinator, mapper)) code = 2;
            SafetyGuard.RestoreAll("SelfTestExit", revertPosition: false);
            return code;
        }

        if (!coordinator.HooksInstalled || !coordinator.HotkeyRegistered)
        {
            if (tray) MessageBox.Show("未能注册拖动监听或紧急热键，请检查是否已有实例运行。", "SeamDrag");
            return 4;
        }
        if (tray)
        {
            using var app = new TrayApp(coordinator, mapper);
            Application.Run(app);
            return 0;
        }
        coordinator.Configure(Preferences.Load(), false);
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

        using var child = Process.Start(DummyStart())!;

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
            coordinator.TestCursor = new POINT { X = 3050, Y = 630 };
            Thread.Sleep(30);
            coordinator.Invoke(() => coordinator.BeginTrackingWindow(hwnd, simulatedTest: true));

            // 阶段 1：拖动到正跨中缝位置（鼠标移至左屏 X=3839, Y=630 前 -> X=3540, Y=630 时窗口右半已跨入右屏！）
            // 当鼠标在左屏 (3810, 630) 时：unifiedCursor=(2540, 420)，窗口 grabRatioX=0.5 (宽600) -> 替身左=2240, 右=2840（完美横跨 2560 中缝！）
            coordinator.TestCursor = new POINT { X = 3810, Y = 630 };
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
            coordinator.TestCursor = new POINT { X = 3845, Y = 630 };
            coordinator.Invoke(coordinator.OnDragStep);
            var warpedCursor = coordinator.TestCursor;
            bool warpOk = Math.Abs(warpedCursor.Y - 825) <= 3;
            Console.WriteLine($"  [2. 鼠标跨缝水平补偿] 输入(3845,630) -> 补偿后({warpedCursor.X},{warpedCursor.Y}) (期望 Y≈825) -> {(warpOk ? "PASS" : "FAIL")}");

            // 阶段 3：测试【正骑在两块屏幕中缝松手】（模拟用户反馈的异常放大场景）
            // 鼠标在右屏 (3900, 825) 时，窗口中心刚过中缝在右屏，左边缘原本还伸在左屏 -> 应干净贴齐右屏左边缘 X=3840 且宽高保持 ~600x400 绝不爆炸！
            coordinator.TestCursor = new POINT { X = 3900, Y = 825 };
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

            bool stable = TestSeamDrift(mapper);
            bool walls = TestBlindZones(mapper);
            bool diagonal = TestDiagonal(mapper);
            return (seamOk && warpOk && sizeOk && seamClampedOk && visibleOk && stable && walls && diagonal) ? 0 : 2;
        }
        finally
        {
            if (hwnd != 0)
                SafetyGuard.RestoreWindow(hwnd, revertPosition: false);
            try { if (!child.HasExited) child.Kill(); } catch { /* ignore */ }
        }
    }

    private static bool TestCalibration(MonitorMapper mapper, DragCoordinator coordinator)
    {
        try
        {
            var settings = new Preferences { GapMm = 12, OffsetMm = 7.5 };
            coordinator.Configure(settings, false);
            var side = ScreenSide.Left;
            var before = new POINT { X=3838, Y=630 };
            var across = mapper.WarpCursorAcrossSeamIfNeeded(new POINT { X=3841, Y=630 }, before, ref side, out _, true);
            var unified = mapper.CursorPixelToUnified(across, side);
            var back = mapper.WarpCursorAcrossSeamIfNeeded(new POINT { X=3839, Y=across.Y }, across, ref side, out _, true);
            var ghost = new UnifiedRect(2300, 420, 660, 400);
            mapper.ComputeMonitorSlices(ghost,out bool left,out var l,out _,out double a,out bool right,out var r,out double b,out _);
            var landing = mapper.ComputeLandingVisibleRect(ghost);
            bool pass = Math.Abs(unified.Y-420) <= 0.5 && Math.Abs(back.Y-630) <= 1 && left && right &&
                Math.Abs((b-a)*ghost.Width - 12*MonitorMapper.UnitsPerMm) < 0.01 && l.Top == 630 && r.Top == across.Y &&
                landing.TargetVisibleRect.Top == r.Top && landing.TargetVisibleRect.Left == 3840;
            Console.WriteLine($"[Calibration] {(pass ? "PASS" : "FAIL")}");
            return pass;
        }
        finally { coordinator.Configure(new(), false); }
    }

    private static bool TestPauseAndExclusion(DragCoordinator coordinator)
    {
        using var child = Process.Start(DummyStart())!;
        try
        {
            if (child.StandardOutput.ReadLine() is not string line || !line.StartsWith("HWND=0x")) return false;
            var hwnd = (nint)Convert.ToInt64(line[7..],16);
            Thread.Sleep(200);
            var style = GetWindowLongPtr(hwnd,GWL_EXSTYLE);
            bool active = false;
            coordinator.Invoke(() =>
            {
                coordinator.TestCursor = new POINT { X=3050, Y=630 };
                coordinator.BeginTrackingWindow(hwnd,true);
                coordinator.TestCursor = new POINT { X=3820, Y=630 };
                coordinator.OnDragStep();
                active = coordinator.ActiveDrag?.ProxyActive == true;
            });
            coordinator.Configure(new(),true);
            bool restored = GetWindowLongPtr(hwnd,GWL_EXSTYLE) == style;
            bool skipped = true;
            void TryStart()
            {
                coordinator.BeginTrackingWindow(hwnd,true);
                skipped &= coordinator.ActiveDrag == null;
            }
            coordinator.Invoke(TryStart);
            coordinator.Configure(new Preferences { Excluded = Preferences.Normalize([child.ProcessName.ToUpperInvariant()+".exe"]) },false);
            coordinator.Invoke(TryStart);
            bool pass = active && restored && skipped;
            Console.WriteLine($"[Pause, restore, exclude] {(pass ? "PASS" : "FAIL")}");
            return pass;
        }
        finally
        {
            coordinator.Configure(new(),false);
            if (!child.HasExited) child.Kill();
        }
    }

    private static bool TestDiagonal(MonitorMapper mapper)
    {
        bool ok = true;
        foreach (var (x0,y0,x1,y1,expected) in new[] {
            (3838, 630, 3842, 633, 827), (3900, 900, 3600, 850, 668),
            (2900, 600, 4900, 750, 905), (3838, 250, 3841, 462, 572),
            (3837, 250, 3839, 265, 582) })
        {
            var side = mapper.GetSideForPixelX(x0);
            var mapped = mapper.WarpCursorAcrossSeamIfNeeded(new POINT { X=x1, Y=y1 },
                new POINT { X=x0, Y=y0 }, ref side, out bool warped, simulate:true);
            ok &= warped && mapped.Y == expected;
        }
        Console.WriteLine($"  [6. 斜拖、快速跨缝、系统推移] {(ok ? "PASS" : "FAIL")}");
        return ok;
    }

    private static bool TestBlindZones(MonitorMapper mapper)
    {
        int seam = mapper.SeamPixelX;
        bool ok = true;
        foreach (int y in new[] { 0, 250, 1900, 2159 })
        {
            var side = ScreenSide.Left;
            var before = new POINT { X = seam - 2, Y = y };
            var wall = new POINT { X = seam - 1, Y = y };
            var mapped = mapper.WarpCursorAcrossSeamIfNeeded(wall, before, ref side, out bool crossed, simulate: true);
            ok &= crossed && mapped.X == seam && mapped.Y >= 405 && mapped.Y < 1845;
            var back = mapper.WarpCursorAcrossSeamIfNeeded(new POINT { X = seam - 1, Y = mapped.Y }, mapped, ref side, out bool returned, simulate: true);
            ok &= returned && side == ScreenSide.Left && Math.Abs(back.Y - y) <= 1;
        }
        Console.WriteLine($"  [5. 上下盲区往返] {(ok ? "PASS" : "FAIL")}");
        return ok;
    }

    private static bool TestSeamDrift(MonitorMapper mapper)
    {
        int seam = mapper.SeamPixelX;
        var side = ScreenSide.Left;
        var previous = new POINT { X = seam - 1, Y = 1500 };
        int maxError = 0;
        for (int i = 0; i < 100; i++)
        {
            bool right = i % 2 == 0;
            var sample = new POINT { X = right ? seam : seam - 1, Y = previous.Y };
            previous = mapper.WarpCursorAcrossSeamIfNeeded(sample, previous, ref side, out bool warped, simulate: true);
            if (!warped || previous.X != sample.X) return false;
            maxError = Math.Max(maxError, Math.Abs(previous.Y - (right ? 1405 : 1500)));
        }
        Console.WriteLine($"  [4. 中缝 1px 往返 50 次] 最大 Y 偏差={maxError}px -> {(maxError <= 1 ? "PASS" : "FAIL")}");
        return maxError <= 1;
    }

    private static bool TestRepeatedLanding(MonitorMapper mapper, DragCoordinator coordinator, DpiAwareness awareness, bool large = false)
    {
        string flag = awareness == DpiAwareness.System ? "--system" : "--unaware";
        if (large) flag += " --large";
        using var child = Process.Start(DummyStart(flag))!;
        try
        {
            if (child.StandardOutput.ReadLine() is not string line || !line.StartsWith("HWND=0x")) return false;
            nint hwnd = (nint)Convert.ToInt64(line[7..], 16);
            if (GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd)) != awareness) return false;
            Thread.Sleep(200);
            GetWindowRect(hwnd, out RECT start);
            bool ok = true;
            for (int i = 0; i < 5; i++)
            {
                bool right = i % 2 == 0;
                GetWindowRect(hwnd, out var r);
                coordinator.TestCursor = new POINT { X = r.Left + r.Width / 2, Y = r.Top + (right ? 30 : 20) };
                coordinator.Invoke(() => coordinator.BeginTrackingWindow(hwnd, simulatedTest: true));
                coordinator.TestCursor = new POINT { X = mapper.SeamPixelX + (right ? -20 : 20), Y = right ? 630 : 825 };
                coordinator.Invoke(coordinator.OnDragStep);
                coordinator.TestCursor = new POINT { X = mapper.SeamPixelX + (right ? 60 : -60), Y = right ? 630 : 825 };
                coordinator.Invoke(coordinator.OnDragStep);
                if (large && i == 0)
                {
                    // 模拟真实拖动循环里发生的额外放大，确认落位能找回起拖尺寸。
                    var prev = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd));
                    if (prev == 0) return false;
                    try
                    {
                        if (!SetWindowPos(hwnd,0,0,0,2169,1400,SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE) ||
                            !GetWindowRect(hwnd,out var changed) || changed.Width != 2169 || changed.Height != 1400) return false;
                    }
                    finally { SetThreadDpiAwarenessContext(prev); }
                }
                coordinator.Invoke(() => coordinator.FinalizeSession("RepeatedDrop"));
                Thread.Sleep(120);
                GetWindowRect(hwnd, out var end);
                double scale = right ? mapper.RightScaleX / mapper.LeftScaleX : 1;
                bool pass = Math.Abs(end.Width - start.Width * scale) <= 3 && Math.Abs(end.Height - start.Height * scale) <= 3
                    && Math.Abs((right ? end.Left : end.Right) - mapper.SeamPixelX) <= 16
                    && Math.Abs(end.Top - (right ? 805 : 600)) <= 8;
                Console.WriteLine($"  [{awareness} {i+1}/5] {start} -> {end} {(pass ? "PASS" : "FAIL")}");
                ok &= pass;
            }
            return ok;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    private static int RunDummyTargetProcess(nint context)
    {
        if (!SetProcessDpiAwarenessContext(context)) return 1;
        _dummyWndProc = (hWnd, msg, wParam, lParam) =>
        {
            if (msg == 0x0084)
            {
                // WM_NCHITTEST：保留右侧边框，供输入测试检查 resize 不会被接管。
                GetWindowRect(hWnd, out var bounds);
                return (short)(lParam.ToInt64() & 0xffff) >= bounds.Right - 6 ? 11 : 2;
            }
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

        bool large = Environment.GetCommandLineArgs().Contains("--large");
        nint hwnd = CreateWindowExW(
            WS_EX_TOPMOST,
            DummyClassName,
            "SelfTestResizableDummy",
            WS_POPUP | WS_THICKFRAME | WS_VISIBLE,
            large ? 1093 : context == -1 ? 1700 : 2600, large ? 292 : context == -1 ? 400 : 600,
            large ? 1869 : context == -1 ? 600 : 900, large ? 1100 : context == -1 ? 400 : 600,
            0, 0, hInst, 0);

        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);

        Console.WriteLine($"HWND=0x{hwnd:X}");
        Console.Out.Flush();

        using var exitTimer = new Timer(_ => Environment.Exit(0), null, TimeSpan.FromSeconds(40), Timeout.InfiniteTimeSpan);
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
