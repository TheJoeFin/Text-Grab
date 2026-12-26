using Humanizer;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Utilities;
using Text_Grab.Views;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace Text_Grab.Services;

/// <summary>
/// The live, app-bound half of the grab history: the in-memory lists, the DispatcherTimer that
/// debounces writes and the one that releases the cache when it goes idle, the cached fullscreen
/// bitmap, the recent-grabs menu, and opening a history entry back into a GrabFrame.
///
/// Everything that only touches the disk - loading, writing, normalization, the word-border
/// sidecar files and the retention rules - moved to
/// <see cref="Text_Grab.Utilities.HistoryFileUtilities"/> in batch 6e of the Core split. What
/// holds the rest here is state plus WPF: DispatcherTimer and MenuItem are WindowsBase and
/// PresentationFramework, and SaveToHistory takes a GrabFrame and an EditTextWindow.
/// </summary>
public partial class HistoryService : IDisposable
{
    #region Fields

    private static readonly TimeSpan historyCacheCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan historyCacheIdleLifetime = TimeSpan.FromMinutes(2);
    private const int MaxConsecutiveFailedWrites = 10;
    private List<HistoryInfo> HistoryTextOnly = [];
    private List<HistoryInfo> HistoryWithImage = [];
    private readonly DispatcherTimer saveTimer = new();
    private readonly DispatcherTimer historyCacheReleaseTimer = new();
    private readonly Settings DefaultSettings = AppUtilities.TextGrabSettings;
    private bool _textHistoryLoaded;
    private bool _imageHistoryLoaded;
    private bool _textHistoryDirty;
    private bool _imageHistoryDirty;
    private HistoryIndexBaseline? _textIndexBaseline;
    private HistoryIndexBaseline? _imageIndexBaseline;
    private readonly List<PendingHistoryDeletion> _pendingHistoryDeletes = [];
    private bool _historyDeletionRejectedSinceFlush;
    private readonly HashSet<string> _pendingImageArtifactDeletes = new(StringComparer.OrdinalIgnoreCase);
    private bool HasPendingWrite => _textHistoryDirty || _imageHistoryDirty;
    private long _textHistoryGeneration;
    private long _imageHistoryGeneration;
    private HistoryWrite? _historyWrite;
    private readonly Func<HistoryInfo[], string, HistoryFileStamp?, Task<HistoryFileStamp?>> _writeHistorySnapshot;
    private int _consecutiveFailedWrites;
    private bool _disposed;
    private DateTimeOffset _lastHistoryAccessUtc = DateTimeOffset.MinValue;

    private sealed record HistoryIndexBaseline(HistoryFileStamp Stamp, HistoryIndexSnapshot Snapshot);

    // Values are independent of the live rows, whose identities track replacements during rebase.
    private sealed record HistoryIndexSnapshot(HistoryInfo[] Values, HistoryInfo[] LiveRows)
    {
        public static HistoryIndexSnapshot Capture(HistoryInfo[] rows) =>
            new([.. rows.Select(HistoryFileUtilities.CopyPersistedRow)], rows);
    }

    private sealed record PendingHistoryDeletion(HistoryDeletion Entry, string? ImagePath = null, string? WordBorders = null);

    private sealed record HistoryIndexWrite(long Generation, HistoryIndexSnapshot? Snapshot, PendingHistoryDeletion[] Deletions,
        Task<HistoryFileStamp?> Publication)
    {
        public bool Accounted { get; set; }
    }

    private sealed record HistoryWrite(HistoryIndexWrite? Text, HistoryIndexWrite? Image, long CheckpointSubmission,
        HistoryInfo[] ExcessText, List<HistoryInfo> ExcessImages)
    {
        public Task Publication { get; } = Task.WhenAll(Text?.Publication ?? Task.CompletedTask, Image?.Publication ?? Task.CompletedTask);
    }
    #endregion Fields

    #region Constructors

    public HistoryService() : this(HistoryFileUtilities.WriteHistorySnapshotAsync)
    {
    }

    internal HistoryService(Func<HistoryInfo[], string, HistoryFileStamp?, Task<HistoryFileStamp?>> writeHistorySnapshot)
    {
        _writeHistorySnapshot = writeHistorySnapshot;
        saveTimer.Interval = new(0, 0, 0, 0, 500);
        saveTimer.Tick += SaveTimer_Tick;

        historyCacheReleaseTimer.Interval = historyCacheCheckInterval;
        historyCacheReleaseTimer.Tick += HistoryCacheReleaseTimer_Tick;
    }

    #endregion Constructors

    #region Properties

    public Bitmap? CachedBitmap { get; set; }
    private nint? _cachedBitmapHandle;

    #endregion Properties

    #region Public Methods

    public void CacheLastBitmap(Bitmap bmp)
    {
        // Acquire the HBITMAP first so a failure here doesn't leave CachedBitmap
        // pointing at a bitmap whose handle we never recorded.
        nint newHandle = bmp.GetHbitmap();

        DisposeCachedBitmap();
        CachedBitmap = bmp;
        _cachedBitmapHandle = newHandle;
    }

    public void DeleteHistory()
    {
        saveTimer.Stop();
        if (_historyWrite is HistoryWrite write)
        {
            _historyWrite = null;
            // Drain publication without acknowledging a snapshot we're about to delete.
            write.Publication.GetAwaiter().GetResult();
        }

        // First, and outside the history folder: TryDeleteHistoryDirectory is not awaited.
        HistorySyncJournalUtilities.RecordCleared();
        _historyDeletionRejectedSinceFlush = false;

        ReleaseLoadedHistoriesCore();
        DisposeCachedBitmap();

        FileUtilities.TryDeleteHistoryDirectory();
        TextItemDeleted?.Invoke(null);
    }

    public List<HistoryInfo> GetEditWindows()
    {
        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        return [.. HistoryTextOnly];
    }

    public HistoryInfo? GetLastFullScreenGrabInfo()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return HistoryWithImage.Where(h => h.SourceMode == TextGrabMode.Fullscreen).LastOrDefault();
    }

    public bool HasAnyFullscreenHistory()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return HistoryWithImage.Any(h => h.SourceMode == TextGrabMode.Fullscreen);
    }

    public bool GetLastHistoryAsGrabFrame()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        HistoryInfo? lastHistoryItem = HistoryFileUtilities.GetMostRecentGrab(HistoryWithImage);

        if (lastHistoryItem is not HistoryInfo historyInfo)
            return false;

        GrabFrame grabFrame = new(historyInfo);

        try { grabFrame.Show(); }
        catch { return false; }
        return true;
    }

    public string GetLastTextHistory()
    {
        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        HistoryInfo? lastHistoryItem = HistoryTextOnly.LastOrDefault();

        if (lastHistoryItem is not HistoryInfo historyInfo)
            return string.Empty;

        return historyInfo.TextContent;
    }

    public List<HistoryInfo> GetRecentGrabs()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return [.. HistoryWithImage.Where(history => !history.IsPdfDocument)];
    }

    public List<HistoryInfo> GetRecentPdfDocuments()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return [.. HistoryWithImage.Where(history => history.IsPdfDocument)];
    }

    public List<HistoryInfo> GetRecentFiles()
    {
        List<HistoryInfo> recentFiles = WithRecentFilesLock(() => HistoryFileUtilities.LoadHistoryBlocking("RecentFiles").HistoryItems);
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return [.. recentFiles.Concat(HistoryWithImage.Where(history => history.IsPdfDocument))
            .Where(history => !string.IsNullOrWhiteSpace(history.SourcePath))
            .OrderByDescending(history => history.CaptureDateTime)
            .DistinctBy(history => history.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Take(10)];
    }

    public void RecordRecentFile(string path, OpenContentKind kind)
    {
        if (!DefaultSettings.UseHistory)
            return;

        string fullPath = Path.GetFullPath(path);
        WithRecentFilesLock(() =>
        {
            List<HistoryInfo> recentFiles = HistoryFileUtilities.LoadHistoryBlocking("RecentFiles").HistoryItems;
            recentFiles.RemoveAll(history => string.Equals(history.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
            recentFiles.Insert(0, new HistoryInfo
            {
                ID = Guid.NewGuid().ToString(),
                SourcePath = fullPath,
                SourceContentKind = kind,
                CaptureDateTime = DateTimeOffset.Now,
            });
            string json = JsonSerializer.Serialize(recentFiles.OrderByDescending(history => history.CaptureDateTime).Take(10));
            bool saved = Task.Run(() => FileUtilities.SaveTextFile(json, "RecentFiles.json", FileStorageKind.WithHistory)).GetAwaiter().GetResult();
            if (!saved)
                throw new IOException("Failed to save recent files history.");
            return true;
        });
    }

    /// <summary>Removes a file from the recent files list (and any PDF history entry for the same path).</summary>
    public void RemoveRecentFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string fullPath = Path.GetFullPath(path);
        WithRecentFilesLock(() =>
        {
            List<HistoryInfo> recentFiles = HistoryFileUtilities.LoadHistoryBlocking("RecentFiles").HistoryItems;
            if (recentFiles.RemoveAll(history => string.Equals(history.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                string json = JsonSerializer.Serialize(recentFiles);
                bool saved = Task.Run(() => FileUtilities.SaveTextFile(json, "RecentFiles.json", FileStorageKind.WithHistory)).GetAwaiter().GetResult();
                if (!saved)
                    throw new IOException("Failed to save recent files history.");
            }
            return true;
        });

        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        foreach (HistoryInfo pdf in HistoryWithImage
            .Where(h => h.IsPdfDocument && string.Equals(h.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            RemoveImageHistoryItem(pdf);
        }
    }

    private static T WithRecentFilesLock<T>(Func<T> action)
    {
        string historyPath = Task.Run(FileUtilities.GetPathToHistory).GetAwaiter().GetResult();
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(historyPath).ToUpperInvariant())));
        using Mutex mutex = new(false, $"Local\\TextGrabRecentFiles-{pathHash}");
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
                throw new TimeoutException("Timed out waiting for recent files history.");
            return action();
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }

    public void PopulateMenuItemWithRecentFiles(MenuItem menu, EditTextWindow window)
    {
        menu.Items.Clear();
        foreach (HistoryInfo history in GetRecentFiles())
        {
            MenuItem item = new()
            {
                Header = $"{history.CaptureDateTime.Humanize().Trim()} | {Path.GetFileName(history.SourcePath)}",
                ToolTip = history.SourcePath,
            };
            if (history.IsPdfDocument && !string.IsNullOrWhiteSpace(history.ImagePath))
            {
                item.Tag = history.ID;
                item.Click += RecentGrabMenuItem_Click;
            }
            else
            {
                string path = history.SourcePath;
                item.Click += async (_, _) => await window.OpenPath(path);
            }
            menu.Items.Add(item);
        }
        menu.IsEnabled = menu.Items.Count > 0;
    }

    public bool HasAnyRecentGrabs()
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return HistoryWithImage.Any(history => !history.IsPdfDocument);
    }

    public async Task LoadHistories(bool textReplacedOnDisk = false, bool imageReplacedOnDisk = false)
    {
        historyCacheReleaseTimer.Stop();

        // Only an intentional replacement (settings import) can discard a dirty cache.
        if (textReplacedOnDisk || !_textHistoryDirty)
            ReleaseTextHistory();
        if (imageReplacedOnDisk || !_imageHistoryDirty)
            ReleaseImageHistory();

        if (!HasPendingWrite)
        {
            saveTimer.Stop();
            _consecutiveFailedWrites = 0;
        }

        if (!_textHistoryLoaded)
        {
            HistoryFileStamp stamp = HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryTextOnly));
            var loaded = await HistoryFileUtilities.LoadHistoryAsync(nameof(HistoryTextOnly));
            if (!_textHistoryLoaded)
                SetLoadedTextHistory(loaded, stamp);
        }

        if (!_imageHistoryLoaded)
        {
            HistoryFileStamp stamp = HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryWithImage));
            var loaded = await HistoryFileUtilities.LoadHistoryAsync(nameof(HistoryWithImage));
            if (!_imageHistoryLoaded)
                SetLoadedImageHistory(loaded, stamp);
        }

        TouchHistoryCache();
        HistoriesReloaded?.Invoke();
    }

    public async Task PopulateMenuItemWithRecentGrabs(MenuItem recentGrabsMenuItem)
    {
        await PopulateMenuItemWithImageHistory(recentGrabsMenuItem, GetRecentGrabs());
    }

    public async Task PopulateMenuItemWithRecentPdfs(MenuItem recentPdfsMenuItem)
    {
        await PopulateMenuItemWithImageHistory(recentPdfsMenuItem, GetRecentPdfDocuments());
    }

    private async Task PopulateMenuItemWithImageHistory(MenuItem historyMenuItem, List<HistoryInfo> historyItems)
    {
        historyItems = [.. historyItems.OrderByDescending(x => x.CaptureDateTime).Take(10)];

        ClearRecentGrabsMenuItems(historyMenuItem);

        if (historyItems.Count < 1)
        {
            historyMenuItem.IsEnabled = false;
            return;
        }

        historyMenuItem.IsEnabled = true;

        string historyBasePath = await FileUtilities.GetPathToHistory();

        foreach (HistoryInfo history in historyItems)
        {
            string imageFullPath = Path.Combine(historyBasePath, history.ImagePath);
            if (string.IsNullOrWhiteSpace(history.ImagePath) || !File.Exists(imageFullPath))
                continue;

            MenuItem menuItem = new() { Tag = history.ID };
            menuItem.Click += RecentGrabMenuItem_Click;

            string snippet = history.TextContent.Trim().Replace("\t", " ").MakeStringSingleLine().Truncate(40);
            string sourceName = history.IsPdfDocument && !string.IsNullOrWhiteSpace(history.SourcePath)
                ? $"{Path.GetFileName(history.SourcePath)} | "
                : string.Empty;
            menuItem.Header = $"{history.CaptureDateTime.Humanize().Trim()} | {sourceName}{snippet}";
            menuItem.Icon = new SymbolIcon
            {
                Symbol = history.IsPdfDocument
                    ? SymbolRegular.DocumentSearch24
                    : history.EditorMode switch
                {
                    EtwEditorMode.Spreadsheet => SymbolRegular.Table24,
                    EtwEditorMode.Markdown => SymbolRegular.Markdown20,
                    EtwEditorMode.Code => SymbolRegular.Code24,
                    _ => SymbolRegular.TextT24,
                },
            };
            historyMenuItem.Items.Add(menuItem);
        }
    }

    public void ClearRecentGrabsMenuItems(MenuItem recentGrabsMenuItem)
    {
        foreach (object item in recentGrabsMenuItem.Items)
        {
            if (item is MenuItem oldItem)
                oldItem.Click -= RecentGrabMenuItem_Click;
        }
        recentGrabsMenuItem.Items.Clear();
    }

    private void RecentGrabMenuItem_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem menuItem || menuItem.Tag is not string historyId)
            return;

        HistoryInfo? selectedHistory = GetImageHistoryById(historyId);
        if (selectedHistory is null)
        {
            menuItem.IsEnabled = false;
            return;
        }

        GrabFrame grabFrame = selectedHistory.IsPdfDocument
            && !string.IsNullOrWhiteSpace(selectedHistory.SourcePath)
            && File.Exists(selectedHistory.SourcePath)
                ? new GrabFrame(selectedHistory, selectedHistory.SourcePath)
                : new GrabFrame(selectedHistory);
        try { grabFrame.Show(); }
        catch { menuItem.IsEnabled = false; }
    }

    public void SaveToHistory(GrabFrame grabFrameToSave) => SaveGrabFrameToHistory(grabFrameToSave.AsHistoryItem);

    internal void SaveGrabFrameToHistory(Func<HistoryInfo> captureHistory)
    {
        if (!DefaultSettings.UseHistory)
            return;

        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        HistoryInfo historyInfo = captureHistory();
        string imgRandomName = Guid.NewGuid().ToString();
        HistoryInfo? prevHistory = string.IsNullOrEmpty(historyInfo.ID)
            ? null
            : HistoryWithImage.FirstOrDefault(h => h.ID == historyInfo.ID);

        if (prevHistory is null)
        {
            if (historyInfo.ImageContent is null)
                return;

            historyInfo.ImagePath = $"{imgRandomName}.bmp";
        }
        else
        {
            historyInfo.ImagePath = string.IsNullOrWhiteSpace(prevHistory.ImagePath)
                ? $"{imgRandomName}.bmp"
                : prevHistory.ImagePath;
            HistoryWithImage.Remove(prevHistory);
            prevHistory.ClearTransientImage();
            prevHistory.ClearTransientWordBorderData();
        }

        if (string.IsNullOrEmpty(historyInfo.ID))
            historyInfo.ID = Guid.NewGuid().ToString();

        HistoryFileUtilities.NormalizeHistoryCompatibilityData(historyInfo);
        HistoryFileUtilities.PersistWordBorderData(historyInfo);

        if (historyInfo.ImageContent is not null && !string.IsNullOrWhiteSpace(historyInfo.ImagePath))
            FileUtilities.SaveImageFile(historyInfo.ImageContent, historyInfo.ImagePath, FileStorageKind.WithHistory);

        historyInfo.ClearTransientImage();
        HistoryWithImage.Add(historyInfo);

        MarkHistoryDirty(HistorySyncList.Image);
    }

    public void SaveToHistory(HistoryInfo infoFromFullscreenGrab)
    {
        if (!DefaultSettings.UseHistory || infoFromFullscreenGrab.ImageContent is null)
            return;

        EnsureImageHistoryLoaded();
        TouchHistoryCache();

        if (string.IsNullOrWhiteSpace(infoFromFullscreenGrab.ID))
            infoFromFullscreenGrab.ID = Guid.NewGuid().ToString();

        string imgRandomName = Guid.NewGuid().ToString();

        FileUtilities.SaveImageFile(infoFromFullscreenGrab.ImageContent, $"{imgRandomName}.bmp", FileStorageKind.WithHistory);

        infoFromFullscreenGrab.ImagePath = $"{imgRandomName}.bmp";

        HistoryFileUtilities.NormalizeHistoryCompatibilityData(infoFromFullscreenGrab);
        HistoryFileUtilities.PersistWordBorderData(infoFromFullscreenGrab);
        infoFromFullscreenGrab.ClearTransientImage();
        HistoryWithImage.Add(infoFromFullscreenGrab);

        DisposeCachedBitmap();

        MarkHistoryDirty(HistorySyncList.Image);
    }

    public void SaveToHistory(EditTextWindow etwToSave)
    {
        if (!DefaultSettings.UseHistory)
            return;

        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        HistoryInfo historyInfo = etwToSave.AsHistoryItem();
        HistoryFileUtilities.NormalizeHistoryCompatibilityData(historyInfo);

        bool updatedExistingItem = !string.IsNullOrWhiteSpace(historyInfo.ID)
            && HistoryTextOnly.RemoveAll(history =>
                history.SourceMode == TextGrabMode.EditText
                && history.ID == historyInfo.ID) > 0;

        if (!updatedExistingItem)
        {
            HistoryInfo? sameTextItem = HistoryTextOnly.FirstOrDefault(history =>
                history.SourceMode == TextGrabMode.EditText
                && history.TextContent == historyInfo.TextContent);

            if (sameTextItem is not null)
            {
                historyInfo.ID = sameTextItem.ID;
                historyInfo.SyncRevision = sameTextItem.SyncRevision;
                HistoryTextOnly.Remove(sameTextItem);
            }
        }

        HistoryTextOnly.Add(historyInfo);

        MarkHistoryDirty(HistorySyncList.Text);
    }

    /// <summary>
    /// <see cref="SaveToHistory(EditTextWindow)"/>, or false when history can't be read right now, so that the
    /// text wasn't added to it.
    /// </summary>
    internal bool TrySaveToHistory(EditTextWindow etwToSave)
    {
        if (DefaultSettings.UseHistory && !TryLoadTextHistory())
            return false;

        SaveToHistory(etwToSave);
        return true;
    }

    /// <summary>Writes history now. Returns false when a text item hasn't reached the disk; it is tried again later.</summary>
    internal bool TryWriteTextHistory()
    {
        WriteHistory();
        return !_textHistoryDirty;
    }

    public void WriteHistory()
    {
        if (_historyWrite is HistoryWrite write)
            CompleteHistoryWrite(write, scheduleRetry: false);

        if (HasPendingWrite)
            CompleteHistoryWrite(StartHistoryWrite());
    }

    // Call immediately before replacing the indexes on disk, without flushing other dirty changes.
    internal void FinishInFlightHistoryWrite()
    {
        if (_historyWrite is HistoryWrite write)
            CompleteHistoryWrite(write);
    }

    /// <summary>
    /// Removes a text item and journals the deletion when the index is published.
    /// </summary>
    public void RemoveTextHistoryItem(HistoryInfo historyItem)
    {
        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        if (!HistoryTextOnly.Remove(historyItem))
            return;

        bool hasId = !string.IsNullOrWhiteSpace(historyItem.ID);
        if (hasId)
            _pendingHistoryDeletes.Add(new(new HistoryDeletion(historyItem.ID, DateTimeOffset.UtcNow, HistorySyncJournalUtilities.TextList)));

        MarkHistoryDirty(HistorySyncList.Text);

        if (hasId)
            TextItemDeleted?.Invoke(historyItem.ID);
    }

    /// <summary>
    /// Removes an image item, then journals the deletion and cleans up its files after publication.
    /// </summary>
    public void RemoveImageHistoryItem(HistoryInfo historyItem)
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        int index = HistoryWithImage.IndexOf(historyItem);
        if (index < 0)
            return;

        HistoryInfo removed = HistoryWithImage[index];
        HistoryWithImage.RemoveAt(index);
        _pendingHistoryDeletes.Add(new(new HistoryDeletion(removed.ID, DateTimeOffset.UtcNow, HistorySyncJournalUtilities.ImageList),
            removed.ImagePath, removed.WordBorderInfoFileName));

        // Inline word boxes can still be part of the persisted row used for rebase.
        removed.ClearTransientImage();
        MarkHistoryDirty(HistorySyncList.Image);
    }

    public HistoryInfo? GetImageHistoryById(string historyId)
    {
        if (string.IsNullOrWhiteSpace(historyId))
            return null;

        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        return HistoryWithImage.FirstOrDefault(history => history.ID == historyId);
    }

    public HistoryInfo? GetTextHistoryById(string historyId)
    {
        if (string.IsNullOrWhiteSpace(historyId))
            return null;

        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        return HistoryTextOnly.FirstOrDefault(history => history.ID == historyId);
    }

    public Task<List<WordBorderInfo>> GetWordBorderInfosAsync(HistoryInfo history)
    {
        TouchHistoryCache();
        return HistoryFileUtilities.GetWordBorderInfosAsync(history);
    }

    public void ReleaseLoadedHistories()
    {
        if (HasPendingWrite)
            WriteHistory();

        if (!HasPendingWrite)
            ReleaseLoadedHistoriesCore();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        saveTimer.Stop();
        saveTimer.Tick -= SaveTimer_Tick;

        historyCacheReleaseTimer.Stop();
        historyCacheReleaseTimer.Tick -= HistoryCacheReleaseTimer_Tick;

        if (HasPendingWrite)
            WriteHistory();

        DisposeCachedBitmap();
        ReleaseLoadedHistoriesCore();

        GC.SuppressFinalize(this);
    }

    #endregion Public Methods

    #region Private Methods

    private HistoryWrite StartHistoryWrite()
    {
        HistoryIndexSnapshot? text = null;
        HistoryIndexSnapshot? image = null;
        HistoryInfo[] excessText = [];
        List<HistoryInfo> excessImages = [];
        if (_textHistoryDirty && TryRefreshHistoryForWrite(HistorySyncList.Text))
        {
            HistoryFileUtilities.NormalizeHistoryCompatibilityData(HistoryTextOnly);
            HistoryInfo[] ordered = [.. HistoryTextOnly.OrderBy(row => row.CaptureDateTime)];
            int trimCount = Math.Max(0, ordered.Length - HistoryFileUtilities.MaxHistoryTextOnly);
            excessText = ordered[..trimCount];
            text = HistoryIndexSnapshot.Capture(trimCount == 0 ? ordered : ordered[trimCount..]);
        }
        if (_imageHistoryDirty && TryRefreshHistoryForWrite(HistorySyncList.Image))
        {
            excessImages = HistoryFileUtilities.GetExcessVisualHistoryItems(HistoryWithImage);
            List<HistoryInfo> retained = excessImages.Count == 0
                ? HistoryWithImage
                : [.. HistoryWithImage.Except<HistoryInfo>(excessImages, ReferenceEqualityComparer.Instance)];
            HistoryFileUtilities.NormalizeHistoryCompatibilityData(retained);
            HistoryFileUtilities.PersistWordBorderData(retained);
            image = HistoryIndexSnapshot.Capture([.. retained.OrderBy(row => row.CaptureDateTime)]);
        }

        HistoryIndexWrite? textWrite = _textHistoryDirty
            ? StartHistoryIndexWrite(HistorySyncList.Text, _textHistoryGeneration, text, _textIndexBaseline?.Stamp)
            : null;
        HistoryIndexWrite? imageWrite = _imageHistoryDirty
            ? StartHistoryIndexWrite(HistorySyncList.Image, _imageHistoryGeneration, image, _imageIndexBaseline?.Stamp,
                after: textWrite?.Publication)
            : null;
        return _historyWrite = new HistoryWrite(textWrite, imageWrite, _lastCheckpointSubmission, excessText, excessImages);
    }

    private HistoryIndexWrite StartHistoryIndexWrite(HistorySyncList list, long generation, HistoryIndexSnapshot? snapshot,
        HistoryFileStamp? expected, Task? after = null)
    {
        bool text = list == HistorySyncList.Text;
        string fileName = text ? nameof(HistoryTextOnly) : nameof(HistoryWithImage);
        string journalList = HistoryJournalList(list);
        if (snapshot is not null && _pendingHistoryDeletes.Count != 0)
        {
            // A row recreated before this write is not a user deletion, even if retention drops it.
            HashSet<string> liveIds = (text ? HistoryTextOnly : HistoryWithImage).Select(row => row.ID).ToHashSet();
            _pendingHistoryDeletes.RemoveAll(deletion => deletion.Entry.List == journalList && liveIds.Contains(deletion.Entry.Id));
        }
        PendingHistoryDeletion[] deletions = [.. _pendingHistoryDeletes.Where(deletion => deletion.Entry.List == journalList)];
        // A rejected refresh leaves the generation dirty and counts as a failed write.
        Task<HistoryFileStamp?> publication = snapshot is null
            ? Task.FromResult<HistoryFileStamp?>(null)
            : Task.Run(async () =>
            {
                if (after is not null)
                    await after.ConfigureAwait(false);
                return await _writeHistorySnapshot(snapshot.Values, fileName, expected).ConfigureAwait(false);
            });
        return new(generation, snapshot, deletions, publication);
    }

    private void CompleteHistoryWrite(HistoryWrite write, bool scheduleRetry = true)
    {
        // An explicit flush, import, clear, or exit may already have joined this task.
        if (!ReferenceEquals(_historyWrite, write))
            return;

        write.Publication.GetAwaiter().GetResult();
        TryAccountForIndexWrite(write, HistorySyncList.Text);
        TryAccountForIndexWrite(write, HistorySyncList.Image);
        if (!ReferenceEquals(_historyWrite, write))
            return;

        _historyWrite = null;
        if ((write.Text is HistoryIndexWrite text && text.Publication.Result is null)
            || (write.Image is HistoryIndexWrite image && image.Publication.Result is null))
        {
            RecordFailedWrite(scheduleRetry);
        }
        else
            _consecutiveFailedWrites = 0;
    }

    private bool TryAccountForIndexWrite(HistoryWrite write, HistorySyncList list)
    {
        HistoryIndexWrite? index = list == HistorySyncList.Text ? write.Text : write.Image;
        if (!ReferenceEquals(_historyWrite, write) || index is null || index.Accounted)
            return true;

        if (!index.Publication.IsCompleted)
            return false;

        index.Accounted = true;
        if (index.Publication.GetAwaiter().GetResult() is not HistoryFileStamp stamp)
            return true;

        CompleteHistoryDeletions(index.Deletions);
        if (list == HistorySyncList.Text)
        {
            if (write.ExcessText.Length != 0)
            {
                // Edits queued during publication replace their rows; keep those replacements.
                HashSet<HistoryInfo> trimmed = new(write.ExcessText, ReferenceEqualityComparer.Instance);
                HistoryTextOnly.RemoveAll(trimmed.Contains);
            }
            if (_textHistoryGeneration == index.Generation)
                _textHistoryDirty = false;
            _textIndexBaseline = new(stamp, index.Snapshot!);
            TextHistoryWritten?.Invoke(write.CheckpointSubmission);
        }
        else
        {
            _imageIndexBaseline = new(stamp, index.Snapshot!);
            FinishImageHistoryWrite(index.Generation, write.ExcessImages, stamp);
        }

        return true;
    }

    private void FinishImageHistoryWrite(long generation, List<HistoryInfo> excessImages, HistoryFileStamp publishedImage)
    {
        foreach (HistoryInfo image in excessImages)
        {
            HistoryWithImage.RemoveAll(row => ReferenceEquals(row, image));
            QueueImageArtifactDeletion(image.ImagePath, image.WordBorderInfoFileName);
        }
        HistoryFileUtilities.ClearTransientHistoryPayloads(excessImages);

        if (_imageHistoryGeneration != generation)
            return;

        _imageHistoryDirty = false;
        // A sidecar another process just created might not be in the index yet.
        if (HistoryFileUtilities.TryDeleteUnreferencedImageHistoryArtifacts(
            _pendingImageArtifactDeletes, HistoryWithImage, publishedImage, sweepUnusedWordBorders: IsOnlyHistoryWriter?.Invoke() is true))
        {
            _pendingImageArtifactDeletes.Clear();
        }
    }

    private void QueueImageArtifactDeletion(string? image, string? wordBorders)
    {
        if (!string.IsNullOrWhiteSpace(image))
            _pendingImageArtifactDeletes.Add(image);
        if (!string.IsNullOrWhiteSpace(wordBorders))
            _pendingImageArtifactDeletes.Add(wordBorders);
    }

    private static string HistoryJournalList(HistorySyncList list) =>
        list == HistorySyncList.Text ? HistorySyncJournalUtilities.TextList : HistorySyncJournalUtilities.ImageList;

    private void RejectHistoryDeletion(HistorySyncList list, string id)
    {
        string journalList = HistoryJournalList(list);
        _pendingHistoryDeletes.RemoveAll(deletion => deletion.Entry.List == journalList && deletion.Entry.Id == id);
        _historyDeletionRejectedSinceFlush = true;
        Debug.WriteLine($"Rejected a stale deletion of {list} history item '{id}'; keeping the newer disk version.");
    }

    private void CompleteHistoryDeletions(PendingHistoryDeletion[] deletions)
    {
        if (deletions.Length == 0)
            return;

        List<HistoryDeletion> journalEntries = [];
        foreach (PendingHistoryDeletion deletion in deletions)
        {
            _pendingHistoryDeletes.Remove(deletion);
            if (!string.IsNullOrWhiteSpace(deletion.Entry.Id))
                journalEntries.Add(deletion.Entry);
            QueueImageArtifactDeletion(deletion.ImagePath, deletion.WordBorders);
        }

        HistorySyncJournalUtilities.RecordDeletions(journalEntries);
    }

    private void DisposeCachedBitmap()
    {
        if (_cachedBitmapHandle is nint bmpH)
        {
            NativeMethods.DeleteObject(bmpH);
            _cachedBitmapHandle = null;
        }

        CachedBitmap?.Dispose();
        CachedBitmap = null;
    }

    private void EnsureImageHistoryLoaded()
    {
        if (_imageHistoryLoaded)
            return;

        HistoryFileStamp stamp = HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryWithImage));
        SetLoadedImageHistory(HistoryFileUtilities.LoadHistoryBlocking(nameof(HistoryWithImage)), stamp);
    }

    private void SetLoadedImageHistory((List<HistoryInfo> Items, bool NeedsRewrite) loaded, HistoryFileStamp stamp)
    {
        HistoryWithImage = loaded.Items;
        _imageHistoryLoaded = true;
        // Both normalizers mutate, so neither may be short-circuited away by the other.
        bool normalizedIds = HistoryFileUtilities.NormalizeHistoryIds(HistoryWithImage);
        bool normalizedCompatibilityData = HistoryFileUtilities.NormalizeHistoryCompatibilityData(HistoryWithImage);
        bool migratedSidecars = HistoryFileUtilities.EnsureWordBorderSidecarFiles(HistoryWithImage);
        _imageIndexBaseline = new(stamp, HistoryIndexSnapshot.Capture([.. HistoryWithImage]));

        if (normalizedIds || loaded.NeedsRewrite || normalizedCompatibilityData || migratedSidecars)
            MarkHistoryDirty(HistorySyncList.Image);
    }

    private void EnsureTextHistoryLoaded()
    {
        if (_textHistoryLoaded)
            return;

        // Before reading, so a write that lands in between still shows as a change.
        HistoryFileStamp stamp = HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryTextOnly));
        SetLoadedTextHistory(HistoryFileUtilities.LoadHistoryBlocking(nameof(HistoryTextOnly)), stamp);
    }

    private bool TryLoadTextHistory()
    {
        try
        {
            EnsureTextHistoryLoaded();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not read the text history to save to it. {ex}");
            return false;
        }
    }

    private void SetLoadedTextHistory((List<HistoryInfo> Items, bool NeedsRewrite) loaded, HistoryFileStamp stamp)
    {
        HistoryTextOnly = loaded.Items;
        _textHistoryLoaded = true;
        // Both normalizers mutate, so neither may be short-circuited away by the other.
        bool normalizedIds = HistoryFileUtilities.NormalizeHistoryIds(HistoryTextOnly);
        bool normalizedCompatibilityData = HistoryFileUtilities.NormalizeHistoryCompatibilityData(HistoryTextOnly);
        _textIndexBaseline = new(stamp, HistoryIndexSnapshot.Capture([.. HistoryTextOnly]));

        if (normalizedIds || loaded.NeedsRewrite || normalizedCompatibilityData)
            MarkHistoryDirty(HistorySyncList.Text);
    }

    private void HistoryCacheReleaseTimer_Tick(object? sender, EventArgs e)
    {
        if (HasPendingWrite)
            return;

        if (_lastHistoryAccessUtc == DateTimeOffset.MinValue)
            return;

        if (DateTimeOffset.UtcNow - _lastHistoryAccessUtc < historyCacheIdleLifetime)
            return;

        ReleaseLoadedHistoriesCore();
    }

    private void MarkHistoryDirty(HistorySyncList list)
    {
        if (list == HistorySyncList.Text)
        {
            _textHistoryGeneration++;
            _textHistoryDirty = true;
        }
        else
        {
            _imageHistoryGeneration++;
            _imageHistoryDirty = true;
        }

        TouchHistoryCache();
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void RecordFailedWrite(bool scheduleRetry)
    {
        // A reader may hold an index without delete sharing. Retry the pending work for a limited
        // time; after that, the next change or exit can try again.
        _consecutiveFailedWrites++;
        if (scheduleRetry && _consecutiveFailedWrites < MaxConsecutiveFailedWrites && !_disposed)
            saveTimer.Start();
        else if (_consecutiveFailedWrites == MaxConsecutiveFailedWrites)
        {
            Debug.WriteLine($"Saving history failed {MaxConsecutiveFailedWrites} times in a row. Waiting for the next change to try again.");
        }
    }

    private void ReleaseLoadedHistoriesCore()
    {
        ReleaseTextHistory();
        ReleaseImageHistory();
        _consecutiveFailedWrites = 0;
        _lastHistoryAccessUtc = DateTimeOffset.MinValue;
        historyCacheReleaseTimer.Stop();
    }

    private void ReleaseTextHistory()
    {
        HistoryTextOnly.Clear();
        _textHistoryLoaded = false;
        _textHistoryDirty = false;
        _textIndexBaseline = null;
        _pendingHistoryDeletes.RemoveAll(deletion => deletion.Entry.List == HistorySyncJournalUtilities.TextList);
    }

    private void ReleaseImageHistory()
    {
        HistoryFileUtilities.ClearTransientHistoryPayloads(HistoryWithImage);
        HistoryWithImage.Clear();
        _imageHistoryLoaded = false;
        _imageHistoryDirty = false;
        _imageIndexBaseline = null;
        _pendingHistoryDeletes.RemoveAll(deletion => deletion.Entry.List == HistorySyncJournalUtilities.ImageList);
        _pendingImageArtifactDeletes.Clear();
    }

    private async void SaveTimer_Tick(object? sender, EventArgs e)
    {
        if (_historyWrite is not null)
            return; // Keep the timer armed for changes made during publication.

        saveTimer.Stop();
        DisposeCachedBitmap();
        if (!HasPendingWrite)
            return;

        HistoryWrite write = StartHistoryWrite();
        if (write.Text is HistoryIndexWrite text)
        {
            await text.Publication;
            TryAccountForIndexWrite(write, HistorySyncList.Text);
        }
        await write.Publication;
        CompleteHistoryWrite(write);
    }

    private void TouchHistoryCache()
    {
        _lastHistoryAccessUtc = DateTimeOffset.UtcNow;

        if (_textHistoryLoaded || _imageHistoryLoaded)
            historyCacheReleaseTimer.Start();
    }

    #endregion Private Methods
}
