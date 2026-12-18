using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Text_Grab.Models;

namespace Text_Grab.Services;

/// <summary>
/// One exact version of a text history item, compared by value: the history lists are released when
/// idle and read again, so the same version is often a different <see cref="HistoryInfo"/> object.
/// </summary>
/// <param name="ContentHash">From <see cref="HistoryContentHash"/>. Derived from the user's text, so never log it.</param>
internal readonly record struct HistoryRowVersion(
    string Id, DateTimeOffset CaptureDateTime, string? SyncRevision, string ContentHash)
{
    public static HistoryRowVersion Of(HistoryInfo row) =>
        new(row.ID, row.CaptureDateTime, row.SyncRevision, HistoryContentHash.Of(row));
}

/// <summary>
/// The hash of what counts as a text item's content: its text, its editor mode, and the code language
/// or table that mode uses. The layout, calc pane, bottom bar and language tag are how the window
/// looked, not content.
/// </summary>
/// <remarks>A hash, so an open window doesn't keep another copy of a long document alive.</remarks>
internal static class HistoryContentHash
{
    public static string Of(HistoryInfo row) =>
        Of(row.TextContent, row.EditorMode, row.CodeLanguage, row.EditTextTableDocumentJson);

    /// <param name="codeLanguage">Counts in code mode only. Null means "detect one", and "" means plain text.</param>
    /// <param name="tableJson">Counts in spreadsheet mode only; elsewhere it is a leftover the next edit drops.</param>
    public static string Of(string? text, EtwEditorMode mode, string? codeLanguage, string? tableJson)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, text);
        Append(hash, mode.ToString());
        Append(hash, mode == EtwEditorMode.Code ? codeLanguage : null);
        Append(hash, mode == EtwEditorMode.Spreadsheet ? tableJson : null);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // The length first, so one field can't run into the next, and null differs from "".
    private static void Append(IncrementalHash hash, string? value)
    {
        hash.AppendData(BitConverter.GetBytes(value?.Length ?? -1));
        hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
    }
}
