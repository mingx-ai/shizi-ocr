using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;
using Decoder = Windows.Graphics.Imaging.BitmapDecoder;

namespace Shizi;

internal static class TextRecognition
{
    // Windows may separate each Han character with a space. Keep spaces between Latin words.
    private const string ChineseCharacters = @"[\p{IsCJKUnifiedIdeographs}\p{IsCJKUnifiedIdeographsExtensionA}\p{IsCJKCompatibilityIdeographs}\u3001-\u303F\uFF01-\uFF60]";
    private static readonly Regex ChineseWordSpacing = new(
        $@"(?<={ChineseCharacters})[ \t]+(?={ChineseCharacters})", RegexOptions.CultureInvariant);

    public static IReadOnlyList<Language> Languages() => OcrEngine.AvailableRecognizerLanguages.ToArray();

    public static BitmapSource LoadImage(string path)
    {
        try
        {
            // A synchronous caller may be on the WPF dispatcher. Decode on an MTA thread.
            return Task.Run(async () =>
            {
                var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
                using var stream = await file.OpenReadAsync();
                var decoder = await Decoder.CreateAsync(stream);
                var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
                var width = checked((int)decoder.OrientedPixelWidth);
                var height = checked((int)decoder.OrientedPixelHeight);
                var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null,
                    data.DetachPixelData(), checked(width * 4));
                image.Freeze();
                return image;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"无法读取图片“{Path.GetFileName(path)}”。请确认文件完整，且 Windows 已安装相应的图片解码器。", ex);
        }
    }

    public static Task<string> RecognizeAsync(BitmapSource image, Language language)
    {
        var source = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
        return Task.Run(async () =>
        {
            var engine = OcrEngine.TryCreateFromLanguage(language)
                ?? throw new InvalidOperationException($"无法使用“{language.NativeName}”。请在 Windows 语言设置中安装其光学字符识别（OCR）组件。");
            try
            {
                using var bitmap = CreateOcrBitmap(source, checked((int)OcrEngine.MaxImageDimension));
                var result = await engine.RecognizeAsync(bitmap);
                bool chinese = language.LanguageTag.Split('-')[0].Equals("zh", StringComparison.OrdinalIgnoreCase);
                var lines = result.Lines.Select(line => chinese ? ChineseWordSpacing.Replace(line.Text, "") : line.Text);
                return string.Join(Environment.NewLine, lines.Where(line => !string.IsNullOrWhiteSpace(line)));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"文字识别失败。{ex.Message}", ex);
            }
        });
    }

    private static SoftwareBitmap CreateOcrBitmap(BitmapSource source, int limit)
    {
        int longest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longest > limit)
        {
            double scale = (double)limit / longest;
            int targetWidth = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
            int targetHeight = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));
            source = new TransformedBitmap(source, new ScaleTransform(
                (double)targetWidth / source.PixelWidth, (double)targetHeight / source.PixelHeight));
        }

        if (source.Format != PixelFormats.Pbgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);

        int width = source.PixelWidth, height = source.PixelHeight;
        int stride = checked(width * 4);
        var gray = new byte[checked(width * height)];
        const int stripeHeight = 64;
        var stripe = new byte[checked(stride * Math.Min(stripeHeight, height))];
        for (int y = 0; y < height; y += stripeHeight)
        {
            int rows = Math.Min(stripeHeight, height - y);
            source.CopyPixels(new Int32Rect(0, y, width, rows), stripe, stride, 0);
            for (int offset = 0, pixel = y * width; offset < stride * rows; offset += 4, pixel++)
            {
                // Alpha is premultiplied. Add a white background to keep transparent black text legible.
                int luminance = (29 * stripe[offset] + 150 * stripe[offset + 1] + 77 * stripe[offset + 2] + 128) >> 8;
                gray[pixel] = (byte)(luminance + 255 - stripe[offset + 3]);
            }
        }

        using var writer = new DataWriter();
        writer.WriteBytes(gray);
        return SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Gray8,
            width, height, BitmapAlphaMode.Ignore);
    }
}
