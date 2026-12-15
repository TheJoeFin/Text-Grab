using System.Drawing;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Tests;

/// <summary>
/// The demo table PDF (a slide with a ruled 3-column table, two lines of text in each Process
/// cell) read the way Grab Frame's table mode reads it, at several display scales.
/// </summary>
public class PdfTableDetectionTests
{
    private const string DemoTablePdf = @"TextFiles\demo-table.pdf";

    private static readonly string[][] ExpectedDemoTableRows =
    [
        ["Severity", "Process", "Response Time"],
        ["Level 1", "1. Alex Morgan alerts the on-call lead; 2. Priya Shah opens an incident ticket.\n3. Jordan Lee coordinates triage and posts an immediate status update.", "Less than 1hr"],
        ["Level 2", "1. Taylor Brooks reviews impact; 2. Casey Nguyen assigns an owner.\n3. Morgan Ellis confirms priority and sends an initial update.", "1 – 2 hrs"],
        ["Level 3", "1. Jamie Patel collects logs; 2. Riley Chen reproduces the issue.\n3. Avery Wilson documents findings and recommends next steps.", "2-6 hrs"],
        ["Level 4", "1. Sam Rivera reviews the request; 2. Drew Parker schedules work.\n3. Quinn Foster confirms the plan and notifies stakeholders.", "1 day"],
        ["Level 5", "1. Harper Reed logs the item; 2. Cameron Blake groups related requests.\n3. Skyler James adds it to the maintenance queue and shares timing.", "2 – 3 days"],
        ["Level 6", "1. Robin Hayes records the request; 2. Devon Price checks completeness.\n3. Leslie Kim assigns routine follow-up and closes the intake step.", "5 days"],
    ];

    [WpfFact]
    public async Task GetPageContentAsync_ReadsTableRulingLines()
    {
        PdfPageContent pageContent = await LoadDemoTablePageAsync();

        // Ten row borders across the table and four column borders, at the least.
        Assert.True(pageContent.RulingLines.Count(line => line.IsHorizontal) >= 9);
        Assert.True(pageContent.RulingLines.Count(line => !line.IsHorizontal) >= 4);
        Assert.All(pageContent.RulingLines, line => Assert.True(line.End >= line.Start));
    }

    [WpfTheory]
    [InlineData(1.0, TableGridDetectionMode.Auto)]
    [InlineData(1.25, TableGridDetectionMode.Auto)]
    [InlineData(1.5, TableGridDetectionMode.Auto)]
    [InlineData(2.0, TableGridDetectionMode.Auto)]
    [InlineData(1.0, TableGridDetectionMode.TextAlignment)]
    [InlineData(1.5, TableGridDetectionMode.TextAlignment)]
    [InlineData(2.0, TableGridDetectionMode.TextAlignment)]
    public async Task DemoTable_ReadsEveryCellWhole_AtAnyDisplayScale(double displayScale, TableGridDetectionMode mode)
    {
        PdfPageContent pageContent = await LoadDemoTablePageAsync();

        // Grab Frame works in display units: rendered-page pixels divided by the display scale.
        List<WordBorderInfo> words = [.. pageContent.NativeWords.Select(word => new WordBorderInfo
        {
            Word = word.Text,
            BorderRect = new RectangleF(
                (float)(word.SourceRect.X / displayScale),
                (float)(word.SourceRect.Y / displayScale),
                (float)(word.SourceRect.Width / displayScale),
                (float)(word.SourceRect.Height / displayScale)),
        })];
        List<TableRulingLine> rulingLines = [.. pageContent.RulingLines.Select(line =>
            new TableRulingLine(line.IsHorizontal, line.Position / displayScale, line.Start / displayScale, line.End / displayScale))];

        TableGridLayout? layout = TableGridDetector.Detect(words, rulingLines, mode);

        Assert.NotNull(layout);
        TableGridSource expectedSource = mode == TableGridDetectionMode.Auto
            ? TableGridSource.RulingLines
            : TableGridSource.TextAlignment;
        Assert.Equal(expectedSource, layout.ColumnSource);

        List<List<string>> rows = TableTextBuilder.BuildRows(
            layout,
            words.Select(word => (word.BorderRect, word.Word)),
            isSpaceJoining: true,
            skipEmptyRows: true);

        Assert.Equal(ExpectedDemoTableRows.Length, rows.Count);
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            Assert.Equal(ExpectedDemoTableRows[rowIndex], rows[rowIndex]);
    }

    [WpfFact]
    public async Task DemoTable_TextOpensInSpreadsheetWithEveryCellWhole()
    {
        PdfPageContent pageContent = await LoadDemoTablePageAsync();
        List<WordBorderInfo> words = [.. pageContent.NativeWords.Select(word => new WordBorderInfo
        {
            Word = word.Text,
            BorderRect = new RectangleF((float)word.SourceRect.X, (float)word.SourceRect.Y, (float)word.SourceRect.Width, (float)word.SourceRect.Height),
        })];
        TableGridLayout? layout = TableGridDetector.Detect(words, pageContent.RulingLines);
        Assert.NotNull(layout);
        string tableText = TableTextBuilder.ToTabSeparatedText(
            TableTextBuilder.BuildRows(layout, words.Select(word => (word.BorderRect, word.Word)), true, skipEmptyRows: true));

        // The same parse the Edit Text Window's spreadsheet runs on text it is given.
        EditTextTableDocument document = EditTextTableDocument.CreateFromText(tableText);

        Assert.Equal(ExpectedDemoTableRows.Length, document.RowCount);
        for (int rowIndex = 0; rowIndex < ExpectedDemoTableRows.Length; rowIndex++)
            Assert.Equal(ExpectedDemoTableRows[rowIndex], document.Rows[rowIndex].Take(3));

        // And the paste parser, used when a grab is inserted into an open spreadsheet.
        List<string[]> pastedRows = EditTextTableDocument.ParseTabSeparatedRows(tableText);
        Assert.Equal(ExpectedDemoTableRows, pastedRows);
    }

    [WpfFact]
    public async Task DemoTable_EmptyLastRowIsKeptWhenNotSkipped()
    {
        PdfPageContent pageContent = await LoadDemoTablePageAsync();
        List<WordBorderInfo> words = [.. pageContent.NativeWords.Select(word => new WordBorderInfo
        {
            Word = word.Text,
            BorderRect = new RectangleF((float)word.SourceRect.X, (float)word.SourceRect.Y, (float)word.SourceRect.Width, (float)word.SourceRect.Height),
        })];

        TableGridLayout? layout = TableGridDetector.Detect(words, pageContent.RulingLines);
        Assert.NotNull(layout);

        List<List<string>> rows = TableTextBuilder.BuildRows(layout, words.Select(word => (word.BorderRect, word.Word)), true, skipEmptyRows: false);

        Assert.Equal(ExpectedDemoTableRows.Length + 1, rows.Count);
        Assert.All(rows[^1], cell => Assert.Equal(string.Empty, cell));
    }

    private static async Task<PdfPageContent> LoadDemoTablePageAsync()
    {
        string pdfPath = FileUtilities.GetPathToLocalFile(DemoTablePdf);
        using PdfDocumentRenderer pdfDocument = await PdfDocumentRenderer.LoadAsync(pdfPath);
        return await pdfDocument.GetPageContentAsync(pageIndex: 0);
    }
}
