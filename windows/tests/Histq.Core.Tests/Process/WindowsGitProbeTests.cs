// Probes of the POSIX git strings on Git for Windows (roadmap "POSIX git strings"), run on the Windows CI runners only:
// (a) security: the read environment's core.hooksPath (GitInvocation.NoHooksPath, NUL on Windows) keeps a repo's hook
// from running, while the same hook does run without it; (b) LC_ALL=C keeps a non-ASCII commit subject and path intact
// through the -z log and status bytes; (c) an empty-valued variable reaches git as set-but-empty (the read environment
// relies on that for its empty GIT_CONFIG_VALUE_n overrides and GIT_ALLOW_PROTOCOL); (d) the write environment's
// GIT_SSH_COMMAND runs the ssh.exe SshTools resolved (Windows' own OpenSSH, else Git's usr/bin one), not one on PATH.
//
// The network gate probes (phase 4 of the M5 plan), each with the real environment of GitInvocation.Environment and
// GIT_ASKPASS pointed at the real histq-askpass.exe (HISTQ_ASKPASS_EXE, built by the CI job; missing fails, never
// skips): (a) the token helper answers `git credential fill` for its own host and port alone; (b) the user's own
// helpers (Git for Windows' system credential.helper=manager) are replayed non-interactively by the background fetch,
// (b1) `credential fill` for an unknown host and (b2) an ls-remote against a local 401 responder, both within 10 s;
// (c) a token-carrying push runs the repo's own pre-push hook without either canary token in its environment; (d) the
// background fetch's GIT_SSH_COMMAND runs the resolved ssh.exe too. Canary tokens are compared in memory only: no
// assertion message, output line or trace holds one.
//
// The M6 push gate: G1 (PublicPushKeepsTokenFromHook) a PushAsync the gate gives no token keeps it from the repo's
// pre-push hook, and a stale lease is refused; G2 (WindowsGitTempProbeTests.WrapperHandlesSpacesAndHooksPath) probe (c)
// with spaces in the temp folder and the repo's path, and the hook in a repo-set core.hooksPath folder. The M6 clone:
// CloneLocalPathWithSpaces, a clone of a local bare repo into a folder whose path holds a space. The M7 interactive
// rebase gate: InteractiveRebaseThroughSequenceEditor, the sequence editor and exec lines through Git for Windows' sh.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Histq.Core.Tests;

[Trait("Category", "WindowsGit")]
public sealed class WindowsGitProbeTests
{
    internal const string WindowsOnly = "A probe of Git for Windows.";

    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    // (a) A hook in .git/hooks runs with the plain environment but not with the read environment.
    [Fact]
    public async Task ReadEnvironmentRunsNoHook()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        var marker = Path.Combine(copy.Folder, "hook-ran");
        Fixtures.WriteScript($"touch '{Fixtures.ShellPath(marker)}'", Path.Combine(repo, ".git", "hooks", "pre-commit"));
        string[] run = ["hook", "run", "--ignore-missing", "pre-commit"];

        // Control: the hook can run at all.
        var plain = await copy.Runner.RunAsync(
            run, repo, copy.Base, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit, ct: Token);
        Assert.True(File.Exists(marker), $"control: the hook did not run (exit {plain.ExitCode}: {plain.StderrTail})");
        File.Delete(marker);

        var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, repo, ct: Token);
        Assert.Equal(GitInvocation.NoHooksPath, ConfigValue(env, "core.hooksPath"));
        var read = await copy.Runner.RunAsync(
            run, repo, env, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit, ct: Token);
        Assert.False(File.Exists(marker), "the read environment ran the hook");
        Assert.True(read.ExitCode == 0, $"exit {read.ExitCode}: {read.StderrTail}");
    }

    // (b) A non-ASCII subject (from stdin) and path (from the file system) come back byte for byte from the -z log and
    // status, and through LogReader and StatusReader.
    [Fact]
    public async Task NonAsciiSubjectAndPathRoundTrip()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = await Fixtures.CopyAsync();
        var repo = Path.Combine(copy.Root, "unicode");
        await copy.GitAsync(["init", "-q", "-b", "main", repo], copy.Root, ct: Token);
        await copy.GitAsync(["config", "user.name", "Histq Probe"], repo, ct: Token);
        await copy.GitAsync(["config", "user.email", "probe@histq.invalid"], repo, ct: Token);
        // CJK, ß and an emoji (a UTF-16 surrogate pair): no decomposed forms, so no normalization can change them.
        const string subject = "提交 Straße 😀";
        const string folder = "日本語";
        const string name = "straße-😀.txt";
        var path = folder + "/" + name;
        Directory.CreateDirectory(Path.Combine(repo, folder));
        await File.WriteAllTextAsync(Path.Combine(repo, folder, name), "one\n", Token);
        await copy.GitAsync(["add", "-A"], repo, ct: Token);
        await copy.GitAsync(["commit", "-q", "-F", "-"], repo, Encoding.UTF8.GetBytes(subject + "\n"), Token);

        var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, repo, ct: Token);
        var log = await copy.Runner.RunAsync(["log", "-z", "-1", "--format=%s"], repo, env, ct: Token);
        Assert.Equal(Encoding.UTF8.GetBytes(subject), log.Stdout.AsSpan().TrimEnd((byte)0).ToArray());
        var files = await copy.Runner.RunAsync(
            ["diff-tree", "-z", "-r", "--root", "--name-only", "--no-commit-id", "HEAD"], repo, env, ct: Token);
        Assert.Equal(Encoding.UTF8.GetBytes(path + "\0"), files.Stdout);
        var commits = await LogReaderTests.AllAsync(LogReader.PagesAsync(copy.Runner, repo, env, ct: Token));
        Assert.Equal(subject, Assert.Single(commits).Subject);

        await File.WriteAllTextAsync(Path.Combine(repo, folder, name), "two\n", Token);
        var status = await copy.Runner.RunAsync(StatusReader.Arguments, repo, env, ct: Token);
        Assert.True(
            status.Stdout.AsSpan().IndexOf(Encoding.UTF8.GetBytes(path + "\0")) >= 0,
            $"status bytes: {Convert.ToHexString(status.Stdout)}");
        var entry = Assert.Single((await StatusReader.ReadAsync(copy.Runner, repo, env, Token)).Entries);
        Assert.Equal(path, entry.Path);
        Assert.Equal(StatusEntryChange.Modified, entry.Worktree);
    }

    // (c) An empty-valued variable survives the process start: git reads GIT_CONFIG_VALUE_n="" as an empty value (exit 0,
    // an empty line), while without the variable it refuses the config (the probe can tell set-but-empty from unset).
    [Fact]
    public async Task EmptyVariableReachesGit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = await Fixtures.CopyAsync();
        var count = int.Parse(copy.Base["GIT_CONFIG_COUNT"], CultureInfo.InvariantCulture);
        var env = new Dictionary<string, string>(copy.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_COUNT"] = (count + 1).ToString(CultureInfo.InvariantCulture),
            [$"GIT_CONFIG_KEY_{count}"] = "histq.probe",
            [$"GIT_CONFIG_VALUE_{count}"] = "",
        };
        string[] get = ["config", "--get", "histq.probe"];

        var result = await copy.Runner.RunAsync(get, copy.Root, env, allowedExitCodes: Sandbox.AnyExit, ct: Token);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}: {result.StderrTail}");
        Assert.Equal("\n", result.Text);

        env.Remove($"GIT_CONFIG_VALUE_{count}");
        var unset = await copy.Runner.RunAsync(get, copy.Root, env, allowedExitCodes: Sandbox.AnyExit, ct: Token);
        Assert.True(unset.ExitCode != 0, "git took a missing GIT_CONFIG_VALUE_n as set");
    }

    // (d) An ssh fetch with the write environment fails (nothing listens on port 1), and git's trace shows it ran the
    // resolved ssh.exe in its C:/ form. Which one the runner has is written to the test output.
    [Fact]
    public async Task SshCommandRunsResolvedSsh()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = await Fixtures.CopyAsync();
        await AssertRunsResolvedSshAsync(copy, GitInvocation.Environment(null, copy.Base, GitInvocation.Access.Write));
    }

    // (d) The same with the background fetch's environment (its ssh options added): it fails without a prompt and runs
    // the resolved ssh.exe.
    [Fact]
    public async Task BackgroundFetchSshCommandRunsResolvedSsh()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        await AssertRunsResolvedSshAsync(
            copy, GitInvocation.Environment(null, copy.Base, GitInvocation.Access.BackgroundFetch([])));
    }

    private static async Task AssertRunsResolvedSshAsync(FixtureCopy copy, Dictionary<string, string> env)
    {
        var ssh = SshTools.Default.Ssh;
        Assert.True(ssh is not null, "no ssh.exe in System32\\OpenSSH or next to git");
        var expected = Fixtures.ShellPath(ssh);
        var systemOpenSsh = expected.EndsWith("/System32/OpenSSH/ssh.exe", StringComparison.OrdinalIgnoreCase);
        Assert.True(
            systemOpenSsh || expected.EndsWith("/usr/bin/ssh.exe", StringComparison.OrdinalIgnoreCase),
            $"resolved ssh: {expected}");
        Output(systemOpenSsh ? $"ssh: Windows OpenSSH ({expected})" : $"ssh: Git for Windows fallback ({expected})");

        env["GIT_TRACE"] = "1";
        var result = await copy.Runner.RunAsync(
            ["ls-remote", "ssh://git@127.0.0.1:1/x"], copy.Root, env, timeout: TimeSpan.FromSeconds(30),
            allowedExitCodes: Sandbox.AnyExit, ct: Token);
        Assert.True(result.ExitCode != 0, "ls-remote to port 1 succeeded");
        var stderr = result.StderrTail;
        var runCommand = stderr.Split('\n').Where(line => line.Contains("run_command", StringComparison.Ordinal)).ToList();
        Assert.True(
            runCommand.Any(line => line.Contains(expected, StringComparison.OrdinalIgnoreCase)),
            $"no run_command line names {expected}:\n{stderr}");
    }

    // (a) `git credential fill` in the token environment answers the seeded credential's username and token for its
    // host and port, and nothing (no password line) for the same address on another port or another host.
    [Fact]
    public async Task TokenHelperAnswersItsHostOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        const int port = 47123;
        var canary = Canary();
        var credential = new GitCredential(HostingKind.GitHub, $"127.0.0.1:{port}", "histq-qa", canary);
        var env = GitInvocation.Environment(
            null, copy.Base, GitInvocation.Access.Network(new GitInvocation.NetworkKind.Fetch()), [credential]);
        Assert.True(env.ContainsKey("HISTQ_GIT_TOKEN_0"), "the credential was not seeded (dropped as unusable)");

        var own = await FillAsync(copy, env, $"127.0.0.1:{port}", TimeSpan.FromSeconds(30));
        Assert.True(own.ExitCode == 0, $"credential fill for its own host: exit {own.ExitCode}: {own.StderrTail}");
        var answer = Fields(own);
        Assert.True(
            answer.GetValueOrDefault("username") == credential.GitUsername,
            "the username line is not the credential's git username");
        Assert.True(answer.GetValueOrDefault("password") == canary, "the password line is not the seeded token");

        foreach (var other in new[] { $"127.0.0.1:{port + 1}", "other.histq.invalid" })
        {
            var result = await FillAsync(copy, env, other, TimeSpan.FromSeconds(30));
            var fields = Fields(result);
            Assert.False(fields.ContainsKey("password"), $"credential fill answered a password for {other}");
            Assert.False(
                result.Text.Contains(canary, StringComparison.Ordinal), $"the token reached the answer for {other}");
        }
    }

    // (b1) The user's own helpers (read from the runner's real system and global config) replayed by the background
    // fetch answer `credential fill` for an unknown host within 10 s, with no username or password. GCM's trace is
    // written to the test output, never asserted on.
    [Fact]
    public async Task BackgroundFetchHelpersFillNothingQuickly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        var (env, trace, _) = await RealBackgroundFetchAsync(copy);
        try
        {
            var clock = Stopwatch.StartNew();
            GitResult result;
            try
            {
                result = await FillAsync(copy, env, "histq-qa.invalid", TimeSpan.FromSeconds(10));
            }
            catch (GitError error) when (error.Kind == GitErrorKind.Timeout)
            {
                Assert.Fail("credential fill with the replayed helpers did not return within 10 s");
                return;
            }

            clock.Stop();
            Output($"credential fill: exit {result.ExitCode} in {clock.ElapsedMilliseconds} ms");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.ElapsedMilliseconds} ms");
            var keys = Fields(result).Keys.ToList();
            Assert.True(
                !keys.Contains("username") && !keys.Contains("password"),
                $"credential fill answered: {string.Join(", ", keys)}");
        }
        finally
        {
            OutputTrace(trace);
        }
    }

    // (b2) An ls-remote over http to a local responder that answers every request 401 (Basic), with the user's helpers
    // replayed non-interactively, fails as Auth within 10 s. Only GIT_ALLOW_PROTOCOL=http and
    // GCM_ALLOW_UNSAFE_REMOTES=true are added by the test, so GCM reaches its interactivity decision. Without any
    // helper in the runner's config (no GCM) only the timing is asserted.
    [Fact]
    public async Task BackgroundFetchUnauthorizedFailsAsAuthQuickly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        var (env, trace, hasHelpers) = await RealBackgroundFetchAsync(copy);
        env["GIT_ALLOW_PROTOCOL"] = "http";
        env["GCM_ALLOW_UNSAFE_REMOTES"] = "true";
        await using var responder = UnauthorizedResponder.Start();
        try
        {
            var clock = Stopwatch.StartNew();
            GitError? failure = null;
            try
            {
                await copy.Runner.RunAsync(
                    ["ls-remote", $"http://127.0.0.1:{responder.Port}/r.git"], copy.Root, env,
                    timeout: TimeSpan.FromSeconds(10), ct: Token);
            }
            catch (GitError error)
            {
                failure = error;
            }

            clock.Stop();
            Assert.True(failure is not null, "ls-remote against the 401 responder succeeded");
            Output($"ls-remote: {failure.Kind} in {clock.ElapsedMilliseconds} ms, {responder.Requests} request(s)");
            Assert.True(failure.Kind != GitErrorKind.Timeout, "ls-remote did not return within 10 s");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.ElapsedMilliseconds} ms");
            if (!hasHelpers)
            {
                Output("no credential helper in the runner's git config (no GCM): only the timing is asserted");
                return;
            }

            Assert.True(
                failure.Kind == GitErrorKind.Auth, $"classified {failure.Kind} (exit {failure.ExitCode}):\n{failure.StderrTail}");
        }
        finally
        {
            OutputTrace(trace);
        }
    }

    // (c) A token-carrying push (Network(Push), the core's pre-push wrapper in a HooksFolder) to a local bare repo runs
    // the repo's own pre-push hook, whose whole environment holds neither canary token (the GitHub-style one in
    // HISTQ_GIT_TOKEN_n, the Azure DevOps one in a GIT_CONFIG_VALUE_n header), no HISTQ_GIT_* variable, and the write
    // environment's GIT_CONFIG_COUNT. Only GIT_ALLOW_PROTOCOL=file is added by the test.
    [Fact]
    public async Task PushHookSeesNoToken()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        await AssertWrappedPushHidesTokensAsync(copy, copy.Base, repo, Path.Combine(repo, ".git", "hooks", "pre-push"));
    }

    // G1 (M6 push gate): a push the gate gives no token (origin a local bare repo: OtherUrl, while the same credentials
    // attach for https URLs on their own hosts, so the checks below can fail) runs through PushAsync with the plain
    // write environment: the remote ref moves, the repo's own pre-push hook runs and its whole environment holds neither
    // canary token and no HISTQ_GIT_* variable; once the origin moved (a raw push from a second clone), a push leased on
    // the old sha is refused as NonFastForward and the origin's ref stays.
    [Fact]
    public async Task PublicPushKeepsTokenFromHook()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        RequireAskPass();
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        var origin = copy.Repo("graph-origin.git");
        var dump = Path.Combine(copy.Folder, "hook-env");
        var marker = Path.Combine(copy.Folder, "hook-ran");
        Fixtures.WriteScript(
            $"env > '{Fixtures.ShellPath(dump)}'\ntouch '{Fixtures.ShellPath(marker)}'\nexit 0",
            Path.Combine(repo, ".git", "hooks", "pre-push"));

        var github = Canary();
        var azure = Canary();
        GitCredential[] credentials =
        [
            new(HostingKind.GitHub, "github.com", "histq-qa", github),
            new(HostingKind.AzureDevOps, AzureDevOpsClient.Host, "histq-qa", azure),
        ];
        var ops = new GitOperations(copy.Runner, repo, null, copy.Base, credentials: credentials);

        // Not vacuous: the push to origin is withheld, while each credential attaches for an https URL on its own host
        // (other remotes of the same repo; nothing is fetched or pushed there).
        await copy.GitAsync(["remote", "add", "hosted", "https://github.com/histq-qa/probe.git"], repo, ct: Token);
        await copy.GitAsync(
            ["remote", "add", "hosted-azure", $"https://{AzureDevOpsClient.Host}/histq-qa/probe/_git/probe"], repo,
            ct: Token);
        var decision = await GitInvocation.NetworkTokenAsync(
            new GitInvocation.NetworkTarget.Push("origin"), credentials, copy.Base, copy.Runner, repo, Token);
        Output($"gate decision for the push to origin: {decision.GetType().Name}");
        Assert.True(
            decision is GitInvocation.TokenDecision.OtherUrl,
            $"the push to origin got {decision.GetType().Name}, not OtherUrl");
        foreach (var (remote, canary, label) in new[] { ("hosted", github, "GitHub-style"), ("hosted-azure", azure, "Azure DevOps") })
        {
            var control = await GitInvocation.NetworkTokenAsync(
                new GitInvocation.NetworkTarget.Push(remote), credentials, copy.Base, copy.Runner, repo, Token);
            Assert.True(
                control is GitInvocation.TokenDecision.Attach attach
                && attach.Credentials.Any(credential => credential.Token == canary),
                $"control: the {label} credential does not attach for its https URL ({control.GetType().Name})");
        }

        var before = await copy.GitAsync(["rev-parse", "refs/heads/main"], origin, ct: Token);
        var local = await copy.GitAsync(["commit-tree", "-p", "main", "-m", "g1 push", "main^{tree}"], repo, ct: Token);
        await copy.GitAsync(["update-ref", "refs/heads/main", local], repo, ct: Token);
        Assert.NotEqual(before, local);

        await ops.PushAsync("main", "origin", ct: Token);
        Assert.Equal(local, await copy.GitAsync(["rev-parse", "refs/heads/main"], origin, ct: Token));
        Assert.True(File.Exists(marker), "the repo's pre-push hook did not run");
        Assert.True(File.Exists(dump), "the hook wrote no env dump");
        AssertNoToken(await File.ReadAllTextAsync(dump, Token), github, azure);

        // Someone else moves origin's main (a raw push from a second clone), and main here is rewritten.
        var second = Path.Combine(copy.Folder, "second");
        await copy.GitAsync(["clone", "-q", origin, second], copy.Root, ct: Token);
        await copy.GitAsync(["config", "user.name", "Histq Probe"], second, ct: Token);
        await copy.GitAsync(["config", "user.email", "probe@histq.invalid"], second, ct: Token);
        var moved = await copy.GitAsync(
            ["commit-tree", "-p", "origin/main", "-m", "pushed elsewhere", "origin/main^{tree}"], second, ct: Token);
        await copy.GitAsync(["push", "-q", "origin", $"{moved}:refs/heads/main"], second, ct: Token);
        Assert.Equal(moved, await copy.GitAsync(["rev-parse", "refs/heads/main"], origin, ct: Token));
        var rewritten = await copy.GitAsync(["commit-tree", "-p", local, "-m", "rewritten", "main^{tree}"], repo, ct: Token);
        await copy.GitAsync(["update-ref", "refs/heads/main", rewritten], repo, ct: Token);

        var refused = await Assert.ThrowsAsync<GitError>(() =>
            ops.PushAsync("main", "origin", forceWithLease: local, ct: Token));
        Assert.Equal(GitErrorKind.NonFastForward, refused.Kind);
        Assert.Equal(moved, await copy.GitAsync(["rev-parse", "refs/heads/main"], origin, ct: Token));
    }

    /// <summary>
    /// Probe (c)'s body: <paramref name="hook"/> (the pre-push hook git finds for <paramref name="repo"/>) records its
    /// environment, then a token-carrying push (the GitHub-style and the Azure DevOps canary, the wrapper's hooks folder,
    /// the environments built over <paramref name="base"/>) to a new bare repo in the copy's root runs it: the hook ran,
    /// saw no canary, no <c>HISTQ_GIT_*</c> and the write environment's <c>GIT_CONFIG_COUNT</c>. Returns the wrapper's
    /// hooks folder (removed by then).
    /// </summary>
    internal static async Task<string> AssertWrappedPushHidesTokensAsync(
        FixtureCopy copy, IReadOnlyDictionary<string, string> @base, string repo, string hook)
    {
        var bare = Path.Combine(copy.Root, "push-target.git");
        await copy.GitAsync(["init", "-q", "--bare", bare], copy.Root, ct: Token);
        var dump = Path.Combine(copy.Folder, "hook-env");
        var marker = Path.Combine(copy.Folder, "hook-ran");
        Fixtures.WriteScript(
            $"env > '{Fixtures.ShellPath(dump)}'\ntouch '{Fixtures.ShellPath(marker)}'\nexit 0", hook);

        var github = Canary();
        var azure = Canary();
        GitCredential[] credentials =
        [
            new(HostingKind.GitHub, "github.com", "histq-qa", github),
            new(HostingKind.AzureDevOps, AzureDevOpsClient.Host, "histq-qa", azure),
        ];
        var writeEnv = GitInvocation.Environment(null, @base, GitInvocation.Access.Write);
        var hooks = GitInvocation.HooksFolder();
        try
        {
            // What the core does with the folder in a push that gets the tokens.
            var wrapper = await GitInvocation.RunAsync<HookScript>(
                "git_env.pre_push",
                new()
                {
                    ["credentials"] = credentials.Length,
                    ["platform"] = GitInvocation.Platform(GitInvocation.IgnoresEnvironmentCase),
                    ["folder"] = null,
                },
                copy.Runner, repo, writeEnv, Token);
            await File.WriteAllTextAsync(Path.Combine(hooks, "pre-push"), wrapper.Script, Token);
            var env = GitInvocation.Environment(
                null, @base, GitInvocation.Access.Network(new GitInvocation.NetworkKind.Push(hooks)), credentials);
            // Not vacuous: the push's environment does carry both canaries.
            Assert.True(env.GetValueOrDefault("HISTQ_GIT_TOKEN_0") == github, "the GitHub-style token is not in the push env");
            Assert.True(
                env.Any(pair => pair.Key.StartsWith("GIT_CONFIG_VALUE_", StringComparison.OrdinalIgnoreCase)
                                && pair.Value.Contains(azure, StringComparison.Ordinal)),
                "the Azure DevOps header is not in the push env");
            env["GIT_ALLOW_PROTOCOL"] = "file";

            var url = "file://" + (Fixtures.ShellPath(bare).StartsWith('/') ? "" : "/") + Fixtures.ShellPath(bare);
            var push = await copy.Runner.RunAsync(
                ["push", "--end-of-options", url, "HEAD:refs/heads/probe"], repo, env, timeout: TimeSpan.FromSeconds(30),
                allowedExitCodes: Sandbox.AnyExit, ct: Token);
            Assert.True(push.ExitCode == 0, $"push: exit {push.ExitCode}: {push.StderrTail}");
            Assert.True(File.Exists(marker), "the repo's pre-push hook did not run");
            Assert.True(File.Exists(dump), "the hook wrote no env dump");

            var lines = AssertNoToken(await File.ReadAllTextAsync(dump, Token), github, azure);
            var count = lines.Where(line => line.StartsWith("GIT_CONFIG_COUNT=", StringComparison.Ordinal))
                .Select(line => line["GIT_CONFIG_COUNT=".Length..].TrimEnd('\r'))
                .ToList();
            var expected = writeEnv["GIT_CONFIG_COUNT"];
            Assert.True(
                count.Count == 1 && count[0] == expected,
                $"GIT_CONFIG_COUNT in the hook: {string.Join(", ", count)}; in the write env: {expected}");
        }
        finally
        {
            GitInvocation.RemoveHooksFolder(hooks);
        }

        Assert.False(Directory.Exists(hooks), "the wrapper's hooks folder is still there");
        return hooks;
    }

    private sealed record HookScript(string Script);

    // The core sets no access list on the hook it writes: the folder's must reach it, and nothing of %TEMP%'s.
    [Fact]
    public async Task HookInTheHooksFolderIsTheUsersAlone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var hooks = GitInvocation.HooksFolder();
        try
        {
            Assert.Empty(Directory.GetFileSystemEntries(hooks));
            var hook = Path.Combine(hooks, "pre-push");
            await File.WriteAllTextAsync(hook, "#!/bin/sh\n", Token);
            OwnerOnly.AssertInheritedFile(hook);
        }
        finally
        {
            GitInvocation.RemoveHooksFolder(hooks);
        }
    }

    /// <summary>A hook's env dump holds neither canary and no <c>HISTQ_GIT_*</c> variable; returns its lines.</summary>
    private static string[] AssertNoToken(string text, string github, string azure)
    {
        Assert.False(text.Contains(github, StringComparison.Ordinal), "the GitHub-style token reached the hook");
        Assert.False(text.Contains(azure, StringComparison.Ordinal), "the Azure DevOps token reached the hook");
        var lines = text.Split('\n');
        var histq = lines
            .Where(line => line.StartsWith("HISTQ_GIT_", StringComparison.OrdinalIgnoreCase))
            .Select(line => line.Split('=', 2)[0])
            .ToList();
        Assert.True(histq.Count == 0, $"HISTQ_GIT_* in the hook's env: {string.Join(", ", histq)}");
        return lines;
    }

    /// <summary>
    /// Fails (never skips) on Windows unless <c>HISTQ_ASKPASS_EXE</c> names an existing file, which the network
    /// environments then take as their askpass (the test assembly's module initializer sets it).
    /// </summary>
    internal static void RequireAskPass()
    {
        var path = Environment.GetEnvironmentVariable("HISTQ_ASKPASS_EXE");
        Assert.True(!string.IsNullOrEmpty(path), "HISTQ_ASKPASS_EXE is not set: build Histq.AskPass and export its path");
        Assert.True(File.Exists(path), $"HISTQ_ASKPASS_EXE names no file: {path}");
        Assert.True(GitInvocation.AskPassOverride == path, "the network environments do not use HISTQ_ASKPASS_EXE");
    }

    /// <summary>A fresh canary token (printable ASCII, usable as a token); never printed.</summary>
    internal static string Canary() => $"histq-qa-canary-{Guid.NewGuid():N}";

    /// <summary><c>git credential fill</c> for <c>https://&lt;host&gt;</c> in <paramref name="env"/>, any exit.</summary>
    private static Task<GitResult> FillAsync(
        FixtureCopy copy, IReadOnlyDictionary<string, string> env, string host, TimeSpan timeout) =>
        copy.Runner.RunAsync(
            ["credential", "fill"], copy.Root, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={host}\n\n"),
            timeout, Sandbox.AnyExit, ct: Token);

    /// <summary>The <c>key=value</c> lines of a credential answer (the last of each key).</summary>
    private static Dictionary<string, string> Fields(GitResult result)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in result.Text.Split('\n'))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                fields[line[..equals]] = line[(equals + 1)..].TrimEnd('\r');
            }
        }

        return fields;
    }

    /// <summary>
    /// The background fetch environment built from the real base environment (the runner's own system and global
    /// config, so Git for Windows' credential.helper=manager is seen), its helpers listed by CredentialHelpersAsync,
    /// with GCM_TRACE pointed at a file in the copy's folder (returned), and whether there is any helper. The helpers
    /// are written to the test output.
    /// </summary>
    private static async Task<(Dictionary<string, string> Env, string Trace, bool HasHelpers)> RealBackgroundFetchAsync(
        FixtureCopy copy)
    {
        var @base = GitInvocation.BaseEnvironment(gitExecutable: copy.Runner.Executable);
        var readEnv = GitInvocation.Environment(null, @base, GitInvocation.Access.Read([]));
        var helpers = await GitInvocation.CredentialHelpersAsync(copy.Runner, copy.Root, readEnv, Token);
        Output(helpers.Count == 0
            ? "credential helpers: none"
            : "credential helpers: " + string.Join("; ", helpers.Select(entry => $"{entry.Key}={entry.Value}")));
        var env = GitInvocation.Environment(null, @base, GitInvocation.Access.BackgroundFetch(helpers));
        Assert.True(env["GIT_ASKPASS"] == GitInvocation.AskPassOverride, "GIT_ASKPASS is not HISTQ_ASKPASS_EXE");
        var trace = Path.Combine(copy.Folder, "gcm-trace.txt");
        env["GCM_TRACE"] = trace;
        return (env, trace, helpers.Count > 0);
    }

    /// <summary>Writes GCM's trace (no secret in it) to the test output; never parsed.</summary>
    private static void OutputTrace(string trace)
    {
        try
        {
            Output(File.Exists(trace) ? "GCM_TRACE:\n" + File.ReadAllText(trace) : "GCM_TRACE: no file written");
        }
        catch (IOException error)
        {
            Output($"GCM_TRACE: not read ({error.Message})");
        }
    }

    private static void Output(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    /// <summary>
    /// A loopback http responder that answers every request <c>401 Unauthorized</c> with
    /// <c>WWW-Authenticate: Basic realm="histq"</c>, after reading its headers. Dispose it to stop it.
    /// </summary>
    private sealed class UnauthorizedResponder : IAsyncDisposable
    {
        private static readonly byte[] Response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"histq\"\r\nContent-Length: 0\r\n"
            + "Connection: close\r\n\r\n");

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _requests;

        private UnauthorizedResponder(TcpListener listener)
        {
            _listener = listener;
            _loop = Task.Run(() => AcceptAsync(_stop.Token));
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        public static UnauthorizedResponder Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new UnauthorizedResponder(listener);
        }

        private async Task AcceptAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                using (client)
                {
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        var stream = client.GetStream();
                        var buffer = new byte[4096];
                        var request = new List<byte>();
                        while (!EndsHeaders(request))
                        {
                            var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            request.AddRange(buffer.AsSpan(0, read));
                        }

                        Interlocked.Increment(ref _requests);
                        await stream.WriteAsync(Response, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is OperationCanceledException or IOException or SocketException)
                    {
                        // The next connection gets its own answer.
                    }
                }
            }
        }

        private static bool EndsHeaders(List<byte> request)
        {
            for (var i = 3; i < request.Count; i++)
            {
                if (request[i - 3] == '\r' && request[i - 2] == '\n' && request[i - 1] == '\r' && request[i] == '\n')
                {
                    return true;
                }
            }

            return false;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }
    }

    // M6 clone: CloneAsync of a local bare repo (with CloneEnvironmentAsync's environment: a local path gets no token)
    // into a folder whose path holds a space, run in a parent whose path holds one too, hands git's progress lines to
    // the caller and leaves a clean working checkout whose HEAD is the source's; a destination that exists (the clone
    // just made, an empty folder) is refused before git runs and stays as it was.
    [Fact]
    public async Task CloneLocalPathWithSpaces()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var copy = await Fixtures.CopyAsync();
        var origin = copy.Repo("graph-origin.git");
        var parent = Path.Combine(copy.Folder, "clone parent");
        Directory.CreateDirectory(parent);
        var destination = Path.Combine(parent, "clone dir");
        var env = await GitInvocation.CloneEnvironmentAsync(origin, null, copy.Base, [], copy.Runner, Token);
        var lines = new List<string>();

        await GitOperations.CloneAsync(origin, destination, copy.Runner, env, lines.Add, ct: Token);
        Output($"clone progress lines: {lines.Count}");
        Assert.True(lines.Count > 0, "the clone reported no progress line");
        Assert.Contains(lines, line => line.StartsWith("Cloning into", StringComparison.Ordinal));
        var head = await copy.GitAsync(["rev-parse", "HEAD"], origin, ct: Token);
        Assert.Equal(head, await copy.GitAsync(["rev-parse", "HEAD"], destination, ct: Token));
        Assert.Equal("false", await copy.GitAsync(["rev-parse", "--is-bare-repository"], destination, ct: Token));
        Assert.NotEmpty(await copy.GitAsync(["ls-files"], destination, ct: Token));
        Assert.Empty(await copy.GitAsync(["status", "--porcelain"], destination, ct: Token));

        var empty = Path.Combine(parent, "empty dir");
        Directory.CreateDirectory(empty);
        foreach (var existing in new[] { destination, empty })
        {
            lines.Clear();
            await Assert.ThrowsAsync<IOException>(() =>
                GitOperations.CloneAsync(origin, existing, copy.Runner, env, lines.Add, ct: Token));
            Assert.True(lines.Count == 0, $"git ran for the existing {existing}");
        }

        Assert.Equal(head, await copy.GitAsync(["rev-parse", "HEAD"], destination, ct: Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
    }

    // M7 gate: InteractiveRebaseAsync through Git for Windows' sh, with the rebase folders in a %TEMP% folder whose name
    // holds a space and an apostrophe: the sequence editor (`cp '<todo>'`), the exec lines (`'C:/.../git.exe' commit
    // --amend --only -F '<message>'`) and `-c core.editor=true` (no editor runs, GIT_EDITOR unset) give reorder + squash +
    // reword as written, and an `edit` stop leaves done + todo rows equal to the written todo until continue
    // (RebaseTodoTests.AssertSequenceEditorScenarioAsync, which RebaseTodoTests.SequenceEditorScenario also runs off
    // Windows).
    [Fact]
    public async Task InteractiveRebaseThroughSequenceEditor()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var fx = await RebaseTodoTests.Repo.CreateAsync();
        var root = Fixtures.MakeTempDirectory("Histq it's probe");
        try
        {
            Output($"git: {Fixtures.ShellPath(fx.Copy.Runner.Executable)}, rebase folders: {Fixtures.ShellPath(root)}");
            await RebaseTodoTests.AssertSequenceEditorScenarioAsync(fx, root);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    /// <summary>The last command-scope value of <paramref name="key"/> in <paramref name="env"/> (the one git uses).</summary>
    private static string? ConfigValue(IReadOnlyDictionary<string, string> env, string key) =>
        GitInvocationTests.ConfigEntries(env)
            .LastOrDefault(entry => entry.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
}

/// <summary>The tests that move the process's <c>TEMP</c>/<c>TMP</c>, process-wide values: never in parallel with any other.</summary>
[CollectionDefinition(WindowsGitTempProbeTests.Collection, DisableParallelization = true)]
public sealed class WindowsGitTempProbeCollection;

/// <summary>
/// G2 (M6 push gate): probe (c) of <see cref="WindowsGitProbeTests"/> where the pre-push wrapper's paths hold spaces. The
/// wrapper's hooks folder is made under <see cref="Path.GetTempPath"/> (<c>TEMP</c>/<c>TMP</c>, read by HooksFolder),
/// so this class runs alone and puts both back in <c>finally</c>.
/// </summary>
[Trait("Category", "WindowsGit")]
[Collection(Collection)]
public sealed class WindowsGitTempProbeTests
{
    public const string Collection = "Process temp folder";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // With TEMP and TMP pointed at a folder with a space (the wrapper's hooks folder lands there), the repo at a path
    // with a space and a repo-set core.hooksPath folder (with a space) holding the pre-push hook, a token-carrying push
    // runs that hook (not the decoy in .git/hooks) without either canary, any HISTQ_GIT_* or a GIT_CONFIG_COUNT other
    // than the write environment's. A push of an account leaves no hooks folder there, also when git fails.
    [Fact]
    public async Task WrapperHandlesSpacesAndHooksPath()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsGitProbeTests.WindowsOnly);
        WindowsGitProbeTests.RequireAskPass();
        // The copy first: the shared fixture root is built on first use, and must not land in the moved temp folder.
        using var copy = await Fixtures.CopyAsync();
        var temp = Path.GetFullPath(Path.Combine(copy.Folder, "temp with space"));
        Directory.CreateDirectory(temp);
        var repo = Path.Combine(copy.Root, "repo with space");
        await copy.GitAsync(["clone", "-q", copy.Repo("graph"), repo], copy.Root, ct: Token);
        var hooksPath = Path.Combine(copy.Folder, "repo hooks");
        Directory.CreateDirectory(hooksPath);
        await copy.GitAsync(["config", "core.hooksPath", Fixtures.ShellPath(hooksPath)], repo, ct: Token);
        var decoy = Path.Combine(copy.Folder, "decoy-ran");
        Fixtures.WriteScript($"touch '{Fixtures.ShellPath(decoy)}'\nexit 0", Path.Combine(repo, ".git", "hooks", "pre-push"));
        var @base = new Dictionary<string, string>(copy.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["TEMP"] = temp,
            ["TMP"] = temp,
        };

        var savedTemp = Environment.GetEnvironmentVariable("TEMP");
        var savedTmp = Environment.GetEnvironmentVariable("TMP");
        try
        {
            Environment.SetEnvironmentVariable("TEMP", temp);
            Environment.SetEnvironmentVariable("TMP", temp);
            Assert.True(
                Path.GetTempPath().StartsWith(temp, StringComparison.OrdinalIgnoreCase),
                $"the process temp folder did not move: {Path.GetTempPath()}");

            var hooks = await WindowsGitProbeTests.AssertWrappedPushHidesTokensAsync(
                copy, @base, repo, Path.Combine(hooksPath, "pre-push"));
            Assert.True(
                hooks.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && hooks.Contains(' ', StringComparison.Ordinal),
                $"the wrapper's hooks folder is not in the temp folder with a space: {hooks}");
            Assert.False(File.Exists(decoy), "the .git/hooks pre-push ran instead of core.hooksPath's");

            var ops = new GitOperations(
                copy.Runner, repo, null, @base,
                credentials: [new(HostingKind.GitHub, "github.com", "histq-qa", "histq-canary")]);
            await ops.PushAsync("main", "origin", remoteBranch: "probe", ct: Token);
            await Assert.ThrowsAsync<GitError>(() => ops.PushAsync("missing", "origin", ct: Token));

            // Here the gate gives the token, so the core writes its hook into the folder that the host made. Git starts
            // only after that, and finds no such host.
            const string Host = "git.histq.invalid";
            await copy.GitAsync(["remote", "add", "hosted", $"https://{Host}/probe.git"], repo, ct: Token);
            GitCredential[] hosted = [new(HostingKind.GitLab, Host, "histq-qa", "histq-canary")];
            ops = new GitOperations(copy.Runner, repo, null, @base, credentials: hosted);
            Assert.IsType<GitInvocation.TokenDecision.Attach>(await GitInvocation.NetworkTokenAsync(
                new GitInvocation.NetworkTarget.Push("hosted"), hosted, @base, copy.Runner, repo, Token));
            var unknown = await Assert.ThrowsAsync<GitError>(() => ops.PushAsync("main", "hosted", ct: Token));
            Assert.Contains(Host, unknown.StderrTail, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(temp, "Histq")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", savedTemp);
            Environment.SetEnvironmentVariable("TMP", savedTmp);
        }
    }
}
