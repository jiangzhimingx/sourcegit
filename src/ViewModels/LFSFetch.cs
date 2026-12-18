using System.Collections.Generic;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    public class LFSFetch : Popup
    {
        public List<Models.Remote> Remotes => _repo.Remotes;

        public Models.Remote SelectedRemote
        {
            get;
            set;
        }

        public LFSFetch(Repository repo)
        {
            _repo = repo;
            SelectedRemote = _repo.Remotes[0];
        }

        public override async Task<bool> Sure()
        {
            if (_repo.Remote is { } remote)
                return remote.Workspace == _repo && await remote.WriteAsync(new() { Action = "lfs-fetch", Target = SelectedRemote.Name });

            using var lockWatcher = _repo.LockWatcher();
            ProgressDescription = "Fetching LFS objects from remote ...";

            var log = _repo.CreateLog("LFS Fetch");
            Use(log);

            await new Commands.LFS(_repo.FullPath)
                .Use(log)
                .FetchAsync(SelectedRemote.Name);

            log.Complete();
            return true;
        }

        private readonly Repository _repo = null;
    }
}
