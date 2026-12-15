using System;

namespace Text_Grab.UndoRedoOperations;

/// <summary>
/// Undoes and redoes a change to state that isn't a word box, such as a table's dividers, by
/// handing <paramref name="applyState"/> the value before or after the change.
/// <para>
/// <paramref name="applyState"/> only puts values back. It runs while the undo stacks are being
/// changed, so it must not record or clear undo steps or redraw anything that might; the caller
/// of <see cref="UndoRedo.Undo"/> or <see cref="UndoRedo.Redo"/> does that afterwards.
/// </para>
/// </summary>
internal sealed class ChangeState<TState>(
    uint transactionId,
    TState oldState,
    TState newState,
    Action<TState> applyState) : Operation(transactionId), IUndoRedoOperation
{
    public UndoRedoOperation GetUndoRedoOperation() => UndoRedoOperation.ChangeState;

    public void Undo() => applyState(oldState);

    public void Redo() => applyState(newState);
}
