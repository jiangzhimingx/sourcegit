using SourceGit.Contracts;
using SourceGit.Core;

namespace SourceGit.Server;

// One authenticated SSH process can serve several independent repository tabs.
// The stdio request loop serializes access to the map. Watchers only emit IDs.
internal sealed class ServerSession : IAsyncDisposable
{
    private readonly RepositoryCreation _creation = new();
    private readonly Dictionary<string, RepositorySession> _repositories = new();

    public event Action<string> Changed;

    public async Task<Reply> CallAsync(string method, Query query, CancellationToken ct)
    {
        if (method is "server.list" or "server.complete")
            return ListFolders(query, method == "server.complete", ct);
        if (method == "server.plan")
            return _creation.Review(query.Path == null ? query : query with { Path = ExpandHome(query.Path) });
        if (method == "server.create")
            return await _creation.CreateAsync(query, ct);
        if (method == "repo.open")
        {
            if (query.Path != null)
                query = query with { Path = ExpandHome(query.Path) };
            var session = new RepositorySession();
            try
            {
                var snapshot = await session.CallAsync(method, query, ct);
                var id = snapshot.RepoId;
                session.Changed += () => Changed?.Invoke(id);
                _repositories.Add(id, session);
                return snapshot;
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }

        if (query.RepoId == null || !_repositories.TryGetValue(query.RepoId, out var repo))
            throw new RepositoryException("Invalid repository session.", -32001);
        if (method == "repo.close")
        {
            await CloseAsync(query.RepoId);
            return new();
        }
        return await repo.CallAsync(method, query, ct);
    }

    public async ValueTask CloseAsync(string id)
    {
        if (_repositories.Remove(id, out var repo))
            await repo.DisposeAsync();
    }

    private static string ExpandHome(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/') + path[1..];
        return path;
    }

    private static Reply ListFolders(Query query, bool complete, CancellationToken ct)
    {
        int pageSize = complete ? 50 : 200;
        var path = ExpandHome(query.Path ?? "~");
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0') || query.Offset < 0)
            throw new RepositoryException("Enter an absolute directory path.", -32602);

        static bool IsRepository(string directory)
        {
            var marker = Path.Combine(directory, ".git");
            return Directory.Exists(marker) || File.Exists(marker) ||
                (File.Exists(Path.Combine(directory, "HEAD")) && Directory.Exists(Path.Combine(directory, "objects"))
                    && Directory.Exists(Path.Combine(directory, "refs")));
        }

        try
        {
            var prefix = complete ? Path.GetFileName(path) : "";
            if (prefix.Length > 0)
                path = path[..^prefix.Length];
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var names = new List<string>();
            foreach (var child in Directory.EnumerateDirectories(root))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(child);
                if (name != ".git" && name.StartsWith(prefix, StringComparison.Ordinal))
                    names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            string completion = null;
            if (complete && names.Count > 0)
            {
                // In ordinal order the first and last matches determine the common
                // prefix across every page, including names outside the suggestion list.
                var first = names[0];
                var last = names[^1];
                int length = 0;
                while (length < first.Length && length < last.Length && first[length] == last[length])
                    length++;
                if (length > 0 && char.IsHighSurrogate(first[length - 1]))
                    length--;
                completion = root.TrimEnd('/') + "/" + first[..length] + (names.Count == 1 ? "/" : "");
            }
            var folders = new List<RemoteFolder>();
            foreach (var name in names.Skip(query.Offset).Take(pageSize))
            {
                ct.ThrowIfCancellationRequested();
                folders.Add(new(name, IsRepository(Path.Combine(root, name))));
            }
            return new()
            {
                Root = root,
                Text = completion,
                Parent = Path.GetDirectoryName(root),
                IsRepository = IsRepository(root),
                Folders = folders,
                More = names.Count - query.Offset > folders.Count,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RepositoryException("Cannot list this directory. Check the remote path and permissions.", -32011);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var repo in _repositories.Values)
            await repo.DisposeAsync();
        _repositories.Clear();
    }
}
