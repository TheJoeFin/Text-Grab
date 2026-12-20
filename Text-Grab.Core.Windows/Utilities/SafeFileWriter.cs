using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Text_Grab.Utilities;

/// <summary>
/// Writes a file so that another process reading it sees either the whole old file or the whole
/// new one, never part of either (sync H1). The new contents go to a temp file beside the
/// destination, which is then put in place with <see cref="File.Replace(string, string, string?)"/>
/// or, for a new file, <see cref="File.Move(string, string)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every leftover ends in <c>.tmp</c>, which the sync hub ignores: the temp file is
/// <c>{fileName}.{id}.tmp</c> and the backup <c>{fileName}.{id}.bak.tmp</c>, where <c>{id}</c> is
/// eight random hex digits. Both sit in the destination's folder, so every step is a rename on one
/// volume. <see cref="HistoryFileUtilities"/> recovers missing indexes and cleans up leftovers.
/// </para>
/// <para>
/// <see cref="File.Replace(string, string, string?)"/>, never <c>File.Move(..., overwrite: true)</c>:
/// the move fails with access denied while another process holds the destination open, even with
/// delete sharing, which is how the sync hub reads these files. The replace succeeds, and the reader
/// keeps the old contents. It always gets a backup name: without one, a failed replace can leave
/// the destination deleted and the only copy at the temp path.
/// </para>
/// </remarks>
internal static class SafeFileWriter
{
    internal const string TempExtension = ".tmp";
    internal const string BackupExtension = ".bak.tmp";

    /// <summary>Waits before each retry of putting the temp file in place.</summary>
    private static readonly int[] RetryDelaysMs = [50, 100, 200];

    /// <summary>
    /// Writes <paramref name="fileName"/> in <paramref name="folderPath"/>, creating the folder if
    /// it is missing. <paramref name="writeToPath"/> writes the whole new contents to the path it is
    /// given; open that path with <see cref="FileMode.CreateNew"/> and flush to disk before closing.
    /// If the lease is busy, <paramref name="beforeLeaseWait"/> runs synchronously once before the
    /// first retry delay, allowing the caller to retain any input the write will need after returning.
    /// </summary>
    /// <returns>
    /// True when the new contents are in place. False when they could not be written or put in
    /// place; the destination then still holds its old contents, or is still missing if it never
    /// existed.
    /// </returns>
    internal static async Task<bool> WriteAsync(
        string folderPath, string fileName, Func<string, Task> writeToPath, CancellationToken ct = default,
        Action? beforeLeaseWait = null)
    {
        string destination = Path.Combine(folderPath, fileName);
        using Mutex? lease = await AcquireDestinationLeaseAsync(destination, ct, beforeLeaseWait).ConfigureAwait(false);
        if (lease is null)
        {
            Debug.WriteLine($"Timed out waiting to write '{destination}'.");
            return false;
        }

        Directory.CreateDirectory(folderPath);
        string id = RandomNumberGenerator.GetHexString(8, lowercase: true);
        string tempPath = $"{destination}.{id}{TempExtension}";
        string backupPath = $"{destination}.{id}{BackupExtension}";

        try
        {
            await writeToPath(tempPath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);

            if (ex is OperationCanceledException)
                throw;

            Debug.WriteLine($"Failed to write '{tempPath}'. {ex}");
            return false;
        }

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                PutInPlace(tempPath, destination, backupPath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to put '{tempPath}' in place (attempt {attempt + 1}). {ex.Message}");

                if (Recover(destination, tempPath, backupPath))
                    return true;

                if (attempt == RetryDelaysMs.Length)
                {
                    DeleteTempIfDestinationExists(destination, tempPath);
                    return false;
                }
            }

            try
            {
                await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                DeleteTempIfDestinationExists(destination, tempPath);
                throw;
            }
        }
    }

    // Lease the existence of the name, not mutex ownership (which is thread-affine).
    // The handle can span awaits, and Windows closes it if the process stops mid-write.
    internal static Mutex? TryAcquireDestinationLease(string destination)
    {
        string name = $"Global\\TextGrab.FilePublication.{HistoryFileUtilities.GetHistoryPathHash(destination)}";
        Mutex lease = new(initiallyOwned: false, name, out bool createdNew);
        if (createdNew)
            return lease;

        lease.Dispose();
        return null;
    }

    internal static async Task<Mutex?> AcquireDestinationLeaseAsync(
        string destination, CancellationToken ct = default, Action? beforeLeaseWait = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            Mutex? lease = TryAcquireDestinationLease(destination);
            if (lease is not null || attempt == RetryDelaysMs.Length)
                return lease;

            if (attempt == 0)
                beforeLeaseWait?.Invoke();

            await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="WriteAsync"/> for contents already in memory: writes <paramref name="contents"/>
    /// exactly as given, flushed to disk.
    /// </summary>
    internal static Task<bool> WriteBytesAsync(
        string folderPath, string fileName, byte[] contents, CancellationToken ct = default)
    {
        return WriteAsync(folderPath, fileName, path =>
        {
            using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(contents);
            stream.Flush(flushToDisk: true);
            return Task.CompletedTask;
        }, ct);
    }

    /// <summary>
    /// After a failed attempt to put <paramref name="tempPath"/> in place, makes sure
    /// <paramref name="destination"/> exists whole before anything is deleted.
    /// </summary>
    /// <returns>
    /// True when this finished the save: a replace had stopped halfway and the temp file, which
    /// holds the new contents, was moved into place. False otherwise, with the temp file kept for
    /// the next attempt.
    /// </returns>
    /// <remarks>
    /// Never deletes the temp file or the backup while the destination is missing: between them
    /// they hold the only copy.
    /// </remarks>
    internal static bool Recover(string destination, string tempPath, string backupPath)
    {
        if (File.Exists(destination))
        {
            // Whole: either the old contents or the new ones.
            TryDelete(backupPath);
            return false;
        }

        // A replace stopped halfway (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2): the old contents are at
        // the backup path and the new ones at the temp path.
        if (File.Exists(tempPath))
        {
            if (!TryMove(tempPath, destination))
                return false;

            TryDelete(backupPath);
            return true;
        }

        if (File.Exists(backupPath))
            TryMove(backupPath, destination);

        return false;
    }

    private static void PutInPlace(string tempPath, string destination, string backupPath)
    {
        if (File.Exists(destination))
        {
            File.Replace(tempPath, destination, backupPath);
            // A delete that fails leaves the backup for DeleteStaleTempFiles.
            TryDelete(backupPath);
            return;
        }

        // Never overwrite: if the destination appeared in the meantime this throws, and the retry
        // takes the replace branch.
        File.Move(tempPath, destination);
    }

    private static void DeleteTempIfDestinationExists(string destination, string tempPath)
    {
        if (File.Exists(destination))
            TryDelete(tempPath);
    }

    private static bool TryMove(string source, string destination)
    {
        try
        {
            File.Move(source, destination);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to move '{source}' to '{destination}'. {ex.Message}");
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to delete '{path}'. {ex.Message}");
        }
    }
}
