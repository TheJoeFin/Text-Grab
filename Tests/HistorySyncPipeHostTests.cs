using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;
using Text_Grab.Utilities;

namespace Tests;

/// <summary>
/// The sync pipe end to end, over real named pipes with unique names (H2 step 5).
/// </summary>
[Collection("History service")]
public class HistorySyncPipeHostTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    /// <summary>
    /// hello, upsert and flush against a real HistoryService, with every call marshalled to this
    /// test's dispatcher as the app does it.
    /// </summary>
    [WpfFact]
    public async Task HelloUpsertFlush_PutsTheItemInTheHistoryFile()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-round-trip");
        using HistoryService service = new();
        Dispatcher ui = Dispatcher.CurrentDispatcher;
        string historyPath = await FileUtilities.GetPathToHistory();
        string pipeName = $"{HistorySyncPipeHost.GetPipeName(historyPath)}.{Guid.NewGuid():N}";
        using HistorySyncPipeHost host = new(pipeName, service, f => ui.InvokeAsync(f).Task,
            () => new HistorySyncHello(historyPath, HistorySyncJournalUtilities.GetJournalPath(), AppUtilities.TextGrabSettings.UseHistory, false, "test"));
        host.Start();
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);
        string id = Guid.NewGuid().ToString();

        JsonElement hello = await client.SendAsync("""{"v":1,"rid":"1","op":"hello"}""");
        JsonElement upsert = await client.SendAsync($$$"""{"v":1,"rid":"2","op":"upsert","list":"text","ifUnchangedSince":null,"item":{"ID":"{{{id}}}","CaptureDateTime":"2026-12-16T21:30:00.1234567+00:00","TextContent":"Hello from the pipe","SourceMode":"EditText","EditorMode":"Text","SyncRevision":"test-1"}}""");
        JsonElement flush = await client.SendAsync("""{"v":1,"rid":"3","op":"flush"}""");
        JsonElement again = await client.SendAsync($$$"""{"v":1,"rid":"4","op":"upsert","list":"text","ifUnchangedSince":null,"item":{"ID":"{{{id}}}","TextContent":"again","SourceMode":"EditText"}}""");

        Assert.Equal(historyPath, hello.GetProperty("result").GetProperty("historyPath").GetString());
        Assert.Equal(HistorySyncJournalUtilities.GetJournalPath(), hello.GetProperty("result").GetProperty("journalPath").GetString());
        Assert.True(hello.GetProperty("result").GetProperty("useHistory").GetBoolean());
        Assert.Equal("""{"created":true}""", upsert.GetProperty("result").GetRawText());
        Assert.True(flush.GetProperty("ok").GetBoolean());
        Assert.Equal("changed", again.GetProperty("error").GetString());
        Assert.Equal("2026-12-16T21:30:00.1234567+00:00", again.GetProperty("current").GetString());

        using JsonDocument file = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(historyPath, "HistoryTextOnly.json"), TestContext.Current.CancellationToken));
        JsonElement saved = Assert.Single(file.RootElement.EnumerateArray());
        Assert.Equal(id, saved.GetProperty("ID").GetString());
        Assert.Equal("test-1", saved.GetProperty("SyncRevision").GetString());

        JsonElement delete = await client.SendAsync($$"""{"v":1,"rid":"5","op":"delete","list":"text","id":"{{id}}","ifUnchangedSince":"2026-12-16T21:30:00.1234567+00:00"}""");
        Assert.Equal("""{"found":true}""", delete.GetProperty("result").GetRawText());
        Assert.True((await client.SendAsync("""{"v":1,"rid":"6","op":"flush"}""")).GetProperty("ok").GetBoolean());
        Assert.Equal(id, Assert.Single(HistorySyncJournalUtilities.Load().Deleted).Id);
    }

    [WpfFact]
    public async Task Flush_ReportsFailedUntilThePendingIndexCanBeWritten()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-flush-lock");
        Directory.CreateDirectory(profile.HistoryDirectory);
        string textPath = Path.Combine(profile.HistoryDirectory, "HistoryTextOnly.json");
        File.WriteAllText(textPath, "[]");
        using HistoryService service = new();
        Dispatcher ui = Dispatcher.CurrentDispatcher;
        string pipeName = $"TextGrab.HistorySync.Test.{Guid.NewGuid():N}";
        using HistorySyncPipeHost host = new(pipeName, service, f => ui.InvokeAsync(f).Task, Hello("test"));
        host.Start();
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);
        string id = Guid.NewGuid().ToString();

        using (FileStream lockedIndex = File.Open(textPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True((await client.SendAsync($$$"""{"v":1,"rid":"1","op":"upsert","list":"text","ifUnchangedSince":null,"item":{"ID":"{{{id}}}","TextContent":"pending text","SourceMode":"EditText"}}"""))
                .GetProperty("ok").GetBoolean());
            JsonElement failed = await client.SendAsync("""{"v":1,"rid":"2","op":"flush"}""");
            Assert.Equal("""{"v":1,"rid":"2","ok":false,"error":"failed"}""", failed.GetRawText());
            Assert.Equal("[]", File.ReadAllText(textPath));
        }

        Assert.True((await client.SendAsync("""{"v":1,"rid":"3","op":"flush"}""")).GetProperty("ok").GetBoolean());
        using HistoryService reopened = new();
        Assert.Equal("pending text", reopened.GetTextHistoryById(id)?.TextContent);
    }

    [Fact]
    public async Task AnImageUpsert_KeepsTheFileOnlyWhenApplied()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-image");
        FakeTarget target = new();
        using HistorySyncPipeHost host = StartHost(target, out string pipeName);
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);

        target.Next = HistorySyncResult.Failure(HistorySyncErrors.Invalid);
        JsonElement refused = await client.SendAsync(ImageUpsert("1"));
        string refusedFile = target.LastImageFileName!;
        target.Next = null;
        target.Throw = true;
        JsonElement threw = await client.SendAsync(ImageUpsert("2"));
        string threwFile = target.LastImageFileName!;
        target.Throw = false;
        target.Next = HistorySyncResult.Success(created: true);
        JsonElement applied = await client.SendAsync(ImageUpsert("3"));
        string appliedFile = target.LastImageFileName!;

        Assert.Equal("invalid", refused.GetProperty("error").GetString());
        Assert.Equal("""{"v":1,"rid":"2","ok":false,"error":"failed"}""", threw.GetRawText());
        Assert.True(applied.GetProperty("ok").GetBoolean());
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\.jpg$", appliedFile);
        Assert.False(File.Exists(Path.Combine(profile.HistoryDirectory, refusedFile)));
        Assert.False(File.Exists(Path.Combine(profile.HistoryDirectory, threwFile)));
        Assert.Equal(Jpeg, await File.ReadAllBytesAsync(Path.Combine(profile.HistoryDirectory, appliedFile), TestContext.Current.CancellationToken));
        Assert.Equal(new[] { appliedFile }, Directory.GetFiles(profile.HistoryDirectory).Select(path => Path.GetFileName(path)));
    }

    [Fact]
    public async Task BadLines_GetAnErrorAndTheConnectionStaysOpen_ButATooLargeLineClosesIt()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-errors");
        using HistorySyncPipeHost host = StartHost(new FakeTarget(), out string pipeName, maxLineBytes: 1024);
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);

        Assert.Equal("""{"v":1,"rid":null,"ok":false,"error":"badRequest"}""", (await client.SendAsync("not json")).GetRawText());
        Assert.Equal("""{"v":1,"rid":"7","ok":false,"error":"badRequest"}""", (await client.SendAsync("""{"v":1,"rid":"7","op":"rename"}""")).GetRawText());
        Assert.True((await client.SendAsync("""{"v":1,"rid":"8","op":"flush"}""")).GetProperty("ok").GetBoolean());
        Assert.Equal("""{"v":1,"rid":null,"ok":false,"error":"tooLarge"}""", (await client.SendAsync(new string('a', 1025))).GetRawText());
        Assert.Null(await client.ReadLineAsync());
    }

    [Fact]
    public async Task AcceptsANewClient_AfterADisconnect()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-reconnect");
        using HistorySyncPipeHost host = StartHost(new FakeTarget(), out string pipeName);

        await using (PipeClient first = await PipeClient.ConnectAsync(pipeName))
            Assert.True((await first.SendAsync("""{"v":1,"rid":"1","op":"hello"}""")).GetProperty("ok").GetBoolean());

        await using PipeClient second = await PipeClient.ConnectAsync(pipeName);
        Assert.True((await second.SendAsync("""{"v":1,"rid":"2","op":"hello"}""")).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task ASecondHost_WaitsForTheFirst_AndTakesOverWhenItIsDisposed()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-second-host");
        string pipeName = $"TextGrab.HistorySync.Test.{Guid.NewGuid():N}";
        HistorySyncPipeHost first = NewHost(new FakeTarget(), pipeName, "first");
        using HistorySyncPipeHost second = NewHost(new FakeTarget(), pipeName, "second");

        try
        {
            first.Start();
            Assert.True(SpinWait.SpinUntil(() => first.IsHosting, Wait));
            second.Start();
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Assert.False(second.IsHosting);

            await using (PipeClient client = await PipeClient.ConnectAsync(pipeName))
                Assert.Equal("first", (await client.SendAsync("""{"v":1,"rid":"1","op":"hello"}""")).GetProperty("result").GetProperty("appVersion").GetString());
        }
        finally
        {
            first.Dispose();
        }

        Assert.True(SpinWait.SpinUntil(() => second.IsHosting, Wait));
        await using PipeClient next = await PipeClient.ConnectAsync(pipeName);
        Assert.Equal("second", (await next.SendAsync("""{"v":1,"rid":"2","op":"hello"}""")).GetProperty("result").GetProperty("appVersion").GetString());
    }

    [Fact]
    public async Task Dispose_ReturnsAtOnce_WhileAClientIsConnected()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-dispose");
        HistorySyncPipeHost host = StartHost(new FakeTarget(), out string pipeName);
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);
        Assert.True((await client.SendAsync("""{"v":1,"rid":"1","op":"hello"}""")).GetProperty("ok").GetBoolean());

        Stopwatch stopwatch = Stopwatch.StartNew();
        host.Dispose();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Dispose took {stopwatch.Elapsed}.");
        Assert.Null(await client.ReadLineAsync());
        Assert.True(SpinWait.SpinUntil(() => !host.IsHosting, Wait));
    }

    [Fact]
    public async Task AnIdleClient_IsDisconnected()
    {
        using HistoryProfile profile = HistoryProfile.Create("pipe-idle");
        string pipeName = $"TextGrab.HistorySync.Test.{Guid.NewGuid():N}";
        using HistorySyncPipeHost host = new(pipeName, new FakeTarget(), f => Task.FromResult(f()), Hello("idle"),
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), HistorySyncLineReader.MaxLineBytes);
        host.Start();
        await using PipeClient client = await PipeClient.ConnectAsync(pipeName);

        Assert.Null(await client.ReadLineAsync());
    }

    /// <summary>The name the hub computes from the folder it watches, to the byte.</summary>
    [Fact]
    public void PipeName_MatchesTheHubsTestVector()
    {
        Assert.Equal(
            "TextGrab.HistorySync.1AF553A680740D29B08FC3F141B08DE98CD839E1826888840D8DFCDC350DF691",
            HistorySyncPipeHost.GetPipeName(@"C:\Users\Test\AppData\Local\Packages\Example\LocalState\history"));
    }

    private static string ImageUpsert(string rid) =>
        $$$"""{"v":1,"rid":"{{{rid}}}","op":"upsert","list":"image","ifUnchangedSince":null,"item":{"ID":"{{{Guid.NewGuid()}}}","TextContent":"photo","SourceMode":"GrabFrame"},"image":{"ext":"jpeg","base64":"{{{Convert.ToBase64String(Jpeg)}}}"}}""";

    private static Func<HistorySyncHello> Hello(string version) =>
        () => new HistorySyncHello(@"C:\history", @"C:\HistorySyncJournal.json", true, false, version);

    private static HistorySyncPipeHost NewHost(FakeTarget target, string pipeName, string version, int maxLineBytes = HistorySyncLineReader.MaxLineBytes) =>
        new(pipeName, target, f => Task.FromResult(f()), Hello(version),
            TimeSpan.FromMilliseconds(100), HistorySyncPipeHost.DefaultIdleTimeout, maxLineBytes);

    private static HistorySyncPipeHost StartHost(FakeTarget target, out string pipeName, int maxLineBytes = HistorySyncLineReader.MaxLineBytes)
    {
        pipeName = $"TextGrab.HistorySync.Test.{Guid.NewGuid():N}";
        HistorySyncPipeHost host = NewHost(target, pipeName, "test", maxLineBytes);
        host.Start();
        return host;
    }

    private sealed class FakeTarget : IHistorySyncTarget
    {
        public HistorySyncResult? Next { get; set; }

        public bool Throw { get; set; }

        public string? LastImageFileName { get; private set; }

        public HistorySyncResult ApplyExternalUpsert(HistoryInfo item, HistorySyncList list, DateTimeOffset? ifUnchangedSince, string? newImageFileName)
        {
            LastImageFileName = newImageFileName;
            if (Throw)
                throw new InvalidOperationException("The target failed.");

            return Next ?? HistorySyncResult.Success(created: true);
        }

        public HistorySyncResult ApplyExternalDelete(string id, HistorySyncList list, DateTimeOffset? ifUnchangedSince) =>
            HistorySyncResult.Success(found: false);

        public bool FlushPendingWrites() => true;
    }

    /// <summary>A client like the hub's: UTF-8 with no BOM, one line per request.</summary>
    private sealed class PipeClient : IAsyncDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;

        private PipeClient(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, new UTF8Encoding(false));
        }

        public static async Task<PipeClient> ConnectAsync(string pipeName)
        {
            NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync((int)Wait.TotalMilliseconds, TestContext.Current.CancellationToken);
            return new PipeClient(pipe);
        }

        public async Task<JsonElement> SendAsync(string line)
        {
            await _pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), TestContext.Current.CancellationToken);
            await _pipe.FlushAsync(TestContext.Current.CancellationToken);
            string response = await ReadLineAsync() ?? throw new EndOfStreamException("The host closed the pipe.");
            using JsonDocument document = JsonDocument.Parse(response);
            return document.RootElement.Clone();
        }

        public async Task<string?> ReadLineAsync()
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(Wait);
            try
            {
                return await _reader.ReadLineAsync(timeout.Token);
            }
            catch (IOException)
            {
                // A broken pipe: the host closed it.
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            return _pipe.DisposeAsync();
        }
    }

    /// <summary>A temporary automation profile with history on, restored when disposed.</summary>
    private sealed class HistoryProfile : IDisposable
    {
        private readonly string _root;
        private readonly IDisposable _scope;
        private readonly bool _originalUseHistory;

        private HistoryProfile(string root, AutomationProfile profile)
        {
            _root = root;
            HistoryDirectory = Directory.CreateDirectory(profile.HistoryDirectory).FullName;
            _scope = AutomationProfile.OverrideCurrentForTests(profile);
            _originalUseHistory = AppUtilities.TextGrabSettings.UseHistory;
            AppUtilities.TextGrabSettings.UseHistory = true;
        }

        public string HistoryDirectory { get; }

        public static HistoryProfile Create(string name)
        {
            string root = Path.Combine(Path.GetTempPath(), $"text-grab-sync-{name}-{Guid.NewGuid():N}");
            AutomationProfile profile = AutomationProfile.TryCreate(
                new[] { "Text-Grab.exe" },
                variable => variable == AutomationProfile.ProfileEnvironmentVariable ? root : null)
                ?? throw new InvalidOperationException("Failed to create automation profile.");
            return new HistoryProfile(root, profile);
        }

        public void Dispose()
        {
            AppUtilities.TextGrabSettings.UseHistory = _originalUseHistory;
            _scope.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
