using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Text_Grab.Services;

internal enum HistorySyncLineStatus
{
    Line,
    EndOfStream,
    TooLarge,
}

/// <summary>A line read by <see cref="HistorySyncLineReader"/>, without its <c>\n</c>.</summary>
internal readonly record struct HistorySyncLine(HistorySyncLineStatus Status, ReadOnlyMemory<byte> Bytes);

/// <summary>
/// Reads <c>\n</c>-terminated lines from the sync pipe, refusing any longer than the limit.
/// <c>StreamReader.ReadLineAsync</c> has no limit, so a client could make it read until memory
/// runs out.
/// </summary>
internal sealed class HistorySyncLineReader
{
    /// <summary>The longest request line, in bytes, not counting its <c>\n</c>: 64 MiB.</summary>
    internal const int MaxLineBytes = 64 * 1024 * 1024;

    private const int ReadBufferSize = 64 * 1024;
    private const int InitialLineCapacity = 4 * 1024;
    private const int KeptLineCapacity = 1024 * 1024;

    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _readBuffer = new byte[ReadBufferSize];
    private int _readStart;
    private int _readEnd;
    private byte[] _line = new byte[InitialLineCapacity];

    public HistorySyncLineReader(Stream stream, int maxLineBytes = MaxLineBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);
        _stream = stream;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>
    /// Reads the next line. Its bytes stay valid until the next call. At the end of the stream a
    /// partial line is dropped: the client went away before finishing it, so nobody waits for an
    /// answer. After <see cref="HistorySyncLineStatus.TooLarge"/> the stream is mid-line; stop
    /// reading.
    /// </summary>
    public async Task<HistorySyncLine> ReadLineAsync(CancellationToken cancellationToken)
    {
        // Don't keep a huge buffer for the rest of the connection; the last line's bytes keep the old one.
        if (_line.Length > KeptLineCapacity)
            _line = new byte[InitialLineCapacity];

        int length = 0;
        while (true)
        {
            if (_readStart == _readEnd)
            {
                int read = await _stream.ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    return new(HistorySyncLineStatus.EndOfStream, ReadOnlyMemory<byte>.Empty);

                _readStart = 0;
                _readEnd = read;
            }

            int newline = Array.IndexOf(_readBuffer, (byte)'\n', _readStart, _readEnd - _readStart);
            int chunkEnd = newline >= 0 ? newline : _readEnd;
            int chunkLength = chunkEnd - _readStart;

            if ((long)length + chunkLength > _maxLineBytes)
                return new(HistorySyncLineStatus.TooLarge, ReadOnlyMemory<byte>.Empty);

            EnsureLineCapacity(length + chunkLength);
            Buffer.BlockCopy(_readBuffer, _readStart, _line, length, chunkLength);
            length += chunkLength;
            _readStart = newline >= 0 ? newline + 1 : _readEnd;

            if (newline >= 0)
                return new(HistorySyncLineStatus.Line, _line.AsMemory(0, length));
        }
    }

    private void EnsureLineCapacity(int needed)
    {
        if (needed <= _line.Length)
            return;

        int capacity = (int)Math.Min(Math.Max((long)_line.Length * 2, needed), _maxLineBytes);
        Array.Resize(ref _line, capacity);
    }
}
