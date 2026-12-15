using Text_Grab.Models;

namespace Text_Grab.Tests.Core;

public class GrabFrameTableEditStateTests
{
    [Fact]
    public void TryCommitPreview_AddsAndSortsManualSeparators()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40], [70]);

        state.BeginPlacement(GrabFrameTablePlacementMode.AddRow);

        Assert.True(state.TryUpdatePreview(20, 0, 100, state.ManualRowSeparators));
        Assert.True(state.TryCommitPreview());
        Assert.Equal([20d, 40d], state.ManualRowSeparators);
    }

    [Fact]
    public void TryUpdatePreview_RejectsSeparatorTooCloseToExistingDivider()
    {
        GrabFrameTableEditState state = new();
        state.BeginPlacement(GrabFrameTablePlacementMode.AddColumn);

        Assert.False(state.TryUpdatePreview(22, 0, 100, [20d]));
        Assert.Equal(22d, state.PreviewPosition);
        Assert.False(state.IsPreviewValid);
        Assert.False(state.TryCommitPreview());
    }

    [Fact]
    public void RemoveSeparator_DeletesManualDividerOrRemembersAutomaticOne()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40], []);

        Assert.True(state.RemoveSeparator(isRow: true, 41));
        Assert.Empty(state.ManualRowSeparators);
        Assert.Empty(state.SuppressedRowSeparators);

        Assert.True(state.RemoveSeparator(isRow: false, 120));
        Assert.Equal([120d], state.SuppressedColumnSeparators);
        Assert.False(state.RemoveSeparator(isRow: false, 121));
        Assert.True(state.HasSeparatorEdits);
    }

    [Fact]
    public void ApplySeparatorEdits_DropsRemovedAndAddsManualDividers()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([], [150]);
        state.RemoveSeparator(isRow: false, 99);

        List<double> columns = state.ApplySeparatorEdits(isRow: false, [50, 100, 200], minimumPosition: 0, maximumPosition: 300);

        Assert.Equal([50d, 150d, 200d], columns);
    }

    [Fact]
    public void ApplySeparatorEdits_SkipsManualDividerOnTopOfAnother()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([52], []);

        Assert.Equal([50d], state.ApplySeparatorEdits(isRow: true, [50], 0, 300));
    }

    [Fact]
    public void ClearAll_ClearsRemovedDividersToo()
    {
        GrabFrameTableEditState state = new();
        state.RemoveSeparator(isRow: true, 30);
        state.SetManualSeparators([], [70]);

        state.ClearAll();

        Assert.False(state.HasSeparatorEdits);
    }

    [Fact]
    public void ClearRemovedSeparators_KeepsPlacedDividers()
    {
        GrabFrameTableEditState state = new();
        state.RemoveSeparator(isRow: true, 30);
        state.RemoveSeparator(isRow: false, 80);
        state.SetManualSeparators([], [70]);

        Assert.True(state.ClearRemovedSeparators());

        Assert.Empty(state.SuppressedRowSeparators);
        Assert.Empty(state.SuppressedColumnSeparators);
        Assert.Equal([70d], state.ManualColumnSeparators);
        Assert.True(state.HasSeparatorEdits);
        Assert.False(state.ClearRemovedSeparators());
    }

    [Fact]
    public void ScaleSeparators_ScalesRemovedDividers()
    {
        GrabFrameTableEditState state = new();
        state.RemoveSeparator(isRow: true, 30);
        state.RemoveSeparator(isRow: false, 80);

        state.ScaleSeparators(rowScale: 2, columnScale: 0.5);

        Assert.Equal([60d], state.SuppressedRowSeparators);
        Assert.Equal([40d], state.SuppressedColumnSeparators);
    }

    [Fact]
    public void RestoreSeparators_PutsBackCapturedDividers()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40], [70]);
        state.RemoveSeparator(isRow: true, 20);
        state.RemoveSeparator(isRow: false, 90);
        GrabFrameTableSeparators captured = state.CaptureSeparators();

        state.ClearAll();
        state.SetManualSeparators([10], []);
        state.RestoreSeparators(captured);

        Assert.Equal([40d], state.ManualRowSeparators);
        Assert.Equal([70d], state.ManualColumnSeparators);
        Assert.Equal([20d], state.SuppressedRowSeparators);
        Assert.Equal([90d], state.SuppressedColumnSeparators);
        Assert.Equal(captured, state.CaptureSeparators());
    }

    [Fact]
    public void CaptureSeparators_IsNotChangedByLaterEdits()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40], []);
        GrabFrameTableSeparators captured = state.CaptureSeparators();

        state.BeginPlacement(GrabFrameTablePlacementMode.AddRow);
        Assert.True(state.TryUpdatePreview(70, 0, 100, state.ManualRowSeparators));
        Assert.True(state.TryCommitPreview());
        Assert.True(state.RemoveSeparator(isRow: false, 55));

        Assert.Equal([40d], captured.ManualRows);
        Assert.Empty(captured.RemovedColumns);
        Assert.NotEqual(captured, state.CaptureSeparators());
    }

    [Fact]
    public void RestoreSeparators_LeavesPlacementInProgress()
    {
        GrabFrameTableEditState state = new();
        GrabFrameTableSeparators captured = state.CaptureSeparators();
        state.BeginPlacement(GrabFrameTablePlacementMode.AddColumn);

        state.RestoreSeparators(captured);

        Assert.Equal(GrabFrameTablePlacementMode.AddColumn, state.PlacementMode);
        Assert.True(state.IsPlacementActive);
    }

    [Fact]
    public void RestoreSeparators_DoesNotShareListsWithTheSnapshot()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40], []);
        GrabFrameTableSeparators captured = state.CaptureSeparators();

        state.RestoreSeparators(captured);
        Assert.True(state.RemoveSeparator(isRow: true, 40));

        Assert.Equal([40d], captured.ManualRows);
    }

    [Fact]
    public void TableSeparators_AreEqualWhenTheyHoldTheSamePositions()
    {
        GrabFrameTableSeparators first = new([10, 20], [30], [], [5]);
        GrabFrameTableSeparators same = new([10, 20], [30], [], [5]);
        GrabFrameTableSeparators other = new([10, 20], [30], [5], []);

        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, other);
    }

    [Fact]
    public void TableSeparators_ScaleLikeScaleSeparators()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([41], [80]);
        state.RemoveSeparator(isRow: true, 30);
        state.RemoveSeparator(isRow: false, 50);
        GrabFrameTableSeparators scaled = state.CaptureSeparators().Scale(rowScale: 1.5, columnScale: 0.5);

        state.ScaleSeparators(rowScale: 1.5, columnScale: 0.5);

        Assert.Equal(state.CaptureSeparators(), scaled);
        Assert.Equal([62d], scaled.ManualRows);
        Assert.Equal([40d], scaled.ManualColumns);
        Assert.Equal([45d], scaled.RemovedRows);
        Assert.Equal([25d], scaled.RemovedColumns);
    }

    [Fact]
    public void SeparatorCounts_CountPlacedAndRemovedDividers()
    {
        GrabFrameTableEditState state = new();
        state.SetManualSeparators([40, 60], [70]);
        state.RemoveSeparator(isRow: false, 20);

        Assert.Equal(3, state.AddedSeparatorCount);
        Assert.Equal(1, state.RemovedSeparatorCount);
    }
}
