using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Utilities;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>An open spreadsheet kept in step with its history item (sync H3).</summary>
public partial class HistoryServiceTests
{
    private const string Sheet = "Part\tQty\r\nBolt\t1\r\nNut\t2";

    [WpfFact]
    public void SpreadsheetAutosave_WritesSuccessiveCommittedEditsWithoutClosing()
    {
        using OpenEditor editor = new("sheet-autosave");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        TextBox cell = BeginTyping(window, 1, 1, "7");
        editor.Advance(10);
        Assert.Same(item, Assert.Single(editor.Rows));
        Assert.Same(cell, Grid(window).Columns[1].GetCellContent(Grid(window).Items[1]));

        Assert.True(Grid(window).CommitEdit(DataGridEditingUnit.Row, true));
        DoEvents();
        editor.Advance(4);
        Assert.Same(item, Assert.Single(editor.Rows));
        editor.Advance(1);

        HistoryInfo first = Assert.Single(editor.Rows);
        Assert.NotNull(first.SyncDraft);
        Assert.Equal((item.ID, 1L, Sheet.Replace("Bolt\t1", "Bolt\t7")),
            (first.ID, first.SyncDraft.Checkpoint, first.TextContent));

        BeginTyping(window, 2, 1, "22");
        Assert.True(Grid(window).CommitEdit(DataGridEditingUnit.Row, true));
        DoEvents();
        editor.Advance(5);

        HistoryInfo second = Assert.Single(editor.Rows);
        Assert.NotNull(second.SyncDraft);
        Assert.Equal((item.ID, first.SyncDraft.Id, 2L), (second.ID, second.SyncDraft.Id, second.SyncDraft.Checkpoint));
        Assert.Equal(first.TextContent.Replace("Nut\t2", "Nut\t22"), second.TextContent);
        Assert.Equal(second.TextContent, EditTextTableDocument.TryDeserialize(second.EditTextTableDocumentJson)!.SerializeToText());
        Assert.True(PumpDispatcherUntil(() => window.HistoryBinding.IsLastCheckpointWritten, TimeSpan.FromSeconds(10)));
        Assert.Equal([second.TextContent], editor.TextsOnDisk());

        window.SaveWindowTextToHistoryIfNeeded();
        AssertSameVersion(second, Assert.Single(editor.Rows));
    }

    [WpfFact]
    public void SpreadsheetAutosave_NeverPublishesACellInARowThatCanStillBeCanceled()
    {
        using OpenEditor editor = new("sheet-autosave-cancel");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        DataGrid grid = Grid(window);

        BeginTyping(window, 1, 1, "7");
        Assert.True(grid.CommitEdit(DataGridEditingUnit.Row, true));
        DoEvents();
        BeginTyping(window, 2, 1, "22");
        Assert.True(grid.CommitEdit(DataGridEditingUnit.Cell, true));
        DataRowView pendingRow = Assert.IsType<DataRowView>(grid.Items[2]);
        pendingRow[1] = "22";
        Assert.Equal("22", pendingRow.Row[1, DataRowVersion.Proposed]);

        editor.Advance(10);
        HistoryInfo saved = Assert.Single(editor.Rows);
        Assert.Equal(Sheet.Replace("Bolt\t1", "Bolt\t7"), saved.TextContent);
        Assert.True(grid.CancelEdit(DataGridEditingUnit.Row));

        editor.Advance(6);
        Assert.Same(saved, Assert.Single(editor.Rows));
        Assert.Equal("2", Cell(window, 2, 1));
    }

    [WpfFact]
    public void SpreadsheetAutosave_SavesStructuredInsertsAndUndo()
    {
        using OpenEditor editor = new("sheet-autosave-insert");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        AddLoadedCommandBindings(window);

        Assert.True(window.TryInsertGrabbedTextIntoSpreadsheet("Screw\t3"));
        editor.Advance(5);
        HistoryInfo inserted = Assert.Single(editor.Rows);
        Assert.Equal((item.ID, Sheet + "\r\nScrew\t3"), (inserted.ID, inserted.TextContent));

        ApplicationCommands.Undo.Execute(null, Grid(window));
        editor.Advance(5);
        HistoryInfo undone = Assert.Single(editor.Rows);
        Assert.Equal((item.ID, 2L, Sheet), (undone.ID, undone.SyncDraft!.Checkpoint, undone.TextContent));
    }

    /// <summary>A phone's edit that fits the grid, one with more rows than it has, and one with more columns.</summary>
    [WpfTheory]
    [InlineData(2, 2)]
    [InlineData(40, 2)]
    [InlineData(2, 12)]
    public void APhonesEdit_ShowsInAnOpenSpreadsheet_AndKeepsHowItLooks(int rows, int columns)
    {
        using OpenEditor editor = new($"sheet-refresh-{rows}-{columns}");
        HistoryInfo item = editor.AddSheet(Sheet, columnWidth: 240);
        EditTextWindow window = editor.Open(item);
        Select(window, (1, 1), (2, 0));
        ScrollViewer viewer = WindowUtilities.GetScrollViewer(Grid(window))!;
        viewer.ScrollToVerticalOffset(4);
        viewer.ScrollToHorizontalOffset(30);
        LayOut(window);
        Assert.Equal((4, 30), (viewer.VerticalOffset, viewer.HorizontalOffset));
        string text = string.Join("\r\n", Enumerable.Range(0, rows)
            .Select(row => string.Join('\t', Enumerable.Range(0, columns).Select(column => $"r{row}c{column}"))));

        HistoryInfo phone = editor.PhoneEdits(item, text);
        DoEvents();
        LayOut(window);

        Assert.Equal((4, 30), (viewer.VerticalOffset, viewer.HorizontalOffset));
        Assert.Equal("r1c1", Cell(window, 1, 1));
        Grid(window).ScrollIntoView(Grid(window).Items[1]);
        LayOut(window);
        Assert.Equal("r1c1", ShownCell(window, 1, 1));
        Assert.Equal($"r{rows - 1}c{columns - 1}", Cell(window, rows - 1, columns - 1));
        Assert.All(Enumerable.Range(rows, Grid(window).Items.Count - rows), row => Assert.Equal(string.Empty, Cell(window, row, 0)));
        Assert.Equal(text, window.Session.Text);
        Assert.Equal(phone.SyncRevision, window.HistoryBinding.SyncRevision);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);

        Assert.Equal(240, Grid(window).Columns[0].ActualWidth);
        Assert.Equal(new[] { (1, 1), (2, 0) }, SelectedCells(window));
        Assert.Equal(1, Grid(window).Items.IndexOf(Grid(window).CurrentCell.Item));

        // Closing may add how the window looked, but it is still the phone's version, with the same table.
        editor.Advance(30);
        Assert.Same(phone, Assert.Single(editor.Rows));
        window.SaveWindowTextToHistoryIfNeeded();
        AssertSameVersion(phone, Assert.Single(editor.Rows));
        Assert.Equal(phone.EditTextTableDocumentJson, Assert.Single(editor.Rows).EditTextTableDocumentJson);
    }

    /// <summary>The cells that stay the same aren't touched, so neither is anything the grid knows about them.</summary>
    [WpfFact]
    public void APhonesEdit_OfOneCell_KeepsTheGridsRowsAndColumns()
    {
        using OpenEditor editor = new("sheet-in-place");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        object row = Grid(window).Items[1];
        DataGridColumn column = Grid(window).Columns[1];
        int changedCells = 0;
        ((DataView)Grid(window).ItemsSource).Table!.ColumnChanged += (_, _) => changedCells++;

        editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        DoEvents();

        Assert.Equal("7", ShownCell(window, 1, 1));
        Assert.Equal(1, changedCells);
        Assert.Same(row, Grid(window).Items[1]);
        Assert.Same(column, Grid(window).Columns[1]);
    }

    /// <summary>The calculation pane shows the selected cells' numbers, so it has to follow them.</summary>
    [WpfTheory]
    [InlineData(2)]
    [InlineData(12)]
    public async Task APhonesEdit_OfASelectedCell_ReachesTheCalculationPane(int columns)
    {
        using OpenEditor editor = new($"sheet-calc-{columns}");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        CalcPaneCharacterizationTests.InitializeCalcPane(window);
        window.SetCalcPaneOpen(true);
        Select(window, (1, 1), (2, 1));
        await window.EvaluateCalcPaneAsync();
        TextBox results = CalcPaneCharacterizationTests.CalcResults(window);
        Assert.Equal("1" + Environment.NewLine + "2", results.Text);

        editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7" + new string('\t', columns - 2)));
        string expected = "7" + Environment.NewLine + "2";
        for (int i = 0; i < 100 && results.Text != expected; i++)
            await Task.Delay(50);

        Assert.Equal(expected, results.Text);
    }

    [WpfFact]
    public void APhonesEdit_OfASpreadsheet_CanBeUndone_LikeAnyEdit()
    {
        using OpenEditor editor = new("sheet-undo");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        AddLoadedCommandBindings(window);
        editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        DoEvents();

        ApplicationCommands.Undo.Execute(null, Grid(window));
        DoEvents();

        Assert.Equal("1", Cell(window, 1, 1));
        window.SaveWindowTextToHistoryIfNeeded();
        Assert.Equal(Sheet, Assert.Single(editor.Rows).TextContent);
        Assert.Equal("phone 1", Assert.Single(editor.Rows).SyncRevision);
    }

    /// <summary>
    /// Changing a cell doesn't change the window's text until the window needs it, so the window has to look
    /// at the grid before it decides that nothing would be lost.
    /// </summary>
    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedCell_IsKeptAndSavedAsACopy(bool autosave)
    {
        using OpenEditor editor = new("sheet-conflict", autosave);
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        BeginTyping(window, 2, 1, "22");
        Assert.True(Grid(window).CommitEdit(DataGridEditingUnit.Row, true));
        DoEvents();
        Assert.Equal(Sheet, window.Session.Text);

        HistoryInfo phone = editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        DoEvents();

        Assert.Equal(("1", "22"), (Cell(window, 1, 1), Cell(window, 2, 1)));
        Assert.Contains("newer version", NoticeText(window));

        editor.Advance(30);
        if (!autosave)
        {
            Assert.Same(phone, Assert.Single(editor.Rows));
            window.SaveWindowTextToHistoryIfNeeded();
        }
        Assert.Same(phone, editor.Row(item.ID));
        HistoryInfo copy = Assert.Single(editor.Rows, row => row.ID != item.ID);
        Assert.Equal(Sheet.Replace("Nut\t2", "Nut\t22"), copy.TextContent);
        Assert.Equal(item.ID, copy.SyncDraft!.ConflictOf);
    }

    [WpfTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void APhonesEdit_WaitsWhileACellIsTypedIn(bool keep)
    {
        using OpenEditor editor = new($"sheet-typing-{keep}");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        TextBox cell = BeginTyping(window, 2, 1, "22");

        editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        editor.Advance(10);

        Assert.Equal("22", cell.Text);
        Assert.Same(cell, Grid(window).Columns[1].GetCellContent(Grid(window).Items[2]));
        Assert.Equal("1", Cell(window, 1, 1));
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);

        if (keep)
            Grid(window).CommitEdit(DataGridEditingUnit.Row, true);
        else
            Grid(window).CancelEdit(DataGridEditingUnit.Row);

        editor.Advance(2);
        Assert.Equal(keep ? ("1", "22") : ("7", "2"), (Cell(window, 1, 1), Cell(window, 2, 1)));
        Assert.Equal(keep ? Visibility.Visible : Visibility.Collapsed, Notice(window).Visibility);
    }

    /// <summary>What was typed in a cell that is still open is part of what the window holds.</summary>
    [WpfFact]
    public void ClosingWhileACellIsTypedIn_SavesIt()
    {
        using OpenEditor editor = new("sheet-typing-close");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        BeginTyping(window, 2, 1, "22");

        window.SaveWindowTextToHistoryIfNeeded();

        HistoryInfo row = Assert.Single(editor.Rows);
        Assert.Equal((item.ID, Sheet.Replace("Nut\t2", "Nut\t22")), (row.ID, row.TextContent));
    }

    /// <summary>The grid forgets a cell that was open when the window left it, so that can't hold up the rest.</summary>
    [WpfFact]
    public void ACellLeftOpen_DoesNotHoldUpTheOtherModes()
    {
        using OpenEditor editor = new("sheet-typing-mode");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        BeginTyping(window, 2, 1, "22");

        SwitchMode(window, EtwEditorMode.Text);
        RawTextBox(window).AppendText(" more");
        editor.Advance(6);

        Assert.EndsWith(" more", Assert.Single(editor.Rows).TextContent);
    }

    /// <summary>The window closes before it gets to show the phone's edit, which used to bring the old cells back.</summary>
    [WpfFact]
    public void AStaleSpreadsheet_NeverWritesOverThePhonesEdit()
    {
        using OpenEditor editor = new("sheet-stale", autosave: false);
        HistoryInfo item = editor.AddSheet(Sheet, columnWidth: 240);
        EditTextWindow clean = editor.Open(item);
        EditTextWindow resized = editor.Open(item);
        Resize(resized, 1, 200);

        HistoryInfo phone = editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        clean.SaveWindowTextToHistoryIfNeeded();
        resized.SaveWindowTextToHistoryIfNeeded();

        Assert.Same(phone, Assert.Single(editor.Rows));
    }

    /// <summary>A column width is how the sheet looks. It is kept, but isn't an edit that would stop a phone's.</summary>
    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AResizedColumn_IsSaved_WithoutANewVersion(bool phoneAddsColumns)
    {
        using OpenEditor editor = new($"sheet-width-{phoneAddsColumns}");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        Resize(window, 1, 200);

        // With more columns than the grid has, it is rebuilt, so the width has to come from the window.
        string moreColumns = phoneAddsColumns ? new string('\t', 10) + "end" : string.Empty;
        HistoryInfo phone = editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7" + moreColumns));
        DoEvents();
        LayOut(window);
        Assert.Equal("7", Cell(window, 1, 1));
        Assert.Equal(200, Grid(window).Columns[1].ActualWidth);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);

        window.SaveWindowTextToHistoryIfNeeded();

        HistoryInfo row = Assert.Single(editor.Rows);
        AssertSameVersion(phone, row);
        EditTextTableDocument table = EditTextTableDocument.TryDeserialize(row.EditTextTableDocumentJson)!;
        Assert.Equal(200, table.ColumnWidths[1]);
        Assert.Equal(EditTextTableDocument.CreateFromText(phone.TextContent).SerializeToText(), table.SerializeToText());

        // The next window opens with it.
        Assert.Equal(200, Grid(editor.Open(row)).Columns[1].ActualWidth);
    }

    [WpfFact]
    public void UsingTheNewerVersion_OfASpreadsheet_ShowsItsCellsAndFormatting()
    {
        using OpenEditor editor = new("sheet-use-newer");
        HistoryInfo item = editor.AddSheet(Sheet, columnWidth: 240);
        EditTextWindow window = editor.Open(item);
        Resize(window, 0, 300);
        BeginTyping(window, 2, 1, "22");
        Grid(window).CommitEdit(DataGridEditingUnit.Row, true);
        editor.PhoneEdits(item, Sheet.Replace("Bolt\t1", "Bolt\t7"));
        editor.Advance(2);

        // Typed after the notice appeared, and still open. It has to be in the copy too.
        BeginTyping(window, 1, 0, "Screw");
        Click(window, "HistoryNoticeUseButton");
        DoEvents();
        LayOut(window);

        Assert.Equal(("Bolt", "7", "2"), (Cell(window, 1, 0), Cell(window, 1, 1), Cell(window, 2, 1)));
        Assert.Equal(240, Grid(window).Columns[0].ActualWidth);
        Assert.Equal(item.ID, window.HistoryBinding.Id);
        Assert.Equal(Visibility.Collapsed, Notice(window).Visibility);
        Assert.Equal("Part\tQty\r\nScrew\t1\r\nNut\t22", Assert.Single(editor.Rows, row => row.ID != item.ID).TextContent);
    }

    /// <summary>As in the other modes. Closing the window used to put the item back.</summary>
    [WpfFact]
    public void ADeletedSpreadsheet_StaysDeleted()
    {
        using OpenEditor editor = new("sheet-deleted");
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);

        editor.Service.RemoveTextHistoryItem(item);
        window.SaveWindowTextToHistoryIfNeeded();

        Assert.Contains("deleted", NoticeText(window));
        Assert.Empty(editor.Rows);

        Click(window, "HistoryNoticeSaveAsNewButton");
        Assert.Equal(Sheet, Assert.Single(editor.Rows).TextContent);
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingASpreadsheet_OnlyUpdatesHistoryWithAutosaveOn(bool autosave)
    {
        using OpenEditor editor = new("sheet-cleared", autosave);
        HistoryInfo item = editor.AddSheet(Sheet);
        EditTextWindow window = editor.Open(item);
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 2; column++)
            {
                BeginTyping(window, row, column, string.Empty);
                Assert.True(Grid(window).CommitEdit(DataGridEditingUnit.Row, true));
                DoEvents();
            }
        }

        editor.Advance(6);
        if (autosave)
        {
            HistoryInfo cleared = Assert.Single(editor.Rows);
            Assert.Equal(item.ID, cleared.ID);
            Assert.True(string.IsNullOrWhiteSpace(cleared.TextContent));
            Assert.NotNull(cleared.SyncDraft);
        }
        else
        {
            window.SaveWindowTextToHistoryIfNeeded();
            Assert.Same(item, Assert.Single(editor.Rows));
        }
    }

    private static string Cell(EditTextWindow window, int row, int column) =>
        (string)((DataView)Grid(window).ItemsSource)[row][column];

    /// <summary>What the cell shows on screen, which isn't the table's value until the grid hears of it.</summary>
    private static string ShownCell(EditTextWindow window, int row, int column) =>
        Assert.IsType<TextBlock>(Grid(window).Columns[column].GetCellContent(Grid(window).Items[row])).Text;

    private static IEnumerable<(int Row, int Column)> SelectedCells(EditTextWindow window) =>
        Grid(window).SelectedCells
            .Select(cell => (Grid(window).Items.IndexOf(cell.Item), cell.Column.DisplayIndex))
            .Order();

    private static void Select(EditTextWindow window, params (int Row, int Column)[] cells)
    {
        DataGrid grid = Grid(window);
        grid.SelectedCells.Clear();
        grid.CurrentCell = new DataGridCellInfo(grid.Items[cells[0].Row], grid.Columns[cells[0].Column]);
        foreach ((int row, int column) in cells)
            grid.SelectedCells.Add(new DataGridCellInfo(grid.Items[row], grid.Columns[column]));
    }

    private static void Resize(EditTextWindow window, int column, double width)
    {
        Grid(window).Columns[column].Width = new DataGridLength(width);
        LayOut(window);
    }

    /// <summary>Opens a cell for editing, the way F2 does, and types in it.</summary>
    private static TextBox BeginTyping(EditTextWindow window, int row, int column, string text)
    {
        DataGrid grid = Grid(window);
        grid.CurrentCell = new DataGridCellInfo(grid.Items[row], grid.Columns[column]);
        Assert.True(grid.BeginEdit());
        TextBox cell = Assert.IsType<TextBox>(grid.Columns[column].GetCellContent(grid.Items[row]));
        cell.Text = text;
        return cell;
    }
}
