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
}
