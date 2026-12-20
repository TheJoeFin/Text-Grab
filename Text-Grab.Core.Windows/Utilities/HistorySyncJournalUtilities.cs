using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Text_Grab.Models;

namespace Text_Grab.Utilities;

/// <summary>
/// <c>HistorySyncJournal.json</c> (sync H1): the user's deletions from the history, and the time
/// of the last Clear History, for Text Grab Sync to read. Retention trims are never recorded; the
/// hub tells them apart from deletions by their absence here.
/// </summary>
/// <remarks>
/// <para>
/// It lives in the <see cref="FileStorageKind.WithExe"/> folder, never inside <c>history</c>,
/// because Clear History deletes that folder.
/// </para>
/// <para>
/// Every write is a read-modify-write under a named mutex shared by every Text Grab process using
/// the same history folder, and is written whole with <see cref="SafeFileWriter"/>. A write that
/// fails is logged and reported as false, never thrown: losing an entry only makes the hub treat
/// that deletion as a trim, which keeps the item in its archive.
/// </para>
/// </remarks>
internal static class HistorySyncJournalUtilities
{
    internal const string FileName = "HistorySyncJournal.json";
    internal const string TextList = "text";
    internal const string ImageList = "image";

    /// <summary>Entries older than this are dropped on every write.</summary>
    internal static readonly TimeSpan MaxEntryAge = TimeSpan.FromDays(180);

    /// <summary>Only the newest entries are kept, at most this many.</summary>
    internal const int MaxEntries = 5000;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JournalJsonOptions = new() { WriteIndented = true };

    /// <summary>The full path the journal is written to.</summary>
    internal static string GetJournalPath() => Path.Combine(FileUtilities.GetPathToLocalDataFolder(), FileName);

    /// <summary>Records that the user deleted a history item from <paramref name="list"/>.</summary>
    internal static bool RecordDeletion(string id, string list) =>
        RecordDeletions([new HistoryDeletion(id, DateTimeOffset.UtcNow, list)]);

    internal static bool RecordDeletions(IReadOnlyCollection<HistoryDeletion> deletions) =>
        deletions.Count == 0 || Update(
            journal => journal with
            {
                Deleted = [.. journal.Deleted, .. deletions.Where(deletion => journal.ClearedBefore is not DateTimeOffset cleared || deletion.At > cleared)],
            },
            "record deletions");

    /// <summary>
    /// Records a Clear History: <c>clearedBefore</c> becomes now, and the deletions it covers are
    /// dropped.
    /// </summary>
    internal static bool RecordCleared() =>
        Update(journal => journal with { ClearedBefore = DateTimeOffset.UtcNow, Deleted = [] }, "record Clear History");

    /// <summary>The journal on disk, recovering a missing file if possible, or empty when no journal can be parsed.</summary>
    internal static HistorySyncJournal Load()
    {
        string historyPath = Task.Run(FileUtilities.GetPathToHistory).GetAwaiter().GetResult();
        return WithJournalLock(historyPath, () => ReadOrRecover(GetJournalPath()) ?? HistorySyncJournal.Empty);
    }

    /// <summary>Drops entries older than <see cref="MaxEntryAge"/>, then keeps the newest <see cref="MaxEntries"/>.</summary>
    internal static HistorySyncJournal Prune(HistorySyncJournal journal, DateTimeOffset now) => journal with
    {
        Deleted = [.. journal.Deleted
            .Where(entry => now - entry.At <= MaxEntryAge)
            .OrderBy(entry => entry.At)
            .TakeLast(MaxEntries)],
    };

    private static bool Update(Func<HistorySyncJournal, HistorySyncJournal> change, string what)
    {
        try
        {
            string historyPath = Task.Run(FileUtilities.GetPathToHistory).GetAwaiter().GetResult();
            string journalPath = GetJournalPath();
            string journalFolder = Path.GetDirectoryName(journalPath)!;

            return WithJournalLock(historyPath, () =>
            {
                HistorySyncJournal journal = ReadOrRecover(journalPath) ?? SetAsideCorruptJournal(journalPath);
                HistorySyncJournal updated = Prune(change(journal), DateTimeOffset.UtcNow) with
                {
                    Version = HistorySyncJournal.CurrentVersion,
                };
                byte[] contents = JsonSerializer.SerializeToUtf8Bytes(updated, JournalJsonOptions);

                bool saved = Task.Run(() => SafeFileWriter.WriteBytesAsync(journalFolder, FileName, contents)).GetAwaiter().GetResult();
                if (!saved)
                    Debug.WriteLine($"Failed to {what} in the history sync journal: the file could not be saved.");

                return saved;
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to {what} in the history sync journal. {ex}");
            return false;
        }
    }

    private static HistorySyncJournal? ReadOrRecover(string journalPath)
    {
        if (!TryRead(journalPath, out HistorySyncJournal? journal))
        {
            using Mutex lease = Task.Run(() => SafeFileWriter.AcquireDestinationLeaseAsync(journalPath)).GetAwaiter().GetResult()
                ?? throw new IOException($"Could not acquire the lease to recover the history sync journal '{journalPath}'.");

            // A writer may have finished publishing after the first read missed the journal.
            if (!TryRead(journalPath, out journal))
                return RecoverMissingJournal(journalPath);
        }

        return journal is null ? null : journal with
        {
            Deleted = [.. (journal.Deleted ?? []).Where(entry => entry?.Id is not null && entry.List is not null)],
        };
    }

    private static HistorySyncJournal RecoverMissingJournal(string journalPath)
    {
        HistoryFileUtilities.SafeFileLeftover[] candidates;
        try
        {
            candidates = [.. HistoryFileUtilities.GetSafeFileLeftovers(Path.GetDirectoryName(journalPath)!, $"{FileName}.*.tmp")
                .Where(file => string.Equals(file.DestinationName, FileName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.IsBackup)
                .ThenByDescending(file => file.LastWriteTimeUtc)];
        }
        catch (DirectoryNotFoundException)
        {
            return HistorySyncJournal.Empty;
        }

        foreach (HistoryFileUtilities.SafeFileLeftover candidate in candidates)
        {
            if (!TryRead(candidate.Path, out HistorySyncJournal? journal))
                continue;

            if (journal is not { Version: HistorySyncJournal.CurrentVersion, Deleted: { } entries }
                || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Id)
                    || entry.At == default || entry.List is not (TextList or ImageList)))
            {
                Debug.WriteLine($"Ignoring incomplete history sync journal '{candidate.Path}'.");
                continue;
            }

            File.Move(candidate.Path, journalPath);
            return journal;
        }

        return HistorySyncJournal.Empty;
    }

    /// <summary>False for a missing file; true with a null journal for an invalid file.</summary>
    private static bool TryRead(string journalPath, out HistorySyncJournal? journal)
    {
        try
        {
            // Opened the way the sync hub opens it, so neither side blocks the other.
            using FileStream stream = new(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream);
            journal = JsonSerializer.Deserialize<HistorySyncJournal>(reader.ReadToEnd(), JournalJsonOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            journal = null;
            return false;
        }
        catch (JsonException)
        {
            journal = null;
        }

        return true;
    }

    /// <summary>Renames a journal that doesn't parse out of the way, and starts a new one.</summary>
    private static HistorySyncJournal SetAsideCorruptJournal(string journalPath)
    {
        string corruptPath = Path.Combine(
            Path.GetDirectoryName(journalPath)!,
            $"HistorySyncJournal.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}.json");

        File.Move(journalPath, corruptPath, overwrite: true);
        Debug.WriteLine($"The history sync journal did not parse. Moved it to '{corruptPath}' and started a new one.");
        return HistorySyncJournal.Empty;
    }

    /// <summary>
    /// Runs <paramref name="action"/> holding <c>Local\TextGrabHistoryJournal-{hash}</c>, the same
    /// pattern as <c>HistoryService.WithRecentFilesLock</c>.
    /// </summary>
    private static T WithJournalLock<T>(string historyPath, Func<T> action)
    {
        using Mutex mutex = new(false, $"Local\\TextGrabHistoryJournal-{HistoryFileUtilities.GetHistoryPathHash(historyPath)}");
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(LockTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                throw new TimeoutException("Timed out waiting for the history sync journal.");

            return action();
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }
}
