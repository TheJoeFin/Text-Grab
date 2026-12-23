using ImageMagick;
using ImageMagick.Factories;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace Text_Grab.Utilities;

/// <summary>
/// Detects whether successive captures of the same screen region differ by
/// running a Magick.NET Compare on small downscaled copies, so each check is
/// fast and allocates very little. The first capture after construction or
/// Reset() becomes a fixed baseline; later captures are judged against it.
/// Holds two small images between checks; dispose to release them.
/// </summary>
public sealed partial class ImageChangeDetector : IDisposable
{
    // Comparing fixed-size thumbnails keeps Compare cheap regardless of how
    // large the captured region is, while word-sized changes still register.
    private const int ComparisonSize = 96;

    // NormalizedMeanError at or below this is treated as noise, such as a
    // blinking caret or antialiasing differences between captures.
    private const double ChangeThreshold = 0.001;

    private readonly MagickImageFactory imageFactory = new();
    private MagickImage? baselineImage;
    private MagickImage? previousImage;

    /// <summary>
    /// Whether the last capture checked differs from the baseline, settled or not. For callers that can't
    /// wait for content that never holds still, such as video.
    /// </summary>
    public bool DiffersFromBaseline { get; private set; }

    /// <summary>
    /// Compares the capture against the fixed baseline. Returns true only
    /// when the capture differs from the baseline AND matches the previous
    /// capture, so a transient state (an indicator flash, a half-rendered
    /// frame) never triggers; the content must hold for two checks. The
    /// first capture after construction or Reset() establishes the baseline
    /// and returns false.
    /// </summary>
    public bool CheckForChangeAndUpdate(Bitmap capture)
    {
        DiffersFromBaseline = false;
        using Bitmap thumbnail = CreateThumbnail(capture);

        if (imageFactory.Create(thumbnail) is not MagickImage currentImage)
            return false;

        if (baselineImage is null)
        {
            baselineImage = currentImage;
            previousImage?.Dispose();
            previousImage = null;
            return false;
        }

        DiffersFromBaseline = baselineImage.Compare(currentImage).NormalizedMeanError > ChangeThreshold;
        bool isStable = previousImage is not null
            && previousImage.Compare(currentImage).NormalizedMeanError <= ChangeThreshold;

        previousImage?.Dispose();
        previousImage = currentImage;

        return DiffersFromBaseline && isStable;
    }

    /// <summary>
    /// One-shot comparison of two captures, independent of any running baseline.
    /// Returns true when they differ by more than <paramref name="threshold"/>
    /// NormalizedMeanError. Differences at or below the threshold (a blinking
    /// caret, antialiasing) are treated as unchanged. Returns true (differ) if a
    /// comparison image cannot be built, so callers default to the safe path.
    /// Used on unfreeze to decide whether the frozen snapshot still matches the
    /// live screen.
    /// </summary>
    public static bool ImagesDifferBeyondThreshold(Bitmap first, Bitmap second, double threshold = ChangeThreshold)
    {
        using Bitmap firstThumbnail = CreateThumbnail(first);
        using Bitmap secondThumbnail = CreateThumbnail(second);

        MagickImageFactory factory = new();
        if (factory.Create(firstThumbnail) is not MagickImage firstImage)
            return true;

        using (firstImage)
        {
            if (factory.Create(secondThumbnail) is not MagickImage secondImage)
                return true;

            using (secondImage)
                return firstImage.Compare(secondImage).NormalizedMeanError > threshold;
        }
    }

    /// <summary>
    /// Drops the baseline so the next capture starts a fresh comparison.
    /// </summary>
    public void Reset()
    {
        DiffersFromBaseline = false;
        baselineImage?.Dispose();
        baselineImage = null;
        previousImage?.Dispose();
        previousImage = null;
    }

    public void Dispose() => Reset();

    private static Bitmap CreateThumbnail(Bitmap source)
    {
        Bitmap thumbnail = new(ComparisonSize, ComparisonSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(thumbnail);
        // HighQualityBilinear prefilters when shrinking, so small on-screen
        // changes still influence the thumbnail instead of being skipped over.
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        graphics.DrawImage(source, 0, 0, ComparisonSize, ComparisonSize);
        return thumbnail;
    }
}
