using System;
using System.Collections.Generic;
using System.Linq;

namespace Text_Grab.Models;

public enum GrabFrameTablePlacementMode
{
    None,
    AddRow,
    AddColumn,
}

/// <summary>
/// The dividers the user placed and removed at one moment, to put back with
/// <see cref="GrabFrameTableEditState.RestoreSeparators"/> (undo and redo).
/// Two of them are equal when they hold the same positions.
/// </summary>
public sealed record GrabFrameTableSeparators(
    IReadOnlyList<double> ManualRows,
    IReadOnlyList<double> ManualColumns,
    IReadOnlyList<double> RemovedRows,
    IReadOnlyList<double> RemovedColumns)
{
    /// <summary>
    /// The same dividers on content scaled by <paramref name="rowScale"/> (heights) and
    /// <paramref name="columnScale"/> (widths), as <see cref="GrabFrameTableEditState.ScaleSeparators"/> scales them.
    /// </summary>
    public GrabFrameTableSeparators Scale(double rowScale, double columnScale)
    {
        bool isRowScaleValid = double.IsFinite(rowScale) && rowScale > 0;
        bool isColumnScaleValid = double.IsFinite(columnScale) && columnScale > 0;

        return new GrabFrameTableSeparators(
            isRowScaleValid ? GrabFrameTableEditState.NormalizeSeparators(ManualRows.Select(position => position * rowScale)) : ManualRows,
            isColumnScaleValid ? GrabFrameTableEditState.NormalizeSeparators(ManualColumns.Select(position => position * columnScale)) : ManualColumns,
            isRowScaleValid ? [.. RemovedRows.Select(position => position * rowScale)] : RemovedRows,
            isColumnScaleValid ? [.. RemovedColumns.Select(position => position * columnScale)] : RemovedColumns);
    }

    public bool Equals(GrabFrameTableSeparators? other) =>
        other is not null
        && ManualRows.SequenceEqual(other.ManualRows)
        && ManualColumns.SequenceEqual(other.ManualColumns)
        && RemovedRows.SequenceEqual(other.RemovedRows)
        && RemovedColumns.SequenceEqual(other.RemovedColumns);

    public override int GetHashCode()
    {
        HashCode hash = new();
        foreach (IReadOnlyList<double> positions in new[] { ManualRows, ManualColumns, RemovedRows, RemovedColumns })
        {
            hash.Add(positions.Count);
            foreach (double position in positions)
                hash.Add(position);
        }

        return hash.ToHashCode();
    }
}

public sealed class GrabFrameTableEditState
{
    public const double MinimumSeparatorGap = 6;

    /// <summary>
    /// How close an automatic divider has to be to a removed one's position to stay removed.
    /// </summary>
    public const double SeparatorMatchTolerance = 3;

    public List<double> ManualColumnSeparators { get; private set; } = [];

    public List<double> ManualRowSeparators { get; private set; } = [];

    /// <summary>Positions of automatic column dividers the user removed.</summary>
    public List<double> SuppressedColumnSeparators { get; private set; } = [];

    /// <summary>Positions of automatic row dividers the user removed.</summary>
    public List<double> SuppressedRowSeparators { get; private set; } = [];

    public bool HasSeparatorEdits =>
        ManualRowSeparators.Count > 0
        || ManualColumnSeparators.Count > 0
        || SuppressedRowSeparators.Count > 0
        || SuppressedColumnSeparators.Count > 0;

    /// <summary>How many dividers the user placed.</summary>
    public int AddedSeparatorCount => ManualRowSeparators.Count + ManualColumnSeparators.Count;

    /// <summary>How many automatic dividers the user removed.</summary>
    public int RemovedSeparatorCount => SuppressedRowSeparators.Count + SuppressedColumnSeparators.Count;

    /// <summary>A copy of the dividers placed and removed, for <see cref="RestoreSeparators"/>.</summary>
    public GrabFrameTableSeparators CaptureSeparators() => new(
        [.. ManualRowSeparators],
        [.. ManualColumnSeparators],
        [.. SuppressedRowSeparators],
        [.. SuppressedColumnSeparators]);

    /// <summary>
    /// Puts back the dividers placed and removed from <see cref="CaptureSeparators"/>. A divider
    /// placement in progress is left as it is.
    /// </summary>
    public void RestoreSeparators(GrabFrameTableSeparators separators)
    {
        ManualRowSeparators = [.. separators.ManualRows];
        ManualColumnSeparators = [.. separators.ManualColumns];
        SuppressedRowSeparators = [.. separators.RemovedRows];
        SuppressedColumnSeparators = [.. separators.RemovedColumns];
    }

    public GrabFrameTablePlacementMode PlacementMode { get; private set; }

    public double? PreviewPosition { get; private set; }

    public bool IsPreviewValid { get; private set; }

    public bool IsPlacementActive => PlacementMode != GrabFrameTablePlacementMode.None;

    public void BeginPlacement(GrabFrameTablePlacementMode placementMode)
    {
        PlacementMode = placementMode;
        PreviewPosition = null;
        IsPreviewValid = false;
    }

    public void CancelPlacement()
    {
        PlacementMode = GrabFrameTablePlacementMode.None;
        PreviewPosition = null;
        IsPreviewValid = false;
    }

    public void ClearAll()
    {
        CancelPlacement();
        ManualRowSeparators = [];
        ManualColumnSeparators = [];
        ClearRemovedSeparators();
    }

    /// <summary>
    /// Forgets the automatic dividers the user removed, keeping the ones they placed. For when the
    /// automatic dividers are found another way and the removed positions no longer name any.
    /// Returns true when there were some.
    /// </summary>
    public bool ClearRemovedSeparators()
    {
        bool hadRemovedSeparators = SuppressedRowSeparators.Count > 0 || SuppressedColumnSeparators.Count > 0;
        SuppressedRowSeparators = [];
        SuppressedColumnSeparators = [];
        return hadRemovedSeparators;
    }

    /// <summary>
    /// Removes the divider at <paramref name="position"/>: one the user placed is deleted, an
    /// automatic one is remembered as removed so the next analysis leaves it out. Returns false
    /// when there was nothing to remove there.
    /// </summary>
    public bool RemoveSeparator(bool isRow, double position)
    {
        if (!double.IsFinite(position))
            return false;

        List<double> manualSeparators = isRow ? ManualRowSeparators : ManualColumnSeparators;
        int manualIndex = manualSeparators.FindIndex(existing => Math.Abs(existing - position) <= SeparatorMatchTolerance);
        if (manualIndex >= 0)
        {
            manualSeparators.RemoveAt(manualIndex);
            return true;
        }

        List<double> suppressedSeparators = isRow ? SuppressedRowSeparators : SuppressedColumnSeparators;
        if (suppressedSeparators.Any(existing => Math.Abs(existing - position) <= SeparatorMatchTolerance))
            return false;

        suppressedSeparators.Add(position);
        suppressedSeparators.Sort();
        return true;
    }

    /// <summary>
    /// The dividers to use on one axis: the automatic ones minus those the user removed, plus
    /// those the user placed that are inside the table and not on top of another divider.
    /// </summary>
    public List<double> ApplySeparatorEdits(
        bool isRow,
        IEnumerable<double> automaticSeparators,
        double minimumPosition,
        double maximumPosition)
    {
        List<double> suppressedSeparators = isRow ? SuppressedRowSeparators : SuppressedColumnSeparators;
        List<double> manualSeparators = isRow ? ManualRowSeparators : ManualColumnSeparators;

        List<double> separators = [.. automaticSeparators
            .Where(double.IsFinite)
            .Where(position => !suppressedSeparators.Any(removed => Math.Abs(removed - position) <= SeparatorMatchTolerance))];

        foreach (double manualSeparator in manualSeparators.OrderBy(position => position))
        {
            if (!TryNormalizeSeparatorPosition(
                manualSeparator,
                minimumPosition + MinimumSeparatorGap,
                maximumPosition - MinimumSeparatorGap,
                separators,
                MinimumSeparatorGap,
                out double normalizedSeparator))
            {
                continue;
            }

            separators.Add(normalizedSeparator);
        }

        separators.Sort();
        return separators;
    }

    public IReadOnlyList<double> GetExistingSeparatorsForPlacement()
    {
        return PlacementMode switch
        {
            GrabFrameTablePlacementMode.AddRow => ManualRowSeparators,
            GrabFrameTablePlacementMode.AddColumn => ManualColumnSeparators,
            _ => []
        };
    }

    public void SetManualSeparators(IEnumerable<double>? manualRowSeparators, IEnumerable<double>? manualColumnSeparators)
    {
        ManualRowSeparators = NormalizeSeparators(manualRowSeparators);
        ManualColumnSeparators = NormalizeSeparators(manualColumnSeparators);
    }

    public void ScaleSeparators(double rowScale, double columnScale)
    {
        if (double.IsFinite(rowScale) && rowScale > 0)
            ManualRowSeparators = NormalizeSeparators(ManualRowSeparators.Select(position => position * rowScale));

        if (double.IsFinite(columnScale) && columnScale > 0)
            ManualColumnSeparators = NormalizeSeparators(ManualColumnSeparators.Select(position => position * columnScale));

        if (double.IsFinite(rowScale) && rowScale > 0)
            SuppressedRowSeparators = [.. SuppressedRowSeparators.Select(position => position * rowScale)];

        if (double.IsFinite(columnScale) && columnScale > 0)
            SuppressedColumnSeparators = [.. SuppressedColumnSeparators.Select(position => position * columnScale)];

        if (PreviewPosition is not double previewPosition)
            return;

        if (PlacementMode == GrabFrameTablePlacementMode.AddRow && double.IsFinite(rowScale) && rowScale > 0)
            PreviewPosition = Math.Round(previewPosition * rowScale);
        else if (PlacementMode == GrabFrameTablePlacementMode.AddColumn && double.IsFinite(columnScale) && columnScale > 0)
            PreviewPosition = Math.Round(previewPosition * columnScale);
    }

    public bool TryCommitPreview()
    {
        if (!IsPlacementActive || !IsPreviewValid || PreviewPosition is not double previewPosition)
            return false;

        List<double> separatorList = PlacementMode == GrabFrameTablePlacementMode.AddRow
            ? ManualRowSeparators
            : ManualColumnSeparators;

        separatorList.Add(previewPosition);
        separatorList.Sort();
        separatorList = NormalizeSeparators(separatorList);

        if (PlacementMode == GrabFrameTablePlacementMode.AddRow)
            ManualRowSeparators = separatorList;
        else
            ManualColumnSeparators = separatorList;

        return true;
    }

    public bool TryUpdatePreview(
        double requestedPosition,
        double minimumPosition,
        double maximumPosition,
        IEnumerable<double> existingSeparators,
        double minimumGap = MinimumSeparatorGap)
    {
        if (!IsPlacementActive)
        {
            PreviewPosition = null;
            IsPreviewValid = false;
            return false;
        }

        IsPreviewValid = TryNormalizeSeparatorPosition(
            requestedPosition,
            minimumPosition,
            maximumPosition,
            existingSeparators,
            minimumGap,
            out double normalizedPosition);

        PreviewPosition = normalizedPosition;
        return IsPreviewValid;
    }

    public static List<double> NormalizeSeparators(IEnumerable<double>? separators)
    {
        if (separators is null)
            return [];

        return [.. separators
            .Where(double.IsFinite)
            .Select(position => Math.Round(position))
            .Distinct()
            .OrderBy(position => position)];
    }

    public static bool TryNormalizeSeparatorPosition(
        double requestedPosition,
        double minimumPosition,
        double maximumPosition,
        IEnumerable<double>? existingSeparators,
        double minimumGap,
        out double normalizedPosition)
    {
        normalizedPosition = 0;

        if (!double.IsFinite(requestedPosition)
            || !double.IsFinite(minimumPosition)
            || !double.IsFinite(maximumPosition)
            || !double.IsFinite(minimumGap)
            || maximumPosition <= minimumPosition)
        {
            return false;
        }

        double clampedPosition = Math.Round(Math.Clamp(requestedPosition, minimumPosition, maximumPosition));
        normalizedPosition = clampedPosition;

        if (clampedPosition <= minimumPosition || clampedPosition >= maximumPosition)
            return false;

        foreach (double existingPosition in NormalizeSeparators(existingSeparators))
        {
            if (Math.Abs(existingPosition - clampedPosition) < minimumGap)
                return false;
        }

        return true;
    }
}
