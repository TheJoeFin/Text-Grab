using System.Data;
using System.IO;
using System.Text.Json;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Services;
using Text_Grab.Utilities;
using static Tests.EditTextWindowTestHost;

namespace Tests;

/// <summary>
/// The changes the sync pipe applies (H2): ApplyExternalUpsert, ApplyExternalDelete and
/// FlushPendingWrites, against a real HistoryService in a temporary profile.
/// </summary>
public partial class HistoryServiceTests
{
    private const string SyncId = "0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c";
    private const string SyncImageId = "5d1e7f60-2a4b-4c8d-9e0f-a1b2c3d4e5f6";
    private static readonly DateTimeOffset SyncTime = DateTimeOffset.Parse("2026-12-16T21:41:07.5512345+00:00");

    [WpfFact]
    public void ExternalUpsert_CreatesATextItem_WithNoFilesAndNoJournalEntry()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-create-text");
        using HistoryService service = ServiceWith(profile, text: [], images: null);
        HistoryInfo incoming = SyncTextItem(SyncId.ToUpperInvariant(), "Hello from the pipe");
        incoming.ImagePath = @"..\..\evil.bmp";
        incoming.WordBorderInfoFileName = @"..\evil.json";
        incoming.WordBorderInfoJson = "[]";

        HistorySyncResult result = service.ApplyExternalUpsert(incoming, HistorySyncList.Text, null, null);

        Assert.Equal(HistorySyncResult.Success(created: true), result);
        HistoryInfo saved = Assert.Single(service.GetEditWindows());
        Assert.Equal(SyncId, saved.ID);
        Assert.Equal("Hello from the pipe", saved.TextContent);
        Assert.Equal("1907", saved.SyncRevision);
        Assert.Equal(string.Empty, saved.ImagePath);
        Assert.Null(saved.WordBorderInfoFileName);
        Assert.Null(saved.WordBorderInfoJson);
        Assert.False(File.Exists(HistorySyncJournalUtilities.GetJournalPath()));
    }

    [WpfFact]
    public void ExternalUpsert_CreatesAnImageItem_KeepingTheJpgItWasGiven()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-create-image");
        using HistoryService service = ServiceWith(profile, text: null, images: []);
        string jpg = WriteHistoryFile(profile, "phone.jpg", [0xFF, 0xD8, 0xFF, 0xE0]);
        HistoryInfo incoming = SyncImageItem(SyncImageId);
        incoming.ImagePath = @"..\..\evil.bmp";
        incoming.WordBorderInfoFileName = "someone-elses.json";

        HistorySyncResult result = service.ApplyExternalUpsert(incoming, HistorySyncList.Image, null, "phone.jpg");
        service.FlushPendingWrites();

        Assert.Equal(HistorySyncResult.Success(created: true), result);
        HistoryInfo saved = Assert.Single(service.GetRecentGrabs());
        Assert.Equal("phone.jpg", saved.ImagePath);
        Assert.Null(saved.WordBorderInfoFileName);
        Assert.True(File.Exists(jpg));
        Assert.Equal("phone.jpg", ReadHistoryFile(profile, "HistoryWithImage.json")[0].GetProperty("ImagePath").GetString());
    }

    [WpfFact]
    public void ExternalUpsert_Replacing_KeepsTheExistingFiles_AndLeavesTheOldObjectAlone()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-replace");
        HistoryInfo existing = SyncImageItem(SyncImageId);
        existing.ImagePath = "kept.bmp";
        existing.WordBorderInfoFileName = "kept.wbi.json";
        existing.SyncRevision = "1907";
        string before = JsonSerializer.Serialize(existing);
        using HistoryService service = ServiceWith(profile, text: null, images: [existing]);
        HistoryInfo incoming = SyncImageItem(SyncImageId, "edited on the phone");
        incoming.ImagePath = "other.bmp";
        incoming.WordBorderInfoFileName = @"..\..\evil.json";
        incoming.SyncRevision = "1911";
        incoming.CaptureDateTime = SyncTime.AddMinutes(1);

        HistorySyncResult result = service.ApplyExternalUpsert(incoming, HistorySyncList.Image, SyncTime, null);

        Assert.Equal(HistorySyncResult.Success(created: false), result);
        HistoryInfo saved = Assert.Single(service.GetRecentGrabs());
        Assert.NotSame(existing, saved);
        Assert.Equal("edited on the phone", saved.TextContent);
        Assert.Equal("1911", saved.SyncRevision);
        Assert.Equal("kept.bmp", saved.ImagePath);
        Assert.Equal("kept.wbi.json", saved.WordBorderInfoFileName);
        Assert.Equal(before, JsonSerializer.Serialize(existing));
    }

    /// <summary>The hub leaves the table out when a phone wrote the text. The window then reads it from the text.</summary>
    [WpfFact]
    public void ExternalUpsert_OfASpreadsheetWithoutItsTable_OpensWithThePhonesCells()
    {
        using OpenEditor editor = new("sync-table-opens");
        HistoryInfo onPc = editor.Add("Part\tQty\r\nBolt\t2", EtwEditorMode.Spreadsheet);
        HistoryInfo phone = SyncTableItem(onPc.ID, "Part\tQty\r\nBolt\t3\r\nNut, hex\t5", tableJson: null);

        Assert.True(editor.Service.ApplyExternalUpsert(phone, HistorySyncList.Text, SyncTime, null).Ok);
        EditTextWindow window = editor.Open(editor.Row(onPc.ID)!);

        DataView cells = Assert.IsType<DataView>(Grid(window).ItemsSource);
        Assert.Equal("Part", cells[0][0]);
        Assert.Equal("3", cells[1][1]);
        Assert.Equal("Nut, hex", cells[2][0]);
        Assert.Equal("5", cells[2][1]);
        Assert.Equal(phone.TextContent, window.AsHistoryItem().TextContent);
    }

    /// <summary>
    /// The text wins over the table, whether the hub left the table out or sent one that says something
    /// else. The formatting, which only Text Grab has, stays where it was.
    /// </summary>
    [WpfTheory]
    [InlineData("no table")]
    [InlineData("the table from before the edit")]
    [InlineData("another table")]
    [InlineData("not a table")]
    public void ExternalUpsert_OfANewSpreadsheetText_RebuildsTheTable_KeepingItsFormatting(string sent)
    {
        using OpenEditor editor = new($"sync-table-{sent.Replace(' ', '-')}");
        string before = FormattedTable("Part\tQty\r\nBolt\t2");
        HistoryInfo onPc = SyncTableItem(SyncId, "Part\tQty\r\nBolt\t2", before);
        Assert.True(editor.Service.ApplyExternalUpsert(onPc, HistorySyncList.Text, null, null).Ok);
        EditTextTableDocument otherTable = EditTextTableDocument.CreateFromText("other\ttable");
        otherTable.SetColumnWidth(0, 999);
        HistoryInfo phone = SyncTableItem(SyncId, "Part\tQty\r\nBolt\t3\r\nNut\t5", sent switch
        {
            "no table" => null,
            "the table from before the edit" => before,
            "another table" => otherTable.SerializeToJson(),
            _ => "{ not json",
        });

        Assert.True(editor.Service.ApplyExternalUpsert(phone, HistorySyncList.Text, SyncTime, null).Ok);

        HistoryInfo saved = editor.Row(SyncId)!;
        EditTextTableDocument table = EditTextTableDocument.TryDeserialize(saved.EditTextTableDocumentJson)!;
        Assert.Equal(phone.TextContent, saved.TextContent);
        Assert.Equal(phone.TextContent, table.SerializeToText());
        Assert.Equal(new double?[] { 160, 240 }, table.ColumnWidths.Take(2));
        Assert.Equal(new double?[] { 28, 44, null }, table.RowHeights.Take(3));
        Assert.Equal([new EditTextTableWrappedCell(1, 1)], table.WrappedCells);
        Assert.Equal((40, 12), (table.MinimumRowCount, table.MinimumColumnCount));
        Assert.Equal(before, onPc.EditTextTableDocumentJson);

        EditTextWindow window = editor.Open(saved);
        Assert.Equal("3", Assert.IsType<DataView>(Grid(window).ItemsSource)[1][1]);
        Assert.Equal(new double[] { 160, 240 }, Grid(window).Columns.Take(2).Select(column => column.Width.Value));
    }

    /// <summary>A table that says what its text says is stored as it was sent, with the formatting it came with.</summary>
    [WpfTheory]
    [InlineData("Part\tQty\r\nBolt\t2")]
    [InlineData("a\tb\r\n\t\r\n\t")]
    [InlineData("city, state\r\nAustin, TX")]
    [InlineData("first\r\n\r\nlast")]
    [InlineData("<items><item id=\"1\"><name>A</name></item><item id=\"2\"><name>B</name></item></items>")]
    public void ExternalUpsert_OfATableThatMatchesItsText_LeavesItAlone(string text)
    {
        using OpenEditor editor = new("sync-table-matches");
        HistoryInfo fromWindow = editor.Open(editor.Add(text, EtwEditorMode.Spreadsheet)).AsHistoryItem();
        EditTextTableDocument widened = EditTextTableDocument.TryDeserialize(fromWindow.EditTextTableDocumentJson)!;
        widened.SetColumnWidth(0, 321);
        string sent = widened.SerializeToJson();
        HistoryInfo onPc = editor.Row(fromWindow.ID)!;

        Assert.True(editor.Service.ApplyExternalUpsert(
            SyncTableItem(onPc.ID, fromWindow.TextContent, sent), HistorySyncList.Text, onPc.CaptureDateTime, null).Ok);

        Assert.Equal(sent, editor.Row(onPc.ID)!.EditTextTableDocumentJson);
    }

    [WpfFact]
    public void ExternalUpsert_OfAnItemThatIsNotASpreadsheet_GetsNoTable()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-table-text-mode");
        HistoryInfo existing = SyncTextItem(SyncId, "a\tb");
        existing.EditTextTableDocumentJson = FormattedTable("a\tb");
        using HistoryService service = ServiceWith(profile, text: [existing], images: null);

        Assert.True(service.ApplyExternalUpsert(SyncTextItem(SyncId, "a\tc"), HistorySyncList.Text, SyncTime, null).Ok);

        Assert.Null(Assert.Single(service.GetEditWindows()).EditTextTableDocumentJson);
    }

    [WpfFact]
    public void ExternalUpsert_ChecksIfUnchangedSince_AsAnInstant()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-changed");
        HistoryInfo existing = SyncTextItem(SyncId, "original");
        using HistoryService service = ServiceWith(profile, text: [existing], images: null);

        HistorySyncResult stale = service.ApplyExternalUpsert(SyncTextItem(SyncId, "stale"), HistorySyncList.Text, SyncTime.AddTicks(-1), null);
        HistorySyncResult createOnly = service.ApplyExternalUpsert(SyncTextItem(SyncId, "create"), HistorySyncList.Text, null, null);
        HistorySyncResult missing = service.ApplyExternalUpsert(SyncTextItem(Guid.NewGuid().ToString(), "missing"), HistorySyncList.Text, SyncTime, null);
        HistorySyncResult sameInstant = service.ApplyExternalUpsert(SyncTextItem(SyncId, "same instant"), HistorySyncList.Text, SyncTime.ToOffset(TimeSpan.FromHours(-8)), null);

        Assert.Equal(HistorySyncResult.ChangedSince(SyncTime), stale);
        Assert.Equal(HistorySyncResult.ChangedSince(SyncTime), createOnly);
        Assert.Equal(HistorySyncResult.ChangedSince(null), missing);
        Assert.True(sameInstant.Ok);
        Assert.Equal("same instant", Assert.Single(service.GetEditWindows()).TextContent);
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalGrabEdit_RebasesOverAnUnrelatedGrabWithoutCreatingACopy(bool publishBeforeEditing)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("rebase-inline-word-borders");
        Settings settings = new() { EnableFileBackedManagedSettings = false };
        SettingsAccess.SetResolver(() => settings);
        try
        {
            HistoryInfo original = SyncImageItem(SyncImageId, "original grab");
            original.ImagePath = "kept.bmp";
            original.WordBorderInfoFileName = $"{original.ID}.wordborders.json";
            original.WordBorderInfoJson = """[{"Word":"original"}]""";
            Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], "HistoryWithImage", 10));

            using HistoryService first = new();
            if (publishBeforeEditing)
            {
                HistoryInfo updated = SyncImageItem(original.ID, "first edit");
                updated.CaptureDateTime = original.CaptureDateTime.AddTicks(1);
                Assert.True(first.ApplyExternalUpsert(updated, HistorySyncList.Image, original.CaptureDateTime, null).Ok);
                Assert.True(first.FlushPendingWrites());
            }

            HistoryInfo existing = Assert.Single(first.GetRecentGrabs());
            Assert.Equal(original.WordBorderInfoJson, existing.WordBorderInfoJson);
            HistoryInfo edited = SyncImageItem(existing.ID, "local grab edit");
            edited.CaptureDateTime = existing.CaptureDateTime.AddTicks(1);
            first.SaveGrabFrameToHistory(() => edited);

            using HistoryService second = new();
            SaveLocalHistoryItem(second, HistorySyncList.Image, "unrelated grab");
            Assert.True(second.FlushPendingWrites());
            Assert.Equal(original.WordBorderInfoJson,
                Assert.Single(ReadHistoryFile(profile, "HistoryWithImage.json"), row => row.GetProperty("ID").GetString() == original.ID)
                    .GetProperty(nameof(HistoryInfo.WordBorderInfoJson)).GetString());

            Assert.True(first.FlushPendingWrites());
            using HistoryService reopened = new();
            Assert.Equal("local grab edit", reopened.GetImageHistoryById(original.ID)?.TextContent);
            Assert.Equal("unrelated grab", Assert.Single(reopened.GetRecentGrabs(), row => row.ID != original.ID).TextContent);
        }
        finally
        {
            SettingsAccess.SetResolver(static () => AppUtilities.TextGrabSettings);
        }
    }

    [WpfTheory]
    [InlineData(HistorySyncList.Text, false)]
    [InlineData(HistorySyncList.Text, true)]
    [InlineData(HistorySyncList.Image, false)]
    [InlineData(HistorySyncList.Image, true)]
    public void ExternalMutation_RejectsAStaleVersion_AndKeepsBothProcessesChanges(HistorySyncList list, bool delete)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-stale-cache");
        HistoryInfo original = list == HistorySyncList.Text
            ? SyncTextItem(SyncId, "original")
            : SyncImageItem(SyncId, "original");
        original.ImagePath = list == HistorySyncList.Image ? "shared.bmp" : string.Empty;
        string? image = list == HistorySyncList.Image ? WriteHistoryFile(profile, original.ImagePath, [0x42, 0x4D]) : null;
        string indexName = list == HistorySyncList.Text ? "HistoryTextOnly" : "HistoryWithImage";
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], indexName, 10));

        using HistoryService first = new();
        List<HistoryInfo> Rows(HistoryService service) =>
            list == HistorySyncList.Text ? service.GetEditWindows() : service.GetRecentGrabs();

        Assert.Equal("original", Assert.Single(Rows(first)).TextContent);
        SaveLocalHistoryItem(first, list, "pending local capture");

        HistoryInfo newer = original.ShallowCopy();
        newer.TextContent = "newer on disk";
        newer.CaptureDateTime = original.CaptureDateTime.AddTicks(1);
        using (HistoryService second = new())
        {
            Assert.True(second.ApplyExternalUpsert(newer, list, original.CaptureDateTime, null).Ok);
            SaveLocalHistoryItem(second, list, "unrelated newer capture");
            second.FlushPendingWrites();
        }

        HistoryInfo stale = original.ShallowCopy();
        stale.TextContent = "stale request";
        HistorySyncResult result = delete
            ? first.ApplyExternalDelete(original.ID, list, original.CaptureDateTime)
            : first.ApplyExternalUpsert(stale, list, original.CaptureDateTime, null);
        Assert.Equal(HistorySyncResult.ChangedSince(newer.CaptureDateTime), result);
        Assert.Equal("newer on disk", Rows(first).Single(row => row.ID == original.ID).TextContent);
        Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
        if (image is not null)
            Assert.True(File.Exists(image));

        first.FlushPendingWrites();
        using HistoryService reopened = new();
        Assert.Equal(new[] { "newer on disk", "pending local capture", "unrelated newer capture" },
            Rows(reopened).Select(row => row.TextContent).Order());
    }

    [WpfTheory]
    [InlineData(HistorySyncList.Text)]
    [InlineData(HistorySyncList.Image)]
    public void ExternalMutation_UsesTheRefreshedListForAValidVersion(HistorySyncList list)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-refresh-clean");
        HistoryInfo original = list == HistorySyncList.Text ? SyncTextItem(SyncId, "original") : SyncImageItem(SyncId, "original");
        string indexName = list == HistorySyncList.Text ? "HistoryTextOnly" : "HistoryWithImage";
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], indexName, 10));

        using HistoryService first = new();
        Assert.Single(list == HistorySyncList.Text ? first.GetEditWindows() : first.GetRecentGrabs());

        HistoryInfo newer = original.ShallowCopy();
        newer.TextContent = "newer on disk";
        newer.CaptureDateTime = original.CaptureDateTime.AddTicks(1);
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([newer], indexName, 10));

        HistoryInfo accepted = newer.ShallowCopy();
        accepted.TextContent = "accepted";
        accepted.CaptureDateTime = newer.CaptureDateTime.AddTicks(1);
        Assert.True(first.ApplyExternalUpsert(accepted, list, newer.CaptureDateTime, null).Ok);
        first.FlushPendingWrites();

        Assert.Equal("accepted", Assert.Single(ReadHistoryFile(profile, $"{indexName}.json")).GetProperty("TextContent").GetString());
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExternalMutation_AConcurrentPublicationDoesNotOverwriteDisk(bool sameItem)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-publication-race");
        HistoryInfo original = SyncTextItem(SyncId, "original");
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], "HistoryTextOnly", 10));
        HistoryWriteBarrier barrier = new();
        using HistoryService first = new(barrier.WriteAsync);
        using HistoryService second = new();

        HistoryInfo queued = SyncTextItem(SyncId, "queued in the first process");
        queued.CaptureDateTime = original.CaptureDateTime.AddTicks(1);
        Assert.True(first.ApplyExternalUpsert(queued, HistorySyncList.Text, original.CaptureDateTime, null).Ok);

        try
        {
            Assert.True(PumpDispatcherUntil(() => barrier.Entered.Task.IsCompleted, HistoryWriteBarrier.Timeout));
            HistoryInfo racing = SyncTextItem(sameItem ? SyncId : Guid.NewGuid().ToString(), "published by the second process");
            racing.CaptureDateTime = queued.CaptureDateTime.AddTicks(1);
            Assert.True(second.ApplyExternalUpsert(racing, HistorySyncList.Text, sameItem ? original.CaptureDateTime : null, null).Ok);
            second.FlushPendingWrites();
            if (sameItem)
            {
                Assert.Equal(HistorySyncResult.ChangedSince(racing.CaptureDateTime),
                    first.ApplyExternalDelete(SyncId, HistorySyncList.Text, original.CaptureDateTime));
            }
        }
        finally
        {
            barrier.Release.TrySetResult();
        }

        Assert.True(PumpDispatcherUntil(() => barrier.FirstPublication.Task.IsCompleted, HistoryWriteBarrier.Timeout));
        Assert.Null(barrier.FirstPublication.Task.GetAwaiter().GetResult());
        SaveLocalHistoryItem(first, HistorySyncList.Image, "independent grab");
        first.FlushPendingWrites();

        using HistoryService reopened = new();
        Assert.Equal("independent grab", Assert.Single(reopened.GetRecentGrabs()).TextContent);
        if (sameItem)
        {
            DateTimeOffset current = queued.CaptureDateTime.AddTicks(1);
            Assert.Equal(HistorySyncResult.ChangedSince(current),
                first.ApplyExternalDelete(SyncId, HistorySyncList.Text, original.CaptureDateTime));
            Assert.Equal("published by the second process", reopened.GetTextHistoryById(SyncId)?.TextContent);
            Assert.Equal("queued in the first process", Assert.Single(reopened.GetEditWindows(), row => row.ID != SyncId).TextContent);
        }
        else
        {
            Assert.Equal(new[] { "published by the second process", "queued in the first process" },
                reopened.GetEditWindows().Select(row => row.TextContent).Order());
        }
    }

    [WpfTheory]
    [InlineData(HistorySyncList.Text)]
    [InlineData(HistorySyncList.Image)]
    public async Task ConflictingEdits_FlushBothVersionsAndTheUnrelatedCapture(HistorySyncList list)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("rebase-conflict-copy");
        bool text = list == HistorySyncList.Text;
        string index = text ? "HistoryTextOnly" : "HistoryWithImage";
        HistoryInfo original = text ? SyncTextItem(SyncId, "original") : SyncImageItem(SyncId, "original");
        if (!text)
        {
            original.ImagePath = "grab.bmp";
            original.WordBorderInfoFileName = "grab.wordborders.json";
            WriteHistoryFile(profile, original.ImagePath, [0x42, 0x4D]);
            WriteHistoryFile(profile, original.WordBorderInfoFileName, "[]"u8.ToArray());
        }
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], index, 10));

        using HistoryService first = new();
        EditorHistoryBinding? binding = null;
        if (text)
        {
            binding = BoundTo(Assert.Single(first.GetEditWindows()));
            first.TextHistoryWritten += binding.HistoryWritten;
            SaveEdit(first, binding, "my pending edit");
        }
        else
        {
            HistoryInfo pending = original.ShallowCopy();
            pending.TextContent = "my pending edit";
            pending.CaptureDateTime = original.CaptureDateTime.AddSeconds(1);
            Assert.True(first.ApplyExternalUpsert(pending, list, original.CaptureDateTime, null).Ok);
        }
        SaveLocalHistoryItem(first, list, "unrelated capture");

        using (HistoryService second = new())
        {
            HistoryInfo newer = original.ShallowCopy();
            newer.TextContent = "newer disk version";
            newer.CaptureDateTime = original.CaptureDateTime.AddSeconds(2);
            Assert.True(second.ApplyExternalUpsert(newer, list, original.CaptureDateTime, null).Ok);
            second.FlushPendingWrites();
        }

        JsonElement flush = await FlushThroughPipeAsync(first);
        Assert.True(flush.GetProperty("ok").GetBoolean(), flush.GetRawText());
        using HistoryService reopened = new();
        List<HistoryInfo> rows = text ? reopened.GetEditWindows() : reopened.GetRecentGrabs();
        Assert.Equal("newer disk version", Assert.Single(rows, row => row.ID == original.ID).TextContent);
        Assert.Contains(rows, row => row.TextContent == "unrelated capture");
        HistoryInfo copy = Assert.Single(rows, row => row.TextContent == "my pending edit");
        Assert.NotEqual(original.ID, copy.ID);
        Assert.Null(copy.SyncRevision);
        if (binding is not null)
        {
            Assert.Equal(binding.ReservedCopyId, copy.ID);
            Assert.Equal(original.ID, copy.SyncDraft?.ConflictOf);
            Assert.True(binding.IsLastCheckpointWritten);
            Assert.Equal(HistoryCheckpointAction.Copy, SaveEdit(first, binding, copy.TextContent));
            Assert.Equal(copy.ID, binding.Id);
            Assert.Equal(3, first.GetEditWindows().Count);
        }
        else
        {
            Assert.Equal(original.ImagePath, copy.ImagePath);
            Assert.Equal(original.WordBorderInfoFileName, copy.WordBorderInfoFileName);
        }
    }

    private static async Task<JsonElement> FlushThroughPipeAsync(HistoryService service)
    {
        using HistorySyncPipeHost host = new($"TextGrab.HistorySync.Test.{Guid.NewGuid():N}", service,
            f => Task.FromResult(f()), () => throw new InvalidOperationException("The test only sends flush requests."));
        using JsonDocument response = JsonDocument.Parse(
            await host.HandleAsync("""{"v":1,"rid":"flush","op":"flush"}"""u8.ToArray(), TestContext.Current.CancellationToken));
        return response.RootElement.Clone();
    }

    [WpfFact]
    public void ExternalUpsert_RejectsWhatItMayNotStore()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-invalid");
        HistoryInfo existingGrab = SyncImageItem(SyncImageId);
        using HistoryService service = ServiceWith(profile, text: [], images: [existingGrab]);
        HistoryInfo grabbedText = SyncTextItem(Guid.NewGuid().ToString(), "text");
        grabbedText.SourceMode = TextGrabMode.GrabFrame;
        HistoryInfo quickLookup = SyncImageItem(Guid.NewGuid().ToString());
        quickLookup.SourceMode = TextGrabMode.QuickLookup;

        HistorySyncResult[] results =
        [
            service.ApplyExternalUpsert(SyncTextItem("not-a-guid", "text"), HistorySyncList.Text, null, null),
            service.ApplyExternalUpsert(grabbedText, HistorySyncList.Text, null, null),
            service.ApplyExternalUpsert(quickLookup, HistorySyncList.Image, null, "q.jpg"),
            service.ApplyExternalUpsert(SyncTextItem(Guid.NewGuid().ToString(), new string('x', HistoryService.MaxExternalTextLength + 1)), HistorySyncList.Text, null, null),
            service.ApplyExternalUpsert(SyncTextItem(Guid.NewGuid().ToString(), "text with an image"), HistorySyncList.Text, null, "a.jpg"),
            service.ApplyExternalUpsert(SyncImageItem(Guid.NewGuid().ToString()), HistorySyncList.Image, null, null),
            service.ApplyExternalUpsert(SyncImageItem(SyncImageId), HistorySyncList.Image, SyncTime, "replacement.jpg"),
            service.ApplyExternalUpsert(SyncImageItem(Guid.NewGuid().ToString()), HistorySyncList.Image, null, @"..\evil.jpg"),
        ];

        Assert.All(results, result => Assert.Equal(HistorySyncResult.Failure(HistorySyncErrors.Invalid), result));
        Assert.Empty(service.GetEditWindows());
        Assert.Same(existingGrab, Assert.Single(service.GetRecentGrabs()));
        Assert.True(service.ApplyExternalUpsert(
            SyncTextItem(Guid.NewGuid().ToString(), new string('x', HistoryService.MaxExternalTextLength)),
            HistorySyncList.Text, null, null).Ok);
    }

    [WpfFact]
    public void HistoryOff_RefusesUpserts_ButStillDeletes()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-history-off");
        using HistoryService service = ServiceWith(profile, text: [SyncTextItem(SyncId, "delete me")], images: null);
        AppUtilities.TextGrabSettings.UseHistory = false;

        HistorySyncResult upsert = service.ApplyExternalUpsert(SyncTextItem(Guid.NewGuid().ToString(), "new"), HistorySyncList.Text, null, null);
        HistorySyncResult delete = service.ApplyExternalDelete(SyncId, HistorySyncList.Text, null);

        Assert.Equal(HistorySyncResult.Failure(HistorySyncErrors.HistoryOff), upsert);
        Assert.Equal(HistorySyncResult.Success(found: true), delete);
        Assert.Empty(service.GetEditWindows());
    }

    [WpfFact]
    public void ExternalDelete_RemovesTheItemAndItsFiles_AndJournalsItOnce()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-delete");
        HistoryInfo grab = SyncImageItem(SyncImageId);
        grab.ImagePath = "grab.bmp";
        string image = WriteHistoryFile(profile, "grab.bmp", [0x42, 0x4D]);
        using HistoryService service = ServiceWith(profile, text: null, images: [grab]);

        HistorySyncResult result = service.ApplyExternalDelete(SyncImageId.ToUpperInvariant(), HistorySyncList.Image, SyncTime);

        Assert.Equal(HistorySyncResult.Success(found: true), result);
        Assert.Empty(service.GetRecentGrabs());
        Assert.True(File.Exists(image)); // Keep artifacts while a published index can still refer to them.
        service.FlushPendingWrites();
        Assert.False(File.Exists(image));
        HistoryDeletion deletion = Assert.Single(HistorySyncJournalUtilities.Load().Deleted);
        Assert.Equal(SyncImageId, deletion.Id);
        Assert.Equal(HistorySyncJournalUtilities.ImageList, deletion.List);
    }

    [WpfFact]
    public async Task LocalImageDelete_LeavesTheNewerGrabsArtifactsIntactWhenTheDeleteIsRejected()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("local-delete-conflict");
        HistoryInfo original = SyncImageItem(SyncImageId, "original");
        original.ImagePath = "grab.bmp";
        original.WordBorderInfoFileName = "grab.wordborders.json";
        string image = WriteHistoryFile(profile, original.ImagePath, [0x42, 0x4D]);
        string boxes = WriteHistoryFile(profile, original.WordBorderInfoFileName, "[]"u8.ToArray());
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([original], "HistoryWithImage", 10));

        using HistoryService first = new();
        HistoryInfo stale = Assert.Single(first.GetRecentGrabs());
        HistoryInfo newer = SyncImageItem(original.ID, "newer grab");
        newer.CaptureDateTime = original.CaptureDateTime.AddSeconds(1);
        using (HistoryService second = new())
        {
            Assert.True(second.ApplyExternalUpsert(newer, HistorySyncList.Image, original.CaptureDateTime, null).Ok);
            second.FlushPendingWrites();
        }

        first.RemoveImageHistoryItem(stale);
        SaveLocalHistoryItem(first, HistorySyncList.Image, "unrelated capture");
        Assert.Equal("failed", (await FlushThroughPipeAsync(first)).GetProperty("error").GetString());

        using HistoryService reopened = new();
        List<HistoryInfo> rows = reopened.GetRecentGrabs();
        Assert.Contains(rows, row => row.TextContent == "unrelated capture");
        HistoryInfo persisted = Assert.Single(rows, row => row.ID == original.ID);
        Assert.Equal((original.ID, newer.CaptureDateTime, newer.TextContent, original.ImagePath, original.WordBorderInfoFileName),
            (persisted.ID, persisted.CaptureDateTime, persisted.TextContent, persisted.ImagePath, persisted.WordBorderInfoFileName));
        Assert.Equal(new byte[] { 0x42, 0x4D }, File.ReadAllBytes(image));
        Assert.Equal("[]", File.ReadAllText(boxes));
        Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
        Assert.True((await FlushThroughPipeAsync(first)).GetProperty("ok").GetBoolean());
    }

    [WpfTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LocalImageDelete_RemovesOnlyUnreferencedArtifactsAfterPublication(bool sharedImage, bool sharedBoxes)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("local-delete-artifacts");
        HistoryInfo removed = SyncImageItem(SyncImageId, "to remove");
        removed.ImagePath = "grab.bmp";
        removed.WordBorderInfoFileName = "grab.wordborders.json";
        string image = WriteHistoryFile(profile, removed.ImagePath, [0x42, 0x4D]);
        string boxes = WriteHistoryFile(profile, removed.WordBorderInfoFileName, "[]"u8.ToArray());
        HistoryInfo kept = SyncImageItem(Guid.NewGuid().ToString(), "kept");
        kept.ImagePath = sharedImage ? "GRAB.BMP" : "other.bmp";
        kept.WordBorderInfoFileName = sharedBoxes ? @"legacy\GRAB.WORDBORDERS.JSON" : null;
        const string index = "HistoryWithImage";
        Assert.True(HistoryFileUtilities.WriteHistoryFiles([removed, kept], index, 10));

        using HistoryService service = new();
        HistoryInfo loaded = Assert.IsType<HistoryInfo>(service.GetImageHistoryById(removed.ID));
        string indexPath = Path.Combine(profile.HistoryDirectory, $"{index}.json");
        using (FileStream lockedIndex = File.Open(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            service.RemoveImageHistoryItem(loaded);
            service.FlushPendingWrites();

            Assert.Contains(ReadHistoryFile(profile, $"{index}.json"), row => row.GetProperty("ID").GetString() == removed.ID);
            Assert.True(File.Exists(image));
            Assert.True(File.Exists(boxes));
            Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
        }

        service.FlushPendingWrites();
        using HistoryService reopened = new();
        Assert.Equal(kept.ID, Assert.Single(reopened.GetRecentGrabs()).ID);
        Assert.Equal(sharedImage, File.Exists(image));
        Assert.Equal(sharedBoxes, File.Exists(boxes));
        Assert.Equal(removed.ID, Assert.Single(HistorySyncJournalUtilities.Load().Deleted).Id);
    }

    [WpfFact]
    public void ExternalDelete_OfAStaleOrMissingItem()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-delete-changed");
        using HistoryService service = ServiceWith(profile, text: [SyncTextItem(SyncId, "kept")], images: null);
        string missingId = Guid.NewGuid().ToString();

        Assert.Equal(HistorySyncResult.ChangedSince(SyncTime), service.ApplyExternalDelete(SyncId, HistorySyncList.Text, SyncTime.AddSeconds(-1)));
        Assert.Equal(HistorySyncResult.Success(found: false), service.ApplyExternalDelete(missingId, HistorySyncList.Text, null));
        Assert.Equal(HistorySyncResult.ChangedSince(null), service.ApplyExternalDelete(missingId, HistorySyncList.Text, SyncTime));
        Assert.Equal(HistorySyncResult.Failure(HistorySyncErrors.Invalid), service.ApplyExternalDelete(" ", HistorySyncList.Text, null));
        Assert.Equal("kept", Assert.Single(service.GetEditWindows()).TextContent);
        Assert.False(File.Exists(HistorySyncJournalUtilities.GetJournalPath()));
    }

    [WpfFact]
    public void FlushPendingWrites_WritesTheFileAtOnce()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-flush");
        using HistoryService service = ServiceWith(profile, text: [], images: null);
        string historyFile = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
        service.FlushPendingWrites();
        Assert.False(File.Exists(historyFile));

        Assert.True(service.ApplyExternalUpsert(SyncTextItem(SyncId, "flushed"), HistorySyncList.Text, null, null).Ok);
        Assert.False(File.Exists(historyFile));
        service.FlushPendingWrites();

        JsonElement saved = Assert.Single(ReadHistoryFile(profile, "HistoryTextOnly.json"));
        Assert.Equal(SyncId, saved.GetProperty("ID").GetString());
        Assert.Equal("1907", saved.GetProperty("SyncRevision").GetString());
        Assert.Equal("2026-12-16T21:41:07.5512345+00:00", saved.GetProperty("CaptureDateTime").GetString());
        Assert.False(GetPrivateField<bool>(service, "_textHistoryDirty"));
    }

    [WpfFact]
    public void RetentionCap_StillAppliesAfterAnExternalCreate()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-retention");
        List<HistoryInfo> grabs = [.. Enumerable.Range(1, HistoryFileUtilities.MaxHistoryWithImages)
            .Select(minute => ImageItem($"grab-{minute}", $"grab-{minute}.bmp", minute))];
        using HistoryService service = ServiceWith(profile, text: null, images: grabs);
        string jpg = WriteHistoryFile(profile, "old-phone.jpg", [0xFF, 0xD8, 0xFF, 0xE0]);
        HistoryInfo older = SyncImageItem(SyncImageId);
        older.CaptureDateTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.True(service.ApplyExternalUpsert(older, HistorySyncList.Image, null, "old-phone.jpg").Ok);
        service.FlushPendingWrites();

        Assert.Equal(HistoryFileUtilities.MaxHistoryWithImages, ReadHistoryFile(profile, "HistoryWithImage.json").Length);
        Assert.DoesNotContain(service.GetRecentGrabs(), item => item.ID == SyncImageId);
        Assert.False(File.Exists(jpg));
    }

    [WpfFact]
    public void TextRetention_AllowsTheHubToRecreateAnEvictedRowWithoutReloading()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-recreate-trimmed-text");
        using HistoryService service = new();
        HistoryInfo oldest = QueueTextHistoryBeyondRetention(service);

        Assert.True(service.FlushPendingWrites());
        Assert.DoesNotContain(ReadHistoryFile(profile, "HistoryTextOnly.json"), row => row.GetProperty("ID").GetString() == oldest.ID);

        HistoryInfo restored = SyncTextItem(oldest.ID, "restored by the hub");
        restored.CaptureDateTime = SyncTime.AddDays(1);
        Assert.Equal(HistorySyncResult.Success(created: true),
            service.ApplyExternalUpsert(restored, HistorySyncList.Text, null, null));
        Assert.True(service.FlushPendingWrites());

        using HistoryService reopened = new();
        Assert.Equal("restored by the hub", reopened.GetTextHistoryById(oldest.ID)?.TextContent);
        Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextRetention_ReconcilesThePublishedRowsWithoutDiscardingANewerEdit(bool editTrimmedRow)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-trim-in-flight");
        HistoryWriteBarrier barrier = new();
        using HistoryService service = new(barrier.WriteAsync);
        HistoryInfo oldest = QueueTextHistoryBeyondRetention(service);
        HistoryInfo? cachedAfterPublication = null;
        service.TextHistoryWritten += _ => cachedAfterPublication = service.GetTextHistoryById(oldest.ID);
        HistoryInfo newer = SyncTextItem(editTrimmedRow ? oldest.ID : Guid.NewGuid().ToString(), "queued during the write");
        newer.CaptureDateTime = SyncTime.AddDays(1);

        try
        {
            await barrier.Entered.Task.WaitAsync(HistoryWriteBarrier.Timeout);
            Assert.True(service.ApplyExternalUpsert(newer, HistorySyncList.Text,
                editTrimmedRow ? oldest.CaptureDateTime : null, null).Ok);
        }
        finally
        {
            barrier.Release.TrySetResult();
        }

        Assert.True(PumpDispatcherUntil(() => barrier.FirstPublication.Task.IsCompleted, HistoryWriteBarrier.Timeout));
        Assert.NotNull(await barrier.FirstPublication.Task);
        service.FinishInFlightHistoryWrite();
        if (editTrimmedRow)
            Assert.Same(newer, cachedAfterPublication);
        else
        {
            Assert.Null(cachedAfterPublication);
            using HistoryService second = new();
            HistoryInfo restored = SyncTextItem(oldest.ID, "recreated by another writer");
            restored.CaptureDateTime = newer.CaptureDateTime.AddTicks(1);
            Assert.True(second.ApplyExternalUpsert(restored, HistorySyncList.Text, null, null).Ok);
            Assert.True(second.FlushPendingWrites());
        }

        Assert.True(service.FlushPendingWrites());
        using HistoryService reopened = new();
        Assert.Equal(newer.TextContent, reopened.GetTextHistoryById(newer.ID)?.TextContent);
        if (!editTrimmedRow)
            Assert.Equal("recreated by another writer", reopened.GetTextHistoryById(oldest.ID)?.TextContent);
        Assert.Empty(HistorySyncJournalUtilities.Load().Deleted);
    }

    private static HistoryInfo QueueTextHistoryBeyondRetention(HistoryService service)
    {
        HistoryInfo oldest = SyncTextItem(SyncId, "oldest text");
        Assert.True(service.ApplyExternalUpsert(oldest, HistorySyncList.Text, null, null).Ok);
        for (int i = 1; i <= HistoryFileUtilities.MaxHistoryTextOnly; i++)
        {
            HistoryInfo item = SyncTextItem(Guid.NewGuid().ToString(), $"text {i}");
            item.CaptureDateTime = SyncTime.AddMinutes(i);
            Assert.True(service.ApplyExternalUpsert(item, HistorySyncList.Text, null, null).Ok);
        }

        return oldest;
    }

    [WpfFact]
    public void AfterDispose_ChangesAreRefused()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("sync-disposed");
        HistoryService service = ServiceWith(profile, text: [SyncTextItem(SyncId, "kept")], images: null);
        service.Dispose();

        Assert.Equal(HistorySyncErrors.Failed, service.ApplyExternalUpsert(SyncTextItem(Guid.NewGuid().ToString(), "late"), HistorySyncList.Text, null, null).Error);
        Assert.Equal(HistorySyncErrors.Failed, service.ApplyExternalDelete(SyncId, HistorySyncList.Text, null).Error);
    }

    private static HistoryService ServiceWith(TemporaryProfile profile, List<HistoryInfo>? text, List<HistoryInfo>? images)
    {
        Directory.CreateDirectory(profile.HistoryDirectory);
        HistoryService service = new();
        if (text is not null)
        {
            SetPrivateField(service, "HistoryTextOnly", text);
            SetPrivateField(service, "_textHistoryLoaded", true);
        }

        if (images is not null)
        {
            SetPrivateField(service, "HistoryWithImage", images);
            SetPrivateField(service, "_imageHistoryLoaded", true);
        }

        return service;
    }

    private static HistoryInfo SyncTextItem(string id, string text) => new()
    {
        ID = id,
        CaptureDateTime = SyncTime,
        TextContent = text,
        SourceMode = TextGrabMode.EditText,
        SyncRevision = "1907",
    };

    private static HistoryInfo SyncTableItem(string id, string text, string? tableJson)
    {
        HistoryInfo item = SyncTextItem(id, text);
        item.EditorMode = EtwEditorMode.Spreadsheet;
        item.EditTextTableDocumentJson = tableJson;
        return item;
    }

    /// <summary>The table of <paramref name="text"/> with every kind of formatting, on a grid larger than a new one.</summary>
    private static string FormattedTable(string text)
    {
        EditTextTableDocument table = EditTextTableDocument.CreateFromText(text, minimumRowCount: 40, minimumColumnCount: 12);
        table.SetColumnWidth(0, 160);
        table.SetColumnWidth(1, 240);
        table.SetRowHeight(0, 28);
        table.SetRowHeight(1, 44);
        table.SetCellWrap(1, 1, true);
        return table.SerializeToJson();
    }

    private static HistoryInfo SyncImageItem(string id, string text = "from the phone") => new()
    {
        ID = id,
        CaptureDateTime = SyncTime,
        TextContent = text,
        SourceMode = TextGrabMode.GrabFrame,
        SourceContentKind = OpenContentKind.Image,
    };

    private static string WriteHistoryFile(TemporaryProfile profile, string name, byte[] contents)
    {
        string path = Path.Combine(Directory.CreateDirectory(profile.HistoryDirectory).FullName, name);
        File.WriteAllBytes(path, contents);
        return path;
    }

    private static JsonElement[] ReadHistoryFile(TemporaryProfile profile, string name)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(profile.HistoryDirectory, name)));
        return [.. document.RootElement.EnumerateArray().Select(element => element.Clone())];
    }
}
