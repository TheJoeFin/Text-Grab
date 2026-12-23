using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;
using Text_Grab.Core.Abstractions;

namespace Text_Grab.Services;

/// <summary>
/// Raises <see cref="Triggered"/> once per file that is created or changed in a folder, after the
/// file has been quiet for the debounce interval (v5 F5).
///
/// <see cref="FileSystemWatcher"/> reports one save as several events, Created then one or more
/// Changed. Those coalesce per path: every new event restarts that path's quiet period, and the
/// first kind seen wins, so a new file is reported as <see cref="TriggerKind.FileCreated"/> even
/// though Changed events followed. A rename onto a matching name is reported as
/// <see cref="TriggerKind.FileCreated"/>: that is how browsers finish a download
/// (<c>.crdownload</c> → final name) and how many apps save.
///
/// Raised on a timer thread. The file may still be open in the writer when it fires; open it with
/// retry. Directories are not reported, and deletions only when asked for. If the watcher reports an
/// error (its buffer overflowed), nothing is raised for it and a fresh watcher takes over; events lost
/// in the overflow are not recovered.
/// </summary>
public sealed class FolderWatcherService : ITriggerSource
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    private readonly string _path;
    private readonly string _filter;
    private readonly bool _includeSubdirectories;
    private readonly bool _reportDeletions;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan? _longestWait;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _disposed;
    private int _observedEvents;

    /// <param name="path">The absolute path of an existing folder.</param>
    /// <param name="filter">A file-name pattern such as <c>*.png</c>; <c>*</c> matches everything.</param>
    /// <param name="includeSubdirectories">Also watch every folder below <paramref name="path"/>.</param>
    /// <param name="debounce">How long a file must be quiet before it is reported.</param>
    /// <param name="timeProvider">The clock for the quiet period. Tests pass a fake one.</param>
    /// <param name="longestWait">
    /// Report a file that is never quiet, such as a log being written, this long after its first event.
    /// Null waits for as long as the writes go on.
    /// </param>
    /// <param name="reportDeletions">
    /// Also report a file that is deleted or renamed away, as <see cref="TriggerKind.FileDeleted"/>. One
    /// that comes back within the quiet period, as when an app saves by replacing it, counts as created.
    /// </param>
    public FolderWatcherService(
        string path,
        string filter = "*",
        bool includeSubdirectories = false,
        TimeSpan? debounce = null,
        TimeProvider? timeProvider = null,
        TimeSpan? longestWait = null,
        bool reportDeletions = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("The folder path must be absolute.", nameof(path));

        _path = Path.GetFullPath(path);
        _filter = string.IsNullOrWhiteSpace(filter) ? "*" : filter;
        _includeSubdirectories = includeSubdirectories;
        _reportDeletions = reportDeletions;
        _debounce = debounce ?? DefaultDebounce;
        _longestWait = longestWait;
        _time = timeProvider ?? TimeProvider.System;

        if (_debounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(debounce), _debounce, "The debounce interval cannot be negative.");
        if (_longestWait < _debounce)
            throw new ArgumentOutOfRangeException(nameof(longestWait), _longestWait, "The longest wait cannot be shorter than the debounce interval.");
    }

    public event EventHandler<TriggerPayload>? Triggered;

    /// <summary>Paths waiting out their quiet period. For tests.</summary>
    internal int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>Matching events seen since construction. For tests, to know the file system has reported.</summary>
    internal int ObservedEventCount => Volatile.Read(ref _observedEvents);

    /// <summary>The live watcher, or null when stopped. For tests.</summary>
    internal FileSystemWatcher? CurrentWatcher
    {
        get { lock (_gate) return _watcher; }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException">The folder does not exist.</exception>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _watcher ??= CreateWatcher();
        }
    }

    /// <inheritdoc/>
    public void Stop()
    {
        lock (_gate)
        {
            DisposeWatcher();

            foreach (Pending pending in _pending.Values)
                pending.Timer?.Dispose();
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;

        Stop();
    }

    /// <summary>The watcher's Error event, reachable for tests.</summary>
    internal void OnWatcherError(object? sender)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher))
                return;

            DisposeWatcher();
            try
            {
                _watcher = CreateWatcher();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // The folder is gone or no longer readable; stay stopped.
            }
        }
    }

    private FileSystemWatcher CreateWatcher()
    {
        FileSystemWatcher watcher = new(_path)
        {
            Filter = _filter,
            IncludeSubdirectories = _includeSubdirectories,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };

        watcher.Created += (sender, e) => Observe(sender, e.FullPath, TriggerKind.FileCreated);
        watcher.Changed += (sender, e) => Observe(sender, e.FullPath, TriggerKind.FileChanged);
        watcher.Renamed += (sender, e) =>
        {
            if (_reportDeletions)
                Observe(sender, e.OldFullPath, TriggerKind.FileDeleted);
            Observe(sender, e.FullPath, TriggerKind.FileCreated);
        };
        if (_reportDeletions)
            watcher.Deleted += (sender, e) => Observe(sender, e.FullPath, TriggerKind.FileDeleted);
        watcher.Error += (sender, _) => OnWatcherError(sender);
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void DisposeWatcher()
    {
        if (_watcher is null)
            return;

        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _watcher = null;
    }

    private void Observe(object? sender, string fullPath, TriggerKind kind)
    {
        // The watcher's own filter is applied to both names of a rename; this applies it to the
        // name the file has now.
        if (!FileSystemName.MatchesSimpleExpression(_filter, Path.GetFileName(fullPath)))
            return;

        if (Directory.Exists(fullPath))
            return;

        lock (_gate)
        {
            // A late event from a watcher that has been stopped or replaced.
            if (_watcher is null || !ReferenceEquals(sender, _watcher))
                return;

            Interlocked.Increment(ref _observedEvents);
            DateTimeOffset now = _time.GetUtcNow();

            if (_pending.TryGetValue(fullPath, out Pending? pending))
            {
                // Whether the file is there in the end is what counts.
                if (kind == TriggerKind.FileDeleted || pending.Kind == TriggerKind.FileDeleted)
                    pending.Kind = kind == TriggerKind.FileDeleted ? kind : TriggerKind.FileCreated;

                pending.DueAt = now + _debounce;
                if (pending.FirstEventAt + _longestWait is DateTimeOffset latest && latest < pending.DueAt)
                    pending.DueAt = latest;

                WaitUntilDue(pending, now);
                return;
            }

            pending = new Pending(fullPath, kind, now) { DueAt = now + _debounce };
            _pending[fullPath] = pending;
            pending.Timer = _time.CreateTimer(OnQuiet, pending, _debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private static void WaitUntilDue(Pending pending, DateTimeOffset now) =>
        pending.Timer?.Change(pending.DueAt > now ? pending.DueAt - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);

    private void OnQuiet(object? state)
    {
        Pending pending = (Pending)state!;
        TriggerKind kind;

        lock (_gate)
        {
            if (!_pending.TryGetValue(pending.Path, out Pending? current) || !ReferenceEquals(current, pending))
                return;

            // An event moved the due time just as the timer fired, or the timer fired early: system timers
            // are only accurate to several milliseconds. Wait out the rest, or the file is never reported.
            DateTimeOffset now = _time.GetUtcNow();
            if (now < pending.DueAt)
            {
                WaitUntilDue(pending, now);
                return;
            }

            _pending.Remove(pending.Path);
            pending.Timer?.Dispose();
            kind = pending.Kind;
        }

        Triggered?.Invoke(this, new TriggerPayload(kind, FilePath: pending.Path));
    }

    private sealed class Pending(string path, TriggerKind kind, DateTimeOffset firstEventAt)
    {
        public string Path { get; } = path;
        public TriggerKind Kind { get; set; } = kind;
        public DateTimeOffset FirstEventAt { get; } = firstEventAt;
        public DateTimeOffset DueAt { get; set; }
        public ITimer? Timer { get; set; }
    }
}
