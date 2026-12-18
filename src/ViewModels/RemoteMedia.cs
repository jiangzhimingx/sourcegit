using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using SourceGit.Contracts;

namespace SourceGit.ViewModels
{
    internal static class RemoteMedia
    {
        public static async Task<object> RevisionAsync(RemoteRepository remote, string path, string revision, bool staged = false)
        {
            var reply = await ReadAsync(remote, new() { Path = path, Right = revision, Staged = staged });
            if (reply.Data != null)
            {
                var text = await Task.Run(() => TryReadText(reply.Data));
                if (text != null)
                    return RevisionLFSImage.FromRemote(remote, path, text) ??
                        new Models.RevisionTextFile { FileName = path, Content = text };

                var decoder = ImageSource.GetDecoder(path);
                if (decoder != Models.ImageDecoder.None)
                {
                    var image = await Task.Run(() => ImageSource.FromRemote(reply.Data, decoder));
                    if (image.Bitmap != null)
                        return new Models.RevisionImageFile(path, image.Bitmap, reply.Size);
                }
            }

            return new Models.RevisionBinaryFile(null, path, revision, reply.Size) { RemoteBytes = reply.Data };
        }

        private static string TryReadText(byte[] data)
        {
            if (data.AsSpan().Contains((byte)0))
                return null;
            try
            {
                var start = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
                return new UTF8Encoding(false, true).GetString(data, start, data.Length - start);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        public static async Task<Reply> ReadAsync(RemoteRepository remote, Query query)
        {
            var reply = await remote.CallAsync("media.read", query);
            var limit = query.Action == "export" ? MediaLimits.Export : MediaLimits.Preview;
            if (reply.Size < 0 || reply.Data?.Length > limit ||
                (reply.Data != null && reply.Data.Length != reply.Size) ||
                (reply.Data == null && query.Action != "size" && (query.Action == "export" || reply.Size <= limit)))
                throw new RepositoryException("Invalid file response.", -32030);
            return reply;
        }

        // The destination comes exclusively from the desktop file picker.
        public static async Task SaveAsync(Repository repo, Query query, string destination)
        {
            if (repo.Remote.Workspace != repo)
                return;
            var reply = await ReadAsync(repo.Remote, query with { Action = "export" });
            var data = await RevisionLFSImage.ResolveExportAsync(repo.Remote, reply.Data);
            await File.WriteAllBytesAsync(destination, data);
        }

        public static async Task<bool> SavePatchAsync(Repository repo, IEnumerable<Models.Change> changes,
            string left, string right, string destination)
        {
            if (repo.Remote.Workspace != repo)
                return false;
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in changes)
            {
                if (!string.IsNullOrEmpty(change.OriginalPath))
                    paths.Add(change.OriginalPath);
                paths.Add(change.Path);
            }
            return await SavePatchAsync(repo, "media.patch", new() { Left = left, Right = right, Paths = [.. paths] }, destination);
        }

        public static async Task<bool> SavePatchAsync(Repository repo, string method, Query query, string destination)
        {
            if (repo.Remote.Workspace != repo)
                return false;
            var reply = await repo.Remote.CallAsync(method, query);
            if (reply.Data == null || reply.Size != reply.Data.Length || reply.Size > MediaLimits.Export)
                throw new RepositoryException("Invalid patch response.", -32030);
            await File.WriteAllBytesAsync(destination, reply.Data);
            return true;
        }
    }
}
