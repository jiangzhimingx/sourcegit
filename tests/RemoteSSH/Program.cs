using SourceGit.Contracts;
using SourceGit.Core;
using SourceGit.RemoteClient;

if (SshPassword.TryRespond(args, out var exitCode))
    return exitCode;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var ct = timeout.Token;
var path = args[0];
var opts = new SshOptions(args[1], Install: true, ServerDirectory: args.Length > 2 ? args[2] : null);
var platform = await opts.DetectAsync(ct);
var rid = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
    ? "linux-arm64" : "linux-x64";
if (platform.Runtime != rid || !platform.FileName.Contains(rid) ||
    SshServerInfo.Parse("Linux aarch64\nglibc 2.31\ngit version 2.25.1").Runtime != "linux-arm64")
    throw new Exception("Unexpected server recommendation.");
foreach (var incompatible in new[] { "Linux x86_64\nglibc 2.30\ngit version 2.25.1", "Linux x86_64\nmusl\ngit version 2.40",
    "Linux aarch64\nglibc 2.35\ngit version 2.24.0", "Linux riscv64\nglibc 2.36\ngit version 2.40" })
{
    try
    {
        SshServerInfo.Parse(incompatible);
        throw new Exception("Unsupported platform accepted.");
    }
    catch (RepositoryException) { }
}
Console.WriteLine("Server recommendation and compatibility checks passed.");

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

var incompatibleDir = Path.Combine(path, "..", "incompatible");
await ExpectStartupErrorAsync(opts with { ServerDirectory = incompatibleDir, ServerFile = Path.Combine(incompatibleDir, rid, "sourcegit-server") }, "GLIBC_2.34");
await ExpectStartupErrorAsync(opts with { Install = false }, "Enable server installation");
await ExpectStartupErrorAsync(opts, "Select");
await ExpectStartupErrorAsync(opts with { ServerFile = Path.Combine(incompatibleDir, rid, "sourcegit-server") }, "SHA-256");
opts = opts with { ServerFile = Path.Combine(path, "..", "servers", rid, "sourcegit-server") };
var ssh = await CheckAsync(await RemoteSession.ConnectAsync(opts, ct));
if (!(await opts.DetectAsync(ct)).Installed)
    throw new Exception("Detection missed an already verified server.");
var reuse = await CheckAsync(await RemoteSession.ConnectAsync(opts with { Install = false, ServerFile = null }, ct));
if (local != ssh || ssh != reuse)
    throw new Exception("Sessions disagree.");
Console.WriteLine("Local, SSH install and SSH reuse matched. File events received.");
return 0;
