using System.IO;
using System.Text.Json;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Utilities;

namespace Tests;

/// <summary>
/// The checked save of an open window (sync H3): HistoryService.SaveCheckpoint and the events open
/// windows listen to, against a real HistoryService in a temporary profile.
/// </summary>
public partial class HistoryServiceTests
{
    [WpfFact]
    public void Checkpoint_ReplacesWithoutMutating_AndCarriesTheRevision()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-replace");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        // Ahead of this PC's clock, as a phone's can be.
        opened.CaptureDateTime = DateTimeOffset.Now.AddHours(2);
        string before = JsonSerializer.Serialize(opened);
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        EditorHistoryBinding binding = BoundTo(opened);

        HistoryCheckpointAction? first = SaveEdit(service, binding, "C");
        DateTimeOffset firstTime = Assert.Single(service.GetEditWindows()).CaptureDateTime;
        HistoryCheckpointAction? second = SaveEdit(service, binding, "C2");
        service.FlushPendingWrites();

        Assert.Equal(HistoryCheckpointAction.Replace, first);
        Assert.Equal(HistoryCheckpointAction.Replace, second);
        Assert.Equal(before, JsonSerializer.Serialize(opened));
        HistoryInfo saved = Assert.Single(service.GetEditWindows());
        Assert.Equal("C2", saved.TextContent);
        Assert.Equal("1907", saved.SyncRevision);
        Assert.Equal(2, saved.SyncDraft!.Checkpoint);
        Assert.True(firstTime > opened.CaptureDateTime);
        Assert.True(saved.CaptureDateTime > firstTime);
        Assert.Equal(2, ReadHistoryFile(profile, "HistoryTextOnly.json")[0].GetProperty("SyncDraft").GetProperty("checkpoint").GetInt64());
    }

    /// <summary>The old close path takes over an item with the same text. A checkpoint must not.</summary>
    [WpfFact]
    public void Checkpoint_NeverTakesOverAnItemWithTheSameText()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-same-text");
        HistoryInfo other = SyncTextItem(SyncId, "same");
        using HistoryService service = ServiceWith(profile, text: [other], images: null);
        EditorHistoryBinding binding = new();

        Assert.Equal(HistoryCheckpointAction.Create, SaveEdit(service, binding, "same"));

        Assert.Equal(2, service.GetEditWindows().Count);
        Assert.NotEqual(SyncId, binding.Id);
        Assert.Null(service.GetTextHistoryById(binding.Id)!.SyncRevision);
    }

    [WpfFact]
    public void Checkpoint_AfterThePhonesEdit_KeepsBoth()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-conflict");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        EditorHistoryBinding binding = BoundTo(opened);
        HistoryInfo phone = SyncTextItem(SyncId, "B");
        phone.SyncRevision = "1911";
        phone.CaptureDateTime = SyncTime.AddMinutes(1);
        Assert.True(service.ApplyExternalUpsert(phone, HistorySyncList.Text, SyncTime, null).Ok);

        Assert.Equal(HistoryCheckpointAction.Copy, SaveEdit(service, binding, "C"));
        service.ReleaseLoadedHistories();

        HistoryInfo original = service.GetTextHistoryById(SyncId)!;
        HistoryInfo copy = service.GetTextHistoryById(binding.Id)!;
        Assert.Equal(("B", "1911"), (original.TextContent, original.SyncRevision));
        Assert.Equal("C", copy.TextContent);
        Assert.Null(copy.SyncRevision);
        Assert.Equal(new HistorySyncDraft(copy.ID, 1, SyncId), copy.SyncDraft);
    }

    /// <summary>
    /// A failed write keeps the checkpoint in the list and unmarked. The retry that succeeds marks it, and
    /// saving again adds nothing.
    /// </summary>
    [WpfFact]
    public void Checkpoint_IsWrittenOnlyWhenTheFileIs_AndLeavesNoDuplicate()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-write-fails");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        string path = WriteHistoryFile(profile, "HistoryTextOnly.json", "[]"u8.ToArray());
        EditorHistoryBinding binding = BoundTo(opened);
        service.TextHistoryWritten += binding.HistoryWritten;

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            SaveEdit(service, binding, "C");
            service.FlushPendingWrites();

            Assert.False(binding.IsLastCheckpointWritten);
            Assert.Equal("[]", ReadShared(path));
        }

        service.FlushPendingWrites();
        Assert.True(binding.IsLastCheckpointWritten);

        Assert.Equal(HistoryCheckpointAction.Unchanged, service.SaveCheckpoint(binding, SyncTextItem("", "C")));
        service.FlushPendingWrites();
        Assert.Equal("C", Assert.Single(ReadHistoryFile(profile, "HistoryTextOnly.json")).GetProperty("TextContent").GetString());
    }

    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Checkpoint_AfterADelete_SavesNothing(bool clearAll)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-deleted");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        EditorHistoryBinding binding = BoundTo(opened);
        List<string?> deletions = [];
        service.TextItemDeleted += deletions.Add;

        if (clearAll)
            service.DeleteHistory();
        else
            service.ApplyExternalDelete(SyncId, HistorySyncList.Text, SyncTime);

        // No window told the binding: the pending deletion or the journal must stop it.
        Assert.Equal(HistoryCheckpointAction.Detached, SaveEdit(service, binding, "C"));
        Assert.True(binding.IsDetached);
        Assert.Null(service.GetTextHistoryById(SyncId));
        Assert.Equal([clearAll ? null : SyncId], deletions);
    }

    /// <summary>The list on disk changed under a loaded one: another process came, saved and went.</summary>
    [WpfTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Checkpoint_KeepsWhatAnotherProcessSavedMeanwhile(bool imageWritePending)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-other-process");
        using HistoryService service = ServiceWith(profile, text: [SyncTextItem(SyncId, "A")], images: null);
        SetPrivateField(service, "_textHistoryDirty", true);
        service.WriteHistory();
        EditorHistoryBinding binding = BoundTo(service.GetTextHistoryById(SyncId)!);

        if (imageWritePending)
            SaveLocalHistoryItem(service, HistorySyncList.Image, "pending grab");

        using (HistoryService otherProcess = new())
        {
            SaveEdit(otherProcess, new EditorHistoryBinding(), "from the other process");
            otherProcess.WriteHistory();
        }

        SaveEdit(service, binding, "C");
        service.WriteHistory();

        Assert.Equal(
            new[] { "C", "from the other process" },
            ReadHistoryFile(profile, "HistoryTextOnly.json").Select(item => item.GetProperty("TextContent").GetString()).Order());
    }

    [WpfFact]
    public void Checkpoint_WithHistoryOff_SavesNothing()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-history-off");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        AppUtilities.TextGrabSettings.UseHistory = false;

        Assert.Null(SaveEdit(service, BoundTo(opened), "C"));
        Assert.Equal("A", Assert.Single(service.GetEditWindows()).TextContent);
    }

    /// <summary>Closing a window that only looks different isn't a new version of its text.</summary>
    [WpfFact]
    public void ViewState_IsSaved_WithoutANewVersion()
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-view-state");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        EditorHistoryBinding binding = BoundTo(opened);
        HistoryInfo snapshot = SyncTextItem("", "A");
        snapshot.HasCalcPaneOpen = true;
        snapshot.CalcPaneWidth = 321;

        service.SaveViewState(binding, snapshot);

        HistoryInfo saved = Assert.Single(service.GetEditWindows());
        Assert.Equal((true, 321), (saved.HasCalcPaneOpen, saved.CalcPaneWidth));
        Assert.Equal(binding.Base, HistoryRowVersion.Of(saved));
        Assert.False(opened.HasCalcPaneOpen);
    }

    /// <summary>
    /// What the hub sends is announced with the proof only when the version replaced is the very
    /// checkpoint it names. Either way, the upsert itself is accepted as before.
    /// </summary>
    [WpfTheory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(null, false)]
    public void ExternalUpsert_PassesOnProofOnlyForTheCheckpointItReplaced(int? checkpoint, bool isProof)
    {
        using TemporaryProfile profile = TemporaryProfile.Create("checkpoint-proof");
        HistoryInfo opened = SyncTextItem(SyncId, "A");
        using HistoryService service = ServiceWith(profile, text: [opened], images: null);
        EditorHistoryBinding binding = BoundTo(opened);
        SaveEdit(service, binding, "C");
        HistoryInfo checkpointRow = service.GetTextHistoryById(SyncId)!;
        List<(HistoryInfo? Replaced, HistoryInfo Row, HistorySyncCheckpoint? Accepted)> changes = [];
        service.ExternalTextItemChanged += (replaced, row, accepted) => changes.Add((replaced, row, accepted));
        HistoryInfo phone = SyncTextItem(SyncId, "C and B");
        // What a hub that starts from the stored item sends back: the checkpoint's marker on other text.
        phone.SyncDraft = checkpointRow.SyncDraft;
        HistorySyncCheckpoint? claimed = checkpoint is int number ? new(binding.LastCheckpoint!.Id, number) : null;

        HistorySyncResult result = service.ApplyExternalUpsert(phone, HistorySyncList.Text, checkpointRow.CaptureDateTime, null, claimed);

        Assert.True(result.Ok);
        (HistoryInfo? replaced, HistoryInfo row, HistorySyncCheckpoint? accepted) = Assert.Single(changes);
        Assert.Same(checkpointRow, replaced);
        Assert.Same(phone, row);
        Assert.Equal(isProof ? claimed : null, accepted);
        Assert.Null(row.SyncDraft);
    }

    [Fact]
    public void WriterPresence_SeesOtherProcesses_AndForgetsThemWhenTheyGo()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"text-grab-presence-{Guid.NewGuid():N}");
        using HistoryWriterPresence first = HistoryWriterPresence.Register(folder);
        using HistoryWriterPresence elsewhere = HistoryWriterPresence.Register(folder + "-other");
        Assert.True(first.IsAlone());

        HistoryWriterPresence second = HistoryWriterPresence.Register(folder.ToUpperInvariant());
        Assert.False(first.IsAlone());
        Assert.False(second.IsAlone());

        second.Dispose();
        Assert.True(first.IsAlone());
        Assert.False(second.IsAlone());
        Assert.True(elsewhere.IsAlone());
    }

    private static EditorHistoryBinding BoundTo(HistoryInfo row)
    {
        EditorHistoryBinding binding = new();
        binding.Bind(row, HistoryContentHash.Of(row));
        return binding;
    }

    private static HistoryCheckpointAction? SaveEdit(HistoryService service, EditorHistoryBinding binding, string text)
    {
        binding.NoteLocalEdit();
        return service.SaveCheckpoint(binding, SyncTextItem("", text));
    }

    private static string ReadShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
