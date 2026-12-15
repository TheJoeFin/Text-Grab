using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Text_Grab.Interfaces;
using Text_Grab.Models;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Util;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using OcrEngine = Windows.Media.Ocr.OcrEngine;
using PigPdfDocument = UglyToad.PdfPig.PdfDocument;
using PdfPageRenderOptions = Windows.Data.Pdf.PdfPageRenderOptions;
using WinPdfDocument = Windows.Data.Pdf.PdfDocument;
using WinPdfPage = Windows.Data.Pdf.PdfPage;

namespace Text_Grab.Utilities;

internal sealed class PdfPageContent
{
    public PdfPageContent(
        int pageIndex,
        BitmapSource renderedPage,
        IReadOnlyList<PdfPageTextLine> nativeLines,
        IReadOnlyList<PdfPageTextLine> nativeWords,
        IReadOnlyList<Windows.Foundation.Rect> imageRegions,
        IReadOnlyList<TableRulingLine>? rulingLines = null)
    {
        PageIndex = pageIndex;
        RenderedPage = renderedPage;
        NativeLines = nativeLines;
        NativeWords = nativeWords;
        ImageRegions = imageRegions;
        RulingLines = rulingLines ?? [];
    }

    public bool HasNativeText => NativeLines.Count > 0;

    /// <summary>
    /// Straight horizontal and vertical lines drawn on the page (table borders, rules), in
    /// rendered-page pixel space. Table detection reads cell borders from them.
    /// </summary>
    public IReadOnlyList<TableRulingLine> RulingLines { get; }

    public IReadOnlyList<Windows.Foundation.Rect> ImageRegions { get; }

    public IReadOnlyList<PdfPageTextLine> NativeLines { get; }

    /// <summary>
    /// Individual native words (not grouped into lines), positioned in rendered-page
    /// pixel space. Used for table detection, which needs per-word gaps to find columns.
    /// </summary>
    public IReadOnlyList<PdfPageTextLine> NativeWords { get; }

    public int PageIndex { get; }

    public BitmapSource RenderedPage { get; }
}

internal sealed class PdfPageTextLine
{
    public PdfPageTextLine(Windows.Foundation.Rect sourceRect, string text, bool isNativeText)
    {
        SourceRect = sourceRect;
        Text = text;
        IsNativeText = isNativeText;
    }

    public bool IsNativeText { get; }

    public Windows.Foundation.Rect SourceRect { get; }

    public string Text { get; }
}

internal sealed class PdfDocumentRenderer : IDisposable
{
    private const double DefaultRenderScale = 2.0;
    internal const long MaxRenderPixelCount = 20_000_000;
    private const int MaxCachedPages = 10;
    private const long MaxCachedPageBytes = 256L * 1024 * 1024;
    private readonly WinPdfDocument renderDocument;
    private readonly PigPdfDocument textDocument;
    private readonly Dictionary<int, PdfPageContent> pageCache = [];
    private readonly Dictionary<int, long> pageCacheSizes = [];
    private readonly LinkedList<int> cacheOrder = new();
    private long cachedPageBytes;

    private PdfDocumentRenderer(string filePath, WinPdfDocument renderDocument, PigPdfDocument textDocument)
    {
        FilePath = filePath;
        this.renderDocument = renderDocument;
        this.textDocument = textDocument;
    }

    public string FilePath { get; }

    public int PageCount => (int)renderDocument.PageCount;

    public void Dispose()
    {
        pageCache.Clear();
        pageCacheSizes.Clear();
        cacheOrder.Clear();
        cachedPageBytes = 0;
        textDocument.Dispose();
    }

    public async Task<string> ExtractTextAsync(ILanguage? language = null, GrabTemplate? grabTemplate = null)
    {
        ILanguage resolvedLanguage = language ?? LanguageUtilities.GetCurrentInputLanguage();
        StringBuilder extractedText = new();

        for (int pageIndex = 0; pageIndex < PageCount; pageIndex++)
        {
            string pageText;
            if (grabTemplate is not null)
            {
                BitmapSource pageImage = await RenderPageAsync(pageIndex);
                using Bitmap pageBitmap = ImageMethods.BitmapSourceToBitmap(pageImage);
                pageText = await GrabTemplateExecutor.ExecuteTemplateOnBitmapAsync(grabTemplate, pageBitmap, resolvedLanguage);
            }
            else
            {
                IReadOnlyList<PdfPageTextLine> lines = await GetSelectableLinesAsync(pageIndex, resolvedLanguage);
                pageText = BuildTextFromLines(
                    lines,
                    OcrUtilities.ShouldUseParagraphDetection(resolvedLanguage.IsSpaceJoining()));
            }

            if (string.IsNullOrWhiteSpace(pageText))
                continue;

            if (extractedText.Length > 0)
                extractedText.AppendLine().AppendLine();

            extractedText.Append(pageText.Trim());
        }

        return extractedText.ToString();
    }

    public async Task<PdfPageContent> GetPageContentAsync(int pageIndex)
    {
        ValidatePageIndex(pageIndex);

        if (pageCache.TryGetValue(pageIndex, out PdfPageContent? cachedPage))
        {
            cacheOrder.Remove(pageIndex);
            cacheOrder.AddLast(pageIndex);
            return cachedPage;
        }

        WinPdfPage renderPage = renderDocument.GetPage((uint)pageIndex);
        try
        {
            BitmapImage renderedPage = await RenderPageBitmapAsync(renderPage);
            Page textPage = textDocument.GetPage(pageIndex + 1);

            List<(Windows.Foundation.Rect SourceRect, string Text)> rawWords = ExtractRawWords(textPage, renderedPage.PixelWidth, renderedPage.PixelHeight);
            List<PdfPageTextLine> nativeLines = [.. GroupWordsIntoLines(rawWords)];
            List<PdfPageTextLine> nativeWords = [.. rawWords.Select(word => new PdfPageTextLine(word.SourceRect, word.Text, isNativeText: true))];
            List<Windows.Foundation.Rect> imageRegions = ExtractImageRegions(textPage, renderedPage.PixelWidth, renderedPage.PixelHeight);
            List<TableRulingLine> rulingLines = ExtractRulingLines(textPage, renderedPage.PixelWidth, renderedPage.PixelHeight);

            PdfPageContent pageContent = new(pageIndex, renderedPage, nativeLines, nativeWords, imageRegions, rulingLines);
            long pageSizeBytes = EstimateBitmapBytes(renderedPage);

            while (cacheOrder.First is not null
                && (pageCache.Count >= MaxCachedPages || cachedPageBytes + pageSizeBytes > MaxCachedPageBytes))
                RemoveOldestCachedPage();

            pageCache[pageIndex] = pageContent;
            pageCacheSizes[pageIndex] = pageSizeBytes;
            cachedPageBytes += pageSizeBytes;
            cacheOrder.AddLast(pageIndex);
            return pageContent;
        }
        finally
        {
            (renderPage as IDisposable)?.Dispose();
        }
    }

    public async Task<IReadOnlyList<PdfPageTextLine>> GetSelectableLinesAsync(int pageIndex, ILanguage? language = null)
    {
        PdfPageContent pageContent = await GetPageContentAsync(pageIndex);
        ILanguage resolvedLanguage = language ?? LanguageUtilities.GetCurrentInputLanguage();

        if (!pageContent.HasNativeText)
            return await GetOcrLinesAsync(pageContent.RenderedPage, resolvedLanguage);

        if (pageContent.ImageRegions.Count == 0)
            return pageContent.NativeLines;

        List<PdfPageTextLine> combinedLines = [.. pageContent.NativeLines];
        Windows.Foundation.Rect[] nativeRects = [.. pageContent.NativeLines.Select(l => l.SourceRect)];
        IReadOnlyList<PdfPageTextLine> imageOcrLines = await GetOcrLinesAsync(
            pageContent.RenderedPage,
            resolvedLanguage,
            sourceRect => ShouldIncludeOcrLine(sourceRect, pageContent.ImageRegions)
                       && !ShouldIncludeOcrLine(sourceRect, nativeRects));

        combinedLines.AddRange(imageOcrLines);
        return SortLines(combinedLines);
    }

    /// <summary>
    /// Returns individual native words and OCR words from embedded images for table detection.
    /// Bounds are in rendered-page pixel coordinates, independent of the OCR scale.
    /// Empty when the page has no native text (e.g. a scanned page), since callers on
    /// that path already fall back to word-level OCR of the rendered page.
    /// </summary>
    public async Task<IReadOnlyList<PdfPageTextLine>> GetSelectableWordsAsync(int pageIndex, ILanguage? language = null)
    {
        PdfPageContent pageContent = await GetPageContentAsync(pageIndex);
        if (!pageContent.HasNativeText || pageContent.ImageRegions.Count == 0)
            return pageContent.NativeWords;

        ILanguage resolvedLanguage = language ?? LanguageUtilities.GetCurrentInputLanguage();
        using Bitmap bitmap = ImageMethods.BitmapSourceToBitmap(pageContent.RenderedPage);
        // Recognize the page once so overlapping image regions do not duplicate words
        // and all OCR bounds share the rendered page's origin.
        (IOcrLinesWords? ocrResult, double scale) = await OcrEngineUtilities.GetOcrResultFromBitmapAsync(bitmap, resolvedLanguage);
        return CombineNativeAndOcrWords(pageContent.NativeWords, pageContent.ImageRegions, ocrResult, scale);
    }

    public async Task<BitmapSource> RenderPageAsync(int pageIndex)
    {
        PdfPageContent pageContent = await GetPageContentAsync(pageIndex);
        return pageContent.RenderedPage;
    }

    public static async Task<PdfDocumentRenderer> LoadAsync(string filePath)
    {
        if (!IoUtilities.IsPdfFileExtension(Path.GetExtension(filePath)))
            throw new InvalidOperationException("The provided path is not a PDF document.");

        string absolutePath = Path.GetFullPath(filePath);
        StorageFile storageFile = await StorageFile.GetFileFromPathAsync(absolutePath);
        WinPdfDocument renderDocument = await WinPdfDocument.LoadFromFileAsync(storageFile);
        PigPdfDocument textDocument = PigPdfDocument.Open(absolutePath);

        return new PdfDocumentRenderer(absolutePath, renderDocument, textDocument);
    }

    internal static Windows.Foundation.Rect ConvertPdfRectToImageRect(
        PdfRectangle pdfRect,
        double pageWidthPoints,
        double pageHeightPoints,
        double renderedWidth,
        double renderedHeight)
    {
        if (pageWidthPoints <= 0 || pageHeightPoints <= 0 || renderedWidth <= 0 || renderedHeight <= 0)
            return new Windows.Foundation.Rect(0, 0, 0, 0);

        PdfPoint[] points =
        [
            pdfRect.TopLeft,
            pdfRect.TopRight,
            pdfRect.BottomLeft,
            pdfRect.BottomRight
        ];

        List<double> xs = [];
        List<double> ys = [];

        foreach (PdfPoint point in points)
        {
            double x = (double)point.X / pageWidthPoints * renderedWidth;
            double y = (1 - ((double)point.Y / pageHeightPoints)) * renderedHeight;
            xs.Add(x);
            ys.Add(y);
        }

        double left = xs.Min();
        double top = ys.Min();
        double right = xs.Max();
        double bottom = ys.Max();

        return new Windows.Foundation.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    internal static string BuildTextFromLines(
        IEnumerable<PdfPageTextLine> lines,
        bool useParagraphDetection)
    {
        List<PdfPageTextLine> orderedLines = SortLines(lines)
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .ToList();

        if (orderedLines.Count == 0)
            return string.Empty;

        StringBuilder text = new(orderedLines[0].Text);

        for (int i = 1; i < orderedLines.Count; i++)
        {
            PdfPageTextLine previousLine = orderedLines[i - 1];
            PdfPageTextLine currentLine = orderedLines[i];

            if (useParagraphDetection && IsWrappedPdfLine(previousLine, currentLine))
            {
                text.Append(' ');
            }
            else
            {
                text.AppendLine();
            }

            text.Append(currentLine.Text);
        }

        return text.ToString();
    }

    private static bool IsWrappedPdfLine(PdfPageTextLine previousLine, PdfPageTextLine currentLine)
    {
        return IsWrappedPdfLine(
            previousLine.SourceRect.Top,
            previousLine.SourceRect.Height,
            currentLine.SourceRect.Top,
            currentLine.SourceRect.Height);
    }

    internal static bool IsWrappedPdfLine(
        double previousTop,
        double previousHeight,
        double currentTop,
        double currentHeight)
    {
        if (previousHeight <= 0 || currentHeight <= 0)
            return false;

        double minHeight = Math.Min(previousHeight, currentHeight);
        double maxHeight = Math.Max(previousHeight, currentHeight);
        if (maxHeight / minHeight > 1.5)
            return false;

        double verticalAdvance = currentTop - previousTop;
        if (verticalAdvance < minHeight * 0.5)
            return false;

        double gap = verticalAdvance - previousHeight;
        double averageLineHeight = (previousHeight + currentHeight) / 2;
        return gap < averageLineHeight * 1.2;
    }

    internal static IReadOnlyList<PdfPageTextLine> GroupWordsIntoLines(IEnumerable<(Windows.Foundation.Rect SourceRect, string Text)> words)
    {
        List<(Windows.Foundation.Rect SourceRect, string Text)> orderedWords = [.. words
            .Where(word => !string.IsNullOrWhiteSpace(word.Text) && word.SourceRect.Width > 0 && word.SourceRect.Height > 0)
            .OrderBy(word => word.SourceRect.Y)
            .ThenBy(word => word.SourceRect.X)];

        if (orderedWords.Count == 0)
            return [];

        List<List<(Windows.Foundation.Rect SourceRect, string Text)>> rows = [];

        foreach ((Windows.Foundation.Rect SourceRect, string Text) word in orderedWords)
        {
            List<(Windows.Foundation.Rect SourceRect, string Text)>? row = rows.FirstOrDefault(candidate =>
            {
                Windows.Foundation.Rect rowBounds = GetBounds(candidate.Select(item => item.SourceRect));
                double overlap = Math.Min(rowBounds.Bottom, word.SourceRect.Bottom) - Math.Max(rowBounds.Top, word.SourceRect.Top);
                double minHeight = Math.Min(rowBounds.Height, word.SourceRect.Height);
                return minHeight > 0 && overlap >= minHeight * 0.5;
            });

            if (row is null)
            {
                rows.Add([word]);
                continue;
            }

            row.Add(word);
        }

        List<PdfPageTextLine> lines = [];
        foreach (List<(Windows.Foundation.Rect SourceRect, string Text)> row in rows)
        {
            List<(Windows.Foundation.Rect SourceRect, string Text)> orderedRow = [.. row.OrderBy(item => item.SourceRect.X)];
            Windows.Foundation.Rect lineBounds = GetBounds(orderedRow.Select(item => item.SourceRect));
            string text = string.Join(" ", orderedRow.Select(item => item.Text.Trim()));
            lines.Add(new PdfPageTextLine(lineBounds, text, isNativeText: true));
        }

        return SortLines(lines);
    }

    internal static (uint Width, uint Height) GetRenderDimensions(double pageWidth, double pageHeight, double scaleFactor = DefaultRenderScale)
    {
        if (!double.IsFinite(pageWidth) || pageWidth <= 0 || !double.IsFinite(pageHeight) || pageHeight <= 0)
            return (1, 1);

        double scaledWidth = Math.Max(1, pageWidth * scaleFactor);
        double scaledHeight = Math.Max(1, pageHeight * scaleFactor);
        double maxDimension = Math.Max(scaledWidth, scaledHeight);

        if (maxDimension > OcrEngine.MaxImageDimension)
        {
            double scaleDownRatio = OcrEngine.MaxImageDimension / maxDimension;
            scaledWidth *= scaleDownRatio;
            scaledHeight *= scaleDownRatio;
        }

        double pixelCount = scaledWidth * scaledHeight;
        if (pixelCount > MaxRenderPixelCount)
        {
            double scaleDownRatio = Math.Sqrt(MaxRenderPixelCount / pixelCount);
            scaledWidth *= scaleDownRatio;
            scaledHeight *= scaleDownRatio;
        }

        uint width = (uint)Math.Max(1, Math.Round(scaledWidth));
        uint height = (uint)Math.Max(1, Math.Round(scaledHeight));

        if ((ulong)width * height > MaxRenderPixelCount)
        {
            double scaleDownRatio = Math.Sqrt((double)MaxRenderPixelCount / ((double)width * height));
            width = (uint)Math.Max(1, Math.Floor(width * scaleDownRatio));
            height = (uint)Math.Max(1, Math.Floor(height * scaleDownRatio));
        }

        return (width, height);
    }

    internal static bool ShouldIncludeOcrLine(Windows.Foundation.Rect sourceRect, IReadOnlyList<Windows.Foundation.Rect> imageRegions)
    {
        if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
            return false;

        double sourceArea = sourceRect.Width * sourceRect.Height;
        if (sourceArea <= 0)
            return false;

        foreach (Windows.Foundation.Rect imageRegion in imageRegions)
        {
            double intersectionLeft = Math.Max(sourceRect.Left, imageRegion.Left);
            double intersectionTop = Math.Max(sourceRect.Top, imageRegion.Top);
            double intersectionRight = Math.Min(sourceRect.Right, imageRegion.Right);
            double intersectionBottom = Math.Min(sourceRect.Bottom, imageRegion.Bottom);

            double intersectionWidth = Math.Max(0, intersectionRight - intersectionLeft);
            double intersectionHeight = Math.Max(0, intersectionBottom - intersectionTop);
            double intersectionArea = intersectionWidth * intersectionHeight;

            if (intersectionArea / sourceArea >= 0.25)
                return true;
        }

        return false;
    }

    internal static IReadOnlyList<PdfPageTextLine> CombineNativeAndOcrWords(
        IReadOnlyList<PdfPageTextLine> nativeWords,
        IReadOnlyList<Windows.Foundation.Rect> imageRegions,
        IOcrLinesWords? ocrResult,
        double scale)
    {
        if (ocrResult is null || ocrResult.Lines.Length == 0 || imageRegions.Count == 0)
            return nativeWords;

        List<PdfPageTextLine> combinedWords = [.. nativeWords];
        // Native line bounds span column gaps that can contain image-only table cells.
        Windows.Foundation.Rect[] nativeRects = [.. nativeWords.Select(word => word.SourceRect)];

        foreach (IOcrWord ocrWord in ocrResult.Lines.SelectMany(line => line.Words))
        {
            if (string.IsNullOrWhiteSpace(ocrWord.Text))
                continue;

            Windows.Foundation.Rect scaledRect = ocrWord.BoundingBox;
            Windows.Foundation.Rect sourceRect = new(
                scaledRect.X / scale,
                scaledRect.Y / scale,
                scaledRect.Width / scale,
                scaledRect.Height / scale);

            if (!ShouldIncludeOcrLine(sourceRect, imageRegions)
                || ShouldIncludeOcrLine(sourceRect, nativeRects))
                continue;

            combinedWords.Add(new PdfPageTextLine(sourceRect, ocrWord.Text.Trim(), isNativeText: false));
        }

        return SortLines(combinedWords);
    }

    private static PdfPageRenderOptions CreateRenderOptions(WinPdfPage page)
    {
        (uint width, uint height) = GetRenderDimensions(page.Size.Width, page.Size.Height);

        return new PdfPageRenderOptions
        {
            BackgroundColor = new Windows.UI.Color { A = byte.MaxValue, R = byte.MaxValue, G = byte.MaxValue, B = byte.MaxValue },
            BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
            DestinationWidth = width,
            DestinationHeight = height,
            IsIgnoringHighContrast = true
        };
    }

    private static List<Windows.Foundation.Rect> ExtractImageRegions(Page textPage, int renderedWidth, int renderedHeight)
    {
        return [.. textPage.GetImages()
            .Select(image => ConvertPdfRectToImageRect(image.BoundingBox, (double)textPage.Width, (double)textPage.Height, renderedWidth, renderedHeight))
            .Where(rect => rect.Width > 0 && rect.Height > 0)];
    }

    /// <summary>
    /// The page's straight horizontal and vertical lines, in rendered-page pixels: every straight
    /// segment of a stroked path (including the edges of stroked rectangles), and filled
    /// rectangles thin enough to be drawn rules. Curves, diagonals, clipping paths and filled
    /// areas such as cell shading are skipped. Never throws: a page whose paths cannot be read
    /// simply has no lines.
    /// </summary>
    internal static List<TableRulingLine> ExtractRulingLines(Page textPage, double renderedWidth, double renderedHeight)
    {
        List<TableRulingLine> lines = [];
        double pageWidth = (double)textPage.Width;
        double pageHeight = (double)textPage.Height;
        if (pageWidth <= 0 || pageHeight <= 0 || renderedWidth <= 0 || renderedHeight <= 0)
            return lines;

        double scaleX = renderedWidth / pageWidth;
        double scaleY = renderedHeight / pageHeight;
        double straightTolerance = Math.Max(1, 0.5 * scaleX);
        double maximumRuleThickness = 2.5 * Math.Max(scaleX, scaleY);

        (double X, double Y) ToImage(PdfPoint point) => ((double)point.X * scaleX, (pageHeight - (double)point.Y) * scaleY);

        void AddSegment(PdfPoint from, PdfPoint to)
        {
            (double x1, double y1) = ToImage(from);
            (double x2, double y2) = ToImage(to);
            double dx = Math.Abs(x2 - x1);
            double dy = Math.Abs(y2 - y1);

            if (dy <= straightTolerance && dx > dy)
                lines.Add(new TableRulingLine(true, (y1 + y2) / 2, Math.Min(x1, x2), Math.Max(x1, x2)));
            else if (dx <= straightTolerance && dy > dx)
                lines.Add(new TableRulingLine(false, (x1 + x2) / 2, Math.Min(y1, y2), Math.Max(y1, y2)));
        }

        try
        {
            foreach (PdfPath path in textPage.Paths)
            {
                if (path.IsClipping || (!path.IsStroked && !path.IsFilled))
                    continue;

                foreach (PdfSubpath subpath in path)
                {
                    if (path.IsStroked)
                    {
                        PdfPoint? current = null;
                        PdfPoint? start = null;

                        foreach (PdfSubpath.IPathCommand command in subpath.Commands)
                        {
                            switch (command)
                            {
                                case PdfSubpath.Move move:
                                    current = start = move.Location;
                                    break;
                                case PdfSubpath.Line line:
                                    AddSegment(line.From, line.To);
                                    current = line.To;
                                    break;
                                case PdfSubpath.Close when current is PdfPoint closeFrom && start is PdfPoint closeTo:
                                    AddSegment(closeFrom, closeTo);
                                    current = closeTo;
                                    break;
                                case PdfSubpath.BezierCurve curve:
                                    current = curve.EndPoint;
                                    break;
                            }
                        }
                    }

                    if (path.IsFilled && subpath.GetBoundingRectangle() is PdfRectangle box)
                    {
                        double left = (double)box.Left * scaleX;
                        double right = (double)box.Right * scaleX;
                        double top = (pageHeight - (double)box.Top) * scaleY;
                        double bottom = (pageHeight - (double)box.Bottom) * scaleY;
                        double width = right - left;
                        double height = bottom - top;

                        if (height <= maximumRuleThickness && width > height * 4)
                            lines.Add(new TableRulingLine(true, (top + bottom) / 2, left, right));
                        else if (width <= maximumRuleThickness && height > width * 4)
                            lines.Add(new TableRulingLine(false, (left + right) / 2, top, bottom));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not read PDF page paths: {ex.Message}");
            return [];
        }

        return lines;
    }

    private static List<(Windows.Foundation.Rect SourceRect, string Text)> ExtractRawWords(Page textPage, int renderedWidth, int renderedHeight)
    {
        return [.. textPage
            .GetWords(DefaultWordExtractor.Instance)
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .Select(word => (
                SourceRect: ConvertPdfRectToImageRect(word.BoundingBox, (double)textPage.Width, (double)textPage.Height, renderedWidth, renderedHeight),
                Text: word.Text.Trim()))
            .Where(word => word.SourceRect.Width > 0 && word.SourceRect.Height > 0)];
    }

    private static Windows.Foundation.Rect GetBounds(IEnumerable<Windows.Foundation.Rect> rects)
    {
        List<Windows.Foundation.Rect> rectList = [.. rects.Where(rect => rect.Width > 0 && rect.Height > 0)];
        if (rectList.Count == 0)
            return new Windows.Foundation.Rect(0, 0, 0, 0);

        double left = rectList.Min(rect => rect.Left);
        double top = rectList.Min(rect => rect.Top);
        double right = rectList.Max(rect => rect.Right);
        double bottom = rectList.Max(rect => rect.Bottom);

        return new Windows.Foundation.Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private static long EstimateBitmapBytes(BitmapSource bitmap)
    {
        int bitsPerPixel = Math.Max(bitmap.Format.BitsPerPixel, 32);
        return checked((long)bitmap.PixelWidth * bitmap.PixelHeight * bitsPerPixel / 8);
    }

    private async Task<IReadOnlyList<PdfPageTextLine>> GetOcrLinesAsync(
        BitmapSource renderedPage,
        ILanguage language,
        Func<Windows.Foundation.Rect, bool>? sourceRectPredicate = null)
    {
        using Bitmap bitmap = ImageMethods.BitmapSourceToBitmap(renderedPage);
        (IOcrLinesWords? ocrResult, double scale) = await OcrEngineUtilities.GetOcrResultFromBitmapAsync(bitmap, language);
        if (ocrResult is null || ocrResult.Lines.Length == 0)
            return [];

        return ConvertOcrLines(ocrResult, scale, language, sourceRectPredicate);
    }

    private static IReadOnlyList<PdfPageTextLine> ConvertOcrLines(
        IOcrLinesWords ocrResult,
        double scale,
        ILanguage language,
        Func<Windows.Foundation.Rect, bool>? sourceRectPredicate)
    {
        List<PdfPageTextLine> lines = [];
        bool isSpaceJoiningLanguage = language.IsSpaceJoining();

        foreach (IOcrLine ocrLine in ocrResult.Lines)
        {
            StringBuilder textBuilder = new();
            ocrLine.GetTextFromOcrLine(isSpaceJoiningLanguage, textBuilder, language.IsLatinBased());
            textBuilder.RemoveTrailingNewlines();

            string lineText = textBuilder.ToString();
            if (string.IsNullOrWhiteSpace(lineText))
                continue;

            Windows.Foundation.Rect scaledRect = ocrLine.BoundingBox;
            Windows.Foundation.Rect sourceRect = new(
                scaledRect.X / scale,
                scaledRect.Y / scale,
                scaledRect.Width / scale,
                scaledRect.Height / scale);

            if (sourceRectPredicate is not null && !sourceRectPredicate(sourceRect))
                continue;

            lines.Add(new PdfPageTextLine(sourceRect, lineText.Trim(), isNativeText: false));
        }

        return SortLines(lines);
    }

    private static List<PdfPageTextLine> SortLines(IEnumerable<PdfPageTextLine> lines)
    {
        return [.. lines.OrderBy(line => line.SourceRect.Y).ThenBy(line => line.SourceRect.X)];
    }

    private static async Task<BitmapImage> RenderPageBitmapAsync(WinPdfPage page)
    {
        using InMemoryRandomAccessStream renderedStream = new();
        PdfPageRenderOptions renderOptions = CreateRenderOptions(page);

        await page.RenderToStreamAsync(renderedStream, renderOptions);
        renderedStream.Seek(0);

        using Bitmap renderedBitmap = BitmapUtilities.GetBitmapFromIRandomAccessStream(renderedStream);
        return ImageMethods.BitmapToImageSource(renderedBitmap);
    }

    private void RemoveOldestCachedPage()
    {
        if (cacheOrder.First is not LinkedListNode<int> oldest)
            return;

        int pageIndex = oldest.Value;
        cacheOrder.RemoveFirst();
        pageCache.Remove(pageIndex);

        if (pageCacheSizes.Remove(pageIndex, out long pageSizeBytes))
            cachedPageBytes -= pageSizeBytes;
    }

    private void ValidatePageIndex(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, "Page index is outside the document bounds.");
    }
}
