using SourceGit.Contracts;

namespace SourceGit.RemoteClient;

public sealed record SshServerInfo(string Runtime, Version Glibc, Version Git)
{
    public string FileName => $"sourcegit-server.{Runtime}.glibc2.31";
    public string Description => $"{Runtime}   ·   glibc {Glibc}   ·   Git {Git}";
    public bool Installed { get; internal init; }
    internal string Digest { get; init; }

    // Digest is parsed only from the desktop's trusted manifest.
    internal string Setup => $"set -eu; umask 077; d=\"$HOME/.sourcegit-server/bin/{Digest}\"; f=\"$d/sourcegit-server\"; ";
    internal string Verify => $"echo \"{Digest}  $f\" | sha256sum --check --status";

    public static SshServerInfo Parse(string output)
    {
        var lines = output.Trim().Split('\n');
        if (lines.Length != 3)
            throw new RepositoryException("Unexpected SSH output. Check the non-interactive shell startup scripts.");
        var runtime = lines[0] switch
        {
            "Linux x86_64" => "linux-x64",
            "Linux aarch64" => "linux-arm64",
            _ => throw new RepositoryException($"Unsupported system ({lines[0]}). Expected Linux x64 or ARM64.")
        };
        if (!lines[1].StartsWith("glibc ", StringComparison.Ordinal) ||
            !Version.TryParse(lines[1][6..], out var glibc) || glibc < new Version(2, 31))
            throw new RepositoryException($"Remote SSH requires glibc 2.31 or newer. Detected: {lines[1]}.");
        // Distros can append a packaging suffix to Git's version.
        var parts = lines[2].Split(' ');
        if (parts.Length < 3 || parts[0] != "git" || parts[1] != "version" ||
            !Version.TryParse(parts[2].Split('-')[0], out var git) || git < new Version(2, 25, 1))
            throw new RepositoryException($"Remote SSH requires Git 2.25.1 or newer. Detected: {lines[2]}.");
        return new(runtime, glibc, git);
    }
}

public sealed class ServerRequiredException(SshServerInfo server, bool install)
    : IOException(install ? $"Select {server.FileName} on your computer." : "Missing or invalid server. Enable server installation.")
{
    public SshServerInfo Server { get; } = server;
}
