using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

internal enum HistorySyncOperation
{
    Hello,
    Upsert,
    Delete,
    Flush,
}

/// <summary>
/// A request read from the sync pipe. <see cref="Item"/> is set for an upsert, <see cref="Id"/> for a
/// delete, and <see cref="ImageBytes"/> with <see cref="ImageExtension"/> (<c>jpg</c> or <c>png</c>)
/// for an upsert that brings an image.
/// </summary>
internal sealed record HistorySyncRequest(
    string Rid,
    HistorySyncOperation Operation,
    HistorySyncList List = HistorySyncList.Text,
    DateTimeOffset? IfUnchangedSince = null,
    HistoryInfo? Item = null,
    string? Id = null,
    byte[]? ImageBytes = null,
    string? ImageExtension = null,
    HistorySyncCheckpoint? BaseCheckpoint = null);

/// <summary>
/// The checkpoint of an open Edit Text Window that an upsert was made from (sync H3): the hub merged it
/// into the item, so replacing it loses nothing.
/// </summary>
public sealed record HistorySyncCheckpoint(string Id, long Checkpoint);

/// <summary>What <c>hello</c> reports. The app reads it on the UI thread.</summary>
public sealed record HistorySyncHello(
    string HistoryPath,
    string JournalPath,
    bool UseHistory,
    bool Packaged,
    string AppVersion);

/// <summary>
/// The history sync protocol, version 1: one JSON object per <c>\n</c>-terminated UTF-8 line, each
/// request answered by exactly one response line. See <c>docs/sync/H2-History-Sync-Pipe.md</c>.
/// </summary>
internal static class HistorySyncProtocol
{
    internal const int Version = 1;
    internal const int MaxRidLength = 64;

    /// <summary>The largest image an upsert may bring, decoded: 16 MiB.</summary>
    internal const int MaxImageBytes = 16 * 1024 * 1024;

    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Reads one request line. On failure returns null, with <paramref name="error"/> set and
    /// <paramref name="rid"/> set to the request's <c>rid</c> when it could be read.
    /// </summary>
    internal static HistorySyncRequest? Parse(ReadOnlyMemory<byte> line, out string? rid, out string? error)
    {
        rid = null;
        error = HistorySyncErrors.BadRequest;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("rid", out JsonElement ridElement)
                && ridElement.ValueKind == JsonValueKind.String
                && ridElement.GetString() is string ridValue
                && ridValue.Length <= MaxRidLength)
            {
                rid = ridValue;
            }

            if (!root.TryGetProperty("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number)
                return null;

            if (!version.TryGetInt32(out int versionNumber) || versionNumber != Version)
            {
                error = HistorySyncErrors.UnsupportedVersion;
                return null;
            }

            if (rid is null || !TryGetString(root, "op", out string? op))
                return null;

            HistorySyncRequest? request = op switch
            {
                "hello" => new HistorySyncRequest(rid, HistorySyncOperation.Hello),
                "flush" => new HistorySyncRequest(rid, HistorySyncOperation.Flush),
                "delete" => ParseDelete(root, rid),
                "upsert" => ParseUpsert(root, rid, ref error),
                _ => null,
            };

            if (request is not null)
                error = null;

            return request;
        }
    }

    private static HistorySyncRequest? ParseDelete(JsonElement root, string rid)
    {
        if (!TryGetList(root, out HistorySyncList list)
            || !TryGetString(root, "id", out string? id)
            || !TryGetInstant(root, out DateTimeOffset? ifUnchangedSince))
        {
            return null;
        }

        return new HistorySyncRequest(rid, HistorySyncOperation.Delete, list, ifUnchangedSince, Id: id);
    }

    private static HistorySyncRequest? ParseUpsert(JsonElement root, string rid, ref string? error)
    {
        if (!TryGetList(root, out HistorySyncList list)
            || !TryGetInstant(root, out DateTimeOffset? ifUnchangedSince)
            || !root.TryGetProperty("item", out JsonElement itemElement)
            || itemElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        HistoryInfo? item;
        try
        {
            item = HistoryFileUtilities.DeserializeHistoryItem(itemElement);
        }
        catch (JsonException)
        {
            return null;
        }

        if (item is null || !TryGetBaseCheckpoint(root, out HistorySyncCheckpoint? baseCheckpoint))
            return null;

        if (!root.TryGetProperty("image", out JsonElement image) || image.ValueKind == JsonValueKind.Null)
        {
            return new HistorySyncRequest(rid, HistorySyncOperation.Upsert, list, ifUnchangedSince, item,
                BaseCheckpoint: baseCheckpoint);
        }

        if (image.ValueKind != JsonValueKind.Object
            || !TryGetString(image, "ext", out string? extension)
            || !image.TryGetProperty("base64", out JsonElement base64)
            || base64.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        // An image comes only with a new item in the image list.
        error = HistorySyncErrors.Invalid;
        if (list != HistorySyncList.Image || ifUnchangedSince is not null)
            return null;

        (string normalizedExtension, byte[] signature) = extension.ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => ("jpg", JpegSignature),
            "png" => ("png", PngSignature),
            _ => (string.Empty, []),
        };

        if (signature.Length == 0 || !base64.TryGetBytesFromBase64(out byte[]? bytes))
            return null;

        if (bytes.Length > MaxImageBytes)
        {
            error = HistorySyncErrors.TooLarge;
            return null;
        }

        if (!bytes.AsSpan().StartsWith(signature))
            return null;

        return new HistorySyncRequest(rid, HistorySyncOperation.Upsert, list, ifUnchangedSince, item,
            ImageBytes: bytes, ImageExtension: normalizedExtension, BaseCheckpoint: baseCheckpoint);
    }

    /// <summary><c>baseCheckpoint</c> may be missing or null. Anything else must name a checkpoint.</summary>
    private static bool TryGetBaseCheckpoint(JsonElement root, out HistorySyncCheckpoint? checkpoint)
    {
        checkpoint = null;
        if (!root.TryGetProperty("baseCheckpoint", out JsonElement property) || property.ValueKind == JsonValueKind.Null)
            return true;

        if (!HistorySyncDraft.TryReadCheckpoint(property, out string? id, out long number))
            return false;

        checkpoint = new HistorySyncCheckpoint(id, number);
        return true;
    }

    private static bool TryGetString(JsonElement element, string name, [NotNullWhen(true)] out string? value)
    {
        value = element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return value is not null;
    }

    private static bool TryGetList(JsonElement root, out HistorySyncList list)
    {
        TryGetString(root, "list", out string? name);
        list = name == "image" ? HistorySyncList.Image : HistorySyncList.Text;
        return name is "text" or "image";
    }

    /// <summary>
    /// <c>ifUnchangedSince</c> must be present: null, or the exact string the hub read from the
    /// history file. All its fractional digits are kept; it is never cut to milliseconds.
    /// </summary>
    private static bool TryGetInstant(JsonElement root, out DateTimeOffset? instant)
    {
        instant = null;
        if (!root.TryGetProperty("ifUnchangedSince", out JsonElement property))
            return false;

        if (property.ValueKind == JsonValueKind.Null)
            return true;

        if (property.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(property.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
        {
            return false;
        }

        instant = parsed;
        return true;
    }

    internal static byte[] HelloResponse(string rid, HistorySyncHello hello) => Response(rid, ok: true, writer =>
    {
        writer.WriteStartObject("result");
        writer.WriteNumber("protocol", Version);
        writer.WriteString("appVersion", hello.AppVersion);
        writer.WriteString("historyPath", hello.HistoryPath);
        writer.WriteString("journalPath", hello.JournalPath);
        writer.WriteBoolean("useHistory", hello.UseHistory);
        writer.WriteBoolean("packaged", hello.Packaged);
        // An upsert may carry baseCheckpoint (sync H3).
        writer.WriteBoolean("etwCheckpoints", true);
        writer.WriteEndObject();
    });

    /// <summary>The response to an upsert, delete or flush, from the target's result.</summary>
    internal static byte[] ResultResponse(string rid, HistorySyncOperation operation, HistorySyncResult result)
    {
        if (!result.Ok)
            return ErrorResponse(rid, result.Error ?? HistorySyncErrors.Failed, result.Current);

        return Response(rid, ok: true, writer =>
        {
            writer.WriteStartObject("result");
            if (operation == HistorySyncOperation.Upsert)
                writer.WriteBoolean("created", result.Created);
            else if (operation == HistorySyncOperation.Delete)
                writer.WriteBoolean("found", result.Found);
            writer.WriteEndObject();
        });
    }

    internal static byte[] ErrorResponse(string? rid, string error, DateTimeOffset? current = null) => Response(rid, ok: false, writer =>
    {
        writer.WriteString("error", error);

        if (error == HistorySyncErrors.Changed)
        {
            // Written by the same formatter as CaptureDateTime in the history files.
            if (current is DateTimeOffset value)
                writer.WriteString("current", value);
            else
                writer.WriteNull("current");
        }
        else if (error == HistorySyncErrors.UnsupportedVersion)
        {
            writer.WriteNumber("protocol", Version);
        }
    });

    private static byte[] Response(string? rid, bool ok, Action<Utf8JsonWriter> writeBody)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            if (rid is null)
                writer.WriteNull("rid");
            else
                writer.WriteString("rid", rid);
            writer.WriteBoolean("ok", ok);
            writeBody(writer);
            writer.WriteEndObject();
        }

        byte[] line = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }
}
