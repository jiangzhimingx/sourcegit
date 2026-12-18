using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    public class PruneRemote : Popup
    {
        public Models.Remote Remote
        {
            get;
        }

        public PruneRemote(Repository repo, Models.Remote remote)
        {
            _repo = repo;
            Remote = remote;
        }

        public override async Task<bool> Sure()
        {
            ProgressDescription = "Run `prune` on remote ...";
            if (!_repo.IsLocal)
                return await _repo.Remote.WriteAsync(new() { Action = "sync-prune", Target = Remote.Name });

            using var lockWatcher = _repo.LockWatcher();
            var log = _repo.CreateLog($"Prune Remote '{Remote.Name}'");
            Use(log);

            var succ = await new Commands.Remote(_repo.FullPath)
                .Use(log)
                .PruneAsync(Remote.Name, Remote.PrivateSSHKey);

            log.Complete();
            return succ;
        }

        private readonly Repository _repo = null;
    }
}
