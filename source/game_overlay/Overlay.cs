using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using FormsTimer = System.Windows.Forms.Timer;

namespace GameOverlay
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 3 && args[0] == "--verify")
                return Verify(args[1], Int32.Parse(args[2], CultureInfo.InvariantCulture));

            bool first;
            using (var mutex = new Mutex(true, @"Local\GamePerformanceOverlay", out first))
            {
                if (!first) return 0;
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var overlay = new OverlayContext()) Application.Run(overlay);
            }
            return 0;
        }

        static int Verify(string path, int testPid)
        {
            using (var log = File.CreateText(path))
            using (var sensors = new Sensors())
            using (var capture = new FrameCapture(testPid))
            using (var desktop = new DesktopFrameCapture())
            {
                sensors.Sample();
                capture.Track(testPid);
                Thread.Sleep(testPid > 0 ? 7000 : 2500);
                var m = sensors.Sample();
                var f = capture.Snapshot();
                var d = testPid > 0 ? desktop.Snapshot() : WaitForDesktopSamples(desktop);
                log.WriteLine("CPU={0:F0}% CPU_GHz={1:F2} RAM={2}/{3}", m.Cpu, m.ClockGhz, m.RamUsed, m.RamTotal);
                log.WriteLine("GPU={0}% Temperature={1} GPU_Memory={2}/{3} Shared={4}",
                    m.Gpu, m.Temperature, m.GpuUsed, m.GpuTotal, m.IncludesSharedMemory);
                log.WriteLine("Wifi={0} ({1}) Send_bps={2:F0} Receive_bps={3:F0}", m.WifiLabel, m.Wifi, m.Send, m.Receive);
                log.WriteLine("Capture={0} Process={1} FPS={2:F1} Low={3:F1} Frames={4}",
                    capture.Status, f.ProcessName, f.Fps, f.Low, f.Count);
                log.WriteLine("Desktop ETW error={0} FPS={1:F1} Low={2:F1} Frames={3}", desktop.Error, d.Fps, d.Low, d.Count);
                var samples = new double[100];
                for (int i = 0; i < samples.Length; i++) samples[i] = 10;
                samples[99] = 40;
                bool math = FrameCapture.LowFps(samples) == 25 && !FrameCapture.LowFps(new double[99]).HasValue;
                log.WriteLine("LowFps fixture={0}", math ? "pass" : "fail");
                bool valid = math && m.Cpu.HasValue && m.ClockGhz > 0 && m.RamTotal > 0
                    && m.Gpu.HasValue && m.GpuTotal > 0 && m.Temperature.HasValue
                    && (m.Wifi < 0 || (m.Wifi.HasValue && m.Send.HasValue && m.Receive.HasValue)) && capture.Running;
                if (testPid > 0) valid = valid && f.Fps > 0 && f.Low > 0 && f.Low <= f.Fps;
                else
                {
                    // The compositor is recycled on every display reset: prove that the watchdog
                    // rebinds the new one and keeps the desktop frame rate alive.
                    desktop.SimulateCompositorLoss();
                    var recovered = WaitForDesktopSamples(desktop);
                    log.WriteLine("Desktop rebind FPS={0:F1} Low={1:F1} Frames={2} Broken={3}",
                        recovered.Fps, recovered.Low, recovered.Count, desktop.Broken);
                    valid = valid && desktop.Error == 0 && d.Fps > 0 && d.Low > 0
                        && recovered.Fps > 0 && recovered.Low > 0 && !desktop.Broken;
                }
                return valid ? 0 : 1;
            }
        }

        static FrameStats WaitForDesktopSamples(DesktopFrameCapture desktop)
        {
            var timeout = Stopwatch.StartNew();
            FrameStats sample = desktop.Snapshot();
            while ((!sample.Low.HasValue || desktop.Broken) && timeout.Elapsed < TimeSpan.FromSeconds(12))
            {
                Thread.Sleep(250);
                sample = desktop.Snapshot();
            }
            return sample;
        }

        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    }

    sealed class OverlayContext : ApplicationContext
    {
        readonly Overlay overlay = new Overlay();
        readonly Sensors sensors = new Sensors();
        readonly FrameCapture capture = new FrameCapture(0);
        readonly DesktopFrameCapture desktop = new DesktopFrameCapture();
        readonly FormsTimer refresh = new FormsTimer { Interval = 250 };
        readonly Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        readonly NotifyIcon tray;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem toggle = new ToolStripMenuItem();
        readonly ToolStripMenuItem position = new ToolStripMenuItem();
        readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
        readonly System.Threading.Timer sample;
        readonly uint ownPid = GetCurrentProcessId();
        volatile Metrics latest = new Metrics();
        int sampling;

        public OverlayContext()
        {
            toggle.Text = "隐藏顶栏";
            toggle.Click += (sender, e) => Toggle();
            position.Click += (sender, e) => overlay.SetLocked(!overlay.Locked);
            menu.Items.Add(toggle);
            menu.Items.Add(position);
            menu.Items.Add(status);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (sender, e) => ExitThread());
            menu.Opening += (sender, e) => SetStatus();
            tray = new NotifyIcon { Icon = icon, Text = "游戏性能顶栏", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (sender, e) => Toggle();

            refresh.Tick += (sender, e) =>
            {
                var window = GetForegroundWindow();
                uint pid;
                GetWindowThreadProcessId(window, out pid);
                if (pid != ownPid && !menu.Visible)
                    capture.Track(window == GetShellWindow() ? 0 : (int)pid);
                overlay.Place(FullscreenScreen(window));
                if (overlay.Visible) overlay.UpdateMetrics(latest, CurrentFrames());
            };
            refresh.Start();
            sample = new System.Threading.Timer(Collect, null, 0, 1000);
            overlay.Place();
            overlay.Show();
        }

        void Collect(object unused)
        {
            if (Interlocked.Exchange(ref sampling, 1) != 0) return;
            try { latest = sensors.Sample(); }
            finally { Volatile.Write(ref sampling, 0); }
        }

        static Screen FullscreenScreen(IntPtr window)
        {
            WindowRect rect;
            if (window == IntPtr.Zero || window == GetShellWindow() || !GetWindowRect(window, out rect))
                return null;
            var screen = Screen.FromHandle(window);
            var bounds = screen.Bounds;
            return rect.Left <= bounds.Left && rect.Top <= bounds.Top
                && rect.Right >= bounds.Right && rect.Bottom >= bounds.Bottom ? screen : null;
        }

        void SetStatus()
        {
            position.Text = overlay.Locked ? "解锁位置" : "锁定位置";
            var metrics = CurrentFrames();
            string text = metrics.ProcessName;
            if (text == null)
            {
                if (desktop.Broken) text = "桌面采集中断，正在自动重连";
                else if (desktop.Error != 0 && capture.Running) text = "桌面采集失败 (" + desktop.Error + ")";
                else text = capture.Status;
            }
            status.Text = text;
            if (status.Text.Length > 65) status.Text = status.Text.Substring(0, 62) + "…";
        }

        FrameStats CurrentFrames()
        {
            var foreground = capture.Snapshot();
            return foreground.Fps.HasValue ? foreground : desktop.Snapshot();
        }

        void Toggle()
        {
            if (overlay.Visible) overlay.Hide();
            else
            {
                overlay.Place();
                overlay.Show();
            }
            toggle.Text = overlay.Visible ? "隐藏顶栏" : "显示顶栏";
        }

        protected override void ExitThreadCore()
        {
            refresh.Stop();
            tray.Visible = false;
            overlay.Hide();
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refresh.Dispose();
                using (var stopped = new ManualResetEvent(false))
                    if (sample.Dispose(stopped)) stopped.WaitOne();
                tray.Dispose();
                menu.Dispose();
                icon.Dispose();
                capture.Dispose();
                desktop.Dispose();
                sensors.Dispose();
                overlay.Dispose();
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
        [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();

        [StructLayout(LayoutKind.Sequential)]
        struct WindowRect { public int Left, Top, Right, Bottom; }
    }

    sealed class Overlay : Form
    {
        const string SettingsKey = @"Software\GamePerformanceOverlay";
        const int WindowExtendedStyle = -20;
        const int ExTransparent = 0x20;
        const int ExToolWindow = 0x80;
        const int ExNoActivate = 0x08000000;
        const int LockedStyle = ExTransparent | ExNoActivate;
        static readonly Color Surface = Color.FromArgb(13, 18, 29);
        static readonly Color Border = Color.FromArgb(52, 66, 90);
        static readonly Color Muted = Color.FromArgb(179, 192, 212);
        static readonly Color Cyan = Color.FromArgb(113, 219, 255);
        static readonly Color Blue = Color.FromArgb(156, 185, 255);
        static readonly Color Violet = Color.FromArgb(197, 164, 255);
        static readonly Color Aqua = Color.FromArgb(103, 233, 220);
        static readonly Color Lime = Color.FromArgb(185, 243, 123);
        static readonly Color Amber = Color.FromArgb(255, 204, 116);
        static readonly Color Red = Color.FromArgb(255, 138, 150);
        static readonly TextFormatFlags TextFlags = TextFormatFlags.HorizontalCenter
            | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        readonly Font labelFont = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular);
        readonly Font numberFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        readonly Font compactFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
        readonly float dpiScale;
        readonly ContextMenuStrip positionMenu = new ContextMenuStrip();
        readonly Bitmap lockIcon;
        Point? placedAt;
        Point dragAnchor;
        bool dragging, placementChanged;
        Metrics metrics = new Metrics();
        FrameStats frames = new FrameStats();

        internal bool Locked { get; private set; }

        public Overlay()
        {
            Text = "游戏性能顶栏";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            Opacity = 0.92;
            BackColor = Surface;
            using (var graphics = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = graphics.DpiX / 96f;
            Locked = true;
            LoadPlacement();
            lockIcon = new Bitmap(16, 16);
            using (var graphics = Graphics.FromImage(lockIcon))
            using (var pen = new Pen(SystemColors.MenuText, 1.5f))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.DrawArc(pen, 5, 2, 6, 8, 180, 180);
                graphics.DrawRectangle(pen, 3, 7, 10, 7);
            }
            positionMenu.Items.Add("锁定位置", lockIcon, (sender, e) => SetLocked(true));
            ContextMenuStrip = positionMenu;
            Cursor = Locked ? Cursors.Default : Cursors.SizeAll;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var value = base.CreateParams;
                value.ExStyle |= ExToolWindow;
                if (Locked) value.ExStyle |= LockedStyle;
                return value;
            }
        }

        internal void Place(Screen fullscreenScreen = null)
        {
            if (dragging) return;
            var screen = placedAt.HasValue
                ? Screen.FromRectangle(new Rectangle(placedAt.Value, Size))
                : fullscreenScreen ?? Screen.PrimaryScreen;
            PlaceOn(screen.Bounds, placedAt);
        }

        void PlaceOn(Rectangle desktop, Point? requested)
        {
            int width = Math.Min(ScalePixel(1010), desktop.Width - ScalePixel(16));
            int height = ScalePixel(46);
            var origin = requested ?? new Point(desktop.Left + (desktop.Width - width) / 2, desktop.Top + ScalePixel(7));
            int x = Math.Max(desktop.Left, Math.Min(desktop.Right - width, origin.X));
            int y = Math.Max(desktop.Top, Math.Min(desktop.Bottom - height, origin.Y));
            var bounds = new Rectangle(x, y, width, height);
            if (Bounds != bounds) Bounds = bounds;
        }

        internal void SetLocked(bool locked)
        {
            if (Locked == locked) return;
            Locked = locked;
            if (dragging) Capture = false;
            Cursor = locked ? Cursors.Default : Cursors.SizeAll;
            if (IsHandleCreated)
            {
                int style = GetWindowLongW(Handle, WindowExtendedStyle);
                SetWindowLongW(Handle, WindowExtendedStyle, locked ? style | LockedStyle : style & ~LockedStyle);
            }
            SavePlacement();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Locked || e.Button != MouseButtons.Left) return;
            dragAnchor = e.Location;
            dragging = true;
            placementChanged = false;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            var pointer = PointToScreen(e.Location);
            var origin = new Point(pointer.X - dragAnchor.X, pointer.Y - dragAnchor.Y);
            var previous = Location;
            PlaceOn(Screen.FromPoint(pointer).Bounds, origin);
            if (Location == previous) return;
            placedAt = Location;
            placementChanged = true;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging && e.Button == MouseButtons.Left) Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!dragging || Capture) return;
            dragging = false;
            if (placementChanged) SavePlacement();
        }

        void LoadPlacement()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (key == null) return;
                    var state = (key.GetValue("Placement") as string ?? "").Split(',');
                    Locked = state[0] != "0";
                    int x, y;
                    if (state.Length == 3 && Int32.TryParse(state[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)
                        && Int32.TryParse(state[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
                        placedAt = new Point(x, y);
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        void SavePlacement()
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    int state = Locked ? 1 : 0;
                    key.SetValue("Placement", placedAt.HasValue
                        ? String.Format(CultureInfo.InvariantCulture, "{0},{1},{2}", state, placedAt.Value.X, placedAt.Value.Y)
                        : state.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern int GetWindowLongW(IntPtr window, int index);
        [DllImport("user32.dll", ExactSpelling = true)]
        static extern int SetWindowLongW(IntPtr window, int index, int style);

        int ScalePixel(int logical) { return (int)Math.Round(logical * dpiScale); }

        internal void UpdateMetrics(Metrics sample, FrameStats statistics)
        {
            metrics = sample;
            frames = statistics;
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
            using (var outline = Outline(ClientSize.Width, ClientSize.Height))
            {
                var previous = Region;
                Region = new Region(outline);
                if (previous != null) previous.Dispose();
            }
        }

        GraphicsPath Outline(int width, int height)
        {
            int d = Math.Min(ScalePixel(18), Math.Min(width, height));
            var path = new GraphicsPath();
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(width - d, 0, d, d, 270, 90);
            path.AddArc(width - d, height - d, d, d, 0, 90);
            path.AddArc(0, height - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var outline = Outline(ClientSize.Width - 1, ClientSize.Height - 1))
            using (var pen = new Pen(Border))
                g.DrawPath(pen, outline);

            string cpu = Join(Number(metrics.Cpu, "0", "%"), Number(metrics.ClockGhz, "0.00", " GHz"));
            double? ramPercent = metrics.RamTotal > 0 ? (double?) (100.0 * metrics.RamUsed / metrics.RamTotal) : null;
            string ram = Join(Memory(metrics.RamUsed, metrics.RamTotal), Number(ramPercent, "0", "%"));
            string gpu = Join(Number(metrics.Gpu, "0", "%"), Number(metrics.Temperature, "0", "°C"));
            var wifi = metrics.Wifi >= 60 ? Lime : metrics.Wifi >= 0 ? Amber : Muted;

            int[] weights = { 123, 169, 115, 145, 75, 105, 105, 76, 97 };
            int used = 0;
            int available = ClientSize.Width - ScalePixel(20);
            int x = ScalePixel(10);
            DrawCell(g, available, weights[0], ref used, ref x, "CPU", cpu, Cyan);
            DrawCell(g, available, weights[1], ref used, ref x, "内存", ram, ramPercent >= 90 ? Amber : Blue);
            DrawCell(g, available, weights[2], ref used, ref x, "GPU", gpu, metrics.Temperature >= 85 ? Red : Violet);
            DrawCell(g, available, weights[3], ref used, ref x, metrics.IncludesSharedMemory ? "GPU 内存" : "独立显存",
                Memory(metrics.GpuUsed, metrics.GpuTotal), Violet);
            DrawCell(g, available, weights[4], ref used, ref x, "Wi‑Fi", metrics.WifiLabel, wifi);
            DrawCell(g, available, weights[5], ref used, ref x, "↑ 上传", Rate(metrics.Send), Aqua);
            DrawCell(g, available, weights[6], ref used, ref x, "↓ 下载", Rate(metrics.Receive), Aqua);
            DrawCell(g, available, weights[7], ref used, ref x, frames.Desktop ? "桌面 FPS" : "FPS", Number(frames.Fps, "0", ""), Lime);
            DrawCell(g, available, weights[8], ref used, ref x, frames.Desktop ? "桌面 1% Low" : "1% Low", Number(frames.Low, "0", ""), Amber);
        }

        void DrawCell(Graphics g, int available, int weight, ref int used, ref int x, string label, string value, Color color)
        {
            const int totalWeight = 1010;
            int width = available * (used + weight) / totalWeight - available * used / totalWeight;
            if (used > 0)
                using (var pen = new Pen(Border)) g.DrawLine(pen, x, ScalePixel(12), x, ScalePixel(34));
            TextRenderer.DrawText(g, label, labelFont, new Rectangle(x, ScalePixel(4), width, ScalePixel(16)), Muted, TextFlags);
            var bounds = new Rectangle(x + 2, ScalePixel(21), width - 4, ScalePixel(20));
            var font = TextRenderer.MeasureText(g, value, numberFont, Size.Empty, TextFlags).Width > bounds.Width
                ? compactFont : numberFont;
            TextRenderer.DrawText(g, value, font, bounds, value == "—" ? Muted : color, TextFlags);
            x += width;
            used += weight;
        }

        static string Join(string left, string right)
        {
            if (left == "—") return right;
            if (right == "—") return left;
            return left + "  " + right;
        }

        static string Memory(ulong used, ulong total)
        {
            const double GiB = 1073741824.0;
            return total == 0 ? "—" : String.Format(CultureInfo.InvariantCulture, "{0:0.0}/{1:0.0} GB", used / GiB, total / GiB);
        }

        static string Number(double? value, string pattern, string suffix)
        {
            return value.HasValue ? value.Value.ToString(pattern, CultureInfo.InvariantCulture) + suffix : "—";
        }

        static string Rate(double? value)
        {
            if (value >= 1000000000) return Number(value / 1000000000, "0.00", " Gbps");
            if (value >= 1000000) return Number(value / 1000000, "0.00", " Mbps");
            return Number(value / 1000, "0.0", " Kbps");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                positionMenu.Dispose();
                lockIcon.Dispose();
                labelFont.Dispose();
                numberFont.Dispose();
                compactFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
