using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.ApplicationModel;
using Windows.Media.Ocr;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;

namespace Shizi;

internal static class ReleaseSmoke
{
    public static async Task RunAsync(string outputPath)
    {
        var results = new List<string>();
        var directory = Path.Combine(Path.GetDirectoryName(outputPath)!, $"fixtures-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            try
            {
                var package = Package.Current.Id.FullName;
                Require(!string.IsNullOrWhiteSpace(package), "Missing MSIX package identity.");
                results.Add($"Package: {package}");

                var languages = TextRecognition.Languages();
                results.Add("Installed OCR languages: " + string.Join(", ", languages.Select(l => l.LanguageTag)));
                var english = languages.FirstOrDefault(l => l.LanguageTag.Split('-')[0] == "en")
                    ?? throw new InvalidOperationException("Install the English Windows OCR language capability.");

                var image = DrawText("Segoe UI", "Hello Windows", "Local text capture");
                var pngPath = Path.Combine(directory, "text.png");
                Save(image, pngPath, new PngBitmapEncoder());
                var imported = TextRecognition.LoadImage(pngPath);
                File.Delete(pngPath);
                Require(imported.IsFrozen && imported.PixelWidth == image.PixelWidth &&
                    imported.PixelHeight == image.PixelHeight, "PNG import lost size or thread safety.");
                var actual = await TextRecognition.RecognizeAsync(imported, english);
                Require(actual.Replace("\r\n", "\n") == "Hello Windows\nLocal text capture",
                    $"Unexpected English OCR text or line order: [{actual}].");
                results.Add("PASS English OCR, line order and released PNG file");
                Application.Current.Dispatcher.Invoke(() => CheckWorkspace(actual));
                results.Add("PASS main window, language selection, copy button and keyboard copy command");

                var jpegPath = Path.Combine(directory, "orientation.jpg");
                var metadata = new BitmapMetadata("jpg");
                metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
                Save(image, jpegPath, new JpegBitmapEncoder(), metadata);
                var rotated = TextRecognition.LoadImage(jpegPath);
                Require(rotated.PixelWidth == image.PixelHeight && rotated.PixelHeight == image.PixelWidth,
                    "EXIF orientation was ignored.");
                results.Add("PASS JPEG orientation");

                var corrupt = Path.Combine(directory, "corrupt.png");
                File.WriteAllText(corrupt, "invalid image");
                try
                {
                    TextRecognition.LoadImage(corrupt);
                    throw new InvalidOperationException("Accepted a corrupt image.");
                }
                catch (InvalidDataException) { }
                results.Add("PASS corrupt image");

                var width = checked((int)OcrEngine.MaxImageDimension + 256);
                var pixels = new byte[checked(width * 100)];
                Array.Fill(pixels, (byte)255);
                var blank = BitmapSource.Create(width, 100, 96, 96, PixelFormats.Gray8, null, pixels, width);
                blank.Freeze();
                Require((await TextRecognition.RecognizeAsync(blank, english)).Length == 0,
                    "Oversized blank image produced text.");
                results.Add("PASS blank image larger than the engine limit");

                var chinese = languages.FirstOrDefault(l => l.LanguageTag.Split('-')[0] == "zh");
                if (chinese is null)
                {
                    results.Add("SKIP Chinese OCR (language capability unavailable)");
                }
                else
                {
                    var chineseImage = DrawText("Microsoft YaHei UI", "中文文字");
                    var chineseText = await TextRecognition.RecognizeAsync(chineseImage, chinese);
                    Require(chineseText == "中文文字", $"Unexpected Chinese OCR or spaces: [{chineseText}].");
                    results.Add("PASS Chinese OCR and character spacing");
                }

                var start = new DrawingPoint(8, 12);
                var end = new DrawingPoint(-12, -8);
                Require(ScreenPicker.GetSelection(start, end) == new DrawingRectangle(-12, -8, 21, 21),
                    "Reverse drag across negative desktop coordinates changed selection.");
                Require(ScreenPicker.GetSelection(start, new DrawingPoint(8, 48)).IsEmpty &&
                    ScreenPicker.GetSelection(start, new DrawingPoint(80, 12)).IsEmpty &&
                    ScreenPicker.GetSelection(start, start).IsEmpty, "Empty drag produced a selection.");
                CheckMonitorComposition();
                results.Add("PASS selection coordinates and cross-monitor pixel composition");
                if (Environment.GetCommandLineArgs().Contains("--ci-disposable-desktop", StringComparer.Ordinal))
                {
                    string reference = await PickerSmoke.RunAsync();
                    results.Add("PASS actual screen picker, selected pixels and cancellation: " + reference);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception error)
        {
            results.Add(error.ToString());
            WriteReport(outputPath, "FAIL", results);
            throw;
        }
        WriteReport(outputPath, "PASS", results);
    }

    private static void CheckWorkspace(string recognized)
    {
        var window = new MainWindow();
        try
        {
            Require(window.LanguagePicker.SelectedIndex >= 0, "No installed OCR language selected.");
            window.HomePanel.Visibility = Visibility.Collapsed;
            window.ResultPanel.Visibility = Visibility.Visible;
            window.ResultText.Visibility = window.CopyButton.Visibility = Visibility.Visible;
            window.ResultText.Text = recognized;
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));

            Clipboard.SetText("Shizi test clipboard");
            window.ResultText.Select(0, 5);
            window.CopyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(Clipboard.GetText() == "Hello", "Copy button ignored the selection.");
            window.ResultText.Select(6, 7);
            Require(ApplicationCommands.Copy.CanExecute(null, window.ResultText), "Keyboard copy disabled.");
            ApplicationCommands.Copy.Execute(null, window.ResultText);
            Require(Clipboard.GetText() == "Windows", "Keyboard copy ignored the selection.");
            window.ResultText.Select(0, 0);
            window.CopyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(Clipboard.GetText() == recognized, "Copy button omitted part of the result.");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckMonitorComposition()
    {
        using var left = MonitorFixture(10);
        using var right = MonitorFixture(100);
        var area = new DrawingRectangle(-2, -1, 4, 3);
        var result = new WriteableBitmap(area.Width, area.Height, 96, 96, PixelFormats.Bgr32, null);
        ScreenPicker.CopySelectionTo(result, area, new DrawingRectangle(-3, -1, 3, 3), left);
        ScreenPicker.CopySelectionTo(result, area, new DrawingRectangle(0, 0, 3, 3), right);
        var pixels = new int[12];
        result.CopyPixels(pixels, 16, 0);
        int[] expected = { 11, 12, 0, 0, 14, 15, 100, 101, 17, 18, 103, 104 };
        Require(pixels.Select(color => color & 0x00FFFFFF).SequenceEqual(expected),
            "A monitor offset, source stride or empty desktop pixel changed.");
    }

    private static System.Drawing.Bitmap MonitorFixture(int firstBlue)
    {
        var image = new System.Drawing.Bitmap(3, 3, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
                image.SetPixel(x, y, System.Drawing.Color.FromArgb(0, 0, firstBlue + y * 3 + x));
        return image;
    }

    private static BitmapSource DrawText(string font, params string[] lines)
    {
        const int width = 820, height = 210;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            for (int i = 0; i < lines.Length; i++)
            {
                var text = new FormattedText(lines[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(font), 48, Brushes.Black, 1.0);
                drawing.DrawText(text, new Point(32, 22 + i * 82));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void Save(BitmapSource image, string path, BitmapEncoder encoder, BitmapMetadata? metadata = null)
    {
        encoder.Frames.Add(BitmapFrame.Create(image, null, metadata, null));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void WriteReport(string path, string status, List<string> results)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temporary, results.Prepend(status), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}
