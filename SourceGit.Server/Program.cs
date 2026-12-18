using SourceGit.Contracts;
using SourceGit.Server;
using SourceGit.Protocol;

if (args.Length != 0 && args is not ["--stdio"])
    return 2;

var wire = new Wire(Console.OpenStandardInput(), Console.OpenStandardOutput());
await using var server = new ServerSession();
using var stop = new CancellationTokenSource();
server.Changed += Notify;
var ready = false;
try
{
    while (await wire.ReceiveAsync(stop.Token) is { } request)
    {
        if (string.IsNullOrEmpty(request.Id) || request.Params == null || request.Method == null ||
            request.Result != null || request.Error != null)
            return 2;
        Reply result = null;
        try
        {
            if (!ready)
            {
                if (request.Method != "session.hello" || request.Params.Version != Wire.Version)
                    throw new RepositoryException("Incompatible protocol. Update the SourceGit server.", -32000);
                ready = true;
                result = new() { Version = Wire.Version };
            }
            else
            {
                result = await server.CallAsync(request.Method, request.Params, stop.Token);
            }
            await wire.SendAsync(new() { Id = request.Id, Result = result }, stop.Token);
        }
        catch (Exception ex)
        {
            if (request.Method == "repo.open" && result?.RepoId != null)
                await server.CloseAsync(result.RepoId);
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
    server.Changed -= Notify;
}

async void Notify(string repoId)
{
    try { await wire.SendAsync(new() { Method = "repo.changed", Params = new() { RepoId = repoId } }, stop.Token); }
    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
    {
        if (!stop.IsCancellationRequested)
            stop.Cancel();
    }
}
