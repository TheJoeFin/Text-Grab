using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

    internal static async Task<(List<HistoryInfo> HistoryItems, bool NeedsRewrite)> LoadHistoryAsync(string fileName)
    {
        if (Interlocked.Exchange(ref _staleTempFilesChecked, 1) == 0)
            DeleteStaleTempFiles();

        string rawText = await FileUtilities.GetTextFileAsync($"{fileName}.json", FileStorageKind.WithHistory);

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

    internal static (List<HistoryInfo> HistoryItems, bool NeedsRewrite) LoadHistoryBlocking(string fileName)
    {
        return Task.Run(() => LoadHistoryAsync(fileName)).GetAwaiter().GetResult();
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
        string historyAsJson = JsonSerializer
            .Serialize(history
                .OrderBy(x => x.CaptureDateTime)
                .TakeLast(maxNumberToSave),
            HistoryJsonOptions);

        try
        {
            if (SaveHistoryTextFileBlocking(historyAsJson, $"{fileName}.json"))
                return true;

            Debug.WriteLine($"Failed to save history json file '{fileName}.json'.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save history json file. {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// Which version of a history file is on disk, to notice one that another process wrote. A missing
    /// file has a stamp of its own.
    /// </summary>
    internal static HistoryFileStamp GetHistoryFileStamp(string fileName)
    {
        FileInfo file = new(Path.Combine(GetHistoryPathBlocking(), $"{fileName}.json"));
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

    internal static bool EnsureWordBorderSidecarFiles(IEnumerable<HistoryInfo> historyItems)
    {
        bool migratedAnyWordBorderData = false;

        foreach (HistoryInfo historyItem in historyItems)
        {
            if (PersistWordBorderData(historyItem))
                migratedAnyWordBorderData = true;
        }

        return migratedAnyWordBorderData;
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

    internal static void DeleteHistoryArtifacts(HistoryInfo historyItem)
    {
        DeleteHistoryFile(historyItem.ImagePath);
        DeleteHistoryFile(historyItem.WordBorderInfoFileName);
    }

    internal static void DeleteUnusedWordBorderFiles(IEnumerable<HistoryInfo> historyItems)
    {
        string historyBasePath = GetHistoryPathBlocking();

        if (!Directory.Exists(historyBasePath))
            return;

        HashSet<string> expectedFileNames = [.. historyItems
            .Select(historyItem => historyItem.WordBorderInfoFileName)
            .Where(fileName => !string.IsNullOrWhiteSpace(fileName))
            .Select(fileName => Path.GetFileName(fileName!))];

        string[] wordBorderInfoFiles = Directory.GetFiles(historyBasePath, $"*{WordBorderInfoFileSuffix}");

        foreach (string wordBorderInfoFile in wordBorderInfoFiles)
        {
            string fileName = Path.GetFileName(wordBorderInfoFile);

            if (!expectedFileNames.Contains(fileName))
            {
                try
                {
                    File.Delete(wordBorderInfoFile);
                }
                catch (IOException ex)
                {
                    Debug.WriteLine($"Failed to delete word border info file '{wordBorderInfoFile}': {ex}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    Debug.WriteLine($"Access denied when deleting word border info file '{wordBorderInfoFile}': {ex}");
                }
            }
        }
    }

    private static void DeleteHistoryFile(string? historyFileName)
    {
        if (string.IsNullOrWhiteSpace(historyFileName))
            return;

        string historyBasePath = GetHistoryPathBlocking();
        string filePath = Path.Combine(historyBasePath, Path.GetFileName(historyFileName));

        if (!File.Exists(filePath))
            return;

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
    /// For each leftover, the destination is its name without the <c>.{id}.tmp</c> or
    /// <c>.{id}.bak.tmp</c> ending. When the destination exists, the leftover is deleted. When it is
    /// missing, a replace stopped halfway, so a whole file is put back before anything is deleted:
    /// the newest backup, or else, for a <c>.json</c> destination, the newest temp file that parses.
    /// Anything else is an interrupted first write, which may be partial, and is deleted.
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
        List<IGrouping<string, StaleTempFile>> leftoversByDestination;
        try
        {
            if (!Directory.Exists(folder))
                return;

            leftoversByDestination = [.. Directory.EnumerateFiles(folder, searchPattern)
                .Select(path => (Path: path, Match: SafeFileLeftoverName.Match(Path.GetFileName(path))))
                .Where(file => file.Match.Success)
                .Select(file => new StaleTempFile(
                    file.Path,
                    file.Match.Groups["destination"].Value,
                    file.Match.Groups["backup"].Success,
                    File.GetLastWriteTimeUtc(file.Path)))
                .Where(file => file.LastWriteTimeUtc < cutoffUtc)
                .GroupBy(file => file.DestinationName, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Failed to look for stale temp files in '{folder}'. {ex}");
            return;
        }

        foreach (IGrouping<string, StaleTempFile> leftovers in leftoversByDestination)
        {
            try
            {
                DeleteStaleTempFilesOf(Path.Combine(folder, leftovers.Key), [.. leftovers]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to clean up stale temp files for '{leftovers.Key}'. {ex}");
            }
        }
    }

    private static void DeleteStaleTempFilesOf(string destination, List<StaleTempFile> leftovers)
    {
        StaleTempFile? restored = null;

        if (!File.Exists(destination))
        {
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

        foreach (StaleTempFile leftover in leftovers)
        {
            if (leftover == restored)
                continue;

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

    private sealed record StaleTempFile(string Path, string DestinationName, bool IsBackup, DateTime LastWriteTimeUtc);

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
