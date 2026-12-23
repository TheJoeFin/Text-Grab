using Text_Grab.UndoRedoOperations;

namespace Tests;

public class UndoRedoTests
{
    private sealed class FakeOperation(uint transactionId) : IUndoRedoOperation
    {
        public uint TransactionId { get; } = transactionId;

        public int UndoCount { get; private set; }

        public int RedoCount { get; private set; }

        public UndoRedoOperation GetUndoRedoOperation() => UndoRedoOperation.None;

        public void Undo() => UndoCount++;

        public void Redo() => RedoCount++;
    }

    [Fact]
    public void UndoStack_TrimsOldestTransactions_WhenOverCapacity()
    {
        UndoRedo undoRedo = new();
        int transactionCount = UndoRedo.UndoRedoTransactionCapacity + 50;

        for (uint transactionId = 0; transactionId < transactionCount; transactionId++)
        {
            undoRedo.AddOperationToUndoStack(new FakeOperation(transactionId));
            undoRedo.AddOperationToUndoStack(new FakeOperation(transactionId));
        }

        Assert.Equal(UndoRedo.UndoRedoTransactionCapacity * 2, undoRedo.UndoOperationCount);
    }

    [Fact]
    public void UndoStack_KeepsAllOperations_WhenUnderCapacity()
    {
        UndoRedo undoRedo = new();

        for (uint transactionId = 0; transactionId < 10; transactionId++)
            undoRedo.AddOperationToUndoStack(new FakeOperation(transactionId));

        Assert.Equal(10, undoRedo.UndoOperationCount);
    }

    [Fact]
    public void Undo_RunsAllOperationsOfNewestTransaction()
    {
        UndoRedo undoRedo = new();
        FakeOperation olderOperation = new(transactionId: 1);
        FakeOperation newerOperation1 = new(transactionId: 2);
        FakeOperation newerOperation2 = new(transactionId: 2);
        undoRedo.AddOperationToUndoStack(olderOperation);
        undoRedo.AddOperationToUndoStack(newerOperation1);
        undoRedo.AddOperationToUndoStack(newerOperation2);

        undoRedo.Undo();

        Assert.Equal(0, olderOperation.UndoCount);
        Assert.Equal(1, newerOperation1.UndoCount);
        Assert.Equal(1, newerOperation2.UndoCount);
        Assert.Equal(1, undoRedo.UndoOperationCount);
        Assert.True(undoRedo.HasRedoOperations());
    }

    [Fact]
    public void StateChange_UndoAppliesOldStateAndRedoAppliesNewState()
    {
        UndoRedo undoRedo = new();
        string state = "before";

        undoRedo.StartTransaction();
        undoRedo.InsertStateChange("before", "after", value => state = value);
        undoRedo.EndTransaction();
        state = "after";

        undoRedo.Undo();
        Assert.Equal("before", state);
        Assert.True(undoRedo.HasRedoOperations());

        undoRedo.Redo();
        Assert.Equal("after", state);
        Assert.False(undoRedo.HasRedoOperations());
    }

    [Fact]
    public void StateChange_IsUndoneWithTheRestOfItsTransaction()
    {
        UndoRedo undoRedo = new();
        FakeOperation olderOperation = new(transactionId: 0);
        undoRedo.AddOperationToUndoStack(olderOperation);
        undoRedo.EndTransaction();
        int state = 1;

        undoRedo.StartTransaction();
        FakeOperation boxSwap = new(transactionId: 1);
        undoRedo.AddOperationToUndoStack(boxSwap);
        undoRedo.InsertStateChange(1, 2, value => state = value);
        undoRedo.EndTransaction();
        state = 2;

        undoRedo.Undo();

        Assert.Equal(1, state);
        Assert.Equal(1, boxSwap.UndoCount);
        Assert.Equal(0, olderOperation.UndoCount);
    }

    [Fact]
    public void StateChange_ClearsTheRedoStack()
    {
        UndoRedo undoRedo = new();
        undoRedo.InsertStateChange(1, 2, _ => { });
        undoRedo.EndTransaction();
        undoRedo.Undo();
        Assert.True(undoRedo.HasRedoOperations());

        undoRedo.InsertStateChange(1, 3, _ => { });

        Assert.False(undoRedo.HasRedoOperations());
    }

    [Fact]
    public void Reset_ClearsAllOperations()
    {
        UndoRedo undoRedo = new();
        undoRedo.AddOperationToUndoStack(new FakeOperation(transactionId: 1));
        undoRedo.Undo();
        undoRedo.AddOperationToUndoStack(new FakeOperation(transactionId: 2));

        undoRedo.Reset();

        Assert.False(undoRedo.HasUndoOperations());
        Assert.False(undoRedo.HasRedoOperations());
    }
}
