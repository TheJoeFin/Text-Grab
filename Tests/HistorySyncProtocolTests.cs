using System.IO;
using System.Text;
using System.Text.Json;
using Text_Grab;
using Text_Grab.Models;
using Text_Grab.Services;

namespace Tests;

/// <summary>The sync pipe's request parser, response writer and bounded line reader (H2 step 4).</summary>
public class HistorySyncProtocolTests
{
    private const string ItemJson = """{"ID":"0b9f4c2e-7d1a-4f3e-9c55-1e2d3f4a5b6c","CaptureDateTime":"2026-12-16T21:30:00.000+00:00","TextContent":"Hello from the pipe","SourceMode":"EditText","EditorMode":"Text","LanguageTag":"","LanguageKind":"Global","SyncRevision":"1907"}""";
    private const string ImageItemJson = """{"ID":"5d1e7f60-2a4b-4c8d-9e0f-a1b2c3d4e5f6","CaptureDateTime":"2026-12-16T21:30:00+00:00","TextContent":"photo","SourceMode":"GrabFrame","SourceContentKind":"Image","SyncRevision":"1911"}""";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];

    [Fact]
    public void Parses_EachOperation()
    {
        HistorySyncRequest hello = Parsed("""{"v":1,"rid":"1","op":"hello"}""");
        HistorySyncRequest flush = Parsed("""{"v":1,"rid":"5","op":"flush"}""");
        HistorySyncRequest upsert = Parsed($$"""{"v":1,"rid":"2","op":"upsert","list":"text","ifUnchangedSince":null,"item":{{ItemJson}}}""");
        HistorySyncRequest delete = Parsed("""{"v":1,"rid":"4","op":"delete","list":"image","id":"0B9F","ifUnchangedSince":"2026-12-16T21:41:07.5512345+00:00"}""");

        Assert.Equal(new HistorySyncRequest("1", HistorySyncOperation.Hello), hello);
        Assert.Equal(new HistorySyncRequest("5", HistorySyncOperation.Flush), flush);
        Assert.Equal(HistorySyncOperation.Upsert, upsert.Operation);
        Assert.Equal(HistorySyncList.Text, upsert.List);
        Assert.Null(upsert.IfUnchangedSince);
        Assert.Equal("Hello from the pipe", upsert.Item!.TextContent);
        Assert.Equal("1907", upsert.Item.SyncRevision);
        Assert.Null(upsert.ImageBytes);
        Assert.Equal(HistorySyncOperation.Delete, delete.Operation);
        Assert.Equal(HistorySyncList.Image, delete.List);
        Assert.Equal("0B9F", delete.Id);
        // All seven fractional digits survive, never cut to milliseconds.
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 21, 41, 7, TimeSpan.Zero).AddTicks(5512345), delete.IfUnchangedSince);
    }

    /// <summary>baseCheckpoint (sync H3) is optional, beside the item, and must name a checkpoint when given.</summary>
    [Theory]
    [InlineData("", true, null)]
    [InlineData(""","baseCheckpoint":null""", true, null)]
    [InlineData(""","baseCheckpoint":{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":3}""", true, 3L)]
    [InlineData(""","baseCheckpoint":{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":9223372036854775807,"later":1}""", true, long.MaxValue)]
    [InlineData(""","baseCheckpoint":3""", false, null)]
    [InlineData(""","baseCheckpoint":{"checkpoint":3}""", false, null)]
    [InlineData(""","baseCheckpoint":{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10"}""", false, null)]
    [InlineData(""","baseCheckpoint":{"id":"7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10","checkpoint":0}""", false, null)]
    [InlineData(""","baseCheckpoint":{"id":"someone","checkpoint":3}""", false, null)]
    public void Parses_TheBaseCheckpointOfAnUpsert(string property, bool valid, long? checkpoint)
    {
        HistorySyncRequest? request = HistorySyncProtocol.Parse(
            Utf8($$"""{"v":1,"rid":"2","op":"upsert","list":"text","ifUnchangedSince":null,"item":{{ItemJson}}{{property}}}"""),
            out _, out string? error);

        Assert.Equal(valid, request is not null);
        Assert.Equal(valid ? null : HistorySyncErrors.BadRequest, error);
        Assert.Equal(
            checkpoint is long number ? new HistorySyncCheckpoint("7a1d3c52-90be-4a2f-8f55-6f1c0f3b2a10", number) : null,
            request?.BaseCheckpoint);
    }

    [Theory]
    [InlineData("jpg", "jpg")]
    [InlineData("jpeg", "jpg")]
    [InlineData("JPG", "jpg")]
    [InlineData("png", "png")]
    public void Parses_AnImageUpsert_KeepingTheBytesAsSent(string ext, string expectedExtension)
    {
        byte[] bytes = expectedExtension == "png" ? Png : Jpeg;

        HistorySyncRequest request = Parsed(ImageUpsert(ext, Convert.ToBase64String(bytes)));

        Assert.Equal(HistorySyncList.Image, request.List);
        Assert.Equal(expectedExtension, request.ImageExtension);
        Assert.Equal(bytes, request.ImageBytes);
        Assert.Equal(TextGrabMode.GrabFrame, request.Item!.SourceMode);
    }

    [Theory]
    [InlineData("not json", null)]
    [InlineData("""[{"v":1,"rid":"a","op":"hello"}]""", null)]
    [InlineData("""{"v":1,"op":"hello"}""", null)]
    [InlineData("""{"v":1,"rid":7,"op":"hello"}""", null)]
    [InlineData("""{"v":1,"rid":"12345678901234567890123456789012345678901234567890123456789012345","op":"hello"}""", null)]
    [InlineData("""{"rid":"a","op":"hello"}""", "a")]
    [InlineData("""{"v":"1","rid":"a","op":"hello"}""", "a")]
    [InlineData("""{"v":1,"rid":"a"}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"rename"}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"delete","list":"text","ifUnchangedSince":null}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"delete","list":"pdf","id":"x","ifUnchangedSince":null}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"delete","list":"text","id":"x"}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"delete","list":"text","id":"x","ifUnchangedSince":"yesterday"}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"delete","list":"text","id":"x","ifUnchangedSince":5}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"text","ifUnchangedSince":null}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"text","ifUnchangedSince":null,"item":"text"}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"text","ifUnchangedSince":null,"item":{"ID":"x","CaptureDateTime":5}}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"text","item":{"ID":"x"}}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"image","ifUnchangedSince":null,"item":{"ID":"x"},"image":{"base64":"AA=="}}""", "a")]
    [InlineData("""{"v":1,"rid":"a","op":"upsert","list":"image","ifUnchangedSince":null,"item":{"ID":"x"},"image":"AA=="}""", "a")]
    public void BadRequests(string line, string? expectedRid)
    {
        Assert.Null(HistorySyncProtocol.Parse(Utf8(line), out string? rid, out string? error));
        Assert.Equal(HistorySyncErrors.BadRequest, error);
        Assert.Equal(expectedRid, rid);
    }

    [Theory]
    [InlineData("""{"v":2,"rid":"a","op":"hello"}""", "a")]
    [InlineData("""{"v":1.5,"rid":"a","op":"hello"}""", "a")]
    [InlineData("""{"v":2,"op":"whatever"}""", null)]
    public void UnsupportedVersion_IsAnsweredWithTheProtocolVersion(string line, string? expectedRid)
    {
        Assert.Null(HistorySyncProtocol.Parse(Utf8(line), out string? rid, out string? error));
        Assert.Equal(HistorySyncErrors.UnsupportedVersion, error);
        Assert.Equal(expectedRid, rid);
        Assert.Equal(
            expectedRid is null
                ? """{"v":1,"rid":null,"ok":false,"error":"unsupportedVersion","protocol":1}"""
                : """{"v":1,"rid":"a","ok":false,"error":"unsupportedVersion","protocol":1}""",
            ResponseText(HistorySyncProtocol.ErrorResponse(rid, error!)));
    }

    public static TheoryData<string> InvalidImageRequests() => new()
    {
        // Bad base64.
        ImageUpsert("jpg", "not base64!"),
        // A PNG labelled jpg, and a JPEG labelled png.
        ImageUpsert("jpg", Convert.ToBase64String(Png)),
        ImageUpsert("png", Convert.ToBase64String(Jpeg)),
        // Too short to hold a signature.
        ImageUpsert("jpg", Convert.ToBase64String([0xFF, 0xD8])),
        ImageUpsert("jpg", ""),
        // A format the history doesn't take.
        ImageUpsert("gif", Convert.ToBase64String(Encoding.ASCII.GetBytes("GIF89a"))),
        // An image for the text list, or for an item that already exists.
        ImageUpsert("jpg", Convert.ToBase64String(Jpeg)).Replace("\"list\":\"image\"", "\"list\":\"text\""),
        ImageUpsert("jpg", Convert.ToBase64String(Jpeg)).Replace("\"ifUnchangedSince\":null", "\"ifUnchangedSince\":\"2026-12-16T21:30:00+00:00\""),
    };

    [Theory]
    [MemberData(nameof(InvalidImageRequests))]
    public void InvalidImages(string line)
    {
        Assert.Null(HistorySyncProtocol.Parse(Utf8(line), out string? rid, out string? error));
        Assert.Equal(HistorySyncErrors.Invalid, error);
        Assert.Equal("3", rid);
    }

    [Fact]
    public void AnImageOver16MiB_IsTooLarge_AndOneAtTheLimitIsAccepted()
    {
        byte[] atLimit = new byte[HistorySyncProtocol.MaxImageBytes];
        Jpeg.CopyTo(atLimit, 0);
        byte[] overLimit = new byte[HistorySyncProtocol.MaxImageBytes + 1];
        Jpeg.CopyTo(overLimit, 0);

        Assert.NotNull(HistorySyncProtocol.Parse(Utf8(ImageUpsert("jpg", Convert.ToBase64String(atLimit))), out _, out _));
        Assert.Null(HistorySyncProtocol.Parse(Utf8(ImageUpsert("jpg", Convert.ToBase64String(overLimit))), out string? rid, out string? error));
        Assert.Equal(HistorySyncErrors.TooLarge, error);
        Assert.Equal("3", rid);
    }

    [Fact]
    public void Responses_HaveTheDocumentedShape()
    {
        HistorySyncHello hello = new(@"C:\Users\Test\history", @"C:\Users\Test\HistorySyncJournal.json", true, false, "4.17.0");

        Assert.Equal(
            """{"v":1,"rid":"1","ok":true,"result":{"protocol":1,"appVersion":"4.17.0","historyPath":"C:\\Users\\Test\\history","journalPath":"C:\\Users\\Test\\HistorySyncJournal.json","useHistory":true,"packaged":false,"etwCheckpoints":true}}""",
            ResponseText(HistorySyncProtocol.HelloResponse("1", hello)));
        Assert.Equal("""{"v":1,"rid":"2","ok":true,"result":{"created":true}}""",
            ResponseText(HistorySyncProtocol.ResultResponse("2", HistorySyncOperation.Upsert, HistorySyncResult.Success(created: true))));
        Assert.Equal("""{"v":1,"rid":"4","ok":true,"result":{"found":false}}""",
            ResponseText(HistorySyncProtocol.ResultResponse("4", HistorySyncOperation.Delete, HistorySyncResult.Success(found: false))));
        Assert.Equal("""{"v":1,"rid":"5","ok":true,"result":{}}""",
            ResponseText(HistorySyncProtocol.ResultResponse("5", HistorySyncOperation.Flush, HistorySyncResult.Success())));
        Assert.Equal("""{"v":1,"rid":null,"ok":false,"error":"badRequest"}""",
            ResponseText(HistorySyncProtocol.ErrorResponse(null, HistorySyncErrors.BadRequest)));
        Assert.Equal("""{"v":1,"rid":null,"ok":false,"error":"tooLarge"}""",
            ResponseText(HistorySyncProtocol.ErrorResponse(null, HistorySyncErrors.TooLarge)));

        foreach (string error in new[] { HistorySyncErrors.Invalid, HistorySyncErrors.HistoryOff, HistorySyncErrors.Failed })
        {
            Assert.Equal($$"""{"v":1,"rid":"9","ok":false,"error":"{{error}}"}""",
                ResponseText(HistorySyncProtocol.ResultResponse("9", HistorySyncOperation.Upsert, HistorySyncResult.Failure(error))));
        }
    }

    /// <summary>
    /// <c>current</c> is written exactly as the history file writes CaptureDateTime, so the hub can
    /// send it back as ifUnchangedSince and compare it with what it read from the file.
    /// </summary>
    [Theory]
    [InlineData("2026-12-16T21:41:07.5512345+00:00")]
    [InlineData("2026-12-16T21:30:00+00:00")]
    [InlineData("2026-12-16T21:30:00.12+01:00")]
    public void Changed_WritesCurrentInTheHistoryFileFormat(string capture)
    {
        DateTimeOffset current = DateTimeOffset.Parse(capture, System.Globalization.CultureInfo.InvariantCulture);
        string fileFormat = JsonSerializer.Serialize(new HistoryInfo { CaptureDateTime = current });

        string response = ResponseText(HistorySyncProtocol.ResultResponse("2", HistorySyncOperation.Upsert, HistorySyncResult.ChangedSince(current)));

        Assert.Contains($"\"CaptureDateTime\":\"{capture}\"", fileFormat);
        Assert.Equal($$"""{"v":1,"rid":"2","ok":false,"error":"changed","current":"{{capture}}"}""", response);
        Assert.Equal("""{"v":1,"rid":"2","ok":false,"error":"changed","current":null}""",
            ResponseText(HistorySyncProtocol.ResultResponse("2", HistorySyncOperation.Delete, HistorySyncResult.ChangedSince(null))));
    }

    [Fact]
    public async Task LineReader_SplitsLines_AcrossReads()
    {
        using MemoryStream stream = new(Utf8("{\"a\":1}\n\n{\"b\":2}\r\npartial"));
        HistorySyncLineReader reader = new(new TrickleStream(stream, chunk: 3));

        Assert.Equal("{\"a\":1}", await NextLine(reader));
        Assert.Equal("", await NextLine(reader));
        Assert.Equal("{\"b\":2}\r", await NextLine(reader));
        Assert.Equal(HistorySyncLineStatus.EndOfStream, (await reader.ReadLineAsync(TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task LineReader_RefusesALineOverTheLimit()
    {
        using MemoryStream stream = new(Utf8("12345\n123456\n"));
        HistorySyncLineReader reader = new(stream, maxLineBytes: 5);

        Assert.Equal("12345", await NextLine(reader));
        Assert.Equal(HistorySyncLineStatus.TooLarge, (await reader.ReadLineAsync(TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task LineReader_Takes64MiB_AndRefuses64MiBPlusOne()
    {
        byte[] lines = new byte[(2 * HistorySyncLineReader.MaxLineBytes) + 3];
        lines.AsSpan().Fill((byte)'a');
        lines[HistorySyncLineReader.MaxLineBytes] = (byte)'\n';
        lines[^1] = (byte)'\n';
        using MemoryStream stream = new(lines);
        HistorySyncLineReader reader = new(stream);

        HistorySyncLine atLimit = await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        HistorySyncLine overLimit = await reader.ReadLineAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HistorySyncLineStatus.Line, atLimit.Status);
        Assert.Equal(HistorySyncLineReader.MaxLineBytes, atLimit.Bytes.Length);
        Assert.Equal(HistorySyncLineStatus.TooLarge, overLimit.Status);
    }

    private static string ImageUpsert(string ext, string base64) =>
        $$$"""{"v":1,"rid":"3","op":"upsert","list":"image","ifUnchangedSince":null,"item":{{{ImageItemJson}}},"image":{"ext":"{{{ext}}}","base64":"{{{base64}}}"}}""";

    private static HistorySyncRequest Parsed(string line)
    {
        HistorySyncRequest? request = HistorySyncProtocol.Parse(Utf8(line), out string? rid, out string? error);
        Assert.Null(error);
        Assert.NotNull(request);
        Assert.Equal(request.Rid, rid);
        return request;
    }

    private static async Task<string> NextLine(HistorySyncLineReader reader)
    {
        HistorySyncLine line = await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HistorySyncLineStatus.Line, line.Status);
        return Encoding.UTF8.GetString(line.Bytes.Span);
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static string ResponseText(byte[] line)
    {
        Assert.Equal((byte)'\n', line[^1]);
        Assert.False(line.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        return Encoding.UTF8.GetString(line, 0, line.Length - 1);
    }

    /// <summary>Hands out at most <c>chunk</c> bytes per read, as a pipe may.</summary>
    private sealed class TrickleStream(Stream inner, int chunk) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, chunk));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
