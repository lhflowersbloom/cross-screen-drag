using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CrossScreenDrag;

internal sealed class TrayApp : ApplicationContext
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    private readonly DragCoordinator _coordinator;
    private readonly MonitorMapper _mapper;
    private readonly ContextMenuStrip _menu = new();
    private readonly NotifyIcon _tray = new();
    private readonly Icon _on = MakeIcon(Color.FromArgb(32, 201, 183));
    private readonly Icon _off = MakeIcon(Color.DarkGray);
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly ToolStripMenuItem _toggle = new();
    private readonly ToolStripMenuItem _startup = new("登录时启动（普通权限）");
    private Preferences _settings = Preferences.Load();
    private bool _paused;
    private Form? _dialog;

    internal static bool SmokeTest(DragCoordinator coordinator, MonitorMapper mapper)
    {
        using var app = new TrayApp(coordinator,mapper);
        app.Toggle();
        bool paused = app._paused;
        app.Toggle();
        app.Settings();
        Application.DoEvents();
        bool pass = paused && !app._paused && app._tray.Visible && app._dialog?.Visible == true;
        app._dialog?.Close();
        coordinator.Configure(new(),false);
        Console.WriteLine($"[Tray and settings] {(pass ? "PASS" : "FAIL")}");
        return pass;
    }

    public TrayApp(DragCoordinator coordinator, MonitorMapper mapper)
    {
        _coordinator = coordinator;
        _mapper = mapper;
        coordinator.Configure(_settings, false);
        using var user = WindowsIdentity.GetCurrent();
        bool admin = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        _menu.Items.Add(new ToolStripMenuItem("SeamDrag  ·  " + (admin ? "管理员" : "普通权限")) { Enabled = false });
        _menu.Items.Add(_status);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_toggle);
        _toggle.Click += (_, _) => Toggle();
        _menu.Items.Add("屏幕校准和应用排除…", null, (_, _) => Settings());
        _menu.Items.Add("重新检测显示器", null, (_, _) => { coordinator.RefreshScreens(); UpdateStatus(); });
        _menu.Items.Add(_startup);
        _startup.Click += (_, _) => Guard(() => { Preferences.Startup = !Preferences.Startup; _startup.Checked = Preferences.Startup; });
        _menu.Items.Add("打开配置和日志目录", null, (_, _) => Guard(() => Process.Start(new ProcessStartInfo(Preferences.Folder) { UseShellExecute = true })));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出    Ctrl+Alt+Shift+Q", null, (_, _) => ExitThread());
        _menu.Opening += (_, _) => UpdateStatus();
        _tray.ContextMenuStrip = _menu;
        _tray.DoubleClick += (_, _) => Settings();
        UpdateStatus();
        _tray.Visible = true;
        _ = _menu.Handle;
        coordinator.DisplaysChanged += OnDisplaysChanged;
        Console.WriteLine($"托盘已就绪 PID={Environment.ProcessId} admin={admin}");
    }

    private void OnDisplaysChanged()
    {
        if (_menu.IsHandleCreated) _menu.BeginInvoke(() => { if (!_menu.IsDisposed) UpdateStatus(); });
    }

    private void UpdateStatus()
    {
        string state = _paused ? "已暂停" : !_mapper.IsDualMonitor ? "等待左右双屏" : "已启用";
        _tray.Icon = _paused || !_mapper.IsDualMonitor ? _off : _on;
        _tray.Text = $"SeamDrag · {state}";
        _status.Text = _mapper.IsDualMonitor ? $"{state}    {_mapper.Left.Bounds.Width} × {_mapper.Left.Bounds.Height}  /  {_mapper.Right.Bounds.Width} × {_mapper.Right.Bounds.Height}" : state;
        _toggle.Text = _paused ? "恢复跨屏拖动" : "暂停跨屏拖动";
        Guard(() => _startup.Checked = Preferences.Startup);
    }

    private void Toggle()
    {
        _paused = !_paused;
        _coordinator.Configure(_settings, _paused);
        UpdateStatus();
    }

    private static void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SeamDrag", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void Settings()
    {
        if (_dialog != null) { _dialog.Activate(); return; }
        var form = new Form { Text = "SeamDrag · 跨屏拖动设置", Icon = _on, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96), ClientSize = new Size(450, 390) };
        _dialog = form;
        form.FormClosed += (_, _) => _dialog = null;
        void LabelAt(int y, string text) => form.Controls.Add(new Label { Left = 22, Top = y, AutoSize = true, Text = text });
        NumericUpDown Number(int top, int min, int max, double value)
        {
            var field = new NumericUpDown { Left = 310, Top = top, Width = 115, DecimalPlaces = 1, Increment = 0.5m,
                Minimum = min, Maximum = max, Value = (decimal)value };
            form.Controls.Add(field);
            return field;
        }
        LabelAt(19, $"已按当前屏幕尺寸（{_mapper.PhysicalWidthMm}×{_mapper.PhysicalHeightMm} mm，约 {_mapper.DetectedDiagonalInches:F1} 英寸）校准，保存后生效。");
        LabelAt(58, "右屏低于左屏（毫米，高于左屏填负数）");
        var offset = Number(54, -60, 60, _settings.OffsetMm);
        LabelAt(97, "两块屏幕发光区域之间的间距（毫米）");
        var gap = Number(93, 0, 40, _settings.GapMm);
        var transition = new CheckBox { Left = 22, Top = 135, AutoSize = true, Text = "骑缝松手时平滑贴边", Checked = _settings.Animate };
        LabelAt(177, "排除的进程名（每行一个，如 game.exe）");
        var excluded = new TextBox { Left = 22, Top = 205, Width = 403, Height = 108, Multiline = true, AcceptsReturn = true,
            ScrollBars = ScrollBars.Vertical, Lines = _settings.Excluded };
        var reset = new Button { Left = 22, Top = 340, Width = 105, Height = 30, Text = "重置校准" };
        reset.Click += (_, _) => { offset.Value = gap.Value = 0; };
        var save = new Button { Left = 240, Top = 340, Width = 85, Height = 30, Text = "保存" };
        var cancel = new Button { Left = 340, Top = 340, Width = 85, Height = 30, Text = "取消" };
        cancel.Click += (_, _) => form.Close();
        save.Click += (_, _) => Guard(() =>
        {
            var next = new Preferences { OffsetMm = (double)offset.Value, GapMm = (double)gap.Value,
                Animate = transition.Checked, Excluded = Preferences.Normalize(excluded.Lines) };
            next.Save();
            _settings = next;
            _coordinator.Configure(next, _paused);
            form.Close();
        });
        form.CancelButton = cancel;
        form.Controls.AddRange([transition, excluded, reset, save, cancel]);
        form.Show();
    }

    private static Icon MakeIcon(Color accent)
    {
        using var bitmap = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bitmap);
        using var brush = new SolidBrush(accent);
        g.FillRectangle(Brushes.MidnightBlue, 0, 4, 32, 21);
        g.FillRectangle(brush, 1, 5, 14, 19);
        g.FillRectangle(brush, 17, 5, 14, 19);
        g.FillRectangle(Brushes.White, 5, 26, 7, 2);
        g.FillRectangle(Brushes.White, 20, 26, 7, 2);
        g.FillPolygon(Brushes.MidnightBlue, new Point[] { new(5,12),new(20,12),new(20,8),new(27,15),new(20,21),new(20,17),new(5,17) });
        nint handle = bitmap.GetHicon();
        try { using var icon = Icon.FromHandle(handle); return (Icon)icon.Clone(); }
        finally { DestroyIcon(handle); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _coordinator.DisplaysChanged -= OnDisplaysChanged;
            _dialog?.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _on.Dispose();
            _off.Dispose();
        }
        base.Dispose(disposing);
    }
}
