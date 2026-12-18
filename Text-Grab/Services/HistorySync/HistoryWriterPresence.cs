using System;
using System.Threading;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

/// <summary>
/// Tells every Text Grab process using a history folder whether it is the only one (sync H3). Each
/// process holds one of a few numbered named mutexes for as long as it runs, so another process is
/// there exactly when a different number exists. Windows removes a name when its process ends, even
/// after a crash.
/// </summary>
/// <remarks>
/// The sync pipe can't answer this: it has one host per history folder, but a process that isn't the
/// host still writes history.
/// </remarks>
internal sealed class HistoryWriterPresence : IDisposable
{
    internal const int MaxWriters = 32;

    private readonly string _namePrefix;
    private readonly int _slot = -1;
    private Mutex? _mutex;

    private HistoryWriterPresence(string historyPath)
    {
        _namePrefix = $"Local\\TextGrab.HistoryWriter.{HistoryFileUtilities.GetHistoryPathHash(historyPath)}";

        for (int slot = 0; slot < MaxWriters; slot++)
        {
            try
            {
                Mutex mutex = new(initiallyOwned: false, $"{_namePrefix}.{slot}", out bool createdNew);
                if (createdNew)
                {
                    _mutex = mutex;
                    _slot = slot;
                    return;
                }

                mutex.Dispose();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                // Held by a process this one can't open, such as one running as administrator.
            }
        }
    }

    /// <summary>Registers this process for <paramref name="historyPath"/> until the result is disposed.</summary>
    public static HistoryWriterPresence Register(string historyPath) => new(historyPath);

    /// <summary>Whether no other process is registered. False after disposal, and when there was no free number.</summary>
    public bool IsAlone()
    {
        if (_mutex is null)
            return false;

        for (int slot = 0; slot < MaxWriters; slot++)
        {
            if (slot != _slot && Exists($"{_namePrefix}.{slot}"))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        _mutex?.Dispose();
        _mutex = null;
    }

    private static bool Exists(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out Mutex? mutex))
                return false;

            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
