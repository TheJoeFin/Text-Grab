using System.Reflection;
using System.Windows.Controls;
using Text_Grab;
using Text_Grab.Models;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>What auto-grab does to a linked window that shows its spreadsheet.</summary>
public class EditTextWindowAutoGrabTests
{
    private static T Field<T>(EditTextWindow window, string name) => Assert.IsType<T>(typeof(EditTextWindow)
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
        .GetValue(window));

    [WpfFact]
    public void AppendedRows_GoUnderEverythingAndLeaveTheCurrentCell()
    {
        EditTextWindow window = CreateWindow("Name\tAge\r\nJoe\t42");
        SwitchMode(window, EtwEditorMode.Spreadsheet);
        LayOut(window);
        DataGrid grid = Field<DataGrid>(window, "SpreadsheetDataGrid");
        grid.CurrentCell = new DataGridCellInfo(grid.Items[1], grid.Columns[1]);

        // One cell on its own is where a normal grab replaces the current cell instead.
        Assert.True(window.TryAppendRowsToSpreadsheet("single"));
        Assert.True(window.TryAppendRowsToSpreadsheet("Ann\t37\r\nBob\t25"));
        DoEvents();

        EditTextTableDocument document = Field<EditTextTableDocument>(window, "tableDocument");
        Assert.Equal(["Joe", "42"], document.Rows[1].Take(2));
        Assert.Equal(["single", ""], document.Rows[2].Take(2));
        Assert.Equal(["Ann", "37"], document.Rows[3].Take(2));
        Assert.Equal(["Bob", "25"], document.Rows[4].Take(2));
        Assert.Equal(1, grid.Items.IndexOf(grid.CurrentCell.Item));
        Assert.Equal(1, grid.CurrentCell.Column.DisplayIndex);
    }

    [WpfFact]
    public void OnlyEditorsThatAreRebuilt_HoldBackTextWhileInUse()
    {
        EditTextWindow window = CreateWindow("some text");

        Assert.True(window.CanAppendWhileEditing);
        Assert.False(window.TryAppendRowsToSpreadsheet("text"));

        SwitchMode(window, EtwEditorMode.Spreadsheet);
        Assert.False(window.CanAppendWhileEditing);
    }
}
