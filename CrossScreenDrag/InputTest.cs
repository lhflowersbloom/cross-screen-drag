using System.Diagnostics;
using System.Runtime.InteropServices;
using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

internal static partial class Program
{
    // DEVMODEW：只读取当前显示模式的刷新率。
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public uint Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DisplayMode info);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);

    private static bool IsCaption(nint hwnd, POINT p)
    {
        var hitWindow = WindowFromPoint(p);
        if (hitWindow == 0 || GetAncestor(hitWindow, 2) != hwnd) return false;
        return SendMessageTimeoutW(hitWindow, 0x84, 0, (p.Y << 16) | (p.X & 65535), 2, 100, out var hit) != 0 && hit == 2;
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint message, nuint w, nint l, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    private static bool TestCancelAndResize(nint hwnd, DragCoordinator coordinator)
    {
        if (!GetWindowRect(hwnd, out var start)) return false;
        var style = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        int y = start.Top + 30;
        if (!SetCursorPos(start.Left + start.Width/2, y)) return false;
        Thread.Sleep(50);
        if (!GetCursorPos(out var p) || !IsCaption(hwnd,p) || (GetAsyncKeyState(VK_LBUTTON) & 0x8000)!=0) return false;
        bool active = false;
        try
        {
            mouse_event(2,0,0,0,0);
            Thread.Sleep(60);
            SetCursorPos(p.X+15,y);
            Thread.Sleep(60);
            SetCursorPos(3800,y);
            Thread.Sleep(120);
            coordinator.Invoke(() => active = coordinator.ActiveDrag?.ProxyActive == true);
            if (!active || GetForegroundWindow() != hwnd) return false;
            try { keybd_event(VK_ESCAPE,0,0,0); Thread.Sleep(60); }
            finally { keybd_event(VK_ESCAPE,0,2,0); }
        }
        finally { mouse_event(4,0,0,0,0); }
        Thread.Sleep(200);
        GetWindowRect(hwnd, out var after);
        bool cancel = after.Equals(start) && GetWindowLongPtr(hwnd,GWL_EXSTYLE)==style;
        Console.WriteLine($"[Escape] {after} {(cancel ? "PASS" : "FAIL")}");
        if (!cancel || !SetCursorPos(start.Right-3,start.Top+200)) return false;
        Thread.Sleep(50);
        if (!GetCursorPos(out p) || WindowFromPoint(p)!=hwnd || (GetAsyncKeyState(VK_LBUTTON) & 0x8000)!=0 ||
            SendMessageTimeoutW(hwnd,0x84,0,(p.Y<<16)|p.X,2,100,out var hit)==0 || hit!=11) return false;
        try
        {
            mouse_event(2,0,0,0,0);
            Thread.Sleep(60);
            for (int i=1; i<=10; i++) { SetCursorPos(p.X+38*i,p.Y); Thread.Sleep(20); }
            coordinator.Invoke(() => active = coordinator.ActiveDrag?.ProxyActive == true);
        }
        finally { mouse_event(4,0,0,0,0); }
        Thread.Sleep(160);
        GetWindowRect(hwnd, out after);
        bool resize = !active && after.Left==start.Left && after.Width>start.Width+300 && GetWindowLongPtr(hwnd,GWL_EXSTYLE)==style;
        Console.WriteLine($"[Resize] {after} {(resize ? "PASS" : "FAIL")}");
        SetWindowPos(hwnd,0,start.Left,start.Top,start.Width,start.Height,SWP_NOZORDER|SWP_NOACTIVATE);
        Thread.Sleep(150);
        return resize;
    }

    private static bool TestTaskInput(MonitorMapper mapper, DragCoordinator coordinator, List<double> timings, List<double> intervals)
    {
        using var task = Process.GetProcessesByName("Taskmgr").FirstOrDefault(p => p.MainWindowHandle != 0);
        if (task == null || !string.Equals(task.MainModule?.FileName, Path.Combine(Environment.SystemDirectory, "Taskmgr.exe"), StringComparison.OrdinalIgnoreCase)) return false;
        var h = task.MainWindowHandle;
        if (!GetWindowRect(h, out var start) || IsZoomed(h) || IsIconic(h) || start.Left < 0 ||
            GetDpiForWindow(h) != 144 || GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(h)) != DpiAwareness.System) return false;
        bool fromRight = start.Left >= 3840 - 16;
        if (!fromRight && start.Right > 3840 + 16) return false;
        nint previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(h));
        if (previous == 0) return false;
        RECT native;
        try { if (!GetWindowRect(h, out native)) return false; }
        finally { SetThreadDpiAwarenessContext(previous); }
        double ratio = fromRight ? 1.5 : 1;
        if (Math.Abs(native.Left - start.Left * ratio) > 2 || Math.Abs(native.Top - start.Top * ratio) > 2 ||
            Math.Abs(native.Width - start.Width * ratio) > 2 || Math.Abs(native.Height - start.Height * ratio) > 2) return false;
        Console.WriteLine($"Taskmgr before={start}");
        coordinator.Invoke(() => coordinator.InputTestWindow = h);
        bool ok = true;
        try
        {
            SetForegroundWindow(h);
            Thread.Sleep(350);
            for (int i=0; i<2; i++)
            {
                if (task.HasExited || !DragWithInput(h, mapper, coordinator, fromRight ? 1-i : i, timings, intervals, native)) { ok=false; break; }
            }
        }
        finally
        {
            Thread.Sleep(250);
            coordinator.Invoke(() => coordinator.InputTestWindow = 0);
            if (!task.HasExited && IsWindow(h))
            {
                nint old = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(h));
                if (old != 0)
                {
                    try { SetWindowPos(h,0,native.Left,native.Top,native.Width,native.Height,SWP_NOZORDER|SWP_NOACTIVATE); }
                    finally { SetThreadDpiAwarenessContext(old); }
                }
                Thread.Sleep(250);
                GetWindowRect(h,out var end);
                Console.WriteLine($"Taskmgr restored={end.Equals(start)} {end}");
                ok &= end.Equals(start);
            }
        }
        return ok;
    }

    private static void ReportTimes(string label, List<double> values)
    {
        if (values.Count == 0) return;
        values.Sort();
        Console.WriteLine($"[{label}] n={values.Count} median={values[values.Count/2]:F2}ms p95={values[(int)Math.Ceiling(values.Count * .95)-1]:F2}ms max={values[^1]:F2}ms");
    }

    private static int RunInputTest(MonitorMapper mapper, DragCoordinator coordinator)
    {
        if (!mapper.IsDualMonitor || mapper.SeamPixelX != 3840 || mapper.Left.Bounds.Width != 3840 || mapper.Right.Bounds.Width != 2560 ||
            !coordinator.HooksInstalled || !coordinator.HotkeyRegistered || !GetCursorPos(out var saved) ||
            ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) != 0) return 1;
        try
        {
            var timings = new List<double>();
            var intervals = new List<double>();
            foreach (var monitor in mapper.All)
            {
                var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
                if (EnumDisplaySettingsW(monitor.DeviceName, -1, ref mode))
                    Console.WriteLine($"[Display] {monitor.DeviceName} {mode.Frequency} Hz");
            }
            var flush = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                long start = Stopwatch.GetTimestamp();
                if (DwmFlush() == 0) flush.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            ReportTimes("DwmFlush wait", flush);
            if (Environment.GetCommandLineArgs().Contains("--task-only"))
                return TestTaskInput(mapper, coordinator, timings, intervals) ? 0 : 2;
            bool passed = true;
            foreach (string flag in new[] { "--system", "--unaware", "--per-monitor" })
            {
                using var child = Process.Start(DummyStart(flag))!;
                try
                {
                    if (child.StandardOutput.ReadLine() is not string line || !line.StartsWith("HWND=0x")) return 1;
                    nint hwnd = (nint)Convert.ToInt64(line[7..], 16);
                    coordinator.Invoke(() => coordinator.InputTestWindow = hwnd);
                    Thread.Sleep(250);
                    if (flag == "--per-monitor" && !TestCancelAndResize(hwnd,coordinator))
                    {
                        Console.WriteLine("FAIL: cancel/resize");
                        passed = false;
                    }
                    for (int i = 0; i < 7; i++)
                    {
                        if (!DragWithInput(hwnd, mapper, coordinator, i, timings, intervals)) { passed = false; break; }
                    }
                }
                finally
                {
                    coordinator.Invoke(() => coordinator.InputTestWindow = 0);
                    if (!child.HasExited) child.Kill();
                }
            }
            if (timings.Count > 0 && Environment.GetCommandLineArgs().Contains("--include-taskmgr"))
                passed &= TestTaskInput(mapper, coordinator, timings, intervals);
            ReportTimes("Cursor latency", timings);
            ReportTimes("Fast drag submission interval", intervals);
            return passed ? 0 : 2;
        }
        finally { SetCursorPos(saved.X, saved.Y); }
    }

    private static bool DragWithInput(nint hwnd, MonitorMapper mapper, DragCoordinator coordinator, int index, List<double> timings, List<double> intervals, RECT? original = null)
    {
        bool right = index % 2 == 0;
        int dir = right ? 1 : -1;
        if (!GetWindowRect(hwnd, out var start)) return false;
        int x = start.Left + start.Width / 2, y = start.Top + (right ? 30 : 20);
        int offset = 0;
        if (original != null)
        {
            // WinUI 的标题栏中间可能是搜索框。只在该窗口明确报告 HTCAPTION 的位置开始拖动。
            int limit = start.Width / 2 - (right ? 225 : 150);
            for (int distance = 0; distance < limit; distance += 12)
            {
                if (IsCaption(hwnd, new POINT { X=x+dir*distance, Y=y })) { offset=dir*distance; break; }
            }
            x += offset;
        }
        Console.WriteLine($"[Input] {GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd))}");
        if (!SetCursorPos(x, y))
        {
            Console.WriteLine($"FAIL: SetCursorPos Win32={Marshal.GetLastWin32Error()}");
            return false;
        }
        Thread.Sleep(50);
        if (!GetCursorPos(out var p) || p.X != x || p.Y != y || !IsCaption(hwnd, p) ||
            ((GetAsyncKeyState(VK_LBUTTON) | GetAsyncKeyState(VK_RBUTTON)) & 0x8000) != 0)
        {
            Console.WriteLine($"FAIL: expected {hwnd} at {x},{y}; got {WindowFromPoint(p)} at {p.X},{p.Y}");
            return false;
        }
        double drift = 0;
        int seam = mapper.SeamPixelX;
        int rt = mapper.Right.Bounds.Top;
        int rb = mapper.Right.Bounds.Bottom;
        try
        {
            mouse_event(2, 0, 0, 0, 0);
            Thread.Sleep(60);
            // Windows 在越过拖动阈值后才发送 MOVESIZESTART。先水平起拖，避免把纵向大跳当作抓取点。
            if (!SetCursorPos(x + dir * 10, y)) return false;
            Thread.Sleep(80);
            if (index == 2) y = Math.Max(40, rt / 2);
            if (index == 4) y = Math.Min(mapper.Left.Bounds.Bottom - 60, rb + 55);
            if (index >= 5) y = Math.Max(rt + 150, 900);
            if (index is 2 or 4 or 5 or 6)
            {
                SetCursorPos(x + dir * 8, y);
                Thread.Sleep(50);
            }
            long previous = 0;
            bool fast = index == 1;
            if (fast) coordinator.Invoke(() => coordinator.FrameSubmitted = () =>
            {
                long now = Stopwatch.GetTimestamp();
                if (previous != 0) intervals.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                previous = now;
            });
            for (int pos = x + dir * 10; (seam - pos) * dir > 12; pos += dir * (fast ? 3 : 30))
            {
                if (!SetCursorPos(pos, y)) return false;
                Thread.Sleep(fast ? 2 : 12);
            }
            if (fast) coordinator.Invoke(() => coordinator.FrameSubmitted = null);
            SetCursorPos(seam - dir * 10, y);
            Thread.Sleep(80);
            UnifiedRect baseline = default;
            coordinator.Invoke(() => baseline = coordinator.ActiveDrag?.LastGhostRect ?? default);
            if (baseline.Width == 0) { Console.WriteLine("FAIL: no proxy"); return false; }
            int laps = index >= 5 ? 0 : index == 0 && original == null ? 5 : 1;
            if (index >= 5)
            {
                // 一次采样同时跨过中缝并移动 Y，检测沿用上一帧 Y 的丢步问题。
                int dy = right ? 75 : -50;
                y += dy;
                if (!SetCursorPos(seam + dir * 180, y)) return false;
                Thread.Sleep(80);
                int expected = right ? rt + (int)Math.Round(y / 1.5) : (int)Math.Round((y - rt) * 1.5);
                if (!GetCursorPos(out p) || Math.Abs(p.Y - expected) > 1) return false;
                coordinator.Invoke(() => drift = coordinator.ActiveDrag is { ProxyActive: true } s
                    ? Math.Abs(s.LastGhostRect.Top - baseline.Top - (right ? 50 : -50)) : double.PositiveInfinity);
            }
            for (int lap = 0; lap < laps; lap++)
            {
                int step = lap % 2 == 0 ? dir : -dir;
                for (int k = -9; k <= 10; k++)
                {
                    if (!GetCursorPos(out p)) return false;
                    long timestamp = Stopwatch.GetTimestamp();
                    if (!SetCursorPos(seam + step * k, p.Y)) return false;
                    // 实际窗口可能从盲区起拖，在 seam-1 就已补偿，不能在 seam 再期待一次补偿。
                    bool blind = step > 0 && (y < rt || y >= rb) && lap == 0;
                    if (k == (blind ? -1 : step == 1 ? 0 : 1))
                    {
                        int expectedY = step > 0 ? rt + (int)Math.Round(p.Y / 1.5) : (int)Math.Round((p.Y - rt) * 1.5);
                        while (GetCursorPos(out var after) && Math.Abs(after.Y - expectedY) > 1 && Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds < 80)
                            Thread.Sleep(1);
                        double ms = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                        if (ms >= 80 || !GetCursorPos(out var result) || Math.Abs(result.Y - expectedY) > 1)
                        {
                            GetCursorPos(out var failed);
                            Console.WriteLine($"FAIL: cursor timeout {p.X},{p.Y} -> {expectedY} actual={failed.X},{failed.Y}");
                            return false;
                        }
                        if (!blind) timings.Add(ms);
                    }
                    Thread.Sleep(20);
                    coordinator.Invoke(() =>
                    {
                        if (coordinator.ActiveDrag is not { ProxyActive: true } s) drift = double.PositiveInfinity;
                        else drift = Math.Max(drift, Math.Abs(s.LastGhostRect.Top - baseline.Top));
                    });
                }
            }
            GetCursorPos(out p);
            int targetX = seam + dir * 60 + (int)Math.Round(offset * (right ? 2.0/3 : 1.5));
            if (!SetCursorPos(targetX, p.Y)) return false;
            Thread.Sleep(80);
        }
        finally
        {
            mouse_event(4, 0, 0, 0, 0);
            coordinator.Invoke(() => coordinator.FrameSubmitted = null);
        }
        Thread.Sleep(220);
        GetWindowRect(hwnd, out var end);
        int expectedTop = right ? rt + (int)Math.Round(y / 1.5) - 20 : (int)Math.Round((y - rt) * 1.5) - 30;
        double scale = right ? 2.0/3 : 1;
        bool pass = drift <= 1 && Math.Abs(end.Width - (original?.Width ?? 900)*scale) <= 4 && Math.Abs(end.Height - (original?.Height ?? 600)*scale) <= 4
            && Math.Abs((right ? end.Left : end.Right) - seam) <= 16 && Math.Abs(end.Top - expectedTop) <= 8;
        Console.WriteLine($"[INPUT {index+1}] {start} -> {end} cursor={p.X},{p.Y} drift={drift:F2} {(pass ? "PASS" : "FAIL")}");
        return pass;
    }
}
