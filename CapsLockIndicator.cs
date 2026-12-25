using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class CapsLockIndicator
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "CapsLockIndicator";
    private const string SettingsKey = @"Software\CapsLockIndicator";
    private const string TraySetting = "ShowInTray";

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [STAThread]
    private static void Main()
    {
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\CapsLockIndicator.Tray", out firstInstance))
        {
            if (!firstInstance)
                return;

            SetProcessDPIAware();
            Application.EnableVisualStyles();
            using (var context = new ApplicationContext())
            using (var menu = new ContextMenuStrip())
            using (var tray = new NotifyIcon())
            using (var taskbar = new TaskbarIndicator())
            using (var battery = new TaskbarIndicator(true))
            using (var timer = new System.Windows.Forms.Timer { Interval = 200 })
            {
                var status = new ToolStripMenuItem { Enabled = false };
                var startup = new ToolStripMenuItem("开机自启动");
                var showTaskbar = new ToolStripMenuItem("显示可拖动的任务栏指示");
                var showTray = new ToolStripMenuItem("显示托盘图标");
                var screenProtection = new ToolStripMenuItem("防烧屏模式");
                var showBattery = new ToolStripMenuItem("显示 BatteryHub 电量");
                bool preferTray = ReadSetting(TraySetting, 0) != 0;
                Action updateTray = () => tray.Visible = preferTray || !taskbar.DisplayOnTaskbar;
                menu.Opening += (sender, args) =>
                {
                    startup.Checked = IsStartupEnabled();
                    showTaskbar.Checked = taskbar.DisplayOnTaskbar;
                    showTray.Checked = tray.Visible;
                    showTray.Enabled = taskbar.DisplayOnTaskbar;
                    screenProtection.Checked = taskbar.ScreenProtectionEnabled;
                    showBattery.Checked = battery.DisplayOnTaskbar;
                };
                screenProtection.Click += (sender, args) =>
                {
                    taskbar.ToggleScreenProtection();
                    battery.ToggleScreenProtection();
                };
                showBattery.Click += (sender, args) => battery.ToggleDisplay();
                showTaskbar.Click += (sender, args) =>
                {
                    taskbar.ToggleDisplay();
                    updateTray();
                };
                showTray.Click += (sender, args) =>
                {
                    bool show = !preferTray;
                    SaveSetting(TraySetting, show ? 1 : 0);
                    preferTray = show;
                    updateTray();
                };
                startup.Click += (sender, args) =>
                {
                    try
                    {
                        bool enabled = !IsStartupEnabled();
                        SetStartupEnabled(enabled);
                        startup.Checked = enabled;
                    }
                    catch (Exception error)
                    {
                        MessageBox.Show("无法修改开机自启动设置。\n" + error.Message,
                            "Caps Lock 指示器", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };
                menu.Items.Add(status);
                menu.Items.Add(showTaskbar);
                menu.Items.Add(showTray);
                menu.Items.Add(showBattery);
                menu.Items.Add(screenProtection);
                menu.Items.Add(startup);
                menu.Items.Add("退出", null, (sender, args) => context.ExitThread());
                tray.ContextMenuStrip = menu;
                taskbar.ContextMenuStrip = menu;
                battery.ContextMenuStrip = menu;
                using (var batteryTooltip = new ToolTip())
                {

                    bool? previousState = null;
                    Color ink = Color.Empty;
                    DateTime nextThemeCheck = DateTime.MinValue;
                    Icon trayIcon = null;
                    DateTime nextBatteryRead = DateTime.MinValue;
                    Task<BatteryReading> batteryRead = null;
                    BatteryReading batteryReading = BatteryReading.Unavailable;
                    Action refresh = () =>
                    {
                        bool enabled = Control.IsKeyLocked(Keys.CapsLock);
                        DateTime now = DateTime.UtcNow;
                        Color currentInk = ink;
                        if (now >= nextThemeCheck)
                        {
                            currentInk = GetTaskbarInk();
                            nextThemeCheck = now.AddSeconds(1);
                        }
                        if (enabled != previousState || currentInk != ink)
                        {
                            previousState = enabled;
                            ink = currentInk;
                            string label = enabled ? "大写锁定已开启" : "大写锁定已关闭";
                            Icon oldIcon = trayIcon;
                            trayIcon = MakeIcon(enabled, ink);
                            tray.Icon = trayIcon;
                            if (oldIcon != null)
                                oldIcon.Dispose();
                            tray.Text = label;
                            status.Text = label;
                            taskbar.SetIndicator(enabled, ink, label);
                        }
                        taskbar.UpdatePlacement();
                        if (battery.DisplayOnTaskbar && TaskbarIndicator.IsWinRustTaskbarActive() && batteryRead == null && now >= nextBatteryRead)
                            batteryRead = Task.Run((Func<BatteryReading>)ReadBatteryHub);
                        if (batteryRead != null && batteryRead.IsCompleted)
                        {
                            batteryReading = batteryRead.Result;
                            batteryTooltip.SetToolTip(battery, batteryReading.Description);
                            nextBatteryRead = now.AddMinutes(1);
                            batteryRead = null;
                        }
                        battery.SetBatteryReading(batteryReading, ink);
                        battery.UpdatePlacement();
                    };

                    try
                    {
                        refresh();
                        updateTray();
                        timer.Tick += (sender, args) => refresh();
                        timer.Start();
                        Application.Run(context);
                    }
                    finally
                    {
                        tray.Visible = false;
                        tray.Icon = null;
                        if (trayIcon != null)
                            trayIcon.Dispose();
                    }
                }
            }
        }
    }

    private sealed class BatteryDevice
    {
        public string name { get; set; }
        public int percent { get; set; }
        public bool connected { get; set; }
        public bool charging { get; set; }
    }

    internal sealed class BatteryReading
    {
        public static readonly BatteryReading Unavailable = new BatteryReading
        {
            Label = "--%", Description = "BatteryHub 暂无设备电量"
        };
        public string Label;
        public string Description;
    }

    private static BatteryReading ReadBatteryHub()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "BatteryHub", "BatteryHub.exe");
            if (!File.Exists(path))
                return BatteryReading.Unavailable;

            var start = new ProcessStartInfo(path, "--json")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(start))
            {
                if (process == null)
                    return BatteryReading.Unavailable;
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(8000))
                {
                    process.Kill();
                    return BatteryReading.Unavailable;
                }
                var devices = new JavaScriptSerializer().Deserialize<BatteryDevice[]>(output.GetAwaiter().GetResult());
                if (devices == null || process.ExitCode != 0)
                    return BatteryReading.Unavailable;
                var available = devices.Where(device => device.connected && device.percent >= 0 && device.percent <= 100).ToArray();
                if (available.Length == 0)
                    return BatteryReading.Unavailable;
                return new BatteryReading
                {
                    Label = string.Join(" · ", available.Select(device => device.percent + "%")),
                    Description = string.Join(Environment.NewLine, available.Select(device =>
                        device.name + "  " + device.percent + "%" + (device.charging ? " · 充电中" : "")))
                };
            }
        }
        catch (Exception)
        {
            return BatteryReading.Unavailable;
        }
    }

    internal static int ReadSetting(string name, int fallback)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
        {
            object value = key == null ? null : key.GetValue(name);
            return value is int ? (int)value : fallback;
        }
    }

    internal static void SaveSetting(string name, int value)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
            key.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static bool IsStartupEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(StartupKey))
            return key != null && key.GetValue(StartupName) != null;
    }

    private static void SetStartupEnabled(bool enabled)
    {
        if (enabled)
        {
            string command = "\"" + typeof(CapsLockIndicator).Assembly.Location + "\"";
            using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
                key.SetValue(StartupName, command, RegistryValueKind.String);
        }
        else
        {
            using (var key = Registry.CurrentUser.OpenSubKey(StartupKey, true))
                if (key != null)
                    key.DeleteValue(StartupName, false);
        }
    }

    private static Color GetTaskbarInk()
    {
        object theme = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0);
        return object.Equals(theme, 1) ? Color.FromArgb(29, 38, 51) : Color.FromArgb(245, 247, 250);
    }

    private static Icon MakeIcon(bool enabled, Color ink)
    {
        const int size = 32;
        using (var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            DrawLetter(bitmap, enabled, ink);
            IntPtr handle = bitmap.GetHicon();
            try
            {
                using (var borrowedIcon = Icon.FromHandle(handle))
                    return (Icon)borrowedIcon.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
    }

    internal static void DrawLetter(Bitmap bitmap, bool enabled, Color ink, Color? outline = null)
    {
        DrawText(bitmap, enabled ? "A" : "a", ink, outline, 0.9f);
    }

    internal static void DrawText(Bitmap bitmap, string text, Color ink, Color? outline, float emSize)
    {
        using (var graphics = Graphics.FromImage(bitmap))
        using (var letter = new GraphicsPath())
        using (var brush = new SolidBrush(ink))
        using (var center = new Matrix())
        using (var font = SystemFonts.MessageBoxFont)
        using (var family = font.FontFamily)
        using (var format = StringFormat.GenericTypographic)
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            letter.AddString(text, family, (int)FontStyle.Bold,
                bitmap.Height * emSize, PointF.Empty, format);
            RectangleF bounds = letter.GetBounds();
            if (bounds.Width > bitmap.Width * 0.90f)
            {
                float scale = bitmap.Width * 0.90f / bounds.Width;
                center.Scale(scale, scale);
                letter.Transform(center);
                center.Reset();
                bounds = letter.GetBounds();
            }
            center.Translate((bitmap.Width - bounds.Width) / 2 - bounds.Left,
                (bitmap.Height - bounds.Height) / 2 - bounds.Top);
            letter.Transform(center);
            if (outline.HasValue)
            {
                using (var pen = new Pen(outline.Value, Math.Max(1.6f, bitmap.Height * 0.065f)))
                {
                    pen.LineJoin = LineJoin.Round;
                    graphics.DrawPath(pen, letter);
                }
            }
            graphics.FillPath(brush, letter);
        }
    }
}

internal sealed class TaskbarIndicator : Form
{
    private const int PositionUnits = 10000;
    private const string ScreenProtectionSetting = "ScreenProtection";
    private const int ShiftIntervalMilliseconds = 60000;
    private const int PositionCheckIntervalMilliseconds = 1000;
    private const int OutlineStepMilliseconds = 400;
    private const int StepsPerOutlineColor = 6;
    private const uint KeepBoundsAndOwnerWithoutActivation = 0x0213;
    private static readonly Color[] OutlineColors =
    {
        Color.FromArgb(66, 135, 255), Color.FromArgb(151, 91, 245),
        Color.FromArgb(35, 174, 221), Color.FromArgb(31, 185, 132)
    };
    private static readonly Point[] ShiftPattern =
    {
        Point.Empty, new Point(-1, -1), new Point(1, 0), new Point(-1, 1),
        new Point(0, -1), new Point(1, 1), new Point(-1, 0),
        new Point(1, -1), new Point(0, 1)
    };
    private readonly Stopwatch shiftClock = Stopwatch.StartNew();
    private readonly Stopwatch positionCheckClock = Stopwatch.StartNew();
    private readonly bool showsBattery;
    private readonly string positionSetting;
    private readonly string displaySetting;
    private string batteryLabel = "--%";
    private int position;
    private int dragOffset;
    private bool dragging;
    private bool moved;
    private bool horizontal;
    private Rectangle taskbarBounds;
    private bool capsLock;
    private Color ink = Color.Black;
    private Size renderedSize;
    private int renderedOutlineStep = -1;
    private Point requestedShift;
    private Point appliedShift;
    private bool displacedByShell;
    private readonly StringBuilder foregroundClass = new StringBuilder(64);
    private IntPtr foregroundHook;
    private WinEventCallback foregroundCallback;

    private delegate void WinEventCallback(IntPtr hook, uint eventType, IntPtr window,
        int objectId, int childId, uint threadId, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
        WinEventCallback callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int valueSize);


    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder title, int capacity);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr targetDc, IntPtr position,
        ref Size size, IntPtr sourceDc, ref Point origin, uint colorKey, ref BlendFunction blend, uint flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr device);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr device, ref BitmapInfoHeader info,
        uint usage, out IntPtr pixels, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr device, IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr device);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ImportantColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte Operation, Flags, Opacity, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;

        public Rectangle Bounds
        {
            get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
        }
    }

    public TaskbarIndicator(bool battery = false)
    {
        showsBattery = battery;
        displaySetting = battery ? "ShowBatteryHub" : "ShowOnTaskbar";
        positionSetting = battery ? "BatteryHubPosition" : "Position";
        DisplayOnTaskbar = CapsLockIndicator.ReadSetting(displaySetting, 1) != 0;
        ScreenProtectionEnabled = CapsLockIndicator.ReadSetting(ScreenProtectionSetting, 0) != 0;
        position = Math.Max(0, Math.Min(PositionUnits,
            CapsLockIndicator.ReadSetting(positionSetting, battery ? 8350 : 7300)));

        Text = battery ? "BatteryHub 任务栏电量" : "Caps Lock 任务栏指示器";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        Cursor = Cursors.SizeWE;
    }

    public bool DisplayOnTaskbar { get; private set; }
    public bool ScreenProtectionEnabled { get; private set; }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            const int noActivate = 0x08000000;
            const int toolWindow = 0x00000080;
            const int layered = 0x00080000;
            parameters.ExStyle |= noActivate | toolWindow | layered;
            return parameters;
        }
    }

    protected override void OnHandleDestroyed(EventArgs args)
    {
        if (foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(foregroundHook);
            foregroundHook = IntPtr.Zero;
        }
        foregroundCallback = null;
        renderedSize = Size.Empty;
        base.OnHandleDestroyed(args);
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        const uint foregroundEvent = 3;
        foregroundCallback = OnForegroundChanged;
        foregroundHook = SetWinEventHook(foregroundEvent, foregroundEvent, IntPtr.Zero,
            foregroundCallback, 0, 0, 0);
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window,
        int objectId, int childId, uint threadId, uint eventTime)
    {
        if (Visible && IsHandleCreated && window != IntPtr.Zero)
            UpdatePlacement();
    }

    public void ToggleDisplay()
    {
        DisplayOnTaskbar = !DisplayOnTaskbar;
        CapsLockIndicator.SaveSetting(displaySetting, DisplayOnTaskbar ? 1 : 0);
        UpdatePlacement();
    }

    public void ToggleScreenProtection()
    {
        bool enabled = !ScreenProtectionEnabled;
        CapsLockIndicator.SaveSetting(ScreenProtectionSetting, enabled ? 1 : 0);
        ScreenProtectionEnabled = enabled;
        shiftClock.Restart();
        renderedSize = Size.Empty;
        UpdatePlacement();
    }

    public void SetIndicator(bool enabled, Color color, string description)
    {
        capsLock = enabled;
        ink = color;
        AccessibleName = description;
        renderedSize = Size.Empty;
    }

    public void SetBatteryReading(CapsLockIndicator.BatteryReading reading, Color color)
    {
        AccessibleName = reading.Description;
        if (batteryLabel != reading.Label || ink != color)
        {
            batteryLabel = reading.Label;
            ink = color;
            renderedSize = Size.Empty;
        }
    }

    internal static bool IsWinRustTaskbarActive()
    {
        IntPtr bar = FindWindow("topbar", null);
        return bar != IntPtr.Zero && IsWindowVisible(bar);
    }

    private static IntPtr FindVisibleTaskbar()
    {
        // WinRust exposes a hidden Shell_TrayWnd for compatibility and draws its bar in topbar.
        IntPtr winRust = FindWindow("topbar", null);
        return winRust != IntPtr.Zero && IsWindowVisible(winRust)
            ? winRust : FindWindow("Shell_TrayWnd", null);
    }

    public void UpdatePlacement()
    {
        IntPtr shell = FindVisibleTaskbar();
        NativeRect shellRect;
        if (!DisplayOnTaskbar || (showsBattery && !IsWinRustTaskbarActive()) ||
            shell == IntPtr.Zero || !IsWindowVisible(shell) ||
            !GetWindowRect(shell, out shellRect))
        {
            Hide();
            return;
        }

        Rectangle screen = Screen.FromHandle(shell).Bounds;
        Rectangle available = Rectangle.Intersect(shellRect.Bounds, screen);
        IntPtr foreground = GetForegroundWindow();
        NativeRect foregroundRect;
        uint shellProcess, foregroundProcess;
        GetWindowThreadProcessId(shell, out shellProcess);
        GetWindowThreadProcessId(foreground, out foregroundProcess);
        bool fullScreen = foregroundProcess != shellProcess && foreground != GetShellWindow() &&
            GetWindowRect(foreground, out foregroundRect) && foregroundRect.Bounds == screen;
        if (Math.Min(available.Width, available.Height) < 16 || fullScreen)
        {
            Hide();
            return;
        }

        taskbarBounds = available;
        horizontal = available.Width >= available.Height;
        int thickness = horizontal ? available.Height : available.Width;
        int size = Math.Min(thickness - 4, (int)Math.Round(thickness * 0.65));
        int width = showsBattery && horizontal
            ? Math.Min(available.Width, Math.Max(size, size * batteryLabel.Length / 3)) : size;
        int travel = horizontal ? available.Width - width : available.Height - size;
        int offset = (int)Math.Round(travel * ((double)position / PositionUnits));
        var bounds = horizontal
            ? new Rectangle(available.Left + offset, available.Top + (thickness - size) / 2, width, size)
            : new Rectangle(available.Left + (thickness - size) / 2, available.Top + offset, size, size);
        bounds = ApplyPixelShift(bounds, available, shiftClock.ElapsedMilliseconds);
        Rectangle quickSettingsBounds;
        bool quickSettingsOpen = TryGetQuickSettingsBounds(foreground, screen, out quickSettingsBounds);
        bool alreadyDisplaced = displacedByShell;
        if (displacedByShell && !quickSettingsOpen && IsHandleCreated)
        {
            AttachToTaskbar(shell);
            displacedByShell = !IsAboveTaskbar(shell, Handle);
        }

        displacedByShell |= quickSettingsOpen;
        Rectangle placedBounds = displacedByShell
            ? MoveClearOfQuickSettings(bounds, available, screen, quickSettingsBounds) : bounds;
        if (Bounds != placedBounds)
            Bounds = placedBounds;
        int outlineStep = showsBattery ? 0 : (int)(shiftClock.ElapsedMilliseconds / OutlineStepMilliseconds %
            (OutlineColors.Length * StepsPerOutlineColor));
        if ((renderedSize != bounds.Size || renderedOutlineStep != outlineStep) &&
            RenderLetter(bounds.Size, GetOutlineColor(outlineStep, ScreenProtectionEnabled)))
        {
            renderedSize = bounds.Size;
            renderedOutlineStep = outlineStep;
        }
        if (renderedSize.IsEmpty)
            return;
        if (!Visible)
            Show();
        if (!displacedByShell)
        {
            AttachToTaskbar(shell);
            if (!IsAboveTaskbar(shell, Handle))
            {
                displacedByShell = true;
                placedBounds = MoveClearOfQuickSettings(bounds, available, screen, Rectangle.Empty);
                Bounds = placedBounds;
            }
        }

        if (displacedByShell && !alreadyDisplaced)
        {
            SetNativeOwner(Handle, IntPtr.Zero);
            RaiseIndicator();
        }

        if (!dragging && (ContextMenuStrip == null || !ContextMenuStrip.Visible) &&
            positionCheckClock.ElapsedMilliseconds >= PositionCheckIntervalMilliseconds)
        {
            positionCheckClock.Restart();
            CheckVisiblePosition(placedBounds);
        }
    }

    private void CheckVisiblePosition(Rectangle expected)
    {
        NativeRect actual;
        if (GetWindowRect(Handle, out actual) && actual.Bounds != expected)
            Bounds = expected;

        // Sample inside the glyph, since its transparent background passes clicks through.
        for (int y = 1; y <= 5; y++)
        for (int x = 1; x <= 5; x++)
        {
            var point = new Point(expected.Left + expected.Width * x / 6,
                expected.Top + expected.Height * y / 6);
            if (WindowFromPoint(point) == Handle)
                return;
        }
        RaiseIndicator();
    }

    private void RaiseIndicator()
    {
        SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, KeepBoundsAndOwnerWithoutActivation);
    }

    private bool TryGetQuickSettingsBounds(IntPtr foreground, Rectangle screen, out Rectangle bounds)
    {
        const string windowClass = "ControlCenterWindow";
        foregroundClass.Clear();
        GetClassName(foreground, foregroundClass, foregroundClass.Capacity);
        IntPtr panel = foregroundClass.ToString() == windowClass ? foreground : FindWindow(windowClass, null);
        NativeRect rect;
        int cloaked;
        const uint cloakedAttribute = 14;
        if (panel != IntPtr.Zero && IsWindowVisible(panel) && GetWindowRect(panel, out rect) &&
            rect.Bounds.IntersectsWith(screen) && rect.Bounds.Width > 16 && rect.Bounds.Height > 16 &&
            (DwmGetWindowAttribute(panel, cloakedAttribute, out cloaked, sizeof(int)) != 0 || cloaked == 0))
        {
            bounds = rect.Bounds;
            return true;
        }

        bounds = Rectangle.Empty;
        return false;
    }

    private Rectangle MoveClearOfQuickSettings(Rectangle original, Rectangle taskbar,
        Rectangle screen, Rectangle panel)
    {
        int gap = Math.Max(8, original.Width / 3);
        Rectangle clear = original;
        if (horizontal)
            clear.Y = taskbar.Top > screen.Top ? taskbar.Top - clear.Height - gap : taskbar.Bottom + gap;
        else
            clear.X = taskbar.Left > screen.Left ? taskbar.Left - clear.Width - gap : taskbar.Right + gap;

        if (clear.IntersectsWith(panel))
        {
            int left = panel.Left - clear.Width - gap;
            int right = panel.Right + gap;
            bool canFitRight = right + clear.Width <= screen.Right;
            clear.X = canFitRight && (left < screen.Left || Math.Abs(right - clear.X) < Math.Abs(left - clear.X))
                ? right : left;
        }

        clear.X = Math.Max(screen.Left, Math.Min(clear.X, screen.Right - clear.Width));
        clear.Y = Math.Max(screen.Top, Math.Min(clear.Y, screen.Bottom - clear.Height));
        appliedShift.Offset(clear.X - original.X, clear.Y - original.Y);
        return clear;
    }

    private void AttachToTaskbar(IntPtr shell)
    {
        const uint ownerWindow = 4;
        const uint previousWindow = 3;
        IntPtr indicatorWindow = Handle;
        // WinForms may replace its internal owner on show or activation.
        if (GetWindow(indicatorWindow, ownerWindow) != shell)
            SetNativeOwner(indicatorWindow, shell);

        if (ContextMenuStrip != null && ContextMenuStrip.Visible)
            return;

        if (IsAboveTaskbar(shell, indicatorWindow))
            return;

        IntPtr aboveShell = GetWindow(shell, previousWindow);
        if (aboveShell != IntPtr.Zero)
            SetWindowPos(indicatorWindow, aboveShell, 0, 0, 0, 0, KeepBoundsAndOwnerWithoutActivation);

        // Quick Settings can occupy a separate window band where relative placement has no effect.
        if (!IsAboveTaskbar(shell, indicatorWindow))
            RaiseIndicator();
    }

    private static void SetNativeOwner(IntPtr window, IntPtr owner)
    {
        const int ownerIndex = -8;
        if (IntPtr.Size == 8)
            SetWindowLongPtr(window, ownerIndex, owner);
        else
            SetWindowLong(window, ownerIndex, owner.ToInt32());
    }

    private static bool IsAboveTaskbar(IntPtr shell, IntPtr indicator)
    {
        const uint nextWindow = 2;
        for (IntPtr window = GetWindow(indicator, nextWindow); window != IntPtr.Zero;
            window = GetWindow(window, nextWindow))
        {
            if (window == shell)
                return true;
        }
        return false;
    }

    private Rectangle ApplyPixelShift(Rectangle anchor, Rectangle available, long elapsedMilliseconds)
    {
        if (!ScreenProtectionEnabled)
            requestedShift = Point.Empty;
        else if (!dragging && (ContextMenuStrip == null || !ContextMenuStrip.Visible))
        {
            int index = (int)(elapsedMilliseconds / ShiftIntervalMilliseconds % ShiftPattern.Length);
            int distance = Math.Max(2, (int)Math.Round(anchor.Width * 0.1));
            Point step = ShiftPattern[index];
            requestedShift = new Point(step.X * distance, step.Y * distance);
        }

        int x = Math.Max(available.Left, Math.Min(anchor.X + requestedShift.X, available.Right - anchor.Width));
        int y = Math.Max(available.Top, Math.Min(anchor.Y + requestedShift.Y, available.Bottom - anchor.Height));
        appliedShift = new Point(x - anchor.X, y - anchor.Y);
        return new Rectangle(x, y, anchor.Width, anchor.Height);
    }

    private static Color GetOutlineColor(int step, bool dimmed)
    {
        int index = step / StepsPerOutlineColor;
        Color current = OutlineColors[index];
        Color next = OutlineColors[(index + 1) % OutlineColors.Length];
        double fraction = (step % StepsPerOutlineColor) / (double)StepsPerOutlineColor;
        return Color.FromArgb(dimmed ? 208 : 255,
            (int)Math.Round(current.R + (next.R - current.R) * fraction),
            (int)Math.Round(current.G + (next.G - current.G) * fraction),
            (int)Math.Round(current.B + (next.B - current.B) * fraction));
    }

    private bool RenderLetter(Size size, Color outline)
    {
        const uint usePerPixelAlpha = 2;
        var info = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
            Width = size.Width,
            Height = -size.Height,
            Planes = 1,
            BitsPerPixel = 32
        };
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
            return false;

        IntPtr pixels;
        IntPtr dib = CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
        try
        {
            if (dib == IntPtr.Zero)
                return false;

            using (var bitmap = new Bitmap(size.Width, size.Height, size.Width * 4,
                PixelFormat.Format32bppPArgb, pixels))
            {
                Color color = ScreenProtectionEnabled ? Color.FromArgb(208, ink) : ink;
                if (showsBattery)
                    CapsLockIndicator.DrawText(bitmap, batteryLabel, color, null, 0.47f);
                else
                    CapsLockIndicator.DrawLetter(bitmap, capsLock, color, outline);
            }

            IntPtr previous = SelectObject(dc, dib);
            try
            {
                var origin = Point.Empty;
                var blend = new BlendFunction { Opacity = 255, AlphaFormat = 1 };
                return UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc,
                    ref origin, 0, ref blend, usePerPixelAlpha);
            }
            finally
            {
                SelectObject(dc, previous);
            }
        }
        finally
        {
            if (dib != IntPtr.Zero)
                DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    protected override void OnMouseDown(MouseEventArgs args)
    {
        base.OnMouseDown(args);
        if (args.Button != MouseButtons.Left)
            return;

        dragOffset = horizontal ? args.X + appliedShift.X : args.Y + appliedShift.Y;
        dragging = true;
        moved = false;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        if (!dragging)
            return;

        MoveIndicator(MousePosition);
    }

    private void MoveIndicator(Point pointer)
    {
        int offset = horizontal ? pointer.X - taskbarBounds.Left : pointer.Y - taskbarBounds.Top;
        int travel = horizontal ? taskbarBounds.Width - Width : taskbarBounds.Height - Height;
        if (travel <= 0)
            return;

        int newPosition = (int)Math.Round((offset - dragOffset) * ((double)PositionUnits / travel));
        newPosition = Math.Max(0, Math.Min(PositionUnits, newPosition));
        if (newPosition != position)
        {
            position = newPosition;
            moved = true;
            UpdatePlacement();
        }
    }

    protected override void OnMouseUp(MouseEventArgs args)
    {
        base.OnMouseUp(args);
        if (args.Button == MouseButtons.Left && dragging)
            Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs args)
    {
        base.OnMouseCaptureChanged(args);
        if (dragging && !Capture)
        {
            dragging = false;
            if (moved)
                CapsLockIndicator.SaveSetting(positionSetting, position);
        }
    }
}
