using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SourceGit.Contracts;

namespace SourceGit.Core;

// The SSH server runs on Linux. Pin each component before descending. Checking
// FileInfo.LinkTarget and then opening by name would follow a racing symlink.
internal static class WorktreeFile
{
    public static async Task<byte[]> ReadAsync(string root, string path, int limit, CancellationToken ct)
    {
        await using var stream = Open(root, path);
        return await ReadAsync(stream, limit, ct);
    }

    public static async Task<byte[]> ReadAsync(FileStream stream, int limit, CancellationToken ct)
    {
        var length = stream.Length;
        if (length > limit)
            throw new RepositoryException("File exceeds the preview limit.", -32030);
        var data = new byte[(int)length];
        await stream.ReadExactlyAsync(data, ct);
        if (stream.Length != length)
            throw new RepositoryException("File changed during preview.", -32010);
        return data;
    }

    public static async Task<string> HashAsync(string root, string path, CancellationToken ct)
    {
        await using var stream = Open(root, path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    public static FileStream Open(string root, string path)
    {
        using var handle = Pin(root, path, false);
        // O_PATH doesn't open a device or wait for a FIFO. Only reopen the
        // pinned descriptor for reading once its type is known.
        var fd = handle.DangerousGetHandle().ToInt32();
        if (!RepositoryIdentity.IsRegularFile(fd))
            throw new RepositoryException("Expected a regular file in the worktree.");
        return File.OpenRead($"/proc/self/fd/{fd}");
    }

    public static SafeFileHandle OpenDirectory(string root, string path = null) => Pin(root, path, true);

    private static SafeFileHandle Pin(string root, string path, bool directory)
    {
        string[] parts = directory && string.IsNullOrEmpty(path) ? [] : (path ?? "").Split('/');
        if (!OperatingSystem.IsLinux() || parts.Any(x => x is "" or "." or ".." or ".git" || x.Contains('\0')))
            throw new RepositoryException("Invalid repository path.", -32602);

        const int atFdcwd = -100, oPath = 0x200000, oCloExec = 0x80000;
        bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        int noFollow = arm ? 0x8000 : 0x20000;
        int directoryOnly = arm ? 0x4000 : 0x10000;
        var handle = OpenComponent(atFdcwd, root, true);
        try
        {
            for (int i = 0; i < parts.Length; i++)
            {
                var child = OpenComponent(handle.DangerousGetHandle().ToInt32(), parts[i], directory || i < parts.Length - 1);
                handle.Dispose();
                handle = child;
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        SafeFileHandle OpenComponent(int parent, string name, bool folder)
        {
            var fd = OpenAt(parent, name, oPath | oCloExec | noFollow | (folder ? directoryOnly : 0));
            if (fd < 0)
                throw new RepositoryException("Cannot read path in the worktree.");
            return new SafeFileHandle(fd, true);
        }
    }

    [DllImport("libc", EntryPoint = "openat")]
    private static extern int OpenAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
}
