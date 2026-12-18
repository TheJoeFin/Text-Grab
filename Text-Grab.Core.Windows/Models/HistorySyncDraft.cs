using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Text_Grab.Models;

/// <summary>
/// Names one checkpoint an open Edit Text Window saved to history, so the sync hub can tell
/// successive saves of one editing session from unrelated edits (sync H3).
/// </summary>
/// <param name="Id">
/// The local edit branch: a lowercase GUID, never the ID of the item being edited. It is also the ID
/// reserved for the branch's copy if the item changes somewhere else.
/// </param>
/// <param name="Checkpoint">Positive, and higher for each new content the branch saves.</param>
/// <param name="ConflictOf">
/// Null while the branch is on the item it started from. On the branch's copy, the ID of the item it
/// was copied from. So it is set exactly when the item's own ID is <paramref name="Id"/>.
/// </param>
/// <remarks>
/// Written as <c>{"id":"…","checkpoint":3,"conflictOf":"…"}</c>, with <c>conflictOf</c> omitted when
/// null. The hub reads this exact shape. Phones never see it.
/// </remarks>
[JsonConverter(typeof(HistorySyncDraftJsonConverter))]
public sealed record HistorySyncDraft(string Id, long Checkpoint, string? ConflictOf = null)
{
    internal const string IdProperty = "id";
    internal const string CheckpointProperty = "checkpoint";
    internal const string ConflictOfProperty = "conflictOf";

    /// <summary>Reads <c>id</c> and <c>checkpoint</c>; false when either is missing or not valid.</summary>
    internal static bool TryReadCheckpoint(JsonElement element, [NotNullWhen(true)] out string? id, out long checkpoint)
    {
        id = null;
        checkpoint = 0;

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(IdProperty, out JsonElement idElement)
            || idElement.ValueKind != JsonValueKind.String
            || idElement.GetString() is not string idValue
            || !IsLowercaseGuid(idValue)
            || !element.TryGetProperty(CheckpointProperty, out JsonElement checkpointElement)
            || checkpointElement.ValueKind != JsonValueKind.Number
            || !checkpointElement.TryGetInt64(out checkpoint)
            || checkpoint <= 0)
        {
            return false;
        }

        id = idValue;
        return true;
    }

    internal static HistorySyncDraft? FromJson(JsonElement element)
    {
        if (!TryReadCheckpoint(element, out string? id, out long checkpoint))
            return null;

        if (!element.TryGetProperty(ConflictOfProperty, out JsonElement conflictOfElement)
            || conflictOfElement.ValueKind == JsonValueKind.Null)
        {
            return new HistorySyncDraft(id, checkpoint);
        }

        return conflictOfElement.ValueKind == JsonValueKind.String
            && conflictOfElement.GetString() is string conflictOf
            && IsLowercaseGuid(conflictOf)
            && conflictOf != id
                ? new HistorySyncDraft(id, checkpoint, conflictOf)
                : null;
    }

    private static bool IsLowercaseGuid(string value) =>
        Guid.TryParseExact(value, "D", out Guid guid) && string.Equals(guid.ToString(), value, StringComparison.Ordinal);
}

/// <summary>
/// Reads anything that isn't a valid <see cref="HistorySyncDraft"/> as null. A value of the wrong
/// shape must not throw: reading a history file drops an item it can't read, and the user's text is
/// worth more than this marker.
/// </summary>
internal sealed class HistorySyncDraftJsonConverter : JsonConverter<HistorySyncDraft>
{
    public override HistorySyncDraft? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        return HistorySyncDraft.FromJson(document.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, HistorySyncDraft value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(HistorySyncDraft.IdProperty, value.Id);
        writer.WriteNumber(HistorySyncDraft.CheckpointProperty, value.Checkpoint);
        if (value.ConflictOf is not null)
            writer.WriteString(HistorySyncDraft.ConflictOfProperty, value.ConflictOf);
        writer.WriteEndObject();
    }
}
