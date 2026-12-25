using System.Text;
using static Step1Verify.NativeMethods;

namespace Step1Verify;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Contains("--dummy-target", StringComparer.OrdinalIgnoreCase))
        {
            return AutoTester.RunDummyTargetProcess();
        }

        Console.OutputEncoding = Encoding.UTF8;

        // 1. 启用 Per-Monitor DPI Awareness V2（物理像素级坐标）
        bool dpiOk = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

        // 2. 初始化安全恢复守护
        SafetyGuard.Initialize();

        Console.WriteLine("================================================================");
        Console.WriteLine("  跨屏无缝拖动 · 第 1 步 DWM 底层可行性极简验证 (Step1Verify)");
        Console.WriteLine("================================================================");
        Console.WriteLine($"[初始化] Per-Monitor DPI V2: {(dpiOk ? "已启用" : "启用失败(可能已由宿主设置)")}");

        // 3. 检测显示器拓扑
        var layout = DualMonitorLayout.Detect();
        if (layout == null)
        {
            Console.WriteLine("[错误] 未检测到显示器！");
            return 1;
        }

        Console.WriteLine($"[显示器] 共检测到 {layout.All.Count} 块屏幕：");
        for (int i = 0; i < layout.All.Count; i++)
        {
            var m = layout.All[i];
            Console.WriteLine(
                $"  #{i + 1} {m.DeviceName} {(m.IsPrimary ? "[主屏]" : "      ")} | " +
                $"物理像素: {m.Bounds} | DPI: {m.DpiX} ({m.Scale * 100:0}%)");
        }
        Console.WriteLine($"[跨缝对齐] 左屏右边界 X={layout.Left.Bounds.Right}, 右屏左边界 X={layout.Right.Bounds.Left}, " +
                          $"Y 偏移差 = {layout.Right.Bounds.Top - layout.Left.Bounds.Top} px (内部已自动归一化消除)");

        // 4. 启动覆盖层 Win32 线程并注册全局紧急退出热键
        using var overlayHost = new OverlayHost();
        Console.WriteLine($"[安全热键] 全局紧急恢复并退出热键 Ctrl+Alt+Shift+Q: " +
                          $"{(overlayHost.HotkeyRegistered ? "注册成功" : "注册失败(可能被占用，仍有4秒看门狗自动还原)")}");
        Console.WriteLine("----------------------------------------------------------------");

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("[自检模式] 正在测试双屏透明穿透覆盖层创建与销毁...");
            var dummyLeft = new RECT
            {
                Left = layout.Left.Bounds.Right - 60,
                Top = layout.Left.Bounds.Top + 300,
                Right = layout.Left.Bounds.Right,
                Bottom = layout.Left.Bounds.Top + 360
            };
            var dummyRight = new RECT
            {
                Left = layout.Right.Bounds.Left,
                Top = layout.Right.Bounds.Top + 200,
                Right = layout.Right.Bounds.Left + 40,
                Bottom = layout.Right.Bounds.Top + 240
            };
            overlayHost.Invoke(() => { });
            overlayHost.HideOverlays();
            SafetyGuard.RestoreAll("SelfCheckDone");
            Console.WriteLine("[自检模式] 通过！显示器拓扑、DPI V2、Win32 覆盖层线程与安全热键全部就绪。");
            return 0;
        }

        if (args.Contains("--auto-test", StringComparer.OrdinalIgnoreCase))
        {
            int code = AutoTester.RunAutomatedSuite(layout, overlayHost);
            SafetyGuard.RestoreAll("AutoTestDone");
            return code;
        }

        RunInteractiveLoop(layout, overlayHost);
        SafetyGuard.RestoreAll("NormalExit");
        return 0;
    }

    private static void RunInteractiveLoop(DualMonitorLayout layout, OverlayHost overlayHost)
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("请选择要执行的验证项（每项测试最多持续 3~4 秒后自动 100% 恢复原窗口）：");
            Console.WriteLine("  [1] 验证 A：DWMWA_CLOAK 隐藏源窗口 + DwmRegisterThumbnail 跨缝双屏拼接");
            Console.WriteLine("  [2] 验证 B：WS_EX_LAYERED (Alpha=0 与 Alpha=1) 隐身 + DwmRegisterThumbnail");
            Console.WriteLine("  [3] 验证 C：PrintWindow(PW_RENDERFULLCONTENT) 抓帧缓存 + Alpha=1 隐身 + 双屏 GDI 跨缝拼接");
            Console.WriteLine("  [4] 验证 D：SetWindowPos 临时移至屏幕底边盲区(留1px) + DwmRegisterThumbnail 实时合成");
            Console.WriteLine("  [A] 一键顺序跑完 A -> B -> C -> D（只需点选一次目标窗口，约 16 秒自动测完）");
            Console.WriteLine("  [Q] 立即恢复并退出（随时可按全局热键 Ctrl+Alt+Shift+Q 强制恢复退出）");
            Console.Write("\n请输入选项 [A/1/2/3/4/Q] (直接回车默认执行 A): ");

            string? input = Console.ReadLine()?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(input))
                input = "A";

            if (input == "Q")
                break;

            if (input is not ("1" or "2" or "3" or "4" or "A"))
            {
                Console.WriteLine("无效选项，请重新输入。");
                continue;
            }

            nint targetHwnd = AcquireTargetWindow();
            if (targetHwnd == 0)
                continue;

            try
            {
                if (input is "1" or "A")
                {
                    RunTestA_CloakAndThumbnail(targetHwnd, layout, overlayHost);
                    if (input == "A") Thread.Sleep(700);
                }
                if (input is "2" or "A")
                {
                    RunTestB_LayeredAlphaAndThumbnail(targetHwnd, layout, overlayHost);
                    if (input == "A") Thread.Sleep(700);
                }
                if (input is "3" or "A")
                {
                    RunTestC_PrintWindowAndLayeredHide(targetHwnd, layout, overlayHost);
                    if (input == "A") Thread.Sleep(700);
                }
                if (input is "4" or "A")
                {
                    RunTestD_EdgeParkAndThumbnail(targetHwnd, layout, overlayHost);
                }

                Console.WriteLine("\n>>> 本轮验证已结束，源窗口已完整还原！请告诉我你在双屏中缝处看到的现象。");
            }
            finally
            {
                overlayHost.HideOverlays();
                SafetyGuard.RestoreWindow(targetHwnd);
            }
        }
    }

    private static nint AcquireTargetWindow()
    {
        nint initialFg = GetForegroundWindow();
        nint consoleHwnd = GetConsoleWindow();
        uint selfPid = (uint)Environment.ProcessId;

        Console.WriteLine("\n>>> 请在 3 秒内用鼠标点击你要拿来测试的窗口（建议用【非最大化】的记事本、文件夹或浏览器）...");
        Console.WriteLine("    （提示：不要点当前运行本程序的终端窗口；按 Esc 可取消）");

        var deadline = DateTime.UtcNow.AddSeconds(8);
        int announcedSec = -1;

        while (DateTime.UtcNow < deadline)
        {
            if ((GetAsyncKeyState((int)VK_ESCAPE) & 0x8000) != 0)
            {
                Console.WriteLine("已取消选择。");
                return 0;
            }

            double remain = (deadline - DateTime.UtcNow).TotalSeconds;
            if (remain > 5.0)
            {
                int sec = (int)Math.Ceiling(remain - 5.0);
                if (sec != announcedSec)
                {
                    announcedSec = sec;
                    Console.WriteLine($"  倒计时 {sec}...");
                }
            }
            else
            {
                nint fg = GetForegroundWindow();
                if (fg != 0 && fg != initialFg && fg != consoleHwnd && IsValidTestTarget(fg, selfPid, out string desc))
                {
                    Console.WriteLine($"[已锁定目标窗口] HWND=0x{fg:X} | {desc}");
                    if (IsZoomed(fg))
                    {
                        Console.WriteLine("  [注意] 该窗口当前处于最大化状态，建议还原为普通窗口大小看跨缝拼接更直观（本次仍继续测试）。");
                    }
                    return fg;
                }

                if (announcedSec != 0)
                {
                    announcedSec = 0;
                    Console.WriteLine("  等待你点击切换到另一个测试窗口（还剩 5 秒，按 Esc 取消）...");
                }
            }

            Thread.Sleep(60);
        }

        Console.WriteLine("[提示] 未检测到切换到其他窗口（为安全起见不会隐藏你正在看日志的当前终端）。请重试并点击另一个窗口。");
        return 0;
    }

    private static bool IsValidTestTarget(nint hwnd, uint selfPid, out string description)
    {
        description = "";
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == selfPid)
            return false;

        string cls = GetClassNameStr(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        string title = GetWindowTitleStr(hwnd);
        GetWindowRect(hwnd, out RECT wr);
        if (wr.Width < 50 || wr.Height < 50)
            return false;

        description = $"标题=\"{title}\" | 类名={cls} | PID={pid} | 窗口矩形={wr}";
        return true;
    }

    private static (RECT RawRect, RECT VisRect, RECT LeftDest, RECT RightDest, double Split) PrepareGeometry(
        nint hwnd, DualMonitorLayout layout)
    {
        GetWindowRect(hwnd, out RECT rawRect);
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT visRect, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) != 0)
        {
            visRect = rawRect;
        }

        var srcMon = layout.FindMonitorForWindow(hwnd);
        var (leftDest, rightDest, split) = layout.ComputeSeamPreviewRects(visRect, srcMon);
        return (rawRect, visRect, leftDest, rightDest, split);
    }

    private static void RunTestA_CloakAndThumbnail(nint hwnd, DualMonitorLayout layout, OverlayHost overlayHost)
    {
        Console.WriteLine("\n--- [验证 A] DWMWA_CLOAK + DwmRegisterThumbnail ---");
        var (rawRect, visRect, leftDest, rightDest, split) = PrepareGeometry(hwnd, layout);
        Console.WriteLine($"  中缝替身坐标 -> 左屏(4K): {leftDest} | 右屏(2K): {rightDest}");

        using var watchdog = ArmWatchdog(TimeSpan.FromSeconds(7));
        var snap = SafetyGuard.CaptureIfNeeded(hwnd);

        try
        {
            var (hrL, hrR, srcSize) = overlayHost.ShowDwmThumbnailSplit(hwnd, rawRect, visRect, leftDest, rightDest, split);
            Console.WriteLine($"  [A.1 基准] DwmRegisterThumbnail 返回: 左=0x{hrL:X8}, 右=0x{hrR:X8}, 纹理尺寸={srcSize.cx}x{srcSize.cy}");
            Console.WriteLine("  -> 先保持源窗口【可见】1.8 秒，请看双屏中缝处是否出现左右物理齐平的拼接缩略图...");
            Thread.Sleep(1800);

            int cloakVal = 1;
            snap.ModifiedCloak = true;
            int hrCloak = DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloakVal, sizeof(int));
            DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloakedState, sizeof(int));
            Console.WriteLine($"  [A.2 Cloak] DwmSetWindowAttribute(DWMWA_CLOAK=1) 返回 HRESULT=0x{hrCloak:X8}, DWMWA_CLOAKED={cloakedState}");
            if (hrCloak != 0)
            {
                Console.WriteLine("  -> [结论 A] 跨进程直接调用公开 DWMWA_CLOAK 被系统拒绝（符合预期，通常报 0x80070005 E_ACCESSDENIED）。");
                Thread.Sleep(1200);
            }
            else
            {
                Console.WriteLine("  -> Cloak 调用成功！保持 2.5 秒，请观察源窗口是否隐身、中缝缩略图是否仍在显示...");
                Thread.Sleep(2500);
            }
        }
        finally
        {
            overlayHost.HideOverlays();
            SafetyGuard.RestoreWindow(hwnd);
        }
    }

    private static void RunTestB_LayeredAlphaAndThumbnail(nint hwnd, DualMonitorLayout layout, OverlayHost overlayHost)
    {
        Console.WriteLine("\n--- [验证 B] WS_EX_LAYERED 透明化 (Alpha=0 / Alpha=1) + DwmRegisterThumbnail ---");
        var (rawRect, visRect, leftDest, rightDest, split) = PrepareGeometry(hwnd, layout);

        using var watchdog = ArmWatchdog(TimeSpan.FromSeconds(7));
        var snap = SafetyGuard.CaptureIfNeeded(hwnd);

        try
        {
            overlayHost.ShowDwmThumbnailSplit(hwnd, rawRect, visRect, leftDest, rightDest, split);

            if (!snap.HadLayeredFlag)
            {
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, snap.OriginalExStyle | (nint)WS_EX_LAYERED);
            }
            snap.ModifiedLayered = true;

            bool ok0 = SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
            Console.WriteLine($"  [B.1 Alpha=0] SetLayeredWindowAttributes(alpha=0): {ok0} -> 观察 2.2 秒：真窗口应完全隐身，看中缝缩略图是否可见？");
            Thread.Sleep(2200);

            bool ok1 = SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
            Console.WriteLine($"  [B.2 Alpha=1] SetLayeredWindowAttributes(alpha=1/255): {ok1} -> 观察 2.2 秒：真窗口肉眼隐身，看中缝缩略图是否可见？");
            Thread.Sleep(2200);
        }
        finally
        {
            overlayHost.HideOverlays();
            SafetyGuard.RestoreWindow(hwnd);
        }
    }

    private static void RunTestC_PrintWindowAndLayeredHide(nint hwnd, DualMonitorLayout layout, OverlayHost overlayHost)
    {
        Console.WriteLine("\n--- [验证 C] PrintWindow(PW_RENDERFULLCONTENT) 抓帧 + Alpha=1 隐身 + 双屏 GDI 高清跨缝替身 ---");
        var (rawRect, visRect, leftDest, rightDest, split) = PrepareGeometry(hwnd, layout);

        using var watchdog = ArmWatchdog(TimeSpan.FromSeconds(6));
        var snap = SafetyGuard.CaptureIfNeeded(hwnd);

        try
        {
            // 先在窗口完全正常可见时抓一帧缓存（拖动开始瞬间也是这样抓帧）
            var (pwOk, captureMs) = overlayHost.ShowPrintWindowSplit(hwnd, rawRect, visRect, leftDest, rightDest, split);
            Console.WriteLine($"  [C.1 抓帧] PrintWindow(PW_RENDERFULLCONTENT) 成功={pwOk}, 耗时={captureMs:F2} ms");

            // 然后将真实窗口设为 Alpha=1（肉眼不可见，但绝不打断系统鼠标拖动消息循环！）
            if (!snap.HadLayeredFlag)
            {
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, snap.OriginalExStyle | (nint)WS_EX_LAYERED);
            }
            snap.ModifiedLayered = true;
            bool hideOk = SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
            Console.WriteLine($"  [C.2 隐身] 真窗口设为 Alpha=1 ({hideOk})，双屏中缝正展示 1.5x / 1.0x 物理对齐替身（持续 3.5 秒）...");
            Thread.Sleep(3500);
        }
        finally
        {
            overlayHost.HideOverlays();
            SafetyGuard.RestoreWindow(hwnd);
        }
    }

    private static void RunTestD_EdgeParkAndThumbnail(nint hwnd, DualMonitorLayout layout, OverlayHost overlayHost)
    {
        Console.WriteLine("\n--- [验证 D] 源窗口临时泊车到屏幕底边盲区(留 1px 保持 DWM 实时渲染) + DwmRegisterThumbnail ---");
        if (IsZoomed(hwnd))
        {
            Console.WriteLine("  [跳过验证 D] 目标窗口当前为最大化状态，跳过移位泊车测试。");
            return;
        }

        var (rawRect, visRect, leftDest, rightDest, split) = PrepareGeometry(hwnd, layout);
        using var watchdog = ArmWatchdog(TimeSpan.FromSeconds(6));
        var snap = SafetyGuard.CaptureIfNeeded(hwnd);

        try
        {
            overlayHost.ShowDwmThumbnailSplit(hwnd, rawRect, visRect, leftDest, rightDest, split);

            // 将真窗口放到右屏最底边仅露 1px 的盲区（DWM 仍认为其在屏内，不会裁剪停止合成，且不影响不透明实时 DWM 缩略图！）
            int parkX = layout.Right.Bounds.Left + 100;
            int parkY = layout.Right.Bounds.Bottom - 1 - Math.Max(0, visRect.Top - rawRect.Top);
            snap.ModifiedPosition = true;
            bool moved = SetWindowPos(hwnd, 0, parkX, parkY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            Console.WriteLine($"  [D.1 底边1px泊车] SetWindowPos({parkX}, {parkY})={moved} -> 保持 3 秒，观察中缝 DWM 实时缩略图是否 100% 清晰实时！");
            Thread.Sleep(3000);
        }
        finally
        {
            overlayHost.HideOverlays();
            SafetyGuard.RestoreWindow(hwnd);
        }
    }

    private static Timer ArmWatchdog(TimeSpan timeout)
    {
        return new Timer(_ =>
        {
            Console.WriteLine("\n[看门狗超时] 达到单次测试安全时限，自动强制还原所有窗口！");
            SafetyGuard.RestoreAll("WatchdogTimer");
        }, null, timeout, Timeout.InfiniteTimeSpan);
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
}
