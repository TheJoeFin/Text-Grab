using ImageMagick;
using ImageMagick.Factories;
using System.Drawing;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Text_Grab.Utilities;

public class MagickHelpers
{
    public static ImageSource? Brighten(ImageSource? source)
    {
        BitmapImage? bitmapImage = null;
        if (source is CachedBitmap cachedBitmap)
        {
            bitmapImage = ImageMethods.CachedBitmapToBitmapImage(cachedBitmap);
        }
        else if (source is BitmapImage)
        {
            bitmapImage = source as BitmapImage;
        }

        if (bitmapImage is null)
            return null;

        Bitmap bitmap = ImageMethods.BitmapImageToBitmap(bitmapImage);

        MagickImageFactory imageFactory = new();
        if (imageFactory.Create(bitmap) is not MagickImage magickImage)
            return null;

        magickImage.BrightnessContrast(new Percentage(10), new Percentage(0));

        return magickImage.ToBitmapSource();
    }

    public static ImageSource? Contrast(ImageSource? source)
    {
        BitmapImage? bitmapImage = null;
        if (source is CachedBitmap cachedBitmap)
        {
            bitmapImage = ImageMethods.CachedBitmapToBitmapImage(cachedBitmap);
        }
        else if (source is BitmapImage)
        {
            bitmapImage = source as BitmapImage;
        }

        if (bitmapImage is null)
            return null;

        Bitmap bitmap = ImageMethods.BitmapImageToBitmap(bitmapImage);

        MagickImageFactory imageFactory = new();
        if (imageFactory.Create(bitmap) is not MagickImage magickImage)
            return null;

        magickImage.SigmoidalContrast(10);

        return magickImage.ToBitmapSource();
    }

    public static ImageSource? Darken(ImageSource? source)
    {
        BitmapImage? bitmapImage = null;
        if (source is CachedBitmap cachedBitmap)
        {
            bitmapImage = ImageMethods.CachedBitmapToBitmapImage(cachedBitmap);
        }
        else if (source is BitmapImage)
        {
            bitmapImage = source as BitmapImage;
        }

        if (bitmapImage is null)
            return null;

        Bitmap bitmap = ImageMethods.BitmapImageToBitmap(bitmapImage);

        MagickImageFactory imageFactory = new();
        if (imageFactory.Create(bitmap) is not MagickImage magickImage)
            return null;

        magickImage.BrightnessContrast(new Percentage(-10), new Percentage(0));

        return magickImage.ToBitmapSource();
    }

    public static ImageSource? Grayscale(ImageSource? source)
    {
        BitmapImage? bitmapImage = null;
        if (source is CachedBitmap cachedBitmap)
        {
            bitmapImage = ImageMethods.CachedBitmapToBitmapImage(cachedBitmap);
        }
        else if (source is BitmapImage)
        {
            bitmapImage = source as BitmapImage;
        }

        if (bitmapImage is null)
            return null;

        Bitmap bitmap = ImageMethods.BitmapImageToBitmap(bitmapImage);

        MagickImageFactory imageFactory = new();
        if (imageFactory.Create(bitmap) is not MagickImage magickImage)
            return null;

        magickImage.Grayscale();

        return magickImage.ToBitmapSource();
    }

    public static ImageSource? Invert(ImageSource? source)
    {
        if (source is not BitmapSource bitmapSource)
            return null;

        // The loop below inverts 4-byte pixels. An image opened from a file keeps its own format (a gray or
        // palette PNG has one byte per pixel, some images three), so anything else is converted first: as it
        // was, the loop left stripes uninverted and could run past the end of the pixels. Straight alpha, not
        // premultiplied, so a partly transparent pixel inverts its color and keeps its transparency.
        if (bitmapSource.Format != PixelFormats.Bgra32)
            bitmapSource = new FormatConvertedBitmap(bitmapSource, PixelFormats.Bgra32, null, 0);

        int stride = bitmapSource.PixelWidth * 4;
        byte[] data = new byte[stride * bitmapSource.PixelHeight];
        bitmapSource.CopyPixels(data, stride, 0);

        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = (byte)(255 - data[i]);         // blue
            data[i + 1] = (byte)(255 - data[i + 1]); // green
            data[i + 2] = (byte)(255 - data[i + 2]); // red; alpha stays
        }

        return BitmapSource.Create(
            bitmapSource.PixelWidth, bitmapSource.PixelHeight,
            bitmapSource.DpiX, bitmapSource.DpiY, PixelFormats.Bgra32,
            null, data, stride);
    }
}
