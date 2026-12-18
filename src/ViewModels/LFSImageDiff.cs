using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class LFSImageDiff : ObservableObject
    {
        public Models.LFSDiff LFS
        {
            get;
        }

        public Models.ImageDiff Image
        {
            get => _image;
            private set => SetProperty(ref _image, value);
        }

        internal static object FromRemote(RemoteRepository remote, string path, Models.LFSDiff diff)
        {
            var decoder = ImageSource.GetDecoder(path);
            if (decoder == Models.ImageDecoder.None)
                return diff;

            var view = new LFSImageDiff(diff);
            var workspace = remote.Workspace;
            _ = remote.ReadAsync(async () =>
            {
                var oldImage = await RevisionLFSImage.LoadRemoteImageAsync(remote, diff.Old, decoder);
                if (remote.Workspace != workspace)
                    return;
                var newImage = await RevisionLFSImage.LoadRemoteImageAsync(remote, diff.New, decoder);
                view.Image = new Models.ImageDiff
                {
                    Old = oldImage.Bitmap,
                    OldFileSize = oldImage.Size,
                    New = newImage.Bitmap,
                    NewFileSize = newImage.Size,
                };
            });
            return view;
        }

        private LFSImageDiff(Models.LFSDiff diff)
        {
            LFS = diff;
        }

        public LFSImageDiff(string repo, Models.LFSDiff lfs, Models.ImageDecoder decoder)
        {
            LFS = lfs;

            Task.Run(async () =>
            {
                var oldImage = await ImageSource.FromLFSObjectAsync(repo, lfs.Old, decoder).ConfigureAwait(false);
                var newImage = await ImageSource.FromLFSObjectAsync(repo, lfs.New, decoder).ConfigureAwait(false);

                var img = new Models.ImageDiff()
                {
                    Old = oldImage.Bitmap,
                    OldFileSize = oldImage.Size,
                    New = newImage.Bitmap,
                    NewFileSize = newImage.Size
                };

                Dispatcher.UIThread.Post(() => Image = img);
            });
        }

        private Models.ImageDiff _image;
    }
}
