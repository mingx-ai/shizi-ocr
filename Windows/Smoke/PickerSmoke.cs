using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace Shizi;

internal static class PickerSmoke
{
    private static readonly Color[] Colors =
    {
        Color.FromArgb(36, 168, 92), Color.FromArgb(221, 74, 68),
        Color.FromArgb(55, 92, 209), Color.FromArgb(235, 183, 58)
    };
    private const int DividerX = 80, DividerY = 54;
    private static readonly Rectangle Sample = new(51, 35, 60, 40);
    private static readonly Point[] Corners =
    {
        new(0, 0), new(Sample.Width - 1, 0), new(0, Sample.Height - 1), new(Sample.Width - 1, Sample.Height - 1)
    };
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);

    public static Task RunAsync()
    {
        if (!Environment.GetCommandLineArgs().Contains("--ci-disposable-desktop", StringComparer.Ordinal))
            throw new InvalidOperationException("The picker smoke test requires the disposable CI desktop.");
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        return dispatcher.InvokeAsync<Task>(RunOnDesktopAsync).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task RunOnDesktopAsync()
    {
        var area = Forms.Screen.PrimaryScreen?.WorkingArea ?? throw new InvalidOperationException("No primary monitor.");
        var size = new Size(180, 112);
        if (area.Width < size.Width || area.Height < size.Height)
            throw new InvalidOperationException($"The CI desktop is too small: {area}.");

        using var fixture = new Forms.Form
        {
            Text = "Shizi synthetic pixel fixture",
            AutoScaleMode = Forms.AutoScaleMode.None,
            FormBorderStyle = Forms.FormBorderStyle.None,
            StartPosition = Forms.FormStartPosition.Manual,
            ShowInTaskbar = false,
            TopMost = true,
            Bounds = new Rectangle(area.X + (area.Width - size.Width) / 2,
                area.Y + (area.Height - size.Height) / 2, size.Width, size.Height)
        };
        var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Paint += (_, e) =>
        {
            e.Graphics.PageUnit = GraphicsUnit.Pixel;
            e.Graphics.Clear(Colors[0]);
            using var topRight = new SolidBrush(Colors[1]);
            using var bottomLeft = new SolidBrush(Colors[2]);
            using var bottomRight = new SolidBrush(Colors[3]);
            e.Graphics.FillRectangle(topRight, DividerX, 0, size.Width - DividerX, DividerY);
            e.Graphics.FillRectangle(bottomLeft, 0, DividerY, DividerX, size.Height - DividerY);
            e.Graphics.FillRectangle(bottomRight, DividerX, DividerY, size.Width - DividerX, size.Height - DividerY);
            painted.TrySetResult();
        };
        // Prevent the compositor from fading the fixture in between paint and capture.
        const int transitionsForcedDisabled = 3;
        int disabled = 1;
        _ = DwmSetWindowAttribute(fixture.Handle, transitionsForcedDisabled, ref disabled, sizeof(int));
        fixture.Show();
        fixture.Activate();
        fixture.Refresh();
        await painted.Task.WaitAsync(StepTimeout);

        await ExercisePickerAsync(fixture, cancel: false);
        await ExercisePickerAsync(fixture, cancel: true);
    }

    private static async Task<string> WaitForDesktopPixelsAsync(Forms.Form fixture, Point origin)
    {
        var points = Corners.Select(p => new Point(origin.X + p.X, origin.Y + p.Y)).ToArray();
        var timer = Stopwatch.StartNew();
        string details;
        do
        {
            // WM_PAINT can finish before DWM presents the new window on the desktop.
            await Task.Delay(50);
            nint dc = GetDC(0);
            if (dc == 0) throw new InvalidOperationException("Could not open the CI desktop DC.");
            Color[] colors;
            try
            {
                colors = points.Select(p =>
                {
                    uint bgr = GetPixel(dc, p.X, p.Y);
                    if (bgr == uint.MaxValue) throw new InvalidOperationException($"GetPixel failed at {p}.");
                    return Color.FromArgb((int)(bgr & 255), (int)((bgr >> 8) & 255), (int)((bgr >> 16) & 255));
                }).ToArray();
            }
            finally { ReleaseDC(0, dc); }
            details = $"fixture=0x{fixture.Handle:X} bounds={fixture.Bounds} client={fixture.ClientSize} " +
                $"client origin={fixture.PointToScreen(Point.Empty)} sample origin={origin} DPI={fixture.DeviceDpi} " +
                $"screen={Forms.Screen.FromHandle(fixture.Handle).Bounds} cursor={Forms.Cursor.Position}; desktop probes=" +
                string.Join(", ", points.Select((p, i) => $"{p}:#{colors[i].ToArgb() & 0xffffff:X6}@0x{WindowFromPoint(p):X}"));
            if (colors.Zip(Colors, ColorsMatch).All(match => match)) return details;
        } while (timer.Elapsed < TimeSpan.FromSeconds(5));
        throw new InvalidOperationException("The four fixture quadrants did not become visible on the CI desktop. " + details);
    }

    private static async Task ExercisePickerAsync(Forms.Form fixture, bool cancel)
    {
        Point last = fixture.PointToScreen(Sample.Location);
        Point first = fixture.PointToScreen(new Point(Sample.Right - 1, Sample.Bottom - 1));
        string details = await WaitForDesktopPixelsAsync(fixture, last);
        var existing = Forms.Application.OpenForms.Cast<Forms.Form>().ToHashSet();
        var pick = ScreenPicker.PickAsync();
        try
        {
            if (pick.IsCompleted)
            {
                await pick;
                throw new InvalidOperationException("Picker closed before receiving input.");
            }
            var overlay = Forms.Application.OpenForms.Cast<Forms.Form>().Single(form =>
                !existing.Contains(form) && form.Visible && form.Bounds.Contains(first) && form.Bounds.Contains(last));
            details += $"; overlay=0x{overlay.Handle:X} bounds={overlay.Bounds} client origin={overlay.PointToScreen(Point.Empty)} " +
                $"DPI={overlay.DeviceDpi}; desk drag {first} -> {last}; client drag {overlay.PointToClient(first)} -> {overlay.PointToClient(last)}";
            overlay.Refresh();
            // Address only the newly opened HWND in this process. No global mouse or keyboard input.
            Post(overlay.Handle, 0x0201, 1, Coordinates(overlay.PointToClient(first))); // WM_LBUTTONDOWN
            Post(overlay.Handle, 0x0200, 1, Coordinates(overlay.PointToClient(last)));  // WM_MOUSEMOVE
            if (cancel)
                Post(overlay.Handle, 0x0100, (nint)Forms.Keys.Escape, 0);               // WM_KEYDOWN
            else
                Post(overlay.Handle, 0x0202, 0, Coordinates(overlay.PointToClient(last))); // WM_LBUTTONUP

            var result = await pick.WaitAsync(StepTimeout);
            if (Forms.Application.OpenForms.Cast<Forms.Form>().Any(form => !existing.Contains(form)))
                throw new InvalidOperationException("A picker overlay remained open.");
            if (cancel)
            {
                if (result is not null) throw new InvalidOperationException("Esc returned an image.");
            }
            else
            {
                CheckPixels(result ?? throw new InvalidOperationException("The synthetic drag was cancelled."));
            }
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("Picker test failed. " + details, error);
        }
        finally
        {
            foreach (var form in Forms.Application.OpenForms.Cast<Forms.Form>().Where(f => !existing.Contains(f)).ToArray())
                form.Close();
        }
    }

    private static void CheckPixels(BitmapSource image)
    {
        if (!image.IsFrozen || image.PixelWidth != Sample.Width || image.PixelHeight != Sample.Height)
            throw new InvalidOperationException($"Unexpected selection: {image.PixelWidth} x {image.PixelHeight}, frozen={image.IsFrozen}.");
        var pixels = new int[Sample.Width * Sample.Height];
        image.CopyPixels(pixels, Sample.Width * 4, 0);
        for (int y = 0; y < Sample.Height; y++)
        {
            for (int x = 0; x < Sample.Width; x++)
            {
                var expected = Colors[(Sample.X + x >= DividerX ? 1 : 0) + (Sample.Y + y >= DividerY ? 2 : 0)];
                var actual = Color.FromArgb(pixels[y * Sample.Width + x]);
                if (!ColorsMatch(actual, expected))
                {
                    string corners = string.Join(", ", Corners.Select(p => $"#{pixels[p.Y * Sample.Width + p.X] & 0xffffff:X6}"));
                    throw new InvalidOperationException($"Pixel ({x},{y}): expected {expected}, received {actual}. Crop corner colors={corners}.");
                }
            }
        }
    }

    // 16-bit remote desktops can quantize individual color channels.
    private static bool ColorsMatch(Color a, Color b) =>
        Math.Abs(a.R - b.R) <= 8 && Math.Abs(a.G - b.G) <= 8 && Math.Abs(a.B - b.B) <= 8;

    private static nint Coordinates(Point point) => (point.Y << 16) | (point.X & 0xffff);

    private static void Post(nint window, uint message, nint wParam, nint lParam)
    {
        if (!PostMessage(window, message, wParam, lParam))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint dc, int x, int y);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
}
