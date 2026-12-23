using System.Collections.Generic;
using Text_Grab.Controls;

namespace Text_Grab.UndoRedoOperations;

/// <summary>
/// A change to a word box's text. Keeps the text as displayed, line breaks included: the box's
/// <see cref="WordBorder.Word"/> follows from it, but not the other way around.
/// </summary>
internal class ChangeWord : Operation, IUndoRedoOperation
{
    public ChangeWord(uint transactionId, WordBorder wordBorder,
        string oldDisplayText, string newDisplayText) : base(transactionId)
    {
        WordBorder = wordBorder;
        OldDisplayText = oldDisplayText;
        NewDisplayText = newDisplayText;
    }

    private readonly WordBorder WordBorder;

    private readonly string OldDisplayText;

    private readonly string NewDisplayText;

    public UndoRedoOperation GetUndoRedoOperation() => UndoRedoOperation.ChangeWord;

    public IEnumerable<WordBorder> GetWordBorders() => [WordBorder];

    public void Undo()
    {
        WordBorder.DisplayText = OldDisplayText;
    }

    public void Redo()
    {
        WordBorder.DisplayText = NewDisplayText;
    }
}
