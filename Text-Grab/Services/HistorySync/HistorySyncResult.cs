using System;

namespace Text_Grab.Services;

/// <summary>
/// The outcome of a change the sync hub asked for. <see cref="Error"/> is one of
/// <see cref="HistorySyncErrors"/> when <see cref="Ok"/> is false. <see cref="Current"/> is the
/// item's <c>CaptureDateTime</c> on a <see cref="HistorySyncErrors.Changed"/> failure, or null when
/// the item doesn't exist.
/// </summary>
public sealed record HistorySyncResult(bool Ok, string? Error, DateTimeOffset? Current, bool Created, bool Found)
{
    public static HistorySyncResult Success(bool created = false, bool found = false) =>
        new(true, null, null, created, found);

    public static HistorySyncResult Failure(string error) =>
        new(false, error, null, false, false);

    public static HistorySyncResult ChangedSince(DateTimeOffset? current) =>
        new(false, HistorySyncErrors.Changed, current, false, false);
}

/// <summary>The <c>error</c> values of the history sync protocol.</summary>
public static class HistorySyncErrors
{
    public const string BadRequest = "badRequest";
    public const string UnsupportedVersion = "unsupportedVersion";
    public const string Invalid = "invalid";
    public const string HistoryOff = "historyOff";
    public const string Changed = "changed";
    public const string TooLarge = "tooLarge";
    public const string Failed = "failed";
}
