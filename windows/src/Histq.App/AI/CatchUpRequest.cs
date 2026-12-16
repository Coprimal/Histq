// Catch Up's sheet model: the candidate commits captured at the click (the rows above a commit, or the selected ones),
// the branches and authors that reach them with their check state, and the hidden context the send path sends. Each
// filter change rebuilds it off the UI thread (`CatchUp.Select`, the numstat of the capped commits not read yet,
// `.aiignore`, `AIPrompts.ChatCatchUpContext`), so the estimate is of the exact text sent. Ported from
// CatchUpRequest.swift at ee39bcc.
//
// Windows:
// - Changes are told by `Changed` on the UI thread (the Mac observes the model). Each build has its own
//   CancellationTokenSource besides the generation counter, so a filter change or Cancel also stops its git read. There
//   is no deinit: the session's CloseCatchUp (Cancel, Escape, Summarize, the tab hidden, closed or unmounted, the
//   window closed) cancels the build in flight.
// - The numstat, `.aiignore` and the context are read in the worktree's root with the read environment
//   (RepoTabSession.CatchUpContextAsync), the Mac's in the tab's folder; while git or the repo's folders are not
//   resolved the build fails with "The repository can't be read; nothing was sent.".
// - Each build reads the estimate's overhead, the warning level (aiCatchUpWarnTokens) and "Let the chat read the
//   repository" on a worker (RepoTabSession.CatchUpSettings); the Mac reads UserDefaults on the main actor. The
//   overhead counts the text-tool section only while a tool is offered: the Windows chat sends none without one.
// - The stats read so far go to the worker as they are; it hands back a merged copy, which replaces them on the UI
//   thread only while its build is still the latest.
using System.Collections.Frozen;
using Histq.App.AI.Chat;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.Core;

namespace Histq.App.AI;

/// <summary>
/// One Catch Up sheet's state. Made with what was captured at the click; <see cref="Start"/> starts the first build, a
/// filter change cancels the build in flight and starts a new one, and only the latest build's result is applied (its
/// generation). The session calls <see cref="Cancel"/> when the sheet closes. UI thread, but for its builds' workers.
/// </summary>
internal sealed class CatchUpRequest
{
    /// <summary>The fixed sentence the model gets in place of the turn's label (no repository text); counted by the
    /// estimate.</summary>
    internal const string ModelText =
        "Summarize what happened in these commits for someone catching up after time away.";

    private static readonly int ModelTextBytes = System.Text.Encoding.UTF8.GetByteCount(ModelText);

    /// <summary>What a build reads, captured at the click.</summary>
    private sealed record Source(
        IReadOnlyList<Commit> Commits, IReadOnlyDictionary<string, int> CommitIndex, IReadOnlyList<int> Candidates,
        Refs? Refs, IReadOnlySet<string> Hidden, IReadOnlyList<string> Solo);

    private readonly Source _source;
    private readonly RepoTabSession _session;

    /// <summary>The unchecked branches (full ref names) and authors (<see cref="CatchUp.Author.Key"/>): empty, the
    /// default, is all checked.</summary>
    private readonly HashSet<string> _uncheckedBranches = new(StringComparer.Ordinal);

    private readonly HashSet<string> _uncheckedAuthors = new(StringComparer.Ordinal);

    /// <summary>The numstat read so far, by hash: a filter change reads only the commits not in it.</summary>
    private IReadOnlyDictionary<string, CommitStats> _stats = FrozenDictionary<string, CommitStats>.Empty;

    private int _generation;
    private CancellationTokenSource? _build;
    private bool _started;
    private bool _cancelled;

    /// <summary><paramref name="candidates"/> are indices into <paramref name="snapshot"/>'s commits
    /// (<c>0..&lt;clicked</c> for From Here, or the selected commits'); <paramref name="snapshot"/> and
    /// <paramref name="refs"/> are the ones shown at the click. The stats are read by
    /// <paramref name="session"/>.</summary>
    internal CatchUpRequest(RepoSnapshot snapshot, Refs? refs, IReadOnlyList<int> candidates, RepoTabSession session)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _source = new Source(
            snapshot.Commits, snapshot.CommitIndex, candidates, refs, snapshot.Filter.Hidden, snapshot.Filter.Solo);
        _session = session;
    }

    /// <summary>How many commits it was opened on (the candidates; the filters may keep fewer).</summary>
    internal int Candidates => _source.Candidates.Count;

    /// <summary>The state changed: a build started or finished. UI thread.</summary>
    internal event Action? Changed;

    /// <summary>The branches that reach a candidate (<see cref="CatchUp.Selection.Branches"/>); empty until the first
    /// build selected.</summary>
    internal IReadOnlyList<CatchUp.BranchTip> Branches { get; private set; } = [];

    /// <summary>Every candidate's author, most commits first.</summary>
    internal IReadOnlyList<CatchUp.Author> Authors { get; private set; } = [];

    /// <summary>A build finished (with a context or an error): the sheet shows its content from then on.</summary>
    internal bool Loaded { get; private set; }

    /// <summary>True from a filter change until that state's build finishes.</summary>
    internal bool Building { get; private set; } = true;

    /// <summary>Why nothing can be sent (the stats could not be read, <c>.aiignore</c> is unreadable); null
    /// otherwise.</summary>
    internal string? Error { get; private set; }

    /// <summary>The latest build's hidden context: its commits, files and lines are what the sheet shows.</summary>
    internal AIPrompts.CatchUpContext? Context { get; private set; }

    /// <summary>The UTF-8 bytes of <see cref="Context"/>'s text.</summary>
    internal int ContextBytes { get; private set; }

    /// <summary>The <see cref="AIIgnore.Digest"/> of the <c>.aiignore</c> <see cref="Context"/> was filtered
    /// with.</summary>
    internal string? IgnoreDigest { get; private set; }

    /// <summary>How many commits the filters keep before the cap (<see cref="CatchUp.Selection.Total"/>).</summary>
    internal int Total { get; private set; }

    /// <summary>The UTF-8 bytes every chat request sends besides the turn
    /// (<see cref="RepoTabSession.CatchUpSettings"/>), as the latest build read them.</summary>
    internal int OverheadBytes { get; private set; }

    /// <summary>Settings › AI › Chat's Catch Up warning (aiCatchUpWarnTokens), as the latest build read it.</summary>
    internal int WarnTokens { get; private set; }

    /// <summary>"Let the chat read the repository" (aiChatReadsRepository), as the latest build read it.</summary>
    internal bool ReadsRepository { get; private set; } = true;

    /// <summary>How many commits <see cref="Context"/> holds (the newest; fewer than <see cref="Total"/> when capped or
    /// over the ceiling).</summary>
    internal int Included => Context?.Included ?? 0;

    /// <summary>About how many tokens the first request sends: ceil(bytes / 4) of the overhead,
    /// <see cref="ModelText"/> and <see cref="Context"/>.</summary>
    internal int EstimatedTokens => Context is null ? 0 : (OverheadBytes + ModelTextBytes + ContextBytes + 3) / 4;

    /// <summary>The estimate is over Settings › AI's Catch Up warning.</summary>
    internal bool OverThreshold => Context is not null && EstimatedTokens > WarnTokens;

    internal bool CanSend => Loaded && !Building && Error is null && Included > 0;

    /// <summary>What the send path sends: the prebuilt hidden context and its <c>.aiignore</c> digest; null while it
    /// can't send.</summary>
    internal AIChatContext? Prebuilt =>
        CanSend && Context is { } context && IgnoreDigest is { } digest
            ? new AIChatContext(context.Text, digest)
            : null;

    internal bool IsCheckedBranch(string refName) => !_uncheckedBranches.Contains(refName);

    internal bool IsCheckedAuthor(string key) => !_uncheckedAuthors.Contains(key);

    // MARK: Filters

    internal void ToggleBranch(string refName)
    {
        if (!_uncheckedBranches.Remove(refName))
            _uncheckedBranches.Add(refName);
        Rebuild();
    }

    internal void ToggleAuthor(string key)
    {
        if (!_uncheckedAuthors.Remove(key))
            _uncheckedAuthors.Add(key);
        Rebuild();
    }

    internal void CheckAllBranches(bool on)
    {
        _uncheckedBranches.Clear();
        if (!on)
            _uncheckedBranches.UnionWith(Branches.Select(tip => tip.RefName));
        Rebuild();
    }

    internal void CheckAllAuthors(bool on)
    {
        _uncheckedAuthors.Clear();
        if (!on)
            _uncheckedAuthors.UnionWith(Authors.Select(author => author.Key));
        Rebuild();
    }

    /// <summary>The first build, once the sheet shows. Once.</summary>
    internal void Start()
    {
        if (_started || _cancelled)
            return;
        _started = true;
        Rebuild();
    }

    /// <summary>Stops the build in flight; called when the sheet closes. <see cref="Building"/> stays as it was, so a
    /// context built for earlier filters is never sendable.</summary>
    internal void Cancel()
    {
        _cancelled = true;
        _build?.Cancel();
        _build = null;
        _generation++;
    }

    // MARK: Build

    /// <summary>Cancels the build in flight and starts one for the current check state.</summary>
    private void Rebuild()
    {
        if (_cancelled || !_started)
            return;
        _build?.Cancel();
        var build = new CancellationTokenSource();
        _build = build;
        int generation = ++_generation;
        Building = true;
        IReadOnlySet<string>? checkedBranches = _uncheckedBranches.Count == 0
            ? null
            : Branches.Select(tip => tip.RefName).Where(name => !_uncheckedBranches.Contains(name))
                .ToHashSet(StringComparer.Ordinal);
        IReadOnlySet<string>? checkedAuthors = _uncheckedAuthors.Count == 0
            ? null
            : Authors.Select(author => author.Key).Where(key => !_uncheckedAuthors.Contains(key))
                .ToHashSet(StringComparer.Ordinal);
        Changed?.Invoke();
        _ = BuildAsync(generation, checkedBranches, checkedAuthors, build.Token);
    }

    /// <summary>One build: starts and resumes on the UI thread; the settings, the selection and the context are made on
    /// workers.</summary>
    private async Task BuildAsync(
        int generation, IReadOnlySet<string>? checkedBranches, IReadOnlySet<string>? checkedAuthors,
        CancellationToken ct)
    {
        try
        {
            RepoTabSession session = _session;
            (int overhead, int warnTokens, bool readsRepository) = await Task.Run(session.CatchUpSettings, ct);
            if (generation != _generation)
                return;
            OverheadBytes = overhead;
            WarnTokens = warnTokens;
            ReadsRepository = readsRepository;
            Source source = _source;
            (CatchUp.Selection selection, IReadOnlyDictionary<string, IReadOnlyList<string>> names) =
                await Task.Run(() => Select(source, checkedBranches, checkedAuthors), ct);
            if (generation != _generation)
                return;
            Branches = selection.Branches;
            Authors = selection.Authors;
            Total = selection.Total;
            (IReadOnlyDictionary<string, CommitStats> stats, AIPrompts.CatchUpContext context, int bytes,
                string digest) = await session.CatchUpContextAsync(selection, _stats, names, ct);
            if (generation != _generation)
                return;
            _stats = stats;
            Context = context;
            ContextBytes = bytes;
            IgnoreDigest = digest;
            Error = null;
        }
        catch (OperationCanceledException) when (generation != _generation || ct.IsCancellationRequested)
        {
            // A filter change, Cancel or the tab's close: a newer build or nothing shows.
            return;
        }
        catch (Exception error)
        {
            if (generation != _generation)
                return;
            Context = null;
            ContextBytes = 0;
            IgnoreDigest = null;
            Error = RepoTabSession.CatchUpErrorText(error);
        }

        Loaded = true;
        Building = false;
        Changed?.Invoke();
    }

    /// <summary><see cref="CatchUp.Select"/> on the captured log, with the branch tips of the refs (local then remote;
    /// the checked-out one is HEAD), and the ref names at each commit for the commit list: branches and tags
    /// (<c>tag: v1</c>), hidden ones left out. Off the UI thread.</summary>
    private static (CatchUp.Selection Selection, IReadOnlyDictionary<string, IReadOnlyList<string>> Names) Select(
        Source source, IReadOnlySet<string>? checkedBranches, IReadOnlySet<string>? checkedAuthors)
    {
        var tips = new List<CatchUp.BranchTip>();
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        void AddName(string hash, string name)
        {
            if (!names.TryGetValue(hash, out List<string>? list))
                names[hash] = list = [];
            list.Add(name);
        }

        if (source.Refs is { } refs)
        {
            string? headName = refs.Head is Head.Branch head ? head.Name : null;
            tips.AddRange(refs.LocalBranches.Select(branch => new CatchUp.BranchTip(
                branch.Name, branch.RefName, branch.Commit,
                branch.IsHead || string.Equals(branch.Name, headName, StringComparison.Ordinal))));
            tips.AddRange(refs.RemoteBranches.Select(branch =>
                new CatchUp.BranchTip(branch.Name, branch.RefName, branch.Commit)));
            foreach (CatchUp.BranchTip tip in tips.Where(tip => tip.IsHead || !source.Hidden.Contains(tip.RefName)))
                AddName(tip.Hash, tip.Name);
            foreach (TagRef tag in refs.Tags.Where(tag => !source.Hidden.Contains(tag.RefName)))
            {
                if (tag.Commit is { } commit)
                    AddName(commit, "tag: " + tag.Name);
            }
        }

        CatchUp.Selection selection = CatchUp.Select(
            source.Commits, source.Candidates, tips, source.Hidden, source.Solo, checkedBranches, checkedAuthors,
            AvatarRenderer.Identity, commitIndex: source.CommitIndex);
        return (selection, names.ToDictionary(
            each => each.Key, IReadOnlyList<string> (each) => each.Value, StringComparer.Ordinal));
    }
}
