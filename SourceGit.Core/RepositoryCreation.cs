using SourceGit.Contracts;

namespace SourceGit.Core;

// Creation predates a repository session. A ticket is scoped to this SSH
// process, the selected directory and one unused destination.
public sealed class RepositoryCreation
{
    private sealed record Proposal(RepositoryIdentity Identity, string Directory, string Destination,
        string[] Arguments, DateTime Expiry);
    private readonly Dictionary<string, Proposal> _plans = [];

    public Reply Review(Query q)
    {
        if (!q.Write || q.Action is not ("init" or "clone") || q.Path == null ||
            !Path.IsPathFullyQualified(q.Path) || q.Path.Any(char.IsControl) || !Directory.Exists(q.Path))
            throw new RepositoryException("Select an existing server directory and allow writes.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(q.Path));
        string destination = root;
        var args = new List<string>();
        if (q.Action == "init")
        {
            args.Add("init");
            if (q.Bare)
                args.Add("--bare");
            if (q.Bare && Directory.EnumerateFileSystemEntries(root).Any())
                throw new RepositoryException("Choose an empty folder for a bare repository.");
        }
        else
        {
            if (!q.Network || !RemoteInfo.IsSupportedUrl(q.Url) ||
                string.IsNullOrWhiteSpace(q.Target) || q.Target.Length > 255 ||
                q.Target.Any(char.IsControl) || q.Target.Contains('/') || q.Target.StartsWith('-') ||
                q.Target is "." or ".." or ".git" || (q.Bare && q.Recursive))
                throw new RepositoryException("Check the clone URL, folder name and network permission.");
            destination = Path.Combine(root, q.Target);
            // Restrict protocol helpers even after url.insteadOf rewriting.
            args.AddRange(["-c", "protocol.allow=never", "-c", "protocol.file.allow=user", "-c", "protocol.https.allow=always",
                "-c", "protocol.http.allow=always", "-c", "protocol.ssh.allow=always", "-c", "protocol.git.allow=always",
                "clone", "--no-local"]);
            if (q.Bare)
                args.Add("--bare");
            if (q.Recursive)
                args.Add("--recurse-submodules");
            args.AddRange(["--", q.Url, q.Target]);
        }
        var plan = new Proposal(new RepositoryIdentity(root, root, root), root, destination,
            [..args], DateTime.UtcNow.AddMinutes(2));
        Verify(plan);
        foreach (var expired in _plans.Where(p => p.Value.Expiry < DateTime.UtcNow).ToList())
            _plans.Remove(expired.Key);
        if (_plans.Count >= 32)
            throw new RepositoryException("Too many pending requests.");
        var ticket = Guid.NewGuid().ToString("N");
        _plans.Add(ticket, plan);
        var flags = (q.Bare ? " --bare" : "") + (q.Recursive ? " --recurse-submodules" : "");
        return new() { Ticket = ticket, Text = $"git {q.Action}{flags}\n{q.Url}\n{destination}" };
    }

    private static void Verify(Proposal plan)
    {
        plan.Identity.Verify();
        var root = plan.Directory;
        if (plan.Directory == plan.Destination)
        {
            if (Path.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, "HEAD")) ||
                (plan.Arguments.Contains("--bare") && Directory.EnumerateFileSystemEntries(root).Any()) ||
                new FileInfo(Path.Combine(root, ".git")).LinkTarget != null)
                throw new RepositoryException("The selected folder already contains Git metadata or has changed.");
        }
        else if (Path.Exists(plan.Destination) || new FileInfo(plan.Destination).LinkTarget != null)
        {
            throw new RepositoryException("The destination already exists.");
        }
    }

    public async Task<Reply> CreateAsync(Query q, CancellationToken ct)
    {
        if (q.Ticket == null || !_plans.Remove(q.Ticket, out var plan) || plan.Expiry < DateTime.UtcNow)
            throw new RepositoryException("Creation request expired. Review it again.");
        Verify(plan);
        var git = new Git(plan.Directory) { Identity = plan.Identity };
        await git.RunAsync(plan.Arguments, ct, write: true);
        return new() { Root = plan.Destination };
    }
}
