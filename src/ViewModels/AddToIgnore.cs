using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    public class AddToIgnore : Popup
    {
        public List<Models.GitIgnoreFile> StorageFiles
        {
            get;
        }

        [Required(ErrorMessage = "Ignore pattern is required!")]
        public string Pattern
        {
            get => _pattern;
            set => SetProperty(ref _pattern, value, true);
        }

        [Required(ErrorMessage = "Storage file is required!!!")]
        public Models.GitIgnoreFile SelectedStorageFile
        {
            get => _selectedStorageFile;
            set
            {
                if (SetProperty(ref _selectedStorageFile, value, true))
                    Pattern = value.Pattern;
            }
        }

        public AddToIgnore(Repository repo, string pattern)
        {
            _repo = repo;
            _pattern = pattern;

            StorageFiles = Models.GitIgnoreFile.GetSupported(repo.FullPath, repo.GitDir, pattern);
            SelectedStorageFile = StorageFiles[0];
        }

        internal AddToIgnore(Repository repo, string path, string pattern, string folder, string relativePattern)
        {
            _repo = repo;
            _remotePath = path;
            StorageFiles = [new(".gitignore", ".gitignore", pattern, false)];
            if (!string.IsNullOrEmpty(folder))
            {
                var file = folder + "/.gitignore";
                StorageFiles.Add(new(file, file, relativePattern, false));
            }
            StorageFiles.Add(new(".git/info/exclude", ".git/info/exclude", pattern, true));
            SelectedStorageFile = StorageFiles[0];
        }

        public override async Task<bool> Sure()
        {
            if (_repo.Remote is { } remote)
            {
                if (remote.Workspace != _repo)
                    return false;
                return await remote.WriteAsync(new()
                {
                    Action = "index-ignore",
                    Path = _remotePath,
                    Destination = _selectedStorageFile.FullPath,
                    Message = _pattern,
                });
            }

            using var lockWatcher = _repo.LockWatcher();
            ProgressDescription = "Adding Ignored File(s) ...";

            var file = _selectedStorageFile.FullPath;
            if (!File.Exists(file))
            {
                await File.WriteAllLinesAsync(file!, [_pattern]);
            }
            else
            {
                var org = await File.ReadAllTextAsync(file);
                if (!org.EndsWith('\n'))
                    await File.AppendAllLinesAsync(file, ["", _pattern]);
                else
                    await File.AppendAllLinesAsync(file, [_pattern]);
            }

            _repo.MarkWorkingCopyDirtyManually();
            return true;
        }

        private readonly Repository _repo;
        private readonly string _remotePath;
        private string _pattern;
        private Models.GitIgnoreFile _selectedStorageFile;
    }
}
