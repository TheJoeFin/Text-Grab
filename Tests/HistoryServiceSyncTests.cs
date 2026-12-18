using System.IO;
using System.Text.Json;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Utilities;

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
        Assert.False(File.Exists(image));
        HistoryDeletion deletion = Assert.Single(HistorySyncJournalUtilities.Load().Deleted);
        Assert.Equal(SyncImageId, deletion.Id);
        Assert.Equal(HistorySyncJournalUtilities.ImageList, deletion.List);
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
        Assert.False(GetPrivateField<bool>(service, "_hasPendingWrite"));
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
