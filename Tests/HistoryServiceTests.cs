using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using System.Reflection;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Services;
using Text_Grab.Utilities;

namespace Tests;

[Collection("History service")]
public partial class HistoryServiceTests
{
    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [WpfFact]
    public async Task TextHistory_LazyLoadsAgainAfterRelease()
    {
        await SaveHistoryFileAsync(
            "HistoryTextOnly.json",
            [
                new HistoryInfo
                {
                    ID = "text-1",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "first text history",
                    SourceMode = TextGrabMode.EditText
                }
            ]);

        HistoryService historyService = new();

        Assert.Equal("first text history", historyService.GetLastTextHistory());

        historyService.ReleaseLoadedHistories();

        await SaveHistoryFileAsync(
            "HistoryTextOnly.json",
            [
                new HistoryInfo
                {
                    ID = "text-2",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 2, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "second text history",
                    SourceMode = TextGrabMode.EditText
                }
            ]);

        Assert.Equal("second text history", historyService.GetLastTextHistory());
    }

    [WpfFact]
    public async Task ImageHistory_LazyLoadsAgainAfterRelease()
    {
        await SaveHistoryFileAsync(
            "HistoryWithImage.json",
            [
                new HistoryInfo
                {
                    ID = "image-1",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "first image history",
                    ImagePath = "one.bmp",
                    SourceMode = TextGrabMode.GrabFrame
                }
            ]);

        HistoryService historyService = new();

        Assert.Equal("one.bmp", Assert.Single(historyService.GetRecentGrabs()).ImagePath);

        historyService.ReleaseLoadedHistories();

        await SaveHistoryFileAsync(
            "HistoryWithImage.json",
            [
                new HistoryInfo
                {
                    ID = "image-2",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 2, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "second image history",
                    ImagePath = "two.bmp",
                    SourceMode = TextGrabMode.Fullscreen
                }
            ]);

        Assert.Equal("two.bmp", Assert.Single(historyService.GetRecentGrabs()).ImagePath);
        Assert.Equal("image-2", historyService.GetLastFullScreenGrabInfo()?.ID);
    }

    [Fact]
    public void ImageHistory_SeparatesPdfDocumentsFromRecentGrabs()
    {
        HistoryInfo olderGrab = new()
        {
            ID = "grab",
            CaptureDateTime = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero),
            ImagePath = "grab.bmp",
            SourceContentKind = OpenContentKind.Image,
        };
        HistoryInfo newerPdf = new()
        {
            ID = "pdf",
            CaptureDateTime = new DateTimeOffset(2024, 1, 2, 12, 0, 0, TimeSpan.Zero),
            ImagePath = "pdf-page.bmp",
            SourceContentKind = OpenContentKind.PdfDocument,
            SourcePath = @"C:\documents\sample.pdf",
            SourcePageIndex = 4,
        };

        HistoryService historyService = new();
        SetPrivateField(historyService, "HistoryWithImage", new List<HistoryInfo> { olderGrab, newerPdf });
        SetPrivateField(historyService, "_imageHistoryLoaded", true);

        Assert.Same(olderGrab, Assert.Single(historyService.GetRecentGrabs()));
        Assert.Same(newerPdf, Assert.Single(historyService.GetRecentPdfDocuments()));
        Assert.Equal(4, newerPdf.SourcePageIndex);
        Assert.True(historyService.HasAnyRecentGrabs());
        Assert.Same(olderGrab, HistoryFileUtilities.GetMostRecentGrab(new[] {olderGrab, newerPdf}));
    }

    [WpfFact]
    public void RecentFiles_PersistsDeduplicatesAndIncludesLegacyPdfs()
    {
        string root = Path.Combine(Path.GetTempPath(), $"text-grab-recent-files-{Guid.NewGuid():N}");
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] {"Text-Grab.exe"},
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        bool originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
        using IDisposable scope = AutomationProfile.OverrideCurrentForTests(profile);
        AppUtilities.TextGrabSettings.UseHistory = true;

        try
        {
            using HistoryService service = new();
            SetPrivateField(service, "HistoryWithImage", new List<HistoryInfo>
            {
                new()
                {
                    ID = "legacy-pdf",
                    SourcePath = @"C:\documents\legacy.pdf",
                    SourceContentKind = OpenContentKind.PdfDocument,
                    CaptureDateTime = DateTimeOffset.UtcNow.AddDays(-1),
                }
            });
            SetPrivateField(service, "_imageHistoryLoaded", true);

            service.RecordRecentFile(@"C:\documents\notes.txt", OpenContentKind.TextFile);
            service.RecordRecentFile(@"C:\documents\readme.md", OpenContentKind.TextFile);
            service.RecordRecentFile(@"C:\DOCUMENTS\NOTES.TXT", OpenContentKind.TextFile);
            SetPrivateField(service, "_imageHistoryDirty", true);
            service.WriteHistory();

            List<HistoryInfo> recent = service.GetRecentFiles();
            Assert.Equal(3, recent.Count);
            Assert.Equal(@"C:\DOCUMENTS\NOTES.TXT", recent[0].SourcePath);
            Assert.Equal(@"C:\documents\readme.md", recent[1].SourcePath);
            Assert.Equal("legacy-pdf", recent[2].ID);

            service.ReleaseLoadedHistories();
            List<HistoryInfo> reloaded = service.GetRecentFiles();
            Assert.Equal(3, reloaded.Count);
            Assert.Equal(@"C:\DOCUMENTS\NOTES.TXT", reloaded[0].SourcePath);
            Assert.Equal(@"C:\documents\readme.md", reloaded[1].SourcePath);
            Assert.Equal("legacy-pdf", reloaded[2].ID);
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = originalUseHistory;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [WpfFact]
    public void RecentFiles_RespectsHistorySettingAndRetainsTenMostRecent()
    {
        string root = Path.Combine(Path.GetTempPath(), $"text-grab-recent-files-{Guid.NewGuid():N}");
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] {"Text-Grab.exe"},
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        using IDisposable scope = AutomationProfile.OverrideCurrentForTests(profile);
        bool originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
        using HistoryService service = new();
        SetPrivateField(service, "HistoryWithImage", new List<HistoryInfo>());
        SetPrivateField(service, "_imageHistoryLoaded", true);

        try
        {
            AppUtilities.TextGrabSettings.UseHistory = false;
            service.RecordRecentFile(@"C:\documents\ignored.txt", OpenContentKind.TextFile);
            Assert.Empty(service.GetRecentFiles());

            AppUtilities.TextGrabSettings.UseHistory = true;
            for (int i = 0; i < 12; i++)
                service.RecordRecentFile($@"C:\documents\file{i}.txt", OpenContentKind.TextFile);

            List<HistoryInfo> recent = service.GetRecentFiles();
            Assert.Equal(10, recent.Count);
            Assert.Equal(@"C:\documents\file11.txt", recent[0].SourcePath);
            Assert.DoesNotContain(recent, item => item.SourcePath.EndsWith("file0.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(recent, item => item.SourcePath.EndsWith("file1.txt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = originalUseHistory;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [WpfFact]
    public void RecentFiles_UpdatesAcrossHistoryServiceInstances()
    {
        string root = Path.Combine(Path.GetTempPath(), $"text-grab-recent-files-{Guid.NewGuid():N}");
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] {"Text-Grab.exe"},
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        using IDisposable scope = AutomationProfile.OverrideCurrentForTests(profile);
        bool originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
        AppUtilities.TextGrabSettings.UseHistory = true;
        try
        {
            using HistoryService first = new();
            using HistoryService second = new();
            Assert.Empty(first.GetRecentFiles());
            second.RecordRecentFile(@"C:\documents\opened.pdf", OpenContentKind.PdfDocument);
            Assert.Equal(@"C:\documents\opened.pdf", Assert.Single(first.GetRecentFiles()).SourcePath);
            first.RecordRecentFile(@"C:\documents\notes.md", OpenContentKind.TextFile);
            Assert.Equal(2, second.GetRecentFiles().Count);
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = originalUseHistory;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetMostRecentGrab_ReturnsNull_WhenHistoryOnlyContainsPdfs()
    {
        HistoryInfo pdf = new()
        {
            CaptureDateTime = DateTimeOffset.UtcNow,
            SourceContentKind = OpenContentKind.PdfDocument,
        };

        Assert.Null(HistoryFileUtilities.GetMostRecentGrab(new[] {pdf}));
    }

    [Fact]
    public void VisualHistoryRetention_LimitsGrabsAndPdfsIndependently()
    {
        List<HistoryInfo> historyItems = [];
        for (int index = 0; index < 12; index++)
        {
            historyItems.Add(new HistoryInfo
            {
                ID = $"grab-{index}",
                CaptureDateTime = new DateTimeOffset(2024, 1, 1, 0, index, 0, TimeSpan.Zero),
                SourceContentKind = OpenContentKind.Image,
            });
            historyItems.Add(new HistoryInfo
            {
                ID = $"pdf-{index}",
                CaptureDateTime = new DateTimeOffset(2024, 1, 2, 0, index, 0, TimeSpan.Zero),
                SourceContentKind = OpenContentKind.PdfDocument,
            });
        }

        List<HistoryInfo> itemsToRemove = HistoryFileUtilities.GetExcessVisualHistoryItems(historyItems);

        Assert.Equal(4, itemsToRemove.Count);
        Assert.Contains(itemsToRemove, history => history.ID == "grab-0");
        Assert.Contains(itemsToRemove, history => history.ID == "grab-1");
        Assert.Contains(itemsToRemove, history => history.ID == "pdf-0");
        Assert.Contains(itemsToRemove, history => history.ID == "pdf-1");
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageHistory_WritesWordBorderSidecar_AndKeepsInlineJsonOnlyInClassicMode(bool fileBackedSettings)
    {
        const string historyFileName = "HistoryWithImage.json";
        const string sidecarFileName = "image-with-borders.wordborders.json";
        string inlineWordBorderJson = JsonSerializer.Serialize(
            new List<WordBorderInfo>
            {
                new()
                {
                    Word = "hello",
                    DisplayText = $"hello{Environment.NewLine}world",
                    BorderRect = new RectangleF(1, 2, 30, 40),
                    DisplayLineHeight = 18,
                    KeepSingleLineOutput = true,
                    LineNumber = 1,
                    ResultColumnID = 2,
                    ResultRowID = 3
                }
            },
            HistoryJsonOptions);

        string root = Path.Combine(Path.GetTempPath(), $"text-grab-history-borders-{Guid.NewGuid():N}");
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] {"Text-Grab.exe"},
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        Settings settings = new() { EnableFileBackedManagedSettings = fileBackedSettings };
        using IDisposable scope = AutomationProfile.OverrideCurrentForTests(profile);
        try
        {
            SettingsAccess.SetResolver(() => settings);

            Assert.True(await SaveHistoryFileAsync(
                historyFileName,
                [
                    new HistoryInfo
                    {
                        ID = "image-with-borders",
                        CaptureDateTime = new DateTimeOffset(2024, 1, 3, 12, 0, 0, TimeSpan.Zero),
                        TextContent = "history with borders",
                        ImagePath = "borders.bmp",
                        SourceMode = TextGrabMode.GrabFrame,
                        WordBorderInfoJson = inlineWordBorderJson,
                        ManualTableColumnSeparators = [44],
                        ManualTableRowSeparators = [18]
                    }
                ]));

            using HistoryService historyService = new();
            HistoryInfo historyItem = Assert.Single(historyService.GetRecentGrabs());
            Assert.Equal(fileBackedSettings ? null : inlineWordBorderJson, historyItem.WordBorderInfoJson);
            Assert.Equal(sidecarFileName, historyItem.WordBorderInfoFileName);

            historyService.ReleaseLoadedHistories();

            string savedHistoryJson = await FileUtilities.GetTextFileAsync(historyFileName, FileStorageKind.WithHistory);
            using JsonDocument savedHistory = JsonDocument.Parse(savedHistoryJson);
            JsonElement savedItem = Assert.Single(savedHistory.RootElement.EnumerateArray());
            Assert.Equal(sidecarFileName, savedItem.GetProperty(nameof(HistoryInfo.WordBorderInfoFileName)).GetString());
            bool hasInlineJson = savedItem.TryGetProperty(nameof(HistoryInfo.WordBorderInfoJson), out JsonElement savedInlineJson);
            Assert.Equal(!fileBackedSettings, hasInlineJson);
            if (!fileBackedSettings)
                Assert.Equal(inlineWordBorderJson, savedInlineJson.GetString());

            string savedWordBorderJson = await FileUtilities.GetTextFileAsync(sidecarFileName, FileStorageKind.WithHistory);
            Assert.Equal(inlineWordBorderJson, savedWordBorderJson);

            string historyPath = Path.Combine(profile.HistoryDirectory, historyFileName);
            File.AppendAllText(historyPath, Environment.NewLine);
            string beforeReload = File.ReadAllText(historyPath);
            HistoryInfo reloadedItem = Assert.Single(historyService.GetRecentGrabs());
            historyService.FlushPendingWrites();
            Assert.Equal(beforeReload, File.ReadAllText(historyPath));

            Assert.Equal([44d], reloadedItem.ManualTableColumnSeparators);
            Assert.Equal([18d], reloadedItem.ManualTableRowSeparators);

            WordBorderInfo wordBorderInfo = Assert.Single(await historyService.GetWordBorderInfosAsync(reloadedItem));
            Assert.Equal("hello", wordBorderInfo.Word);
            Assert.Equal($"hello{Environment.NewLine}world", wordBorderInfo.DisplayText);
            Assert.Equal(30d, wordBorderInfo.BorderRect.Width);
            Assert.Equal(40d, wordBorderInfo.BorderRect.Height);
            Assert.Equal(18d, wordBorderInfo.DisplayLineHeight);
            Assert.True(wordBorderInfo.KeepSingleLineOutput);
        }
        finally
        {
            SettingsAccess.SetResolver(static () => AppUtilities.TextGrabSettings);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [WpfFact]
    public async Task ImageHistory_NormalizesPreviewUiAutomationEntriesToRollbackSafeValues()
    {
        await SaveHistoryFileAsync(
            "HistoryWithImage.json",
            [
                new HistoryInfo
                {
                    ID = "uia-preview",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 4, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "direct text history",
                    ImagePath = "uia.bmp",
                    SourceMode = TextGrabMode.Fullscreen,
                    LanguageTag = UiAutomationLang.Tag,
                    LanguageKind = LanguageKind.UiAutomation,
                }
            ]);

        HistoryService historyService = new();
        HistoryInfo historyItem = Assert.Single(historyService.GetRecentGrabs());

        Assert.True(historyItem.UsedUiAutomation);
        Assert.Equal(LanguageKind.Global, historyItem.LanguageKind);
        Assert.NotEqual(UiAutomationLang.Tag, historyItem.LanguageTag);
        Assert.IsNotType<UiAutomationLang>(historyItem.OcrLanguage);

        historyService.WriteHistory();
        historyService.ReleaseLoadedHistories();

        string savedHistoryJson = await FileUtilities.GetTextFileAsync("HistoryWithImage.json", FileStorageKind.WithHistory);
        Assert.DoesNotContain("\"LanguageKind\": \"UiAutomation\"", savedHistoryJson);
        Assert.DoesNotContain($"\"LanguageTag\": \"{UiAutomationLang.Tag}\"", savedHistoryJson);
        Assert.Contains("\"UsedUiAutomation\": true", savedHistoryJson);
    }

    [WpfFact]
    public async Task TextHistory_PreservesMarkdownEditorModeAndSource()
    {
        await SaveHistoryFileAsync(
            "HistoryTextOnly.json",
            [
                new HistoryInfo
                {
                    ID = "markdown-history",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 5, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "# Heading\r\n\r\n**bold**",
                    SourceMode = TextGrabMode.EditText,
                    EditorMode = EtwEditorMode.Markdown
                }
            ]);

        HistoryService historyService = new();
        HistoryInfo historyItem = Assert.Single(historyService.GetEditWindows());

        Assert.Equal(EtwEditorMode.Markdown, historyItem.EditorMode);
        Assert.Equal("# Heading\r\n\r\n**bold**", historyItem.TextContent);
    }

    [WpfFact]
    public void TextHistory_UpdatesOpenedEditWindowInsteadOfAddingANewItem()
    {
        string root = Path.Combine(Path.GetTempPath(), $"text-grab-history-update-{Guid.NewGuid():N}");
        AutomationProfile profile = AutomationProfile.TryCreate(
            new[] {"Text-Grab.exe"},
            name => name == AutomationProfile.ProfileEnvironmentVariable ? root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        bool originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
        using IDisposable scope = AutomationProfile.OverrideCurrentForTests(profile);
        AppUtilities.TextGrabSettings.UseHistory = true;

        try
        {
            HistoryInfo original = new()
            {
                ID = "edit-history-item",
                CaptureDateTime = new DateTimeOffset(2024, 1, 5, 12, 0, 0, TimeSpan.Zero),
                TextContent = "original text",
                SourceMode = TextGrabMode.EditText,
            };
            using HistoryService historyService = new();
            SetPrivateField(historyService, "HistoryTextOnly", new List<HistoryInfo> { original });
            SetPrivateField(historyService, "_textHistoryLoaded", true);

            EditTextWindow reopenedWindow = new(original);
            reopenedWindow.Session.Text = "edited text";
            historyService.SaveToHistory(reopenedWindow);

            HistoryInfo updated = Assert.Single(historyService.GetEditWindows());
            Assert.Equal(original.ID, updated.ID);
            Assert.Equal("edited text", updated.TextContent);
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = originalUseHistory;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [WpfFact]
    public async Task TextHistory_LoadsUnknownLanguageKindsUsingGlobalFallback()
    {
        const string rawHistoryJson =
            """
            [
              {
                "ID": "legacy-language-kind",
                "CaptureDateTime": "2024-01-06T12:00:00+00:00",
                "TextContent": "legacy text history",
                "SourceMode": "EditText",
                "LanguageTag": "en-US",
                "LanguageKind": "LegacyPreview"
              }
            ]
            """;

        await FileUtilities.SaveTextFile(rawHistoryJson, "HistoryTextOnly.json", FileStorageKind.WithHistory);

        HistoryService historyService = new();
        HistoryInfo historyItem = Assert.Single(historyService.GetEditWindows());

        Assert.Equal("legacy text history", historyItem.TextContent);
        Assert.Equal(LanguageKind.Global, historyItem.LanguageKind);

        historyService.WriteHistory();
        historyService.ReleaseLoadedHistories();

        string savedHistoryJson = await FileUtilities.GetTextFileAsync("HistoryTextOnly.json", FileStorageKind.WithHistory);
        Assert.DoesNotContain("LegacyPreview", savedHistoryJson);
        Assert.Contains("\"LanguageKind\": \"Global\"", savedHistoryJson);
    }

    [WpfFact]
    public async Task TextHistory_RecoversValidEntriesWhenOneEntryIsMalformed()
    {
        const string rawHistoryJson =
            """
            [
              {
                "ID": "valid-entry",
                "CaptureDateTime": "2024-01-07T12:00:00+00:00",
                "TextContent": "valid text history",
                "SourceMode": "EditText"
              },
              {
                "ID": "bad-entry",
                "CaptureDateTime": "2024-01-08T12:00:00+00:00",
                "TextContent": "bad text history",
                "SourceMode": { "unexpected": true }
              }
            ]
            """;

        await FileUtilities.SaveTextFile(rawHistoryJson, "HistoryTextOnly.json", FileStorageKind.WithHistory);

        HistoryService historyService = new();
        HistoryInfo historyItem = Assert.Single(historyService.GetEditWindows());

        Assert.Equal("valid-entry", historyItem.ID);
        Assert.Equal("valid text history", historyItem.TextContent);
    }

    [WpfFact]
    public void TextHistory_WriteHistory_PersistsSavedEditWindowText()
    {
        bool originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
        AppUtilities.TextGrabSettings.UseHistory = true;

        try
        {
            HistoryService historyService = new();
            historyService.DeleteHistory();
            SetPrivateField(historyService, "HistoryTextOnly", new List<HistoryInfo>
            {
                new()
                {
                    ID = "saved-edit-window",
                    CaptureDateTime = new DateTimeOffset(2024, 1, 6, 12, 0, 0, TimeSpan.Zero),
                    TextContent = "history text from close action",
                    SourceMode = TextGrabMode.EditText
                }
            });
            SetPrivateField(historyService, "_textHistoryLoaded", true);
            SetPrivateField(historyService, "_textHistoryDirty", true);

            historyService.WriteHistory();
            historyService.ReleaseLoadedHistories();

            HistoryInfo historyItem = Assert.Single(historyService.GetEditWindows());
            Assert.Equal("history text from close action", historyItem.TextContent);
        }
        finally
        {
            AppUtilities.TextGrabSettings.UseHistory = originalUseHistory;
        }
    }

    [WpfFact]
    public void RemoveTextAndImageItems_DropOnlyThoseItems_AndTheImageFile()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("remove");
        HistoryInfo keptText = TextItem("kept-text", "kept");
        HistoryInfo removedText = TextItem("removed-text", "removed");
        HistoryInfo keptImage = ImageItem("kept-image", "kept.bmp");
        HistoryInfo removedImage = ImageItem("removed-image", "removed.bmp");
        Directory.CreateDirectory(profile.HistoryDirectory);
        File.WriteAllBytes(Path.Combine(profile.HistoryDirectory, "kept.bmp"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(profile.HistoryDirectory, "removed.bmp"), [1, 2, 3]);

        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { keptText, removedText });
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "HistoryWithImage", new List<HistoryInfo> { keptImage, removedImage });
        SetPrivateField(service, "_imageHistoryLoaded", true);

        service.RemoveTextHistoryItem(removedText);
        service.RemoveImageHistoryItem(removedImage);
        service.WriteHistory();
        service.ReleaseLoadedHistories();

        Assert.Equal("kept-text", Assert.Single(service.GetEditWindows()).ID);
        Assert.Equal("kept-image", Assert.Single(service.GetRecentGrabs()).ID);
        Assert.True(File.Exists(Path.Combine(profile.HistoryDirectory, "kept.bmp")));
        Assert.False(File.Exists(Path.Combine(profile.HistoryDirectory, "removed.bmp")));
    }

    [WpfFact]
    public async Task DeleteHistory_RemovesTheHistoryFolder()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("delete");
        Assert.True(await SaveHistoryFileAsync("HistoryTextOnly.json", [TextItem("doomed", "doomed")]));
        Assert.True(Directory.Exists(profile.HistoryDirectory));

        using HistoryService service = new();
        Assert.Single(service.GetEditWindows());
        service.DeleteHistory();

        Assert.False(Directory.Exists(profile.HistoryDirectory));
        Assert.Empty(service.GetEditWindows());
    }

    [WpfFact]
    public void SaveToHistory_RetriesTheLoadRatherThanSavingOverABlockedBackup()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("blocked-recovery");
        Directory.CreateDirectory(profile.HistoryDirectory);
        string destination = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
        string backup = $"{destination}.0123abcd.bak.tmp";
        File.WriteAllText(backup, JsonSerializer.Serialize(new[] { TextItem("previous", "previous") }, HistoryJsonOptions));

        using HistoryService service = new();
        EditTextWindow window = new();
        window.Session.Text = "new capture";
        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => service.SaveToHistory(window));
            service.WriteHistory();
            Assert.True(File.Exists(backup));
            Assert.False(File.Exists(destination));
        }

        service.SaveToHistory(window);
        service.WriteHistory();

        using HistoryService reopened = new();
        Assert.Equal(new[] { "previous", "new capture" }, reopened.GetEditWindows().Select(item => item.TextContent));
    }

    [WpfFact]
    public void DeleteHistory_DoesNotRecoverALeftoverBackupThatCouldNotBeDeleted()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("clear-recovery");
        Directory.CreateDirectory(profile.HistoryDirectory);
        string backup = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json.0123abcd.bak.tmp");
        File.WriteAllText(backup, """[{"ID":"cleared","TextContent":"cleared","SourceMode":"EditText"}]""");
        File.SetLastWriteTimeUtc(backup, DateTime.UtcNow.AddMinutes(-5));

        using (HistoryService service = new())
        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service.DeleteHistory();
            Assert.True(File.Exists(backup));
        }

        using HistoryService reopened = new();
        Assert.Empty(reopened.GetEditWindows());
        Assert.False(File.Exists(Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json")));
    }

    [WpfFact]
    public void EachRemove_RecordsExactlyOneDeletion_WithItsList()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("journal-remove");
        HistoryInfo text = TextItem("text-to-delete", "text");
        HistoryInfo image = ImageItem("image-to-delete", "image.bmp");

        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { text });
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "HistoryWithImage", new List<HistoryInfo> { image });
        SetPrivateField(service, "_imageHistoryLoaded", true);

        service.RemoveTextHistoryItem(text);
        service.RemoveImageHistoryItem(image);
        // Removing an item that is no longer there deletes nothing, so records nothing.
        service.RemoveTextHistoryItem(text);
        service.RemoveImageHistoryItem(image);

        Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
        Assert.True(service.FlushPendingWrites());
        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
        Assert.Equal(
            new[] { ("text-to-delete", "text"), ("image-to-delete", "image") },
            journal.Deleted.Select(entry => (entry.Id, entry.List)));
        Assert.Null(journal.ClearedBefore);
    }

    [WpfFact]
    public void RetentionTrims_RecordNoDeletions()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("journal-trim");
        List<HistoryInfo> texts = [.. Enumerable.Range(0, HistoryFileUtilities.MaxHistoryTextOnly + 1).Select(i => TextItem($"text-{i}", $"text {i}", minute: i % 60))];
        List<HistoryInfo> grabs = [.. Enumerable.Range(0, HistoryFileUtilities.MaxHistoryWithImages + 1).Select(i => ImageItem($"grab-{i}", $"grab-{i}.bmp", minute: i))];
        Directory.CreateDirectory(profile.HistoryDirectory);
        foreach (HistoryInfo grab in grabs)
            File.WriteAllBytes(Path.Combine(profile.HistoryDirectory, grab.ImagePath), [1, 2, 3]);

        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", texts);
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "HistoryWithImage", grabs);
        SetPrivateField(service, "_imageHistoryLoaded", true);
        SetPrivateField(service, "_textHistoryDirty", true);
        SetPrivateField(service, "_imageHistoryDirty", true);

        service.WriteHistory();
        service.ReleaseLoadedHistories();

        Assert.Equal(HistoryFileUtilities.MaxHistoryTextOnly, service.GetEditWindows().Count);
        Assert.Equal(HistoryFileUtilities.MaxHistoryWithImages, service.GetRecentGrabs().Count);
        Assert.False(File.Exists(Path.Combine(profile.HistoryDirectory, "grab-0.bmp")));
        Assert.False(File.Exists(HistorySyncJournalUtilities.GetJournalPath()));
    }

    /// <summary>
    /// A new window whose text matches an existing item takes over that item: its ID and its
    /// SyncRevision. That replaces the item; it deletes nothing.
    /// </summary>
    [WpfFact]
    public void SameTextTakeover_KeepsTheIdAndSyncRevision_AndRecordsNoDeletion()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("journal-takeover");
        HistoryInfo existing = TextItem("existing", "same text");
        existing.SyncRevision = "1907";
        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { existing });
        SetPrivateField(service, "_textHistoryLoaded", true);

        EditTextWindow window = new();
        window.Session.Text = "same text";
        Assert.Null(window.AsHistoryItem().SyncRevision);
        service.SaveToHistory(window);

        HistoryInfo saved = Assert.Single(service.GetEditWindows());
        Assert.Equal("existing", saved.ID);
        Assert.Equal("1907", saved.SyncRevision);
        Assert.False(File.Exists(HistorySyncJournalUtilities.GetJournalPath()));
    }

    /// <summary>
    /// The sync pipe deletes by ID, so the item may already be gone. Removing one that isn't in the
    /// list does nothing and journals nothing.
    /// </summary>
    [WpfFact]
    public void RemovingAMissingItem_DoesNotThrow_AndRecordsNothing()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("remove-missing");
        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { TextItem("kept", "kept text") });
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "HistoryWithImage", new List<HistoryInfo>());
        SetPrivateField(service, "_imageHistoryLoaded", true);

        service.RemoveTextHistoryItem(TextItem("missing", "missing text"));
        service.RemoveImageHistoryItem(ImageItem("missing-grab", "missing.bmp"));

        Assert.Equal("kept", Assert.Single(service.GetEditWindows()).ID);
        Assert.False(File.Exists(HistorySyncJournalUtilities.GetJournalPath()));
    }

    [WpfFact]
    public void EditTextWindow_CarriesTheSyncRevisionOfTheItemItOpened()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("revision-etw");
        HistoryInfo opened = TextItem("opened", "opened text");
        opened.SyncRevision = "1911";
        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { opened });
        SetPrivateField(service, "_textHistoryLoaded", true);

        EditTextWindow window = new(opened);
        window.Session.Text = "edited text";
        service.SaveToHistory(window);

        HistoryInfo saved = Assert.Single(service.GetEditWindows());
        Assert.Equal("opened", saved.ID);
        Assert.Equal("1911", saved.SyncRevision);
        Assert.Equal("edited text", saved.TextContent);
    }

    [WpfFact]
    public void EditTextWindow_ShowingAHistoryItem_TakesItsSyncRevision()
    {
        HistoryInfo shown = TextItem("shown", "shown text");
        shown.SyncRevision = "2001";

        EditTextWindow window = new();
        window.ShowHistoryItem(shown);
        HistoryInfo saved = window.AsHistoryItem();

        Assert.Equal("shown", saved.ID);
        Assert.Equal("2001", saved.SyncRevision);
    }


    [WpfFact]
    public async Task DeleteHistory_RecordsTheClear_AndTheJournalOutlivesTheFolder()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("journal-clear");
        Assert.True(await SaveHistoryFileAsync("HistoryTextOnly.json", [TextItem("doomed", "doomed")]));
        HistorySyncJournalUtilities.RecordDeletion("deleted-earlier", "text");
        DateTimeOffset before = DateTimeOffset.UtcNow;

        using HistoryService service = new();
        SaveLocalHistoryItem(service, HistorySyncList.Text, "pending text");
        SaveLocalHistoryItem(service, HistorySyncList.Image, "pending grab");
        service.DeleteHistory();
        service.FlushPendingWrites();

        Assert.False(Directory.Exists(profile.HistoryDirectory));
        Assert.Equal(Path.Combine(profile.DataDirectory, "HistorySyncJournal.json"), HistorySyncJournalUtilities.GetJournalPath());
        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
        Assert.NotNull(journal.ClearedBefore);
        Assert.InRange(journal.ClearedBefore.Value, before, DateTimeOffset.UtcNow);
        Assert.Empty(journal.Deleted);
    }

    [WpfTheory]
    [InlineData(HistorySyncList.Image, false)]
    [InlineData(HistorySyncList.Text, false)]
    [InlineData(HistorySyncList.Image, true)]
    [InlineData(HistorySyncList.Text, true)]
    public void WriteHistory_RetryDoesNotOverwriteTheOtherIndex(HistorySyncList lockedList, bool bothDirty)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("retry-other-index");
        const string emptyIndex = "[ ]";
        string textPath = WriteHistoryFile(profile, "HistoryTextOnly.json", "[ ]"u8.ToArray());
        string imagePath = WriteHistoryFile(profile, "HistoryWithImage.json", "[ ]"u8.ToArray());
        bool textLocked = lockedList == HistorySyncList.Text;
        string lockedPath = textLocked ? textPath : imagePath;
        string unlockedPath = textLocked ? imagePath : textPath;
        HistorySyncList unlockedList = textLocked ? HistorySyncList.Image : HistorySyncList.Text;

        using HistoryService first = new();
        Assert.Empty(first.GetEditWindows());
        Assert.Empty(first.GetRecentGrabs());
        first.FlushPendingWrites();
        Assert.Equal(emptyIndex, File.ReadAllText(textPath));
        Assert.Equal(emptyIndex, File.ReadAllText(imagePath));

        List<long> textWrites = [];
        first.TextHistoryWritten += textWrites.Add;
        string beforeOtherSave;
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            SaveLocalHistoryItem(first, lockedList, "pending in first instance");
            if (bothDirty)
                SaveLocalHistoryItem(first, unlockedList, "saved by first instance");

            first.FlushPendingWrites();
            beforeOtherSave = File.ReadAllText(unlockedPath);

            using HistoryService second = new();
            SaveLocalHistoryItem(second, unlockedList, "saved by second instance");
            second.FlushPendingWrites();
            Assert.Contains("saved by second instance", File.ReadAllText(unlockedPath));
        }

        first.FlushPendingWrites();

        using HistoryService reopened = new();
        List<HistoryInfo> lockedItems = textLocked ? reopened.GetEditWindows() : reopened.GetRecentGrabs();
        List<HistoryInfo> unlockedItems = textLocked ? reopened.GetRecentGrabs() : reopened.GetEditWindows();
        Assert.Equal("pending in first instance", Assert.Single(lockedItems).TextContent);
        Assert.Contains(unlockedItems, item => item.TextContent == "saved by second instance");
        if (bothDirty)
        {
            Assert.Contains("saved by first instance", beforeOtherSave);
            Assert.Contains(unlockedItems, item => item.TextContent == "saved by first instance");
        }
        else
        {
            Assert.Equal(emptyIndex, beforeOtherSave);
        }

        Assert.Equal(textLocked || bothDirty ? 1 : 0, textWrites.Count);
    }

    [WpfFact]
    public void ReleaseLoadedHistories_KeepsThePendingListWhenTheFlushFails()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("release-pending");
        string path = WriteHistoryFile(profile, "HistoryTextOnly.json", "[]"u8.ToArray());
        using HistoryService service = new();
        SaveLocalHistoryItem(service, HistorySyncList.Text, "pending through cache release");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            service.ReleaseLoadedHistories();

        service.FlushPendingWrites();

        using HistoryService reopened = new();
        Assert.Equal("pending through cache release", reopened.GetLastTextHistory());
    }

    [WpfFact]
    public async Task LoadHistories_OnlyRewritesTheImportedIndexThatNeedsNormalization()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("reload-index");
        using HistoryService service = new();
        SaveLocalHistoryItem(service, HistorySyncList.Image, "before import");
        WriteHistoryFile(profile, "HistoryTextOnly.json", """[{"ID":"","TextContent":"imported text","SourceMode":"EditText"}]"""u8.ToArray());
        string imagePath = WriteHistoryFile(profile, "HistoryWithImage.json", "[ ]"u8.ToArray());

        await service.LoadHistories(textReplacedOnDisk: true, imageReplacedOnDisk: true);
        service.FlushPendingWrites();

        JsonElement text = Assert.Single(ReadHistoryFile(profile, "HistoryTextOnly.json"));
        Assert.False(string.IsNullOrWhiteSpace(text.GetProperty("ID").GetString()));
        Assert.Equal("imported text", text.GetProperty("TextContent").GetString());
        Assert.Equal("[ ]", File.ReadAllText(imagePath));
    }

    [WpfFact]
    public async Task LoadHistories_KeepsPendingChangesToAnIndexThatWasNotImported()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("reload-pending");
        string imagePath = WriteHistoryFile(profile, "HistoryWithImage.json", "[]"u8.ToArray());
        using HistoryService service = new();
        SaveLocalHistoryItem(service, HistorySyncList.Image, "pending grab");
        SaveLocalHistoryItem(service, HistorySyncList.Text, "replaced by import");

        using (new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service.FlushPendingWrites();
            WriteHistoryFile(profile, "HistoryTextOnly.json", "[ ]"u8.ToArray());
            await service.LoadHistories(textReplacedOnDisk: true);
        }

        service.FlushPendingWrites();
        using HistoryService reopened = new();
        Assert.Equal("pending grab", Assert.Single(reopened.GetRecentGrabs()).TextContent);
        Assert.Empty(reopened.GetEditWindows());
    }

    private static void SaveLocalHistoryItem(HistoryService service, HistorySyncList list, string text)
    {
        if (list == HistorySyncList.Text)
        {
            EditTextWindow window = new();
            window.Session.Text = text;
            service.SaveToHistory(window);
        }
        else
        {
            using Bitmap bitmap = new(1, 1);
            HistoryInfo item = ImageItem(Guid.NewGuid().ToString(), string.Empty);
            item.TextContent = text;
            item.ImageContent = bitmap;
            service.SaveToHistory(item);
        }
    }

    /// <summary>
    /// A history file held without delete sharing makes the save fail. The change stays pending,
    /// and the save timer's retry writes it once the file is released (sync H1).
    /// </summary>
    [WpfFact]
    public void WriteHistory_KeepsAFailedSavePending_AndTheRetryWritesIt()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("retry");
        string historyFile = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
        Directory.CreateDirectory(profile.HistoryDirectory);
        File.WriteAllText(historyFile, "[]");

        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { TextItem("pending", "pending text") });
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "_textHistoryDirty", true);
        DispatcherTimer saveTimer = GetPrivateField<DispatcherTimer>(service, "saveTimer");

        using (new FileStream(historyFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service.WriteHistory();

            Assert.True(GetPrivateField<bool>(service, "_textHistoryDirty"));
            Assert.True(saveTimer.IsEnabled);
        }

        Assert.Equal("[]", File.ReadAllText(historyFile));
        Assert.True(PumpDispatcherUntil(() => !GetPrivateField<bool>(service, "_textHistoryDirty"), TimeSpan.FromSeconds(10)));
        Assert.Contains("pending text", File.ReadAllText(historyFile));
        Assert.Empty(Directory.GetFiles(profile.HistoryDirectory, "*.tmp"));
    }

    [WpfFact]
    public async Task SaveTimer_KeepsTheDispatcherResponsive_AndWritesTheNewerCheckpoint()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("timer-in-flight");
        const string index = "HistoryTextOnly.json";
        string path = WriteHistoryFile(profile, index, "[]"u8.ToArray());
        HistoryWriteBarrier barrier = new();
        using HistoryService service = new(barrier.WriteAsync);
        EditorHistoryBinding binding = new();
        List<(long Submission, bool LastCheckpointWritten, string? Text)> acknowledgements = [];
        service.TextHistoryWritten += submission =>
        {
            binding.HistoryWritten(submission);
            acknowledgements.Add((submission, binding.IsLastCheckpointWritten,
                Assert.Single(ReadHistoryFile(profile, index)).GetProperty("TextContent").GetString()));
        };

        try
        {
            using FileStream lockedIndex = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            SaveEdit(service, binding, "older checkpoint");
            await barrier.Entered.Task.WaitAsync(HistoryWriteBarrier.Timeout);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() =>
            {
                Assert.False(barrier.FirstPublication.Task.IsCompleted);
                Assert.Empty(acknowledgements);
                Assert.Equal("[]", ReadShared(path));
                SaveEdit(service, binding, "newer checkpoint");
            });
        }
        finally
        {
            barrier.Release.TrySetResult();
        }

        Assert.True(PumpDispatcherUntil(() => acknowledgements.Count == 2, HistoryWriteBarrier.Timeout));
        Assert.Equal([(1, false, "older checkpoint"), (2, true, "newer checkpoint")], acknowledgements);
        using HistoryService reopened = new();
        Assert.Equal("newer checkpoint", Assert.Single(reopened.GetEditWindows()).TextContent);
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteHistory_ExplicitFlushOrDispose_JoinsTheTimerAndWritesTheLatestEdit(bool dispose)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("timer-drain");
        HistoryWriteBarrier barrier = new();
        using HistoryService service = new(barrier.WriteAsync);
        EditorHistoryBinding binding = new();
        List<long> acknowledgements = [];
        service.TextHistoryWritten += acknowledgements.Add;

        try
        {
            SaveEdit(service, binding, "in-flight checkpoint");
            await barrier.Entered.Task.WaitAsync(HistoryWriteBarrier.Timeout);
            SaveEdit(service, binding, "latest before drain");
        }
        finally
        {
            barrier.Release.TrySetResult();
        }

        if (dispose)
            service.Dispose();
        else
            service.FlushPendingWrites();

        using HistoryService reopened = new();
        Assert.Equal("latest before drain", Assert.Single(reopened.GetEditWindows()).TextContent);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal([1L, 2L], acknowledgements);
    }

    [WpfFact]
    public async Task DeleteHistory_DrainsTheTimerWithoutAcknowledgingOrResurrectingItsSnapshot()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("clear-in-flight");
        HistoryWriteBarrier barrier = new();
        using HistoryService service = new(barrier.WriteAsync);
        List<long> acknowledgements = [];
        service.TextHistoryWritten += acknowledgements.Add;

        try
        {
            SaveEdit(service, new EditorHistoryBinding(), "cleared checkpoint");
            await barrier.Entered.Task.WaitAsync(HistoryWriteBarrier.Timeout);
        }
        finally
        {
            barrier.Release.TrySetResult();
        }

        service.DeleteHistory();

        Assert.True(barrier.FirstPublication.Task.IsCompletedSuccessfully);
        Assert.NotNull(await barrier.FirstPublication.Task);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(acknowledgements);
        using HistoryService reopened = new();
        Assert.Empty(reopened.GetEditWindows());
    }

    [WpfFact]
    public void WriteHistory_StopsRetryingAfterTenFailuresInARow_UntilTheNextChange()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("retry-limit");
        string historyFile = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
        Directory.CreateDirectory(profile.HistoryDirectory);
        File.WriteAllText(historyFile, "[]");

        using HistoryService service = new();
        SetPrivateField(service, "HistoryTextOnly", new List<HistoryInfo> { TextItem("pending", "pending text") });
        SetPrivateField(service, "_textHistoryLoaded", true);
        SetPrivateField(service, "_textHistoryDirty", true);
        DispatcherTimer saveTimer = GetPrivateField<DispatcherTimer>(service, "saveTimer");
        saveTimer.Interval = TimeSpan.FromMilliseconds(10);

        using (new FileStream(historyFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            saveTimer.Start();
            Assert.True(PumpDispatcherUntil(() => GetPrivateField<int>(service, "_consecutiveFailedWrites") == 10,
                HistoryWriteBarrier.Timeout));
            Assert.False(saveTimer.IsEnabled);
            Assert.True(GetPrivateField<bool>(service, "_textHistoryDirty"));
        }

        // The next change starts the timer again, and a save that works clears the count.
        SaveLocalHistoryItem(service, HistorySyncList.Text, "another text");
        Assert.True(saveTimer.IsEnabled);
        service.WriteHistory();

        Assert.False(GetPrivateField<bool>(service, "_textHistoryDirty"));
        Assert.Equal(0, GetPrivateField<int>(service, "_consecutiveFailedWrites"));
        Assert.Contains("pending text", File.ReadAllText(historyFile));
    }

    /// <summary>Runs this thread's dispatcher, timers included, until the condition holds.</summary>
    private static bool PumpDispatcherUntil(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
                return false;

            DispatcherFrame frame = new();
            DispatcherTimer exitFrame = new(
                TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
            Dispatcher.PushFrame(frame);
            exitFrame.Stop();
        }

        return true;
    }

    private sealed class HistoryWriteBarrier
    {
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HistoryFileStamp?> FirstPublication { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HistoryFileStamp?> WriteAsync(HistoryInfo[] snapshot, string fileName, HistoryFileStamp? expectedStamp)
        {
            if (!Entered.TrySetResult())
                return await HistoryFileUtilities.WriteHistorySnapshotAsync(snapshot, fileName, expectedStamp).ConfigureAwait(false);

            // Bound the barrier so a dispatcher that blocks on the worker fails the test instead of hanging.
            HistoryFileStamp? stamp = await Task.WhenAny(Release.Task, Task.Delay(Timeout)).ConfigureAwait(false) == Release.Task
                ? await HistoryFileUtilities.WriteHistorySnapshotAsync(snapshot, fileName, expectedStamp).ConfigureAwait(false)
                : null;
            FirstPublication.SetResult(stamp);
            return stamp;
        }
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        FieldInfo fieldInfo = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' was not found.");

        return (T)fieldInfo.GetValue(target)!;
    }

    private static HistoryInfo TextItem(string id, string text, int minute = 0) => new()
    {
        ID = id,
        CaptureDateTime = new DateTimeOffset(2024, 2, 1, 12, minute, 0, TimeSpan.Zero),
        TextContent = text,
        SourceMode = TextGrabMode.EditText,
    };

    private static HistoryInfo ImageItem(string id, string imagePath, int minute = 0) => new()
    {
        ID = id,
        CaptureDateTime = new DateTimeOffset(2024, 2, 1, 12, minute, 0, TimeSpan.Zero),
        TextContent = id,
        ImagePath = imagePath,
        SourceMode = TextGrabMode.GrabFrame,
    };

    /// <summary>
    /// Points the history and data folders at a fresh temporary automation-profile root, with history
    /// turned on, and puts everything back when disposed.
    /// </summary>
    private sealed class TemporaryProfile : IDisposable
    {
        private readonly IDisposable _scope;
        private readonly bool _originalUseHistory;

        private TemporaryProfile(string root, AutomationProfile profile)
        {
            Root = root;
            Profile = profile;
            _scope = AutomationProfile.OverrideCurrentForTests(profile);
            _originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
            AppUtilities.TextGrabSettings.UseHistory = true;
        }

        public string Root { get; }

        public AutomationProfile Profile { get; }

        public string HistoryDirectory => Profile.HistoryDirectory;

        public string DataDirectory => Profile.DataDirectory;

        public static TemporaryProfile Create(string name)
        {
            string root = Path.Combine(Path.GetTempPath(), $"text-grab-history-{name}-{Guid.NewGuid():N}");
            AutomationProfile profile = AutomationProfile.TryCreate(
                new[] { "Text-Grab.exe" },
                variable => variable == AutomationProfile.ProfileEnvironmentVariable ? root : null)
                ?? throw new InvalidOperationException("Failed to create automation profile.");
            return new TemporaryProfile(root, profile);
        }

        public void Dispose()
        {
            AppUtilities.TextGrabSettings.UseHistory = _originalUseHistory;
            _scope.Dispose();
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static void SetPrivateField<T>(object target, string fieldName, T value)
    {
        FieldInfo fieldInfo = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' was not found.");

        fieldInfo.SetValue(target, value);
    }

    private static Task<bool> SaveHistoryFileAsync(string fileName, List<HistoryInfo> historyItems)
    {
        string historyJson = JsonSerializer.Serialize(historyItems, HistoryJsonOptions);
        return FileUtilities.SaveTextFile(historyJson, fileName, FileStorageKind.WithHistory);
    }
}

[CollectionDefinition("History service", DisableParallelization = true)]
public class HistoryServiceCollectionDefinition
{
}
