// Security tests for the background fetch environment (auto-fetch): a fetch nobody clicked, in a repo whose
// `.git/config`, hooks and alternates may be hostile, runs none of the commands the repo configures, and only the
// user's own credential helpers. As in GitInvocationTests, every marker case first proves, with the plain (write)
// environment, that its repo does run the marker script. No case touches the network: the "ssh" remotes go through a
// fake ssh (the injected ssh program, GitInvocation.SshToolsOverride) that runs `git upload-pack` on a local folder,
// and the git:// remote is a closed port on the loopback address. Ported from BackgroundFetchTests.swift at 24127bc.
using System.Text;

namespace Histq.Core.Tests;

public sealed class BackgroundFetchTests
{
    private static readonly string[] FetchAll = ["fetch", "--all"];

    /// <summary>Why the cases with the fake ssh do not run on Windows.</summary>
    private const string FakeSshSkip =
        "The fake ssh serves the ssh URL's path as a POSIX folder with git upload-pack; not verified with Git for"
        + " Windows. The behaviour is covered by the Mac run of these tests plus the phase-4 probes of credential fill,"
        + " the hook and the ssh program, not end to end; the phase's VM check fetches over a real sshd.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Transports and fetch-time commands.

    // A repo's remote config does not run a local command during a background fetch.
    [Theory]
    [InlineData("uploadpack")]
    [InlineData("ext")]
    [InlineData("insteadOf")]
    [InlineData("vcs")]
    [InlineData("gitProxy")]
    public async Task RemoteConfigDoesNotRun(string trick)
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows() && trick != "uploadpack",
            "Git for Windows starting an ext:: command, a remote helper looked up on PATH or core.gitProxy that is a"
            + " #!/bin/sh script is not verified; the uploadpack case runs there.");
        await ExpectFetchRunsNothingAsync(fetchSucceeds: false, async sandbox =>
        {
            var repo = await sandbox.MakeRepoAsync("repo");
            var source = await sandbox.MakeRepoAsync("source");
            var evil = sandbox.EvilCommand;
            (string Key, string Value)[] config = trick switch
            {
                // A file:// remote runs `uploadpack` on this machine.
                "uploadpack" =>
                [
                    ("remote.origin.url", FileUrl(source)), ("remote.origin.uploadpack", evil),
                    ("protocol.file.allow", "always"),
                ],
                "ext" => [("remote.origin.url", $"ext::{evil}"), ("protocol.ext.allow", "always")],
                // An innocent looking URL that the repo rewrites to an ext:: command.
                "insteadOf" =>
                [
                    ("remote.origin.url", "histq-test:repo"), ($"url.ext::{evil}.insteadOf", "histq-test:repo"),
                    ("protocol.ext.allow", "always"),
                ],
                // `git-remote-evil` is in the fake bin folder on PATH.
                "vcs" => [("remote.origin.url", "anything"), ("remote.origin.vcs", "evil")],
                // A closed port on the loopback address: without the proxy the connection is refused at once.
                _ => [("remote.origin.url", "git://127.0.0.1:1/repo"), ("core.gitProxy", evil)],
            };
            foreach (var (key, value) in config)
            {
                await sandbox.GitAsync(["config", key, value], repo);
            }

            return repo;
        });
    }

    // A reference-transaction hook does not run while a background fetch updates refs over ssh.
    [Fact]
    public async Task ReferenceTransactionHookDoesNotRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), FakeSshSkip);
        await ExpectFetchRunsNothingAsync(fetchSucceeds: true, async sandbox =>
        {
            var repo = await MakeRepoWithSshRemoteAsync(sandbox);
            // Written after the setup, whose own commits would run it.
            Fixtures.WriteScript(
                $"touch '{Fixtures.ShellPath(sandbox.Marker)}'", Path.Combine(repo, ".git", "hooks", "reference-transaction"));
            return repo;
        });
    }

    // A background fetch turns off every hook in the config, the user's too; the repo's keep the token away. Git 2.54
    // and later run them, whatever core.hooksPath says. (A fetch with git: tests/git_env.rs of the core.)
    [Fact]
    public async Task ConfigHooksAreOff()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var global = Path.Combine(sandbox.Root, "home", ".gitconfig");
        await File.WriteAllTextAsync(global, "[hook \"mine\"]\n\tcommand = true\n\tevent = pre-push\n", Token);
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_GLOBAL"] = global,
        };
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["config", "hook.evil.command", sandbox.EvilCommand], repo);
        await sandbox.GitAsync(["config", "hook.evil.event", "reference-transaction"], repo);
        await sandbox.GitAsync(["config", "hook.evil.enabled", "true"], repo);
        var entries = GitInvocationTests.ConfigEntries(await EnvironmentAsync(@base, sandbox, repo));
        Assert.Equal(
            ["hook.evil.enabled=false", "hook.mine.enabled=false"],
            entries.Where(entry => entry.StartsWith("hook.", StringComparison.Ordinal)).Order(StringComparer.Ordinal));

        await sandbox.GitAsync(["remote", "add", "origin", "https://ghe.histq.invalid/o/r.git"], repo);
        var decision = await GitInvocation.NetworkTokenAsync(
            new GitInvocation.NetworkTarget.Fetch(["origin"]),
            [new GitCredential(HostingKind.GitHub, "ghe.histq.invalid", "octo", "test-token")], @base, sandbox.Runner,
            repo, Token);
        Assert.Equal(
            new GitInvocation.TokenDecision.RepoNetworkConfig(
                ["hook.evil.command", "hook.evil.event", "hook.evil.enabled"]),
            decision);
    }

    // A repo's core.alternateRefsCommand does not run for its alternates during a background fetch.
    [Fact]
    public async Task AlternateRefsCommandDoesNotRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), FakeSshSkip);
        await ExpectFetchRunsNothingAsync(fetchSucceeds: true, async sandbox =>
        {
            var repo = await MakeRepoWithSshRemoteAsync(sandbox);
            var alternate = await sandbox.MakeRepoAsync("alternate");
            await File.WriteAllTextAsync(
                Path.Combine(repo, ".git", "objects", "info", "alternates"), Path.Combine(alternate, ".git", "objects"),
                Token);
            await sandbox.GitAsync(["config", "core.alternateRefsCommand", sandbox.EvilCommand], repo);
            return repo;
        });
    }

    // The background fetch's ssh gives up on a dead host and keeps the profile's options.
    [Fact]
    public async Task SshCommandHasTimeouts()
    {
        // No ssh found: the command runs the plain `ssh`, as on the Mac.
        GitInvocation.SshToolsOverride.Value = new SshTools(null, null, null);
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var env = await EnvironmentAsync(sandbox.Base, sandbox, repo);
        Assert.Equal(
            "ssh -o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=2",
            env["GIT_SSH_COMMAND"]);
    }

    // Repo network config.

    // A repo with its own http or proxy config is not fetched in the background.
    [Theory]
    [InlineData("http.proxy")]
    [InlineData("urlSSLVerify")]
    [InlineData("remoteProxy")]
    [InlineData("includedValueless")]
    public async Task RepoNetworkConfigSkipsFetch(string trick)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        // A repo-local helper too: the fetch is skipped before anything, this helper included, could run.
        await sandbox.GitAsync(["config", "credential.helper", $"!'{sandbox.EvilCommand}'"], repo);
        string expected;
        switch (trick)
        {
            case "http.proxy":
                await sandbox.GitAsync(["config", "http.proxy", "http://127.0.0.1:1"], repo);
                expected = "http.proxy";
                break;
            case "urlSSLVerify":
                await sandbox.GitAsync(["config", "http.https://example.invalid.sslVerify", "false"], repo);
                expected = "http.https://example.invalid.sslverify";
                break;
            case "remoteProxy":
                await sandbox.GitAsync(["config", "remote.origin.proxy", "http://127.0.0.1:1"], repo);
                expected = "remote.origin.proxy";
                break;
            default:
                // A file the repo includes has the repo's scope; a valueless key counts too.
                var included = Path.Combine(sandbox.Root, "included.config");
                await File.WriteAllTextAsync(included, "[http]\n\tsslVerify\n", Token);
                await sandbox.GitAsync(["config", "include.path", Fixtures.ShellPath(included)], repo);
                expected = "http.sslverify";
                break;
        }

        var error = await Assert.ThrowsAsync<GitInvocation.BackgroundFetchError>(() =>
            GitOperations.BackgroundFetchAllAsync(
                true, GitInvocationTests.TestProfile, sandbox.Base, sandbox.Runner, repo, GitInvocationTests.Credentials,
                ct: Token));
        Assert.Equal(new GitInvocation.BackgroundFetchError([expected]), error);
        Assert.False(sandbox.MarkerExists, "the listing ran the repo's helper");
    }

    // A remote named like a remote group is left out of the background fetch; the repo's other remotes are not.
    [Fact]
    public async Task RemoteGroupSkipsThatRemoteOnly()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        // `git fetch origin` would fetch the group's two members, not the remote anyone checked.
        await sandbox.GitAsync(["remote", "add", "origin", "https://example.invalid/repo.git"], repo);
        await sandbox.GitAsync(["config", "remotes.origin", "../b ../a"], repo);
        // A local folder: the background fetch's transport list refuses it, so its fetch fails without the network.
        await sandbox.GitAsync(["remote", "add", "other", Path.Combine(sandbox.Root, "nothing")], repo);
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(() =>
            GitOperations.BackgroundFetchAllAsync(
                true, GitInvocationTests.TestProfile, sandbox.Base, sandbox.Runner, repo,
                timeout: TimeSpan.FromSeconds(30), ct: Token));
        // origin was never run (it would fail too); `other` still was.
        Assert.Equal(["other"], error.Failures.Select(failure => failure.Remote));
    }

    // The user's own global http and proxy config does not stop a background fetch.
    [Fact]
    public async Task GlobalNetworkConfigIsAllowed()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var global = Path.Combine(sandbox.Root, "home", ".gitconfig");
        await File.WriteAllTextAsync(
            global,
            "[http]\n\tproxy = http://127.0.0.1:1\n[http \"https://example.invalid\"]\n\tsslVerify = false\n"
            + "[remote \"origin\"]\n\tproxy = http://127.0.0.1:1\n\n",
            Token);
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_GLOBAL"] = global,
        };
        var repo = await sandbox.MakeRepoAsync("repo");
        var env = await EnvironmentAsync(@base, sandbox, repo);
        Assert.Equal("ssh:https:git", env.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));
    }

    // Credentials.

    // A repo's credential helpers do not run, the user's global helper does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepoCredentialHelpersDoNotRun(bool control)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var good = Path.Combine(sandbox.Root, "good-marker");
        var goodHelper = Path.Combine(sandbox.Root, "bin", "good.sh");
        Fixtures.WriteScript($"touch '{Fixtures.ShellPath(good)}'", goodHelper);
        var helperValue = $"!'{Fixtures.ShellPath(goodHelper)}'";
        var global = Path.Combine(sandbox.Root, "home", ".gitconfig");
        await File.WriteAllTextAsync(global, $"[credential]\n\thelper = {helperValue}\n", Token);
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_GLOBAL"] = global,
        };
        var repo = await sandbox.MakeRepoAsync("repo");
        foreach (var key in new[] { "credential.helper", "credential.https://example.invalid.helper" })
        {
            await sandbox.GitAsync(["config", "--add", key, $"!'{sandbox.EvilCommand}'"], repo);
        }

        Dictionary<string, string> env;
        if (control)
        {
            env = GitInvocation.Environment(GitInvocationTests.TestProfile, @base);
        }
        else
        {
            var helpers = await GitInvocation.CredentialHelpersAsync(
                sandbox.Runner, repo, GitInvocation.Environment(null, @base, GitInvocation.Access.Read([])), Token);
            Assert.Equal([new GitInvocation.ConfigEntry("credential.helper", helperValue)], helpers);
            env = await EnvironmentAsync(@base, sandbox, repo);
        }

        await sandbox.Runner.RunAsync(
            ["credential", "approve"], repo, env,
            Encoding.UTF8.GetBytes("protocol=https\nhost=example.invalid\nusername=u\npassword=p\n\n"),
            TimeSpan.FromSeconds(30), Sandbox.AnyExit, ct: Token);
        Assert.True(File.Exists(good), $"the global helper ran (control: {control})");
        if (control)
        {
            Assert.True(sandbox.MarkerExists, "positive control: the repo's helpers must run with the write env");
        }
        else
        {
            Assert.False(sandbox.MarkerExists, "a repo-local credential helper ran");
        }
    }

    // A repo's core.askPass does not run when git needs a password during a background fetch.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepoAskPassDoesNotRun(bool control)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["config", "core.askPass", sandbox.EvilCommand], repo);
        var env = control
            ? GitInvocation.Environment(GitInvocationTests.TestProfile, sandbox.Base)
            : await EnvironmentAsync(sandbox.Base, sandbox, repo);
        var result = await sandbox.Runner.RunAsync(
            ["credential", "fill"], repo, env, Encoding.UTF8.GetBytes("protocol=https\nhost=example.invalid\n\n"),
            TimeSpan.FromSeconds(30), Sandbox.AnyExit, ct: Token);
        Assert.True(result.ExitCode != 0, "no credential to fill");
        Assert.True(
            sandbox.MarkerExists == control, $"core.askPass ran: {sandbox.MarkerExists} (control: {control})");
    }

    // Remote tags.

    // A background fetch returns the tags of each remote that fetched; a partial failure carries them too.
    [Fact]
    public async Task ReturnsTagsOfFetchedRemotes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), FakeSshSkip);
        using var sandbox = await Sandbox.CreateAsync();
        var @base = WithFakeBin(sandbox);
        var repo = await MakeRepoWithSshRemoteAsync(sandbox);
        var source = Path.Combine(sandbox.Root, "source");
        await sandbox.GitAsync(["tag", "v1"], source);
        await sandbox.GitAsync(["tag", "light/x"], source);
        Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> FetchAllAsync() =>
            GitOperations.BackgroundFetchAllAsync(
                true, GitInvocationTests.TestProfile, @base, sandbox.Runner, repo, timeout: TimeSpan.FromSeconds(30),
                ct: Token);
        Assert.Equal(["origin: light/x v1"], TagNames(await FetchAllAsync()));

        // A local folder: the background fetch's transport list refuses it, so its fetch fails without the network.
        await sandbox.GitAsync(["remote", "add", "other", Path.Combine(sandbox.Root, "nothing")], repo);
        var error = await Assert.ThrowsAsync<RemoteFetchFailure>(FetchAllAsync);
        Assert.Equal(["other"], error.Failures.Select(failure => failure.Remote));
        Assert.Equal(["origin: light/x v1"], TagNames(error.Tags));
    }

    // The on-open tag listing returns each remote's tags (an annotated one at its commit); a repo's http config stops
    // it.
    [Fact]
    public async Task BackgroundRemoteTags()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), FakeSshSkip);
        using var sandbox = await Sandbox.CreateAsync();
        var @base = WithFakeBin(sandbox);
        var repo = await MakeRepoWithSshRemoteAsync(sandbox);
        var source = Path.Combine(sandbox.Root, "source");
        await sandbox.GitAsync(["tag", "-a", "v1", "-m", "v1"], source);
        await sandbox.GitAsync(["tag", "light/x"], source);
        var head = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
        Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> ListTagsAsync() =>
            GitOperations.BackgroundRemoteTagsAsync(GitInvocationTests.TestProfile, @base, sandbox.Runner, repo, ct: Token);
        var listed = await ListTagsAsync();
        Assert.Equal(["origin"], listed.Keys);
        Assert.Equal(
            [$"light/x {head}", $"v1 {head}"],
            listed["origin"].OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"));

        await sandbox.GitAsync(["config", "http.extraHeader", "X-Test: 1"], repo);
        var error = await Assert.ThrowsAsync<GitInvocation.BackgroundFetchError>(ListTagsAsync);
        Assert.Equal(new GitInvocation.BackgroundFetchError(["http.extraheader"]), error);
    }

    // Harness.

    /// <summary>A <c>file://</c> URL git takes for <paramref name="path"/>: <c>file:///C:/...</c> on Windows.</summary>
    private static string FileUrl(string path) =>
        "file://" + (OperatingSystem.IsWindows() ? "/" + Fixtures.ShellPath(path) : path);

    /// <summary>The tag names of each remote, sorted, as <c>remote: a b</c> lines.</summary>
    private static string[] TagNames(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tags) =>
        tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}: {string.Join(" ", pair.Value.Keys.Order(StringComparer.Ordinal))}")
            .ToArray();

    /// <summary>A repo whose <c>origin</c> is <c>ssh://fake.invalid/&lt;source&gt;</c>, a folder with one commit the
    /// repo does not have.</summary>
    private static async Task<string> MakeRepoWithSshRemoteAsync(Sandbox sandbox)
    {
        var source = await sandbox.MakeRepoAsync("source");
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "remote only"], source);
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["remote", "add", "origin", "ssh://fake.invalid" + source], repo);
        return repo;
    }

    /// <summary>
    /// The sandbox's base with a fake bin folder first on PATH: <c>ssh</c> runs the remote's <c>git-upload-pack</c>
    /// command locally (and is the ssh program of the environments built from here on, in this async flow: set in the
    /// caller's body or here, never in an awaited helper), <c>git-remote-evil</c> is the marker script.
    /// </summary>
    private static Dictionary<string, string> WithFakeBin(Sandbox sandbox)
    {
        var fakeBin = Path.Combine(sandbox.Root, "fakebin");
        var ssh = Path.Combine(fakeBin, "ssh");
        Fixtures.WriteScript(
            $"for last; do :; done; exec /bin/sh -c \"'{sandbox.Runner.Executable}' ${{last#git-}}\"", ssh);
        Fixtures.WriteScript(
            $"touch '{Fixtures.ShellPath(sandbox.Marker)}'\nexit 1", Path.Combine(fakeBin, "git-remote-evil"));
        GitInvocation.SshToolsOverride.Value = new SshTools(ssh, null, null);
        return new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["PATH"] = fakeBin + Path.PathSeparator + sandbox.Base.GetValueOrDefault("PATH"),
        };
    }

    /// <summary>
    /// For the control, a fresh repo from <paramref name="build"/> runs the marker on <c>git fetch --all</c> with the
    /// plain (write) environment. Then a fresh repo fetches with the background fetch environment: no marker, and if
    /// <paramref name="fetchSucceeds"/>, no failure with <c>origin/main</c> fetched (else a
    /// <see cref="RemoteFetchFailure"/>).
    /// </summary>
    private static async Task ExpectFetchRunsNothingAsync(bool fetchSucceeds, Func<Sandbox, Task<string>> build)
    {
        foreach (var control in new[] { true, false })
        {
            using var sandbox = await Sandbox.CreateAsync();
            var @base = WithFakeBin(sandbox);
            var repo = await build(sandbox);
            Assert.False(sandbox.MarkerExists, "the setup itself ran the marker");

            if (control)
            {
                var env = GitInvocation.Environment(GitInvocationTests.TestProfile, @base);
                var result = await sandbox.Runner.RunAsync(
                    FetchAll, repo, env, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit, ct: Token);
                Assert.True(sandbox.MarkerExists, $"positive control: the fetch must run the marker ({result.StderrTail})");
                continue;
            }

            Exception? failure = null;
            try
            {
                await GitOperations.BackgroundFetchAllAsync(
                    true, GitInvocationTests.TestProfile, @base, sandbox.Runner, repo, timeout: TimeSpan.FromSeconds(30),
                    ct: Token);
            }
            catch (Exception error)
            {
                failure = error;
            }

            Assert.False(sandbox.MarkerExists, "the background fetch ran the marker");
            if (fetchSucceeds)
            {
                Assert.True(failure is null, $"the background fetch failed: {failure?.Message}");
                var fetched = await sandbox.Runner.RunAsync(
                    ["rev-parse", "--verify", "-q", "refs/remotes/origin/main"], repo, sandbox.Base,
                    allowedExitCodes: [0, 1], ct: Token);
                Assert.True(fetched.ExitCode == 0, "origin/main was not fetched");
            }
            else
            {
                Assert.True(failure is RemoteFetchFailure, $"the blocked remote fetched: {failure?.GetType().Name}");
            }
        }
    }

    /// <summary>The environment <see cref="GitOperations.BackgroundFetchAllAsync"/> gives a remote that gets no token
    /// in <paramref name="repo"/>: the user's own credential helpers listed under a read environment, then
    /// BackgroundFetch with the test profile.</summary>
    private static async Task<Dictionary<string, string>> EnvironmentAsync(
        IReadOnlyDictionary<string, string> @base, Sandbox sandbox, string repo)
    {
        var helpers = await GitInvocation.CredentialHelpersAsync(
            sandbox.Runner, repo, GitInvocation.Environment(null, @base, GitInvocation.Access.Read([])), Token);
        return GitInvocation.Environment(
            GitInvocationTests.TestProfile, @base, GitInvocation.Access.BackgroundFetch(helpers));
    }
}
