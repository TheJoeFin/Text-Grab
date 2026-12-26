using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using Text_Grab.Core.Editing;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core.Windows;

/// <summary>
/// The automation-profile override that redirects the history folder is process-global, so these
/// never run alongside other tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class HistoryFilesCollectionDefinition
{
    public const string Name = "History files";
}

/// <summary>
/// Characterization of the on-disk history pipeline, <see cref="HistoryFileUtilities"/> (v5 F6,
/// step 1): what survives a write and reload, what each retention cap drops, and what the loader
/// does with damaged files. Pinned before anything is built on top of it. Every test writes under
/// its own temporary automation-profile root, never the real history folder.
/// </summary>
[Collection(HistoryFilesCollectionDefinition.Name)]
public sealed class HistoryFileRoundTripTests : IDisposable
{
    private const string TextHistory = "HistoryTextOnly";
    private const string ImageHistory = "HistoryWithImage";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tg-history-files-{Guid.NewGuid():N}");
    private readonly IDisposable _profileScope;

    public HistoryFileRoundTripTests()
    {
        AutomationProfile profile = AutomationProfile.TryCreate(
            ["Text-Grab.exe"],
            name => name == AutomationProfile.ProfileEnvironmentVariable ? _root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        _profileScope = AutomationProfile.OverrideCurrentForTests(profile);
    }

    private string HistoryFolder => Path.Combine(_root, "history");

    public void Dispose()
    {
        _profileScope.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task WriteThenLoad_RoundTripsEveryPersistedField()
    {
        List<HistoryInfo> written =
        [
            Item("text-1", day: 1, mode: TextGrabMode.EditText, text: "plain note"),
            Item("text-2", day: 2, mode: TextGrabMode.EditText, text: "# Markdown\r\n\r\n**bold**", editor: EtwEditorMode.Markdown),
            Item("text-3", day: 3, mode: TextGrabMode.Fullscreen, text: "a\tb\r\nc\td", isTable: true, rect: new RectangleF(10.5f, 20, 300, 40.25f)),
            Item("text-4", day: 4, text: "x = 1", editor: EtwEditorMode.Code, codeLanguage: CodeLanguages.Python),
            // Plain text chosen in code mode: "" must come back as "", not as null (no choice).
            Item("text-5", day: 5, text: "notes", editor: EtwEditorMode.Code, codeLanguage: string.Empty),
        ];

        HistoryFileUtilities.WriteHistoryFiles(written, TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);
        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.False(needsRewrite);
        Assert.Equal(written.Select(Snapshot.Of), loaded.Select(Snapshot.Of));
    }

    [Fact]
    public async Task Write_StoresItemsOldestFirst()
    {
        List<HistoryInfo> written = [Item("c", day: 3), Item("a", day: 1), Item("b", day: 2)];

        HistoryFileUtilities.WriteHistoryFiles(written, TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);
        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal(["a", "b", "c"], loaded.Select(h => h.ID));
    }

    [Fact]
    public async Task TextCap_KeepsTheNewest100()
    {
        List<HistoryInfo> written = [.. Enumerable.Range(0, HistoryFileUtilities.MaxHistoryTextOnly + 5).Select(i => Item($"t{i}", minute: i))];

        HistoryFileUtilities.WriteHistoryFiles(written, TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);
        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal(HistoryFileUtilities.MaxHistoryTextOnly, loaded.Count);
        Assert.Equal("t5", loaded[0].ID);
        Assert.Equal($"t{HistoryFileUtilities.MaxHistoryTextOnly + 4}", loaded[^1].ID);
    }

    [Fact]
    public async Task ImageFileCap_IsTheSumOfTheGrabAndPdfCaps()
    {
        int cap = HistoryFileUtilities.MaxHistoryWithImages + HistoryFileUtilities.MaxHistoryPdfDocuments;
        List<HistoryInfo> written = [.. Enumerable.Range(0, cap + 3).Select(i => Item($"i{i}", minute: i, imagePath: $"i{i}.bmp"))];

        HistoryFileUtilities.WriteHistoryFiles(written, ImageHistory, cap);
        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(ImageHistory);

        Assert.Equal(cap, loaded.Count);
        Assert.Equal("i3", loaded[0].ID);
    }

    [Fact]
    public void VisualRetention_DropsOnlyTheOldestBeyondEachCap()
    {
        List<HistoryInfo> history =
        [
            .. Enumerable.Range(0, HistoryFileUtilities.MaxHistoryWithImages + 1).Select(i => Item($"grab{i}", minute: i)),
            .. Enumerable.Range(0, 3).Select(i => Item($"pdf{i}", minute: i, kind: OpenContentKind.PdfDocument)),
        ];

        List<HistoryInfo> excess = HistoryFileUtilities.GetExcessVisualHistoryItems(history);

        Assert.Equal("grab0", Assert.Single(excess).ID);
    }

    [Fact]
    public async Task MissingFile_LoadsEmpty_WithoutARewrite()
    {
        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Empty(loaded);
        Assert.False(needsRewrite);
    }

    [Fact]
    public async Task EmptyArray_LoadsEmpty_WithoutARewrite()
    {
        await WriteRawAsync(TextHistory, "[]");

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Empty(loaded);
        Assert.False(needsRewrite);
    }

    [Fact]
    public async Task OneMalformedEntry_IsSkipped_TheRestRecovered_AndARewriteRequested()
    {
        await WriteRawAsync(TextHistory,
            """
            [
              { "ID": "good-1", "CaptureDateTime": "2024-01-01T00:00:00+00:00", "TextContent": "kept", "SourceMode": "EditText" },
              { "ID": "bad", "CaptureDateTime": "2024-01-02T00:00:00+00:00", "SourceMode": { "unexpected": true } },
              { "ID": "good-2", "CaptureDateTime": "2024-01-03T00:00:00+00:00", "TextContent": "also kept", "SourceMode": "EditText" }
            ]
            """);

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal(["good-1", "good-2"], loaded.Select(h => h.ID));
        Assert.True(needsRewrite);
    }

    /// <summary>
    /// Pins existing behavior that matters for user data: a file that is not JSON at all loads as
    /// empty and asks for a rewrite, so the next write replaces the unreadable file.
    /// </summary>
    [Theory]
    [InlineData("this is not json")]
    [InlineData("""{ "ID": "an object, not an array" }""")]
    [InlineData("[ { \"ID\": \"truncated\", ")]
    public async Task UnreadableFile_LoadsEmpty_AndRequestsARewrite(string rawText)
    {
        await WriteRawAsync(TextHistory, rawText);

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Empty(loaded);
        Assert.True(needsRewrite);
    }

    [Fact]
    public async Task UnknownLanguageKind_FallsBackToGlobal_AndRequestsARewrite()
    {
        await WriteRawAsync(TextHistory,
            """
            [ { "ID": "legacy", "CaptureDateTime": "2024-01-01T00:00:00+00:00", "SourceMode": "EditText", "LanguageTag": "en-US", "LanguageKind": "LegacyPreview" } ]
            """);

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal(LanguageKind.Global, Assert.Single(loaded).LanguageKind);
        Assert.True(needsRewrite);
    }

    [Fact]
    public void NormalizeHistoryIds_ReplacesBlankAndDuplicateIdsOnly()
    {
        List<HistoryInfo> history = [Item("keep", day: 1), Item("", day: 2), Item("keep", day: 3), Item("other", day: 4)];

        bool changed = HistoryFileUtilities.NormalizeHistoryIds(history);

        Assert.True(changed);
        Assert.Equal("keep", history[0].ID);
        Assert.Equal("other", history[3].ID);
        Assert.Equal(4, history.Select(h => h.ID).Distinct().Count());
        Assert.All(history, h => Assert.False(string.IsNullOrWhiteSpace(h.ID)));
        Assert.False(HistoryFileUtilities.NormalizeHistoryIds(history));
    }

    [Fact]
    public async Task WordBorderSidecar_IsWrittenBesideTheHistory_AndReadBack()
    {
        HistoryInfo item = Item("with-borders", day: 1);
        item.WordBorderInfoJson = """[ { "Word": "hello", "LineNumber": 1 } ]""";

        bool persisted = HistoryFileUtilities.PersistWordBorderData(item);
        List<WordBorderInfo> borders = await HistoryFileUtilities.GetWordBorderInfosAsync(item);

        Assert.True(persisted);
        Assert.Equal("with-borders.wordborders.json", item.WordBorderInfoFileName);
        Assert.True(File.Exists(Path.Combine(HistoryFolder, "with-borders.wordborders.json")));
        Assert.Equal("hello", Assert.Single(borders).Word);
        // File-backed managed settings are off in the shipped defaults, so the inline copy stays.
        Assert.NotNull(item.WordBorderInfoJson);
    }

    [Fact]
    public void DeleteUnusedWordBorderFiles_RemovesOnlyOrphans()
    {
        HistoryInfo kept = Item("kept", day: 1);
        kept.WordBorderInfoJson = "[]";
        HistoryInfo orphan = Item("orphan", day: 2);
        orphan.WordBorderInfoJson = "[]";
        HistoryFileUtilities.PersistWordBorderData(kept);
        HistoryFileUtilities.PersistWordBorderData(orphan);
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([kept], ImageHistory, 10));

        Assert.True(HistoryFileUtilities.TryDeleteUnreferencedImageHistoryArtifacts(
            [], [kept], HistoryFileUtilities.GetHistoryFileStamp(ImageHistory), sweepUnusedWordBorders: true));

        Assert.True(File.Exists(Path.Combine(HistoryFolder, "kept.wordborders.json")));
        Assert.False(File.Exists(Path.Combine(HistoryFolder, "orphan.wordborders.json")));
    }

    [Fact]
    public void DeleteHistoryArtifacts_RequiresThePublishedIndexAndThePublicationLease()
    {
        HistoryInfo item = Item("doomed", day: 1, imagePath: "doomed.bmp");
        item.WordBorderInfoJson = "[]";
        HistoryFileUtilities.PersistWordBorderData(item);
        string image = Path.Combine(HistoryFolder, item.ImagePath);
        string boxes = Path.Combine(HistoryFolder, "doomed.wordborders.json");
        File.WriteAllBytes(image, [1, 2, 3]);
        string[] artifacts = [item.ImagePath, "doomed.wordborders.json"];
        string indexPath = Path.Combine(HistoryFolder, $"{ImageHistory}.json");
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([], ImageHistory, 10));
        HistoryFileStamp deletionStamp = HistoryFileUtilities.GetHistoryFileStamp(ImageHistory);

        using (IDisposable lease = Assert.IsAssignableFrom<IDisposable>(SafeFileWriter.TryAcquireDestinationLease(indexPath)))
        {
            Assert.False(HistoryFileUtilities.TryDeleteUnreferencedImageHistoryArtifacts(
                artifacts, [], deletionStamp, sweepUnusedWordBorders: false));
            Assert.True(File.Exists(image));
            Assert.True(File.Exists(boxes));
        }

        Assert.True(HistoryFileUtilities.WriteHistoryFiles([item], ImageHistory, 10));
        Assert.False(HistoryFileUtilities.TryDeleteUnreferencedImageHistoryArtifacts(
            artifacts, [], deletionStamp, sweepUnusedWordBorders: false));
        Assert.True(File.Exists(image));
        Assert.True(File.Exists(boxes));

        Assert.True(HistoryFileUtilities.WriteHistoryFiles([], ImageHistory, 10));
        Assert.True(HistoryFileUtilities.TryDeleteUnreferencedImageHistoryArtifacts(
            artifacts, [], HistoryFileUtilities.GetHistoryFileStamp(ImageHistory), sweepUnusedWordBorders: false));
        Assert.False(File.Exists(image));
        Assert.False(File.Exists(boxes));
    }

    /// <summary>
    /// Text Grab writes history files without a BOM, but a file saved by another tool may have one.
    /// Both forms load.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryFile_LoadsWithOrWithoutABom(bool withBom)
    {
        Directory.CreateDirectory(HistoryFolder);
        await File.WriteAllTextAsync(
            Path.Combine(HistoryFolder, $"{TextHistory}.json"),
            """[ { "ID": "bom", "CaptureDateTime": "2024-01-01T00:00:00+00:00", "TextContent": "kept", "SourceMode": "EditText" } ]""",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom),
            TestContext.Current.CancellationToken);

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal("kept", Assert.Single(loaded).TextContent);
        Assert.False(needsRewrite);
    }

    [Fact]
    public async Task ImageSave_LoadsBackThroughGetImageFileAsync()
    {
        using Bitmap screen = ScreenStyleBitmap();

        Assert.True(await FileUtilities.SaveImageFile(screen, "grab.bmp", FileStorageKind.WithHistory));
        using Bitmap? loaded = await FileUtilities.GetImageFileAsync("grab.bmp", FileStorageKind.WithHistory);

        Assert.NotNull(loaded);
        Assert.Equal(screen.Size, loaded.Size);
        Assert.Equal(screen.GetPixel(3, 4).ToArgb(), loaded.GetPixel(3, 4).ToArgb());
    }

    /// <summary>
    /// Pins the bytes an unpackaged (or automation-profile) history image save writes. A screen
    /// capture is a <see cref="ImageFormat.MemoryBmp"/> with no encoder, so it is saved as PNG data in
    /// a <c>.bmp</c> name; a decoded file keeps its own format.
    /// </summary>
    [Theory]
    [InlineData("screen", "89504E470D0A1A0A")]
    [InlineData("png", "89504E470D0A1A0A")]
    [InlineData("jpeg", "FFD8FF")]
    public async Task ImageSave_WritesTheSameFormatAsBefore(string source, string expectedSignature)
    {
        using MemoryStream encoded = new();
        using Bitmap image = source switch
        {
            "screen" => ScreenStyleBitmap(),
            "png" => Decode(encoded, ImageFormat.Png),
            _ => Decode(encoded, ImageFormat.Jpeg),
        };

        Assert.True(await FileUtilities.SaveImageFile(image, $"{source}.bmp", FileStorageKind.WithHistory));

        byte[] saved = await File.ReadAllBytesAsync(Path.Combine(HistoryFolder, $"{source}.bmp"), TestContext.Current.CancellationToken);
        Assert.StartsWith(expectedSignature, Convert.ToHexString(saved));
    }

    [Fact]
    public async Task HistorySave_WritesUtf8WithoutABom_AndReturnsThePublishedStamp()
    {
        foreach (int day in new[] { 1, 2 })
        {
            HistoryFileStamp? stamp = await HistoryFileUtilities.WriteHistorySnapshotAsync([Item("no-bom", day)], TextHistory);
            Assert.Equal(HistoryFileUtilities.GetHistoryFileStamp(TextHistory), stamp);
        }

        byte[] saved = await File.ReadAllBytesAsync(Path.Combine(HistoryFolder, $"{TextHistory}.json"), TestContext.Current.CancellationToken);
        Assert.Equal((byte)'[', saved[0]);
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    /// <summary>
    /// Only history saves changed. Another storage kind still lands in its own folder, as UTF-8
    /// with no BOM: <c>new UTF8Encoding(true).GetBytes</c> in the unpackaged save never wrote one.
    /// </summary>
    /// <summary>
    /// SyncRevision is written only when set, so a history file is byte-for-byte unchanged for a
    /// user who never syncs, and it survives a write and reload.
    /// </summary>
    [Fact]
    public async Task SyncRevision_IsWrittenOnlyWhenSet_AndRoundTrips()
    {
        HistoryInfo synced = Item("synced", day: 1);
        synced.SyncRevision = "1907";
        HistoryInfo local = Item("local", day: 2);

        HistoryFileUtilities.WriteHistoryFiles([synced, local], TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);

        using (System.Text.Json.JsonDocument saved = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(HistoryFolder, $"{TextHistory}.json"), TestContext.Current.CancellationToken)))
        {
            System.Text.Json.JsonElement[] items = [.. saved.RootElement.EnumerateArray()];
            Assert.Equal("1907", items[0].GetProperty(nameof(HistoryInfo.SyncRevision)).GetString());
            Assert.False(items[1].TryGetProperty(nameof(HistoryInfo.SyncRevision), out _));
        }

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);
        Assert.Equal(["1907", null], loaded.Select(item => item.SyncRevision));
    }

    /// <summary>
    /// The exact JSON of SyncDraft (sync H3). The sync hub is written against this shape, so a change
    /// here breaks it.
    /// </summary>
    [Fact]
    public async Task SyncDraft_HasTheShapeTheHubReads_AndRoundTrips()
    {
        HistoryInfo edited = Item("edited", day: 1);
        edited.SyncDraft = new HistorySyncDraft("7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10", 3);
        HistoryInfo copy = Item("7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10", day: 2);
        copy.SyncDraft = new HistorySyncDraft("7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10", 4, "0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c");
        HistoryInfo plain = Item("plain", day: 3);

        HistoryFileUtilities.WriteHistoryFiles([edited, copy, plain], TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);

        using (System.Text.Json.JsonDocument saved = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(HistoryFolder, $"{TextHistory}.json"), TestContext.Current.CancellationToken)))
        {
            System.Text.Json.JsonElement[] items = [.. saved.RootElement.EnumerateArray()];
            Assert.Equal(
                """{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":3}""",
                System.Text.Json.JsonSerializer.Serialize(items[0].GetProperty("SyncDraft")));
            Assert.Equal(
                """{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":4,"conflictOf":"0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c"}""",
                System.Text.Json.JsonSerializer.Serialize(items[1].GetProperty("SyncDraft")));
            Assert.False(items[2].TryGetProperty("SyncDraft", out _));
        }

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);
        Assert.Equal([edited.SyncDraft, copy.SyncDraft, null], loaded.Select(item => item.SyncDraft));
    }

    /// <summary>A marker that can't be read costs the marker, never the user's text.</summary>
    [Theory]
    [InlineData("5")]
    [InlineData("\"text\"")]
    [InlineData("[1,{\"id\":2}]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10"}""")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":0}""")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":1.5}""")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":"1"}""")]
    [InlineData("""{"id":"7A1D3C52-90BE-4A2F-8F55-6F1C0F3B2A10","checkpoint":1}""")]
    [InlineData("""{"id":"not a guid","checkpoint":1}""")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":1,"conflictOf":7}""")]
    [InlineData("""{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":1,"conflictOf":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10"}""")]
    public async Task MalformedSyncDraft_IsDropped_AndTheItemKept(string marker)
    {
        await WriteRawAsync(TextHistory, $$"""[{"ID":"a","TextContent":"kept","SyncDraft":{{marker}},"SyncRevision":"1907"}]""");

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        HistoryInfo item = Assert.Single(loaded);
        Assert.Null(item.SyncDraft);
        Assert.Equal("kept", item.TextContent);
        Assert.Equal("1907", item.SyncRevision);
    }

    [Fact]
    public async Task OtherStorageKinds_StillSaveToTheirOwnFolder()
    {
        Assert.True(await FileUtilities.SaveTextFile("not history", "Other.json", FileStorageKind.WithExe));

        string dataFolder = Path.Combine(_root, "data");
        byte[] saved = await File.ReadAllBytesAsync(Path.Combine(dataFolder, "Other.json"), TestContext.Current.CancellationToken);
        Assert.Equal(Encoding.UTF8.GetBytes("not history"), saved);
        Assert.False(Directory.Exists(HistoryFolder));
    }

    /// <summary>
    /// The history image encoder, now chosen explicitly, gives the same bytes the old calls did:
    /// <c>image.Save(path, ImageFormat.Bmp)</c> when packaged, <c>image.Save(path)</c> otherwise.
    /// </summary>
    [Theory]
    [InlineData("screen", true)]
    [InlineData("screen", false)]
    [InlineData("png", true)]
    [InlineData("png", false)]
    [InlineData("jpeg", true)]
    [InlineData("jpeg", false)]
    public async Task ImageSave_GivesTheSameBytesAsTheOldSave(string source, bool packaged)
    {
        using MemoryStream encoded = new();
        using Bitmap image = source switch
        {
            "screen" => ScreenStyleBitmap(),
            "png" => Decode(encoded, ImageFormat.Png),
            _ => Decode(encoded, ImageFormat.Jpeg),
        };
        Directory.CreateDirectory(_root);
        string oldPath = Path.Combine(_root, $"old-{source}.bmp");

        if (packaged)
            image.Save(oldPath, ImageFormat.Bmp);
        else
            image.Save(oldPath);

        Assert.True(await SaveHistoryImage(image, $"{source}.bmp", packaged));
        Assert.Equal(File.ReadAllBytes(oldPath), File.ReadAllBytes(Path.Combine(HistoryFolder, $"{source}.bmp")));
    }

    [Fact]
    public async Task ImageSave_EncodesBeforeReturning_SoTheCallerMayDisposeTheBitmap()
    {
        Bitmap screen = ScreenStyleBitmap();
        Color expected = screen.GetPixel(3, 4);

        Task<bool> save = FileUtilities.SaveImageFile(screen, "cached.bmp", FileStorageKind.WithHistory);
        screen.Dispose();

        // Unpackaged (and under a profile) the file is in place when the call returns, as before.
        Assert.True(save.IsCompletedSuccessfully);
        Assert.True(File.Exists(Path.Combine(HistoryFolder, "cached.bmp")));
        Assert.True(await save);
        using Bitmap? loaded = await FileUtilities.GetImageFileAsync("cached.bmp", FileStorageKind.WithHistory);
        Assert.NotNull(loaded);
        Assert.Equal(expected.ToArgb(), loaded.GetPixel(3, 4).ToArgb());
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageSave_WithAContendedLease_SurvivesImmediateDisposal(bool packaged)
    {
        const string fileName = "contended.bmp";
        string destination = HistoryFile(fileName);
        Task<bool> save;
        Color expected;

        using (Mutex? lease = SafeFileWriter.TryAcquireDestinationLease(destination))
        {
            Assert.NotNull(lease);
            using Bitmap screen = ScreenStyleBitmap();
            expected = screen.GetPixel(3, 4);
            save = SaveHistoryImage(screen, fileName, packaged);
            Assert.False(save.IsCompleted);
        }

        Assert.True(await save);
        using Bitmap? loaded = await FileUtilities.GetImageFileAsync(fileName, FileStorageKind.WithHistory);
        Assert.NotNull(loaded);
        Assert.Equal((packaged ? ImageFormat.Bmp : ImageFormat.Png).Guid, loaded.RawFormat.Guid);
        Assert.Equal(expected.ToArgb(), loaded.GetPixel(3, 4).ToArgb());
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImageSave_OfADisposedBitmap_LeavesTheDestinationUntouched(bool packaged, bool existing)
    {
        const string fileName = "disposed.bmp";
        string destination = HistoryFile(fileName);
        byte[]? previous = null;
        if (existing)
        {
            using Bitmap screen = ScreenStyleBitmap();
            Assert.True(await SaveHistoryImage(screen, fileName, packaged));
            previous = File.ReadAllBytes(destination);
        }

        Bitmap disposed = ScreenStyleBitmap();
        disposed.Dispose();
        Assert.False(await SaveHistoryImage(disposed, fileName, packaged));

        if (previous is null)
            Assert.False(File.Exists(destination));
        else
            Assert.Equal(previous, File.ReadAllBytes(destination));

        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    private Task<bool> SaveHistoryImage(Bitmap image, string fileName, bool packaged) =>
        packaged
            ? FileUtilities.SaveHistoryImageFile(image, fileName, HistoryFolder, packaged: true)
            : FileUtilities.SaveImageFile(image, fileName, FileStorageKind.WithHistory);

    [Fact]
    public void StaleTempFiles_WhoseDestinationExists_AreDeleted_OthersStay()
    {
        File.WriteAllText(HistoryFile("HistoryTextOnly.json"), "[]");
        File.WriteAllText(HistoryFile("grab.bmp"), "image");
        string oldTemp = Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.tmp", "[1]", Stale);
        string oldBackup = Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.bak.tmp", "[0]", Stale);
        string oldImageTemp = Leftover(HistoryFolder, "grab.bmp.89abcdef.tmp", "partial", Stale);
        string newTemp = Leftover(HistoryFolder, "HistoryTextOnly.json.fedcba98.tmp", "[2]", TimeSpan.FromMinutes(5));
        string oldNotATemp = Leftover(HistoryFolder, "notes.txt", "kept", Stale);
        string oldOtherTemp = Leftover(HistoryFolder, "not-ours.tmp", "kept", Stale);

        HistoryFileUtilities.DeleteStaleTempFiles();

        Assert.False(File.Exists(oldTemp));
        Assert.False(File.Exists(oldBackup));
        Assert.False(File.Exists(oldImageTemp));
        Assert.True(File.Exists(newTemp));
        Assert.True(File.Exists(oldNotATemp));
        Assert.True(File.Exists(oldOtherTemp));
        Assert.Equal("[]", File.ReadAllText(HistoryFile("HistoryTextOnly.json")));
        Assert.Equal("image", File.ReadAllText(HistoryFile("grab.bmp")));
    }

    [Fact]
    public async Task MissingIndex_LoadRestoresTheNewestCompleteBackup()
    {
        Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.bak.tmp", """[{"ID":"older backup"}]""", TimeSpan.FromHours(3));
        Leftover(HistoryFolder, "HistoryTextOnly.json.89abcdef.bak.tmp", """[{"ID":"newer backup"}]""", Stale);
        Leftover(HistoryFolder, "HistoryTextOnly.json.89abcdef.tmp", """[{"ID":"new contents"}]""", Stale);

        HistoryFileUtilities.DeleteStaleTempFiles();
        Assert.False(File.Exists(HistoryFile("HistoryTextOnly.json")));

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);
        Assert.Equal("newer backup", Assert.Single(loaded).ID);
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Theory]
    [InlineData(TextHistory)]
    [InlineData(ImageHistory)]
    public async Task FreshInterruptedReplace_OldAndNewItemsSurviveTheNextSave(string historyName)
    {
        Leftover(HistoryFolder, $"{historyName}.json.0123abcd.bak.tmp", """[{"ID":"previous","CaptureDateTime":"2024-01-01T00:00:00+00:00"}]""", TimeSpan.Zero);
        string temp = Leftover(HistoryFolder, $"{historyName}.json.0123abcd.tmp", """[{"ID":"uncommitted"}]""", TimeSpan.Zero);
        HistoryFileUtilities.DeleteStaleTempFiles();

        (List<HistoryInfo> history, _) = await HistoryFileUtilities.LoadHistoryAsync(historyName);
        history.Add(Item("next capture", day: 2));
        Assert.True(HistoryFileUtilities.WriteHistoryFiles(history, historyName, maxNumberToSave: 10));

        File.SetLastWriteTimeUtc(temp, DateTime.UtcNow - Stale);
        HistoryFileUtilities.DeleteStaleTempFiles();

        (List<HistoryInfo> reloaded, _) = await HistoryFileUtilities.LoadHistoryAsync(historyName);
        Assert.Equal(["previous", "next capture"], reloaded.Select(item => item.ID));
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Fact]
    public async Task ExistingIndex_WinsOverAFreshTemp()
    {
        await WriteRawAsync(TextHistory, """[{"ID":"published"}]""");
        string temp = Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.tmp", """[{"ID":"uncommitted"}]""", TimeSpan.Zero);
        HistoryFileUtilities.DeleteStaleTempFiles();

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal("published", Assert.Single(loaded).ID);
        Assert.True(File.Exists(temp));
    }

    [Fact]
    public async Task MissingIndex_OnlyPromotesATempWithACompleteHistoryList()
    {
        Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.tmp", """[{"ID":"complete"}]""", TimeSpan.FromMinutes(6));
        Leftover(HistoryFolder, "HistoryTextOnly.json.1123abcd.tmp", """{"ID":"not an array"}""", TimeSpan.FromMinutes(3));
        Leftover(HistoryFolder, "HistoryTextOnly.json.2123abcd.tmp", """[{"CaptureDateTime":1}]""", TimeSpan.FromMinutes(2));
        Leftover(HistoryFolder, "HistoryTextOnly.json.3123abcd.tmp", "[null]", TimeSpan.FromMinutes(1));
        Leftover(HistoryFolder, "HistoryTextOnly.json.4123abcd.tmp", "[{", TimeSpan.Zero);

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Equal("complete", Assert.Single(loaded).ID);
        Assert.True(File.Exists(HistoryFile("HistoryTextOnly.json")));
    }

    [Fact]
    public async Task MissingIndex_DiscardsOnlyStaleTempsWhenNoneAreUsable()
    {
        string stale = Leftover(HistoryFolder, "HistoryTextOnly.json.0123abcd.tmp", "[{", Stale);
        string fresh = Leftover(HistoryFolder, "HistoryTextOnly.json.1123abcd.tmp", "[{", TimeSpan.Zero);

        (List<HistoryInfo> loaded, bool needsRewrite) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);

        Assert.Empty(loaded);
        Assert.False(needsRewrite);
        Assert.False(File.Exists(HistoryFile("HistoryTextOnly.json")));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task BlockedBackup_LoadFailsWithoutDiscardingEitherCopy_AndCanRetry()
    {
        string backup = Leftover(HistoryFolder, "HistoryWithImage.json.0123abcd.bak.tmp", """[{"ID":"previous"}]""", Stale);
        string temp = Leftover(HistoryFolder, "HistoryWithImage.json.0123abcd.tmp", """[{"ID":"uncommitted"}]""", Stale);

        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            HistoryFileUtilities.DeleteStaleTempFiles();

            await Assert.ThrowsAnyAsync<IOException>(() => HistoryFileUtilities.LoadHistoryAsync(ImageHistory));
            Assert.True(File.Exists(backup));
            Assert.True(File.Exists(temp));
            Assert.False(File.Exists(HistoryFile("HistoryWithImage.json")));
        }

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(ImageHistory);
        Assert.Equal("previous", Assert.Single(loaded).ID);
    }

    [Fact]
    public async Task MissingIndex_DoesNotTakeATempThatALiveWriterStillOwns()
    {
        TaskCompletionSource<string> staged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> write = SafeFileWriter.WriteAsync(HistoryFolder, "HistoryTextOnly.json", path =>
        {
            File.WriteAllText(path, """[{"ID":"writer"}]""");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - Stale);
            staged.SetResult(path);
            return release.Task;
        }, TestContext.Current.CancellationToken);

        try
        {
            string temp = await staged.Task.WaitAsync(TestContext.Current.CancellationToken);
            HistoryFileUtilities.DeleteStaleTempFiles();

            await Assert.ThrowsAnyAsync<IOException>(() => HistoryFileUtilities.LoadHistoryAsync(TextHistory));
            Assert.True(File.Exists(temp));
            Assert.False(File.Exists(HistoryFile("HistoryTextOnly.json")));
        }
        finally
        {
            release.SetResult();
            await write;
        }

        Assert.True(await write);
        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);
        Assert.Equal("writer", Assert.Single(loaded).ID);
    }

    [Fact]
    public void StaleTempFiles_DestinationMissing_AJsonTempThatParses_IsPutInPlace()
    {
        Leftover(HistoryFolder, "RecentFiles.json.0123abcd.tmp", "[ \"whole\" ]", Stale);

        HistoryFileUtilities.DeleteStaleTempFiles();

        Assert.Equal("[ \"whole\" ]", File.ReadAllText(HistoryFile("RecentFiles.json")));
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Theory]
    [InlineData("RecentFiles.json", "[ { \"ID\": \"cut off")]
    [InlineData("RecentFiles.json", "")]
    [InlineData("grab.bmp", "an image is never replaced, so its temp may be partial")]
    public void StaleTempFiles_DestinationMissing_ATempThatCannotBeTrusted_IsDeleted(string destination, string contents)
    {
        Leftover(HistoryFolder, $"{destination}.0123abcd.tmp", contents, Stale);

        HistoryFileUtilities.DeleteStaleTempFiles();

        Assert.False(File.Exists(HistoryFile(destination)));
        Assert.Empty(Directory.GetFiles(HistoryFolder, "*.tmp"));
    }

    [Fact]
    public void StaleTempFiles_BesideTheJournal_OnlyTheJournalsAreCleanedUp()
    {
        string dataFolder = Path.Combine(_root, "data");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(dataFolder).FullName, "HistorySyncJournal.json"), "{}");
        string journalTemp = Leftover(dataFolder, "HistorySyncJournal.json.0123abcd.tmp", "{}", Stale);
        string journalBackup = Leftover(dataFolder, "HistorySyncJournal.json.0123abcd.bak.tmp", "{}", Stale);
        string otherTemp = Leftover(dataFolder, "settings.json.0123abcd.tmp", "{}", Stale);

        HistoryFileUtilities.DeleteStaleTempFiles();

        Assert.False(File.Exists(journalTemp));
        Assert.False(File.Exists(journalBackup));
        Assert.True(File.Exists(otherTemp));
    }

    /// <summary>
    /// H2 keeps a phone's photo as the JPEG or PNG bytes it was sent, named .jpg or .png. The loader
    /// reads the format from the bytes, so those load like the .bmp files Text Grab writes.
    /// </summary>
    [Theory]
    [InlineData("phone.jpg", "jpeg")]
    [InlineData("phone.png", "png")]
    public async Task HistoryImage_LoadsByContent_WhateverItsExtension(string fileName, string format)
    {
        ImageFormat imageFormat = format == "jpeg" ? ImageFormat.Jpeg : ImageFormat.Png;
        using (Bitmap source = ScreenStyleBitmap())
            source.Save(HistoryFile(fileName), imageFormat);

        using Bitmap? loaded = await FileUtilities.GetImageFileAsync(fileName, FileStorageKind.WithHistory);

        Assert.NotNull(loaded);
        Assert.Equal(imageFormat.Guid, loaded.RawFormat.Guid);
        Assert.Equal(new Size(16, 12), loaded.Size);
    }

    /// <summary>
    /// Each element of a written history file reads back through DeserializeHistoryItem exactly as
    /// the whole-file load reads it.
    /// </summary>
    [Fact]
    public async Task HistoryFileElement_RoundTripsThroughDeserializeHistoryItem()
    {
        HistoryInfo table = Item("table", day: 1, isTable: true, rect: new RectangleF(10, 20, 300, 200), codeLanguage: "csharp");
        table.ManualTableColumnSeparators = [0.25, 0.5];
        table.SyncRevision = "1907";
        table.UsedUiAutomation = true;
        HistoryInfo grab = Item("grab", day: 2, mode: TextGrabMode.GrabFrame, imagePath: "grab.bmp");
        grab.WordBorderInfoFileName = "grab.wbi.json";
        grab.CaptureDateTime = DateTimeOffset.Parse("2026-12-16T21:41:07.5512345+00:00", System.Globalization.CultureInfo.InvariantCulture);
        HistoryFileUtilities.WriteHistoryFiles([table, grab], TextHistory, HistoryFileUtilities.MaxHistoryTextOnly);

        (List<HistoryInfo> loaded, _) = await HistoryFileUtilities.LoadHistoryAsync(TextHistory);
        using System.Text.Json.JsonDocument file = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(HistoryFolder, $"{TextHistory}.json"), TestContext.Current.CancellationToken));
        HistoryInfo[] elements = [.. file.RootElement.EnumerateArray().Select(element => HistoryFileUtilities.DeserializeHistoryItem(element)!)];

        Assert.Equal(
            loaded.Select(item => System.Text.Json.JsonSerializer.Serialize(item)),
            elements.Select(item => System.Text.Json.JsonSerializer.Serialize(item)));
        Assert.Equal(grab.CaptureDateTime.Ticks, elements[1].CaptureDateTime.Ticks);
        Assert.Equal("1907", elements[0].SyncRevision);
    }

    /// <summary>The request shape the sync hub sends: enums as names or numbers, extra properties ignored.</summary>
    [Fact]
    public void DeserializeHistoryItem_ReadsTheHubsShape()
    {
        using System.Text.Json.JsonDocument named = System.Text.Json.JsonDocument.Parse("""
            {"ID":"0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c","CaptureDateTime":"2026-12-16T21:30:00.000+00:00",
             "TextContent":"Hello from the pipe","SourceMode":"EditText","EditorMode":"Text",
             "LanguageTag":"","LanguageKind":"Global","SyncRevision":"1907","PhoneOnly":{"x":1}}
            """);
        using System.Text.Json.JsonDocument numbered = System.Text.Json.JsonDocument.Parse("""
            {"ID":"a","SourceMode":1,"LanguageKind":"NotAKind","SourceContentKind":0}
            """);
        using System.Text.Json.JsonDocument wrongType = System.Text.Json.JsonDocument.Parse("""{"ID":"a","CaptureDateTime":5}""");
        using System.Text.Json.JsonDocument jsonNull = System.Text.Json.JsonDocument.Parse("null");

        HistoryInfo fromNames = HistoryFileUtilities.DeserializeHistoryItem(named.RootElement)!;
        HistoryInfo fromNumbers = HistoryFileUtilities.DeserializeHistoryItem(numbered.RootElement)!;

        Assert.Equal("0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c", fromNames.ID);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 21, 30, 0, TimeSpan.Zero), fromNames.CaptureDateTime);
        Assert.Equal(TextGrabMode.EditText, fromNames.SourceMode);
        Assert.Equal("1907", fromNames.SyncRevision);
        Assert.Equal(TextGrabMode.GrabFrame, fromNumbers.SourceMode);
        Assert.Equal(LanguageKind.Global, fromNumbers.LanguageKind);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => HistoryFileUtilities.DeserializeHistoryItem(wrongType.RootElement));
        Assert.Null(HistoryFileUtilities.DeserializeHistoryItem(jsonNull.RootElement));
    }

    private static readonly TimeSpan Stale = TimeSpan.FromHours(2);

    private string HistoryFile(string name) => Path.Combine(Directory.CreateDirectory(HistoryFolder).FullName, name);

    private static string Leftover(string folder, string name, string contents, TimeSpan age)
    {
        string path = Path.Combine(Directory.CreateDirectory(folder).FullName, name);
        File.WriteAllText(path, contents);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private static Bitmap ScreenStyleBitmap()
    {
        // The pixel format ImageMethods.BitmapSourceToBitmap and the screen-capture paths use.
        Bitmap bitmap = new(16, 12, PixelFormat.Format32bppPArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.DarkBlue, 2, 3, 6, 5);
        }

        Assert.Equal(ImageFormat.MemoryBmp.Guid, bitmap.RawFormat.Guid);
        return bitmap;
    }

    /// <summary>A bitmap decoded from <paramref name="format"/> bytes; the stream must outlive it.</summary>
    private static Bitmap Decode(MemoryStream stream, ImageFormat format)
    {
        using (Bitmap screen = ScreenStyleBitmap())
            screen.Save(stream, format);

        stream.Position = 0;
        Bitmap decoded = new(stream);
        Assert.Equal(format.Guid, decoded.RawFormat.Guid);
        return decoded;
    }

    private Task WriteRawAsync(string historyName, string rawText)
    {
        Directory.CreateDirectory(HistoryFolder);
        return File.WriteAllTextAsync(Path.Combine(HistoryFolder, $"{historyName}.json"), rawText);
    }

    private static HistoryInfo Item(
        string id,
        int day = 1,
        int minute = 0,
        TextGrabMode mode = TextGrabMode.EditText,
        string text = "text",
        EtwEditorMode editor = EtwEditorMode.Text,
        bool isTable = false,
        RectangleF? rect = null,
        string imagePath = "",
        OpenContentKind kind = OpenContentKind.Image,
        string? codeLanguage = null)
    {
        HistoryInfo item = new()
        {
            ID = id,
            CaptureDateTime = new DateTimeOffset(2024, 1, day, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute),
            SourceMode = mode,
            TextContent = text,
            EditorMode = editor,
            CodeLanguage = codeLanguage,
            IsTable = isTable,
            ImagePath = imagePath,
            SourceContentKind = kind,
            LanguageTag = "en-US",
        };

        if (rect is RectangleF value)
            item.PositionRect = value;

        return item;
    }

    /// <summary>The persisted fields, as one comparable value.</summary>
    private sealed record Snapshot(
        string ID, DateTimeOffset CaptureDateTime, TextGrabMode SourceMode, string TextContent, EtwEditorMode EditorMode,
        string? CodeLanguage, bool IsTable, string RectAsString, string ImagePath, OpenContentKind SourceContentKind, string SourcePath,
        int SourcePageIndex, string LanguageTag, LanguageKind LanguageKind, double DpiScaleFactor, FsgSelectionStyle SelectionStyle)
    {
        public static Snapshot Of(HistoryInfo h) => new(
            h.ID, h.CaptureDateTime, h.SourceMode, h.TextContent, h.EditorMode, h.CodeLanguage, h.IsTable, h.RectAsString, h.ImagePath,
            h.SourceContentKind, h.SourcePath, h.SourcePageIndex, h.LanguageTag, h.LanguageKind, h.DpiScaleFactor, h.SelectionStyle);
    }
}
