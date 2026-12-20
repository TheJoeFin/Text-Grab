using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;

namespace Tests;

/// <summary>
/// Where an open editor's content may be saved, and when a version from the hub may replace it (sync H3).
/// The A, B, C and C2 of these tests are the spec's: the window opened A, the hub has B, and the
/// window saved C and then C2.
/// </summary>
public class HistoryCheckpointPlannerTests
{
    private const string OriginalId = "0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-18T09:00:00.1234567+00:00");

    private readonly List<HistoryInfo> history = [];
    private readonly HashSet<string> deleted = [];
    private readonly EditorHistoryBinding binding = new();
    private DateTimeOffset now = Start;
    private string editor = "A";
    private long submissions;

    [Fact]
    public void FirstSave_CreatesOneStableItem_OnABranchThatIsNotTheItem()
    {
        Type("draft");

        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Create, plan.Action);
        Assert.Equal(binding.Id, Assert.Single(history).ID);
        Assert.Equal(1, plan.Draft!.Checkpoint);
        Assert.Null(plan.Draft.ConflictOf);
        Assert.NotEqual(binding.Id, plan.Draft.Id);
        Assert.Equal(plan.Draft.Id, binding.ReservedCopyId);
    }

    [Fact]
    public void LaterSaves_KeepTheItemAndBranch_AndCountUp()
    {
        Open("A");

        Type("C");
        HistorySyncDraft first = Save().Draft!;
        Type("C2");
        HistoryCheckpointPlan second = Save();

        Assert.Equal(HistoryCheckpointAction.Replace, second.Action);
        Assert.Equal(first with { Checkpoint = 2 }, second.Draft);
        Assert.Equal(OriginalId, Assert.Single(history).ID);
    }

    [Fact]
    public void NothingNew_IsNotSaved()
    {
        Open("A");
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);

        Type("B");
        Type("A");
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);

        Type("C");
        Save();
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);
    }

    /// <summary>The Markdown editor can give back other text than it was loaded with. That isn't an edit.</summary>
    [Fact]
    public void AnEditorThatRewritesWhatItLoads_IsStillClean()
    {
        Put(OriginalId, "A");
        binding.Bind(Row(OriginalId)!, Hash("A normalized"));
        editor = "A normalized";
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);

        Type("A normalized!");
        Type("A normalized");
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);

        Put(OriginalId, "B");
        Assert.Equal(HistoryRefreshAction.Apply, Refresh());
    }

    [Fact]
    public void ACleanWindow_ShowsANewerVersion_AndNeverSavesItsOldText()
    {
        Open("A");
        Put(OriginalId, "B");

        Assert.Equal(HistoryRefreshAction.Apply, Refresh());
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);
    }

    [Fact]
    public void ADirtyWindow_KeepsItsText_AndSavesItAsACopy()
    {
        Open("A");
        Type("C");
        Put(OriginalId, "B");

        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.Equal(new HistorySyncDraft(plan.Id, 1, OriginalId), plan.Draft);
        Assert.Equal("B", Row(OriginalId)!.TextContent);
        Assert.Equal("C", Row(plan.Id)!.TextContent);
        Assert.Equal(plan.Id, binding.Id);
    }

    /// <summary>A → phone B; PC C, then C2 before B arrives. Text Grab sees the conflict first.</summary>
    [Fact]
    public void ConflictSeenHereFirst_SavesTheNewestTextAtTheReservedId()
    {
        Open("A");
        Type("C");
        string branch = Save().Draft!.Id;
        Type("C2");
        Put(OriginalId, "B");

        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
        HistoryCheckpointPlan copy = Save();
        Type("C3");
        HistoryCheckpointPlan next = Save();

        Assert.Equal(branch, copy.Id);
        Assert.Equal(new HistorySyncDraft(branch, 2, OriginalId), copy.Draft);
        Assert.Equal(HistoryCheckpointAction.Replace, next.Action);
        Assert.Equal(new HistorySyncDraft(branch, 3, OriginalId), next.Draft);
        Assert.Equal("B", Row(OriginalId)!.TextContent);
        Assert.Equal("C3", Row(branch)!.TextContent);
        Assert.Equal(2, history.Count);
    }

    /// <summary>The same, but the hub makes the copy first, from the older checkpoint C.</summary>
    [Fact]
    public void CopyMadeByTheHubFirst_IsTakenOver_WithoutShowingItsOlderText()
    {
        Open("A");
        Type("C");
        string branch = Save().Draft!.Id;
        Type("C2");
        Put(OriginalId, "B");
        Put(branch, "C", new HistorySyncDraft(branch, 1, OriginalId));

        Assert.Equal(HistoryRefreshAction.ContinueInCopy, Refresh());
        binding.ContinueInCopy(Row(branch)!);
        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Replace, plan.Action);
        Assert.Equal(new HistorySyncDraft(branch, 2, OriginalId), plan.Draft);
        Assert.Equal("C2", Row(branch)!.TextContent);
        Assert.Equal("B", Row(OriginalId)!.TextContent);
        Assert.Equal(2, history.Count);
    }

    /// <summary>The hub's copy is already there when the window saves, before any refresh ran.</summary>
    [Theory]
    [InlineData("C", true)]
    [InlineData("C2", false)]
    public void SavingOntoTheHubsCopy_WritesOnlyWhatItLacks(string text, bool alreadyThere)
    {
        Open("A");
        Type("C");
        string branch = Save().Draft!.Id;
        Type(text);
        Put(OriginalId, "B");
        Put(branch, "C", new HistorySyncDraft(branch, 1, OriginalId));

        HistoryCheckpointPlan plan = Plan();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.Equal(branch, plan.Id);
        Assert.Same(Row(branch), plan.Existing);
        Assert.Equal(alreadyThere, plan.Draft is null);
    }

    /// <summary>A copy edited elsewhere, or one with a marker but other text, belongs to someone else.</summary>
    [Theory]
    [InlineData("edited on the phone", false)]
    [InlineData("edited on the phone", true)]
    [InlineData("C", false)]
    public void ACopyThatIsNotExactlyOurs_IsLeftAlone(string copyText, bool withMarker)
    {
        Open("A");
        Type("C");
        string branch = Save().Draft!.Id;
        Type("C2");
        Put(OriginalId, "B");
        Put(branch, copyText, withMarker ? new HistorySyncDraft(branch, 1, OriginalId) : null);

        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.NotEqual(branch, plan.Id);
        Assert.Equal(new HistorySyncDraft(plan.Id, 1, OriginalId), plan.Draft);
        Assert.Equal(copyText, Row(branch)!.TextContent);
    }

    [Fact]
    public void ADeletedCopy_IsNotBroughtBack()
    {
        Open("A");
        Type("C");
        string branch = Save().Draft!.Id;
        Type("C2");
        Put(OriginalId, "B");
        deleted.Add(branch);

        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.NotEqual(branch, plan.Id);
        Assert.Null(Row(branch));
    }

    /// <summary>An edit of the copy starts a conflict of its own, against the copy.</summary>
    [Fact]
    public void AConflictOnTheCopy_IsAConflictOfTheCopy()
    {
        Open("A");
        Type("C");
        Put(OriginalId, "B");
        string copy = Save().Id;
        Type("C2");
        Put(copy, "phone edit of the copy");

        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.Equal(copy, plan.Draft!.ConflictOf);
        Assert.Equal("phone edit of the copy", Row(copy)!.TextContent);
        Assert.Equal(3, history.Count);
    }

    /// <summary>The window's own save isn't proof that a newer version includes it.</summary>
    [Fact]
    public void ANewerVersion_WithoutProof_DoesNotReplaceASavedCheckpoint()
    {
        Open("A");
        Type("C");
        Save();
        HubReplaces("B", accepted: null);

        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
        // Closing now must not lose C, which is nowhere in history any more.
        Assert.Equal(HistoryCheckpointAction.Copy, Plan().Action);
    }

    [Fact]
    public void ANewerVersion_ProvenToIncludeTheCheckpoint_IsShown()
    {
        Open("A");
        Type("C");
        HistorySyncDraft draft = Save().Draft!;
        HubReplaces("C and B", new HistorySyncCheckpoint(draft.Id, draft.Checkpoint));

        Assert.Equal(HistoryRefreshAction.Apply, Refresh());
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);
    }

    /// <summary>A version made from a proven one is proven too, when the window only sees the last.</summary>
    [Theory]
    [InlineData(true, HistoryRefreshAction.Apply)]
    [InlineData(false, HistoryRefreshAction.Offer)]
    public void Proof_CarriesThroughVersionsTheWindowNeverShowed(bool firstIsProven, object expected)
    {
        Open("A");
        Type("C");
        HistorySyncDraft draft = Save().Draft!;
        HubReplaces("B1", firstIsProven ? new HistorySyncCheckpoint(draft.Id, draft.Checkpoint) : null);
        HubReplaces("B2", accepted: null);

        Assert.Equal((HistoryRefreshAction)expected, Refresh());
    }

    /// <summary>Proof of an older checkpoint, or another window's, is no proof of this one.</summary>
    [Fact]
    public void ProofOfAnotherCheckpoint_DoesNotCount()
    {
        Open("A");
        Type("C");
        HistorySyncDraft first = Save().Draft!;
        Type("C2");
        Save();

        HubReplaces("B", new HistorySyncCheckpoint(first.Id, first.Checkpoint));
        Assert.Equal(HistoryRefreshAction.Offer, Refresh());

        HubReplaces("B2", new HistorySyncCheckpoint(Guid.NewGuid().ToString(), 2));
        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
    }

    [Fact]
    public void EditsAfterTheProvenCheckpoint_StillBlockTheRefresh()
    {
        Open("A");
        Type("C");
        HistorySyncDraft draft = Save().Draft!;
        Type("C2");
        HubReplaces("C and B", new HistorySyncCheckpoint(draft.Id, draft.Checkpoint));

        Assert.Equal(HistoryRefreshAction.Offer, Refresh());
        Assert.Equal(HistoryCheckpointAction.Copy, Plan().Action);
    }

    [Fact]
    public void AVersionTheEditorAlreadyShows_OnlyAdvancesTheBase()
    {
        Open("A");
        Type("B");
        Put(OriginalId, "B", revision: "1911");

        Assert.Equal(HistoryRefreshAction.AdvanceBase, Refresh());
        binding.AdvanceBase(Row(OriginalId)!, () => Hash(editor));

        Assert.Equal("1911", binding.SyncRevision);
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);
        Assert.Equal(HistoryRefreshAction.None, Refresh());
    }

    /// <summary>A new revision of the same content doesn't make the edits made to it a conflict.</summary>
    [Fact]
    public void ANewRevisionOfTheSameContent_KeepsEditsOnTheItem()
    {
        Open("A");
        Type("C");
        Put(OriginalId, "A", revision: "1911");

        Assert.Equal(HistoryCheckpointAction.Replace, Plan().Action);
        Assert.Equal(HistoryRefreshAction.AdvanceBase, Refresh());
        binding.AdvanceBase(Row(OriginalId)!, () => Hash(editor));
        HistoryCheckpointPlan plan = Plan();

        Assert.Equal(HistoryCheckpointAction.Replace, plan.Action);
        Assert.Equal(OriginalId, plan.Id);
    }

    [Fact]
    public void ADeletedItem_DetachesTheWindow()
    {
        Open("A");
        Type("C");
        history.Clear();
        deleted.Add(OriginalId);

        Assert.Equal(HistoryCheckpointAction.Detached, Plan().Action);
        Assert.Equal(HistoryRefreshAction.None, Refresh());
    }

    /// <summary>Trimming isn't deleting: new edits are kept, but not under the old ID.</summary>
    [Fact]
    public void ATrimmedItem_GetsACopyForNewEdits_AndNothingWithoutThem()
    {
        Open("A");
        history.Clear();
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);

        Type("C");
        HistoryCheckpointPlan plan = Plan();

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.NotEqual(OriginalId, plan.Id);
        Assert.Equal(OriginalId, plan.Draft!.ConflictOf);
    }

    /// <summary>A checkpoint dropped from memory before it was written isn't in history anywhere.</summary>
    [Fact]
    public void ACheckpointThatNeverReachedTheDisk_IsSavedAgain()
    {
        Type("draft");
        Save();
        history.Clear();
        Assert.Equal(HistoryCheckpointAction.Copy, Plan().Action);

        binding.HistoryWritten(submissions);
        Assert.Equal(HistoryCheckpointAction.Unchanged, Plan().Action);
    }

    [Fact]
    public void AWriteFromBeforeTheLastCheckpoint_DoesNotMarkItWritten()
    {
        Open("A");
        Type("C");
        Save();
        Type("C2");
        Save();

        binding.HistoryWritten(submissions - 1);
        Assert.False(binding.IsLastCheckpointWritten);

        binding.HistoryWritten(submissions);
        Assert.True(binding.IsLastCheckpointWritten);
    }

    [Fact]
    public void AdoptingAnotherVersion_StartsAFreshBranch()
    {
        Open("A");
        Type("C");
        HistorySyncDraft before = Save().Draft!;
        Put(OriginalId, "B");
        editor = "B";
        binding.Bind(Row(OriginalId)!, Hash(editor));

        Type("D");
        HistoryCheckpointPlan plan = Save();

        Assert.Equal(HistoryCheckpointAction.Replace, plan.Action);
        Assert.Equal(1, plan.Draft!.Checkpoint);
        Assert.NotEqual(before.Id, plan.Draft.Id);
    }

    /// <summary>Two windows on one item: the second to save can't write over the first.</summary>
    [Fact]
    public void ASecondWindowOnTheSameItem_SavesACopy()
    {
        Open("A");
        EditorHistoryBinding other = new();
        other.Bind(Row(OriginalId)!, Hash("A"));
        Type("from the first window");
        Save();

        other.NoteLocalEdit();
        HistoryCheckpointPlan plan = HistoryCheckpointPlanner.PlanSave(other, Hash("from the second"), Row, (_, _) => false);

        Assert.Equal(HistoryCheckpointAction.Copy, plan.Action);
        Assert.NotEqual(binding.LastCheckpoint!.Id, plan.Draft!.Id);
    }

    public static TheoryData<string, HistorySyncDraft?, HistorySyncDraft?, string, bool> Markers()
    {
        const string draft = "7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10";
        HistorySyncDraft onOriginal = new(draft, 2);
        HistorySyncDraft onCopy = new(draft, 2, OriginalId);
        return new TheoryData<string, HistorySyncDraft?, HistorySyncDraft?, string, bool>
        {
            // The ID, the incoming marker, the marker it replaces, the incoming text (it replaces "C"), kept?
            { OriginalId, onOriginal, onOriginal, "C", true },
            { OriginalId, onOriginal, onOriginal, "phone edit with the old marker", false },
            { OriginalId, onOriginal with { Checkpoint = 3 }, onOriginal, "C", false },
            { OriginalId, onOriginal, null, "C", false },
            { OriginalId, onCopy, onOriginal, "C", false },
            { draft, onCopy, onCopy, "C", true },
            { draft, onCopy, onCopy, "phone edit with the old marker", false },
            { draft, onCopy with { Checkpoint = 3 }, onCopy, "C2", true },
            { draft, onCopy with { Checkpoint = 1 }, onCopy, "C2", false },
            { draft, onOriginal, onCopy, "C", false },
            { draft, null, onCopy, "C", false },
        };
    }

    [Theory]
    [MemberData(nameof(Markers))]
    public void AMarkerFromTheHub_IsKeptOnlyWhereItCanBeTrue(
        string id, HistorySyncDraft? incoming, HistorySyncDraft? existing, string text, bool kept)
    {
        HistoryInfo row = Item(id, text, incoming);

        HistorySyncDraft? result = HistoryCheckpointPlanner.DraftToKeep(row, Item(id, "C", existing));

        Assert.Equal(kept ? incoming : null, result);
    }

    [Fact]
    public void AMarkerOnANewItem_IsKeptOnlyOnTheBranchsCopy()
    {
        const string draft = "7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10";

        Assert.NotNull(HistoryCheckpointPlanner.DraftToKeep(Item(draft, "C", new HistorySyncDraft(draft, 1, OriginalId)), null));
        Assert.Null(HistoryCheckpointPlanner.DraftToKeep(Item(OriginalId, "C", new HistorySyncDraft(draft, 1)), null));
    }

    [Fact]
    public void Content_IsTheTextModeAndWhatTheModeUses()
    {
        HistoryInfo row = Item(OriginalId, "text", null);
        string hash = HistoryContentHash.Of(row);

        row.LayoutId = "other";
        row.CalcPaneWidth = 300;
        row.LanguageTag = "fr-FR";
        row.EditTextTableDocumentJson = "{}";
        Assert.Equal(hash, HistoryContentHash.Of(row));

        row.EditorMode = EtwEditorMode.Code;
        string detected = HistoryContentHash.Of(row);
        row.CodeLanguage = "";
        Assert.NotEqual(hash, detected);
        Assert.NotEqual(detected, HistoryContentHash.Of(row));

        // A spreadsheet's cells are its text. Its table adds column widths, row heights and wrapping.
        row.EditorMode = EtwEditorMode.Spreadsheet;
        string unformatted = HistoryContentHash.Of(row);
        row.EditTextTableDocumentJson = "{\"ColumnWidths\":[240]}";
        Assert.NotEqual(hash, unformatted);
        Assert.Equal(unformatted, HistoryContentHash.Of(row));
    }

    private void Open(string text)
    {
        Put(OriginalId, text, revision: "1907");
        editor = text;
        binding.Bind(Row(OriginalId)!, Hash(text));
    }

    private void Type(string text)
    {
        editor = text;
        binding.NoteLocalEdit();
    }

    private HistoryCheckpointPlan Plan() =>
        HistoryCheckpointPlanner.PlanSave(binding, Hash(editor), Row, (id, _) => deleted.Contains(id));

    /// <summary>Plans and carries out a save, the way HistoryService.SaveCheckpoint does.</summary>
    private HistoryCheckpointPlan Save()
    {
        HistoryCheckpointPlan plan = Plan();
        if (plan.Draft is HistorySyncDraft draft)
        {
            Put(plan.Id, editor, draft);
            binding.CheckpointSaved(Row(plan.Id)!, draft, ++submissions);
        }

        return plan;
    }

    private HistoryRefreshAction Refresh() => HistoryCheckpointPlanner.PlanRefresh(
        binding, Row(binding.Id), binding.ReservedCopyId is string copy ? Row(copy) : null, () => Hash(editor));

    private void HubReplaces(string text, HistorySyncCheckpoint? accepted)
    {
        HistoryInfo replaced = Row(binding.Id)!;
        Put(binding.Id, text);
        binding.ObserveReplacement(replaced, Row(binding.Id)!, accepted);
    }

    private HistoryInfo? Row(string id) => history.FirstOrDefault(item => item.ID == id);

    private void Put(string id, string text, HistorySyncDraft? draft = null, string? revision = null)
    {
        history.RemoveAll(item => item.ID == id);
        history.Add(Item(id, text, draft, revision));
    }

    private HistoryInfo Item(string id, string text, HistorySyncDraft? draft, string? revision = null) => new()
    {
        ID = id,
        TextContent = text,
        CaptureDateTime = now = now.AddMinutes(1),
        SourceMode = TextGrabMode.EditText,
        SyncDraft = draft,
        SyncRevision = revision,
    };

    private static string Hash(string text) => HistoryContentHash.Of(text, EtwEditorMode.Text, null);
}
