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
        public bool CanFetchSubmodules => IsLocal || (Remote.CanWrite && Remote.AllowNetwork);
        public bool CanRunRemoteActions => IsLocal || (Remote.CanWrite && Remote.AllowNetwork);
        public bool CanSync => IsLocal || Remote.CanSync;

        // This instance owns the same presentation state as a local repository. The
        // SSH session owns its lifetime, filesystem monitoring and all Git operations.
        internal Repository(RemoteRepository remote, bool bare = false)
        {
            Remote = remote;
            IsBare = bare;
            FullPath = GitDir = _gitCommonDir = $"ssh://{Guid.NewGuid():N}";
            _settings = new Models.RepositorySettings();
            _uiStates = new Models.RepositoryUIStates();
            _histories = new Histories(this);
            _workingCopy = new WorkingCopy(this);
            _stashesPage = new StashesPage(this);
            _selectedViewIndex = !bare && Preferences.Instance.ShowLocalChangesByDefault ? 1 : 0;
        }

        internal void UpdateRemote(Reply info, bool refreshRefs, bool refreshStashes, bool refreshModules, bool refreshWorktrees)
        {
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanSync));
            OnPropertyChanged(nameof(CanRunRemoteActions));
            OnPropertyChanged(nameof(CanFetchSubmodules));
            _workingCopy.HasRemotes = info.Remotes.Length > 0;
            UpdateTools(info);
            if (refreshModules)
            {
                Submodules = info.Submodules.ConvertAll(m => new Models.Submodule
                {
                    Path = m.Path,
                    SHA = m.Oid,
                    URL = m.Url,
                    Branch = m.Branch,
                    Status = m.Status switch
                    {
                        "uninitialized" => Models.SubmoduleStatus.NotInited,
                        "changed" => Models.SubmoduleStatus.RevisionChanged,
                        "unmerged" => Models.SubmoduleStatus.Unmerged,
                        "modified" => Models.SubmoduleStatus.Modified,
                        _ => Models.SubmoduleStatus.Normal,
                    },
                });
                VisibleSubmodules = BuildVisibleSubmodules();
            }
            if (refreshWorktrees)
                Worktrees = Worktree.BuildRemote(info.Worktrees);

            if (refreshRefs || refreshWorktrees)
            {
                var branches = new List<Models.Branch>();
                var attached = new Dictionary<string, string>();
                foreach (var tree in info.Worktrees)
                {
                    if (!string.IsNullOrEmpty(tree.Branch))
                        attached.TryAdd(tree.Branch, tree.Path);
                }
                var tags = new List<Models.Tag>();
                foreach (var reference in info.References)
                {
                    if (reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal))
                    {
                        tags.Add(new Models.Tag
                        {
                            Name = reference.Name[10..],
                            SHA = reference.Oid,
                            Creator = string.IsNullOrEmpty(reference.Creator) ? Models.User.Invalid : Models.User.FindOrAdd(reference.Creator),
                            IsAnnotated = reference.Annotated,
                            Message = reference.Subject ?? string.Empty,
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
                        WorktreePath = attached.GetValueOrDefault(reference.Name),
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

                UpdateSyncModels(info, branches);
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
                _stashesPage.Stashes = info.StashEntries.Select(stash => new Models.Stash
                {
                    Name = stash.Name,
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
            _workingCopy.SetRemoteProgress(info);
            _workingCopy.SetData(changes);
            OnPropertyChanged(nameof(InProgressContext));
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
                ConflictReason = Conflict.GetReason(change),
                Path = change.Path,
                OriginalPath = change.OriginalPath ?? string.Empty,
                Index = change.IsUnmerged ? Models.ChangeState.None : Parse(change.Index),
                WorkTree = change.IsUnmerged ? Models.ChangeState.Conflicted : Parse(change.Worktree),
            };
        }
    }
}
