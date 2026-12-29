// Key feature and security tests for submodules. SubmoduleReader: a submodule's state is read in its own folder with its
// own read environment (so its own filters stay off), a pointer change counts the commits between the two commits, and a
// conflicted gitlink is not read as its merge base. The writes: URLs and paths checked before git sees them, a complete
// remove, an update that fetches with the token and checks out without it, the clone step keeping git's refusal of
// file:// submodules, add left detached, a mode other than checkout skipped, discard of a moved submodule, auto-update.
// The fixtures' submodules are local folders named by relative URLs (`../sub-source`): only the tests' own git calls,
// and the operations they build with Fixtures.FileProtocolEnvironment, set `protocol.file.allow=always`; the clone case
// runs without it and expects git's refusal. Security (junctions, Windows rows): Git for Windows takes a junction for a
// plain folder, so a submodule below one, holding one or replaced by one, or a link in the `modules/<name>` folder
// remove deletes, is refused with PathInsideLink before git writes there (a junction on Windows, a folder symlink
// elsewhere: the guard refuses both);
// a `.gitmodules` URL git could run or read as an option never reaches git on init or sync (a `git://` or `http://` one
// does, as on the Mac), a config URL git could run never reaches a clone or fetch, and sync runs no git without a
// `.gitmodules` file or for a folder above a submodule. On Windows (a user decision, not on the Mac) a host form (UNC,
// `\\?\`, `\\.\`, `file://host`, mixed separators) never reaches git from `.gitmodules` nor from the config (a `./sub`
// resolved against a UNC origin), and a drive form (`C:/x`, `file:///C:/x`) never from `.gitmodules`, while a relative
// URL resolved to a drive path in the config still does; the rule itself is checked on every OS.
// Ported from SubmoduleTests.swift at 888c259 (23-623). Windows deviations: `:(glob)*` is no valid path there, a drive
// path or a `\` before the colon is no valid typed URL; local URLs are written with `/` (Fixtures.ShellPath) and a
// synced relative URL is a drive path; the https submodule of the clone case and the token update case need the fake
// transport (TokenSandbox.FakeTransportSkip) and do not run there; a guard refusal stops an update with
// GitOperationError instead of a SubmoduleUpdateFailure entry; the clone case's drive-path and `file:///C:/` submodules
// are refused by Histq before `init` there, not by git.
namespace Histq.Core.Tests;

public sealed class SubmoduleTests
{
    private static readonly string Missing = new('1', 40);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A superproject <c>super</c> with the populated submodule <c>sub</c> whose own config names the marker as
    /// the clean filter of every file, with <c>tracked.txt</c> stat-dirty and one untracked file.</summary>
    private static async Task<(string Repo, string Sub)> FilterFixtureAsync(Sandbox sandbox)
    {
        var source = await sandbox.MakeRepoAsync("sub-source");
        await File.WriteAllTextAsync(Path.Combine(source, ".gitattributes"), "* filter=evil\n", Token);
        await sandbox.GitAsync(["add", ".gitattributes"], source);
        await sandbox.GitAsync(["commit", "-q", "-m", "attributes"], source);
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        await sandbox.GitAsync(["config", "filter.evil.clean", sandbox.EvilCommand], sub);
        Sandbox.MakeStatDirty(Path.Combine(sub, "tracked.txt"));
        await File.WriteAllTextAsync(Path.Combine(sub, "untracked.txt"), "new\n", Token);
        return (repo, sub);
    }

    /// <summary>The operations on <paramref name="repo"/> with <see cref="Fixtures.FileProtocolEnvironment"/>.</summary>
    private static GitOperations FileOps(Sandbox sandbox, string repo, UndoJournal? journal = null) =>
        new(sandbox.Unguarded, repo, Fixtures.FileProtocolEnvironment(sandbox.Base), journal);

    /// <summary>A runner whose git cannot start: any git call throws.</summary>
    private static GitRunner NoGit(Sandbox sandbox) => new(Path.Combine(sandbox.Root, "nonexistent", "git"));

    private static Task<string> HeadAsync(Sandbox sandbox, string folder) => sandbox.GitAsync(["rev-parse", "HEAD"], folder);

    /// <summary>A git call allowed to exit 1 (a lookup that finds nothing): its stdout.</summary>
    private static async Task<GitResult> LookupAsync(Sandbox sandbox, string repo, params string[] args) =>
        await sandbox.Runner.RunAsync(args, repo, sandbox.Base, allowedExitCodes: [0, 1], ct: Token);

    // Swift 23.
    [Fact]
    public async Task SubmoduleFilterDoesNotRun()
    {
        // Positive control: a plain status in the submodule does run the marker.
        using (var control = await Sandbox.CreateAsync())
        {
            var built = await FilterFixtureAsync(control);
            Assert.False(control.MarkerExists, "the setup itself ran the marker");
            var plain = GitInvocation.Environment(null, control.Base);
            await control.Runner.RunAsync(["status"], built.Sub, plain, allowedExitCodes: Sandbox.AnyExit, ct: Token);
            Assert.True(control.MarkerExists, "positive control: `git status` in the submodule must run the marker");
        }

        using var sandbox = await Sandbox.CreateAsync();
        var (repo, sub) = await FilterFixtureAsync(sandbox);
        var list = await SubmoduleReader.ListAsync(sandbox.Runner, repo, sandbox.Base, Token);
        Assert.False(sandbox.MarkerExists, "listing the submodules ran the submodule's clean filter");
        var head = await HeadAsync(sandbox, sub);
        var only = Assert.Single(list);
        Assert.Equal("sub", only.Path);
        Assert.Equal(new SubmoduleState.CheckedOut(head, "main"), only.State);
        Assert.Equal(1, only.ChangeCount); // the untracked file, read by the submodule's status
        Assert.False(only.IsMoved);

        // No .gitmodules: no git call at all (a runner that cannot launch would throw).
        Assert.Empty(await SubmoduleReader.ListAsync(NoGit(sandbox), sub, sandbox.Base, Token));
        Assert.Empty(await SubmoduleReader.RecordedAsync(NoGit(sandbox), sub, sandbox.Base, "HEAD", Token));
    }

    // Swift 53.
    [Fact]
    public async Task PointerChange()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        var old = await HeadAsync(sandbox, sub);
        await sandbox.GitAsync(["config", "user.name", "Sub Author"], sub);
        await sandbox.GitAsync(["config", "user.email", "sub@histq.invalid"], sub);
        foreach (var subject in new[] { "second", "third" })
        {
            await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), $"{subject}\n", Token);
            await sandbox.GitAsync(["commit", "-q", "-a", "-m", subject], sub);
        }

        var @new = await HeadAsync(sandbox, sub);

        // Moved but not committed in the parent: the index still records the old commit.
        var moved = await SubmoduleReader.ListAsync(sandbox.Runner, repo, sandbox.Base, Token);
        Assert.Equal(old, moved[0].RecordedCommit);
        Assert.True(moved[0].IsMoved);

        var change = await SubmoduleReader.ChangeAsync(sandbox.Runner, sub, sandbox.Base, old, @new, Token);
        Assert.True(change.Available);
        Assert.Equal((2, 0), (change.Ahead, change.Behind));
        Assert.Equal(["third", "second"], change.Commits.Select(commit => commit.Subject));
        Assert.All(change.Commits, commit => Assert.True(commit.IsNew && commit.Author == "Sub Author"));
        Assert.Contains("HEAD -> main", change.Commits[0].Refs);

        var back = await SubmoduleReader.ChangeAsync(sandbox.Runner, sub, sandbox.Base, @new, old, Token);
        Assert.Equal((0, 2), (back.Ahead, back.Behind));
        Assert.All(back.Commits, commit => Assert.False(commit.IsNew));

        var added = await SubmoduleReader.ChangeAsync(sandbox.Runner, sub, sandbox.Base, null, old, Token);
        Assert.Null(added.From);
        Assert.True(added.Available);
        Assert.Equal((1, 0), (added.Ahead, added.Behind));
        Assert.Equal(["initial"], added.Commits.Select(commit => commit.Subject));

        var unknown = await SubmoduleReader.ChangeAsync(sandbox.Runner, sub, sandbox.Base, Missing, @new, Token);
        Assert.False(unknown.Available);
        Assert.Empty(unknown.Commits);

        // The parent records the bump; each revision has its own pointer.
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "bump sub"], repo);
        var before = await SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD~1", Token);
        var after = await SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD", Token);
        Assert.Equal(new Dictionary<string, string> { ["libs/sub"] = old }, before);
        Assert.Equal(new Dictionary<string, string> { ["libs/sub"] = @new }, after);

        // A plain clone has the gitlink but no submodule.<name>.url; `submodule init` adds it.
        var clone = Path.Combine(sandbox.Root, "clone");
        await sandbox.GitAsync(["clone", "-q", repo, clone], sandbox.Root);
        var fresh = Assert.Single(await SubmoduleReader.ListAsync(sandbox.Runner, clone, sandbox.Base, Token));
        Assert.Equal(new SubmoduleState.NotInitialized(), fresh.State);
        Assert.Equal(@new, fresh.RecordedCommit);
        Assert.Equal("../sub-source", fresh.Url);
        await sandbox.GitAsync(["submodule", "init", "-q"], clone);
        var initialized = Assert.Single(await SubmoduleReader.ListAsync(sandbox.Runner, clone, sandbox.Base, Token));
        Assert.Equal(new SubmoduleState.NotCheckedOut(), initialized.State);
        // An empty `.git` folder is no checkout: git must not walk up and read the parent as the submodule.
        Directory.CreateDirectory(Path.Combine(clone, "libs", "sub", ".git"));
        var empty = Assert.Single(await SubmoduleReader.ListAsync(sandbox.Runner, clone, sandbox.Base, Token));
        Assert.Equal(new SubmoduleState.NotCheckedOut(), empty.State);
    }

    // Swift 120.
    [Fact]
    public async Task CommitsByShaKeepTheGivenOrder()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var old = await HeadAsync(sandbox, sub);
        await sandbox.GitAsync(["config", "user.name", "Sub Author"], sub);
        await sandbox.GitAsync(["config", "user.email", "sub@histq.invalid"], sub);
        await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), "second\n", Token);
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "second"], sub);
        var @new = await HeadAsync(sandbox, sub);
        var newTime = long.Parse(
            await sandbox.GitAsync(["log", "-1", "--format=%at", @new], sub), System.Globalization.CultureInfo.InvariantCulture);

        // Oldest first, unlike git's date order, with a full sha the submodule lacks in between.
        var commits = await SubmoduleReader.CommitsAsync(sandbox.Runner, sub, sandbox.Base, [old, Missing, @new], Token);
        Assert.Equal([old, @new], commits.Select(commit => commit.Sha));
        Assert.Equal(["initial", "second"], commits.Select(commit => commit.Subject));
        Assert.Equal("Sub Author", commits[^1].Author);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(newTime), commits[^1].Date);
        Assert.All(commits, commit => Assert.Empty(commit.Refs));

        // A name that is not a full hash reads nothing.
        Assert.Empty(await SubmoduleReader.CommitsAsync(sandbox.Runner, sub, sandbox.Base, [old, "HEAD"], Token));
        Assert.Empty(await SubmoduleReader.CommitsAsync(sandbox.Runner, sub, sandbox.Base, [old[..12]], Token));
    }

    // Writes.

    // Swift 154. Windows rows: a drive path, a `\` before the colon or in an https or ssh URL is no URL there;
    // `:(glob)*` no path.
    [Fact]
    public void UrlsAndPathsAreCheckedBeforeGitSeesThem()
    {
        var windows = OperatingSystem.IsWindows();
        (string Url, bool Valid)[] urls =
        [
            ("https://github.com/octo/lib.git", true),
            ("ssh://git@github.com/octo/lib.git", true),
            ("git@github.com:octo/lib.git", true),
            ("github.com:octo/lib", true),
            ("./lib", true),
            ("../lib.git", true),
            ("", false),
            ("-oProxyCommand=touch% /tmp/x", false),
            ("https://github.com/octo/lib\n", false),
            ("https://git\u0001hub.com/octo/lib", false),
            ("ext::sh -c touch% /tmp/x", false),
            ("fd::3", false),
            ("::lib", false),
            ("file:///tmp/lib", false),
            ("/tmp/lib", false),
            ("~/lib", false),
            ("http://github.com/octo/lib", false),
            ("git://github.com/octo/lib", false),
            ("ftp://github.com/octo/lib", false),
            ("lib", false),
            ("dir/lib:x", false),
            ("git@-oProxyCommand=x:lib", false),
            ("git@:lib", false),
            ("ssh://-oProxyCommand=x/p", false),
            ("ssh://user@-x/p", false),
            ("ssh://[-x]/p", false),
            ("https://-x/p", false),
            ("ssh://git@host-1.example/-p", true),
            ("C:/lib", !windows),
            ("C:lib", !windows),
            ("host\\x:lib", !windows),
            ("https://evil.example\\@github.com/lib", !windows),
            ("ssh://git@host/octo\\lib", !windows),
        ];
        foreach (var (url, valid) in urls)
        {
            Assert.True(Accepts(() => GitOperations.ValidateSubmoduleUrl(url)) == valid, $"URL \"{url}\"");
        }

        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, "ext::sh"),
            Assert.Throws<SubmoduleOperationError>(() => GitOperations.ValidateSubmoduleUrl("ext::sh")));

        (string Path, bool Valid)[] paths =
        [
            ("lib", true),
            ("libs/sub", true),
            ("libs/a.git", true),
            (":(glob)*", !windows),
            ("", false),
            ("/tmp/lib", false),
            ("-lib", false),
            (".", false),
            ("a/./b", false),
            ("..", false),
            ("../lib", false),
            ("libs/..", false),
            (".git", false),
            (".git/modules/x", false),
            ("libs/.GIT/x", false),
            ("a//b", false),
            ("lib/", false),
            ("li\nb", false),
            ("li\tb", false),
        ];
        foreach (var (path, valid) in paths)
        {
            Assert.True(Accepts(() => GitOperations.ValidateSubmodulePath(path)) == valid, $"path \"{path}\"");
        }

        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidPath, "../lib"),
            Assert.Throws<SubmoduleOperationError>(() => GitOperations.ValidateSubmodulePath("../lib")));

        static bool Accepts(Action check)
        {
            try
            {
                check();
                return true;
            }
            catch (SubmoduleOperationError)
            {
                return false;
            }
        }
    }

    // The Windows rule for a stored URL (a user decision, not on the Mac), checked here on every OS: a leading `file:`
    // (any case) dropped after leading spaces are trimmed, a drive form (a letter and `:`, after at most three
    // separators) is refused only from `.gitmodules`, a host form (`\??\` with either separator, or two separators of
    // either kind otherwise) at the config check too; relative,
    // https, ssh and scp-like URLs and POSIX paths are neither.
    [Fact]
    public void WindowsLocalUrlFormsAreToldApartByRule()
    {
        const GitOperations.WindowsLocalUrlForm drive = GitOperations.WindowsLocalUrlForm.Drive;
        const GitOperations.WindowsLocalUrlForm host = GitOperations.WindowsLocalUrlForm.Host;
        const GitOperations.WindowsLocalUrlForm other = GitOperations.WindowsLocalUrlForm.Other;
        (string Url, GitOperations.WindowsLocalUrlForm Form)[] urls =
        [
            (@"C:\x", drive),
            ("C:/x", drive),
            ("C:x", drive),
            ("z:", drive),
            ("/C:/x", drive),
            (@"\C:\x", drive),
            ("//C:/x", drive),
            ("file:/C:/x", drive),
            ("file:///C:/x", drive),
            (@"FILE:C:\x", drive),
            ("h:x", drive),
            (@"\\host\share", host),
            ("//host/share", host),
            (@"\/host/share", host),
            (@"/\host\share", host),
            (@"\\?\C:\x", host),
            (@"\\.\pipe\x", host),
            ("////C:/x", host),
            ("file://host/share", host),
            ("File://host/share", host),
            ("file:////host/share", host),
            (@"file:///\\host\share", host),
            (@"file:\\host\share", host),
            ("file:///tmp/x", host), // by rule: two separators, no drive
            (@"\??\UNC\host\share\x", host),
            ("/??/UNC/host/share", host),
            (@"\??/unc\host\s", host),
            (@"file:\??\UNC\host\s", host),
            (@"\??\C:\x", host),
            (@" \\host\share", host),
            (@"file: \\host\share", host),
            ("file:  //host/share", host),
            ("FILE:\t\\\\host", host),
            ("file:\t//host/x", host),
            (@"file: C:\x", drive),
            (@"  C:\x", drive),
            ("file://%5C%5Chost/x", host),
            ("file:///%5C%5Chost", host),
            ("./sub", other),
            ("../x", other),
            ("https://h/x", other),
            ("ssh://git@h/x", other),
            ("git@h:x", other),
            ("/tmp/x", other),
            (@"\x", other),
            ("file:/tmp/x", other),
            ("1:x", other),
            ("\u00e9:x", other),
            ("", other),
        ];
        foreach (var (url, form) in urls)
        {
            Assert.True(GitOperations.WindowsLocalUrl(url) == form, $"URL \"{url}\" is {GitOperations.WindowsLocalUrl(url)}");
            Assert.Equal(form != other, GitOperations.IsRefusedWindowsLocalUrl(url, gitmodules: true));
            Assert.Equal(form == host, GitOperations.IsRefusedWindowsLocalUrl(url, gitmodules: false));
        }
    }

    // Swift 213.
    [Fact]
    public async Task RemoveDeletesASubmoduleCompletely()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        // Named apart from its path.
        foreach (var (name, path) in new[] { ("mod", "lib"), ("ev", "ev") })
        {
            await sandbox.GitAsync(Fixtures.SubmoduleAddArgs(source, path, name), repo);
        }

        await sandbox.GitAsync(["commit", "-q", "-m", "add lib and ev"], repo);
        var ops = new GitOperations(sandbox.Runner, repo, GitInvocation.Environment(null, sandbox.Base));
        var gitDir = Path.Combine(repo, ".git");
        var modules = Path.Combine(gitDir, "modules", "mod");
        Assert.Equal(modules, GitOperations.ModulesFolder("mod", gitDir));

        // Local changes: refused without force, nothing removed.
        await File.WriteAllTextAsync(Path.Combine(repo, "lib", "tracked.txt"), "edit\n", Token);
        await Assert.ThrowsAsync<GitError>(() => ops.RemoveSubmoduleAsync("lib", force: false, Token));
        Assert.StartsWith("160000 ", await sandbox.GitAsync(["ls-files", "-s", "--", "lib"], repo), StringComparison.Ordinal);
        Assert.True(Directory.Exists(modules));

        await ops.RemoveSubmoduleAsync("lib", force: true, Token);
        Assert.Empty((await LookupAsync(sandbox, repo, "ls-files", "-s", "--", "lib")).Text); // gitlink
        Assert.Empty((await LookupAsync(sandbox, repo, "config", "-f", ".gitmodules", "--get-regexp", @"^submodule\.mod\.")).Text);
        Assert.Empty((await LookupAsync(sandbox, repo, "config", "--get-regexp", @"^submodule\.mod\.")).Text); // config section
        Assert.False(Directory.Exists(modules), ".git/modules/mod");
        Assert.False(Path.Exists(Path.Combine(repo, "lib")));
        Assert.Equal("M\t.gitmodules\nD\tlib", await sandbox.GitAsync(["diff", "--cached", "--name-status"], repo));

        // ModulesFolder keeps to `<git dir>/modules/`.
        foreach (var name in new[] { "../x", "a/../../x", "/tmp/x", "" })
        {
            Assert.Equal(
                new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidName, name),
                Assert.Throws<SubmoduleOperationError>(() => GitOperations.ModulesFolder(name, gitDir)));
        }

        // A modules folder linked out of the git folder: refused before git runs, the target left alone.
        var outside = Path.Combine(sandbox.Root, "outside-ev");
        Fixtures.ReplaceWithFolderLink(Path.Combine(gitDir, "modules", "ev"), outside);
        var invalid = new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidName, "ev");
        Assert.Equal(invalid, Assert.Throws<SubmoduleOperationError>(() => GitOperations.ModulesFolder("ev", gitDir)));
        Assert.Equal(
            invalid,
            await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.RemoveSubmoduleAsync("ev", force: true, Token)));
        Assert.True(File.Exists(Path.Combine(outside, "HEAD")));
        Assert.StartsWith("160000 ", await sandbox.GitAsync(["ls-files", "-s", "--", "ev"], repo), StringComparison.Ordinal);
    }

    // Swift 272. Skips on Windows: TokenSandbox.FakeTransportSkip.
    [Fact]
    public async Task UpdateFetchesWithTheTokenAndChecksOutWithoutIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), TokenSandbox.FakeTransportSkip);
        using var box = await TokenSandbox.CreateAsync(transport: true);
        var sandbox = box.Sandbox;
        var lib = await sandbox.MakeRepoAsync("lib");
        var old = await HeadAsync(sandbox, lib);
        var parent = await sandbox.MakeRepoAsync("parent");
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.mod.path", "lib"], parent);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.mod.url", TokenSandbox.Url(lib)], parent);
        await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{old},lib"], parent);
        await sandbox.GitAsync(["add", ".gitmodules"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "add lib"], parent);
        var ops = box.Operations(naive: false, parent);
        var checkout = Path.Combine(parent, "lib");

        // Not cloned yet: the clone is the network step and gets the token.
        Assert.Empty(await ops.UpdateSubmodulesAsync(["lib"], initialize: true, recursive: false, Token));
        Assert.True(box.TransportGotToken);
        Assert.Equal(old, await HeadAsync(sandbox, checkout));

        // The submodule's own config runs a marker as the smudge filter of every file (`smudge.ran`, and `smudge.token`
        // when it sees a credential variable or a token, TokenSandbox.SawCredential); it passes the content through.
        var smudge = Path.Combine(sandbox.Root, "bin", "smudge.sh");
        var marker = Fixtures.ShellPath(Path.Combine(sandbox.Root, "smudge"));
        Fixtures.WriteScript($"touch '{marker}.ran'\n{TokenSandbox.SawCredential} && touch '{marker}.token'\ncat", smudge);
        await sandbox.GitAsync(["config", "filter.evil.smudge", Fixtures.ShellPath(smudge)], checkout);
        await File.WriteAllTextAsync(
            Path.Combine(parent, ".git", "modules", "mod", "info", "attributes"), "* filter=evil\n", Token);
        // A new commit that changes the file, recorded in the parent and not fetched yet.
        await File.WriteAllTextAsync(Path.Combine(lib, "tracked.txt"), "two\n", Token);
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "two"], lib);
        var @new = await HeadAsync(sandbox, lib);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{@new},lib"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "bump lib"], parent);
        box.ClearTransport();

        Assert.Empty(await ops.UpdateSubmodulesAsync(["lib"], initialize: false, recursive: false, Token));
        Assert.True(box.TransportGotToken, "the fetch gets the token");
        Assert.Equal(@new, await HeadAsync(sandbox, checkout));
        Assert.True(box.Ran("smudge"), "the checkout ran the submodule's filter");
        Assert.False(box.SawToken("smudge"), "the submodule's filter saw the token");

        // A git folder a deinit left in `.git/modules` is reused with its config: its checkout runs without the token.
        await sandbox.GitAsync(["submodule", "deinit", "-q", "-f", "--", "lib"], parent);
        File.Delete(Path.Combine(sandbox.Root, "smudge.ran"));
        Assert.Empty(await ops.UpdateSubmodulesAsync(["lib"], initialize: false, recursive: false, Token));
        Assert.False(box.Ran("smudge"), "not initialized: left alone");
        Assert.Empty(await ops.UpdateSubmodulesAsync(["lib"], initialize: true, recursive: false, Token));
        Assert.Equal(@new, await HeadAsync(sandbox, checkout));
        Assert.True(box.Ran("smudge") && !box.SawToken("smudge"));

        // Positive control: a plain `submodule update` in the token's environment hands the token to that filter.
        await sandbox.GitAsync(["checkout", "-q", "--detach", old], checkout);
        foreach (var name in new[] { "smudge.ran", "smudge.token" })
        {
            File.Delete(Path.Combine(sandbox.Root, name));
        }

        await sandbox.Runner.RunAsync(
            ["submodule", "update", "--checkout", "--", "lib"], parent, box.NaiveEnvironment(),
            timeout: TimeSpan.FromSeconds(30), ct: Token);
        Assert.True(box.SawToken("smudge"), "positive control: the naive environment must reach the filter");
    }

    // Swift 334. The production environment (no `protocol.file.allow`): a submodule by a relative URL to a local folder,
    // by its local path and by file:// is initialized and then refused by git, as on the Mac; an ext:: one is refused by
    // Histq before `init` (not in the Mac suite), git never run for it, and so are, on Windows, the local path and the
    // file:// one (a drive path there: `C:/…`, `file:///C:/…`). Each is a failure of its path. The https submodule over the fake transport (cloned with the token) is left out on Windows
    // (TokenSandbox.FakeTransportSkip); the refusal rows run everywhere.
    [Fact]
    public async Task CloneSubmodulesKeepsGitsRefusalOfFileSubmodules()
    {
        var transport = !OperatingSystem.IsWindows();
        using var box = await TokenSandbox.CreateAsync(transport: transport);
        var sandbox = box.Sandbox;
        var local = await sandbox.MakeRepoAsync("local");
        var localUrl = Fixtures.ShellPath(local);
        // `local` by a relative URL, by its path, by `file://` and by ext::, `remote` over the fake https transport; none
        // checked out.
        var entries = new List<(string Path, string Source, string Url)>
        {
            ("relative", local, "../local"),
            ("bypath", local, localUrl),
            ("byfile", local, "file://" + (localUrl.StartsWith('/') ? "" : "/") + localUrl),
            ("byext", local, $"ext::sh -c touch$IFS{Fixtures.ShellPath(sandbox.Marker)}"),
        };
        var remote = transport ? await sandbox.MakeRepoAsync("remote") : null;
        if (remote is not null)
        {
            entries.Add(("https", remote, TokenSandbox.Url(remote)));
        }

        var parent = await sandbox.MakeRepoAsync("parent");
        foreach (var (path, source, url) in entries)
        {
            var head = await HeadAsync(sandbox, source);
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.path", path], parent);
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.url", url], parent);
            await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{head},{path}"], parent);
        }

        await sandbox.GitAsync(["add", ".gitmodules"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "add submodules"], parent);
        var clone = Path.Combine(sandbox.Root, "clone");
        await sandbox.GitAsync(["clone", "-q", parent, clone], sandbox.Root);

        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(() => GitOperations.CloneSubmodulesAsync(
            clone, sandbox.Unguarded, NetworkTokenTests.TokenProfile, box.Base, NetworkTokenTests.Credentials, _ => { },
            Token));
        Assert.Equal(
            ["byext", "byfile", "bypath", "relative"], failure.Failures.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        string[] byHistq = OperatingSystem.IsWindows() ? ["byext", "bypath", "byfile"] : ["byext"];
        foreach (var path in new[] { "relative", "bypath", "byfile" }.Except(byHistq))
        {
            Assert.Contains(
                "transport 'file' not allowed", failure.Failures.Single(entry => entry.Path == path).Message,
                StringComparison.Ordinal);
        }

        foreach (var path in byHistq)
        {
            var url = entries.Single(entry => entry.Path == path).Url;
            Assert.Equal(
                new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url)).Message,
                failure.Failures.Single(entry => entry.Path == path).Message);
            Assert.Equal(1, (await LookupAsync(sandbox, clone, "config", "--get", $"submodule.{path}.url")).ExitCode);
        }

        foreach (var path in new[] { "relative", "bypath", "byfile", "byext" })
        {
            Assert.False(Path.Exists(Path.Combine(clone, path, ".git")), path);
        }

        Assert.False(sandbox.MarkerExists);

        if (remote is not null)
        {
            Assert.True(box.TransportGotToken, "the https submodule is cloned with the token");
            Assert.Equal(await HeadAsync(sandbox, remote), await HeadAsync(sandbox, Path.Combine(clone, "https")));
        }
    }

    // Swift 374. Windows: the local path refused as a URL is a drive path there; the synced relative URL is one too.
    [Fact]
    public async Task AddLeavesANewSubmoduleDetachedAndUpdateSkipsAnotherMode()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var inner = await sandbox.MakeRepoAsync("inner");
        var source = await sandbox.MakeRepoAsync("sub-source");
        await sandbox.AddSubmoduleAsync(inner, "inner", source);
        var repo = await sandbox.MakeRepoAsync("super");
        var ops = FileOps(sandbox, repo);
        var sub = Path.Combine(repo, "libs", "sub");

        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, source),
            await Assert.ThrowsAsync<SubmoduleOperationError>(
                () => ops.AddSubmoduleAsync(source, "libs/sub", null, recursive: true, Token)));
        await ops.AddSubmoduleAsync("../sub-source", "libs/sub", null, recursive: true, Token);
        Assert.Equal(1, (await LookupAsync(sandbox, sub, "symbolic-ref", "-q", "HEAD")).ExitCode); // detached
        var recorded = await HeadAsync(sandbox, source);
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));
        Assert.StartsWith(
            $"160000 {recorded}", await sandbox.GitAsync(["ls-files", "-s", "--", "libs/sub"], repo), StringComparison.Ordinal);
        // Its own submodule, one level down.
        Assert.Equal(await HeadAsync(sandbox, inner), await HeadAsync(sandbox, Path.Combine(sub, "inner")));
        await sandbox.GitAsync(["commit", "-q", "-m", "add libs/sub"], repo);

        // Moved off the recorded commit; a configured mode other than checkout is skipped and named, never run.
        await sandbox.GitAsync(["checkout", "-q", "--detach", "HEAD~1"], sub);
        var moved = await HeadAsync(sandbox, sub);
        foreach (var mode in new[] { "rebase", "!" + sandbox.EvilCommand })
        {
            await sandbox.GitAsync(["config", "submodule.libs/sub.update", mode], repo);
            var skipped = await ops.UpdateSubmodulesAsync([], initialize: false, recursive: true, Token);
            Assert.Equal([new SkippedSubmodule("libs/sub", mode)], skipped);
            Assert.Equal(moved, await HeadAsync(sandbox, sub));
        }

        Assert.False(sandbox.MarkerExists);

        // Back to checkout: a path that is no submodule and one whose commit git cannot find fail alone, the other is
        // updated.
        await sandbox.GitAsync(["config", "--unset", "submodule.libs/sub.update"], repo);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.bad.path", "bad"], repo);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.bad.url", "../sub-source"], repo);
        await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{Missing},bad"], repo);
        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync(["nope", "bad", "libs/sub"], initialize: true, recursive: false, Token));
        Assert.Equal(["nope", "bad"], failure.Failures.Select(entry => entry.Path));
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));

        // Branch and URL.
        await ops.SetSubmoduleBranchAsync("libs/sub", "dev", Token);
        Assert.Equal("dev", await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.libs/sub.branch"], repo));
        await ops.SetSubmoduleBranchAsync("libs/sub", "", Token);
        Assert.Equal(1, (await LookupAsync(sandbox, repo, "config", "-f", ".gitmodules", "submodule.libs/sub.branch")).ExitCode);
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidBranchName, "-x"),
            await Assert.ThrowsAsync<GitOperationError>(() => ops.SetSubmoduleBranchAsync("libs/sub", "-x", Token)));
        await ops.SetSubmoduleUrlAsync("libs/sub", "../other", Token);
        var url = await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo);
        Assert.True(Path.IsPathRooted(url) && url.EndsWith("/other", StringComparison.Ordinal), $"synced into the config: {url}");
        await ops.SyncSubmodulesAsync(["libs/sub"], Token);

        // A `.gitmodules` path no submodule may have is left out of sync's checks (never refused as a link, its URL
        // never read).
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.escape.path", "../escape"], repo);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.escape.url", "ext::sh"], repo);
        await ops.SyncSubmodulesAsync([], Token);
    }

    // Swift 441. Discard puts a moved submodule back through the update path (restoring).
    [Fact]
    public async Task DiscardPutsAMovedSubmoduleBackOnTheRecordedCommit()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        var recorded = await HeadAsync(sandbox, sub);
        var ops = FileOps(sandbox, repo);
        Task<string> Status() => sandbox.GitAsync(["status", "--porcelain"], repo);
        async Task Move()
        {
            await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), $"moved {Guid.NewGuid()}\n", Token);
            await sandbox.GitAsync(["commit", "-q", "-a", "-m", "moved"], sub);
        }

        // The gitlink alone.
        await Move();
        Assert.NotEqual(recorded, await HeadAsync(sandbox, sub));
        await ops.DiscardAsync(["libs/sub"], Token);
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));
        Assert.Empty(await Status()); // the parent no longer shows the submodule modified

        // A file and the gitlink in one call: both come back.
        await Move();
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "edited\n", Token);
        await ops.DiscardAsync(["tracked.txt", "libs/sub"], Token);
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));
        Assert.Equal("hello\n", await File.ReadAllTextAsync(Path.Combine(repo, "tracked.txt"), Token));
        Assert.Empty(await Status());

        // A configured mode other than checkout does not stop a discard (as `submodule update --checkout`).
        foreach (var mode in new[] { "none", "rebase" })
        {
            await sandbox.GitAsync(["config", "submodule.libs/sub.update", mode], repo);
            await Move();
            await ops.DiscardAsync(["libs/sub"], Token);
            Assert.Equal(recorded, await HeadAsync(sandbox, sub));
            Assert.Empty(await Status());
        }

        await sandbox.GitAsync(["config", "--unset", "submodule.libs/sub.update"], repo);

        // Checked out but not initialized: a moved one is reported, never a silent success; one only dirty is fine.
        await sandbox.GitAsync(["config", "--unset", "submodule.libs/sub.url"], repo);
        await File.WriteAllTextAsync(Path.Combine(sub, "untracked.txt"), "dirty\n", Token);
        await ops.DiscardAsync(["libs/sub"], Token);
        File.Delete(Path.Combine(sub, "untracked.txt"));
        await Move();
        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(() => ops.DiscardAsync(["libs/sub"], Token));
        Assert.Equal(["libs/sub"], failure.Failures.Select(entry => entry.Path));
        Assert.NotEqual(recorded, await HeadAsync(sandbox, sub));

        // Initialized but not checked out: nothing to do, never cloned.
        var clone = Path.Combine(sandbox.Root, "clone");
        await sandbox.GitAsync(["clone", "-q", repo, clone], sandbox.Root);
        await sandbox.GitAsync(["submodule", "init", "-q"], clone);
        await FileOps(sandbox, clone).DiscardAsync(["libs/sub"], Token);
        Assert.False(Path.Exists(Path.Combine(clone, "libs", "sub", ".git")));
    }

    // Swift 504.
    [Fact]
    public async Task AConflictedGitlinkIsNotReadAsItsMergeBaseNorUpdatedToIt()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var lib = await sandbox.MakeRepoAsync("lib");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(lib, "sub", repo);
        var @base = await HeadAsync(sandbox, sub);
        // Two commits of the submodule that both start at `base`, neither containing the other.
        async Task<string> Commit(string text)
        {
            await sandbox.GitAsync(["checkout", "-q", "--detach", @base], sub);
            await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), $"{text}\n", Token);
            await sandbox.GitAsync(["commit", "-q", "-a", "-m", text], sub);
            return await HeadAsync(sandbox, sub);
        }

        var left = await Commit("left");
        var right = await Commit("right");
        await sandbox.GitAsync(["checkout", "-q", "-b", "left"], repo);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{left},sub"], repo);
        await sandbox.GitAsync(["commit", "-q", "-m", "sub to left"], repo);
        await sandbox.GitAsync(["checkout", "-q", "main"], repo);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{right},sub"], repo);
        await sandbox.GitAsync(["commit", "-q", "-m", "sub to right"], repo);
        // The checkout sits, clean and detached, on the commit HEAD records.
        Assert.Equal(right, await HeadAsync(sandbox, sub));

        var before = await SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD", Token);
        Assert.Equal(1, (await LookupAsync(sandbox, repo, "merge", "-q", "--no-edit", "left")).ExitCode);
        Assert.NotEmpty(await sandbox.GitAsync(["ls-files", "-u", "--", "sub"], repo)); // conflicted

        var listed = await SubmoduleReader.ListAsync(sandbox.Runner, repo, sandbox.Base, Token);
        Assert.DoesNotContain(listed, entry => entry.Path == "sub");
        var ops = FileOps(sandbox, repo);
        Assert.Equal(new SubmoduleAutoUpdate(), await ops.AutoUpdateSubmodulesAsync(before, sandbox.Base, Token));
        Assert.Empty(await ops.UpdateSubmodulesAsync([], initialize: false, recursive: true, Token));
        Assert.Equal(right, await HeadAsync(sandbox, sub)); // never moved to the merge base
    }

    // Swift 545.
    [Fact]
    public async Task AutoUpdateMovesOnlyCleanDetachedSubmodulesAtTheOldRecordedCommit()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var inner = await sandbox.MakeRepoAsync("inner");
        var innerOld = await HeadAsync(sandbox, inner);
        var lib = await sandbox.MakeRepoAsync("lib");
        var first = await HeadAsync(sandbox, lib);
        await sandbox.AddSubmoduleAsync(inner, "inner", lib);
        var old = await HeadAsync(sandbox, lib);
        var repo = await sandbox.MakeRepoAsync("super");
        string[] names = ["already", "branch", "broken", "clean", "dirty", "gone", "moved", "none"];
        foreach (var name in names)
        {
            await sandbox.AddSubmoduleAsync(lib, name, repo);
        }

        // `lib`'s new commit changes a file and records a new commit of `inner`.
        await File.WriteAllTextAsync(Path.Combine(inner, "tracked.txt"), "two\n", Token);
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "two"], inner);
        var innerNew = await HeadAsync(sandbox, inner);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{innerNew},inner"], lib);
        await File.WriteAllTextAsync(Path.Combine(lib, "tracked.txt"), "two\n", Token);
        await sandbox.GitAsync(["add", "tracked.txt"], lib);
        await sandbox.GitAsync(["commit", "-q", "-m", "two"], lib);
        var @new = await HeadAsync(sandbox, lib);

        // One reason per submodule; every one but `branch` is detached.
        string Folder(string name) => Path.Combine(repo, name.Replace('/', Path.DirectorySeparatorChar));
        foreach (var name in names.Where(name => name is not "branch" and not "gone"))
        {
            await sandbox.GitAsync(["checkout", "-q", "--detach"], Folder(name));
        }

        await sandbox.GitAsync(["checkout", "-q", "--detach", first], Folder("moved"));
        // A `.git` git cannot read: not checked out, left out.
        File.Delete(Path.Combine(Folder("broken"), ".git"));
        Directory.CreateDirectory(Path.Combine(Folder("broken"), ".git"));
        await File.WriteAllTextAsync(Path.Combine(Folder("dirty"), "untracked.txt"), "new\n", Token);
        await sandbox.GitAsync(["submodule", "deinit", "-q", "-f", "--", "gone"], repo);
        await sandbox.GitAsync(["config", "submodule.none.update", "none"], repo);
        await sandbox.GitAsync(["fetch", "-q", "origin"], Folder("already"));
        await sandbox.GitAsync(["checkout", "-q", "--detach", @new], Folder("already"));
        await sandbox.GitAsync(["-c", "protocol.file.allow=always", "submodule", "update", "--init", "-q"], Folder("clean"));
        Assert.Equal(innerOld, await HeadAsync(sandbox, Folder("clean/inner")));

        // The write: every gitlink bumped to `new`.
        var before = await SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD", Token);
        Assert.Equal(names.ToDictionary(name => name, _ => old), before);
        foreach (var name in names)
        {
            await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{@new},{name}"], repo);
        }

        await sandbox.GitAsync(["commit", "-q", "-m", "bump"], repo);

        var ops = FileOps(sandbox, repo);
        var result = await ops.AutoUpdateSubmodulesAsync(before, sandbox.Base, Token);
        Assert.Empty(result.Failed);
        Assert.Equal(["clean", "clean/inner"], result.Updated); // one level down too
        Assert.Equal(
            [
                new SubmoduleAutoUpdate.Skip("branch", new SubmoduleAutoUpdate.Reason.OnBranch("main")),
                new SubmoduleAutoUpdate.Skip("dirty", new SubmoduleAutoUpdate.Reason.Dirty()),
                new SubmoduleAutoUpdate.Skip("moved", new SubmoduleAutoUpdate.Reason.Moved()),
                new SubmoduleAutoUpdate.Skip("none", new SubmoduleAutoUpdate.Reason.UpdateMode("none")),
            ],
            result.Skipped);
        Assert.Equal(@new, await HeadAsync(sandbox, Folder("clean")));
        Assert.Equal(innerNew, await HeadAsync(sandbox, Folder("clean/inner")));
        Assert.Equal(@new, await HeadAsync(sandbox, Folder("already")));
        Assert.Equal(first, await HeadAsync(sandbox, Folder("moved")));
        foreach (var name in new[] { "branch", "dirty", "none" })
        {
            Assert.Equal(old, await HeadAsync(sandbox, Folder(name)));
        }

        Assert.Equal("main", await sandbox.GitAsync(["symbolic-ref", "--short", "HEAD"], Folder("branch")));
        Assert.True(File.Exists(Path.Combine(Folder("dirty"), "untracked.txt")));
        Assert.False(Path.Exists(Path.Combine(Folder("gone"), ".git")), "never cloned");

        // No .gitmodules: no git call at all (a runner that cannot launch would throw).
        var noGit = new GitOperations(NoGit(sandbox), inner, new Dictionary<string, string>());
        Assert.Equal(
            new SubmoduleAutoUpdate(),
            await noGit.AutoUpdateSubmodulesAsync(new Dictionary<string, string>(), sandbox.Base, Token));
    }

    // Swift 623.
    [Fact]
    public async Task UndoOfAMergeThatMovedAGitlinkThenAutoUpdatePutsTheSubmoduleBack()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var lib = await sandbox.MakeRepoAsync("lib");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(lib, "sub", repo);
        var old = await HeadAsync(sandbox, sub);
        await sandbox.GitAsync(["checkout", "-q", "--detach"], sub);
        await File.WriteAllTextAsync(Path.Combine(lib, "tracked.txt"), "two\n", Token);
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "two"], lib);
        var @new = await HeadAsync(sandbox, lib);
        // A branch that bumps the gitlink.
        await sandbox.GitAsync(["checkout", "-q", "-b", "bump"], repo);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{@new},sub"], repo);
        await sandbox.GitAsync(["commit", "-q", "-m", "bump sub"], repo);
        await sandbox.GitAsync(["checkout", "-q", "main"], repo);

        var ops = FileOps(sandbox, repo, new UndoJournal(Path.Combine(sandbox.Root, "undo.json")));
        Task<IReadOnlyDictionary<string, string>> Snapshot() =>
            SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD", Token);

        var beforeMerge = await Snapshot();
        await ops.MergeAsync("bump", ct: Token);
        Assert.Equal(new SubmoduleAutoUpdate(["sub"]), await ops.AutoUpdateSubmodulesAsync(beforeMerge, sandbox.Base, Token));
        Assert.Equal(@new, await HeadAsync(sandbox, sub));

        var beforeUndo = await Snapshot();
        Assert.Equal(UndoJournal.Kind.Merge, (await ops.UndoAsync(Token)).Kind);
        Assert.StartsWith($"160000 {old}", await sandbox.GitAsync(["ls-files", "-s", "--", "sub"], repo), StringComparison.Ordinal);
        Assert.Equal(new SubmoduleAutoUpdate(["sub"]), await ops.AutoUpdateSubmodulesAsync(beforeUndo, sandbox.Base, Token));
        Assert.Equal(old, await HeadAsync(sandbox, sub));
        Assert.Empty(await sandbox.GitAsync(["status", "--porcelain"], repo));
    }

    // Without a repository of its own a submodule never makes git write to the one around it.
    [Fact]
    public async Task ASubmoduleWithoutItsOwnRepositoryLeavesTheOneAroundItAlone()
    {
        using var sandbox = await Sandbox.CreateAsync();
        // Git splits its ceiling there, so it goes on upwards.
        var parent = $"a{Path.PathSeparator}b";
        Directory.CreateDirectory(Path.Combine(sandbox.Root, parent));
        var source = await sandbox.MakeRepoAsync("sub-source");
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "only here"], source);
        var far = await sandbox.MakeRepoAsync("far");
        var repo = await sandbox.MakeRepoAsync($"{parent}/super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        await sandbox.GitAsync(["remote", "add", "origin", far], repo);
        var before = await SubmoduleReader.RecordedAsync(sandbox.Unguarded, repo, sandbox.Base, "HEAD~1", Token);
        var ops = FileOps(sandbox, repo);
        // A fetch, a checkout or a commit in the outer repository shows in one of these.
        async Task<(string, string, bool)> StateAsync() => (
            await sandbox.GitAsync(["for-each-ref"], repo),
            await File.ReadAllTextAsync(Path.Combine(repo, ".git", "HEAD"), Token),
            File.Exists(Path.Combine(repo, ".git", "FETCH_HEAD")));
        var untouched = await StateAsync();
        Assert.False(untouched.Item3);
        async Task ExpectAsync(Func<Task> write)
        {
            var error = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(write);
            Assert.Equal(
                [new("libs/sub", "libs/sub has no usable repository of its own.")], error.Failures);
            Assert.Equal(untouched, await StateAsync());
        }

        // The git folder of the checkout is empty.
        File.Delete(Path.Combine(sub, ".git"));
        Directory.CreateDirectory(Path.Combine(sub, ".git"));
        await ExpectAsync(() => ops.UpdateSubmodulesAsync(["libs/sub"], initialize: true, recursive: true, Token));
        await ExpectAsync(() => ops.DiscardAsync(["libs/sub"], Token));
        Assert.Equal(
            new SubmoduleAutoUpdate(), await ops.AutoUpdateSubmodulesAsync(before, sandbox.Base, Token));
        Assert.Equal(untouched, await StateAsync());

        // No checkout, and the git folder that a deinit leaves is empty.
        Fixtures.RemoveTempDirectory(sub);
        Directory.CreateDirectory(sub);
        var modules = Path.Combine(repo, ".git", "modules", "libs", "sub");
        Fixtures.RemoveTempDirectory(modules);
        Directory.CreateDirectory(modules);
        await ExpectAsync(() => ops.UpdateSubmodulesAsync(["libs/sub"], initialize: true, recursive: false, Token));
    }

    [Fact]
    public async Task ASubmoduleComesBackFromTheGitFolderThatADeinitLeft()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        await sandbox.GitAsync(["submodule", "--quiet", "deinit", "-f", "libs/sub"], repo);
        // A new commit, so the update must also fetch into that folder.
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "new"], source);
        var @new = await HeadAsync(sandbox, source);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{@new},libs/sub"], repo);
        Assert.Empty(await FileOps(sandbox, repo).UpdateSubmodulesAsync(["libs/sub"], initialize: true, recursive: true, Token));
        Assert.Equal(@new, await HeadAsync(sandbox, sub));
    }

    // Security (junctions). Not in the Mac suite: the Mac resolves symlinks; here any link is refused.

    // A submodule path whose parent folder is a link to a folder outside the repo: add, update, remove (forced too), sync
    // and set URL are refused with PathInsideLink naming the path, before git runs; the folder the link points at keeps its entries,
    // and the repo's `.gitmodules`, gitlinks and `modules` folder are unchanged.
    [Fact]
    public async Task APathBelowALinkIsRefused()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        var ops = FileOps(sandbox, repo);
        // The recorded commit moved, so an unguarded update would check out there.
        await MoveRecordedCommitAsync(sandbox, repo, "libs/sub");
        var outside = Path.Combine(sandbox.Root, "outside-libs");
        Fixtures.ReplaceWithFolderLink(Path.Combine(repo, "libs"), outside);
        var linked = Path.Combine(sandbox.Root, "outside-linked");
        Directory.CreateDirectory(linked);
        await File.WriteAllTextAsync(Path.Combine(linked, "keep.txt"), "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(Path.Combine(repo, "linked"), linked);
        var state = await RepoStateAsync(sandbox, repo);
        var outsideBefore = Fixtures.Snapshot(outside);
        var linkedBefore = Fixtures.Snapshot(linked);

        await ExpectRefusedAsync("libs/sub", () => ops.UpdateSubmodulesAsync(["libs/sub"], initialize: false, recursive: false, Token));
        await ExpectRefusedAsync("libs/sub", () => ops.UpdateSubmodulesAsync([], initialize: true, recursive: true, Token));
        await ExpectRefusedAsync("libs/sub", () => ops.RemoveSubmoduleAsync("libs/sub", force: false, Token));
        await ExpectRefusedAsync("libs/sub", () => ops.RemoveSubmoduleAsync("libs/sub", force: true, Token));
        await ExpectRefusedAsync(
            "linked/sub", () => ops.AddSubmoduleAsync("../sub-source", "linked/sub", null, recursive: true, Token));
        await ExpectRefusedAsync("libs/sub", () => ops.SyncSubmodulesAsync(["libs/sub"], Token));
        await ExpectRefusedAsync("libs/sub", () => ops.SyncSubmodulesAsync([], Token));
        await ExpectRefusedAsync("libs/sub", () => ops.SetSubmoduleUrlAsync("libs/sub", "../other", Token));

        Assert.Equal(outsideBefore, Fixtures.Snapshot(outside));
        Assert.Equal(linkedBefore, Fixtures.Snapshot(linked));
        Assert.Equal(state, await RepoStateAsync(sandbox, repo));
        Assert.False(Path.Exists(Path.Combine(repo, ".git", "modules", "linked")));
    }

    // A folder link inside an initialized submodule's folder (right inside, or two folders down) to a folder outside the
    // repo, with the recorded commit moved: update, discard, remove (forced too), sync and set URL are refused with
    // PathInsideLink naming the link, before git writes there (git would follow it and overwrite or delete the outside files). The outside
    // files, the submodule's checkout, its config, `.gitmodules` entry, gitlink and `modules` folder stay. Once the link
    // is gone the forced remove runs.
    [Theory]
    [InlineData("junc")]
    [InlineData("deep/er/junc")]
    public async Task ALinkInsideASubmoduleIsRefused(string relative)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var ops = FileOps(sandbox, repo);
        var old = await HeadAsync(sandbox, sub);
        await MoveRecordedCommitAsync(sandbox, repo, "sub");
        var outside = Path.Combine(sandbox.Root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "OUTSIDE\n", Token);
        await File.WriteAllTextAsync(Path.Combine(outside, "tracked.txt"), "OUTSIDE\n", Token);
        var link = Path.Combine(sub, Path.Combine(relative.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Fixtures.MakeFolderLink(link, outside);
        var state = await RepoStateAsync(sandbox, repo);
        var outsideBefore = Fixtures.Snapshot(outside);
        var named = "sub/" + relative;

        await ExpectRefusedAsync(named, () => ops.UpdateSubmodulesAsync(["sub"], initialize: false, recursive: false, Token));
        await ExpectRefusedAsync(named, () => ops.DiscardAsync(["sub"], Token));
        await ExpectRefusedAsync(named, () => ops.RemoveSubmoduleAsync("sub", force: false, Token));
        await ExpectRefusedAsync(named, () => ops.RemoveSubmoduleAsync("sub", force: true, Token));
        await ExpectRefusedAsync(named, () => ops.SyncSubmodulesAsync(["sub"], Token));
        await ExpectRefusedAsync(named, () => ops.SyncSubmodulesAsync([], Token));
        await ExpectRefusedAsync(named, () => ops.SetSubmoduleUrlAsync("sub", "../other", Token));

        Assert.Equal(outsideBefore, Fixtures.Snapshot(outside));
        Assert.Equal(old, await HeadAsync(sandbox, sub));
        Assert.Equal("hello\n", await File.ReadAllTextAsync(Path.Combine(sub, "tracked.txt"), Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(state, await RepoStateAsync(sandbox, repo));

        Directory.Delete(link);
        await ops.RemoveSubmoduleAsync("sub", force: true, Token);
        Assert.False(Path.Exists(sub));
        Assert.Equal(outsideBefore, Fixtures.Snapshot(outside));
    }

    // The submodule's folder itself swapped for a link to a folder outside the repo: update, remove (forced too), sync and
    // set URL are refused with PathInsideLink naming the path, before git runs; the folder it points at keeps its entries and the
    // repo's state is unchanged.
    [Fact]
    public async Task ASubmoduleFolderThatIsALinkIsRefused()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var ops = FileOps(sandbox, repo);
        await MoveRecordedCommitAsync(sandbox, repo, "sub");
        var outside = Path.Combine(sandbox.Root, "outside-sub");
        Fixtures.ReplaceWithFolderLink(sub, outside);
        var state = await RepoStateAsync(sandbox, repo);
        var outsideBefore = Fixtures.Snapshot(outside);

        await ExpectRefusedAsync("sub", () => ops.UpdateSubmodulesAsync(["sub"], initialize: false, recursive: false, Token));
        await ExpectRefusedAsync("sub", () => ops.RemoveSubmoduleAsync("sub", force: false, Token));
        await ExpectRefusedAsync("sub", () => ops.RemoveSubmoduleAsync("sub", force: true, Token));
        await ExpectRefusedAsync("sub", () => ops.SyncSubmodulesAsync(["sub"], Token));
        await ExpectRefusedAsync("sub", () => ops.SyncSubmodulesAsync([], Token));
        await ExpectRefusedAsync("sub", () => ops.SetSubmoduleUrlAsync("sub", "../other", Token));

        Assert.Equal(outsideBefore, Fixtures.Snapshot(outside));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(sub));
        Assert.Equal(state, await RepoStateAsync(sandbox, repo));
    }

    // A folder link inside the `modules/<name>` folder remove deletes, to a folder outside the repo with a read-only
    // file: the forced remove is refused with PathInsideLink naming the link, the outside file still there and
    // read-only. Made before the remove, the first check refuses it before git runs (the repo's state unchanged); made
    // when `git rm` starts (a runner that makes it as that git process starts, after the first check), the check right
    // before the delete refuses it: deinit and rm ran, the `modules/<name>` folder and the link stay.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkInsideTheModulesFolderIsRefused(bool whenRmStarts)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var modules = Path.Combine(repo, ".git", "modules", "sub");
        var outside = Path.Combine(sandbox.Root, "outside");
        Directory.CreateDirectory(outside);
        var kept = Path.Combine(outside, "keep.txt");
        await File.WriteAllTextAsync(kept, "OUTSIDE\n", Token);
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        var link = Path.Combine(modules, "junc");
        var runner = sandbox.Runner;
        if (whenRmStarts)
        {
            var made = false;
            runner = new GitRunner(sandbox.Runner.Executable)
            {
                OnCommand = (args, _) =>
                {
                    if (!made && args.Contains("rm"))
                    {
                        made = true;
                        Fixtures.MakeFolderLink(link, outside);
                    }
                },
            };
        }
        else
        {
            Fixtures.MakeFolderLink(link, outside);
        }

        var state = await RepoStateAsync(sandbox, repo);
        var ops = new GitOperations(runner, repo, Fixtures.FileProtocolEnvironment(sandbox.Base));

        var error = await Assert.ThrowsAsync<GitOperationError>(() => ops.RemoveSubmoduleAsync("sub", force: true, Token));
        Assert.Equal(GitOperationErrorKind.PathInsideLink, error.Kind);
        Assert.EndsWith(Path.Combine(".git", "modules", "sub", "junc"), error.Value, StringComparison.Ordinal);
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(kept, Token));
        Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly), "the outside file was made writable");
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        if (whenRmStarts)
        {
            Assert.Empty((await LookupAsync(sandbox, repo, "ls-files", "-s", "--", "sub")).Text); // rm ran
            Assert.True(Directory.Exists(modules));
        }
        else
        {
            Assert.Equal(state, await RepoStateAsync(sandbox, repo));
        }
    }

    // `.gitmodules` URLs are the repo's. An update with init records each one git could run or read as an option (an
    // ext:: URL, an ssh host that is an option, a second value of a name after a good one) as a failure of its path, with
    // Histq's words, before `init` copies it into the config: no URL in the config, no clone, the marker never run; a
    // good sibling in the same call is updated. A sync of an initialized submodule whose `.gitmodules` URL became one is
    // refused before git copies it: the config and the submodule's remote keep the old URL. Not in the Mac suite.
    [Fact]
    public async Task GitmodulesUrlsAreCheckedBeforeInitUpdateAndSync()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var lib = await sandbox.MakeRepoAsync("lib");
        var head = await HeadAsync(sandbox, lib);
        var parent = await sandbox.MakeRepoAsync("parent");
        var marker = Fixtures.ShellPath(sandbox.Marker);
        var ext = $"ext::sh -c touch$IFS{marker}";
        var ssh = $"ssh://-oProxyCommand=touch$IFS{marker}/x";
        (string Path, string Url)[] entries = [("good", "../lib"), ("dup", "../lib"), ("evil-ext", ext), ("evil-ssh", ssh)];
        foreach (var (path, url) in entries)
        {
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.path", path], parent);
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.url", url], parent);
            await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{head},{path}"], parent);
        }

        await sandbox.GitAsync(["config", "-f", ".gitmodules", "--add", "submodule.dup.url", ext], parent);
        await sandbox.GitAsync(["add", ".gitmodules"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "add submodules"], parent);
        var ops = FileOps(sandbox, parent);
        static string Refused(string url) =>
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url)).Message;

        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync([], initialize: true, recursive: false, Token));
        Assert.Equal(
            [
                new SubmoduleUpdateFailure.Failure("dup", Refused(ext)),
                new SubmoduleUpdateFailure.Failure("evil-ext", Refused(ext)),
                new SubmoduleUpdateFailure.Failure("evil-ssh", Refused(ssh)),
            ],
            failure.Failures);
        foreach (var path in new[] { "dup", "evil-ext", "evil-ssh" })
        {
            Assert.Equal(1, (await LookupAsync(sandbox, parent, "config", "--get", $"submodule.{path}.url")).ExitCode);
            Assert.False(Path.Exists(Path.Combine(parent, ".git", "modules", path)), path);
            Assert.False(Path.Exists(Path.Combine(parent, path, ".git")), path);
        }

        var good = Path.Combine(parent, "good");
        Assert.Equal(head, await HeadAsync(sandbox, good));
        Assert.False(sandbox.MarkerExists);

        // Sync: `good` is initialized and checked out; its `.gitmodules` URL becomes the ssh one.
        var configUrl = await sandbox.GitAsync(["config", "submodule.good.url"], parent);
        var remoteUrl = await sandbox.GitAsync(["config", "remote.origin.url"], good);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.good.url", ssh], parent);
        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(ssh)),
            await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.SyncSubmodulesAsync(["good"], Token)));
        Assert.Equal(
            SubmoduleOperationErrorKind.InvalidURL,
            (await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.SyncSubmodulesAsync([], Token))).Kind);
        Assert.Equal(configUrl, await sandbox.GitAsync(["config", "submodule.good.url"], parent));
        Assert.Equal(remoteUrl, await sandbox.GitAsync(["config", "remote.origin.url"], good));
        Assert.False(sandbox.MarkerExists);
    }

    // The Mac's rule for a `.gitmodules` URL: what git's own policy allows reaches git. An update with init of submodules
    // whose URLs are `git://` and `http://` ones copies them into the config and runs the clone (with
    // GIT_PROTOCOL_FROM_USER=0, as a fetch), each failure in git's words, not Histq's; a sync of an initialized submodule
    // whose `.gitmodules` URL became an `http://` one writes it into the config and the submodule's remote. Not in the
    // Mac suite.
    [Fact]
    public async Task GitmodulesUrlsGitAllowsReachGitOnInitAndSync()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var head = await HeadAsync(sandbox, source);
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        (string Path, string Url)[] entries =
            [("net-git", "git://example.invalid/x"), ("net-http", "http://example.invalid/x")];
        foreach (var (path, url) in entries)
        {
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.path", path], repo);
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.url", url], repo);
            await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{head},{path}"], repo);
        }

        var fromUser = new List<string?>();
        var runner = new GitRunner(sandbox.Runner.Executable)
        {
            OnCommand = (args, env) =>
            {
                if (args.Contains("update"))
                {
                    lock (fromUser)
                    {
                        fromUser.Add(env.TryGetValue("GIT_PROTOCOL_FROM_USER", out var value) ? value : null);
                    }
                }
            },
        };
        var ops = new GitOperations(runner, repo, (Profile?)null, sandbox.Base);

        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync(["net-git", "net-http"], initialize: true, recursive: false, Token));
        Assert.Equal(["net-git", "net-http"], failure.Failures.Select(entry => entry.Path));
        foreach (var (path, url) in entries)
        {
            Assert.NotEqual(
                new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url)).Message,
                failure.Failures.Single(entry => entry.Path == path).Message);
            Assert.Equal(url, await sandbox.GitAsync(["config", $"submodule.{path}.url"], repo));
        }

        Assert.Equal(["0", "0"], fromUser);

        var http = "http://example.invalid/y";
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.libs/sub.url", http], repo);
        await ops.SyncSubmodulesAsync(["libs/sub"], Token);
        Assert.Equal(http, await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo));
        Assert.Equal(http, await sandbox.GitAsync(["config", "remote.origin.url"], sub));
    }

    // Windows `.gitmodules` URLs (security, a user decision, not on the Mac): every host and drive form below, mixed
    // separators included, is a failure of its path on an update with init, with Histq's words, before `init` copies it
    // into the config (no URL there, no modules folder, no clone), while `good` (`../lib`, which git resolves to a drive
    // path in the config) is cloned; a sync of `good` whose `.gitmodules` URL became one is refused before git copies
    // it (the config and the remote keep theirs), and the relative, https and scp-like URLs are synced. Hosts are
    // `.invalid`, so nothing reaches a server if a check fails.
    [Fact]
    public async Task WindowsHostAndDriveUrlsInGitmodulesNeverReachGit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a drive or host form (the rule runs everywhere).");
        using var sandbox = await Sandbox.CreateAsync();
        var lib = await sandbox.MakeRepoAsync("lib");
        var head = await HeadAsync(sandbox, lib);
        var parent = await sandbox.MakeRepoAsync("parent");
        string[] refusedUrls =
        [
            @"\\host.invalid\share\x",
            "//host.invalid/share/x",
            @"\/host.invalid/share/x",
            @"/\host.invalid\share\x",
            "file://host.invalid/share/x",
            "FILE://host.invalid/share/x",
            "file:////host.invalid/share/x",
            @"file:///\\host.invalid\share\x",
            @"\\?\C:\x",
            @"\\.\pipe\x",
            @"\??\UNC\host.invalid\share\x",
            @"C:\x",
            "C:/x",
            "C:x",
            "/C:/x",
            "file:/C:/x",
            "file:///C:/x",
        ];
        var entries = refusedUrls.Select((url, index) => (Path: $"w{index:D2}", Url: url))
            .Prepend((Path: "good", Url: "../lib"))
            .ToArray();
        foreach (var (path, url) in entries)
        {
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.path", path], parent);
            await sandbox.GitAsync(["config", "-f", ".gitmodules", $"submodule.{path}.url", url], parent);
            await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{head},{path}"], parent);
        }

        await sandbox.GitAsync(["add", ".gitmodules"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "add submodules"], parent);
        var ops = FileOps(sandbox, parent);
        static string Refused(string url) =>
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url)).Message;

        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync([], initialize: true, recursive: false, Token));
        Assert.Equal(
            entries.Skip(1).Select(entry => new SubmoduleUpdateFailure.Failure(entry.Path, Refused(entry.Url))),
            failure.Failures.OrderBy(entry => entry.Path, StringComparer.Ordinal));
        foreach (var (path, _) in entries.Skip(1))
        {
            Assert.Equal(1, (await LookupAsync(sandbox, parent, "config", "--get", $"submodule.{path}.url")).ExitCode);
            Assert.False(Path.Exists(Path.Combine(parent, ".git", "modules", path)), path);
            Assert.False(Path.Exists(Path.Combine(parent, path, ".git")), path);
        }

        var good = Path.Combine(parent, "good");
        Assert.Equal(head, await HeadAsync(sandbox, good));

        // Sync of `good`: each refused URL never reaches its config or remote.
        var configUrl = await sandbox.GitAsync(["config", "submodule.good.url"], parent);
        var remoteUrl = await sandbox.GitAsync(["config", "remote.origin.url"], good);
        foreach (var url in refusedUrls)
        {
            await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.good.url", url], parent);
            Assert.Equal(
                new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(url)),
                await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.SyncSubmodulesAsync(["good"], Token)));
            Assert.Equal(configUrl, await sandbox.GitAsync(["config", "submodule.good.url"], parent));
            Assert.Equal(remoteUrl, await sandbox.GitAsync(["config", "remote.origin.url"], good));
        }

        // Relative, https and scp-like URLs pass and are synced.
        foreach (var url in new[] { "./sub", "../x", "https://example.invalid/x", "git@example.invalid:x" })
        {
            await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.good.url", url], parent);
            await ops.SyncSubmodulesAsync(["good"], Token);
            Assert.NotEqual(configUrl, await sandbox.GitAsync(["config", "submodule.good.url"], parent));
        }

        Assert.Equal("git@example.invalid:x", await sandbox.GitAsync(["config", "remote.origin.url"], good));
    }

    // Windows config URLs (security, not on the Mac): a `./sub` `.gitmodules` URL passes, but `init` resolves it against
    // the superproject's UNC `origin` into a host form in the config, so the update is refused at the config URL check
    // right before the clone: a failure of the path in Histq's words, `submodule update` never started.
    [Fact]
    public async Task WindowsRelativeUrlOfAUncOriginIsRefusedBeforeTheClone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a host form (the rule runs everywhere).");
        using var sandbox = await Sandbox.CreateAsync();
        var lib = await sandbox.MakeRepoAsync("lib");
        var head = await HeadAsync(sandbox, lib);
        var parent = await sandbox.MakeRepoAsync("parent");
        await sandbox.GitAsync(["remote", "add", "origin", "//host.invalid/share/repo"], parent);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.sub.path", "sub"], parent);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.sub.url", "./sub"], parent);
        await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{head},sub"], parent);
        await sandbox.GitAsync(["add", ".gitmodules"], parent);
        await sandbox.GitAsync(["commit", "-q", "-m", "add sub"], parent);
        var started = new List<string[]>();
        var ops = new GitOperations(Recording(sandbox, started), parent, Fixtures.FileProtocolEnvironment(sandbox.Base));

        var failure = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync(["sub"], initialize: true, recursive: false, Token));
        var resolved = await sandbox.GitAsync(["config", "submodule.sub.url"], parent);
        Assert.Equal(GitOperations.WindowsLocalUrlForm.Host, GitOperations.WindowsLocalUrl(resolved));
        Assert.Equal(
            [new SubmoduleUpdateFailure.Failure(
                "sub", new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(resolved)).Message)],
            failure.Failures);
        Assert.Contains(started, args => args.Contains("init"));
        Assert.DoesNotContain(started, args => args.Contains("update"));
        Assert.False(Path.Exists(Path.Combine(parent, ".git", "modules", "sub")));
    }

    // Sync reads only the worktree's `.gitmodules` file. A folder above a submodule (git's pathspec would sync the
    // submodule below, its new ext:: URL unchecked) is refused as no submodule; with the file deleted (not staged, the
    // index's copy naming the ext:: URL) sync does nothing, for every submodule and for a given path. Git never runs,
    // and the config and the submodule's remote keep their URLs. Not in the Mac suite.
    [Fact]
    public async Task SyncRunsNoGitWithoutAGitmodulesFileNorForAFolderAboveASubmodule()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        var started = new List<string[]>();
        var ops = new GitOperations(Recording(sandbox, started), repo, Fixtures.FileProtocolEnvironment(sandbox.Base));
        var configUrl = await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo);
        var remoteUrl = await sandbox.GitAsync(["config", "remote.origin.url"], sub);
        var ext = $"ext::sh -c touch$IFS{Fixtures.ShellPath(sandbox.Marker)}";
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.libs/sub.url", ext], repo);

        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.NotASubmodule, "libs"),
            await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.SyncSubmodulesAsync(["libs"], Token)));
        Assert.DoesNotContain(started, args => args.Contains("sync"));

        await sandbox.GitAsync(["add", ".gitmodules"], repo);
        File.Delete(Path.Combine(repo, ".gitmodules"));
        started.Clear();
        await ops.SyncSubmodulesAsync([], Token);
        Assert.Equal(configUrl, await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo));
        Assert.Equal(remoteUrl, await sandbox.GitAsync(["config", "remote.origin.url"], sub));
        Assert.Empty(started);
        await ops.SyncSubmodulesAsync(["libs/sub"], Token);
        Assert.Empty(started);

        Assert.Equal(configUrl, await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo));
        Assert.Equal(remoteUrl, await sandbox.GitAsync(["config", "remote.origin.url"], sub));
        Assert.False(sandbox.MarkerExists);
    }

    // An update checks the URL git takes, only when git takes one. A discard back to a commit the submodule has runs no
    // fetch, so its `.gitmodules` URL (an ext:: one) is not read; nor is it by an update with init, the submodule being
    // initialized already (its config URL stays, no fetch, the marker never run). An update that must fetch, the
    // submodule's remote set to an ext:: URL (as a sync of a nested level may have left it), and one that must clone,
    // the config's URL set to one, are each a failure of the path with Histq's words, before git fetches or clones.
    // Not in the Mac suite.
    [Fact]
    public async Task UpdateChecksTheUrlGitFetchesOrClonesFromOnlyThen()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "libs/sub", repo);
        var recorded = await HeadAsync(sandbox, sub);
        var started = new List<string[]>();
        var ops = new GitOperations(Recording(sandbox, started), repo, Fixtures.FileProtocolEnvironment(sandbox.Base));
        var ext = $"ext::sh -c touch$IFS{Fixtures.ShellPath(sandbox.Marker)}";
        var refused = new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidURL, DisplayText.Sanitize(ext)).Message;

        // Discard of a moved submodule whose commit is there: no fetch, the bad `.gitmodules` URL never read.
        var configUrl = await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.libs/sub.url", ext], repo);
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "moved"], sub);
        await ops.DiscardAsync(["libs/sub"], Token);
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));
        // An update with init of the initialized submodule: the `.gitmodules` URL is not checked nor copied.
        await ops.UpdateSubmodulesAsync(["libs/sub"], initialize: true, recursive: false, Token);
        Assert.Equal(configUrl, await sandbox.GitAsync(["config", "submodule.libs/sub.url"], repo));
        Assert.DoesNotContain(started, args => args.Contains("fetch"));
        Assert.False(sandbox.MarkerExists);
        await sandbox.GitAsync(["checkout", "-q", "--", ".gitmodules"], repo);

        // A commit the submodule lacks, its remote an ext:: URL: refused before the fetch.
        await File.WriteAllTextAsync(Path.Combine(source, "tracked.txt"), "two\n", Token);
        await sandbox.GitAsync(["commit", "-q", "-a", "-m", "two"], source);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{await HeadAsync(sandbox, source)},libs/sub"], repo);
        await sandbox.GitAsync(["config", "remote.origin.url", ext], sub);
        started.Clear();
        var fetch = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync(["libs/sub"], initialize: false, recursive: false, Token));
        Assert.Equal([new SubmoduleUpdateFailure.Failure("libs/sub", refused)], fetch.Failures);
        Assert.DoesNotContain(started, args => args.Contains("fetch"));
        Assert.Equal(recorded, await HeadAsync(sandbox, sub));

        // Never cloned, initialized with an ext:: URL in the config: refused before the clone.
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.fresh.path", "fresh"], repo);
        await sandbox.GitAsync(["config", "-f", ".gitmodules", "submodule.fresh.url", "../sub-source"], repo);
        await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"160000,{recorded},fresh"], repo);
        await sandbox.GitAsync(["config", "submodule.fresh.url", ext], repo);
        started.Clear();
        var clone = await Assert.ThrowsAsync<SubmoduleUpdateFailure>(
            () => ops.UpdateSubmodulesAsync(["fresh"], initialize: false, recursive: false, Token));
        Assert.Equal([new SubmoduleUpdateFailure.Failure("fresh", refused)], clone.Failures);
        Assert.DoesNotContain(started, args => args.Contains("update"));
        Assert.False(Path.Exists(Path.Combine(repo, ".git", "modules", "fresh")));
        Assert.False(sandbox.MarkerExists);
    }

    // A folder link made inside the submodule's folder once `deinit` cleared it (a runner that makes it when that git
    // process has exited, before Histq goes on): the forced remove is refused with PathInsideLink naming the link before
    // `git rm`; the gitlink stays, the outside folder keeps its entries. Not in the Mac suite.
    [Fact]
    public async Task ALinkMadeInASubmoduleWhileDeinitRunsIsRefusedBeforeRm()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super-deinit");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var outside = Path.Combine(sandbox.Root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "keep.txt"), "OUTSIDE\n", Token);
        var outsideBefore = Fixtures.Snapshot(outside);
        var link = Path.Combine(sub, "junc");
        using var after = new AfterExitOf("deinit", sandbox, repo, () => Fixtures.MakeFolderLink(link, outside));
        var ops = new GitOperations(after.Runner, repo, Fixtures.FileProtocolEnvironment(sandbox.Base));

        await ExpectRefusedAsync("sub/junc", () => ops.RemoveSubmoduleAsync("sub", force: true, Token));
        Assert.StartsWith("160000 ", await sandbox.GitAsync(["ls-files", "-s", "--", "sub"], repo), StringComparison.Ordinal);
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(outsideBefore, Fixtures.Snapshot(outside));
    }

    // The `modules` folder swapped for a link to a folder outside the git folder once `git rm` ran (before Histq goes
    // on): the forced remove is refused before the delete (InvalidName, ModulesFolder checked again), the git folder
    // outside left whole. Not in the Mac suite.
    [Fact]
    public async Task AModulesFolderThatBecomesALinkIsRefusedBeforeTheDelete()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super-rm");
        await sandbox.AddSubmoduleAsync(source, "sub", repo);
        var outside = Path.Combine(sandbox.Root, "outside-modules");
        using var after = new AfterExitOf(
            "rm", sandbox, repo, () => Fixtures.ReplaceWithFolderLink(Path.Combine(repo, ".git", "modules"), outside));
        var ops = new GitOperations(after.Runner, repo, Fixtures.FileProtocolEnvironment(sandbox.Base));

        Assert.Equal(
            new SubmoduleOperationError(SubmoduleOperationErrorKind.InvalidName, "sub"),
            await Assert.ThrowsAsync<SubmoduleOperationError>(() => ops.RemoveSubmoduleAsync("sub", force: true, Token)));
        Assert.True(File.Exists(Path.Combine(outside, "sub", "HEAD")));
    }

    /// <summary>A runner that records the arguments of every git process it starts in <paramref name="started"/>.</summary>
    private static GitRunner Recording(Sandbox sandbox, List<string[]> started) =>
        new(new GitExecutable(sandbox.Runner.Executable, GitExecutable.MinimumVersion), rules: PathFlavor.Posix)
        {
            OnCommand = (args, _) =>
            {
                lock (started)
                {
                    started.Add([.. args]);
                }
            },
        };

    /// <summary>A runner that runs <c>act</c> once, when the first git process with the argument <c>argument</c> has
    /// exited in <c>repo</c>, before the operation reads its result. No other test may use a folder of that name.</summary>
    private sealed class AfterExitOf : IDisposable
    {
        private readonly IDisposable _observation;
        private bool _isRunning;
        private bool _isDone;

        public AfterExitOf(string argument, Sandbox sandbox, string repo, Action act)
        {
            // The runner's hook for a started process cannot wait for its exit: on Windows git does not run before.
            Runner = new GitRunner(sandbox.Runner.Executable)
            {
                OnCommand = (args, _) => _isRunning = !_isDone && args.Contains(argument),
            };
            _observation = Fixtures.ObserveProcesses(Path.GetFileName(repo), (_, _, _) =>
            {
                if (_isRunning)
                {
                    (_isRunning, _isDone) = (false, true);
                    act();
                }
            });
        }

        public GitRunner Runner { get; }

        public void Dispose() => _observation.Dispose();
    }

    /// <summary>Records a new commit of the submodule at <paramref name="path"/> in the parent (committed), leaving its
    /// checkout detached on the old one.</summary>
    private static async Task MoveRecordedCommitAsync(Sandbox sandbox, string repo, string path)
    {
        var sub = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
        var old = await HeadAsync(sandbox, sub);
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "moved"], sub);
        var moved = await HeadAsync(sandbox, sub);
        await sandbox.GitAsync(["checkout", "-q", "--detach", old], sub);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{moved},{path}"], repo);
        await sandbox.GitAsync(["commit", "-q", "-m", $"move {path}"], repo);
    }

    /// <summary>What a refused write must leave: the index, <c>.gitmodules</c>, the submodule config of the repo and the
    /// entries of <c>.git/modules</c>.</summary>
    private static async Task<string> RepoStateAsync(Sandbox sandbox, string repo) =>
        string.Join(
            "\n---\n",
            await sandbox.GitAsync(["ls-files", "-s"], repo),
            await File.ReadAllTextAsync(Path.Combine(repo, ".gitmodules"), Token),
            (await LookupAsync(sandbox, repo, "config", "--get-regexp", @"^submodule\.")).Text,
            string.Join('\n', Fixtures.Snapshot(Path.Combine(repo, ".git", "modules"))));

    private static async Task ExpectRefusedAsync(string value, Func<Task> write) =>
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, value),
            await Assert.ThrowsAsync<GitOperationError>(write));
}
