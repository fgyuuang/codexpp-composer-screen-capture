using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

public static class CodexPlusScreenCapture
{
    private const int SwMinimize = 6, SwRestore = 9, SwShowMaximized = 3;
    private const int MaxImageBytes = 5 * 1024 * 1024;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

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
            using (var snapshot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb)) {
                try {
                    using (var graphics = Graphics.FromImage(snapshot))
                        graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                } catch {
                    return "error:desktop";
                }
                Rectangle region;
                using (var picker = new Picker(bounds, snapshot)) {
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
        private readonly System.Windows.Forms.Timer timeLimit = new System.Windows.Forms.Timer();
        private Point start, cursor;
        private bool dragging;
        internal Rectangle RegionPicked { get; private set; }

        internal Picker(Rectangle bounds, Bitmap snapshot)
        {
            this.snapshot = snapshot;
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
        }

        private void Finish(DialogResult result)
        {
            timeLimit.Stop();
            DialogResult = result;
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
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
                dragging = true;
                Capture = true;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            cursor = e.Location;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging || e.Button != MouseButtons.Left) return;
            cursor = e.Location;
            dragging = false;
            Capture = false;
            Rectangle region = Selected();
            if (region.Width < 4 || region.Height < 4) {
                Invalidate();
                return;
            }
            RegionPicked = region;
            Finish(DialogResult.OK);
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
            if (!dragging) return;
            Rectangle region = Selected();
            if (region.Width < 1 || region.Height < 1) return;
            e.Graphics.DrawImage(snapshot, region, region, GraphicsUnit.Pixel);
            using (var border = new Pen(Color.White, 1))
                e.Graphics.DrawRectangle(border, region.X, region.Y, region.Width - 1, region.Height - 1);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timeLimit.Dispose();
            base.Dispose(disposing);
        }
    }
}
