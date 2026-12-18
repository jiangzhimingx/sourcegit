using System;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    public class CreateTag : Popup
    {
        public object BasedOn
        {
            get;
            private set;
        }

        [Required(ErrorMessage = "Tag name is required!")]
        [CustomValidation(typeof(CreateTag), nameof(ValidateTagName))]
        public string TagName
        {
            get => _tagName;
            set => SetProperty(ref _tagName, value, true);
        }

        public string Message
        {
            get;
            set;
        }

        public bool Annotated
        {
            get => _repo.UIStates.CreateAnnotatedTag;
            set
            {
                if (_repo.UIStates.CreateAnnotatedTag != value)
                {
                    _repo.UIStates.CreateAnnotatedTag = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool SignTag
        {
            get => _signTag;
            set
            {
                _signEdited = true;
                SetProperty(ref _signTag, value);
            }
        }

        public bool CanPush => _repo.CanSync;

        public bool PushToRemotes
        {
            get => CanPush && _repo.UIStates.PushToRemoteWhenCreateTag;
            set => _repo.UIStates.PushToRemoteWhenCreateTag = value;
        }

        public CreateTag(Repository repo, Models.Branch branch)
        {
            _repo = repo;
            _basedOn = branch.Head;

            BasedOn = branch;
            LoadSignPreference();
        }

        public CreateTag(Repository repo, Models.Commit commit)
        {
            _repo = repo;
            _basedOn = commit.SHA;

            BasedOn = commit;
            LoadSignPreference();
        }

        private void LoadSignPreference()
        {
            if (_repo.Remote is { } remote)
            {
                _ = remote.ReadAsync(async () =>
                {
                    var preference = await remote.CallAsync("ref.tag-sign", new());
                    if (!_signEdited)
                        SignTag = preference.Text == "true";
                });
            }
            else
                SignTag = new Commands.Config(_repo.FullPath).Get("tag.gpgsign").Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        public static ValidationResult ValidateTagName(string name, ValidationContext ctx)
        {
            if (ctx.ObjectInstance is CreateTag creator)
            {
                if (!Models.RefName.IsValidTagName(name))
                    return new ValidationResult("Bad tag name format!");

                var found = creator._repo.Tags.Find(x => x.Name == name);
                if (found != null)
                    return new ValidationResult("A tag with same name already exists!");
            }
            return ValidationResult.Success;
        }

        public override async Task<bool> Sure()
        {
            if (_repo.Remote is { } remote)
                return await remote.WriteAsync(new()
                {
                    Action = "ref-create-tag",
                    Target = TagName,
                    Right = _basedOn,
                    Message = Message,
                    UseRemote = PushToRemotes,
                    Ref = new() { Annotated = Annotated, Sign = SignTag },
                });

            using var lockWatcher = _repo.LockWatcher();
            ProgressDescription = "Create tag...";

            var remotes = PushToRemotes ? _repo.Remotes : null;
            var log = _repo.CreateLog("Create Tag");
            Use(log);

            var cmd = new Commands.Tag(_repo.FullPath, _tagName)
                .Use(log);

            bool succ;
            if (_repo.UIStates.CreateAnnotatedTag)
                succ = await cmd.AddAsync(_basedOn, Message, SignTag);
            else
                succ = await cmd.AddAsync(_basedOn);

            if (succ && remotes is { Count: > 0 })
            {
                var fullname = $"refs/tags/{_tagName}";
                foreach (var destination in remotes)
                    await new Commands.Push(_repo.FullPath, destination, fullname, false)
                        .Use(log)
                        .ExecAsync();
            }

            log.Complete();
            return succ;
        }

        private readonly Repository _repo = null;
        private bool _signEdited;
        private bool _signTag;
        private string _tagName = string.Empty;
        private readonly string _basedOn;
    }
}
