using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Text_Grab.Controls;

namespace Text_Grab.UndoRedoOperations;

internal abstract class Operation
{
    protected Operation(uint transationId) => TransactionId = transationId;

    public uint TransactionId { get; }
}

public enum UndoRedoOperation
{
    None,
    ChangedImage,
    AddWordBorder,
    ChangeWord,
    RemoveWordBorder,
    ResizeWordBorder,
    ChangeState,
}

public interface IUndoRedoOperation
{
    void Undo();

    void Redo();

    UndoRedoOperation GetUndoRedoOperation();

    uint TransactionId { get; }

    /// <summary>The word boxes the operation holds, some of which may be off the canvas.</summary>
    IEnumerable<WordBorder> GetWordBorders() => [];

    /// <summary>Scales the positions the operation itself remembers, when the canvas is scaled.</summary>
    void ScaleStoredPositions(double widthScale, double heightScale) { }
}

public struct GrabFrameOperationArgs
{
    public Canvas GrabFrameCanvas { get; set; }

    public ICollection<WordBorder> WordBorders { get; set; }

    public WordBorder WordBorder { get; set; }

    public List<WordBorder> RemovingWordBorders { get; set; }

    public Rect OldSize { get; set; }

    public Rect NewSize { get; set; }

    public string OldDisplayText { get; set; }

    public string NewDisplayText { get; set; }

    public Image DestinationImage { get; set; }

    public ImageSource? OldImage { get; set; }

    public ImageSource? NewImage { get; set; }
}
