using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Text_Grab.Models;
using Text_Grab.Services;

namespace Text_Grab.Utilities;

/// <summary>
/// The on-disk half of the grab history: reading and writing the two history JSON files, the
/// word-border sidecar files beside them, the normalization passes that keep older files
/// loadable, and the retention rules that decide what gets dropped.
///
/// The headless half of what used to be HistoryService (batch 6e of the Core split). Everything
/// here is static and owns no state past the serializer options - the in-memory history lists,
/// the DispatcherTimer-driven write debounce and cache-release cycle, the cached fullscreen
/// bitmap, the recent-grabs MenuItem building and the GrabFrame / EditTextWindow construction all
/// stayed behind in <c>Text_Grab.Services.HistoryService</c>, which still owns the state these
/// functions are handed.
///
/// Retention lives here rather than with the service because the caps and the selection rule are
/// one idea: <see cref="GetExcessVisualHistoryItems"/> picks what to drop and
/// <see cref="MaxHistoryTextOnly"/> and its siblings cap what gets written.
/// </summary>
public static class HistoryFileUtilities
{
    #region Fields

    /// <summary>How many text-only history entries survive a write.</summary>
    internal const int MaxHistoryTextOnly = 100;

    /// <summary>How many image-backed (non-PDF) history entries survive a write.</summary>
    internal const int MaxHistoryWithImages = 10;

    /// <summary>How many PDF-sourced history entries survive a write.</summary>
    internal const int MaxHistoryPdfDocuments = 10;

    private const string WordBorderInfoFileSuffix = ".wordborders.json";

    private const string TextHistoryIndex = "HistoryTextOnly.json";
    private const string ImageHistoryIndex = "HistoryWithImage.json";

    /// <summary>How old a <see cref="SafeFileWriter"/> leftover must be before it is cleaned up.</summary>
    private static readonly TimeSpan StaleTempFileAge = TimeSpan.FromHours(1);

    /// <summary><c>{destination}.{id}.tmp</c> or <c>{destination}.{id}.bak.tmp</c>, as <see cref="SafeFileWriter"/> names them.</summary>
    private static readonly Regex SafeFileLeftoverName = new(
        @"^(?<destination>.+)\.[0-9a-f]{8}(?<backup>\.bak)?\.tmp$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Set once <see cref="DeleteStaleTempFiles()"/> has run in this process.</summary>
    private static int _staleTempFilesChecked;

    private static readonly AsyncLocal<bool> HistoryLanguageKindFallbackUsed = new();

    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters =
        {
            new HistoryLanguageKindJsonConverter(),
            new JsonStringEnumConverter()
        }
    };

    #endregion Fields

    #region Loading and writing

    internal static async Task<(List<HistoryInfo> HistoryItems, bool NeedsRewrite)> LoadHistoryAsync(
        string fileName, bool waitForRecoveryLease = true)
    {
        if (Interlocked.Exchange(ref _staleTempFilesChecked, 1) == 0)
            DeleteStaleTempFiles();

        string indexName = $"{fileName}.json";
        string? rawText = IsHistoryIndex(indexName)
            ? await ReadOrRecoverHistoryIndexAsync(indexName, waitForRecoveryLease).ConfigureAwait(false)
            : await FileUtilities.GetTextFileAsync(indexName, FileStorageKind.WithHistory).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(rawText))
            return ([], false);

        try
        {
            HistoryLanguageKindFallbackUsed.Value = false;
            List<HistoryInfo>? tempHistory = JsonSerializer.Deserialize<List<HistoryInfo>>(rawText, HistoryJsonOptions);

            if (tempHistory is List<HistoryInfo> jsonList && jsonList.Count > 0)
                return (tempHistory, HistoryLanguageKindFallbackUsed.Value);
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"Failed to deserialize history file '{fileName}.json' as a list. Attempting item-by-item recovery. {ex}");
            return LoadHistoryWithRecovery(rawText, fileName);
        }
        finally
        {
            HistoryLanguageKindFallbackUsed.Value = false;
        }

        return ([], false);
    }

    internal static (List<HistoryInfo> HistoryItems, bool NeedsRewrite) LoadHistoryBlocking(
        string fileName, bool waitForRecoveryLease = true)
    {
        return Task.Run(() => LoadHistoryAsync(fileName, waitForRecoveryLease)).GetAwaiter().GetResult();
    }

    private static bool IsHistoryIndex(string fileName) =>
        string.Equals(fileName, TextHistoryIndex, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, ImageHistoryIndex, StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> ReadOrRecoverHistoryIndexAsync(string indexName, bool waitForRecoveryLease)
    {
        try
        {
            string historyFolder = await FileUtilities.GetPathToHistory().ConfigureAwait(false);
            string destination = Path.Combine(historyFolder, indexName);
            string? contents = await ReadHistoryIndexAsync(destination).ConfigureAwait(false);
            if (contents is not null)
                return contents;

            using Mutex lease = (waitForRecoveryLease
                ? await SafeFileWriter.AcquireDestinationLeaseAsync(destination).ConfigureAwait(false)
                : SafeFileWriter.TryAcquireDestinationLease(destination))
                ?? throw new IOException($"Could not acquire the lease to recover history index '{destination}'.");

            // A writer may have published the index since the first open missed it.
            return await ReadHistoryIndexAsync(destination).ConfigureAwait(false)
                ?? RecoverMissingHistoryIndex(historyFolder, indexName, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not load history index '{indexName}'. {ex}");
            throw;
        }
    }

    private static async Task<string?> ReadHistoryIndexAsync(string destination)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using (stream)
        using (StreamReader reader = new(stream))
            return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static string? RecoverMissingHistoryIndex(string historyFolder, string indexName, string destination)
    {
        List<SafeFileLeftover> candidates;
        try
        {
            candidates = [.. GetSafeFileLeftovers(historyFolder, $"{indexName}.*.tmp")
                .Where(file => string.Equals(file.DestinationName, indexName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.IsBackup)
                .ThenByDescending(file => file.LastWriteTimeUtc)];
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        if (candidates.Count == 0)
            return null;

        // Clear History records its intent before deleting the folder. Don't resurrect a backup
        // (or temp) that a reader prevented it from deleting.
        DateTime? clearedBeforeUtc = HistorySyncJournalUtilities.Load().ClearedBefore?.UtcDateTime;
        string? recoveredContents = null;
        bool hasUnreadableBackup = false;
        foreach (SafeFileLeftover candidate in candidates)
        {
            if (clearedBeforeUtc is DateTime cleared && candidate.LastWriteTimeUtc <= cleared)
                continue;

            string contents = File.ReadAllText(candidate.Path);
            if (!IsCompleteHistoryIndex(contents))
            {
                Debug.WriteLine($"Ignoring incomplete history index '{candidate.Path}'.");
                hasUnreadableBackup |= candidate.IsBackup;
                continue;
            }

            File.Move(candidate.Path, destination);
            recoveredContents = contents;
            break;
        }

        if (recoveredContents is null && hasUnreadableBackup)
            throw new IOException($"No complete copy of history index '{destination}' could be recovered.");

        DateTime cutoffUtc = DateTime.UtcNow - StaleTempFileAge;
        DeleteLeftovers(candidates.Where(file => file.LastWriteTimeUtc < cutoffUtc));
        return recoveredContents;
    }

    private static bool IsCompleteHistoryIndex(string contents)
    {
        try
        {
            List<HistoryInfo?>? items = JsonSerializer.Deserialize<List<HistoryInfo?>>(contents, HistoryJsonOptions);
            return items is not null && items.All(item => item is not null);
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            HistoryLanguageKindFallbackUsed.Value = false;
        }
    }

    /// <summary>
    /// Reads one history item shaped like an element of a history file, with the options the files
    /// are read with: enums as names or numbers, the tolerant <see cref="LanguageKind"/> converter,
    /// and unknown properties ignored. Returns null for a JSON <c>null</c>.
    /// </summary>
    /// <exception cref="JsonException">A property has the wrong type.</exception>
    internal static HistoryInfo? DeserializeHistoryItem(JsonElement element)
    {
        try
        {
            return element.Deserialize<HistoryInfo>(HistoryJsonOptions);
        }
        finally
        {
            HistoryLanguageKindFallbackUsed.Value = false;
        }
    }

    private static (List<HistoryInfo> HistoryItems, bool NeedsRewrite) LoadHistoryWithRecovery(string rawText, string fileName)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(rawText);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return ([], true);

            List<HistoryInfo> recoveredHistory = [];
            bool needsRewrite = true;
            int index = 0;

            foreach (JsonElement element in document.RootElement.EnumerateArray())
            {
                try
                {
                    HistoryLanguageKindFallbackUsed.Value = false;
                    HistoryInfo? historyItem = element.Deserialize<HistoryInfo>(HistoryJsonOptions);
                    if (historyItem is not null)
                    {
                        recoveredHistory.Add(historyItem);
                        if (HistoryLanguageKindFallbackUsed.Value)
                            needsRewrite = true;
                    }
                }
                catch (JsonException ex)
                {
                    Debug.WriteLine($"Skipped invalid history item at index {index} from '{fileName}.json'. {ex}");
                }
                finally
                {
                    HistoryLanguageKindFallbackUsed.Value = false;
                }

                index++;
            }

            return (recoveredHistory, needsRewrite);
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"Failed to parse history file '{fileName}.json' during recovery. {ex}");
            return ([], true);
        }
    }

    /// <returns>Whether the file was saved. A failed save leaves the previous file whole.</returns>
    internal static bool WriteHistoryFiles(List<HistoryInfo> history, string fileName, int maxNumberToSave)
    {
        HistoryInfo[] snapshot = SnapshotHistoryForWrite(history, maxNumberToSave);
        return Task.Run(() => WriteHistorySnapshotAsync(snapshot, fileName)).GetAwaiter().GetResult() is not null;
    }

    internal static HistoryInfo[] SnapshotHistoryForWrite(List<HistoryInfo> history, int maxNumberToSave) =>
        history.OrderBy(item => item.CaptureDateTime).TakeLast(maxNumberToSave).Select(CopyPersistedRow).ToArray();

    internal static HistoryInfo CopyPersistedRow(HistoryInfo item)
    {
        HistoryInfo copy = item.ShallowCopy();
        copy.ClearTransientImage();
        copy.ManualTableColumnSeparators = item.ManualTableColumnSeparators?.ToList();
        copy.ManualTableRowSeparators = item.ManualTableRowSeparators?.ToList();
        return copy;
    }

    /// <returns>The published snapshot's stamp, or null if it could not be saved.</returns>
    internal static async Task<HistoryFileStamp?> WriteHistorySnapshotAsync(
        HistoryInfo[] snapshot, string fileName, HistoryFileStamp? expectedStamp = null)
    {
        string indexName = $"{fileName}.json";
        try
        {
            string folder = await FileUtilities.GetPathToHistory().ConfigureAwait(false);
            HistoryFileStamp stamp = default;
            bool published = await SafeFileWriter.WriteAsync(folder, indexName, path =>
            {
                // The publication lease is held here. Another writer may have won since we read the index.
                if (expectedStamp is HistoryFileStamp expected && expected != GetFileStamp(Path.Combine(folder, indexName)))
                    throw new IOException($"History index '{indexName}' changed before publication.");

                using (FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, snapshot, HistoryJsonOptions);
                    stream.Flush(flushToDisk: true);
                }

                // Stamp our file, not a version another process could publish after the lease ends.
                FileInfo temp = new(path);
                stamp = new HistoryFileStamp(temp.LastWriteTimeUtc, temp.Length);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            if (published)
                return stamp;

            Debug.WriteLine($"Failed to save history json file '{indexName}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            Debug.WriteLine($"Failed to save history json file '{indexName}'. {ex}");
        }

        return null;
    }

    /// <summary>
    /// Which version of a history file is on disk, to notice one that another process wrote. A missing
    /// file has a stamp of its own.
    /// </summary>
    internal static HistoryFileStamp GetHistoryFileStamp(string fileName) =>
        GetFileStamp(Path.Combine(GetHistoryPathBlocking(), $"{fileName}.json"));

    private static HistoryFileStamp GetFileStamp(string path)
    {
        FileInfo file = new(path);
        return file.Exists ? new HistoryFileStamp(file.LastWriteTimeUtc, file.Length) : default;
    }

    #endregion Loading and writing

    #region Normalization

    internal static bool NormalizeHistoryIds(List<HistoryInfo> historyItems)
    {
        HashSet<string> seenIds = [];
        bool updatedAnyIds = false;

        foreach (HistoryInfo historyItem in historyItems)
        {
            if (!string.IsNullOrWhiteSpace(historyItem.ID) && seenIds.Add(historyItem.ID))
                continue;

            string nextId;
            do
            {
                nextId = Guid.NewGuid().ToString();
            }
            while (!seenIds.Add(nextId));

            historyItem.ID = nextId;
            updatedAnyIds = true;
        }

        return updatedAnyIds;
    }

    internal static bool NormalizeHistoryCompatibilityData(IEnumerable<HistoryInfo> historyItems)
    {
        bool normalizedAnyHistoryItems = false;

        foreach (HistoryInfo historyItem in historyItems)
        {
            if (NormalizeHistoryCompatibilityData(historyItem))
                normalizedAnyHistoryItems = true;
        }

        return normalizedAnyHistoryItems;
    }

    internal static bool NormalizeHistoryCompatibilityData(HistoryInfo historyItem)
    {
        (string normalizedLanguageTag, LanguageKind normalizedLanguageKind, bool usedUiAutomation) =
            LanguageUtilities.NormalizePersistedLanguageIdentity(
                historyItem.LanguageKind,
                historyItem.LanguageTag,
                historyItem.UsedUiAutomation);

        if (string.Equals(historyItem.LanguageTag, normalizedLanguageTag, StringComparison.Ordinal)
            && historyItem.LanguageKind == normalizedLanguageKind
            && historyItem.UsedUiAutomation == usedUiAutomation)
        {
            return false;
        }

        historyItem.LanguageTag = normalizedLanguageTag;
        historyItem.LanguageKind = normalizedLanguageKind;
        historyItem.UsedUiAutomation = usedUiAutomation;
        return true;
    }

    #endregion Normalization

    #region Word border sidecar files

    /// <returns>Whether a successful sidecar migration changed what belongs in the index.</returns>
    internal static bool EnsureWordBorderSidecarFiles(IEnumerable<HistoryInfo> historyItems)
    {
        bool indexChanged = false;

        foreach (HistoryInfo historyItem in historyItems)
        {
            string? fileName = historyItem.WordBorderInfoFileName;
            string? inlineJson = historyItem.WordBorderInfoJson;
            if (PersistWordBorderData(historyItem)
                && (fileName != historyItem.WordBorderInfoFileName || inlineJson != historyItem.WordBorderInfoJson))
                indexChanged = true;
        }

        return indexChanged;
    }

    internal static void PersistWordBorderData(IEnumerable<HistoryInfo> historyItems)
    {
        foreach (HistoryInfo historyItem in historyItems)
            PersistWordBorderData(historyItem);
    }

    internal static bool PersistWordBorderData(HistoryInfo historyItem)
    {
        if (string.IsNullOrWhiteSpace(historyItem.WordBorderInfoJson))
            return false;

        if (string.IsNullOrWhiteSpace(historyItem.ID))
            historyItem.ID = Guid.NewGuid().ToString();

        string wordBorderInfoFileName = GetWordBorderInfoFileName(historyItem.ID);
        bool couldSaveWordBorderInfo = SaveHistoryTextFileBlocking(historyItem.WordBorderInfoJson, wordBorderInfoFileName);

        if (!couldSaveWordBorderInfo)
        {
            historyItem.WordBorderInfoFileName = null;
            return false;
        }

        historyItem.WordBorderInfoFileName = wordBorderInfoFileName;

        // When file-backed settings are enabled, the sidecar file is the authority
        // for word border data, so drop the inline JSON to reduce memory/disk usage.
        if (SettingsAccess.Current.EnableFileBackedManagedSettings)
            historyItem.ClearTransientWordBorderData();

        return true;
    }

    internal static async Task<List<WordBorderInfo>> GetWordBorderInfosAsync(HistoryInfo history)
    {
        if (!string.IsNullOrWhiteSpace(history.WordBorderInfoFileName))
        {
            // Sanitize the persisted file name to prevent path traversal outside the history directory
            string sanitizedFileName = Path.GetFileName(history.WordBorderInfoFileName);

            if (!string.IsNullOrWhiteSpace(sanitizedFileName)
                && string.Equals(Path.GetExtension(sanitizedFileName), ".json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string historyBasePath = await FileUtilities.GetPathToHistory();
                    string wordBorderInfoPath = Path.Combine(historyBasePath, sanitizedFileName);

                    if (File.Exists(wordBorderInfoPath))
                    {
                        await using FileStream wordBorderInfoStream = File.OpenRead(wordBorderInfoPath);
                        List<WordBorderInfo>? wordBorderInfos =
                            await JsonSerializer.DeserializeAsync<List<WordBorderInfo>>(wordBorderInfoStream, HistoryJsonOptions);

                        if (wordBorderInfos is not null)
                            return wordBorderInfos;
                    }
                }
                catch (IOException ex)
                {
                    Debug.WriteLine($"Failed to read word border info file for history item '{history.ID}': {ex}");
                }
                catch (JsonException ex)
                {
                    Debug.WriteLine($"Failed to deserialize word border info file for history item '{history.ID}': {ex}");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(history.WordBorderInfoJson))
            return [];

        try
        {
            List<WordBorderInfo>? inlineWordBorderInfos =
                JsonSerializer.Deserialize<List<WordBorderInfo>>(history.WordBorderInfoJson, HistoryJsonOptions);

            return inlineWordBorderInfos ?? [];
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"Failed to deserialize inline word border info for history item '{history.ID}': {ex}");
            return [];
        }
    }

    #endregion Word border sidecar files

    #region Retention

    internal static HistoryInfo? GetMostRecentGrab(IEnumerable<HistoryInfo> historyItems)
    {
        return historyItems
            .Where(history => !history.IsPdfDocument)
            .MaxBy(history => history.CaptureDateTime);
    }

    internal static List<HistoryInfo> GetExcessVisualHistoryItems(IEnumerable<HistoryInfo> historyItems)
    {
        return
        [
            .. historyItems
                .Where(history => !history.IsPdfDocument)
                .OrderBy(history => history.CaptureDateTime)
                .SkipLast(MaxHistoryWithImages),
            .. historyItems
                .Where(history => history.IsPdfDocument)
                .OrderBy(history => history.CaptureDateTime)
                .SkipLast(MaxHistoryPdfDocuments),
        ];
    }

    internal static void ClearTransientHistoryPayloads(IEnumerable<HistoryInfo> historyItems)
    {
        foreach (HistoryInfo historyItem in historyItems)
        {
            historyItem.ClearTransientImage();
            historyItem.ClearTransientWordBorderData();
        }
    }

    #endregion Retention

    #region Deleting artifacts

    /// <returns>False when cleanup must be deferred because the published index could not be verified.</returns>
    internal static bool TryDeleteUnreferencedImageHistoryArtifacts(IReadOnlyCollection<string> artifacts,
        IReadOnlyList<HistoryInfo> retained, HistoryFileStamp publishedIndex, bool sweepUnusedWordBorders)
    {
        if (artifacts.Count == 0 && !sweepUnusedWordBorders)
            return true;

        string historyFolder = GetHistoryPathBlocking();
        string index = Path.Combine(historyFolder, ImageHistoryIndex);
        // Keep another writer from replacing the index between checking it and unlinking its files.
        using Mutex? lease = SafeFileWriter.TryAcquireDestinationLease(index);
        if (lease is null || GetFileStamp(index) != publishedIndex)
        {
            Debug.WriteLine("Deferring artifact cleanup because the published image history index could not be verified.");
            return false;
        }

        HashSet<string> referencedNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (HistoryInfo item in retained)
        {
            referencedNames.Add(Path.GetFileName(item.ImagePath));
            if (Path.GetFileName(item.WordBorderInfoFileName) is string wordBorders)
                referencedNames.Add(wordBorders);
        }

        foreach (string artifact in artifacts)
            DeleteIfUnreferenced(artifact);
        if (sweepUnusedWordBorders && Directory.Exists(historyFolder))
        {
            foreach (string artifact in Directory.GetFiles(historyFolder, $"*{WordBorderInfoFileSuffix}"))
                DeleteIfUnreferenced(artifact);
        }

        return true;

        void DeleteIfUnreferenced(string artifact)
        {
            string name = Path.GetFileName(artifact);
            if (!string.IsNullOrWhiteSpace(name) && !referencedNames.Contains(name))
                DeleteHistoryFile(Path.Combine(historyFolder, name));
        }
    }

    private static void DeleteHistoryFile(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (IOException ex)
        {
            Debug.WriteLine($"Failed to delete history file '{filePath}': {ex}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Debug.WriteLine($"Access denied when deleting history file '{filePath}': {ex}");
        }
    }

    /// <summary>
    /// Cleans up after a <see cref="SafeFileWriter"/> save that stopped halfway, for example
    /// because the app was closed: <c>.tmp</c> leftovers more than an hour old in the history
    /// folder, and the journal's own leftovers beside it. Runs once per process, from the first
    /// <see cref="LoadHistoryAsync"/>. I/O errors are logged, never thrown.
    /// </summary>
    internal static void DeleteStaleTempFiles()
    {
        try
        {
            DeleteStaleTempFiles(GetHistoryPathBlocking(), FileUtilities.GetPathToLocalDataFolder());
        }
        catch (Exception ex)
        {
            // Cleanup must never stop history from loading.
            Debug.WriteLine($"Failed to clean up stale history temp files. {ex}");
        }
    }

    /// <summary>
    /// Deletes old leftovers when their destination exists. Leftovers for missing indexes and the
    /// sync journal are retained for their loaders, which check all copies regardless of age. For
    /// other destinations, the newest stale backup or parseable JSON temp is put back before cleanup.
    /// </summary>
    /// <remarks>
    /// In the journal's folder only the journal's leftovers are touched: an unpackaged install's
    /// exe folder isn't Text Grab's alone.
    /// </remarks>
    internal static void DeleteStaleTempFiles(string historyFolder, string journalFolder)
    {
        DateTime cutoffUtc = DateTime.UtcNow - StaleTempFileAge;
        DeleteStaleTempFiles(historyFolder, "*.tmp", cutoffUtc);
        DeleteStaleTempFiles(journalFolder, $"{HistorySyncJournalUtilities.FileName}.*.tmp", cutoffUtc);
    }

    private static void DeleteStaleTempFiles(string folder, string searchPattern, DateTime cutoffUtc)
    {
        List<IGrouping<string, SafeFileLeftover>> leftoversByDestination;
        try
        {
            if (!Directory.Exists(folder))
                return;

            leftoversByDestination = [.. GetSafeFileLeftovers(folder, searchPattern)
                .Where(file => file.LastWriteTimeUtc < cutoffUtc)
                .GroupBy(file => file.DestinationName, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to look for stale temp files in '{folder}'. {ex}");
            return;
        }

        foreach (IGrouping<string, SafeFileLeftover> leftovers in leftoversByDestination)
        {
            try
            {
                string destination = Path.Combine(folder, leftovers.Key);
                using Mutex? lease = SafeFileWriter.TryAcquireDestinationLease(destination);
                if (lease is not null)
                    DeleteStaleTempFilesOf(destination, [.. leftovers]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to clean up stale temp files for '{leftovers.Key}'. {ex}");
            }
        }
    }

    internal static IEnumerable<SafeFileLeftover> GetSafeFileLeftovers(string folder, string searchPattern) =>
        Directory.EnumerateFiles(folder, searchPattern)
            .Select(path => (Path: path, Match: SafeFileLeftoverName.Match(Path.GetFileName(path))))
            .Where(file => file.Match.Success)
            .Select(file => new SafeFileLeftover(
                file.Path,
                file.Match.Groups["destination"].Value,
                file.Match.Groups["backup"].Success,
                File.GetLastWriteTimeUtc(file.Path)));

    private static void DeleteStaleTempFilesOf(string destination, List<SafeFileLeftover> leftovers)
    {
        SafeFileLeftover? restored = null;

        if (!File.Exists(destination))
        {
            string fileName = Path.GetFileName(destination);
            if (IsHistoryIndex(fileName)
                || string.Equals(fileName, HistorySyncJournalUtilities.FileName, StringComparison.OrdinalIgnoreCase))
                return;

            restored = leftovers.Where(file => file.IsBackup).MaxBy(file => file.LastWriteTimeUtc);

            if (restored is null && string.Equals(Path.GetExtension(destination), ".json", StringComparison.OrdinalIgnoreCase))
            {
                restored = leftovers
                    .Where(file => !file.IsBackup && ParsesAsJson(file.Path))
                    .MaxBy(file => file.LastWriteTimeUtc);
            }

            // Throws if the move fails, so nothing is deleted while the destination is missing.
            if (restored is not null)
                File.Move(restored.Path, destination);
        }

        DeleteLeftovers(leftovers.Where(file => file != restored));
    }

    private static void DeleteLeftovers(IEnumerable<SafeFileLeftover> leftovers)
    {
        foreach (SafeFileLeftover leftover in leftovers)
        {
            try
            {
                File.Delete(leftover.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to delete stale temp file '{leftover.Path}'. {ex}");
            }
        }
    }

    private static bool ParsesAsJson(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal sealed record SafeFileLeftover(string Path, string DestinationName, bool IsBackup, DateTime LastWriteTimeUtc);

    #endregion Deleting artifacts

    #region Path and file helpers

    /// <summary>
    /// The hash that names locks and pipes for one history folder: the SHA-256 of the folder's full
    /// path, upper-cased, as UTF-8, in upper-case hex. <c>HistoryService.WithRecentFilesLock</c>
    /// computes the same value, and so does the sync hub, which needs it to find the pipe (H2).
    /// </summary>
    internal static string GetHistoryPathHash(string historyPath) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(historyPath).ToUpperInvariant())));

    private static string GetHistoryPathBlocking()
    {
        return Task.Run(async () => await FileUtilities.GetPathToHistory()).GetAwaiter().GetResult();
    }

    private static string GetWordBorderInfoFileName(string historyId)
    {
        return $"{historyId}{WordBorderInfoFileSuffix}";
    }

    private static bool SaveHistoryTextFileBlocking(string textContent, string fileName)
    {
        return Task.Run(async () => await FileUtilities.SaveTextFile(textContent, fileName, FileStorageKind.WithHistory))
            .GetAwaiter()
            .GetResult();
    }

    #endregion Path and file helpers

    #region Json converter

    private sealed class HistoryLanguageKindJsonConverter : JsonConverter<LanguageKind>
    {
        public override LanguageKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                string? value = reader.GetString();

                if (!string.IsNullOrWhiteSpace(value)
                    && Enum.TryParse(value, true, out LanguageKind parsedValue)
                    && Enum.IsDefined(typeof(LanguageKind), parsedValue))
                {
                    return parsedValue;
                }

                HistoryLanguageKindFallbackUsed.Value = true;
                Debug.WriteLine($"Unknown history LanguageKind '{value}'. Falling back to {LanguageKind.Global}.");
                return LanguageKind.Global;
            }

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int numericValue))
            {
                if (Enum.IsDefined(typeof(LanguageKind), numericValue))
                    return (LanguageKind)numericValue;

                HistoryLanguageKindFallbackUsed.Value = true;
                Debug.WriteLine($"Unknown history LanguageKind numeric value '{numericValue}'. Falling back to {LanguageKind.Global}.");
                return LanguageKind.Global;
            }

            if (reader.TokenType == JsonTokenType.Null)
            {
                HistoryLanguageKindFallbackUsed.Value = true;
                return LanguageKind.Global;
            }

            HistoryLanguageKindFallbackUsed.Value = true;
            Debug.WriteLine($"Unexpected token '{reader.TokenType}' for history LanguageKind. Falling back to {LanguageKind.Global}.");
            return LanguageKind.Global;
        }

        public override void Write(Utf8JsonWriter writer, LanguageKind value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    #endregion Json converter
}
