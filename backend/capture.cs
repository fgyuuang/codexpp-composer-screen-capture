using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

public static class CodexPlusScreenCapture
{
    private const int SwMinimize = 6, SwRestore = 9, SwShowMaximized = 3;
    private const int MaxImageBytes = 5 * 1024 * 1024;
    private const int DwmExtendedFrameBounds = 9, DwmCloaked = 14;
    private const int ExStyle = -20, ExToolWindow = 0x80, ExAppWindow = 0x40000;
    private const int DragThreshold = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr state);

    private sealed class WindowTarget
    {
        internal IntPtr Handle;
        internal Rectangle Bounds;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetFrameBounds(IntPtr window, int attribute, out NativeRect rect, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetDwmFlag(IntPtr window, int attribute, out int value, int size);

    private static List<WindowTarget> CollectWindows(Rectangle desktop, IntPtr excluded)
    {
        var windows = new List<WindowTarget>();
        var shell = GetShellWindow();
        var windowClass = new StringBuilder(96);
        // Freeze the window stack with the desktop snapshot, before the picker can cover it.
        EnumWindows((window, state) => {
            if (window == excluded || window == shell || !IsWindowVisible(window) || IsIconic(window)) return true;
            int cloaked;
            if (GetDwmFlag(window, DwmCloaked, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            int style = GetWindowLong(window, ExStyle);
            if ((style & ExToolWindow) != 0 && (style & ExAppWindow) == 0) return true;
            windowClass.Clear();
            GetClassName(window, windowClass, windowClass.Capacity);
            switch (windowClass.ToString()) {
                case "Progman":
                case "WorkerW":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                    return true;
            }
            NativeRect frame;
            if (GetFrameBounds(window, DwmExtendedFrameBounds, out frame, Marshal.SizeOf(typeof(NativeRect))) != 0
                && !GetWindowRect(window, out frame)) return true;
            var region = Rectangle.Intersect(desktop, Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom));
            if (region.Width < DragThreshold || region.Height < DragThreshold) return true;
            region.Offset(-desktop.X, -desktop.Y);
            windows.Add(new WindowTarget { Handle = window, Bounds = region });
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static WindowTarget WindowUnderPointer(IEnumerable<WindowTarget> windows, Point pointer)
    {
        foreach (var window in windows) {
            if (window.Bounds.Contains(pointer)) return window;
        }
        return null;
    }

    private static Rectangle FrameUnderPointer(Rectangle window, IEnumerable<Rectangle> frames, Point pointer)
    {
        if (!window.Contains(pointer)) return Rectangle.Empty;
        var selected = window;
        foreach (var frame in frames) {
            var clipped = Rectangle.Intersect(window, frame);
            if (clipped.Width >= 32 && clipped.Height >= 24 && clipped.Contains(pointer)
                && (long)clipped.Width * clipped.Height < (long)selected.Width * selected.Height)
                selected = clipped;
        }
        return selected;
    }

    private sealed class FrameScanner : IDisposable
    {
        private readonly object gate = new object();
        private readonly Dictionary<IntPtr, Rectangle[]> frames = new Dictionary<IntPtr, Rectangle[]>();
        private readonly HashSet<IntPtr> requested = new HashSet<IntPtr>();
        private readonly Queue<WindowTarget> queue = new Queue<WindowTarget>();
        private readonly Point desktopOrigin;
        private bool stopped;

        internal FrameScanner(Point desktopOrigin)
        {
            this.desktopOrigin = desktopOrigin;
            // Accessibility providers may block. Keep them off the picker UI thread.
            var worker = new Thread(ScanLoop) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        internal Rectangle Select(WindowTarget window, Point pointer)
        {
            if (window == null) return Rectangle.Empty;
            Rectangle[] regions;
            lock (gate) {
                if (stopped) return window.Bounds;
                if (requested.Add(window.Handle)) {
                    queue.Enqueue(window);
                    Monitor.Pulse(gate);
                }
                if (!frames.TryGetValue(window.Handle, out regions)) return window.Bounds;
            }
            return FrameUnderPointer(window.Bounds, regions, pointer);
        }

        private void ScanLoop()
        {
            while (true) {
                WindowTarget window;
                lock (gate) {
                    while (!stopped && queue.Count == 0) Monitor.Wait(gate);
                    if (stopped) return;
                    window = queue.Dequeue();
                }
                var regions = Scan(window);
                lock (gate) {
                    if (stopped) return;
                    frames[window.Handle] = regions;
                }
            }
        }

        private Rectangle[] Scan(WindowTarget window)
        {
            var result = new List<Rectangle>();
            try {
                var types = new[] { ControlType.Pane, ControlType.Group, ControlType.Document,
                    ControlType.List, ControlType.DataGrid, ControlType.Table, ControlType.Tree,
                    ControlType.Tab, ControlType.TabItem, ControlType.ToolBar, ControlType.Window };
                var conditions = new System.Windows.Automation.Condition[types.Length];
                for (int i = 0; i < types.Length; i++)
                    conditions[i] = new PropertyCondition(AutomationElement.ControlTypeProperty, types[i]);
                var filter = new AndCondition(
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                    new OrCondition(conditions));
                var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
                cache.Add(AutomationElement.BoundingRectangleProperty);
                var root = AutomationElement.FromHandle(window.Handle);
                // Only geometry is requested. Names, text and values are not cached or logged.
                using (cache.Activate()) {
                    var elements = root.FindAll(TreeScope.Descendants, filter);
                    for (int i = 0; i < elements.Count && i < 2048; i++) {
                        var bounds = elements[i].Cached.BoundingRectangle;
                        if (bounds.IsEmpty || double.IsInfinity(bounds.Width) || double.IsInfinity(bounds.Height))
                            continue;
                        var rect = Rectangle.FromLTRB(
                            (int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top),
                            (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom));
                        rect.Offset(-desktopOrigin.X, -desktopOrigin.Y);
                        rect = Rectangle.Intersect(window.Bounds, rect);
                        if (rect.Width >= 32 && rect.Height >= 24) result.Add(rect);
                    }
                }
            } catch (ElementNotAvailableException) {
                // The frozen window can have closed since the screenshot was taken.
            } catch (Exception) {
                // Applications without an accessibility provider retain whole-window selection.
            }
            return result.ToArray();
        }

        public void Dispose()
        {
            lock (gate) {
                stopped = true;
                queue.Clear();
                Monitor.Pulse(gate);
            }
        }
    }

    private static bool MovedEnough(Point start, Point end)
    {
        return Math.Max(Math.Abs(start.X - end.X), Math.Abs(start.Y - end.Y)) >= DragThreshold;
    }

    private static bool IsCodexWindow(IntPtr hwnd, out uint pid)
    {
        pid = 0;
        if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out pid) == 0) return false;
        var windowClass = new StringBuilder(96);
        GetClassName(hwnd, windowClass, windowClass.Capacity);
        if (windowClass.ToString() != "Chrome_WidgetWin_1") return false;
        try {
            using (var process = Process.GetProcessById((int)pid)) {
                string binary = process.MainModule.FileName;
                string name = Path.GetFileName(binary);
                if (binary.IndexOf("\\WindowsApps\\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0) {
                    return String.Equals(name, "ChatGPT.exe", StringComparison.OrdinalIgnoreCase)
                        || String.Equals(name, "Codex.exe", StringComparison.OrdinalIgnoreCase);
                }
                return String.Equals(name, "Codex.exe", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(Path.GetDirectoryName(binary), "resources", "app.asar"));
            }
        } catch {
            return false;
        }
    }

    public static string Run(bool hide)
    {
        IntPtr dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        IntPtr hwnd = GetForegroundWindow();
        uint pid = 0;
        bool restore = false, maximized = false, picked = false;
        try {
            if (!IsCodexWindow(hwnd, out pid) || IsIconic(hwnd)) return "error:foreground";
            if (hide) {
                maximized = IsZoomed(hwnd);
                // Recheck foreground identity after querying process metadata.
                if (GetForegroundWindow() != hwnd) return "error:foreground";
                if (!ShowWindowAsync(hwnd, SwMinimize)) return "error:minimize";
                restore = true;
                var watch = Stopwatch.StartNew();
                while (!IsIconic(hwnd) && watch.ElapsedMilliseconds < 1200) Thread.Sleep(25);
                if (!IsIconic(hwnd)) return "error:minimize";
                DwmFlush();
                Thread.Sleep(260);
                if (!IsIconic(hwnd)) return "error:minimize";
            }
            var bounds = SystemInformation.VirtualScreen;
            if (bounds.Width < 1 || bounds.Height < 1 || (long)bounds.Width * bounds.Height > 50000000L)
                return "error:desktop";
            var windows = CollectWindows(bounds, hide ? hwnd : IntPtr.Zero);
            using (var snapshot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb)) {
                try {
                    using (var graphics = Graphics.FromImage(snapshot))
                        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                } catch {
                    return "error:desktop";
                }
                Rectangle region;
                using (var picker = new Picker(bounds, snapshot, windows)) {
                    if (picker.ShowDialog() != DialogResult.OK) return "cancelled";
                    region = Rectangle.Intersect(new Rectangle(Point.Empty, snapshot.Size), picker.RegionPicked);
                    if (region.Width < 4 || region.Height < 4) return "cancelled";
                    picked = true;
                }
                // Restore before encoding a potentially large selection.
                RestoreWindow(hwnd, pid, restore, maximized, true);
                restore = restore && IsIconic(hwnd);
                picked = false;
                using (var image = snapshot.Clone(region, PixelFormat.Format24bppRgb))
                    return Encode(image);
            }
        } finally {
            RestoreWindow(hwnd, pid, restore, maximized, restore || picked);
            if (dpi != IntPtr.Zero) SetThreadDpiAwarenessContext(dpi);
        }
    }

    private static void RestoreWindow(IntPtr hwnd, uint pid, bool restore, bool maximized, bool focus)
    {
        uint actual;
        if ((!restore && !focus) || !IsWindow(hwnd)
            || GetWindowThreadProcessId(hwnd, out actual) == 0 || actual != pid) return;
        if (restore && IsIconic(hwnd)) {
            ShowWindowAsync(hwnd, maximized ? SwShowMaximized : SwRestore);
            var watch = Stopwatch.StartNew();
            while (IsIconic(hwnd) && watch.ElapsedMilliseconds < 400) Thread.Sleep(20);
        }
        if (focus) SetForegroundWindow(hwnd);
    }

    private static string Encode(Bitmap image)
    {
        using (var stream = new MemoryStream()) {
            image.Save(stream, ImageFormat.Png);
            if (stream.Length <= MaxImageBytes) return "png:" + Convert.ToBase64String(stream.ToArray());
            stream.SetLength(0);
            image.Save(stream, ImageFormat.Jpeg);
            if (stream.Length <= MaxImageBytes) return "jpeg:" + Convert.ToBase64String(stream.ToArray());
            return "error:tooLarge";
        }
    }

    private sealed class Picker : Form
    {
        private readonly Bitmap snapshot;
        private readonly List<WindowTarget> windows;
        private readonly FrameScanner frames;
        private readonly System.Windows.Forms.Timer timeLimit = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer hover = new System.Windows.Forms.Timer();
        private Point start, cursor;
        private bool pressing, dragging;
        private Rectangle highlight, pressedRegion;
        internal Rectangle RegionPicked { get; private set; }

        internal Picker(Rectangle bounds, Bitmap snapshot, List<WindowTarget> windows)
        {
            this.snapshot = snapshot;
            this.windows = windows;
            frames = new FrameScanner(bounds.Location);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = bounds;
            BackColor = Color.Black;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            timeLimit.Interval = 60000;
            timeLimit.Tick += (sender, args) => Finish(DialogResult.Cancel);
            hover.Interval = 80;
            hover.Tick += (sender, args) => {
                if (!pressing) ShowSelection(SnapAt(PointToClient(Cursor.Position)));
            };
        }

        private Rectangle SnapAt(Point pointer)
        {
            return frames.Select(WindowUnderPointer(windows, pointer), pointer);
        }

        private void Finish(DialogResult result)
        {
            timeLimit.Stop();
            hover.Stop();
            DialogResult = result;
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            ShowSelection(SnapAt(PointToClient(Cursor.Position)));
            hover.Start();
            timeLimit.Start();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.Escape) {
                Finish(DialogResult.Cancel);
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) {
                Finish(DialogResult.Cancel);
            } else if (e.Button == MouseButtons.Left) {
                start = cursor = e.Location;
                pressing = true;
                dragging = false;
                Capture = true;
                // Commit exactly the frame shown before mouse-down, even if a scan finishes mid-click.
                pressedRegion = highlight.Contains(start) ? highlight : SnapAt(start);
                ShowSelection(pressedRegion);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressing) {
                ShowSelection(SnapAt(e.Location));
                return;
            }
            cursor = e.Location;
            dragging = dragging || MovedEnough(start, cursor);
            if (dragging) ShowSelection(Selected());
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!pressing) ShowSelection(Rectangle.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!pressing || e.Button != MouseButtons.Left) return;
            cursor = e.Location;
            var region = dragging || MovedEnough(start, cursor) ? Selected() : pressedRegion;
            pressing = false;
            dragging = false;
            Capture = false;
            if (region.Width < DragThreshold || region.Height < DragThreshold) {
                ShowSelection(SnapAt(cursor));
                return;
            }
            RegionPicked = region;
            Finish(DialogResult.OK);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!pressing || Capture) return;
            pressing = false;
            dragging = false;
            ShowSelection(SnapAt(PointToClient(Cursor.Position)));
        }

        private void ShowSelection(Rectangle region)
        {
            if (region == highlight) return;
            var previous = highlight;
            highlight = region;
            if (!previous.IsEmpty) Invalidate(previous);
            if (!region.IsEmpty) Invalidate(region);
        }

        private Rectangle Selected()
        {
            return Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(
                Math.Min(start.X, cursor.X), Math.Min(start.Y, cursor.Y),
                Math.Max(start.X, cursor.X), Math.Max(start.Y, cursor.Y)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(snapshot, Point.Empty);
            using (var shade = new SolidBrush(Color.FromArgb(100, 0, 0, 0)))
                e.Graphics.FillRectangle(shade, ClientRectangle);
            Rectangle region = highlight;
            if (region.Width < 1 || region.Height < 1) return;
            e.Graphics.DrawImage(snapshot, region, region, GraphicsUnit.Pixel);
            using (var border = new Pen(Color.White, 1))
                e.Graphics.DrawRectangle(border, region.X, region.Y, region.Width - 1, region.Height - 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                hover.Dispose();
                timeLimit.Dispose();
                frames.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
