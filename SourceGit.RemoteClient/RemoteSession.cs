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
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var hello = await connection.CallAsync("session.hello", new() { Version = Wire.Version }, timeout.Token).ConfigureAwait(false);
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closed.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(method == "working.apply" ? 11 : 3));
        var response = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            await _wire.SendAsync(new() { Id = id, Method = method, Params = query }, timeout.Token).ConfigureAwait(false);
            return await response.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SshOptions.Kill(_process);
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
            SshOptions.Kill(_process);
            foreach (var request in _pending.Values)
                request.TrySetException(new IOException(message));
            _closed.Cancel();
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
