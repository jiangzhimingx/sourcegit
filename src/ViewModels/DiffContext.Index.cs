namespace SourceGit.ViewModels
{
    public partial class DiffContext
    {
        private static bool CanSelectRemoteLines(Models.DiffResult result, Contracts.Query query)
            => !query.IgnoreWhitespace && query.Module == null && result?.TextDiff != null &&
                result.OldMode is 0 or 100644 or 100755 && result.NewMode is 0 or 100644 or 100755 &&
                // Embedded carriage returns would split one Git row into multiple editor lines.
                !result.TextDiff.Lines.Exists(x => x.Content.IndexOf('\r') is var cr && cr >= 0 && cr < x.Content.Length - 1);

        internal void ApplyRemoteLines(TextDiffContext preview, bool discard = false)
        {
            // Row coordinates only have meaning in the exact preview that the
            // user selected. The server also rechecks its fingerprint on apply.
            if (!CanStageRemote || Content != preview || !preview.Option.CanStageHunks ||
                preview.SelectedChunk is not { } chunk || discard && _stageRequest.Staged)
                return;

            var side = chunk.Combined ? "both" : chunk.IsOldSide ? "old" : "new";
            _remote.Write(_stageRequest with
            {
                Action = discard ? "index-discard-lines" : _stageRequest.Staged ? "index-unstage-lines" : "index-stage-lines",
                Selection = new(chunk.StartIdx, chunk.EndIdx, side),
            });
        }
    }
}
