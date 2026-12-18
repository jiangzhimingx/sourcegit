using System.Collections.Concurrent;
using System.Diagnostics;
using SourceGit.Contracts;
using SourceGit.Protocol;

namespace SourceGit.RemoteClient;

public sealed class RemoteSession : IRepositorySession
{
    private readonly Process _process;
    private readonly Wire _wire;
    private readonly SshDiagnostics _diagnostics;
    private readonly Task _reader;
    private readonly SemaphoreSlim _requestGate = new(1);
    private readonly Dictionary<string, string> _repoNumbers = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Frame>> _pending = new();
    private readonly CancellationTokenSource _closed = new();
    private volatile string _disconnectReason;
    private int _disposed;
    private int _serial;

    public event Action Changed;
    public event Action<string> RepositoryChanged;
    public event Action<string> Disconnected;

    private RemoteSession(Process process, SshDiagnostics diagnostics)
    {
        _diagnostics = diagnostics;
        _process = process;
        _wire = new(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        _reader = ReadAsync();
    }

    public static async Task<RemoteSession> ConnectAsync(SshOptions options, CancellationToken ct)
    {
        var process = await options.Diagnostics.TraceAsync("ssh.start", () => options.ConnectAsync(ct)).ConfigureAwait(false);
        var connection = new RemoteSession(process, options.Diagnostics);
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
        // The server handles one request at a time. A refresh from a second tab
        // must not time out and kill SSH while the first tab is pushing.
        await _requestGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await ExchangeAsync(method, query, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task<Reply> ExchangeAsync(string method, Query query, CancellationToken cancellation)
    {
        var id = Interlocked.Increment(ref _serial).ToString(System.Globalization.CultureInfo.InvariantCulture);
        // A transport failure completes the pending reply with the server's diagnostic.
        // Linking the reader's shutdown token here could cancel WaitAsync before that reply runs.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(method switch
        {
            "session.hello" => TimeSpan.FromSeconds(20),
            "working.apply" or "server.create" => TimeSpan.FromMinutes(11),
            _ => TimeSpan.FromMinutes(3)
        });
        var response = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = $"#{id} {SshDiagnostics.Operation(method)}";
        var started = Stopwatch.GetTimestamp();
        var label = query.RepoId != null && _repoNumbers.TryGetValue(query.RepoId, out var number) ? $" repo=#{number}" : "";
        _diagnostics.Record($"{step} start{label}");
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
            var frame = await response.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (frame.Error != null)
                throw new RepositoryException(frame.Error.Message, frame.Error.Code);
            if (frame.Result == null)
                throw new InvalidDataException("Missing RPC reply.");
            if (method == "repo.open" && frame.Result.RepoId != null)
            {
                _repoNumbers[frame.Result.RepoId] = id;
                label = $" repo=#{id} write={query.Write} network={query.Network}";
            }
            else if (method == "repo.close" && query.RepoId != null)
            {
                _repoNumbers.Remove(query.RepoId);
            }
            _diagnostics.Record($"{step} ok {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms " +
                $"bytes={frame.PayloadBytes} parts={frame.PartCount}{label}" + SshDiagnostics.Counts(frame.Result));
            return frame.Result;
        }
        catch (OperationCanceledException e)
        {
            _diagnostics.Record($"{step} {(cancellation.IsCancellationRequested ? "canceled" : "timeout")}");
            SshOptions.Kill(_process);
            if (!cancellation.IsCancellationRequested)
                throw new TimeoutException($"Remote SSH timed out during {method}.", e);
            throw;
        }
        catch (Exception e)
        {
            _diagnostics.Record($"{step} failed {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms{label}");
            _diagnostics.Failure(e);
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
            while (await _wire.ReceiveReplyAsync(_closed.Token).ConfigureAwait(false) is { } frame)
            {
                if (frame.Id == null && frame.Method == "repo.changed")
                {
                    RepositoryChanged?.Invoke(frame.Params?.RepoId);
                    Changed?.Invoke();
                    continue;
                }
                if (frame.Id == null || !_pending.TryRemove(frame.Id, out var response))
                    throw new InvalidDataException("Unexpected response from SSH server.");
                response.TrySetResult(frame);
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
            {
                _diagnostics.Record($"ssh.disconnected {SshDiagnostics.Category(message)}");
                Disconnected?.Invoke(message);
            }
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
