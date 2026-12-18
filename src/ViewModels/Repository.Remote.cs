using System;
using System.Collections.Generic;
using System.Linq;

using SourceGit.Contracts;

namespace SourceGit.ViewModels
{
    public partial class Repository
    {
        public RemoteRepository Remote { get; }
        public bool IsLocal => Remote == null;
        public bool CanEdit => IsLocal || Remote.CanWrite;
        public bool CanSync => IsLocal || Remote.CanSync;

        // This instance owns the same presentation state as a local repository. The
        // SSH session owns its lifetime, filesystem monitoring and all Git operations.
        internal Repository(RemoteRepository remote)
        {
            Remote = remote;
            FullPath = GitDir = _gitCommonDir = $"ssh://{Guid.NewGuid():N}";
            _settings = new Models.RepositorySettings();
            _uiStates = new Models.RepositoryUIStates();
            _histories = new Histories(this);
            _workingCopy = new WorkingCopy(this);
            _stashesPage = new StashesPage(this);
            _selectedViewIndex = Preferences.Instance.ShowLocalChangesByDefault ? 1 : 0;
        }

        internal void UpdateRemote(Reply info, bool refreshRefs, bool refreshStashes)
        {
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanSync));
            if (refreshRefs)
            {
                var branches = new List<Models.Branch>();
                var tags = new List<Models.Tag>();
                foreach (var reference in info.References)
                {
                    if (reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal))
                    {
                        tags.Add(new Models.Tag
                        {
                            Name = reference.Name[10..],
                            SHA = reference.Oid,
                            Creator = Models.User.Invalid,
                            CreatorDate = reference.Time,
                        });
                        continue;
                    }

                    var local = reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal);
                    var name = reference.Name[(local ? 11 : 13)..];
                    string remote = null;
                    if (!local)
                    {
                        remote = info.Remotes.Where(x => name.StartsWith(x + "/", StringComparison.Ordinal))
                            .MaxBy(x => x.Length);
                        if (remote == null || name == remote + "/HEAD")
                            continue;
                        name = name[(remote.Length + 1)..];
                    }

                    branches.Add(new Models.Branch
                    {
                        Name = name,
                        FullName = reference.Name,
                        Head = reference.Oid,
                        CommitterDate = reference.Time,
                        IsLocal = local,
                        IsCurrent = local && name == info.Branch,
                        Upstream = reference.Upstream,
                        Remote = remote,
                    });
                }

                if (info.Branch == "(detached)")
                {
                    branches.Add(new Models.Branch
                    {
                        Name = info.Head[..10],
                        FullName = "HEAD",
                        Head = info.Head,
                        IsCurrent = true,
                        IsLocal = true,
                        IsDetachedHead = true,
                    });
                }

                Remotes = info.Remotes.Select(name => new Models.Remote { Name = name, URL = string.Empty }).ToList();
                Branches = branches;
                CurrentBranch = branches.Find(x => x.IsCurrent);
                var builder = BuildBranchTree(branches, Remotes);
                LocalBranchTrees = builder.Locals;
                RemoteBranchTrees = builder.Remotes;
                RebuildPinnedBranchTrees();
                LocalBranchesCount = branches.Count(x => x.IsLocal && !x.IsDetachedHead);
                Tags = tags;
                VisibleTags = BuildVisibleTags();
                ValidateHistoryFilters(true);
                ValidateHistoryFilters(false);
            }

            if (refreshStashes)
            {
                var selected = _stashesPage.SelectedStash?.SHA;
                _stashesPage.Stashes = info.StashEntries.Select((stash, index) => new Models.Stash
                {
                    Name = $"stash@{{{index}}}",
                    SHA = stash.Oid,
                    Parents = [.. stash.Parents.Split(' ', StringSplitOptions.RemoveEmptyEntries)],
                    Time = stash.Time,
                    Message = stash.Message,
                }).ToList();
                _stashesPage.SelectedStash = _stashesPage.VisibleStashes.Find(x => x.SHA == selected);
                StashesCount = _stashesPage.Stashes.Count;
            }

            var changes = info.Changes.Where(x => IncludeUntracked || x.Worktree != "?").Select(ToChange).ToList();
            changes.Sort((l, r) => Models.NumericSort.Compare(l.Path, r.Path));
            _workingCopy.SetData(changes);
            LocalChangesCount = changes.Count;
        }

        internal string GetDisplayPath(string path) => IsLocal
            ? Native.OS.GetAbsPath(FullPath, path)
            : $"{Remote.Root.TrimEnd('/')}/{path}";

        internal static Models.Change ToChange(Change change)
        {
            static Models.ChangeState Parse(string state) => state switch
            {
                "A" => Models.ChangeState.Added,
                "M" => Models.ChangeState.Modified,
                "T" => Models.ChangeState.TypeChanged,
                "D" => Models.ChangeState.Deleted,
                "R" => Models.ChangeState.Renamed,
                "C" => Models.ChangeState.Copied,
                "?" => Models.ChangeState.Untracked,
                _ => Models.ChangeState.None,
            };

            return new Models.Change
            {
                Path = change.Path,
                OriginalPath = change.OriginalPath ?? string.Empty,
                Index = change.IsUnmerged ? Models.ChangeState.None : Parse(change.Index),
                WorkTree = change.IsUnmerged ? Models.ChangeState.Conflicted : Parse(change.Worktree),
            };
        }
    }
}
