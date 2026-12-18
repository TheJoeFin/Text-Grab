using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Text_Grab.Models;

/// <summary>
/// <c>HistorySyncJournal.json</c> (sync H1). The sync hub parses this exact shape, so the JSON
/// names are fixed here rather than left to a naming policy.
/// </summary>
/// <param name="Version">Always <see cref="CurrentVersion"/>.</param>
/// <param name="ClearedBefore">Null, or the UTC time of the last Clear History.</param>
/// <param name="Deleted">The user's deletions since then, oldest first.</param>
internal sealed record HistorySyncJournal(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("clearedBefore")] DateTimeOffset? ClearedBefore,
    [property: JsonPropertyName("deleted")] List<HistoryDeletion> Deleted)
{
    internal const int CurrentVersion = 1;

    internal static HistorySyncJournal Empty => new(CurrentVersion, null, []);
}

/// <summary>One history item the user deleted.</summary>
/// <param name="Id">The item's <c>HistoryInfo.ID</c>.</param>
/// <param name="At">When, in UTC.</param>
/// <param name="List"><c>"text"</c> for <c>HistoryTextOnly</c>, <c>"image"</c> for <c>HistoryWithImage</c>.</param>
internal sealed record HistoryDeletion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("list")] string List);
