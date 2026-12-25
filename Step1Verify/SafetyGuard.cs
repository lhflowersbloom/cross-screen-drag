using static Step1Verify.NativeMethods;

namespace Step1Verify;

internal sealed class WindowSnapshot
{
    public required nint Hwnd { get; init; }
    public required RECT OriginalRect { get; init; }
    public required nint OriginalExStyle { get; init; }
    public required bool HadLayeredFlag { get; init; }
    public required bool HadLayeredAttrs { get; init; }
    public required uint OriginalColorKey { get; init; }
    public required byte OriginalAlpha { get; init; }
    public required uint OriginalLayeredFlags { get; init; }
    public bool ModifiedCloak { get; set; }
    public bool ModifiedLayered { get; set; }
    public bool ModifiedPosition { get; set; }
}

/// <summary>
/// 最高优先级安全守护：追踪所有被修改过的真实窗口状态。
/// 支持全局热键 Ctrl+Alt+Shift+Q、Ctrl+C、控制台关闭、未捕获异常、进程退出及超时看门狗自动还原。
/// </summary>
internal static class SafetyGuard
{
    private static readonly object LockObj = new();
    private static readonly Dictionary<nint, WindowSnapshot> Snapshots = new();
    private static readonly List<Action> OverlayCleanups = new();
    private static ConsoleCtrlDelegate? _consoleCtrlHandler;

    public static void Initialize()
    {
        _consoleCtrlHandler = ctrlType =>
        {
            RestoreAll("ConsoleCtrlHandler");
            return false;
        };
        SetConsoleCtrlHandler(_consoleCtrlHandler, true);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RestoreAll("Ctrl+C");
            Environment.Exit(0);
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreAll("ProcessExit");
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreAll("UnhandledException");
    }

    public static WindowSnapshot CaptureIfNeeded(nint hwnd)
    {
        lock (LockObj)
        {
            if (Snapshots.TryGetValue(hwnd, out var existing))
                return existing;

            GetWindowRect(hwnd, out var rect);
            nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            bool hadLayered = (exStyle & (nint)WS_EX_LAYERED) != 0;
            uint crKey = 0;
            byte alpha = 255;
            uint flags = 0;
            bool hadAttrs = false;
            if (hadLayered)
            {
                hadAttrs = GetLayeredWindowAttributes(hwnd, out crKey, out alpha, out flags);
            }

            var snap = new WindowSnapshot
            {
                Hwnd = hwnd,
                OriginalRect = rect,
                OriginalExStyle = exStyle,
                HadLayeredFlag = hadLayered,
                HadLayeredAttrs = hadAttrs,
                OriginalColorKey = crKey,
                OriginalAlpha = alpha,
                OriginalLayeredFlags = flags
            };
            Snapshots[hwnd] = snap;
            return snap;
        }
    }

    public static void RegisterOverlayCleanup(Action cleanup)
    {
        lock (LockObj)
        {
            OverlayCleanups.Add(cleanup);
        }
    }

    public static void RestoreWindow(nint hwnd)
    {
        WindowSnapshot? snap;
        lock (LockObj)
        {
            if (!Snapshots.Remove(hwnd, out snap))
                return;
        }
        RestoreSnapshotInternal(snap);
    }

    public static void RestoreAll(string reason)
    {
        List<WindowSnapshot> toRestore;
        List<Action> cleanups;
        lock (LockObj)
        {
            toRestore = Snapshots.Values.ToList();
            Snapshots.Clear();
            cleanups = OverlayCleanups.ToList();
            OverlayCleanups.Clear();
        }

        foreach (var cleanup in cleanups)
        {
            try { cleanup(); } catch { /* ignore */ }
        }

        foreach (var snap in toRestore)
        {
            RestoreSnapshotInternal(snap);
        }

        if (toRestore.Count > 0 || cleanups.Count > 0)
        {
            Console.WriteLine($"[SafetyGuard] 已触发安全还原 ({reason})，恢复窗口数: {toRestore.Count}");
        }
    }

    private static void RestoreSnapshotInternal(WindowSnapshot snap)
    {
        try
        {
            if (!IsWindow(snap.Hwnd))
                return;

            if (snap.ModifiedCloak)
            {
                int uncloak = 0;
                DwmSetWindowAttribute(snap.Hwnd, DWMWA_CLOAK, ref uncloak, sizeof(int));
            }

            if (snap.ModifiedLayered)
            {
                if (snap.HadLayeredFlag)
                {
                    if (snap.HadLayeredAttrs)
                    {
                        SetLayeredWindowAttributes(
                            snap.Hwnd,
                            snap.OriginalColorKey,
                            snap.OriginalAlpha,
                            snap.OriginalLayeredFlags);
                    }
                }
                else
                {
                    SetLayeredWindowAttributes(snap.Hwnd, 0, 255, LWA_ALPHA);
                    SetWindowLongPtr(snap.Hwnd, GWL_EXSTYLE, snap.OriginalExStyle);
                }
            }

            if (snap.ModifiedPosition)
            {
                SetWindowPos(
                    snap.Hwnd,
                    0,
                    snap.OriginalRect.Left,
                    snap.OriginalRect.Top,
                    0,
                    0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }

            SetWindowPos(
                snap.Hwnd,
                0,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            RedrawWindow(
                snap.Hwnd,
                0,
                0,
                RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW);
        }
        catch
        {
            // Never throw during safety recovery
        }
    }
}
