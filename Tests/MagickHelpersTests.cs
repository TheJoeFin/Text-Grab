using System.Drawing;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Text_Grab.Utilities;

namespace Tests;

public class MagickHelpersTests
{
    private const string fontSamplePath = @".\Images\font_sample.png";

    [WpfFact]
    public void Invert_InvertsAGrayPngTheWayTheGrabFrameLoadsIt()
    {
        // The Grab Frame opens images as a BitmapImage, which keeps a gray PNG's one byte per pixel.
        string path = FileUtilities.GetPathToLocalFile(fontSamplePath);
        BitmapImage opened = new();
        opened.BeginInit();
        opened.UriSource = new Uri(path);
        opened.CacheOption = BitmapCacheOption.OnLoad;
        opened.EndInit();
        Assert.Equal(PixelFormats.Gray8, opened.Format);

        BitmapSource inverted = Assert.IsAssignableFrom<BitmapSource>(MagickHelpers.Invert(opened));

        Assert.Equal(opened.PixelWidth, inverted.PixelWidth);
        Assert.Equal(opened.PixelHeight, inverted.PixelHeight);
        byte[] pixels = ReadBgra(inverted);
        using Bitmap file = new(path);
        for (int y = 0; y < file.Height; y += 7)
        {
            for (int x = 0; x < file.Width; x += 5)
            {
                System.Drawing.Color original = file.GetPixel(x, y);
                int i = ((y * inverted.PixelWidth) + x) * 4;
                AssertPixel(pixels, i, 255 - original.B, 255 - original.G, 255 - original.R, 255, $"({x},{y})");
            }
        }
    }

    [WpfTheory]
    [InlineData("Gray8")]
    [InlineData("Indexed8")]
    [InlineData("Bgr24")]
    [InlineData("Bgr32")]
    [InlineData("Bgra32")]
    [InlineData("Pbgra32")]
    public void Invert_InvertsEveryPixelWhateverThePixelFormat(string formatName)
    {
        // 7 wide, so rows of the 1- and 3-byte formats need padding too.
        const int width = 7, height = 3;
        byte[] grays = [0, 40, 90, 140, 200, 255, 10];
        byte[] bgra = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte gray = grays[(x + y) % grays.Length];
                int i = ((y * width) + x) * 4;
                (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (gray, gray, gray, 255);
            }
        }

        BitmapSource original = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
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
            ? original
            : new FormatConvertedBitmap(original, format, format == PixelFormats.Indexed8 ? BitmapPalettes.Gray256 : null, 0);
        Assert.Equal(format, source.Format);

        // Making a palette image may round a gray to a nearby palette entry: invert what it actually holds.
        byte[] before = ReadBgra(source);

        BitmapSource inverted = Assert.IsAssignableFrom<BitmapSource>(MagickHelpers.Invert(source));

        Assert.Equal(width, inverted.PixelWidth);
        Assert.Equal(height, inverted.PixelHeight);
        byte[] after = ReadBgra(inverted);
        for (int i = 0; i < after.Length; i += 4)
            AssertPixel(after, i, 255 - before[i], 255 - before[i + 1], 255 - before[i + 2], 255, $"pixel {i / 4}");
    }

    [WpfFact]
    public void Invert_KeepsTransparencyAndInvertsTheColorUnderIt()
    {
        // Half-transparent red, as straight (not premultiplied) color.
        BitmapSource source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 255, 128 }, 4);

        BitmapSource inverted = Assert.IsAssignableFrom<BitmapSource>(MagickHelpers.Invert(source));

        AssertPixel(ReadBgra(inverted), 0, 255, 255, 0, 128, "the pixel");
    }

    private static byte[] ReadBgra(BitmapSource source)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    }

    private static void AssertPixel(byte[] pixels, int i, int blue, int green, int red, int alpha, string where)
    {
        bool matches = Math.Abs(pixels[i] - blue) <= 2
            && Math.Abs(pixels[i + 1] - green) <= 2
            && Math.Abs(pixels[i + 2] - red) <= 2
            && pixels[i + 3] == alpha;
        Assert.True(matches,
            $"{where} is BGRA ({pixels[i]},{pixels[i + 1]},{pixels[i + 2]},{pixels[i + 3]}), expected ({blue},{green},{red},{alpha})");
    }
}
