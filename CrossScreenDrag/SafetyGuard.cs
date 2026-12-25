using static CrossScreenDrag.NativeMethods;

namespace CrossScreenDrag;

internal sealed class WindowSnapshot
{
    public required nint Hwnd { get; init; }
    public required uint ProcessId { get; init; }
    public required RECT InitialRawRect { get; init; }
    public required nint OriginalExStyle { get; init; }
    public required bool HadLayeredFlag { get; init; }
    public required bool HadLayeredAttrs { get; init; }
    public required uint OriginalColorKey { get; init; }
    public required byte OriginalAlpha { get; init; }
    public required uint OriginalLayeredFlags { get; init; }
    public bool ModifiedLayered { get; set; }
}

/// <summary>
/// 最高优先级安全恢复守护：无论正常松手、Esc取消、Ctrl+Alt+Shift+Q紧急退出、Ctrl+C还是进程崩溃，
/// 确保所有被临时设为 Alpha=1 的真实窗口 100% 恢复原样式与不透明度。
/// </summary>
internal static class SafetyGuard
{
    private static readonly object LockObj = new();
    private static readonly Dictionary<nint, WindowSnapshot> Snapshots = new();
    private static readonly List<Action> EmergencyCleanups = new();
    private static ConsoleCtrlDelegate? _consoleCtrlHandler;

    public static void Initialize()
    {
        _consoleCtrlHandler = _ =>
        {
            RestoreAll("ConsoleCtrlHandler", revertPosition: false);
            return false;
        };
        SetConsoleCtrlHandler(_consoleCtrlHandler, true);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RestoreAll("Ctrl+C", revertPosition: false);
            Environment.Exit(0);
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreAll("ProcessExit", revertPosition: false);
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreAll("UnhandledException", revertPosition: false);
    }

    public static void RegisterCleanup(Action cleanup)
    {
        lock (LockObj)
        {
            EmergencyCleanups.Add(cleanup);
        }
    }

    /// <summary>
    /// 将真实窗口安全切换为 Alpha=1（肉眼完全隐身，同时保持鼠标拖动循环与 DWM 实时缩略图 100% 正常）。
    /// 若目标窗口是已占用 UpdateLayeredWindow 的异形窗口或更高权限(管理员)窗口，返回 false 并放弃接管，绝不损坏窗口。
    /// </summary>
    public static bool TryHideWindowForProxy(nint hwnd, out string? failReason)
    {
        failReason = null;
        if (!IsWindow(hwnd))
        {
            failReason = "无效窗口句柄";
            return false;
        }

        WindowSnapshot snap;
        lock (LockObj)
        {
            if (Snapshots.TryGetValue(hwnd, out var existing))
            {
                snap = existing;
            }
            else
            {
                GetWindowRect(hwnd, out RECT rawRect);
                nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
                bool hadLayered = (exStyle & (nint)WS_EX_LAYERED) != 0;
                uint crKey = 0;
                byte alpha = 255;
                uint flags = 0;
                bool hadAttrs = false;

                if (hadLayered)
                {
                    hadAttrs = GetLayeredWindowAttributes(hwnd, out crKey, out alpha, out flags);
                    if (!hadAttrs)
                    {
                        // 已设置 WS_EX_LAYERED 但 GetLayeredWindowAttributes 失败，说明该窗口使用 UpdateLayeredWindow 自绘异形位图
                        failReason = "目标窗口使用 UpdateLayeredWindow 自绘分层位图";
                        return false;
                    }
                }

                GetWindowThreadProcessId(hwnd, out uint pid);
                snap = new WindowSnapshot
                {
                    Hwnd = hwnd,
                    ProcessId = pid,
                    InitialRawRect = rawRect,
                    OriginalExStyle = exStyle,
                    HadLayeredFlag = hadLayered,
                    HadLayeredAttrs = hadAttrs,
                    OriginalColorKey = crKey,
                    OriginalAlpha = alpha,
                    OriginalLayeredFlags = flags
                };
                Snapshots[hwnd] = snap;
            }
        }

        if (!snap.HadLayeredFlag)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, snap.OriginalExStyle | (nint)WS_EX_LAYERED);
            nint newEx = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            if ((newEx & (nint)WS_EX_LAYERED) == 0)
            {
                lock (LockObj) { Snapshots.Remove(hwnd); }
                failReason = "无权限修改目标窗口样式 (目标可能以管理员身份运行)";
                return false;
            }
        }

        snap.ModifiedLayered = true;
        if (!SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA))
        {
            RestoreWindow(hwnd, revertPosition: false);
            failReason = "SetLayeredWindowAttributes 调用被拒绝 (UIPI 权限隔离)";
            return false;
        }

        return true;
    }

    public static void RestoreWindow(nint hwnd, bool revertPosition)
    {
        WindowSnapshot? snap;
        lock (LockObj)
        {
            if (!Snapshots.Remove(hwnd, out snap))
                return;
        }
        RestoreSnapshotInternal(snap, revertPosition);
    }

    public static void RestoreAll(string reason, bool revertPosition)
    {
        List<WindowSnapshot> toRestore;
        List<Action> cleanups;
        lock (LockObj)
        {
            toRestore = Snapshots.Values.ToList();
            Snapshots.Clear();
            cleanups = EmergencyCleanups.ToList();
        }

        foreach (var snap in toRestore)
        {
            RestoreSnapshotInternal(snap, revertPosition);
        }
        foreach (var cleanup in cleanups)
        {
            try { cleanup(); } catch { /* ignore */ }
        }

        if (toRestore.Count > 0)
        {
            Console.WriteLine($"[SafetyGuard] 已执行安全还原 ({reason})，恢复窗口数: {toRestore.Count}");
        }
    }

    private static void RestoreSnapshotInternal(WindowSnapshot snap, bool revertPosition)
    {
        try
        {
            if (!IsWindow(snap.Hwnd))
                return;

            GetWindowThreadProcessId(snap.Hwnd, out uint pid);
            if (pid != snap.ProcessId) return;

            if (revertPosition)
            {
                SetWindowPos(
                    snap.Hwnd,
                    0,
                    snap.InitialRawRect.Left,
                    snap.InitialRawRect.Top,
                    snap.InitialRawRect.Width,
                    snap.InitialRawRect.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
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
                    var current = GetWindowLongPtr(snap.Hwnd, GWL_EXSTYLE);
                    SetWindowLongPtr(snap.Hwnd, GWL_EXSTYLE, current & ~(nint)WS_EX_LAYERED);
                }
            }

            RedrawWindow(
                snap.Hwnd,
                0,
                0,
                RDW_INVALIDATE | RDW_FRAME | RDW_ALLCHILDREN);
        }
        catch
        {
            // Never throw during recovery
        }
    }
}
