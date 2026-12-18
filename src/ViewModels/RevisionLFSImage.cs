using System;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class RevisionLFSImage : ObservableObject
    {
        public Models.RevisionLFSObject LFS
        {
            get;
        }

        public Models.RevisionImageFile Image
        {
            get => _image;
            private set => SetProperty(ref _image, value);
        }

        private static Models.LFSObject ParsePointer(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 1024)
                return null;
            try
            {
                var pointer = Models.LFSObject.Parse(text);
                return pointer?.Oid.Length == 64 ? pointer : null;
            }
            catch (OverflowException) { return null; }
        }

        internal static async Task<byte[]> ResolveExportAsync(RemoteRepository remote, byte[] data)
        {
            if (data.Length > 1024 || ParsePointer(Encoding.UTF8.GetString(data)) is not { } pointer)
                return data;
            if (pointer.Size > Contracts.MediaLimits.Export)
                throw new Contracts.RepositoryException("Git LFS object exceeds the export limit.", -32030);

            var result = await remote.CallAsync("lfs.object", new() { Right = pointer.Oid, Action = "export" });
            if (result.Data?.Length != pointer.Size)
                throw new Contracts.RepositoryException("Fetch the Git LFS object on the server before exporting it.");
            return result.Data;
        }

        internal static object FromRemote(RemoteRepository remote, string path, string text)
        {
            if (ParsePointer(text) is not { } pointer)
                return null;

            var decoder = ImageSource.GetDecoder(path);
            if (decoder == Models.ImageDecoder.None || pointer.Size > Contracts.MediaLimits.Preview)
                return new Models.RevisionLFSObject { Object = pointer };

            var view = new RevisionLFSImage(pointer);
            _ = remote.ReadAsync(async () =>
            {
                var source = await LoadRemoteImageAsync(remote, pointer, decoder);
                view.Image = new Models.RevisionImageFile(path, source.Bitmap, source.Size);
            });
            return view;
        }

        internal static async Task<ImageSource> LoadRemoteImageAsync(RemoteRepository remote, Models.LFSObject pointer, Models.ImageDecoder decoder)
        {
            if (pointer?.Oid.Length != 64 || pointer.Size is <= 0 or > Contracts.MediaLimits.Preview)
                return new ImageSource(null, 0);
            var result = await remote.CallAsync("lfs.object", new() { Right = pointer.Oid });
            if (result.Data?.Length != pointer.Size)
                return new ImageSource(null, pointer.Size);
            return await Task.Run(() => ImageSource.FromRemote(result.Data, decoder));
        }

        private RevisionLFSImage(Models.LFSObject pointer)
        {
            LFS = new Models.RevisionLFSObject { Object = pointer };
        }

        public RevisionLFSImage(string repo, string file, Models.LFSObject lfs, Models.ImageDecoder decoder)
        {
            LFS = new Models.RevisionLFSObject() { Object = lfs };

            Task.Run(async () =>
            {
                var source = await ImageSource.FromLFSObjectAsync(repo, lfs, decoder).ConfigureAwait(false);
                var img = new Models.RevisionImageFile(file, source.Bitmap, source.Size);
                Dispatcher.UIThread.Post(() => Image = img);
            });
        }

        private Models.RevisionImageFile _image = null;
    }
}
