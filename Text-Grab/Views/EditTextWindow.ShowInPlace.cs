using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using Text_Grab.Core.Editing;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab;

/// <summary>
/// Shows another version of the document without disturbing the user: a newer version of the history item
/// (<c>EditTextWindow.HistorySync.cs</c>) or of the opened file (<c>EditTextWindow.FileSync.cs</c>). The
/// caret or selection, the focus, and the line at the top of the view stay where they are.
/// </summary>
public partial class EditTextWindow
{
    // Set while the editor is being given a version from history or from its file, which is not an edit.
    private bool isShowingNewerVersion;

    private void ReplaceTextKeepingSelection(string text)
    {
        string before = Session.Text;
        TextEdit edit = TextEdit.Between(before, text);
        if (edit.IsEmpty)
            return;

        LineDiff diff = LineDiff.Between(before, text, ignoreLineEndings: true);
        (int Offset, double Top)? topLine = GetTopLineOfTextView();
        TextSpan selection = diff.MapSpan(Session.Selection);

        // Only what changed, as one undoable edit.
        Session.ReplaceRange(edit.Removed, edit.Inserted);

        // The text box moves a selection that would split a line break or a surrogate pair.
        if (Session.Text != text)
            Session.Text = text;

        Session.Selection = selection.ClampTo(Session.Text.Length);
        if (topLine is (int offset, double top))
            ScrollTextViewTo(diff.MapOffset(offset, afterInsertion: true), top);
        else
            WindowUtilities.GetScrollViewer(GetReadingEditor())?.ScrollToVerticalOffset(0);
    }

    /// <summary>
    /// Where the line at the top of the view starts in the text, and how far below the top edge that is (above
    /// it when negative). Null when the view is at the top of the text, which is then where it stays.
    /// </summary>
    private (int Offset, double Top)? GetTopLineOfTextView()
    {
        if (editorMode == EtwEditorMode.Code)
        {
            TextView view = CodeEditorControl.TextArea.TextView;
            return view.ScrollOffset.Y > 0 && view.GetDocumentLineByVisualTop(view.ScrollOffset.Y) is DocumentLine line
                ? (line.Offset, view.GetVisualTopByDocumentLine(line.LineNumber) - view.ScrollOffset.Y)
                : null;
        }

        if (WindowUtilities.GetScrollViewer(PassedTextControl) is not { VerticalOffset: > 0 }
            || PassedTextControl.GetFirstVisibleLineIndex() is not (int visibleLine and >= 0)
            || PassedTextControl.GetCharacterIndexFromLineIndex(visibleLine) is not (int index and >= 0))
        {
            return null;
        }

        Rect rect = PassedTextControl.GetRectFromCharacterIndex(index);
        return rect.IsEmpty ? null : (index, rect.Top);
    }

    /// <summary>Scrolls so that the line holding <paramref name="offset"/> is <paramref name="top"/> below the top edge.</summary>
    private void ScrollTextViewTo(int offset, double top)
    {
        if (editorMode == EtwEditorMode.Code)
        {
            CodeEditorControl.UpdateLayout();
            int line = CodeEditorControl.Document.GetLineByOffset(Math.Min(offset, CodeEditorControl.Document.TextLength)).LineNumber;
            CodeEditorControl.ScrollToVerticalOffset(CodeEditorControl.TextArea.TextView.GetVisualTopByDocumentLine(line) - top);
            return;
        }

        PassedTextControl.UpdateLayout();
        Rect rect = PassedTextControl.GetRectFromCharacterIndex(Math.Min(offset, PassedTextControl.Text.Length));
        if (!rect.IsEmpty && WindowUtilities.GetScrollViewer(PassedTextControl) is ScrollViewer viewer)
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + rect.Top - top);
    }

    /// <summary>
    /// Rebuilds the rendered document from <paramref name="text"/>. That clears what the Markdown editor can undo.
    /// </summary>
    private void ReplaceMarkdownKeepingSelection(string text)
    {
        ScrollViewer? viewer = WindowUtilities.GetScrollViewer(MarkdownEditorControl);
        MarkdownDocumentPositions before = new(MarkdownEditorControl.Document);
        TextSpan selection = SpanOf(before, MarkdownEditorControl.Selection);
        TextPointer? topLine = viewer is { VerticalOffset: > 0 } ? MarkdownEditorControl.GetPositionFromPoint(new Point(2, 2), true) : null;
        int topOffset = topLine is null ? 0 : before.GetOffset(topLine);
        double top = topLine?.GetCharacterRect(LogicalDirection.Forward).Top ?? 0;

        // Rebuilds the rendered document.
        Session.Text = text;

        MarkdownDocumentPositions after = new(MarkdownEditorControl.Document);
        LineDiff diff = LineDiff.Between(before.Text, after.Text, ignoreLineEndings: true);
        selection = diff.MapSpan(selection);
        if (after.GetPosition(selection.Start) is TextPointer start)
        {
            TextPointer end = selection.Length == 0 ? start : after.GetPosition(selection.End) ?? start;
            MarkdownEditorControl.Selection.Select(start, end);
        }

        if (viewer is null)
            return;

        if (topLine is null)
        {
            viewer.ScrollToVerticalOffset(0);
            return;
        }

        MarkdownEditorControl.UpdateLayout();
        if (after.GetPosition(diff.MapOffset(topOffset, afterInsertion: true))?.GetCharacterRect(LogicalDirection.Forward) is Rect { IsEmpty: false } rect)
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + rect.Top - top);

        static TextSpan SpanOf(MarkdownDocumentPositions positions, TextSelection selected)
        {
            int start = positions.GetOffset(selected.Start);
            return new TextSpan(start, selected.IsEmpty ? 0 : Math.Max(0, positions.GetOffset(selected.End) - start));
        }
    }

    /// <summary>
    /// Shows the cells of <paramref name="newer"/> as one undoable change. The column widths, row heights and
    /// wrapping stay as this window has them, by position.
    /// </summary>
    /// <param name="text">The text <paramref name="newer"/> was made from.</param>
    private void ReplaceSpreadsheetKeepingSelection(EditTextTableDocument newer, string text)
    {
        SpreadsheetUndoState? before = CreateCurrentSpreadsheetUndoState();

        // The grid never gets smaller, so what is selected is still there.
        newer.MinimumRowCount = Math.Max(newer.MinimumRowCount, spreadsheetTable.Rows.Count);
        newer.MinimumColumnCount = Math.Max(newer.MinimumColumnCount, spreadsheetTable.Columns.Count);
        if (tableDocument is not null)
            newer.ApplyViewMetricsFrom(tableDocument);

        tableDocument = newer;
        ShowSpreadsheetDocumentInPlace();
        SessionImpl.SetTextFromEditor(EtwEditorMode.Spreadsheet, text);
        RecordSpreadsheetUndoChange(before, CreateCurrentSpreadsheetUndoState());
    }
}
