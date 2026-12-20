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
    private readonly List<HistoryInfo> _unpublishedImageDeletes = [];
    private bool HasPendingWrite => _textHistoryDirty || _imageHistoryDirty;
    private long _textHistoryGeneration;
    private long _imageHistoryGeneration;
    private HistoryWrite? _historyWrite;
    private readonly Func<HistoryInfo[], string, HistoryFileStamp?, Task<HistoryFileStamp?>> _writeHistorySnapshot;
    private int _consecutiveFailedWrites;
    private bool _disposed;
    private DateTimeOffset _lastHistoryAccessUtc = DateTimeOffset.MinValue;

    private sealed record HistoryIndexBaseline(HistoryFileStamp Stamp, HistoryInfo[] Rows);

    private sealed record HistoryWrite(
        long? TextGeneration, long? ImageGeneration, long CheckpointSubmission,
        HistoryInfo[]? TextRows, HistoryInfo[]? ImageRows, List<HistoryInfo> ExcessImages,
        Task<(HistoryFileStamp? TextStamp, HistoryFileStamp? ImageStamp)> Publication);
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

    public void SaveToHistory(GrabFrame grabFrameToSave)
    {
        if (!DefaultSettings.UseHistory)
            return;

        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        HistoryInfo historyInfo = grabFrameToSave.AsHistoryItem();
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

    public void WriteHistory()
    {
        if (_historyWrite is HistoryWrite write)
            CompleteHistoryWrite(write, write.Publication.GetAwaiter().GetResult(), scheduleRetry: false);

        if (HasPendingWrite)
        {
            HistoryWrite latest = StartHistoryWrite();
            CompleteHistoryWrite(latest, latest.Publication.GetAwaiter().GetResult());
        }
    }

    // Call immediately before replacing the indexes on disk, without flushing other dirty changes.
    internal void FinishInFlightHistoryWrite()
    {
        if (_historyWrite is HistoryWrite write)
            CompleteHistoryWrite(write, write.Publication.GetAwaiter().GetResult());
    }

    /// <summary>
    /// Deletes a text item at the user's request, and records the deletion in the sync journal.
    /// </summary>
    public void RemoveTextHistoryItem(HistoryInfo historyItem)
    {
        EnsureTextHistoryLoaded();
        TouchHistoryCache();
        if (!HistoryTextOnly.Remove(historyItem))
            return;

        bool hasId = !string.IsNullOrWhiteSpace(historyItem.ID);
        if (hasId)
            HistorySyncJournalUtilities.RecordDeletion(historyItem.ID, HistorySyncJournalUtilities.TextList);

        MarkHistoryDirty(HistorySyncList.Text);

        if (hasId)
            TextItemDeleted?.Invoke(historyItem.ID);
    }

    /// <summary>
    /// Deletes an image item and its files at the user's request, and records the deletion in the
    /// sync journal.
    /// </summary>
    public void RemoveImageHistoryItem(HistoryInfo historyItem) =>
        RemoveImageHistoryItem(historyItem, deferArtifactDeletion: false);

    private void RemoveImageHistoryItem(HistoryInfo historyItem, bool deferArtifactDeletion)
    {
        EnsureImageHistoryLoaded();
        TouchHistoryCache();
        if (!HistoryWithImage.Remove(historyItem))
            return;

        if (!string.IsNullOrWhiteSpace(historyItem.ID))
            HistorySyncJournalUtilities.RecordDeletion(historyItem.ID, HistorySyncJournalUtilities.ImageList);

        historyItem.ClearTransientImage();
        historyItem.ClearTransientWordBorderData();
        if (deferArtifactDeletion)
            _unpublishedImageDeletes.Add(historyItem);
        else
            HistoryFileUtilities.DeleteHistoryArtifacts(historyItem);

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
        HistoryInfo[]? text = null;
        HistoryInfo[]? image = null;
        HistoryInfo[]? textRows = null;
        HistoryInfo[]? imageRows = null;
        List<HistoryInfo> excessImages = [];
        if (_textHistoryDirty && TryRefreshHistoryForWrite(HistorySyncList.Text))
        {
            HistoryFileUtilities.NormalizeHistoryCompatibilityData(HistoryTextOnly);
            textRows = [.. HistoryTextOnly];
            text = HistoryFileUtilities.SnapshotHistoryForWrite(HistoryTextOnly, HistoryFileUtilities.MaxHistoryTextOnly);
        }
        if (_imageHistoryDirty && TryRefreshHistoryForWrite(HistorySyncList.Image))
        {
            excessImages = HistoryFileUtilities.GetExcessVisualHistoryItems(HistoryWithImage);
            List<HistoryInfo> retained = excessImages.Count == 0
                ? HistoryWithImage
                : [.. HistoryWithImage.Except<HistoryInfo>(excessImages, ReferenceEqualityComparer.Instance)];
            HistoryFileUtilities.NormalizeHistoryCompatibilityData(retained);
            HistoryFileUtilities.PersistWordBorderData(retained);
            imageRows = [.. retained];
            image = HistoryFileUtilities.SnapshotHistoryForWrite(
                retained, HistoryFileUtilities.MaxHistoryWithImages + HistoryFileUtilities.MaxHistoryPdfDocuments);
        }

        HistoryFileStamp? expectedText = _textIndexBaseline?.Stamp;
        HistoryFileStamp? expectedImage = _imageIndexBaseline?.Stamp;
        return _historyWrite = new HistoryWrite(
            _textHistoryDirty ? _textHistoryGeneration : null,
            _imageHistoryDirty ? _imageHistoryGeneration : null,
            _lastCheckpointSubmission,
            textRows, imageRows, excessImages,
            Task.Run(async () =>
            {
                HistoryFileStamp? textStamp = text is null ? null : await _writeHistorySnapshot(text, nameof(HistoryTextOnly), expectedText);
                HistoryFileStamp? imageStamp = image is null ? null : await _writeHistorySnapshot(image, nameof(HistoryWithImage), expectedImage);
                return (textStamp, imageStamp);
            }));
    }

    private void CompleteHistoryWrite(HistoryWrite write,
        (HistoryFileStamp? TextStamp, HistoryFileStamp? ImageStamp) result, bool scheduleRetry = true)
    {
        // An explicit flush, import, clear, or exit may already have joined this task.
        if (!ReferenceEquals(_historyWrite, write))
            return;

        (HistoryFileStamp? textStamp, HistoryFileStamp? imageStamp) = result;
        _historyWrite = null;

        if (textStamp is HistoryFileStamp stamp)
        {
            if (_textHistoryGeneration == write.TextGeneration)
                _textHistoryDirty = false;
            _textIndexBaseline = new(stamp, write.TextRows!);
        }
        if (imageStamp is HistoryFileStamp publishedImage)
        {
            _imageIndexBaseline = new(publishedImage, write.ImageRows!);
            FinishImageHistoryWrite(write, publishedImage);
        }

        if ((write.TextGeneration is not null && textStamp is null) || (write.ImageGeneration is not null && imageStamp is null))
            RecordFailedWrite(scheduleRetry);
        else
            _consecutiveFailedWrites = 0;

        if (textStamp is not null)
            TextHistoryWritten?.Invoke(write.CheckpointSubmission);
    }

    private void FinishImageHistoryWrite(HistoryWrite write, HistoryFileStamp publishedImage)
    {
        foreach (HistoryInfo image in write.ExcessImages)
        {
            HistoryWithImage.RemoveAll(row => ReferenceEquals(row, image));
            _unpublishedImageDeletes.Add(image);
        }
        HistoryFileUtilities.ClearTransientHistoryPayloads(write.ExcessImages);

        if (_imageHistoryGeneration != write.ImageGeneration)
            return;

        _imageHistoryDirty = false;
        if (HistoryFileUtilities.GetHistoryFileStamp(nameof(HistoryWithImage)) != publishedImage)
            return; // Don't clean up against an index another writer has already replaced.

        foreach (HistoryInfo removed in _unpublishedImageDeletes)
        {
            if (!HistoryWithImage.Any(row => (!string.IsNullOrEmpty(removed.ImagePath)
                    && string.Equals(row.ImagePath, removed.ImagePath, StringComparison.OrdinalIgnoreCase))
                || (removed.WordBorderInfoFileName is not null
                    && string.Equals(row.WordBorderInfoFileName, removed.WordBorderInfoFileName, StringComparison.OrdinalIgnoreCase))))
            {
                HistoryFileUtilities.DeleteHistoryArtifacts(removed);
            }
        }
        _unpublishedImageDeletes.Clear();

        // A sidecar another process just created might not be in the index yet.
        if (IsOnlyHistoryWriter?.Invoke() is true)
            HistoryFileUtilities.DeleteUnusedWordBorderFiles(HistoryWithImage);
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
        _imageIndexBaseline = new(stamp, [.. HistoryWithImage]);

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

    private void SetLoadedTextHistory((List<HistoryInfo> Items, bool NeedsRewrite) loaded, HistoryFileStamp stamp)
    {
        HistoryTextOnly = loaded.Items;
        _textHistoryLoaded = true;
        // Both normalizers mutate, so neither may be short-circuited away by the other.
        bool normalizedIds = HistoryFileUtilities.NormalizeHistoryIds(HistoryTextOnly);
        bool normalizedCompatibilityData = HistoryFileUtilities.NormalizeHistoryCompatibilityData(HistoryTextOnly);
        _textIndexBaseline = new(stamp, [.. HistoryTextOnly]);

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
    }

    private void ReleaseImageHistory()
    {
        HistoryFileUtilities.ClearTransientHistoryPayloads(HistoryWithImage);
        HistoryWithImage.Clear();
        _imageHistoryLoaded = false;
        _imageHistoryDirty = false;
        _imageIndexBaseline = null;
        _unpublishedImageDeletes.Clear();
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
        CompleteHistoryWrite(write, await write.Publication);
    }

    private void TouchHistoryCache()
    {
        _lastHistoryAccessUtc = DateTimeOffset.UtcNow;

        if (_textHistoryLoaded || _imageHistoryLoaded)
            historyCacheReleaseTimer.Start();
    }

    #endregion Private Methods
}
