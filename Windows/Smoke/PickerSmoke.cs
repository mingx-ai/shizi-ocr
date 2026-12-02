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

    private sealed record Reference(Point Origin, int[] Pixels, int Tolerance, string Method);

    public static Task<string> RunAsync()
    {
        if (!Environment.GetCommandLineArgs().Contains("--ci-disposable-desktop", StringComparer.Ordinal))
            throw new InvalidOperationException("The picker smoke test requires the disposable CI desktop.");
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        return dispatcher.InvokeAsync<Task<string>>(RunOnDesktopAsync).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task<string> RunOnDesktopAsync()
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

        var reference = await FindReferenceAsync(fixture, area);
        await ExercisePickerAsync(reference, cancel: false);
        await ExercisePickerAsync(reference, cancel: true);
        return reference.Method;
    }

    private static async Task<Reference> FindReferenceAsync(Forms.Form fixture, Rectangle area)
    {
        var positions = new[] { fixture.Location, new Point(area.Left + (area.Width - fixture.Width) / 4,
            area.Top + (area.Height - fixture.Height) / 4) };
        foreach (var position in positions)
        {
            if (!SetWindowPos(fixture.Handle, -1, position.X, position.Y, fixture.Width, fixture.Height, 0x0040))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            fixture.Refresh();
            var origin = fixture.PointToScreen(Sample.Location);
            var timer = Stopwatch.StartNew();
            do
            {
                await Task.Delay(50);
                var corners = ReadDesktopCorners(origin);
                if (corners.Select(rgb => Color.FromArgb(rgb)).Zip(Colors, (a, b) => ColorsMatch(a, b, 8)).All(match => match))
                {
                    var pixels = new int[Sample.Width * Sample.Height];
                    for (int y = 0; y < Sample.Height; y++)
                        for (int x = 0; x < Sample.Width; x++)
                            pixels[y * Sample.Width + x] = Colors[(Sample.X + x >= DividerX ? 1 : 0) +
                                (Sample.Y + y >= DividerY ? 2 : 0)].ToArgb() & 0xffffff;
                    return new Reference(origin, pixels, 8, "rendered four-color window");
                }
            } while (timer.ElapsedMilliseconds < 650);
        }

        // The hosted runner can have a permanent foreground surface above ordinary topmost windows.
        // Read a small, stable, nonuniform rectangle independently of the picker's CAPTUREBLT code.
        var candidates = new System.Collections.Generic.List<Point> { fixture.PointToScreen(Sample.Location) };
        var screen = Forms.Screen.FromHandle(fixture.Handle).Bounds;
        foreach (double y in new[] { .5, .25, .75, .02, .98 })
            foreach (double x in new[] { .5, .25, .75, .02, .98 })
                candidates.Add(new Point(screen.X + (int)((screen.Width - Sample.Width) * x),
                    screen.Y + (int)((screen.Height - Sample.Height) * y)));
        string details = "";
        foreach (var origin in candidates.Distinct())
        {
            int[] pixels = ReadDesktopRaster(origin);
            int[] corners = ReadDesktopCorners(origin);
            bool variedX = false, variedY = false;
            for (int i = 0; i < pixels.Length; i++)
            {
                variedX |= i % Sample.Width != 0 && pixels[i - 1] != pixels[i];
                variedY |= i >= Sample.Width && pixels[i - Sample.Width] != pixels[i];
            }
            bool probesMatch = Corners.Select(p => pixels[p.Y * Sample.Width + p.X]).SequenceEqual(corners);
            details = $"origin={origin}, screen={screen}, horiz/vert variation={variedX}/{variedY}, " +
                $"GetPixel matches={probesMatch}, probes={string.Join(",", corners.Select(c => c.ToString("X6")))}";
            if (!variedX || !variedY || !probesMatch) continue;
            await Task.Delay(70);
            int[] next = ReadDesktopRaster(origin);
            if (pixels.SequenceEqual(next))
                return new Reference(origin, next, 0, "visible CI desktop, CopyFromScreen/GetPixel exact RGB");
        }
        throw new InvalidOperationException("Could not verify a stable, varied visible CI desktop reference. " + details);
    }

    private static int[] ReadDesktopRaster(Point origin)
    {
        using var bitmap = new Bitmap(Sample.Width, Sample.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(origin, Point.Empty, Sample.Size, CopyPixelOperation.SourceCopy);
        var pixels = new int[Sample.Width * Sample.Height];
        for (int y = 0; y < Sample.Height; y++)
            for (int x = 0; x < Sample.Width; x++)
                pixels[y * Sample.Width + x] = bitmap.GetPixel(x, y).ToArgb() & 0xffffff;
        return pixels;
    }

    private static int[] ReadDesktopCorners(Point origin)
    {
        nint dc = GetDC(0);
        if (dc == 0) throw new InvalidOperationException("Could not open the CI desktop DC.");
        try
        {
            return Corners.Select(p =>
            {
                uint bgr = GetPixel(dc, origin.X + p.X, origin.Y + p.Y);
                if (bgr == uint.MaxValue) throw new InvalidOperationException($"GetPixel failed in {origin}.");
                return (int)(((bgr & 255) << 16) | (bgr & 0xff00) | ((bgr >> 16) & 255));
            }).ToArray();
        }
        finally { ReleaseDC(0, dc); }
    }

    private static async Task ExercisePickerAsync(Reference reference, bool cancel)
    {
        Point last = reference.Origin;
        Point first = new(last.X + Sample.Width - 1, last.Y + Sample.Height - 1);
        string details = $"reference={reference.Method}; origin={last}, cursor={Forms.Cursor.Position}, " +
            $"window at origin=0x{WindowFromPoint(last):X}, reference corners=" +
            string.Join(",", Corners.Select(p => reference.Pixels[p.Y * Sample.Width + p.X].ToString("X6")));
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
                CheckPixels(result ?? throw new InvalidOperationException("The synthetic drag was cancelled."), reference);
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

    private static void CheckPixels(BitmapSource image, Reference reference)
    {
        if (!image.IsFrozen || image.PixelWidth != Sample.Width || image.PixelHeight != Sample.Height)
            throw new InvalidOperationException($"Unexpected selection: {image.PixelWidth} x {image.PixelHeight}, frozen={image.IsFrozen}.");
        var pixels = new int[Sample.Width * Sample.Height];
        image.CopyPixels(pixels, Sample.Width * 4, 0);
        for (int y = 0; y < Sample.Height; y++)
        {
            for (int x = 0; x < Sample.Width; x++)
            {
                var expected = Color.FromArgb(reference.Pixels[y * Sample.Width + x]);
                var actual = Color.FromArgb(pixels[y * Sample.Width + x]);
                if (!ColorsMatch(actual, expected, reference.Tolerance))
                {
                    string corners = string.Join(", ", Corners.Select(p => $"#{pixels[p.Y * Sample.Width + p.X] & 0xffffff:X6}"));
                    throw new InvalidOperationException($"Pixel ({x},{y}): expected {expected}, received {actual}. Crop corner colors={corners}.");
                }
            }
        }
    }

    // 16-bit remote desktops can quantize individual color channels.
    private static bool ColorsMatch(Color a, Color b, int tolerance) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
}
