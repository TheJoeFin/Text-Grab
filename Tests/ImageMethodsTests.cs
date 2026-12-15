using ImageMagick;
using System.Drawing;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Text_Grab;
using Text_Grab.Utilities;

namespace Tests;

public class ImageMethodsTests
{
    private const string fontTestPath = @".\Images\FontTest.png";
    private const string fontSamplePath = @".\Images\font_sample.png";

    [WpfFact]
    public void ImageSourceToBitmap_ConvertsBitmapSourceDerivedImages()
    {
        byte[] pixels =
        [
            0, 0, 255, 255,
            0, 255, 0, 255,
            255, 0, 0, 255,
            255, 255, 255, 255
        ];

        BitmapSource source = BitmapSource.Create(
            2,
            2,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            8);
        CroppedBitmap cropped = new(source, new Int32Rect(1, 0, 1, 2));

        using Bitmap? bitmap = ImageMethods.ImageSourceToBitmap(cropped);

        Assert.NotNull(bitmap);
        Assert.Equal(1, bitmap!.Width);
        Assert.Equal(2, bitmap.Height);
    }

    [WpfTheory]
    [InlineData("Gray8")]
    [InlineData("Indexed8")]
    [InlineData("Bgr24")]
    [InlineData("Bgr32")]
    [InlineData("Bgra32")]
    [InlineData("Pbgra32")]
    public void BitmapSourceToBitmap_KeepsThePictureWhateverThePixelFormat(string formatName)
    {
        // 7 wide, so rows of the 1- and 3-byte formats need padding too.
        const int width = 7, height = 3;
        byte[] grays = [0, 40, 90, 140, 200, 255, 10];
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte gray = grays[(x + y) % grays.Length];
                int i = ((y * width) + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (gray, gray, gray, 255);
            }
        }

        BitmapSource bgra = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        PixelFormat format = formatName switch
        {
            "Gray8" => PixelFormats.Gray8,
            "Indexed8" => PixelFormats.Indexed8,
            "Bgr24" => PixelFormats.Bgr24,
            "Bgr32" => PixelFormats.Bgr32,
            "Pbgra32" => PixelFormats.Pbgra32,
            _ => PixelFormats.Bgra32,
        };
        BitmapSource source = format == PixelFormats.Bgra32
            ? bgra
            : new FormatConvertedBitmap(bgra, format, format == PixelFormats.Indexed8 ? BitmapPalettes.Gray256 : null, 0);
        Assert.Equal(format, source.Format);

        // Making a palette image may round a gray to a nearby palette entry: expect what it actually holds.
        byte[]? paletteIndexes = null;
        if (format == PixelFormats.Indexed8)
        {
            paletteIndexes = new byte[8 * height];
            source.CopyPixels(paletteIndexes, 8, 0);
        }

        using Bitmap bitmap = ImageMethods.BitmapSourceToBitmap(source);

        Assert.Equal(width, bitmap.Width);
        Assert.Equal(height, bitmap.Height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int gray = paletteIndexes is null
                    ? grays[(x + y) % grays.Length]
                    : source.Palette.Colors[paletteIndexes[(y * 8) + x]].R;
                System.Drawing.Color color = bitmap.GetPixel(x, y);
                Assert.True(
                    color.A == 255 && Math.Abs(color.R - gray) <= 2 && Math.Abs(color.G - gray) <= 2 && Math.Abs(color.B - gray) <= 2,
                    $"({x},{y}) is {color}, expected gray {gray}");
            }
        }
    }

    [WpfFact]
    public void BitmapSourceToBitmap_ReadsAGrayPngTheWayTheGrabFrameLoadsIt()
    {
        // The Grab Frame opens images as a BitmapImage, which keeps a gray PNG's one byte per pixel, and OCRs
        // the bitmap made from it.
        string path = FileUtilities.GetPathToLocalFile(fontSamplePath);
        BitmapImage opened = new();
        opened.BeginInit();
        opened.UriSource = new Uri(path);
        opened.CacheOption = BitmapCacheOption.OnLoad;
        opened.EndInit();
        Assert.Equal(PixelFormats.Gray8, opened.Format);

        using Bitmap converted = ImageMethods.BitmapSourceToBitmap(opened);
        using Bitmap expected = new(path);

        Assert.Equal(expected.Size, converted.Size);
        for (int y = 0; y < expected.Height; y += 17)
        {
            for (int x = 0; x < expected.Width; x += 13)
            {
                System.Drawing.Color want = expected.GetPixel(x, y);
                System.Drawing.Color got = converted.GetPixel(x, y);
                Assert.True(
                    got.A == 255 && Math.Abs(got.R - want.R) <= 2 && Math.Abs(got.G - want.G) <= 2 && Math.Abs(got.B - want.B) <= 2,
                    $"({x},{y}) is {got}, the file has {want}");
            }
        }
    }

    [WpfFact]
    public void ImageSourceToBitmap_ReturnsNullForNonBitmapImageSources()
    {
        DrawingImage drawingImage = new();

        Bitmap? bitmap = ImageMethods.ImageSourceToBitmap(drawingImage);

        Assert.Null(bitmap);
    }

    [WpfFact]
    public void BitmapCompare_ReturnsZeroDiff()
    {
        string path1 = FileUtilities.GetPathToLocalFile(fontTestPath);
        MagickImage img1 = new(path1);

        IMagickErrorInfo compare = img1.Compare(img1);

        Assert.NotNull(compare);
        Assert.Equal(0, compare.NormalizedMeanError);
    }

    [WpfFact]
    public void BitmapCompare_ReturnsNonZeroDiff()
    {
        string path1 = FileUtilities.GetPathToLocalFile(fontTestPath);
        string path2 = FileUtilities.GetPathToLocalFile(fontSamplePath);
        MagickImage img1 = new(path1);
        MagickImage img2 = new(path2);

        IMagickErrorInfo compare = img1.Compare(img2);

        Assert.NotNull(compare);
        Assert.NotEqual(0, compare.NormalizedMeanError);
    }
}
