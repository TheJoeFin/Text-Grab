using System.Text.Json;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core.Windows;

/// <summary>
/// <c>HistorySyncJournal.json</c> (sync H1): its exact shape, which the sync hub parses, its
/// pruning, and what happens to a journal that doesn't parse. Every test writes under its own
/// temporary automation-profile root.
/// </summary>
[Collection(HistoryFilesCollectionDefinition.Name)]
public sealed class HistorySyncJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tg-history-journal-{Guid.NewGuid():N}");
    private readonly IDisposable _profileScope;

    public HistorySyncJournalTests()
    {
        AutomationProfile profile = AutomationProfile.TryCreate(
            ["Text-Grab.exe"],
            name => name == AutomationProfile.ProfileEnvironmentVariable ? _root : null)
            ?? throw new InvalidOperationException("Failed to create automation profile.");
        _profileScope = AutomationProfile.OverrideCurrentForTests(profile);
    }

    /// <summary>Under an automation profile the journal sits in the profile's data folder.</summary>
    private string JournalPath => Path.Combine(_root, "data", "HistorySyncJournal.json");

    public void Dispose()
    {
        _profileScope.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void TheJournal_LivesInTheDataFolder_NotInHistory()
    {
        Assert.Equal(JournalPath, HistorySyncJournalUtilities.GetJournalPath());
    }

    [Fact]
    public void RecordDeletion_WritesTheExactShapeTheHubParses()
    {
        DateTimeOffset before = DateTimeOffset.UtcNow;

        Assert.True(HistorySyncJournalUtilities.RecordDeletion("5f0c6e2a-0b7e-4d0e-9a51-2a9c3e1f7b10", "text"));

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(JournalPath));
        JsonElement root = document.RootElement;
        Assert.Equal(["version", "clearedBefore", "deleted"], root.EnumerateObject().Select(property => property.Name));
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("clearedBefore").ValueKind);

        JsonElement entry = Assert.Single(root.GetProperty("deleted").EnumerateArray().ToList());
        Assert.Equal(["id", "at", "list"], entry.EnumerateObject().Select(property => property.Name));
        Assert.Equal("5f0c6e2a-0b7e-4d0e-9a51-2a9c3e1f7b10", entry.GetProperty("id").GetString());
        Assert.Equal("text", entry.GetProperty("list").GetString());
        string at = entry.GetProperty("at").GetString()!;
        Assert.EndsWith("+00:00", at);
        Assert.InRange(DateTimeOffset.Parse(at), before, DateTimeOffset.UtcNow);
        Assert.NotEqual(0xEF, File.ReadAllBytes(JournalPath)[0]);
    }

    [Fact]
    public void RecordDeletion_AppendsInOrder()
    {
        HistorySyncJournalUtilities.RecordDeletion("first", "text");
        HistorySyncJournalUtilities.RecordDeletion("second", "image");

        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
        Assert.Equal(["first", "second"], journal.Deleted.Select(entry => entry.Id));
        Assert.Equal(["text", "image"], journal.Deleted.Select(entry => entry.List));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(JournalPath)!, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordDeletion_RecoversTheFreshBackupBeforeWriting(bool hasStaleBackup)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistorySyncJournal previous = new(1, now.AddDays(-2),
            [new("old-text", now.AddHours(-2), "text"), new("old-image", now.AddHours(-1), "image")]);
        if (hasStaleBackup)
        {
            WriteLeftover("0123abcd.bak.tmp", JsonSerializer.Serialize(previous with { Deleted = [] }), now.AddHours(-3));
        }
        WriteLeftover("89abcdef.bak.tmp", JsonSerializer.Serialize(previous), now.AddMinutes(-5));
        WriteLeftover("89abcdef.tmp", JsonSerializer.Serialize(HistorySyncJournal.Empty), now);
        HistoryFileUtilities.DeleteStaleTempFiles();

        Assert.True(HistorySyncJournalUtilities.RecordDeletion("new-deletion", "text"));

        HistorySyncJournal published = Assert.IsType<HistorySyncJournal>(
            JsonSerializer.Deserialize<HistorySyncJournal>(File.ReadAllText(JournalPath)));
        Assert.Equal(previous.ClearedBefore, published.ClearedBefore);
        Assert.Equal(previous.Deleted, published.Deleted.Take(2));
        Assert.Equal("new-deletion", Assert.Single(published.Deleted.Skip(2)).Id);
    }

    [Fact]
    public void Load_RecoversACompleteTempWhenNoBackupIsValid()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistorySyncJournal previous = new(1, now.AddDays(-2), [new("old-text", now.AddHours(-1), "text")]);
        string temp = WriteLeftover("0123abcd.tmp", JsonSerializer.Serialize(previous), now.AddMinutes(-2));
        WriteLeftover("89abcdef.tmp", """{"version":1,"deleted":[null]}""", now.AddMinutes(-1));
        WriteLeftover("89abcdef.bak.tmp", """{"version":1,"deleted":null}""", now);

        HistorySyncJournal recovered = HistorySyncJournalUtilities.Load();

        Assert.Equal(previous.ClearedBefore, recovered.ClearedBefore);
        Assert.Equal(previous.Deleted, recovered.Deleted);
        Assert.True(File.Exists(JournalPath));
        Assert.False(File.Exists(temp));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordDeletion_LeavesTheCopiesIntactWhenRecoveryIsBlocked(bool leaseIsHeld)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistorySyncJournal previous = new(1, now.AddDays(-2), [new("old-text", now.AddHours(-1), "text")]);
        string previousContents = JsonSerializer.Serialize(previous);
        string backup = WriteLeftover("0123abcd.bak.tmp", previousContents, now.AddMinutes(-1));
        string temp = WriteLeftover("0123abcd.tmp", JsonSerializer.Serialize(HistorySyncJournal.Empty), now);

        using (IDisposable blocker = leaseIsHeld
            ? Assert.IsAssignableFrom<IDisposable>(SafeFileWriter.TryAcquireDestinationLease(JournalPath))
            : new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(HistorySyncJournalUtilities.RecordDeletion("blocked", "text"));
            Assert.False(File.Exists(JournalPath));
            Assert.Equal(previousContents, File.ReadAllText(backup));
            Assert.True(File.Exists(temp));
        }

        Assert.True(HistorySyncJournalUtilities.RecordDeletion("after-retry", "image"));
        HistorySyncJournal published = HistorySyncJournalUtilities.Load();
        Assert.Equal(previous.ClearedBefore, published.ClearedBefore);
        Assert.Equal(["old-text", "after-retry"], published.Deleted.Select(entry => entry.Id));
    }

    [Fact]
    public void RecordCleared_SetsClearedBefore_AndEmptiesTheDeletions()
    {
        HistorySyncJournalUtilities.RecordDeletion("covered", "text");
        DateTimeOffset before = DateTimeOffset.UtcNow;

        Assert.True(HistorySyncJournalUtilities.RecordCleared());

        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
        Assert.NotNull(journal.ClearedBefore);
        Assert.InRange(journal.ClearedBefore.Value, before, DateTimeOffset.UtcNow);
        Assert.Empty(journal.Deleted);
    }

    [Fact]
    public void Load_WithNoJournal_IsEmpty()
    {
        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();

        Assert.Equal(1, journal.Version);
        Assert.Null(journal.ClearedBefore);
        Assert.Empty(journal.Deleted);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public void Prune_DropsEntriesOlderThan180Days()
    {
        DateTimeOffset now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        List<HistoryDeletion> entries =
        [
            new("too-old", now.AddDays(-180).AddSeconds(-1), "text"),
            new("180-days", now.AddDays(-180), "text"),
            new("recent", now.AddDays(-1), "image"),
        ];

        HistorySyncJournal pruned = HistorySyncJournalUtilities.Prune(new HistorySyncJournal(1, null, entries), now);

        Assert.Equal(["180-days", "recent"], pruned.Deleted.Select(entry => entry.Id));
    }

    [Fact]
    public void Prune_KeepsTheNewest5000()
    {
        DateTimeOffset now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        List<HistoryDeletion> entries =
        [
            .. Enumerable.Range(0, HistorySyncJournalUtilities.MaxEntries + 3)
                .Select(i => new HistoryDeletion($"entry-{i}", now.AddMinutes(-i), "image")),
        ];

        HistorySyncJournal pruned = HistorySyncJournalUtilities.Prune(new HistorySyncJournal(1, null, entries), now);

        Assert.Equal(HistorySyncJournalUtilities.MaxEntries, pruned.Deleted.Count);
        Assert.Equal($"entry-{HistorySyncJournalUtilities.MaxEntries - 1}", pruned.Deleted[0].Id);
        Assert.Equal("entry-0", pruned.Deleted[^1].Id);
    }

    [Fact]
    public void EveryWrite_PrunesEntriesOlderThan180Days()
    {
        WriteJournal("""
            { "version": 1, "clearedBefore": null, "deleted": [
              { "id": "ancient", "at": "2020-01-01T00:00:00+00:00", "list": "text" }
            ] }
            """);

        HistorySyncJournalUtilities.RecordDeletion("today", "text");

        Assert.Equal(["today"], HistorySyncJournalUtilities.Load().Deleted.Select(entry => entry.Id));
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("{ \"version\": 1, \"deleted\": [ ")]
    [InlineData("")]
    public void AJournalThatDoesNotParse_IsSetAside_AndANewOneStarted(string corrupt)
    {
        WriteJournal(corrupt);

        Assert.True(HistorySyncJournalUtilities.RecordDeletion("after-corruption", "image"));

        string setAside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(JournalPath)!, "HistorySyncJournal.corrupt-*.json"));
        Assert.Matches(@"HistorySyncJournal\.corrupt-\d{14}\.json$", setAside);
        Assert.Equal(corrupt, File.ReadAllText(setAside));
        Assert.Equal("after-corruption", Assert.Single(HistorySyncJournalUtilities.Load().Deleted).Id);
    }

    [Fact]
    public async Task TwoThreadsRecordingAtOnce_LoseNothing()
    {
        const int PerThread = 40;
        using Barrier start = new(2);

        void Record(string prefix)
        {
            start.SignalAndWait();
            for (int i = 0; i < PerThread; i++)
                Assert.True(HistorySyncJournalUtilities.RecordDeletion($"{prefix}-{i}", "text"));
        }

        Task first = Task.Run(() => Record("a"), TestContext.Current.CancellationToken);
        Task second = Task.Run(() => Record("b"), TestContext.Current.CancellationToken);
        await Task.WhenAll(first, second);

        HistorySyncJournal journal = HistorySyncJournalUtilities.Load();
        Assert.Equal(2 * PerThread, journal.Deleted.Select(entry => entry.Id).Distinct().Count());
    }

    [Fact]
    public void GetHistoryPathHash_MatchesTheHubsTestVector()
    {
        Assert.Equal(
            "1AF553A680740D29B08FC3F141B08DE98CD839E1826888840D8DFCDC350DF691",
            HistoryFileUtilities.GetHistoryPathHash(@"C:\Users\Test\AppData\Local\Packages\Example\LocalState\history"));
    }

    private void WriteJournal(string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        File.WriteAllText(JournalPath, contents);
    }

    private string WriteLeftover(string suffix, string contents, DateTimeOffset modified)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        string path = $"{JournalPath}.{suffix}";
        File.WriteAllText(path, contents);
        File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
        return path;
    }
}
