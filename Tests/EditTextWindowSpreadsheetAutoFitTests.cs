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
