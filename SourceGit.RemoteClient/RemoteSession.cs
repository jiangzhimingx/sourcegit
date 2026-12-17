using System.Collections.Concurrent;
using System.Diagnostics;
using SourceGit.Contracts;
using SourceGit.Protocol;

namespace SourceGit.RemoteClient;

public sealed class RemoteSession : IRepositorySession
{
    private readonly Process _process;
    private readonly Wire _wire;
    private readonly Task _reader;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Reply>> _pending = new();
    private readonly CancellationTokenSource _closed = new();
    private volatile string _disconnectReason;
    private int _disposed;
    private int _serial;

    public event Action Changed;
    public event Action<string> Disconnected;

    private RemoteSession(Process process)
    {
        _process = process;
        _wire = new(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        _reader = ReadAsync();
    }

    public static async Task<RemoteSession> ConnectAsync(SshOptions options, CancellationToken ct)
    {
        var connection = new RemoteSession(await options.ConnectAsync(ct).ConfigureAwait(false));
        try
        {
            var hello = await connection.CallAsync("session.hello", new() { Version = Wire.Version }, ct).ConfigureAwait(false);
            if (hello.Version != Wire.Version)
                throw new RepositoryException("Incompatible server version.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<Reply> CallAsync(string method, Query query, CancellationToken cancellation = default)
    {
        var id = Interlocked.Increment(ref _serial).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // A transport failure completes the pending reply with the server's diagnostic.
        // Linking the reader's shutdown token here could cancel WaitAsync before that reply runs.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(method switch
        {
            "session.hello" => TimeSpan.FromSeconds(20),
            "working.apply" => TimeSpan.FromMinutes(11),
            _ => TimeSpan.FromMinutes(3)
        });
        var response = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (_disconnectReason is { } reason)
                throw new IOException(reason);
            try
            {
                await _wire.SendAsync(new() { Id = id, Method = method, Params = query }, timeout.Token).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                // The server may have exited before we finished writing the handshake.
                // Give the reader a chance to collect stderr instead of reporting a broken pipe.
                await Task.WhenAny(_reader, Task.Delay(TimeSpan.FromSeconds(2), timeout.Token)).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                throw new IOException(_disconnectReason ?? e.Message, e);
            }
            return await response.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            SshOptions.Kill(_process);
            if (!cancellation.IsCancellationRequested)
                throw new TimeoutException($"Remote SSH timed out during {method}.", e);
            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadAsync()
    {
        var errors = SshOptions.DrainAsync(_process.StandardError);
        string message = "SSH disconnected.";
        try
        {
            while (await _wire.ReceiveAsync(_closed.Token).ConfigureAwait(false) is { } frame)
            {
                if (frame.Id == null && frame.Method == "repo.changed")
                {
                    Changed?.Invoke();
                    continue;
                }
                if (frame.Id == null || !_pending.TryRemove(frame.Id, out var response))
                    throw new InvalidDataException("Unexpected response from SSH server.");
                if (frame.Error != null)
                    response.TrySetException(new RepositoryException(frame.Error.Message, frame.Error.Code));
                else if (frame.Result != null)
                    response.TrySetResult(frame.Result);
                else
                    response.TrySetException(new InvalidDataException("Missing reply."));
            }
            var error = await errors.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (error.Length > 0)
                message += " " + error;
        }
        catch (Exception e)
        {
            message = e.Message;
        }
        finally
        {
            _disconnectReason = message;
            SshOptions.Kill(_process);
            foreach (var request in _pending.Values)
                request.TrySetException(new IOException(message));
            if (_disposed == 0)
                Disconnected?.Invoke(message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _closed.Cancel();
        SshOptions.Kill(_process);
        await _reader.ConfigureAwait(false);
        _process.Dispose();
        _closed.Dispose();
    }
}
