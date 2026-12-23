using System.Reflection;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Utilities;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>
/// A table grab sizes the spreadsheet's columns to it, so long multi-line cells (a PDF table's
/// process steps, say) are not cut off at the default column width.
/// </summary>
public class EditTextWindowSpreadsheetAutoFitTests
{
    private const double DefaultColumnWidth = 120;

    private const string TableText =
        "Severity\tProcess\tResponse Time\r\n"
        + "Level 1\t\"1. Alex Morgan alerts the on-call lead; 2. Priya Shah opens an incident ticket.\n"
        + "3. Jordan Lee coordinates triage and posts an immediate status update.\"\tLess than 1hr\r\n";

    private static EditTextTableDocument TableDocument(EditTextWindow window)
        => Assert.IsType<EditTextTableDocument>(typeof(EditTextWindow)
            .GetField("tableDocument", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(window));

    [WpfFact]
    public void TableGrabIntoATextModeWindow_IsFittedWhenTheWindowSwitchesToSpreadsheetMode()
    {
        EditTextWindow window = CreateWindow(string.Empty);

        OutputUtilities.HandleTextFromOcr(TableText, isSingleLine: false, isTable: true, RawTextBox(window));
        DoEvents();
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        EditTextTableDocument document = TableDocument(window);
        Assert.Equal("Less than 1hr", document.Rows[1][2]);

        double processWidth = Assert.NotNull(document.ColumnWidths[1]);
        Assert.InRange(processWidth, DefaultColumnWidth + 1, 400);
        Assert.True(document.IsCellWrapped(1, 1));
        Assert.Contains('\n', document.Rows[1][1]);
    }

    [WpfFact]
    public void OneColumnTableGrab_KeepsItsCells()
    {
        string text = TableTextBuilder.ToTabSeparatedText([["Steps"], ["1. First, then\n2. Second"], ["\"Quoted\""]]);
        EditTextWindow window = CreateWindow(text);

        window.RequestSpreadsheetAutoFit();
        window.EnterSpreadsheetMode(isTextATable: true);
        DoEvents();

        EditTextTableDocument document = TableDocument(window);
        Assert.Equal(3, document.RowCount);
        Assert.Equal("1. First, then\n2. Second", document.Rows[1][0]);
        Assert.Equal("\"Quoted\"", document.Rows[2][0]);
        Assert.True(document.IsCellWrapped(1, 0));
    }

    [WpfFact]
    public void OneColumnTableGrabIntoATextModeWindow_KeepsItsCellsInTheSpreadsheet()
    {
        EditTextWindow window = CreateWindow(string.Empty);

        OutputUtilities.HandleTextFromOcr("Steps\r\n\"1. First\n2. Second\"", isSingleLine: false, isTable: true, RawTextBox(window));
        DoEvents();
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        Assert.Equal("1. First\n2. Second", TableDocument(window).Rows[1][0]);
    }

    [WpfFact]
    public void QuotedCellGrabbedIntoATextModeWindow_ReadsBackAmongLinesInQuotes()
    {
        EditTextWindow window = CreateWindow("\"No way.\"\r\n");
        RawTextBox(window).Select(RawTextBox(window).Text.Length, 0);

        string tableText = TableTextBuilder.ToTabSeparatedText([["\"Quoted\""], ["Plain"]]);
        OutputUtilities.HandleTextFromOcr(tableText, isSingleLine: false, isTable: true, RawTextBox(window));
        DoEvents();
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        Assert.Equal(["\"No way.\"", "\"Quoted\"", "Plain"], TableDocument(window).Rows.Take(3).Select(row => row[0]));
    }

    [WpfFact]
    public void LiveGrab_UnwrapsACellThatGotShorter()
    {
        EditTextWindow window = CreateWindow(string.Empty);
        SwitchMode(window, EtwEditorMode.Spreadsheet);
        SpreadsheetLiveBlock block = new();

        Assert.True(window.UpdateLiveGrabInSpreadsheet(block, "Steps\t\"1. First\n2. Second\"", null, isTable: true));
        Assert.True(TableDocument(window).IsCellWrapped(0, 1));

        Assert.True(window.UpdateLiveGrabInSpreadsheet(block, "Steps\tFirst", null, isTable: true));
        DoEvents();
        Assert.False(TableDocument(window).IsCellWrapped(0, 1));
    }

    [WpfFact]
    public void AutoFitMenuItem_IsAnUndoStep()
    {
        EditTextWindow window = CreateWindow(TableText);
        SwitchMode(window, EtwEditorMode.Spreadsheet);
        double? widthBefore = TableDocument(window).ColumnWidths[1];

        Invoke(window, "AutoFitSpreadsheetColumnsMenuItem_Click", window, new System.Windows.RoutedEventArgs());
        DoEvents();
        Assert.True(TableDocument(window).ColumnWidths[1] > DefaultColumnWidth);

        System.Windows.Input.ExecutedRoutedEventArgs undoArgs = (System.Windows.Input.ExecutedRoutedEventArgs)Activator.CreateInstance(
            typeof(System.Windows.Input.ExecutedRoutedEventArgs),
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [System.Windows.Input.ApplicationCommands.Undo, null],
            culture: null)!;
        undoArgs.RoutedEvent = System.Windows.Input.CommandManager.ExecutedEvent;
        Invoke(window, "SpreadsheetUndoExecuted", window, undoArgs);
        DoEvents();

        double? widthAfterUndo = TableDocument(window).ColumnWidths[1];
        Assert.Equal(widthBefore ?? DefaultColumnWidth, widthAfterUndo ?? DefaultColumnWidth, 1.0);
        Assert.False(TableDocument(window).IsCellWrapped(1, 1));
    }

    [WpfFact]
    public void OneCellTableGrab_IsFittedToo()
    {
        EditTextWindow window = CreateWindow(string.Empty);
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        Assert.True(window.TryInsertGrabbedTextIntoSpreadsheet("\"A first line that is long enough\nA second line\"", isTable: true));
        DoEvents();

        EditTextTableDocument document = TableDocument(window);
        Assert.Equal("A first line that is long enough\nA second line", document.Rows[0][0]);
        Assert.True(document.ColumnWidths[0] > DefaultColumnWidth);
        Assert.True(document.IsCellWrapped(0, 0));
    }

    [WpfFact]
    public void ProseThatStartsWithAQuote_KeepsItsQuotesInTheSpreadsheet()
    {
        EditTextWindow window = CreateWindow(string.Empty);
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        Assert.True(window.TryInsertGrabbedTextIntoSpreadsheet("\"I have a dream\r\nthat one day\""));
        Assert.True(window.TryAppendRowsToSpreadsheet("\"No way.\""));
        DoEvents();

        EditTextTableDocument document = TableDocument(window);
        Assert.Equal(["\"I have a dream", "that one day\"", "\"No way.\""], document.Rows.Take(3).Select(row => row[0]));
    }

    [WpfFact]
    public void LiveGrab_ReplacesItsOwnRowsInTheSpreadsheet()
    {
        EditTextWindow window = CreateWindow("Name\tAge\r\nJoe\t42");
        SwitchMode(window, EtwEditorMode.Spreadsheet);
        SpreadsheetLiveBlock block = new();

        Assert.True(window.UpdateLiveGrabInSpreadsheet(block, "a\tb\r\nc\td", null, isTable: true));
        Assert.True(window.UpdateLiveGrabInSpreadsheet(block, "x\ty", null, isTable: true));
        DoEvents();
        Assert.Equal("Name\tAge\r\nJoe\t42\r\nx\ty", RawTextBox(window).Text.TrimEnd());

        window.RemoveLiveGrabFromSpreadsheet(block);
        DoEvents();
        Assert.Equal("Name\tAge\r\nJoe\t42", RawTextBox(window).Text.TrimEnd());
    }

    [WpfFact]
    public void LiveGrab_TakesOverTheRowsItMirroredAsText()
    {
        EditTextWindow window = CreateWindow("Name\tAge\r\na\tb");
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        window.UpdateLiveGrabInSpreadsheet(new SpreadsheetLiveBlock(), "x\ty", previousText: "a\tb", isTable: false);
        DoEvents();

        Assert.Equal("Name\tAge\r\nx\ty", RawTextBox(window).Text.TrimEnd());
    }

    [WpfFact]
    public void LiveGrab_OutsideSpreadsheetModeIsNotHandled()
    {
        EditTextWindow window = CreateWindow("Text");

        Assert.False(window.UpdateLiveGrabInSpreadsheet(new SpreadsheetLiveBlock(), "x\ty", null, isTable: false));
        Assert.Equal("Text", RawTextBox(window).Text);
    }

    private static void Invoke(EditTextWindow window, string methodName, params object?[] arguments)
        => typeof(EditTextWindow)
            .GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(window, arguments);

    [WpfFact]
    public void PlainGrabIntoATextModeWindow_KeepsDefaultColumnWidths()
    {
        EditTextWindow window = CreateWindow(string.Empty);

        OutputUtilities.HandleTextFromOcr(TableText, isSingleLine: false, isTable: false, RawTextBox(window));
        DoEvents();
        SwitchMode(window, EtwEditorMode.Spreadsheet);

        EditTextTableDocument document = TableDocument(window);
        double? processWidth = document.ColumnWidths.ElementAtOrDefault(1);
        Assert.True(processWidth is null || Math.Abs(processWidth.Value - DefaultColumnWidth) <= 1);
        Assert.False(document.IsCellWrapped(1, 1));
    }
}
