using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Threading;

namespace SourceGit.ViewModels
{
    public class AssumeUnchangedManager
    {
        public AvaloniaList<string> Files { get; private set; }
        public bool CanEdit => _repo.CanEdit;

        public AssumeUnchangedManager(Repository repo)
        {
            _repo = repo;
            Files = new AvaloniaList<string>();

            if (_repo.Remote is { } remote)
            {
                _ = remote.ReadAsync(async () =>
                {
                    var reply = await remote.CallAsync("index.assumed", new());
                    Files.AddRange(reply.AssumedUnchanged);
                });
                return;
            }

            Task.Run(async () =>
            {
                var collect = await new Commands.QueryAssumeUnchangedFiles(_repo.FullPath)
                    .GetResultAsync()
                    .ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => Files.AddRange(collect));
            });
        }

        public async Task RemoveAsync(string file)
        {
            if (!string.IsNullOrEmpty(file))
            {
                if (_repo.Remote is { } remote)
                {
                    if (remote.Workspace == _repo && await remote.WriteAsync(new() { Action = "index-unassume", Path = file }))
                        Files.Remove(file);
                    return;
                }

                var log = _repo.CreateLog("Remove Assume Unchanged File");

                await new Commands.AssumeUnchanged(_repo.FullPath, file, false)
                    .Use(log)
                    .ExecAsync();

                log.Complete();
                Files.Remove(file);
            }
        }

        private readonly Repository _repo;
    }
}
