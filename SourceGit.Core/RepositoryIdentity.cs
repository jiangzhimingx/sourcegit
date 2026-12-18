using System.Runtime.InteropServices;
using SourceGit.Contracts;

namespace SourceGit.Core;

// A path can start referring to a different worktree during a long-lived connection.
internal sealed class RepositoryIdentity(string root, string gitDir, string common)
{
    private readonly (string Path, Identity Value)[] _paths = new[] { root, root == gitDir ? root : Path.Combine(root, ".git"), gitDir, common }
        .Distinct().Select(path => (path, Read(path))).ToArray();

    public void Verify()
    {
        foreach (var item in _paths)
        {
            if (Read(item.Path) != item.Value)
                throw Replaced();
        }
    }

    private static RepositoryException Replaced() => new("Repository moved or replaced. Disconnect and reopen it.", -32001);

    private readonly record struct Identity(ulong Device, ulong Inode, long Modified);

    private static Identity Read(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            if (!Path.Exists(path))
                throw Replaced();
            return new(0, 0, File.GetCreationTimeUtc(path).Ticks);
        }
        const int atFdcwd = -100;
        const uint statxBasicStats = 0x7ff;
        if (Statx(atFdcwd, path, 0, statxBasicStats, out var stat) != 0)
            throw Replaced();
        // Only gitfiles can be edited in place. Directory mtimes change during normal Git operations.
        var modified = (stat.Mode & 0xf000) == 0x8000 ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        return new(stat.Device, stat.Inode, modified);
    }

    internal static bool IsRegularFile(int descriptor)
    {
        const int atEmptyPath = 0x1000;
        const uint statxType = 1;
        return Statx(descriptor, "", atEmptyPath, statxType, out var stat) == 0 && (stat.Mode & 0xf000) == 0x8000;
    }

    // Linux statx has a stable layout on x86_64 and aarch64, unlike struct stat.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public ulong Device;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out StatxResult result);
}
