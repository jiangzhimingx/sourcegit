using SourceGit.Contracts;
using SourceGit.Core;
using SourceGit.RemoteClient;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var ct = timeout.Token;
var path = args[0];
var opts = new SshOptions(args[1], Install: true, ServerDirectory: args.Length > 2 ? args[2] : null);

async Task<string> CheckAsync(IRepositorySession session)
{
    await using var owner = session;
    var info = await session.CallAsync("repo.open", new() { Path = path }, ct);
    var commits = await session.CallAsync("history.page", new() { RepoId = info.RepoId }, ct);
    var query = new Query { RepoId = info.RepoId, Left = commits.Commits[^1].Oid, Right = commits.Commits[0].Oid };
    var comparison = await session.CallAsync("history.compare", query, ct);
    var diff = await session.CallAsync("diff.open", query with { Path = comparison.Changes.Single().Path }, ct);
    if (!diff.Text.Contains("+new"))
        throw new Exception("Incomplete patch.");
    var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Changed += () => changed.TrySetResult();
    await File.AppendAllTextAsync(Path.Combine(path, "file"), "updated\n", ct);
    await changed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    return diff.Text;
}

var local = await CheckAsync(new RepositorySession());
async Task ExpectStartupErrorAsync(SshOptions options, string reason)
{
    try
    {
        await using var unexpected = await RemoteSession.ConnectAsync(options, ct);
        throw new Exception("Unexpectedly started without a compatible server.");
    }
    catch (IOException e) when (e.Message.Contains(reason, StringComparison.Ordinal))
    {
        Console.WriteLine("SSH startup failure reported: " + reason);
    }
}

await ExpectStartupErrorAsync(opts with { ServerDirectory = Path.Combine(path, "..", "incompatible") }, "GLIBC_2.34");
await ExpectStartupErrorAsync(opts with { Install = false }, "Enable server installation");
var ssh = await CheckAsync(await RemoteSession.ConnectAsync(opts, ct));
var reuse = await CheckAsync(await RemoteSession.ConnectAsync(opts with { Install = false }, ct));
if (local != ssh || ssh != reuse)
    throw new Exception("Sessions disagree.");
Console.WriteLine("Local, SSH install and SSH reuse matched. File events received.");
