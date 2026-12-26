using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Documents;

namespace Text_Grab.Utilities;

/// <summary>
/// Places in a rendered Markdown document, as offsets into its text: one paragraph after another. Comparing
/// the texts of two documents tells where a place in one is in the other.
/// </summary>
/// <remarks>
/// Each place is measured within its own paragraph. Over a whole document that is slow, and wrong inside
/// tables: see <see cref="MarkdownFlowDocumentUtilities.MarkdownOffsetMapping"/>.
/// </remarks>
internal sealed class MarkdownDocumentPositions
{
    private readonly List<Paragraph> paragraphs;
    private readonly int[] starts;
    private readonly int[] markerLengths;

    public MarkdownDocumentPositions(FlowDocument document)
    {
        paragraphs = [.. ParagraphsIn(document.Blocks)];
        starts = new int[paragraphs.Count];
        markerLengths = new int[paragraphs.Count];

        StringBuilder text = new();
        for (int index = 0; index < paragraphs.Count; index++)
        {
            if (index > 0)
                text.Append('\n');

            Paragraph paragraph = paragraphs[index];
            string paragraphText = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
            starts[index] = text.Length;
            markerLengths[index] = GetListMarkerLength(paragraph, paragraphText);
            text.Append(paragraphText.AsSpan(markerLengths[index]));
        }

        Text = text.ToString();
    }

    public string Text { get; }

    public int GetOffset(TextPointer position)
    {
        int index = position.Paragraph is Paragraph paragraph ? paragraphs.IndexOf(paragraph) : -1;
        if (index < 0)
        {
            // Between two paragraphs, such as in front of a table.
            index = paragraphs.FindIndex(candidate => candidate.ContentStart.CompareTo(position) >= 0);
            return index < 0 ? Text.Length : starts[index];
        }

        int local = new TextRange(paragraphs[index].ContentStart, position).Text.Length - markerLengths[index];
        return Math.Min(starts[index] + Math.Max(0, local), Text.Length);
    }

    /// <summary>The place at <paramref name="offset"/>, or null when the document has no paragraphs.</summary>
    public TextPointer? GetPosition(int offset)
    {
        if (paragraphs.Count == 0)
            return null;

        int found = Array.BinarySearch(starts, offset);
        int index = Math.Max(0, found >= 0 ? found : ~found - 1);
        Paragraph paragraph = paragraphs[index];
        int local = offset - starts[index];
        return local <= 0
            ? paragraph.ContentStart.GetInsertionPosition(LogicalDirection.Forward)
            : MarkdownFlowDocumentUtilities.GetLocalTextPointer(paragraph, local + markerLengths[index]);
    }

    private static IEnumerable<Paragraph> ParagraphsIn(IEnumerable<Block> blocks) => blocks.SelectMany(block => block switch
    {
        Paragraph paragraph => new[] { paragraph },
        Section section => ParagraphsIn(section.Blocks),
        List list => list.ListItems.SelectMany(item => ParagraphsIn(item.Blocks)),
        Table table => table.RowGroups
            .SelectMany(group => group.Rows)
            .SelectMany(row => row.Cells)
            .SelectMany(cell => ParagraphsIn(cell.Blocks)),
        _ => Enumerable.Empty<Paragraph>(),
    });

    /// <summary>
    /// WPF puts a list item's bullet or number, and a tab, in front of its text. A number changes when an item
    /// is added above, which isn't a change to this item.
    /// </summary>
    private static int GetListMarkerLength(Paragraph paragraph, string text) =>
        paragraph.Parent is ListItem item && ReferenceEquals(item.Blocks.FirstBlock, paragraph)
            ? text.IndexOf('\t') + 1
            : 0;
}
