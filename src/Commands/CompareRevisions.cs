using System.Collections.Generic;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public class CompareRevisions : Command
    {
        public CompareRevisions(string repo, string start, string end, string path = null)
        {
            WorkingDirectory = repo;
            Context = repo;
            var based = string.IsNullOrEmpty(start) ? "-R" : start;
            Args = $"diff --name-status -z {based} {end} --";
            if (!string.IsNullOrEmpty(path))
                Args += $" {path.Quoted()}";
        }

        public async Task<List<Models.Change>> ReadAsync()
        {
            var changes = new List<Models.Change>();
            var result = await ReadToEndAsync().ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                if (RaiseError && !CancellationToken.IsCancellationRequested)
                    RaiseException(result.StdErr);
                return changes;
            }

            foreach (var entry in Core.GitChanges.Compare(result.StdOut))
            {
                var state = entry.Index switch
                {
                    "M" => Models.ChangeState.Modified,
                    "A" => Models.ChangeState.Added,
                    "D" => Models.ChangeState.Deleted,
                    "T" => Models.ChangeState.TypeChanged,
                    "R" => Models.ChangeState.Renamed,
                    "C" => Models.ChangeState.Copied,
                    _ => Models.ChangeState.None,
                };
                if (state != Models.ChangeState.None)
                    changes.Add(new Models.Change { Index = state, Path = entry.Path, OriginalPath = entry.OriginalPath ?? "" });
            }

            changes.Sort((l, r) => Models.NumericSort.Compare(l.Path, r.Path));
            return changes;
        }
    }
}
