using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Int32Rect = System.Windows.Int32Rect;

namespace Shizi;

internal static class ScreenPicker
{
    private static bool picking;

    public static async Task<BitmapSource?> PickAsync()
    {
        System.Windows.Application.Current.Dispatcher.VerifyAccess();
        if (picking) throw new InvalidOperationException("正在截取屏幕区域。");
        picking = true;
        try
        {
            using var session = new Session();
            return await session.PickAsync();
        }
        finally
        {
            picking = false;
        }
    }

    // Both endpoints are desktop pixels, including the last row or column of a monitor.
    internal static Rectangle GetSelection(Point start, Point end)
    {
        if (start.X == end.X || start.Y == end.Y) return Rectangle.Empty;
        return Rectangle.FromLTRB(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Max(start.X, end.X) + 1, Math.Max(start.Y, end.Y) + 1);
    }

    internal static void CopySelectionTo(WriteableBitmap result, Rectangle chosen, Rectangle monitorBounds, Bitmap snapshot)
    {
        Rectangle part = Rectangle.Intersect(chosen, monitorBounds);
        if (part.Width <= 0 || part.Height <= 0) return;
        Rectangle local = new(part.X - monitorBounds.X, part.Y - monitorBounds.Y, part.Width, part.Height);
        int x = part.X - chosen.X, y = part.Y - chosen.Y;
        BitmapData data = snapshot.LockBits(local, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            if (data.Stride > 0)
            {
                int bufferSize = checked((part.Height - 1) * data.Stride + part.Width * 4);
                result.WritePixels(new Int32Rect(0, 0, part.Width, part.Height), data.Scan0, bufferSize, data.Stride, x, y);
            }
            else
            {
                int rowBytes = checked(part.Width * 4);
                for (int row = 0; row < part.Height; row++)
                    result.WritePixels(new Int32Rect(0, 0, part.Width, 1), data.Scan0 + row * data.Stride,
                        rowBytes, rowBytes, x, y + row);
            }
        }
        finally { snapshot.UnlockBits(data); }
    }

    private sealed class Session : IDisposable
    {
        private readonly List<Overlay> overlays = new();
        private readonly TaskCompletionSource<Rectangle> selection =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Point anchor;
        public Overlay? DragOwner { get; private set; }
        public Rectangle Region { get; private set; }

        public async Task<BitmapSource?> PickAsync()
        {
            // Wait for the compositor to present the desktop after the workspace hides.
            _ = DwmFlush();
            foreach (Forms.Screen screen in Forms.Screen.AllScreens)
            {
                var overlay = new Overlay(this, screen.Bounds);
                overlays.Add(overlay);
                overlay.TakeSnapshot();
            }
            if (overlays.Count == 0) throw new InvalidOperationException("找不到可截取的显示器。");

            // All snapshots exist before the first overlay is visible.
            foreach (var overlay in overlays) overlay.ShowOnMonitor();
            var cursor = Forms.Cursor.Position;
            (overlays.Find(o => o.MonitorBounds.Contains(cursor)) ?? overlays[0]).Activate();

            Rectangle chosen = await selection.Task;
            if (chosen.IsEmpty) return null;
            var result = new WriteableBitmap(chosen.Width, chosen.Height, 96, 96,
                System.Windows.Media.PixelFormats.Bgr32, null);
            foreach (var overlay in overlays) CopySelectionTo(result, chosen, overlay.MonitorBounds, overlay.Snapshot);
            result.Freeze();
            return result;
        }

        public void BeginDrag(Overlay owner, Point start)
        {
            DragOwner = owner;
            anchor = start;
            owner.Capture = true;
            foreach (var overlay in overlays) overlay.Invalidate();
        }

        public void DragTo(Point end)
        {
            Rectangle previous = Region;
            Region = GetSelection(anchor, end);
            if (previous == Region) return;
            foreach (var overlay in overlays)
            {
                overlay.InvalidateRegion(previous);
                overlay.InvalidateRegion(Region);
            }
        }

        public void EndDrag(Point end)
        {
            DragOwner = null;
            selection.TrySetResult(GetSelection(anchor, end));
        }

        public void Cancel() => selection.TrySetResult(Rectangle.Empty);

        public void Dispose()
        {
            DragOwner = null;
            foreach (var overlay in overlays) overlay.Dispose();
        }
    }

    // A borderless HWND per monitor keeps its client coordinates in physical pixels.
    // No WPF device-independent coordinates cross a monitor boundary.
    private sealed class Overlay : Forms.Form
    {
        private readonly Session session;
        private Bitmap? snapshot;
        public Rectangle MonitorBounds { get; }
        public Bitmap Snapshot => snapshot!;

        public Overlay(Session session, Rectangle monitorBounds)
        {
            this.session = session;
            MonitorBounds = monitorBounds;
            AutoScaleMode = Forms.AutoScaleMode.None;
            FormBorderStyle = Forms.FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            TopMost = true;
            Cursor = Forms.Cursors.Cross;
            DoubleBuffered = true;
            Bounds = monitorBounds;
            Text = "拾字 · 框选屏幕区域";
        }

        protected override bool ShowWithoutActivation => true;

        public void ShowOnMonitor()
        {
            Show();
            // Windows may have offered a DPI-adjusted size when creating the HWND.
            Rectangle b = MonitorBounds;
            const uint noActivate = 0x0010;
            if (!SetWindowPos(Handle, new IntPtr(-1), b.X, b.Y, b.Width, b.Height, noActivate))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public void TakeSnapshot()
        {
            Rectangle b = MonitorBounds;
            snapshot = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppRgb);
            using var graphics = Graphics.FromImage(snapshot);
            // A screen DC has its origin in desktop pixels, including for secondary monitors.
            nint source = GetDC(0);
            if (source == 0) throw new InvalidOperationException("未能读取桌面图像。");
            try
            {
                nint destination = graphics.GetHdc();
                try
                {
                    const uint sourceCopyWithLayeredWindows = 0x40CC0020;
                    if (!BitBlt(destination, 0, 0, b.Width, b.Height, source, b.X, b.Y, sourceCopyWithLayeredWindows))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { graphics.ReleaseHdc(destination); }
            }
            finally { ReleaseDC(0, source); }
        }

        public void InvalidateRegion(Rectangle desktopRegion)
        {
            Rectangle area = Rectangle.Intersect(desktopRegion, MonitorBounds);
            if (area.Width <= 0 || area.Height <= 0) return;
            area.Offset(-MonitorBounds.X, -MonitorBounds.Y);
            Invalidate(area);
        }

        protected override void OnPaint(Forms.PaintEventArgs e)
        {
            if (snapshot is null) return;
            Graphics g = e.Graphics;
            g.DrawImageUnscaled(snapshot, Point.Empty);
            Rectangle selected = session.Region;
            selected.Offset(-MonitorBounds.X, -MonitorBounds.Y);
            var state = g.Save();
            if (selected.Width > 0 && selected.Height > 0) g.ExcludeClip(selected);
            using var shade = new SolidBrush(Color.FromArgb(85, Color.Black));
            g.FillRectangle(shade, ClientRectangle);
            g.Restore(state);

            if (session.DragOwner is null)
            {
                const string hint = "拖动框选区域　·　Esc 或右键取消";
                float scale = DeviceDpi / 96f;
                using var font = new Font("Microsoft YaHei UI", 14 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                var size = Forms.TextRenderer.MeasureText(g, hint, font);
                int padding = (int)(12 * scale);
                Rectangle label = new((ClientSize.Width - size.Width) / 2, (int)(44 * scale), size.Width, size.Height);
                var background = Rectangle.Inflate(label, padding, padding / 2);
                using var ink = new SolidBrush(Color.FromArgb(215, 28, 33, 37));
                g.FillRoundedRectangle(ink, background, new Size(padding / 2, padding / 2));
                Forms.TextRenderer.DrawText(g, hint, font, label, Color.White, Forms.TextFormatFlags.HorizontalCenter |
                    Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.SingleLine);
            }
            else if (selected.Width > 0 && selected.Height > 0)
            {
                g.DrawRectangle(Pens.White, selected.X, selected.Y, selected.Width - 1, selected.Height - 1);
            }
        }

        protected override void OnMouseDown(Forms.MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == Forms.MouseButtons.Right) session.Cancel();
            else if (e.Button == Forms.MouseButtons.Left) session.BeginDrag(this, PointToScreen(e.Location));
        }

        protected override void OnMouseMove(Forms.MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (session.DragOwner == this) session.DragTo(PointToScreen(e.Location));
        }

        protected override void OnMouseUp(Forms.MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (session.DragOwner == this && e.Button == Forms.MouseButtons.Left)
                session.EndDrag(PointToScreen(e.Location));
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (session.DragOwner == this && !Capture) session.Cancel();
        }

        protected override void WndProc(ref Forms.Message m)
        {
            const int keyDown = 0x0100, displayChange = 0x007e, activateApp = 0x001c;
            if (m.Msg == keyDown && m.WParam == (nint)Forms.Keys.Escape)
            {
                session.Cancel();
                return;
            }
            if (m.Msg == displayChange || (m.Msg == activateApp && m.WParam == 0))
                session.Cancel();
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(Forms.FormClosedEventArgs e)
        {
            session.Cancel();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                snapshot?.Dispose();
                snapshot = null;
            }
            base.Dispose(disposing);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint src, int srcX, int srcY, uint rasterOperation);
}
