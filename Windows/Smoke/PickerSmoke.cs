using System;
using System.ComponentModel;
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

        var image = await ExercisePickerAsync(fixture, cancel: false)
            ?? throw new InvalidOperationException("The synthetic drag was cancelled.");
        CheckPixels(image);
        if (await ExercisePickerAsync(fixture, cancel: true) is not null)
            throw new InvalidOperationException("Esc returned an image.");
    }

    private static async Task<BitmapSource?> ExercisePickerAsync(Forms.Form fixture, bool cancel)
    {
        var existing = Forms.Application.OpenForms.Cast<Forms.Form>().ToHashSet();
        var pick = ScreenPicker.PickAsync();
        try
        {
            if (pick.IsCompleted)
            {
                await pick;
                throw new InvalidOperationException("Picker closed before receiving input.");
            }
            Point first = fixture.PointToScreen(new Point(Sample.Right - 1, Sample.Bottom - 1));
            Point last = fixture.PointToScreen(Sample.Location);
            var overlay = Forms.Application.OpenForms.Cast<Forms.Form>().Single(form =>
                !existing.Contains(form) && form.Visible && form.Bounds.Contains(first) && form.Bounds.Contains(last));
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
            return result;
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
                // 16-bit remote desktops can quantize individual color channels.
                if (Math.Abs(expected.R - actual.R) > 8 || Math.Abs(expected.G - actual.G) > 8 ||
                    Math.Abs(expected.B - actual.B) > 8)
                    throw new InvalidOperationException($"Pixel ({x},{y}): expected {expected}, received {actual}.");
            }
        }
    }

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
}
