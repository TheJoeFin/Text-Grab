using System;
using System.IO;

namespace Text_Grab.Utilities;

internal enum OpenedFileStatus
{
    Read,

    /// <summary>The file has the size and time it had when it was last read, so it wasn't read again.</summary>
    Unchanged,

    /// <summary>There is no file at the path, or it can't be reached.</summary>
    Missing,

    /// <summary>Another app is writing the file or has it locked. Try again later.</summary>
    Unreadable,
}

/// <summary>What tells two versions of a file apart without reading it.</summary>
internal readonly record struct OpenedFileStamp(DateTime LastWriteTimeUtc, long Length);

internal readonly record struct OpenedFileRead(OpenedFileStatus Status, string Text = "", OpenedFileStamp? Stamp = null);

/// <summary>Reads a text file that other apps may be writing, replacing or deleting at the same moment.</summary>
internal static class OpenedFileReader
{
    /// <param name="knownStamp">Don't read a file that still has this stamp.</param>
    public static OpenedFileRead Read(string path, OpenedFileStamp? knownStamp = null)
    {
        try
        {
            if (GetStamp(path) is not OpenedFileStamp stamp)
                return new OpenedFileRead(OpenedFileStatus.Missing);

            if (stamp == knownStamp)
                return new OpenedFileRead(OpenedFileStatus.Unchanged, Stamp: stamp);

            // Never in the way of the app that is changing the file, not even to delete or replace it.
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream);
            string text = reader.ReadToEnd();

            // Written to while it was read: the text may be half of one version and half of another.
            return GetStamp(path) == stamp
                ? new OpenedFileRead(OpenedFileStatus.Read, text, stamp)
                : new OpenedFileRead(OpenedFileStatus.Unreadable);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new OpenedFileRead(OpenedFileStatus.Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new OpenedFileRead(OpenedFileStatus.Unreadable);
        }
    }

    private static OpenedFileStamp? GetStamp(string path)
    {
        FileInfo file = new(path);
        return file.Exists ? new OpenedFileStamp(file.LastWriteTimeUtc, file.Length) : null;
    }
}
