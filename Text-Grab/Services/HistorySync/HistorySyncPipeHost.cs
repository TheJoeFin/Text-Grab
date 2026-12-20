using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Text_Grab.Services;

/// <summary>
/// Hosts the named pipe the sync hub (Text Grab Sync) uses to change history: <c>hello</c>,
/// <c>upsert</c>, <c>delete</c> and <c>flush</c>, one client at a time. Only the signed-in user can
/// open it. Every change reaches <see cref="IHistorySyncTarget"/> through <c>runOnUi</c>, so the
/// history lists are only touched on the UI thread; parsing, base64 decoding and image writes happen
/// on the pipe's own thread. See <c>docs/sync/H2-History-Sync-Pipe.md</c>.
/// </summary>
public sealed class HistorySyncPipeHost : IDisposable
{
    internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(2);

    private readonly string _pipeName;
    private readonly IHistorySyncTarget _target;
    private readonly Func<Func<HistorySyncResult>, Task<HistorySyncResult>> _runOnUi;
    private readonly Func<HistorySyncHello> _hello;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _idleTimeout;
    private readonly int _maxLineBytes;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private NamedPipeServerStream? _server;
    private Task? _acceptLoop;
    private bool _disposed;
    private volatile bool _isHosting;

    /// <param name="pipeName">From <see cref="GetPipeName"/>.</param>
    /// <param name="runOnUi">Runs a call to the target on the UI thread.</param>
    /// <param name="hello">What <c>hello</c> reports; called through <paramref name="runOnUi"/>.</param>
    public HistorySyncPipeHost(string pipeName, IHistorySyncTarget target,
        Func<Func<HistorySyncResult>, Task<HistorySyncResult>> runOnUi, Func<HistorySyncHello> hello)
        : this(pipeName, target, runOnUi, hello, DefaultRetryDelay, DefaultIdleTimeout, HistorySyncLineReader.MaxLineBytes)
    {
    }

    internal HistorySyncPipeHost(string pipeName, IHistorySyncTarget target,
        Func<Func<HistorySyncResult>, Task<HistorySyncResult>> runOnUi, Func<HistorySyncHello> hello,
        TimeSpan retryDelay, TimeSpan idleTimeout, int maxLineBytes)
    {
        _pipeName = pipeName;
        _target = target;
        _runOnUi = runOnUi;
        _hello = hello;
        _retryDelay = retryDelay;
        _idleTimeout = idleTimeout;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>True while this host holds the pipe name. Another Text Grab process may hold it instead.</summary>
    internal bool IsHosting => _isHosting;

    /// <summary>
    /// <c>TextGrab.HistorySync.{hash}</c>, where the hash identifies the history folder, so two
    /// installs or an automation profile never answer for each other. The hub computes the same name
    /// from the folder it watches.
    /// </summary>
    public static string GetPipeName(string historyPath) =>
        $"TextGrab.HistorySync.{HistoryFileUtilities.GetHistoryPathHash(historyPath)}";

    /// <summary>Starts accepting clients on a background task.</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _acceptLoop ??= Task.Run(() => AcceptClientsAsync(_stop.Token));
        }
    }

    /// <summary>Stops hosting. Returns at once, without waiting for a connected client.</summary>
    public void Dispose()
    {
        NamedPipeServerStream? server;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            server = _server;
            _server = null;
        }

        _stop.Cancel();
        // Disposing the stream ends a pending wait, read or write on it.
        server?.Dispose();
    }

    private async Task AcceptClientsAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Most likely another Text Grab process is hosting. Take over when it exits.
                Debug.WriteLine($"History sync pipe is in use; trying again in {_retryDelay}. {ex.Message}");
                try
                {
                    await Task.Delay(_retryDelay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    server.Dispose();
                    return;
                }

                _server = server;
            }

            _isHosting = true;
            try
            {
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                await ServeClientAsync(server, stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (stop.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"History sync pipe client ended with an error. {ex}");
            }
            finally
            {
                _isHosting = false;
                lock (_gate)
                {
                    if (ReferenceEquals(_server, server))
                        _server = null;
                }

                server.Dispose();
            }
        }
    }

    private async Task ServeClientAsync(Stream pipe, CancellationToken stop)
    {
        HistorySyncLineReader reader = new(pipe, _maxLineBytes);

        while (true)
        {
            HistorySyncLine line;
            using (CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                idle.CancelAfter(_idleTimeout);
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    Debug.WriteLine("History sync pipe client sent nothing for too long; closing it.");
                    return;
                }
            }

            if (line.Status == HistorySyncLineStatus.EndOfStream)
                return;

            if (line.Status == HistorySyncLineStatus.TooLarge)
            {
                await WriteLineAsync(pipe, HistorySyncProtocol.ErrorResponse(null, HistorySyncErrors.TooLarge), stop).ConfigureAwait(false);
                return;
            }

            byte[] response = await HandleAsync(line.Bytes, stop).ConfigureAwait(false);
            await WriteLineAsync(pipe, response, stop).ConfigureAwait(false);
        }
    }

    /// <summary>Handles one request line and returns the response line.</summary>
    internal async Task<byte[]> HandleAsync(ReadOnlyMemory<byte> line, CancellationToken stop)
    {
        HistorySyncRequest? request = HistorySyncProtocol.Parse(line, out string? rid, out string? error);
        if (request is null)
            return HistorySyncProtocol.ErrorResponse(rid, error ?? HistorySyncErrors.BadRequest);

        try
        {
            switch (request.Operation)
            {
                case HistorySyncOperation.Hello:
                    HistorySyncHello? hello = null;
                    await _runOnUi(() =>
                    {
                        hello = _hello();
                        return HistorySyncResult.Success();
                    }).ConfigureAwait(false);
                    return HistorySyncProtocol.HelloResponse(request.Rid, hello!);

                case HistorySyncOperation.Flush:
                    HistorySyncResult flushed = await _runOnUi(() => _target.FlushPendingWrites()
                        ? HistorySyncResult.Success()
                        : HistorySyncResult.Failure(HistorySyncErrors.Failed)).ConfigureAwait(false);
                    return HistorySyncProtocol.ResultResponse(request.Rid, request.Operation, flushed);

                case HistorySyncOperation.Delete:
                    HistorySyncResult deleted = await _runOnUi(
                        () => _target.ApplyExternalDelete(request.Id!, request.List, request.IfUnchangedSince)).ConfigureAwait(false);
                    return HistorySyncProtocol.ResultResponse(request.Rid, request.Operation, deleted);

                default:
                    HistorySyncResult upserted = await UpsertAsync(request, stop).ConfigureAwait(false);
                    return HistorySyncProtocol.ResultResponse(request.Rid, request.Operation, upserted);
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && stop.IsCancellationRequested))
        {
            // Details stay here; the response says only that it failed.
            Debug.WriteLine($"History sync {request.Operation} failed. {ex}");
            return HistorySyncProtocol.ErrorResponse(request.Rid, HistorySyncErrors.Failed);
        }
    }

    private async Task<HistorySyncResult> UpsertAsync(HistorySyncRequest request, CancellationToken stop)
    {
        HistoryInfo item = request.Item!;
        if (request.ImageBytes is null)
        {
            return await _runOnUi(
                () => _target.ApplyExternalUpsert(item, request.List, request.IfUnchangedSince, null, request.BaseCheckpoint)).ConfigureAwait(false);
        }

        // Keep the bytes as sent: GetImageFileAsync reads the format from the content. Text Grab
        // names the file; the request never does.
        string historyFolder = await FileUtilities.GetPathToHistory().ConfigureAwait(false);
        string fileName = $"{Guid.NewGuid()}.{request.ImageExtension}";
        if (!await SafeFileWriter.WriteBytesAsync(historyFolder, fileName, request.ImageBytes, stop).ConfigureAwait(false))
        {
            Debug.WriteLine($"History sync could not write the image '{fileName}'.");
            return HistorySyncResult.Failure(HistorySyncErrors.Failed);
        }

        HistorySyncResult result = HistorySyncResult.Failure(HistorySyncErrors.Failed);
        try
        {
            result = await _runOnUi(
                () => _target.ApplyExternalUpsert(item, request.List, request.IfUnchangedSince, fileName)).ConfigureAwait(false);
            return result;
        }
        finally
        {
            // Nothing refers to the image unless the upsert was applied, including when it threw or
            // was cancelled at exit. Its name isn't a .tmp, so stale-file cleanup would never find it.
            if (!result.Ok)
                TryDeleteFile(Path.Combine(historyFolder, fileName));
        }
    }

    private static async Task WriteLineAsync(Stream pipe, byte[] line, CancellationToken stop)
    {
        await pipe.WriteAsync(line, stop).ConfigureAwait(false);
        await pipe.FlushAsync(stop).ConfigureAwait(false);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"History sync could not delete the unused image '{path}'. {ex.Message}");
        }
    }
}
