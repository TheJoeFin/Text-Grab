using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Text_Grab.Controls;
using Text_Grab.Models;
using Text_Grab.UndoRedoOperations;
using Text_Grab.Utilities;
using RectangleF = System.Drawing.RectangleF;

namespace Text_Grab.Views;

/// <summary>
/// Table mode's grid editing and, on a PDF page with its own text, cell boxes.
/// <para>
/// On such a page the grid is read from the PDF itself (<see cref="TableGridDetector"/>): from its
/// drawn cell borders when it has them, otherwise from how the text lines up. Each cell then gets
/// one box holding all of its text, wrapped lines and all, so a cell can be read, edited and
/// copied as a whole. The table's text is built from where the boxes sit on that grid.
/// </para>
/// Dividers can be added (Add Row/Column), removed (click one) and reset from the chip on the
/// table's corner, which also says how the grid was found.
/// </summary>
public partial class GrabFrame
{
    /// <summary>A word on the PDF page, in rendered-page pixels.</summary>
    private sealed record PdfTableWord(Windows.Foundation.Rect SourceRect, string Text);

    /// <summary>How far apart (in unscaled canvas units) two grids' lines may be and still be the same grid.</summary>
    private const double SameGridTolerance = 1.5;

    private TableGridDetectionMode tableDetectionMode = TableGridDetectionMode.Auto;
    private bool skipEmptyTableRows = true;

    /// <summary>The page's words while its table is shown as cell boxes; null otherwise.</summary>
    private List<PdfTableWord>? pdfTableWords;
    private IReadOnlyList<TableRulingLine> pdfTableRulingLines = [];
    private TableGridLayout? currentPdfTableLayout;
    private List<List<string>> currentPdfTableRows = [];

    /// <summary>The word boxes the OCR'd table was last laid out from, with the row and column each is in.</summary>
    private List<WordBorderInfo> ocrTableWordInfos = [];

    /// <summary>The grid the current cell boxes were made for, and the content scale it was in.</summary>
    private TableGridLayout? pdfCellBordersLayout;
    private double pdfCellBordersContentScale = 1;

    /// <summary>
    /// What a cell box was generated with: its text, and where it was, with the zoom's scaling
    /// (<see cref="tableOverlayScaleX"/>, <see cref="tableOverlayScaleY"/>) taken out.
    /// </summary>
    private readonly record struct GeneratedPdfCell(string Text, Rect UnscaledBounds);

    /// <summary>Each generated cell box and what it was made with, to tell whether the user changed any.</summary>
    private readonly Dictionary<WordBorder, GeneratedPdfCell> pdfGeneratedCells = [];

    /// <summary>While a table edit is being recorded (<see cref="RecordTableEdit"/>): rebuilt cell boxes join its undo step.</summary>
    private bool isRecordingTableEdit;

    /// <summary>While the frame is laid out after an undo or redo, which put back cell boxes and grid together.</summary>
    private bool isRefreshingAfterUndoRedo;

    /// <summary>
    /// How much zooming a frozen frame has scaled the canvas, across and down, so a table snapshot
    /// taken at another zoom can be scaled to this one.
    /// </summary>
    private double tableOverlayScaleX = 1;
    private double tableOverlayScaleY = 1;

    private bool IsPdfCellModeActive =>
        pdfTableWords is not null
        && _currentPdfPageContent?.HasNativeText is true
        && TableToggleButton.IsChecked is true;

    private double CurrentContentScale => IsFreezeMode ? frozenFrameContentScale : 1;

    private void ClearPdfTableState()
    {
        pdfTableWords = null;
        pdfTableRulingLines = [];
        currentPdfTableLayout = null;
        currentPdfTableRows = [];
        pdfCellBordersLayout = null;
        pdfGeneratedCells.Clear();
    }

    /// <summary>
    /// Draws a native-text PDF page in table mode: one box per table cell, holding the cell's full
    /// text, and one per line for text outside the table.
    /// </summary>
    private async Task DrawPdfCellRectanglesAsync(string searchWord = "")
    {
        if (isDrawing || IsDragOver || _loadedPdfDocument is null || _currentPdfPageContent is null || _currentPdfPageIndex < 0)
            return;

        isDrawing = true;
        IsOcrValid = true;
        windowFrameImageScale = 1;
        ocrResultOfWindow = null;

        if (string.IsNullOrWhiteSpace(searchWord))
            searchWord = SearchBar.SearchText;

        ClearRenderedWordBorders();

        if (frameContentImageSource is not BitmapSource bmpImg)
        {
            isDrawing = false;
            reDrawTimer.Start();
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        SyncRectanglesCanvasSizeToImage();
        isSpaceJoining = CurrentLanguage!.IsSpaceJoining();

        PdfPageContent pageContent = _currentPdfPageContent;
        IReadOnlyList<PdfPageTextLine> pageWords = await _loadedPdfDocument.GetSelectableWordsAsync(_currentPdfPageIndex, CurrentLanguage);
        if (!IsCurrentRedraw)
            return;

        pdfTableWords = [.. pageWords
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .Select(word => new PdfTableWord(word.SourceRect, word.IsNativeText ? word.Text : GetNormalizedOcrWordText(word.Text)))];
        pdfTableRulingLines = pageContent.RulingLines;

        TableGridLayout? layout = ComputePdfTableLayout(dpi);

        using (System.Drawing.Bitmap bmp = ImageMethods.BitmapSourceToBitmap(bmpImg))
        {
            foreach (WordBorder cellBorder in CreatePdfCellBorders(layout, dpi, bmp))
                AddRenderedWordBorder(cellBorder);
        }

        if (DefaultSettings.TryToReadBarcodes)
            TryToReadBarcodes(dpi);

        if (IsWordEditMode)
            EnterEditMode();

        isDrawing = false;
        reSearchTimer.Start();

        if (isTranslationEnabled && WinAiTranslator.IsAvailable())
        {
            translationTimer.Stop();
            translationTimer.Start();
        }
    }

    /// <summary>
    /// The page's grid in canvas coordinates: detected from its words (inside the dragged table
    /// bounds, when there are any) and drawn lines, then with the user's divider edits applied.
    /// </summary>
    private TableGridLayout? ComputePdfTableLayout(DpiScale dpi)
    {
        if (pdfTableWords is null || pdfTableWords.Count == 0)
            return null;

        List<WordBorderInfo> words = [.. pdfTableWords.Select(word => new WordBorderInfo
        {
            Word = word.Text,
            BorderRect = SourceToCanvasRect(word.SourceRect, dpi),
        })];

        RectangleF? appliedBounds = null;
        if (tableBoundsOverride is RectangleF bounds)
        {
            List<WordBorderInfo> wordsInBounds = ResultTable.FilterWordBordersWithinBounds(words, bounds);
            if (wordsInBounds.Count > 0)
            {
                words = wordsInBounds;
                appliedBounds = bounds;
            }
        }

        double contentScale = CurrentContentScale;
        List<TableRulingLine> rulingLines = [.. pdfTableRulingLines.Select(line => line.IsHorizontal
            ? new TableRulingLine(true, line.Position / dpi.DpiScaleY * contentScale, line.Start / dpi.DpiScaleX * contentScale, line.End / dpi.DpiScaleX * contentScale)
            : new TableRulingLine(false, line.Position / dpi.DpiScaleX * contentScale, line.Start / dpi.DpiScaleY * contentScale, line.End / dpi.DpiScaleY * contentScale))];

        TableGridLayout? layout = TableGridDetector.Detect(words, rulingLines, tableDetectionMode);
        if (layout is null)
            return null;

        if (appliedBounds is RectangleF userBounds)
            layout = layout.WithBounds(userBounds);

        List<double> rowSeparators = tableEditState.ApplySeparatorEdits(isRow: true, layout.RowSeparators, layout.Bounds.Top, layout.Bounds.Bottom);
        List<double> columnSeparators = tableEditState.ApplySeparatorEdits(isRow: false, layout.ColumnSeparators, layout.Bounds.Left, layout.Bounds.Right);
        return layout.WithSeparators(rowSeparators, columnSeparators);
    }

    private RectangleF SourceToCanvasRect(Windows.Foundation.Rect sourceRect, DpiScale dpi)
    {
        double contentScale = CurrentContentScale;
        return new RectangleF(
            (float)(sourceRect.X / dpi.DpiScaleX * contentScale),
            (float)(sourceRect.Y / dpi.DpiScaleY * contentScale),
            (float)(sourceRect.Width / dpi.DpiScaleX * contentScale),
            (float)(sourceRect.Height / dpi.DpiScaleY * contentScale));
    }

    /// <summary>
    /// One box per table cell with text, and one per line of text outside the table (or per line
    /// on the whole page when no grid was found). Remembers each box's text and the grid used.
    /// </summary>
    private List<WordBorder> CreatePdfCellBorders(TableGridLayout? layout, DpiScale dpi, System.Drawing.Bitmap bmp)
    {
        pdfGeneratedCells.Clear();
        pdfCellBordersLayout = layout;
        pdfCellBordersContentScale = CurrentContentScale;

        List<WordBorder> borders = [];
        if (pdfTableWords is null)
            return borders;

        List<(RectangleF CanvasRect, PdfTableWord Word)> items = [.. pdfTableWords.Select(word => (SourceToCanvasRect(word.SourceRect, dpi), word))];
        List<(List<(RectangleF CanvasRect, PdfTableWord Word)> Items, int Row, int Column)> groups = [];

        void AddLineGroups(IEnumerable<(RectangleF CanvasRect, PdfTableWord Word)> lineItems)
        {
            foreach (List<(RectangleF CanvasRect, PdfTableWord Word)> line in TableCellTextBuilder.GroupIntoLines(lineItems, item => item.CanvasRect))
                groups.Add((line, -1, -1));
        }

        if (layout is null)
        {
            AddLineGroups(items);
        }
        else
        {
            TableCellAssignment<(RectangleF CanvasRect, PdfTableWord Word)> assignment =
                TableTextBuilder.AssignToCells(layout, items, item => item.CanvasRect);

            AddLineGroups(assignment.Above);
            foreach (KeyValuePair<(int Row, int Column), List<(RectangleF CanvasRect, PdfTableWord Word)>> cell in assignment.Cells
                .OrderBy(cell => cell.Key.Row)
                .ThenBy(cell => cell.Key.Column))
            {
                groups.Add((cell.Value, cell.Key.Row, cell.Key.Column));
            }

            AddLineGroups(assignment.Below);
        }

        string wordSeparator = isSpaceJoining ? " " : string.Empty;
        int lineNumber = 0;

        foreach ((List<(RectangleF CanvasRect, PdfTableWord Word)> groupItems, int row, int column) in groups)
        {
            List<(string Text, Windows.Foundation.Rect SourceRect)> lines = [];
            foreach (List<(RectangleF CanvasRect, PdfTableWord Word)> lineItems in TableCellTextBuilder.GroupIntoLines(groupItems, item => item.CanvasRect))
            {
                string lineText = string.Join(wordSeparator, lineItems.Select(item => item.Word.Text.Trim()));
                if (lineText.Length == 0)
                    continue;

                Windows.Foundation.Rect lineRect = lineItems[0].Word.SourceRect;
                foreach ((_, PdfTableWord word) in lineItems.Skip(1))
                    lineRect.Union(word.SourceRect);

                lines.Add((lineText, lineRect));
            }

            if (lines.Count == 0)
                continue;

            Windows.Foundation.Rect sourceRect = lines[0].SourceRect;
            foreach ((_, Windows.Foundation.Rect lineRect) in lines.Skip(1))
                sourceRect.Union(lineRect);

            SolidColorBrush backgroundBrush = GetPdfCellBackgroundBrush(
                bmp,
                sourceRect,
                ringOffset: Math.Max(2, lines.Min(line => line.SourceRect.Height) * 0.3));

            bool isMultiLine = lines.Count > 1;
            string displayText = string.Join('\n', lines.Select(line => line.Text));
            double displayLineHeight = 0;
            double displayFontSize = 0;

            if (isMultiLine)
            {
                // Space the box's lines like the page's and size its text to the widest line, so
                // the box reads as the cell does. The box holds exactly its lines at that pitch,
                // centered where the page's lines are.
                double firstCenter = lines[0].SourceRect.Y + (lines[0].SourceRect.Height / 2);
                double lastCenter = lines[^1].SourceRect.Y + (lines[^1].SourceRect.Height / 2);
                double linePitch = Math.Max(
                    lines.Max(line => line.SourceRect.Height),
                    (lastCenter - firstCenter) / (lines.Count - 1));
                double boxHeight = linePitch * lines.Count;

                sourceRect = new Windows.Foundation.Rect(
                    sourceRect.X,
                    ((firstCenter + lastCenter) / 2) - (boxHeight / 2),
                    sourceRect.Width,
                    boxHeight);

                displayLineHeight = linePitch / dpi.DpiScaleY;
                displayFontSize = GetFittedCellFontSize(
                    lines.Select(line => line.Text),
                    // Leave room for the text box's own 2px insets so no line wraps.
                    availableWidth: (sourceRect.Width / dpi.DpiScaleX) - 8,
                    maximumFontSize: displayLineHeight * 0.8,
                    dpi);
            }

            WordBorder wordBorder = CreateWordBorderFromSourceRect(
                sourceRect,
                1,
                displayText,
                lineNumber++,
                backgroundBrush,
                dpi,
                1.0,
                0.0,
                0.0,
                displayText,
                keepSingleLineOutput: isMultiLine,
                displayLineHeight: displayLineHeight,
                displayFontSize: displayFontSize);

            if (row >= 0)
            {
                wordBorder.ResultRowID = row;
                wordBorder.ResultColumnID = column;
            }

            pdfGeneratedCells[wordBorder] = new GeneratedPdfCell(wordBorder.DisplayText, GetUnscaledBounds(wordBorder));
            borders.Add(wordBorder);
        }

        return borders;
    }

    /// <summary>
    /// <paramref name="snapshotIndices"/> (indices into <see cref="SnapshotCurrentPageTextElements"/>)
    /// without the PDF table's own cell boxes, so text repeated on every page inside the table, such
    /// as its header row, is kept, while page titles and footers outside it are not.
    /// </summary>
    private HashSet<int> ExceptPdfTableCells(HashSet<int> snapshotIndices)
    {
        if (!IsPdfCellModeActive || pdfCellBordersLayout is not TableGridLayout layout || layout.Bounds.IsEmpty)
            return snapshotIndices;

        return [.. snapshotIndices.Where(index =>
        {
            if (index < 0 || index >= wordBorders.Count)
                return true;

            WordBorder cell = wordBorders[index];
            return !layout.Bounds.Contains(
                (float)(cell.Left + (cell.Width / 2)),
                (float)(cell.Top + (cell.Height / 2)));
        })];
    }

    /// <summary>
    /// The cell's background: the most common color on a ring of points just outside
    /// <paramref name="textRect"/> (rendered-page pixels), so no sample lands on the text itself and
    /// a stray divider line or neighbor is outvoted.
    /// </summary>
    private static SolidColorBrush GetPdfCellBackgroundBrush(System.Drawing.Bitmap bmp, Windows.Foundation.Rect textRect, double ringOffset)
    {
        const int samplesPerEdge = 8;

        double left = textRect.Left - ringOffset;
        double top = textRect.Top - ringOffset;
        double right = textRect.Right + ringOffset;
        double bottom = textRect.Bottom + ringOffset;

        Dictionary<int, int> votes = [];
        void Sample(double x, double y)
        {
            int px = (int)Math.Round(x);
            int py = (int)Math.Round(y);
            if (px < 0 || py < 0 || px >= bmp.Width || py >= bmp.Height)
                return;

            int argb = bmp.GetPixel(px, py).ToArgb();
            votes[argb] = votes.TryGetValue(argb, out int count) ? count + 1 : 1;
        }

        for (int i = 0; i <= samplesPerEdge; i++)
        {
            double t = (double)i / samplesPerEdge;
            double x = left + ((right - left) * t);
            double y = top + ((bottom - top) * t);
            Sample(x, top);
            Sample(x, bottom);
            Sample(left, y);
            Sample(right, y);
        }

        if (votes.Count == 0)
            return new SolidColorBrush(Colors.White);

        System.Drawing.Color color = System.Drawing.Color.FromArgb(votes.MaxBy(vote => vote.Value).Key);
        return new SolidColorBrush(ColorHelper.MediaColorFromDrawingColor(color));
    }

    /// <summary>
    /// The font size (in DIPs, before the content scale) at which the widest of
    /// <paramref name="lines"/> just fits <paramref name="availableWidth"/> in a word box's font,
    /// at most <paramref name="maximumFontSize"/>.
    /// </summary>
    private static double GetFittedCellFontSize(IEnumerable<string> lines, double availableWidth, double maximumFontSize, DpiScale dpi)
    {
        const double referenceSize = 100;
        Typeface typeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

        double widestAtReference = lines
            .Select(line => new FormattedText(
                line,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                referenceSize,
                Brushes.Black,
                dpi.PixelsPerDip).WidthIncludingTrailingWhitespace)
            .DefaultIfEmpty(0)
            .Max();

        if (widestAtReference <= 0 || availableWidth <= 0)
            return Math.Max(1, maximumFontSize);

        double fittedSize = referenceSize * availableWidth / widestAtReference;
        return Math.Max(1, Math.Min(maximumFontSize, fittedSize));
    }

    /// <summary>
    /// Lays out the PDF table for the current grid: rebuilds the cell boxes when the grid changed
    /// and the user has not edited them, works out the rows of text, and draws the grid.
    /// </summary>
    private void TryToPlacePdfTable()
    {
        RemoveTableLines();

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        TableGridLayout? layout = ComputePdfTableLayout(dpi);
        currentPdfTableLayout = layout;
        currentPdfTableRows = [];

        if (layout is null)
        {
            AnalyzedResultTable = null;
            return;
        }

        // After an undo or redo the boxes and the grid were put back together, so they already match.
        if (!isRefreshingAfterUndoRedo
            && !IsSameGrid(layout, CurrentContentScale, pdfCellBordersLayout, pdfCellBordersContentScale)
            && ArePdfCellBordersUnedited())
        {
            RebuildPdfCellBorders(layout, dpi);
        }

        currentPdfTableRows = TableTextBuilder.BuildRows(layout, GetPdfTableTextPieces(), isSpaceJoining, skipEmptyTableRows);

        AnalyzedResultTable = new ResultTable
        {
            BoundingRect = layout.Bounds,
            RowLines = [.. layout.RowSeparators],
            ColumnLines = [.. layout.ColumnSeparators],
        };

        DrawTableOverlay(BuildPdfTableStatusText(layout));
    }

    private bool ArePdfCellBordersUnedited()
    {
        List<WordBorder> textBorders = [.. wordBorders.Where(wordBorder => !wordBorder.IsBarcode)];
        return textBorders.Count == pdfGeneratedCells.Count
            && textBorders.All(wordBorder => pdfGeneratedCells.TryGetValue(wordBorder, out GeneratedPdfCell generated)
                && wordBorder.DisplayText == generated.Text
                && IsSamePlace(GetUnscaledBounds(wordBorder), generated.UnscaledBounds));

        // Moving or resizing a box is an edit too. The tolerance is for rounding as the zoom changes.
        static bool IsSamePlace(Rect a, Rect b) =>
            Math.Abs(a.X - b.X) < 0.5
            && Math.Abs(a.Y - b.Y) < 0.5
            && Math.Abs(a.Width - b.Width) < 0.5
            && Math.Abs(a.Height - b.Height) < 0.5;
    }

    private Rect GetUnscaledBounds(WordBorder wordBorder) => new(
        wordBorder.Left / tableOverlayScaleX,
        wordBorder.Top / tableOverlayScaleY,
        wordBorder.Width / tableOverlayScaleX,
        wordBorder.Height / tableOverlayScaleY);

    /// <summary>
    /// Replaces the cell boxes with ones for <paramref name="layout"/>. Only called while the boxes
    /// are as generated, so nothing the user did is lost. During a table edit the swap is part of
    /// the edit's undo step; otherwise the undo history, which points at the old boxes, is cleared.
    /// </summary>
    private void RebuildPdfCellBorders(TableGridLayout layout, DpiScale dpi)
    {
        if (frameContentImageSource is not BitmapSource bmpImg)
            return;

        List<WordBorder> newBorders;
        using (System.Drawing.Bitmap bmp = ImageMethods.BitmapSourceToBitmap(bmpImg))
            newBorders = CreatePdfCellBorders(layout, dpi, bmp);

        List<WordBorder> oldBorders = [.. wordBorders.Where(wordBorder => !wordBorder.IsBarcode)];
        foreach (WordBorder oldBorder in oldBorders)
        {
            RectanglesCanvas.Children.Remove(oldBorder);
            wordBorders.Remove(oldBorder);
        }

        if (isRecordingTableEdit)
        {
            UndoRedo.InsertUndoRedoOperation(UndoRedoOperation.RemoveWordBorder,
                new GrabFrameOperationArgs()
                {
                    RemovingWordBorders = oldBorders,
                    WordBorders = wordBorders,
                    GrabFrameCanvas = RectanglesCanvas
                });
        }

        foreach (WordBorder newBorder in newBorders)
        {
            wordBorders.Add(newBorder);
            _ = RectanglesCanvas.Children.Add(newBorder);

            if (IsWordEditMode)
                newBorder.EnterEdit();

            if (isRecordingTableEdit)
            {
                UndoRedo.InsertUndoRedoOperation(UndoRedoOperation.AddWordBorder,
                    new GrabFrameOperationArgs()
                    {
                        WordBorder = newBorder,
                        WordBorders = wordBorders,
                        GrabFrameCanvas = RectanglesCanvas
                    });
            }
        }

        if (!isRecordingTableEdit)
            UndoRedo.Reset();

        ResetAutomationPeerChildrenCache(RectanglesCanvas);
        reSearchTimer.Start();
    }

    private static bool IsSameGrid(TableGridLayout? first, double firstScale, TableGridLayout? second, double secondScale)
    {
        if (first is null || second is null)
            return first is null && second is null;

        if (first.RowSeparators.Count != second.RowSeparators.Count
            || first.ColumnSeparators.Count != second.ColumnSeparators.Count)
        {
            return false;
        }

        bool IsClose(double a, double b) => Math.Abs((a / firstScale) - (b / secondScale)) <= SameGridTolerance;

        return IsClose(first.Bounds.Left, second.Bounds.Left)
            && IsClose(first.Bounds.Top, second.Bounds.Top)
            && IsClose(first.Bounds.Right, second.Bounds.Right)
            && IsClose(first.Bounds.Bottom, second.Bounds.Bottom)
            && first.RowSeparators.Zip(second.RowSeparators).All(pair => IsClose(pair.First, pair.Second))
            && first.ColumnSeparators.Zip(second.ColumnSeparators).All(pair => IsClose(pair.First, pair.Second));
    }

    /// <summary>Each text box on the page, where it sits and its text as one table cell.</summary>
    private IEnumerable<(RectangleF Rect, string Text)> GetPdfTableTextPieces() =>
        wordBorders.Where(wordBorder => !wordBorder.IsBarcode)
            .Select(wordBorder => (GetWordBorderRect(wordBorder), GetTableCellText(wordBorder)));

    private static RectangleF GetWordBorderRect(WordBorder wordBorder) =>
        new((float)wordBorder.Left, (float)wordBorder.Top, (float)wordBorder.Width, (float)wordBorder.Height);

    /// <summary>
    /// A box's text as one table cell: the lines of a multi-line box joined the way a reader would
    /// (see <see cref="TableCellTextBuilder.SmartJoinLines"/>), otherwise its text.
    /// </summary>
    private string GetTableCellText(WordBorder wordBorder)
    {
        string displayText = wordBorder.DisplayText ?? string.Empty;
        if (wordBorder.KeepSingleLineOutput && displayText.IndexOfAny(['\r', '\n']) >= 0)
            return TableCellTextBuilder.SmartJoinLines(SplitLines(displayText), isSpaceJoining);

        return wordBorder.Word;
    }

    /// <summary>The text a box shows: its lines, when it shows several, otherwise its text.</summary>
    private static string GetWordBorderDisplayText(WordBorder wordBorder) =>
        wordBorder.KeepSingleLineOutput && !string.IsNullOrEmpty(wordBorder.DisplayText)
            ? wordBorder.DisplayText
            : wordBorder.Word;

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', '\r');

    #region Table overlay, dividers and options

    private void DrawTableOverlay(string statusText)
    {
        RemoveTableLines();

        if (AnalyzedResultTable is null)
            return;

        // Dividers go beneath the word boxes: a press on a word is always the word's, and a
        // divider is clicked in the gap between cells (see TryGetTableDivider).
        RectanglesCanvas.Children.Insert(0, ResultTableRenderer.BuildTableDividers(AnalyzedResultTable));

        Canvas tableLinesCanvas = ResultTableRenderer.BuildTableLines(
            AnalyzedResultTable,
            includeBoundsHandles: true,
            statusText,
            includeDividers: false,
            chipScale: 1 / GetCanvasScreenScale(),
            includeCopyButtons: true,
            canvasSize: new Size(RectanglesCanvas.ActualWidth, RectanglesCanvas.ActualHeight));
        RectanglesCanvas.Children.Add(tableLinesCanvas);
        WireUpTableBoundsHandles(tableLinesCanvas);

        foreach (Border chip in tableLinesCanvas.Children.OfType<Border>()
            .Where(element => Equals(element.Tag, ResultTableRenderer.StatusChipTag)))
        {
            chip.MouseLeftButtonDown += TableStatusChip_MouseLeftButtonDown;
        }

        foreach (Button copyButton in tableLinesCanvas.Children.OfType<Button>()
            .Where(button => button.Tag is TableCopyTarget))
        {
            copyButton.Click += TableCopyButton_Click;
        }
    }

    private void TableCopyButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (sender is not Button { Tag: TableCopyTarget target } button)
            return;

        List<List<string>> rows = GetTableCopyRows(target);
        if (rows.All(row => row.All(string.IsNullOrWhiteSpace)))
            return;

        if (TryCopyTableToClipboard(rows))
            ResultTableRenderer.ShowCopied(button);
    }

    private void CopyTableMenuItem_Click(object sender, RoutedEventArgs e)
    {
        List<List<string>> rows = [.. GetTableGridRows().Select(row => row.Cells)];
        if (rows.All(row => row.All(string.IsNullOrWhiteSpace)))
            return;

        _ = TryCopyTableToClipboard(rows);
    }

    /// <summary>
    /// One row or column of the table as a table of its own: a row is one row of cells, a column
    /// one cell per row. Rows the table's text leaves out (rows without text) are left out here too.
    /// </summary>
    private List<List<string>> GetTableCopyRows(TableCopyTarget target)
    {
        List<(int GridRow, List<string> Cells)> gridRows = GetTableGridRows();

        if (target.IsRow)
            return [.. gridRows.Where(row => row.GridRow == target.Index).Select(row => row.Cells)];

        return [.. gridRows.Select(row => new List<string>
        {
            target.Index < row.Cells.Count ? row.Cells[target.Index] : string.Empty,
        })];
    }

    /// <summary>
    /// The rows of the table's text, each with the grid row it is and one cell per column. Text
    /// outside the grid is left out.
    /// </summary>
    private List<(int GridRow, List<string> Cells)> GetTableGridRows()
    {
        if (IsPdfCellModeActive)
        {
            if (currentPdfTableLayout is not TableGridLayout layout)
                return [];

            return [.. TableTextBuilder.BuildGridRows(layout, GetPdfTableTextPieces(), isSpaceJoining)
                .Select((cells, gridRow) => (gridRow, cells))
                .Where(row => !skipEmptyTableRows || row.cells.Any(cell => !string.IsNullOrWhiteSpace(cell)))];
        }

        if (AnalyzedResultTable is not ResultTable table)
            return [];

        int columnCount = table.ColumnLines.Count + 1;
        return [.. ResultTable.GetCellsFromTabledWordBorders(ocrTableWordInfos)
            .Select(row =>
            {
                List<string> cells = row.Value;
                while (cells.Count < columnCount)
                    cells.Add(string.Empty);

                return (row.Key, cells);
            })];
    }

    /// <summary>Puts the rows on the clipboard as tab-separated text and as an HTML table.</summary>
    private static bool TryCopyTableToClipboard(List<List<string>> rows)
    {
        try
        {
            DataObject dataObject = new();
            dataObject.SetText(TableTextBuilder.ToTabSeparatedText(rows));
            dataObject.SetData(DataFormats.Html, CfHtmlTableUtilities.BuildCfHtmlTable(rows));
            Clipboard.SetDataObject(dataObject, true);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Copying a table row or column failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>How many window DIPs one canvas unit covers right now (the frame's fit and zoom).</summary>
    private double GetCanvasScreenScale()
    {
        try
        {
            if (!RectanglesCanvas.IsVisible || !IsAncestorOf(RectanglesCanvas))
                return 1;

            GeneralTransform toWindow = RectanglesCanvas.TransformToAncestor(this);
            Point origin = toWindow.Transform(new Point(0, 0));
            Point unit = toWindow.Transform(new Point(100, 0));
            double scale = (unit.X - origin.X) / 100;
            return double.IsFinite(scale) && scale > 0.05 ? scale : 1;
        }
        catch (InvalidOperationException)
        {
            return 1;
        }
    }

    private string BuildPdfTableStatusText(TableGridLayout layout)
    {
        string status = $"{layout.ColumnCount} cols × {currentPdfTableRows.Count} rows · {DescribeGridSource(layout)}";
        return HasTableGridEdits ? $"{status} · edited" : status;
    }

    private string BuildOcrTableStatusText()
    {
        if (AnalyzedResultTable is null)
            return string.Empty;

        string status = $"{AnalyzedResultTable.ColumnLines.Count + 1} cols × {AnalyzedResultTable.RowLines.Count + 1} rows";
        return HasTableGridEdits ? $"{status} · edited" : status;
    }

    private bool HasTableGridEdits => tableEditState.HasSeparatorEdits || tableBoundsOverride is not null;

    private static string DescribeGridSource(TableGridLayout layout)
    {
        return (layout.RowSource, layout.ColumnSource) switch
        {
            (TableGridSource.RulingLines, TableGridSource.RulingLines) => "from the PDF's lines",
            (TableGridSource.RulingLines, _) => "rows from the PDF's lines",
            _ when layout.RulingLinesUnavailable => "no PDF lines, from text alignment",
            _ => "from text alignment",
        };
    }

    /// <summary>The divider a left press landed on, and where; a release there without a drag removes it.</summary>
    private (TableDividerInfo Divider, Point PressPoint)? pendingTableDividerClick;

    /// <summary>The divider <paramref name="originalSource"/> is part of, if any.</summary>
    private static TableDividerInfo? TryGetTableDivider(object? originalSource)
    {
        for (DependencyObject? element = originalSource as DependencyObject;
            element is not null;
            element = VisualTreeHelper.GetParent(element))
        {
            if (element is FrameworkElement { Tag: TableDividerInfo divider })
                return divider;

            if (element is WordBorder or Window)
                return null;
        }

        return null;
    }

    /// <summary>Notes a left press on a divider; called from the canvas's mouse-down.</summary>
    private void NoteTableDividerPress(MouseButtonEventArgs e)
    {
        pendingTableDividerClick = null;

        if (tableEditState.IsPlacementActive
            || e.ChangedButton != MouseButton.Left
            || IsCtrlDown
            || TryGetTableDivider(e.OriginalSource) is not TableDividerInfo divider)
        {
            return;
        }

        pendingTableDividerClick = (divider, e.GetPosition(RectanglesCanvas));
    }

    /// <summary>
    /// On the canvas's mouse-up: when the press was on a divider and the pointer did not move
    /// (a click, not a drag-select), removes that divider. Returns true when it did.
    /// </summary>
    private bool TryCompleteTableDividerClick(MouseButtonEventArgs e)
    {
        if (pendingTableDividerClick is not (TableDividerInfo divider, Point pressPoint))
            return false;

        pendingTableDividerClick = null;

        if (e.ChangedButton != MouseButton.Left || tableEditState.IsPlacementActive || IsCtrlDown)
            return false;

        Point releasePoint = e.GetPosition(RectanglesCanvas);
        if (Math.Abs(releasePoint.X - pressPoint.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(releasePoint.Y - pressPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            return false;
        }

        return RecordTableEdit(() =>
        {
            if (!tableEditState.RemoveSeparator(divider.IsRow, divider.Position))
                return false;

            // Freeze after the edit: the divider's position is in the canvas as it is now.
            FreezeFrameForWordEditing();
            return true;
        });
    }

    private void TableStatusChip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement chip)
            return;

        e.Handled = true;

        ContextMenu menu = CreateTableOptionsMenu();
        menu.PlacementTarget = chip;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu CreateTableOptionsMenu()
    {
        ContextMenu menu = new();

        MenuItem copyTableItem = new()
        {
            Header = "Copy Table",
            ToolTip = "Copy the table's cells, to paste as a table",
        };
        copyTableItem.Click += CopyTableMenuItem_Click;
        menu.Items.Add(copyTableItem);
        menu.Items.Add(new Separator());

        if (IsPdfCellModeActive)
        {
            menu.Items.Add(new MenuItem { Header = "Find the grid from", IsEnabled = false });
            menu.Items.Add(CreateDetectionModeMenuItem("Automatic", TableGridDetectionMode.Auto, "The PDF's table lines when it has them, otherwise how the text lines up"));
            menu.Items.Add(CreateDetectionModeMenuItem("PDF Lines", TableGridDetectionMode.RulingLines, "The cell borders drawn in the PDF"));
            menu.Items.Add(CreateDetectionModeMenuItem("Text Alignment", TableGridDetectionMode.TextAlignment, "Gaps between columns and rows of text"));
            menu.Items.Add(new Separator());

            MenuItem skipEmptyRowsItem = new()
            {
                Header = "Skip Empty Rows",
                IsCheckable = true,
                IsChecked = skipEmptyTableRows,
            };
            skipEmptyRowsItem.Click += SkipEmptyTableRowsMenuItem_Click;
            menu.Items.Add(skipEmptyRowsItem);
            menu.Items.Add(new Separator());
        }

        MenuItem addRowItem = new() { Header = "Add Row Divider" };
        addRowItem.Click += AddTableRowMenuItem_Click;
        menu.Items.Add(addRowItem);

        MenuItem addColumnItem = new() { Header = "Add Column Divider" };
        addColumnItem.Click += AddTableColumnMenuItem_Click;
        menu.Items.Add(addColumnItem);

        MenuItem resetItem = new() { Header = "Reset Dividers", IsEnabled = HasTableGridEdits };
        resetItem.Click += ResetTableDividersMenuItem_Click;
        menu.Items.Add(resetItem);

        MenuItem mergeItem = new()
        {
            Header = "Merge Words into Cells",
            IsEnabled = GetTableCellsToMerge().Count > 0,
            ToolTip = "Join the boxes that share a cell into one box per cell",
        };
        mergeItem.Click += MergeWordsIntoCellsMenuItem_Click;
        menu.Items.Add(mergeItem);

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Tip: click a divider to remove it", IsEnabled = false });

        return menu;
    }

    private MenuItem CreateDetectionModeMenuItem(string header, TableGridDetectionMode mode, string toolTip)
    {
        MenuItem item = new()
        {
            Header = header,
            IsCheckable = true,
            IsChecked = tableDetectionMode == mode,
            Tag = mode,
            ToolTip = toolTip,
        };
        item.Click += TableGridSourceMenuItem_Click;
        return item;
    }

    private void TableGridSourceMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: var tag })
            return;

        TableGridDetectionMode mode = tag switch
        {
            TableGridDetectionMode value => value,
            string text when Enum.TryParse(text, out TableGridDetectionMode parsed) => parsed,
            _ => tableDetectionMode,
        };

        if (mode == tableDetectionMode)
        {
            // Re-check the item a checkable menu item just unchecked.
            UpdateTableEditingUiState();
            return;
        }

        _ = RecordTableEdit(() =>
        {
            tableDetectionMode = mode;

            // Removed dividers name positions in the old grid; dividers the user placed still apply.
            tableEditState.ClearRemovedSeparators();
            return true;
        });

        // The chip names the source the grid came from; say why it isn't the one just picked.
        if (IsPdfCellModeActive && currentPdfTableLayout is { RulingLinesUnavailable: true })
            ShowFrameMessage("No table lines in this PDF form a grid, so the text alignment is used.");
    }

    private void SkipEmptyTableRowsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        bool skipEmptyRows = !skipEmptyTableRows;
        _ = RecordTableEdit(() =>
        {
            skipEmptyTableRows = skipEmptyRows;
            return true;
        });
    }

    private void ResetTableDividersMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _ = RecordTableEdit(() =>
        {
            CancelTablePlacement(clearManualSeparators: true);
            return true;
        });
    }

    private void MergeWordsIntoCellsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        List<List<WordBorder>> cellsToMerge = GetTableCellsToMerge();
        if (cellsToMerge.Count == 0)
        {
            ShowFrameMessage("Each cell already has one box.");
            return;
        }

        FreezeFrameForWordEditing();
        ShouldSaveOnClose = true;
        hasUnsavedWordEdits = true;

        UndoRedo.StartTransaction();
        foreach (List<WordBorder> cellBorders in cellsToMerge)
            MergeWordBordersCore(cellBorders);
        UndoRedo.EndTransaction();

        UpdateFrameText();
        reSearchTimer.Start();
    }

    /// <summary>The boxes of each table cell that holds more than one.</summary>
    private List<List<WordBorder>> GetTableCellsToMerge()
    {
        if (TableToggleButton.IsChecked is not true || AnalyzedResultTable is not ResultTable table)
            return [];

        TableGridLayout layout = new()
        {
            Bounds = table.BoundingRect,
            RowSeparators = table.RowLines,
            ColumnSeparators = table.ColumnLines,
        };

        return [.. TableTextBuilder.AssignToCells(
                layout,
                wordBorders.Where(wordBorder => !wordBorder.IsBarcode),
                GetWordBorderRect)
            .Cells.Values
            .Where(cellBorders => cellBorders.Count > 1)];
    }

    #endregion Table overlay, dividers and options

    #region Undo and redo of table edits

    /// <summary>
    /// Everything a table edit can change, so the edit can be undone and redone as one step: the
    /// dividers placed and removed, the dragged bounds, how the grid is found, whether empty rows
    /// are skipped and, on a PDF page, which grid the cell boxes were made for. Positions are in
    /// canvas units at the zoom <see cref="OverlayScaleX"/> and <see cref="OverlayScaleY"/> record.
    /// </summary>
    private sealed record TableEditSnapshot(
        GrabFrameTableSeparators Separators,
        RectangleF? BoundsOverride,
        TableGridDetectionMode DetectionMode,
        bool SkipEmptyRows,
        double OverlayScaleX,
        double OverlayScaleY,
        TableGridLayout? PdfCellBordersLayout,
        double PdfCellBordersContentScale,
        IReadOnlyDictionary<WordBorder, GeneratedPdfCell> PdfGeneratedCells)
    {
        /// <summary>Whether <paramref name="other"/> leaves the table as this one does.</summary>
        public bool IsSameTable(TableEditSnapshot other) =>
            Separators.Equals(other.Separators)
            && BoundsOverride == other.BoundsOverride
            && DetectionMode == other.DetectionMode
            && SkipEmptyRows == other.SkipEmptyRows
            && ReferenceEquals(PdfCellBordersLayout, other.PdfCellBordersLayout);
    }

    private TableEditSnapshot CaptureTableEditSnapshot() => new(
        tableEditState.CaptureSeparators(),
        tableBoundsOverride,
        tableDetectionMode,
        skipEmptyTableRows,
        tableOverlayScaleX,
        tableOverlayScaleY,
        pdfCellBordersLayout,
        pdfCellBordersContentScale,
        new Dictionary<WordBorder, GeneratedPdfCell>(pdfGeneratedCells));

    /// <summary>
    /// Puts the table back as <paramref name="snapshot"/> had it. Runs in the middle of an undo or
    /// redo, so it only sets values; <see cref="ApplyUndoOrRedo"/> lays the table out afterwards.
    /// </summary>
    private void ApplyTableEditSnapshot(TableEditSnapshot snapshot)
    {
        // Zooming a frozen frame scales the dividers and bounds in place; a snapshot taken at
        // another zoom is scaled the same way.
        double columnScale = tableOverlayScaleX / snapshot.OverlayScaleX;
        double rowScale = tableOverlayScaleY / snapshot.OverlayScaleY;
        bool isRescaled = Math.Abs(columnScale - 1) > 0.0001 || Math.Abs(rowScale - 1) > 0.0001;

        tableEditState.RestoreSeparators(isRescaled
            ? snapshot.Separators.Scale(rowScale, columnScale)
            : snapshot.Separators);

        tableBoundsOverride = isRescaled && snapshot.BoundsOverride is RectangleF bounds
            ? new RectangleF(
                (float)(bounds.X * columnScale),
                (float)(bounds.Y * rowScale),
                (float)(bounds.Width * columnScale),
                (float)(bounds.Height * rowScale))
            : snapshot.BoundsOverride;

        tableDetectionMode = snapshot.DetectionMode;
        skipEmptyTableRows = snapshot.SkipEmptyRows;

        pdfCellBordersLayout = snapshot.PdfCellBordersLayout;
        pdfCellBordersContentScale = snapshot.PdfCellBordersContentScale;
        pdfGeneratedCells.Clear();
        foreach ((WordBorder cellBorder, GeneratedPdfCell generated) in snapshot.PdfGeneratedCells)
            pdfGeneratedCells[cellBorder] = generated;
    }

    /// <summary>
    /// Makes a table edit one undo step: runs <paramref name="edit"/>, lays the table out again
    /// and records what changed, cell boxes rebuilt for the new grid included. Returns false when
    /// <paramref name="edit"/> did nothing (it returned false).
    /// </summary>
    private bool RecordTableEdit(Func<bool> edit)
    {
        // Close steps recorded outside a transaction (a redraw's new boxes) so undoing this edit
        // doesn't undo them too.
        UndoRedo.EndTransaction();
        UndoRedo.StartTransaction();

        TableEditSnapshot before = CaptureTableEditSnapshot();

        isRecordingTableEdit = true;
        try
        {
            if (!edit())
                return false;

            UpdateFrameText();
        }
        finally
        {
            isRecordingTableEdit = false;
        }

        RecordTableEditStep(before);
        UndoRedo.EndTransaction();
        UpdateTableEditingUiState();
        return true;
    }

    /// <summary>
    /// Adds the table's change since <paramref name="before"/> to the current transaction, if it
    /// changed. Taken after the table is laid out, which can tidy the dividers.
    /// </summary>
    private void RecordTableEditStep(TableEditSnapshot before)
    {
        TableEditSnapshot after = CaptureTableEditSnapshot();
        if (!before.IsSameTable(after))
            UndoRedo.InsertStateChange(before, after, ApplyTableEditSnapshot);
    }

    #endregion Undo and redo of table edits

    #region Merging

    /// <summary>
    /// Replaces <paramref name="borders"/> with one box covering them. Its text reads the boxes
    /// line by line, left to right; in table mode the lines are joined as one cell's text (see
    /// <see cref="TableCellTextBuilder.SmartJoinLines"/>), otherwise each stays on its own line.
    /// Records undo steps; the caller wraps them in a transaction.
    /// </summary>
    private WordBorder? MergeWordBordersCore(List<WordBorder> borders)
    {
        if (borders.Count < 2)
            return null;

        double left = borders.Min(wordBorder => wordBorder.Left);
        double top = borders.Min(wordBorder => wordBorder.Top);
        double right = borders.Max(wordBorder => wordBorder.Right);
        double bottom = borders.Max(wordBorder => wordBorder.Bottom);

        string wordSeparator = isSpaceJoining ? " " : string.Empty;
        List<string> lineTexts = [.. TableCellTextBuilder.GroupIntoLines(borders, GetWordBorderRect)
            .Select(line => string.Join(wordSeparator, line.Select(wordBorder => GetWordBorderDisplayText(wordBorder).Trim())))
            .Where(text => text.Length > 0)];

        SolidColorBrush backgroundBrush = borders
            .OrderBy(wordBorder => wordBorder.Top)
            .ThenBy(wordBorder => wordBorder.Left)
            .First()
            .MatchingBackground;

        foreach (WordBorder wordBorder in borders)
        {
            RectanglesCanvas.Children.Remove(wordBorder);
            wordBorders.Remove(wordBorder);
        }

        UndoRedo.InsertUndoRedoOperation(UndoRedoOperation.RemoveWordBorder,
            new GrabFrameOperationArgs()
            {
                RemovingWordBorders = borders,
                WordBorders = wordBorders,
                GrabFrameCanvas = RectanglesCanvas
            });

        WordBorder mergedBorder = new()
        {
            Width = right - left,
            Height = bottom - top,
            OwnerGrabFrame = this,
            Top = top,
            Left = left,
            LineNumber = borders.Min(wordBorder => wordBorder.LineNumber),
            MatchingBackground = backgroundBrush,
        };

        string displayText = string.Join('\n', lineTexts);
        int displayLineCount = SplitLines(displayText).Length;
        bool isTableMode = TableToggleButton.IsChecked is true;

        if (isTableMode && displayLineCount > 1)
        {
            // Show the lines as they sat; the cell's text joins them (GetTableCellText).
            mergedBorder.KeepSingleLineOutput = true;
            mergedBorder.DisplayLineHeight = (bottom - top) / displayLineCount;
            mergedBorder.DisplayText = displayText;
        }
        else
        {
            mergedBorder.Word = isTableMode
                ? TableCellTextBuilder.SmartJoinLines(lineTexts, isSpaceJoining)
                : string.Join(Environment.NewLine, lineTexts.SelectMany(SplitLines));
        }

        wordBorders.Add(mergedBorder);
        _ = RectanglesCanvas.Children.Add(mergedBorder);

        UndoRedo.InsertUndoRedoOperation(UndoRedoOperation.AddWordBorder,
            new GrabFrameOperationArgs()
            {
                WordBorder = mergedBorder,
                WordBorders = wordBorders,
                GrabFrameCanvas = RectanglesCanvas
            });

        return mergedBorder;
    }

    #endregion Merging
}
