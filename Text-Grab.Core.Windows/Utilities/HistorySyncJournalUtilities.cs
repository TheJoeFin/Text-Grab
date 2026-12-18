using System.IO;

namespace Text_Grab.Utilities;

/// <summary>
/// <c>HistorySyncJournal.json</c> (sync H1): the user's deletions from the history, and the time
/// of the last Clear History, for Text Grab Sync to read. Retention trims are never recorded.
/// </summary>
/// <remarks>
/// It lives in the <see cref="FileStorageKind.WithExe"/> folder, never inside <c>history</c>,
/// because Clear History deletes that folder.
/// </remarks>
internal static class HistorySyncJournalUtilities
{
    internal const string FileName = "HistorySyncJournal.json";

    /// <summary>The full path the journal is written to.</summary>
    internal static string GetJournalPath() => Path.Combine(FileUtilities.GetPathToLocalDataFolder(), FileName);
}
