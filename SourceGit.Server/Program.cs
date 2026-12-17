using SourceGit.Contracts;
using SourceGit.Core;
using SourceGit.Protocol;

if (args.Length != 0 && args is not ["--stdio"])
    return 2;

var wire = new Wire(Console.OpenStandardInput(), Console.OpenStandardOutput());
await using var repository = new RepositorySession();
using var stop = new CancellationTokenSource();
repository.Changed += Notify;
var ready = false;
try
{
    while (await wire.ReceiveAsync(stop.Token) is { } request)
    {
        if (string.IsNullOrEmpty(request.Id) || request.Params == null || request.Method == null ||
            request.Result != null || request.Error != null)
            return 2;
        try
        {
            Reply result;
            if (!ready)
            {
                if (request.Method != "session.hello" || request.Params.Version != Wire.Version)
                    throw new RepositoryException("Incompatible protocol. Update the SourceGit server.", -32000);
                ready = true;
                result = new() { Version = Wire.Version };
            }
            else
            {
                result = await repository.CallAsync(request.Method, request.Params, stop.Token);
            }
            await wire.SendAsync(new() { Id = request.Id, Result = result }, stop.Token);
        }
        catch (Exception ex)
        {
            var fault = ex switch
            {
                RepositoryException e => new Fault(e.Code, e.Message),
                OperationCanceledException => new Fault(-32800, "Git operation timed out. Check repository state."),
                _ => new Fault(-32603, "Unable to access the repository. Check server permissions and Git installation.")
            };
            await wire.SendAsync(new() { Id = request.Id, Error = fault }, stop.Token);
        }
    }
    return 0;
}
catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
{
    return 1;
}
finally
{
    repository.Changed -= Notify;
}

async void Notify()
{
    try { await wire.SendAsync(new() { Method = "repo.changed" }, stop.Token); }
    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
    {
        if (!stop.IsCancellationRequested)
            stop.Cancel();
    }
}
