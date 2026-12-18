using System.Text;
using System.Text.Json;
using Text_Grab.Utilities;

namespace Text_Grab.Tests.Core.Windows;

/// <summary>
/// <see cref="SafeFileWriter"/> (sync H1): a file another process reads is always whole, and a
/// save never fails just because the sync hub has the file open.
/// </summary>
public sealed class SafeFileWriterTests : IDisposable
{
    /// <summary>How the sync hub opens Text Grab's files (DESIGN §6.2).</summary>
    private const FileShare HubSharing = FileShare.ReadWrite | FileShare.Delete;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"tg-safe-writer-{Guid.NewGuid():N}");

    private string Destination => Path.Combine(_folder, "HistoryTextOnly.json");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task WritesANewFile_AndCreatesTheFolder()
    {
        Assert.True(await Write(Utf8("new")));

        Assert.Equal("new", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task ReplacesAnExistingFile_AndLeavesNoTempOrBackupBehind()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Destination, "old");

        Assert.True(await Write(Utf8("new")));

        Assert.Equal("new", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task WritesTheBytesExactly_WithNoBom()
    {
        Assert.True(await Write(Encoding.UTF8.GetBytes("[]")));

        Assert.Equal("5B5D", Convert.ToHexString(File.ReadAllBytes(Destination)));
    }

    [Fact]
    public async Task AFailingWrite_LeavesTheOldFileUntouched_AndNoTempBehind()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Destination, "old");

        bool written = await SafeFileWriter.WriteAsync(_folder, "HistoryTextOnly.json", path =>
        {
            File.WriteAllText(path, "partial");
            throw new IOException("disk full");
        }, TestContext.Current.CancellationToken);

        Assert.False(written);
        Assert.Equal("old", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task ACancelledWrite_LeavesTheOldFileUntouched_AndNoTempBehind()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Destination, "old");
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SafeFileWriter.WriteAsync(_folder, "HistoryTextOnly.json", path =>
        {
            File.WriteAllText(path, "partial");
            cancelled.Token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, cancelled.Token));

        Assert.Equal("old", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void Recover_DestinationMissing_TempAndBackup_PutsTheTempInPlace()
    {
        (string temp, string backup) = LeftoverPaths();
        File.WriteAllText(temp, "new");
        File.WriteAllText(backup, "old");

        Assert.True(SafeFileWriter.Recover(Destination, temp, backup));

        Assert.Equal("new", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void Recover_DestinationMissing_OnlyTheBackup_PutsTheOldContentsBack()
    {
        (string temp, string backup) = LeftoverPaths();
        File.WriteAllText(backup, "old");

        Assert.False(SafeFileWriter.Recover(Destination, temp, backup));

        Assert.Equal("old", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void Recover_DestinationPresent_DeletesTheBackup_AndKeepsTheTemp()
    {
        (string temp, string backup) = LeftoverPaths();
        File.WriteAllText(Destination, "current");
        File.WriteAllText(temp, "new");
        File.WriteAllText(backup, "old");

        Assert.False(SafeFileWriter.Recover(Destination, temp, backup));

        Assert.Equal("current", File.ReadAllText(Destination));
        Assert.True(File.Exists(temp));
        Assert.False(File.Exists(backup));
    }

    [Fact]
    public void Recover_DestinationMissing_TempCannotMove_KeepsBothLeftovers()
    {
        (string temp, string backup) = LeftoverPaths();
        File.WriteAllText(temp, "new");
        File.WriteAllText(backup, "old");

        // A handle without delete sharing stops the temp from being renamed.
        using (new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(SafeFileWriter.Recover(Destination, temp, backup));

        Assert.False(File.Exists(Destination));
        Assert.Equal("new", File.ReadAllText(temp));
        Assert.Equal("old", File.ReadAllText(backup));
    }

    /// <summary>
    /// One task rewrites a 2 MB history file 200 times while another reads it in a loop, opening
    /// it the way the sync hub does. Every read that finds the file must find a whole one.
    /// </summary>
    [Fact]
    public async Task AReaderNeverSeesAPartialFile_Across200Rewrites()
    {
        const int Rewrites = 200;
        const int PayloadLength = 2 * 1024 * 1024;
        string payload = new('a', PayloadLength);
        Assert.True(await Write(Version(0, payload)));

        using CancellationTokenSource writerDone = new();
        int wholeReads = 0;
        int notFound = 0;
        int notOpened = 0;

        Task reader = Task.Run(() =>
        {
            while (!writerDone.IsCancellationRequested)
            {
                byte[] contents;
                try
                {
                    using FileStream stream = new(Destination, FileMode.Open, FileAccess.Read, HubSharing);
                    contents = new byte[stream.Length];
                    stream.ReadExactly(contents);
                }
                catch (FileNotFoundException)
                {
                    // Between File.Replace's two renames the name is briefly free. The hub retries.
                    notFound++;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Opening during a rename can also be refused. The hub retries that too. What
                    // must never happen is a file that opens but is not whole.
                    notOpened++;
                    continue;
                }

                using JsonDocument document = JsonDocument.Parse(contents);
                Assert.Equal(PayloadLength, document.RootElement.GetProperty("payload").GetString()!.Length);
                wholeReads++;
            }
        }, TestContext.Current.CancellationToken);

        for (int version = 1; version <= Rewrites; version++)
            Assert.True(await Write(Version(version, payload)));

        writerDone.Cancel();
        await reader;

        Assert.True(wholeReads > 0, $"The reader never read the file ({notFound} not found, {notOpened} not opened).");
        TestContext.Current.SendDiagnosticMessage($"{wholeReads} whole reads, {notFound} not found, {notOpened} not opened.");
        using JsonDocument last = JsonDocument.Parse(File.ReadAllBytes(Destination));
        Assert.Equal(Rewrites, last.RootElement.GetProperty("v").GetInt32());
        Assert.Empty(Leftovers());
    }

    /// <summary>
    /// Every one of 200 rewrites replaces a file that another handle holds open the way the sync
    /// hub does. <c>File.Move(..., overwrite: true)</c> fails here; the hub depends on this passing.
    /// </summary>
    [Fact]
    public async Task EveryRewriteSucceeds_WhileTheHubHoldsTheFileOpen()
    {
        Assert.True(await Write(Utf8("0")));

        for (int version = 1; version <= 200; version++)
        {
            using FileStream held = new(Destination, FileMode.Open, FileAccess.Read, HubSharing);
            Assert.True(await Write(Utf8(version.ToString())));

            // The held handle still reads the contents it opened.
            using StreamReader heldReader = new(held);
            Assert.Equal((version - 1).ToString(), heldReader.ReadToEnd());
        }

        Assert.Equal("200", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    /// <summary>
    /// A handle without delete sharing blocks the replace. The save gives up after its retries,
    /// and the old file stays whole with nothing left behind.
    /// </summary>
    [Fact]
    public async Task AHandleWithoutDeleteSharing_FailsTheSave_AndKeepsTheOldFile()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Destination, "old");

        using (new FileStream(Destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(await Write(Utf8("new")));

        Assert.Equal("old", File.ReadAllText(Destination));
        Assert.Empty(Leftovers());
    }

    private Task<bool> Write(byte[] contents) =>
        SafeFileWriter.WriteBytesAsync(_folder, "HistoryTextOnly.json", contents, TestContext.Current.CancellationToken);

    private (string Temp, string Backup) LeftoverPaths()
    {
        Directory.CreateDirectory(_folder);
        return ($"{Destination}.0123abcd.tmp", $"{Destination}.0123abcd.bak.tmp");
    }

    private string[] Leftovers() =>
        Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*.tmp") : [];

    private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

    private static byte[] Version(int version, string payload) =>
        Utf8($$"""{"v":{{version}},"payload":"{{payload}}"}""");
}
