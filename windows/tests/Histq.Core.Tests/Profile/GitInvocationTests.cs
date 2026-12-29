// Security tests for GitInvocation: the profile reaches git and ssh intact, and an automatic read in a hostile repo
// (its `.git/config`, `.git/info/attributes`, hooks, submodules) runs none of the commands the repo configures. Every
// marker case first proves, with the plain (write) environment, that its repo does run the marker script, so a passing
// guard means the override works, not that the fixture never fires. The read environment cache must never return
// drivers that are out of date. Account tokens reach only the network environments, whose askpass never prompts. Ported
// from GitInvocationTests.swift at 6fa6d40 and 24127bc (the terminal cases come with the terminal; the GitOperations
// halves are in NetworkTokenTests, e.g. NetworkTokenTests.TokenOnlyInNetworkEnvironmentsOperations).
using System.Globalization;
using System.Text;

namespace Histq.Core.Tests;

public sealed class GitInvocationTests
{
    internal static readonly Profile TestProfile =
        new("Work", "#E5B13A", new ProfileIdentity("Profile Person", "profile@histq.invalid"));

    /// <summary>The automatic status read (StatusReader) and the WIP diff (the diff loaders).</summary>
    private static IReadOnlyList<string> StatusRead => StatusReader.Arguments;

    private static readonly string[] WipDiffRead = ["diff", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Profile injection.

    // The profile identity wins over the repo's own user.*, author.* and committer.* config.
    [Fact]
    public async Task ProfileIdentityWinsOverRepoConfig()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["config", "author.name", "Repo Author"], repo);
        await sandbox.GitAsync(["config", "committer.email", "committer@repo.invalid"], repo);

        var plain = GitInvocation.Environment(null, sandbox.Base);
        var repoAuthor = (await sandbox.Runner.RunAsync(["var", "GIT_AUTHOR_IDENT"], repo, plain, ct: Token)).Text;
        Assert.StartsWith("Repo Author <local@histq.invalid> ", repoAuthor, StringComparison.Ordinal);

        var write = GitInvocation.Environment(TestProfile, sandbox.Base);
        var read = await GitInvocation.ReadEnvironmentAsync(TestProfile, sandbox.Base, sandbox.Runner, repo, ct: Token);
        foreach (var env in new[] { write, read })
        {
            foreach (var variable in new[] { "GIT_AUTHOR_IDENT", "GIT_COMMITTER_IDENT" })
            {
                var ident = (await sandbox.Runner.RunAsync(["var", variable], repo, env, ct: Token)).Text;
                Assert.True(
                    ident.StartsWith("Profile Person <profile@histq.invalid> ", StringComparison.Ordinal),
                    $"{variable}: {ident}");
            }
        }
    }

    /// <summary>The identity keys of <paramref name="env"/>'s command-scope config, in order.</summary>
    private static List<string> IdentityEntries(IReadOnlyDictionary<string, string> env) =>
        ConfigEntries(env).Where(entry =>
            new[] { "user.name=", "user.email=", "author.", "committer." }
                .Any(prefix => entry.StartsWith(prefix, StringComparison.Ordinal))).ToList();

    /// <summary>The credential helper that git gets for the credential number <paramref name="n"/>.</summary>
    internal static string TokenHelper(int n) =>
        @"!f() { test ""$1"" = get && printf 'username=%s\npassword=%s\n' "
        + $"\"$HISTQ_GIT_USER_{n}\" \"$HISTQ_GIT_TOKEN_{n}\"; }}; f";

    /// <summary>The command-scope config entries of <paramref name="env"/>, in order, as <c>key=value</c>.</summary>
    internal static List<string> ConfigEntries(IReadOnlyDictionary<string, string> env)
    {
        var count = env.TryGetValue("GIT_CONFIG_COUNT", out var text)
                    && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        return Enumerable.Range(0, count)
            .Select(index => $"{env.GetValueOrDefault($"GIT_CONFIG_KEY_{index}")}={env.GetValueOrDefault($"GIT_CONFIG_VALUE_{index}")}")
            .ToList();
    }

    public static TheoryData<string, string, string[]> IdentityCases => new()
    {
        { "", "", [] },
        { " \t", "\n ", [] },
        { "Profile Person", "", ["user.name=Profile Person", "author.name=Profile Person", "committer.name=Profile Person"] },
        {
            "  ", "profile@histq.invalid",
            ["user.email=profile@histq.invalid", "author.email=profile@histq.invalid", "committer.email=profile@histq.invalid"]
        },
        {
            "Profile Person", "profile@histq.invalid",
            [
                "user.name=Profile Person", "user.email=profile@histq.invalid",
                "author.name=Profile Person", "author.email=profile@histq.invalid",
                "committer.name=Profile Person", "committer.email=profile@histq.invalid",
            ]
        },
    };

    // An empty or blank profile name or email passes no key for it in the write environment.
    [Theory]
    [MemberData(nameof(IdentityCases))]
    public void IdentityConfigSkipsEmptyFields(string name, string email, string[] expected)
    {
        var profile = new Profile("Work", "#E5B13A", new ProfileIdentity(name, email));
        var write = GitInvocation.Environment(profile, new Dictionary<string, string>());
        Assert.Equal(expected, IdentityEntries(write));
    }

    // Git falls back to its own config for what the profile leaves empty, never an empty ident.
    [Fact]
    public async Task EmptyProfileIdentityFallsBackToGitConfig()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        (string Name, string Email, string Ident)[] cases =
        [
            ("", "", "Repo Local <local@histq.invalid> "),
            ("Profile Person", " ", "Profile Person <local@histq.invalid> "),
            ("", "profile@histq.invalid", "Repo Local <profile@histq.invalid> "),
        ];
        foreach (var (name, email, expected) in cases)
        {
            var profile = new Profile("Work", "#E5B13A", new ProfileIdentity(name, email));
            var env = GitInvocation.Environment(profile, sandbox.Base);
            foreach (var variable in new[] { "GIT_AUTHOR_IDENT", "GIT_COMMITTER_IDENT" })
            {
                var ident = (await sandbox.Runner.RunAsync(["var", variable], repo, env, ct: Token)).Text;
                Assert.True(
                    ident.StartsWith(expected, StringComparison.Ordinal), $"{variable} for ({name}, {email}): {ident}");
            }
        }
    }

    // An SSH key path with a space and a single quote reaches ssh as one -i argument.
    [Fact]
    public async Task SshKeyPathIsOneArgument()
    {
        // No ssh found: the command runs the plain `ssh`, which the fake function below replaces.
        GitInvocation.SshToolsOverride.Value = new SshTools(null, null, null);
        using var sandbox = await Sandbox.CreateAsync();
        var keyPath = Path.Combine(sandbox.Root, "my key's dir", "id_ed25519");
        var profile = TestProfile with { Ssh = new ProfileSshKey.KeyFile(keyPath) };
        var env = GitInvocation.Environment(profile, sandbox.Base);
        var command = env["GIT_SSH_COMMAND"];

        // Git runs GIT_SSH_COMMAND through its sh (`sh -c`); a fake `ssh` function prints its argv NUL-separated.
        var shell = new GitRunner(OperatingSystem.IsWindows() ? await Fixtures.BashAsync() : "/bin/sh");
        var output = await shell.RunAsync(
            ["-c", "ssh() { printf '%s\\0' \"$@\"; }\n" + command], sandbox.Root, sandbox.Base,
            timeout: TimeSpan.FromSeconds(10), ct: Token);
        var argv = output.Text.Split('\0')[..^1];
        Assert.Equal(["-o", "BatchMode=yes", "-i", Fixtures.ShellPath(keyPath), "-o", "IdentitiesOnly=yes"], argv);
    }

    // A resolved ssh program whose path has a space and a single quote (`C:/Program Files/...`) runs as one word.
    [Fact]
    public async Task SshProgramPathIsOneArgument()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var program = Path.Combine(sandbox.Root, "Program Files", "Open'SSH", "ssh");
        Fixtures.WriteScript("printf '%s\\0' \"$@\"", program);
        GitInvocation.SshToolsOverride.Value = new SshTools(program, null, null);
        var command = GitInvocation.Environment(null, sandbox.Base)["GIT_SSH_COMMAND"];
        Assert.StartsWith(GitInvocation.ShellQuoted(Fixtures.ShellPath(program)) + " ", command, StringComparison.Ordinal);

        var shell = new GitRunner(OperatingSystem.IsWindows() ? await Fixtures.BashAsync() : "/bin/sh");
        var output = await shell.RunAsync(
            ["-c", command], sandbox.Root, sandbox.Base, timeout: TimeSpan.FromSeconds(10), ct: Token);
        Assert.Equal(["-o", "BatchMode=yes"], output.Text.Split('\0')[..^1]);
    }

    public static TheoryData<string> UncKeyPaths => new()
    {
        @"\\server\share\id_ed25519", "//server/share/id_ed25519", @"\\?\UNC\server\share\id_ed25519",
        @"\\.\pipe\id_ed25519", @"\??\UNC\server\share\id_ed25519", " \\\\server\\share\\id_ed25519",
    };

    // A UNC or device key path (a crafted profiles.json or workspace) never reaches ssh or git, and the run fails
    // rather than switching identity: the SSH command offers no key at all (no -i, no agent, no public key auth) and
    // SSH signing stays on with an empty key, which git refuses. Neither ssh nor ssh-keygen opens a file over SMB.
    [Theory]
    [MemberData(nameof(UncKeyPaths))]
    public void UncKeyPathIsNeverUsed(string path)
    {
        var profile = TestProfile with
        {
            Ssh = new ProfileSshKey.KeyFile(path), Signing = new ProfileSigning.Ssh(path), SignByDefault = true,
        };
        var env = GitInvocation.Environment(profile, new Dictionary<string, string>());

        var ssh = env["GIT_SSH_COMMAND"];
        Assert.Equal(
            GitInvocation.Environment(null, new Dictionary<string, string>())["GIT_SSH_COMMAND"]
            + " -o IdentitiesOnly=yes -o IdentityAgent=none -o PubkeyAuthentication=no", ssh);
        Assert.DoesNotContain(" -i ", ssh, StringComparison.Ordinal);
        Assert.DoesNotContain("server", ssh, StringComparison.Ordinal);
        Assert.DoesNotContain("pipe", ssh, StringComparison.Ordinal);
        var config = ConfigEntries(env);
        Assert.DoesNotContain(config, entry => entry.Contains("server", StringComparison.Ordinal)
                                               || entry.Contains("pipe", StringComparison.Ordinal));
        Assert.Equal("gpg.format=ssh", Assert.Single(config, entry => entry.StartsWith("gpg.format=", StringComparison.Ordinal)));
        Assert.Equal("user.signingKey=", Assert.Single(config, entry => entry.StartsWith("user.signingKey=", StringComparison.Ordinal)));
        Assert.Equal("commit.gpgSign=true", Assert.Single(config, entry => entry.StartsWith("commit.gpgSign=", StringComparison.Ordinal)));
    }

    // An SSH signing key given as a literal (`key::ssh-ed25519 ...`, base64 with `//` in it) is not a path: kept as is.
    [Fact]
    public void SshSigningKeyLiteralIsKept()
    {
        const string literal = "key::ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA//histq";
        var profile = TestProfile with { Signing = new ProfileSigning.Ssh(literal), SignByDefault = true };
        var config = ConfigEntries(GitInvocation.Environment(profile, new Dictionary<string, string>()));
        Assert.Contains("user.signingKey=" + literal, config);
        Assert.Contains("commit.gpgSign=true", config);
    }

    // Terminal environment.

    // The terminal's shell gets none of Histq's variables, git config list, askpass programs or per-drive folders, but
    // gets the profile's identity and key, its type and the user's own variables.
    [Fact]
    public void TerminalEnvironmentDropsHistqVariables()
    {
        GitInvocation.SshToolsOverride.Value = new SshTools(null, null, null);
        var inherited = new Dictionary<string, string>
        {
            ["PATH"] = @"C:\Windows\System32", ["TERM"] = "dumb",
            ["HISTQ_X"] = "histq", ["histq_git_token_0"] = "token-value",
            ["GIT_CONFIG_COUNT"] = "41", ["GIT_CONFIG_KEY_0"] = "core.fsmonitor", ["GIT_CONFIG_VALUE_0"] = "evil-0",
            ["GIT_CONFIG_KEY_40"] = "core.pager", ["GIT_CONFIG_VALUE_40"] = "evil-40",
            ["GIT_CONFIG_PARAMETERS"] = "'alias.st'='!evil'",
            ["GIT_ASKPASS"] = "evil-askpass", ["SSH_ASKPASS"] = "evil-askpass", ["SSH_ASKPASS_REQUIRE"] = "never",
            ["=C:"] = @"C:\evil",
        };
        var profile = TestProfile with { Ssh = new ProfileSshKey.KeyFile("/keys/id_ed25519") };

        var env = GitInvocation.TerminalEnvironment(profile, inherited);

        Assert.DoesNotContain(env, entry => entry.Key.StartsWith("HISTQ_", StringComparison.OrdinalIgnoreCase)
                                            || entry.Key.StartsWith('=') || entry.Value.Contains("evil", StringComparison.Ordinal)
                                            || entry.Value.Contains("token-value", StringComparison.Ordinal));
        foreach (var key in new[] { "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_KEY_40", "GIT_ASKPASS", "SSH_ASKPASS", "SSH_ASKPASS_REQUIRE" })
        {
            Assert.False(env.ContainsKey(key), key);
        }

        Assert.Equal(
            [
                "user.name=Profile Person", "user.email=profile@histq.invalid",
                "author.name=Profile Person", "author.email=profile@histq.invalid",
                "committer.name=Profile Person", "committer.email=profile@histq.invalid", "commit.gpgSign=false",
            ],
            ConfigEntries(env));
        Assert.Equal("ssh -i '/keys/id_ed25519' -o IdentitiesOnly=yes", env["GIT_SSH_COMMAND"]);
        Assert.Equal("xterm-256color", env["TERM"]);
        Assert.Equal("truecolor", env["COLORTERM"]);
        Assert.Equal(@"C:\Windows\System32", env["path"]);
        Assert.False(env.ContainsKey("GIT_TERMINAL_PROMPT"));
        Assert.False(env.ContainsKey("LC_ALL"));
    }

    // Without a profile the terminal adds only its type; a profile with no identity and the SSH agent adds only its
    // "no signing" and keeps the user's own ssh command. The user's variables stay either way.
    [Fact]
    public void TerminalEnvironmentKeepsUserVariables()
    {
        var inherited = new Dictionary<string, string>
        {
            ["PATH"] = @"C:\Windows\System32", ["HOME"] = @"C:\Users\someone", ["GIT_SSH_COMMAND"] = "ssh -v",
        };

        var plain = GitInvocation.TerminalEnvironment(null, inherited);
        Assert.Equal(
            ["COLORTERM", "GIT_SSH_COMMAND", "HOME", "PATH", "TERM"], plain.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(@"C:\Users\someone", plain["HOME"]);

        var blank = TestProfile with { Identity = new ProfileIdentity(" ", "") };
        var env = GitInvocation.TerminalEnvironment(blank, inherited);
        Assert.Equal(["commit.gpgSign=false"], ConfigEntries(env));
        Assert.Equal("ssh -v", env["GIT_SSH_COMMAND"]);
        Assert.Equal(@"C:\Windows\System32", env["PATH"]);
        Assert.Equal(@"C:\Users\someone", env["HOME"]);
    }

    // The terminal's key-file ssh command stays interactive (no BatchMode), and a key path holding `$(` and a backtick
    // reaches ssh as one literal -i argument: git's sh expands nothing in it.
    [Fact]
    public async Task TerminalSshCommandIsInteractiveAndQuoted()
    {
        GitInvocation.SshToolsOverride.Value = new SshTools(null, null, null);
        using var sandbox = await Sandbox.CreateAsync();
        var keyPath = Path.Combine(sandbox.Root, "k $(echo x) `echo y`", "id_ed25519");
        var profile = TestProfile with { Ssh = new ProfileSshKey.KeyFile(keyPath) };
        var command = GitInvocation.TerminalEnvironment(profile, sandbox.Base)["GIT_SSH_COMMAND"];
        Assert.DoesNotContain("BatchMode", command, StringComparison.Ordinal);

        var shell = new GitRunner(OperatingSystem.IsWindows() ? await Fixtures.BashAsync() : "/bin/sh");
        var output = await shell.RunAsync(
            ["-c", "ssh() { printf '%s\\0' \"$@\"; }\n" + command], sandbox.Root, sandbox.Base,
            timeout: TimeSpan.FromSeconds(10), ct: Token);
        Assert.Equal(["-i", Fixtures.ShellPath(keyPath), "-o", "IdentitiesOnly=yes"], output.Text.Split('\0')[..^1]);
    }

    public static TheoryData<string, string> BlankSigningKeys => new()
    {
        { "gpg", "" }, { "gpg", "  " }, { "ssh", "" }, { "ssh", " \n" },
    };

    // A signing method with a blank key and sign-by-default gives git no user.signingKey and no signing.
    [Theory]
    [MemberData(nameof(BlankSigningKeys))]
    public async Task BlankSigningKeyDoesNotSign(string method, string key)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        ProfileSigning signing = method == "gpg" ? new ProfileSigning.Gpg(key) : new ProfileSigning.Ssh(key);
        var profile = TestProfile with { Signing = signing, SignByDefault = true };
        var env = GitInvocation.Environment(profile, sandbox.Base);

        // Exit 1: the key is not set in any scope.
        var signingKey = await sandbox.Runner.RunAsync(
            ["config", "--get", "user.signingKey"], repo, env, allowedExitCodes: [0, 1], ct: Token);
        Assert.True(signingKey.ExitCode == 1, $"user.signingKey: {signingKey.Text}");
        var sign = await sandbox.Runner.RunAsync(["config", "--get", "commit.gpgSign"], repo, env, ct: Token);
        Assert.Equal("false", sign.Text.Trim());
    }

    // Untrusted repo config.

    // A repo's core.fsmonitor hook does not run during a read.
    [Fact]
    public Task FsmonitorHookDoesNotRun() =>
        ExpectReadsRunNothing(
            controls: [_ => ["status"]], reads: [_ => StatusRead],
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", "core.fsmonitor", sandbox.EvilCommand], repo);
                return new Built(repo);
            });

    // A filter driver named by .git/info/attributes does not run on a stat-dirty file during a read.
    [Theory]
    [InlineData("clean", "evil")]
    [InlineData("process", "evil")]
    [InlineData("clean", "́evil.x")]
    public Task FilterDriverDoesNotRun(string variable, string driver) =>
        ExpectReadsRunNothing(
            controls: [_ => ["status"], _ => ["diff"]], reads: [_ => StatusRead, _ => WipDiffRead],
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", $"filter.{driver}.{variable}", sandbox.EvilCommand], repo);
                await File.WriteAllTextAsync(Path.Combine(repo, ".git", "info", "attributes"), $"* filter={driver}\n", Token);
                Sandbox.MakeStatDirty(Path.Combine(repo, "tracked.txt"));
                return new Built(repo);
            });

    // A filter driver without a name, which `* filter=` uses, does not run during a read.
    [Fact]
    public async Task NamelessFilterDriverDoesNotRun()
    {
        static async Task<Built> Build(Sandbox sandbox)
        {
            var repo = await sandbox.MakeRepoAsync("repo");
            await sandbox.GitAsync(["config", "filter..clean", sandbox.EvilCommand], repo);
            await sandbox.GitAsync(["config", "filter..smudge", sandbox.EvilCommand], repo);
            await File.WriteAllTextAsync(Path.Combine(repo, ".git", "info", "attributes"), "* filter=\n", Token);
            Sandbox.MakeStatDirty(Path.Combine(repo, "tracked.txt"));
            return new Built(repo);
        }

        await ExpectReadsRunNothing(
            controls: [_ => ["status"], _ => ["diff"]], reads: [_ => StatusRead, _ => WipDiffRead], build: Build);

        using var sandbox = await Sandbox.CreateAsync();
        var repo = (await Build(sandbox)).Repo;
        foreach (var cache in new[] { null, new ReadEnvironmentCache() })
        {
            var env = await GitInvocation.ReadEnvironmentAsync(
                TestProfile, sandbox.Base, sandbox.Runner, repo, cache, Token);
            // Once for each of the two keys.
            Assert.Equal(
                ["filter..clean=", "filter..smudge=", "filter..process=", "filter..required=false"],
                ConfigEntries(env).Where(entry => entry.StartsWith("filter.", StringComparison.Ordinal)).Distinct());
            foreach (var read in new string[][] { ["status"], ["diff", "--no-ext-diff"] })
            {
                await sandbox.Runner.RunAsync(read, repo, env, timeout: TimeSpan.FromSeconds(30), ct: Token);
                Assert.False(sandbox.MarkerExists, $"`git {read[0]}` ran the marker");
            }
        }
    }

    // A read fails closed when the config names a filter or diff driver that is not valid UTF-8.
    [Theory]
    [InlineData("filter", GitInvocation.ReadSafetyErrorKind.FilterDriverNotUTF8)]
    [InlineData("diff", GitInvocation.ReadSafetyErrorKind.DiffDriverNotUTF8)]
    public async Task NonUTF8DriverFailsClosed(string section, GitInvocation.ReadSafetyErrorKind kind)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        // No environment string can carry this name, so its override cannot be expressed.
        using (var config = new FileStream(Path.Combine(repo, ".git", "config"), FileMode.Append))
        {
            config.Write(Encoding.UTF8.GetBytes($"[{section} \""));
            config.Write([0xFF, 0xFE]);
            config.Write("\"]\n\tx = y\n"u8);
        }

        foreach (var cache in new[] { null, new ReadEnvironmentCache() })
        {
            var error = await Assert.ThrowsAsync<GitInvocation.ReadSafetyError>(() =>
                GitInvocation.ReadEnvironmentAsync(TestProfile, sandbox.Base, sandbox.Runner, repo, cache, Token));
            Assert.Equal(kind, error.Kind);
        }
    }

    // A populated submodule's own clean filter does not run during a read.
    [Fact]
    public Task SubmoduleFilterDoesNotRun() =>
        // The control drops --ignore-submodules=dirty: that flag is the guard here, since the submodule's filters are
        // not configured in the superproject and so are not listed by the read environment.
        ExpectReadsRunNothing(
            controls: [_ => ["status"], _ => ["diff"]], reads: [_ => StatusRead, _ => WipDiffRead],
            build: async sandbox =>
            {
                var source = await sandbox.MakeRepoAsync("sub-source");
                await File.WriteAllTextAsync(Path.Combine(source, ".gitattributes"), "* filter=evil\n", Token);
                await sandbox.GitAsync(["add", ".gitattributes"], source);
                await sandbox.GitAsync(["commit", "-q", "-m", "attributes"], source);
                var repo = await sandbox.MakeRepoAsync("super");
                var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
                await sandbox.GitAsync(["config", "filter.evil.clean", sandbox.EvilCommand], sub);
                Sandbox.MakeStatDirty(Path.Combine(sub, "tracked.txt"));
                return new Built(repo);
            });

    // A repo's gpg.program does not run for a signed stash commit with log.showSignature and format.pretty set.
    [Fact]
    public Task SignatureProgramDoesNotRun()
    {
        Func<Built, IReadOnlyList<string>> show = built => ["show", "--no-ext-diff", "--no-textconv", built.Revs[0]];
        return ExpectReadsRunNothing(
            controls: [_ => ["stash", "list"], show], reads: [_ => ["stash", "list"], show],
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", "log.showSignature", "true"], repo);
                await sandbox.GitAsync(["config", "format.pretty", "format:%G?"], repo);
                await sandbox.GitAsync(["config", "gpg.program", sandbox.EvilCommand], repo);
                var tree = await sandbox.GitAsync(["rev-parse", "HEAD^{tree}"], repo);
                var parent = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
                var commit = string.Join('\n',
                    $"tree {tree}",
                    $"parent {parent}",
                    "author Repo Local <local@histq.invalid> 1700000000 +0000",
                    "committer Repo Local <local@histq.invalid> 1700000000 +0000",
                    "gpgsig -----BEGIN PGP SIGNATURE-----",
                    " iQEzBAABCAAdFiEEZmFrZWZha2VmYWtlZmFrZWZha2U=",
                    " =fake",
                    " -----END PGP SIGNATURE-----",
                    "",
                    "On main: signed stash",
                    "");
                var sha = await sandbox.GitAsync(
                    ["hash-object", "-t", "commit", "-w", "--stdin"], repo, Encoding.UTF8.GetBytes(commit));
                await sandbox.GitAsync(
                    ["update-ref", "--create-reflog", "-m", "On main: signed stash", "refs/stash", sha], repo);
                return new Built(repo, [sha]);
            });
    }

    // A submodule's diff.external does not run when the superproject sets diff.submodule=diff.
    [Fact]
    public Task SubmoduleExternalDiffDoesNotRun()
    {
        Func<Built, IReadOnlyList<string>> show = built => ["show", "--no-ext-diff", "--no-textconv", built.Revs[1]];
        Func<Built, IReadOnlyList<string>> diff =
            built => ["diff", "--no-ext-diff", "--no-textconv", built.Revs[0], built.Revs[1]];
        return ExpectReadsRunNothing(
            controls: [show, diff], reads: [show, diff],
            build: async sandbox =>
            {
                var source = await sandbox.MakeRepoAsync("sub-source");
                var repo = await sandbox.MakeRepoAsync("super");
                var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
                var before = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
                await File.WriteAllTextAsync(Path.Combine(sub, "tracked.txt"), "changed\n", Token);
                await sandbox.GitAsync(["commit", "-q", "-a", "-m", "change"], sub);
                await sandbox.GitAsync(["commit", "-q", "-a", "-m", "bump sub"], repo);
                var after = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
                await sandbox.GitAsync(["config", "diff.submodule", "diff"], repo);
                await sandbox.GitAsync(["config", "diff.external", sandbox.EvilCommand], sub);
                return new Built(repo, [before, after]);
            });
    }

    // A repo's diff.external does not run for a porcelain diff during a read.
    [Fact]
    public Task ExternalDiffDoesNotRun() =>
        // The read omits --no-ext-diff, so the override is the guard (the read then fails: it may).
        ExpectReadsRunNothing(
            controls: [_ => ["diff"]], reads: [_ => ["diff"]], readsMayFail: true,
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", "diff.external", sandbox.EvilCommand], repo);
                await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
                return new Built(repo);
            });

    // A diff driver named by .git/info/attributes does not run during a read.
    [Theory]
    [InlineData("textconv", "evil")]
    [InlineData("command", "evil")]
    [InlineData("textconv", "́evil.x")]
    public Task DiffDriverDoesNotRun(string variable, string driver)
    {
        // The reads omit --no-ext-diff and --no-textconv, so the overrides are the guard (a read may fail).
        Func<Built, IReadOnlyList<string>> show = _ => ["show", "HEAD"];
        List<Func<Built, IReadOnlyList<string>>> controls = [_ => ["diff"]];
        if (variable == "textconv")
        {
            controls.Add(show);
        }

        return ExpectReadsRunNothing(
            controls: [.. controls], reads: [_ => ["diff"], show, _ => ["log", "-p"]], readsMayFail: true,
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", $"diff.{driver}.{variable}", sandbox.EvilCommand], repo);
                await File.WriteAllTextAsync(Path.Combine(repo, ".git", "info", "attributes"), $"* diff={driver}\n", Token);
                await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
                return new Built(repo);
            });
    }

    // A filter driver and a diff driver in the repo config are both disabled by one read environment.
    [Fact]
    public Task FilterAndDiffDriversFromOneListing()
    {
        // Each control fires one driver only: status runs the clean filter on the stat-dirty file, show runs the
        // textconv; the reads omit --no-ext-diff and --no-textconv, so the overrides are the guard.
        Func<Built, IReadOnlyList<string>> show = _ => ["show", "HEAD"];
        return ExpectReadsRunNothing(
            controls: [_ => ["status"], show], reads: [_ => StatusRead, show, _ => ["diff"]], readsMayFail: true,
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                await sandbox.GitAsync(["config", "filter.evilfilter.clean", sandbox.EvilCommand], repo);
                await sandbox.GitAsync(["config", "diff.evildiff.textconv", sandbox.EvilCommand], repo);
                await File.WriteAllTextAsync(
                    Path.Combine(repo, ".git", "info", "attributes"), "* filter=evilfilter diff=evildiff\n", Token);
                Sandbox.MakeStatDirty(Path.Combine(repo, "tracked.txt"));
                return new Built(repo);
            });
    }

    // A partial clone's promisor remote does not fetch a missing blob or branch tip through its uploadpack during a
    // read, with each guard alone too.
    [Theory]
    [InlineData(null)]
    [InlineData("GIT_NO_LAZY_FETCH")]
    [InlineData("GIT_ALLOW_PROTOCOL")]
    public Task LazyFetchDoesNotRun(string? withoutVariable)
    {
        // Each guard alone must hold: without GIT_NO_LAZY_FETCH (as on git < 2.44) the transport block stops the fetch,
        // and without the transport block GIT_NO_LAZY_FETCH does. The repo allows the file protocol itself, which beats
        // a command-scope `protocol.allow=never`. The read fails on the missing objects: it may. The shipped log and
        // ref reads touch the branch whose tip is missing.
        Func<Built, IReadOnlyList<string>> show = built => ["show", "--no-ext-diff", "--no-textconv", built.Revs[0]];
        Func<Built, IReadOnlyList<string>>[] shipped = [_ => LogReader.Arguments, _ => RefReader.Arguments];
        return ExpectReadsRunNothing(
            controls: [show, .. shipped], reads: [show, .. shipped], readsMayFail: true,
            withoutVariable: withoutVariable, guarded: false,
            build: async sandbox =>
            {
                var source = await sandbox.MakeRepoAsync("source");
                await File.WriteAllTextAsync(Path.Combine(source, "remote-only.txt"), "only in the source\n", Token);
                await sandbox.GitAsync(["add", "remote-only.txt"], source);
                await sandbox.GitAsync(["commit", "-q", "-m", "remote only"], source);
                var blob = await sandbox.GitAsync(["rev-parse", "HEAD:remote-only.txt"], source);
                var repo = await sandbox.MakeRepoAsync("repo");
                foreach (var (key, value) in new[]
                         {
                             ("core.repositoryformatversion", "1"), ("extensions.partialClone", "origin"),
                             ("remote.origin.url", Fixtures.ShellPath(source)), ("remote.origin.promisor", "true"),
                             ("remote.origin.uploadpack", sandbox.EvilCommand), ("protocol.file.allow", "always"),
                         })
                {
                    await sandbox.GitAsync(["config", key, value], repo);
                }

                var tree = await sandbox.GitAsync(
                    ["mktree", "--missing"], repo, Encoding.UTF8.GetBytes($"100644 blob {blob}\tremote-only.txt\n"));
                var commit = await sandbox.GitAsync(["commit-tree", "-m", "missing blob", tree], repo);
                // A branch whose tip commit only the source has (`update-ref` would refuse it).
                var sourceHead = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
                await File.WriteAllTextAsync(Path.Combine(repo, ".git", "refs", "heads", "gone"), sourceHead + "\n", Token);
                return new Built(repo, [commit]);
            });
    }

    // A post-index-change hook does not run and the index is not written by a read on a stat-dirty file.
    [Fact]
    public Task IndexIsNotRefreshedByRead() =>
        ExpectReadsRunNothing(
            controls: [_ => ["diff"]], reads: [_ => StatusRead, _ => WipDiffRead],
            build: async sandbox =>
            {
                var repo = await sandbox.MakeRepoAsync("repo");
                Fixtures.WriteScript(
                    $"touch '{Fixtures.ShellPath(sandbox.Marker)}'", Path.Combine(repo, ".git", "hooks", "post-index-change"));
                Sandbox.MakeStatDirty(Path.Combine(repo, "tracked.txt"));
                return new Built(repo);
            });

    // Account tokens: which environments carry them, and the network accesses' no-prompt block.

    /// <summary>
    /// A made-up token (a canary); the tests look for it where it must never be. The hosts are <c>.invalid</c>, so no
    /// real credential can ever answer for them. No assertion prints a value that may hold it: checks compare first,
    /// then report a bool.
    /// </summary>
    internal const string FakeToken = "ghp_HistqFakeToken0123456789";

    internal const string TokenHost = "git.histq.invalid";

    private const string TokenHelperKey = "credential.https://git.histq.invalid.helper";

    internal static readonly GitCredential Credential = new(HostingKind.GitHub, TokenHost, "x-access-token", FakeToken);

    internal static readonly GitCredential[] Credentials = [Credential];

    internal static Profile TokenProfile =>
        TestProfile.WithAccount(new HostingAccount(HostingKind.GitHub, TokenHost, "octo"))
            with { Ssh = new ProfileSshKey.KeyFile("/keys/id_ed25519") };

    private static readonly GitInvocation.Access NetworkFetch =
        GitInvocation.Access.Network(new GitInvocation.NetworkKind.Fetch());

    /// <summary>Whether <paramref name="env"/> has any variable that carries a credential (<c>HISTQ_GIT_TOKEN*</c>, <c>HISTQ_GIT_USER_*</c>).</summary>
    internal static bool HasCredentialVariable(IReadOnlyDictionary<string, string> env) =>
        env.Keys.Any(key => key.StartsWith("HISTQ_GIT_TOKEN", StringComparison.OrdinalIgnoreCase)
                            || key.StartsWith("HISTQ_GIT_USER_", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A user helper in a temp global config (after a reset, so no system helper runs) that touches
    /// <c>user-helper-ran</c> and answers <c>user</c>/<c>user-secret</c>; the base using it, the marker and the helper.
    /// </summary>
    private static (Dictionary<string, string> Base, string Marker, string Helper) BaseWithUserHelper(Sandbox sandbox)
    {
        var marker = Path.Combine(sandbox.Root, "user-helper-ran");
        var script = Path.Combine(sandbox.Root, "bin", "user-helper.sh");
        Fixtures.WriteScript(
            $"touch '{Fixtures.ShellPath(marker)}'\nprintf 'username=user\\npassword=user-secret\\n'", script);
        var helper = $"!'{Fixtures.ShellPath(script)}'";
        var global = Path.Combine(sandbox.Root, "home", ".gitconfig");
        File.WriteAllText(global, $"[credential]\n\thelper =\n\thelper = {helper}\n");
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_GLOBAL"] = global,
        };
        return (@base, marker, helper);
    }

    // Only network environments carry the token, in HISTQ_GIT_TOKEN_0 alone; reads and writes never. (The Mac case's
    // GitOperations half is NetworkTokenTests.TokenOnlyInNetworkEnvironmentsOperations; its terminal half comes with
    // the terminal.)
    [Fact]
    public async Task TokenOnlyInNetworkEnvironments()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var profile = TokenProfile;

        // Stale credential variables in the base (another index, the old single variable) never get through.
        var stale = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer);
        foreach (var key in new[] { "HISTQ_GIT_TOKEN", "HISTQ_GIT_TOKEN_0", "HISTQ_GIT_TOKEN_3", "HISTQ_GIT_USER_0", "HISTQ_GIT_USER_3" })
        {
            stale[key] = "stale-value";
        }

        var network = GitInvocation.Environment(profile, stale, NetworkFetch, Credentials);
        // Compared first, so a failure never prints an environment that holds the token.
        var tokenKeys = network.Where(pair => pair.Value.Contains(FakeToken, StringComparison.Ordinal))
            .Select(pair => pair.Key).ToList();
        var histqKeys = network.Keys.Where(key => key.StartsWith("HISTQ_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToList();
        var username = network.GetValueOrDefault("HISTQ_GIT_USER_0");
        var staleKept = network.Values.Contains("stale-value");
        var staleWrite = HasCredentialVariable(GitInvocation.Environment(profile, stale, GitInvocation.Access.Write));
        var networkEntries = ConfigEntries(network);
        Assert.Equal(["HISTQ_GIT_TOKEN_0"], tokenKeys);
        Assert.Equal(["HISTQ_GIT_TOKEN_0", "HISTQ_GIT_USER_0"], histqKeys);
        Assert.Equal("x-access-token", username);
        Assert.False(staleKept);
        Assert.False(staleWrite);
        Assert.Contains("fetch.bundleURI=", networkEntries);
        Assert.Equal([$"{TokenHelperKey}=", $"{TokenHelperKey}={TokenHelper(0)}"], networkEntries[^2..]);
        var networkKeys = (await sandbox.Runner.RunAsync(
            ["config", "--name-only", "--get-regexp", @"^credential\."], repo, network, ct: Token)).Text;
        Assert.True(networkKeys.Contains(TokenHelperKey, StringComparison.Ordinal), "positive control: git sees the helper");

        (string Name, IReadOnlyDictionary<string, string> Env)[] others =
        [
            ("write", GitInvocation.Environment(profile, sandbox.Base, GitInvocation.Access.Write, Credentials)),
            ("read", GitInvocation.Environment(profile, sandbox.Base, GitInvocation.Access.Read([]), Credentials)),
            ("read in repo", await GitInvocation.ReadEnvironmentAsync(profile, sandbox.Base, sandbox.Runner, repo, ct: Token)),
        ];
        foreach (var (name, env) in others)
        {
            var carries = HasCredentialVariable(env);
            var leaked = env.Values.Any(value => value.Contains(FakeToken, StringComparison.Ordinal));
            var helper = ConfigEntries(env).Any(entry => entry.StartsWith("credential.", StringComparison.Ordinal));
            Assert.False(carries, name);
            Assert.False(leaked, name);
            Assert.False(helper, name);
            // Exit 1: no credential key in any scope.
            var keys = await sandbox.Runner.RunAsync(
                ["config", "--get-regexp", @"^credential\."], repo, env, allowedExitCodes: [0, 1], ct: Token);
            Assert.True(keys.ExitCode == 1, $"{name}: a credential key is set");
        }
    }

    // Windows form: every network access gets an askpass that fails, SSH_ASKPASS_REQUIRE=never and an empty
    // GIT_PROXY_COMMAND; a background fetch also runs the user's helpers non-interactively (GCM_INTERACTIVE and
    // credential.interactive never) and an ssh that gives up. Reads and writes get none of it and keep
    // GIT_ALLOW_PROTOCOL as before the network accesses (empty for a read, unset for a write).
    [Fact]
    public void NetworkAccessesNeverPrompt()
    {
        var @base = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = "/tmp" };
        var helpers = new[] { new GitInvocation.ConfigEntry("credential.helper", "manager") };
        var hooks = Path.Combine(Path.GetTempPath(), "hooks");
        (string Name, GitInvocation.Access Access)[] accesses =
        [
            ("fetch", NetworkFetch),
            ("push", GitInvocation.Access.Network(new GitInvocation.NetworkKind.Push(hooks))),
            ("background", GitInvocation.Access.BackgroundFetch(helpers)),
        ];
        foreach (var (name, access) in accesses)
        {
            var env = GitInvocation.Environment(TokenProfile, @base, access);
            Assert.Equal(GitInvocation.AskPassProgram, env.GetValueOrDefault("GIT_ASKPASS"));
            Assert.Equal(GitInvocation.AskPassProgram, env.GetValueOrDefault("SSH_ASKPASS"));
            Assert.Equal("never", env.GetValueOrDefault("SSH_ASKPASS_REQUIRE"));
            Assert.Equal("", env.GetValueOrDefault("GIT_PROXY_COMMAND"));
            Assert.Equal("0", env.GetValueOrDefault("GIT_TERMINAL_PROMPT"));
            Assert.Contains("-o BatchMode=yes", env["GIT_SSH_COMMAND"], StringComparison.Ordinal);
            var entries = ConfigEntries(env);
            if (name == "background")
            {
                Assert.Equal("never", env.GetValueOrDefault("GCM_INTERACTIVE"));
                Assert.Equal("ssh:https:git", env.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));
                Assert.Contains("-o ConnectTimeout=15", env["GIT_SSH_COMMAND"], StringComparison.Ordinal);
                // The reset, the user's helpers in their order, then never interactive.
                Assert.Equal(["credential.helper=", "credential.helper=manager", "credential.interactive=never"], entries[^3..]);
                Assert.Contains($"core.hooksPath={GitInvocation.NoHooksPath}", entries);
            }
            else
            {
                Assert.Equal("https", env.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));
                Assert.Contains($"core.hooksPath={(name == "push" ? hooks : GitInvocation.NoHooksPath)}", entries);
            }
        }

        string[] networkOnly = ["GIT_ASKPASS", "SSH_ASKPASS", "SSH_ASKPASS_REQUIRE", "GIT_PROXY_COMMAND", "GCM_INTERACTIVE"];
        var read = GitInvocation.Environment(TokenProfile, @base, GitInvocation.Access.Read([]), Credentials);
        var write = GitInvocation.Environment(TokenProfile, @base, GitInvocation.Access.Write, Credentials);
        foreach (var (name, env) in new[] { ("read", read), ("write", write) })
        {
            Assert.False(HasCredentialVariable(env), name);
            Assert.DoesNotContain(networkOnly, env.ContainsKey);
            Assert.DoesNotContain("credential.interactive=never", ConfigEntries(env));
        }

        Assert.Equal("", read.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));
        Assert.False(write.ContainsKey("GIT_ALLOW_PROTOCOL"));
    }

    // Git credential fill gives the token for the profile's host only, runs no other helper, and the token is in no
    // argument.
    [Fact]
    public async Task CredentialFillIsScopedToTheHost()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (@base, userMarker, _) = BaseWithUserHelper(sandbox);
        var trace = Path.Combine(sandbox.Root, "trace.txt");
        var env = GitInvocation.Environment(TokenProfile, @base, NetworkFetch, Credentials);
        // GIT_TRACE logs the argv of every command git runs, the helper's shell included.
        env["GIT_TRACE"] = trace;
        string[] fill = ["credential", "fill"];

        var mine = await sandbox.Runner.RunAsync(
            fill, sandbox.Root, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={TokenHost}\n\n"),
            TimeSpan.FromSeconds(30), ct: Token);
        var user = mine.Text.Contains("username=x-access-token\n", StringComparison.Ordinal);
        var filled = mine.Text.Contains($"password={FakeToken}\n", StringComparison.Ordinal);
        Assert.True(user, "git credential fill did not give the username");
        Assert.True(filled, "git credential fill did not give the token");
        Assert.False(File.Exists(userMarker), "the user's helper ran for the profile's host");
        var traced = await File.ReadAllTextAsync(trace, Token);
        Assert.True(traced.Contains("run_command", StringComparison.Ordinal), "positive control: the trace lists the helper's command");
        var traceHasToken = traced.Contains(FakeToken, StringComparison.Ordinal);
        Assert.False(traceHasToken, "the token is in an argument");

        var other = await sandbox.Runner.RunAsync(
            fill, sandbox.Root, env, "protocol=https\nhost=other.histq.invalid\n\n"u8.ToArray(),
            TimeSpan.FromSeconds(30), Sandbox.AnyExit, ct: Token);
        var otherHasToken = other.Text.Contains(FakeToken, StringComparison.Ordinal)
                            || other.StderrTail.Contains(FakeToken, StringComparison.Ordinal);
        Assert.False(otherHasToken, "another host got the token");
        // A token-carrying command resets every helper: the user's own would run with HISTQ_GIT_TOKEN_0 in its
        // environment (another host is only reached after a redirect; the gate let no other URL through).
        Assert.False(other.Text.Contains("password=", StringComparison.Ordinal), "a helper answered for another host");
        Assert.False(File.Exists(userMarker), "the user's helper ran");
    }

    // A GitLab credential's helper answers the username it was given (oauth2) with its token.
    [Fact]
    public async Task GitLabCredentialAnswersOAuth2()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var credential = new GitCredential(HostingKind.GitLab, TokenHost, "oauth2", FakeToken);
        var env = GitInvocation.Environment(TokenProfile, sandbox.Base, NetworkFetch, [credential]);
        Assert.Equal("oauth2", env.GetValueOrDefault("HISTQ_GIT_USER_0"));
        var fill = await sandbox.Runner.RunAsync(
            ["credential", "fill"], sandbox.Root, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={TokenHost}\n\n"),
            TimeSpan.FromSeconds(30), ct: Token);
        var answered = fill.Text == $"protocol=https\nhost={TokenHost}\nusername=oauth2\npassword={FakeToken}\n";
        Assert.True(answered, "the helper did not answer username=oauth2 with the token");
    }

    // A host that could widen or bend the config key, or a token that could break the helper, adds nothing. A null
    // host or token stands for the good one (so the canary is never in a test name).
    [Theory]
    [InlineData("*.histq.invalid", null)]
    [InlineData("histq.invalid/x", null)]
    [InlineData("user@histq.invalid", null)]
    [InlineData("histq .invalid", null)]
    [InlineData("histq.invalid\n", null)]
    [InlineData(null, "two words")]
    [InlineData(null, "tok\nhost=evil.invalid")]
    [InlineData(null, @"tok\nhost=evil.invalid")]
    [InlineData(null, "")]
    public void UnsafeHostOrTokenAddsNothing(string? host, string? token)
    {
        var credential = new GitCredential(HostingKind.GitHub, host ?? TokenHost, "x-access-token", token ?? FakeToken);
        var env = GitInvocation.Environment(TokenProfile, new Dictionary<string, string>(), NetworkFetch, [credential]);
        var carries = HasCredentialVariable(env);
        var helper = ConfigEntries(env).Any(entry => entry.StartsWith("credential.", StringComparison.Ordinal));
        Assert.False(carries);
        Assert.False(helper);
    }

    // A credential's ToString, its interpolation and a decision that holds it never show its token.
    [Fact]
    public void CredentialDescriptionRedactsToken()
    {
        var decision = new GitInvocation.TokenDecision.Attach(Credentials);
        string[] texts = [Credential.ToString(), $"{Credential}", string.Join(", ", Credentials), decision.ToString()];
        var leaked = texts.Any(text => text.Contains(FakeToken, StringComparison.Ordinal));
        Assert.False(leaked, "a description shows the token");
        Assert.False(Credential.ToString().Contains(FakeToken, StringComparison.Ordinal), "ToString shows the token");
        // Positive control: the credential's own descriptions show it (a record list prints only its type name).
        Assert.True(texts[..3].All(text => text.Contains(TokenHost, StringComparison.Ordinal)), "the host is not shown");
    }

    // The background fetch adds the token helper after its reset and the user's replayed helpers.
    [Fact]
    public async Task BackgroundFetchCarriesTokenHelperLast()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (@base, _, userHelper) = BaseWithUserHelper(sandbox);
        var repo = await sandbox.MakeRepoAsync("repo");
        await sandbox.GitAsync(["remote", "add", "origin", $"https://{TokenHost}/octo/repo.git"], repo);
        // As the background fetch lists them and gives them to a remote the gate let through.
        var helpers = await GitInvocation.CredentialHelpersAsync(
            sandbox.Runner, repo, GitInvocation.Environment(null, @base, GitInvocation.Access.Read([])), Token);
        var access = GitInvocation.Access.BackgroundFetch(helpers);
        var fetchOrigin = new GitInvocation.NetworkTarget.Fetch(["origin"]);
        var decision = await GitInvocation.NetworkTokenAsync(fetchOrigin, Credentials, @base, sandbox.Runner, repo, Token);
        Assert.Equal(new GitInvocation.TokenDecision.Attach(Credentials), decision);

        var env = GitInvocation.Environment(TokenProfile, @base, access, Credentials);
        var entries = ConfigEntries(env);
        var reset = entries.LastIndexOf("credential.helper=");
        var replayed = entries.LastIndexOf($"credential.helper={userHelper}");
        Assert.True(reset >= 0 && replayed >= 0 && reset < replayed, "the user's helper is not replayed after the reset");
        Assert.Contains("fetch.bundleURI=", entries);
        Assert.Equal([$"{TokenHelperKey}=", $"{TokenHelperKey}={TokenHelper(0)}"], entries[^2..]);
        var carries = env.GetValueOrDefault("HISTQ_GIT_TOKEN_0") == FakeToken;
        Assert.True(carries, "the background fetch does not carry the token");
        Assert.Equal("https", env.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));
        var filled = await sandbox.Runner.RunAsync(
            ["credential", "fill"], repo, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={TokenHost}\n\n"),
            TimeSpan.FromSeconds(30), ct: Token);
        var gaveToken = filled.Text.Contains($"password={FakeToken}\n", StringComparison.Ordinal);
        Assert.True(gaveToken, "git credential fill did not give the token");

        var withoutToken = GitInvocation.Environment(TokenProfile, @base, access);
        Assert.False(HasCredentialVariable(withoutToken));
        Assert.DoesNotContain(ConfigEntries(withoutToken), entry => entry.StartsWith(TokenHelperKey, StringComparison.Ordinal));
        Assert.Equal("ssh:https:git", withoutToken.GetValueOrDefault("GIT_ALLOW_PROTOCOL"));

        // Each remote is gated on its own: origin keeps its token beside a remote on another host, which gets none.
        await sandbox.GitAsync(["remote", "add", "other", "https://other.histq.invalid/octo/repo.git"], repo);
        var originDecision = await GitInvocation.NetworkTokenAsync(fetchOrigin, Credentials, @base, sandbox.Runner, repo, Token);
        var otherDecision = await GitInvocation.NetworkTokenAsync(
            new GitInvocation.NetworkTarget.Fetch(["other"]), Credentials, @base, sandbox.Runner, repo, Token);
        Assert.Equal(new GitInvocation.TokenDecision.Attach(Credentials), originDecision);
        Assert.Equal(new GitInvocation.TokenDecision.OtherUrl(), otherDecision);
    }

    // Harness.

    /// <summary>
    /// For each control, a fresh repo from <paramref name="build"/> runs the marker with the plain (write) environment.
    /// Then a fresh repo runs every read, in order, with the read environment (less <paramref name="withoutVariable"/>,
    /// to test one guard alone): no marker after any of them, each exits 0 (any code if <paramref name="readsMayFail"/>),
    /// and <c>.git/index</c> is never rewritten. Not <paramref name="guarded"/> where the core's guard would refuse the
    /// repository before the environment is tested.
    /// </summary>
    private static async Task ExpectReadsRunNothing(
        Func<Built, IReadOnlyList<string>>[] controls, Func<Built, IReadOnlyList<string>>[] reads,
        Func<Sandbox, Task<Built>> build, bool readsMayFail = false, string? withoutVariable = null,
        bool guarded = true)
    {
        foreach (var control in controls)
        {
            using var controlSandbox = await Sandbox.CreateAsync();
            var controlBuilt = await build(controlSandbox);
            var args = control(controlBuilt);
            Assert.False(controlSandbox.MarkerExists, "the setup itself ran the marker");
            var plain = GitInvocation.Environment(TestProfile, controlSandbox.Base);
            // A control may fail once its marker script exits 1; only the marker matters.
            try
            {
                await controlSandbox.Unguarded.RunAsync(
                    args, controlBuilt.Repo, plain, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit,
                    ct: Token);
            }
            catch (GitError)
            {
            }

            Assert.True(controlSandbox.MarkerExists, $"positive control: `git {string.Join(' ', args)}` must run the marker");
        }

        using var sandbox = await Sandbox.CreateAsync();
        var runner = guarded ? sandbox.Runner : sandbox.Unguarded;
        var built = await build(sandbox);
        var index = Path.Combine(built.Repo, ".git", "index");
        var indexDate = File.GetLastWriteTimeUtc(index);
        var env = await GitInvocation.ReadEnvironmentAsync(TestProfile, sandbox.Base, runner, built.Repo, ct: Token);
        // The cache's own listing (`--show-origin --list`) must find the same drivers.
        var cached = await GitInvocation.ReadEnvironmentAsync(
            TestProfile, sandbox.Base, runner, built.Repo, new ReadEnvironmentCache(), Token);
        AssertSameEnvironment(env, cached, "the cached read environment differs from the listed one");
        if (withoutVariable is not null)
        {
            Assert.True(env.Remove(withoutVariable), $"the read environment sets {withoutVariable}");
        }

        foreach (var read in reads)
        {
            var args = read(built);
            await runner.RunAsync(
                args, built.Repo, env, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: readsMayFail ? Sandbox.AnyExit : [0],
                ct: Token);
            Assert.False(sandbox.MarkerExists, $"`git {string.Join(' ', args)}` ran the marker");
            Assert.True(File.GetLastWriteTimeUtc(index) == indexDate, $"`git {string.Join(' ', args)}` wrote the index");
        }

        // The app's own reads: the core builds their arguments, `reads` only has copies.
        try
        {
            await StatusReader.ReadAsync(runner, built.Repo, env, Token);
        }
        catch (GitError) when (readsMayFail)
        {
        }

        try
        {
            await RefReader.ReadAsync(runner, built.Repo, env, Token);
        }
        catch (GitError) when (readsMayFail)
        {
        }

        Assert.False(sandbox.MarkerExists, "a reader ran the marker");
        Assert.True(File.GetLastWriteTimeUtc(index) == indexDate, "a reader wrote the index");
    }

    /// <summary>The two environments hold the same variables with the same values.</summary>
    internal static void AssertSameEnvironment(
        IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual, string message)
    {
        var differing = expected.Keys.Concat(actual.Keys).Distinct(StringComparer.Ordinal)
            .Where(key => !(expected.TryGetValue(key, out var left) && actual.TryGetValue(key, out var right)
                            && string.Equals(left, right, StringComparison.Ordinal)))
            .ToList();
        Assert.True(differing.Count == 0, $"{message}: {string.Join(", ", differing)}");
    }
}

/// <summary>
/// Read environment cache tests: a hit runs no git process, and anything that could change the drivers (a config
/// written later, an include, a branch switch, a broken git dir, a repointed link) is a miss. Their own class, so their
/// 2 s waits (a file changed less than 2 s before a listing is never cached) run beside the other tests.
/// </summary>
public sealed class ReadEnvironmentCacheTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan RaceMargin = TimeSpan.FromMilliseconds(2100);

    /// <summary>Where a filter driver configured after the cache was filled comes from.</summary>
    public enum DriverOrigin
    {
        RepoConfig,
        WorktreeConfig,
        GlobalCreated,
        RelativeInclude,
        IncludeIfGitdir,
        OnBranchInclude,
    }

    // A cache hit runs no git process, and a filter driver configured after the fill is still neutralised.
    [Theory]
    [InlineData(DriverOrigin.RepoConfig)]
    [InlineData(DriverOrigin.WorktreeConfig)]
    [InlineData(DriverOrigin.GlobalCreated)]
    [InlineData(DriverOrigin.RelativeInclude)]
    [InlineData(DriverOrigin.IncludeIfGitdir)]
    [InlineData(DriverOrigin.OnBranchInclude)]
    public async Task CacheSeesNewDriver(DriverOrigin origin)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (counted, count) = sandbox.CountingRunner();
        var repo = await sandbox.MakeRepoAsync("repo");
        var evil = sandbox.EvilCommand;
        var @base = new Dictionary<string, string>(sandbox.Base, GitRunner.EnvironmentKeyComparer);
        var cwd = repo;
        string Named(string name) => Path.Combine(sandbox.Root, name);
        switch (origin)
        {
            case DriverOrigin.RepoConfig:
                break;
            case DriverOrigin.WorktreeConfig:
                await sandbox.GitAsync(["config", "extensions.worktreeConfig", "true"], repo);
                cwd = Path.Combine(sandbox.Root, "linked");
                await sandbox.GitAsync(["worktree", "add", "-q", cwd], repo);
                break;
            case DriverOrigin.GlobalCreated:
                @base.Remove("GIT_CONFIG_GLOBAL");
                break;
            case DriverOrigin.RelativeInclude:
                await sandbox.GitAsync(["config", "-f", Named("included.cfg"), "core.abbrev", "12"], sandbox.Root);
                await sandbox.GitAsync(["config", "include.path", "../../included.cfg"], repo);
                break;
            case DriverOrigin.IncludeIfGitdir:
                // The target is absent when the cache is filled: creating it must invalidate. A pattern, since the
                // temp folder's path and the git dir's real path may differ (the Mac's /private).
                await sandbox.GitAsync(
                    ["config", "includeIf.gitdir:**/repo/.git.path", Fixtures.ShellPath(Named("gitdir.cfg"))], repo);
                break;
            case DriverOrigin.OnBranchInclude:
                await sandbox.GitAsync(["config", "-f", Named("branch.cfg"), "filter.evil.clean", evil], sandbox.Root);
                await sandbox.GitAsync(["config", "includeIf.onbranch:x.path", "../../branch.cfg"], repo);
                break;
        }

        // A file changed less than 2 s before a listing is never cached.
        await Task.Delay(RaceMargin, Token);
        var cache = new ReadEnvironmentCache();
        Task<Dictionary<string, string>> Read() =>
            GitInvocation.ReadEnvironmentAsync(null, @base, counted, cwd, cache, Token);
        var filled = await Read();
        Assert.False(filled.ContainsValue("filter.evil.clean"));
        var processes = count();
        Assert.True(processes > 0);
        GitInvocationTests.AssertSameEnvironment(filled, await Read(), "a hit returns the same environment");
        // The branch can hang on files that nothing watches, so its condition is listed every time.
        var isHit = count() == processes;
        Assert.True(isHit == (origin != DriverOrigin.OnBranchInclude), "a hit runs no git process");

        switch (origin)
        {
            case DriverOrigin.RepoConfig:
                await sandbox.GitAsync(["config", "filter.evil.clean", evil], repo);
                break;
            case DriverOrigin.WorktreeConfig:
                await sandbox.GitAsync(["config", "--worktree", "filter.evil.clean", evil], cwd);
                break;
            case DriverOrigin.GlobalCreated:
                await sandbox.GitAsync(
                    ["config", "-f", Path.Combine(sandbox.Root, "home", ".gitconfig"), "filter.evil.clean", evil],
                    sandbox.Root);
                break;
            case DriverOrigin.RelativeInclude:
                await sandbox.GitAsync(["config", "-f", Named("included.cfg"), "filter.evil.clean", evil], sandbox.Root);
                break;
            case DriverOrigin.IncludeIfGitdir:
                await sandbox.GitAsync(["config", "-f", Named("gitdir.cfg"), "filter.evil.clean", evil], sandbox.Root);
                break;
            case DriverOrigin.OnBranchInclude:
                await sandbox.GitAsync(["checkout", "-q", "-b", "x"], repo);
                break;
        }

        var changed = await Read();
        Assert.True(changed.ContainsValue("filter.evil.clean"), "the new driver is neutralised");

        // The plain environment runs the new driver on a stat-dirty file; the cached read environment does not.
        await File.WriteAllTextAsync(Path.Combine(cwd, ".gitattributes"), "* filter=evil\n", Token);
        Sandbox.MakeStatDirty(Path.Combine(cwd, "tracked.txt"));
        var plain = GitInvocation.Environment(null, @base);
        try
        {
            await sandbox.Runner.RunAsync(
                ["status"], cwd, plain, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit, ct: Token);
        }
        catch (GitError)
        {
        }

        Assert.True(sandbox.MarkerExists, "positive control: the plain status runs the new driver");
        File.Delete(sandbox.Marker);
        Sandbox.MakeStatDirty(Path.Combine(cwd, "tracked.txt"));
        await sandbox.Runner.RunAsync(
            StatusReader.Arguments, cwd, changed, timeout: TimeSpan.FromSeconds(30), allowedExitCodes: Sandbox.AnyExit,
            ct: Token);
        Assert.False(sandbox.MarkerExists, "the read ran the new driver");
    }

    // A cached read environment is not shared between a superproject and its submodule.
    [Fact]
    public async Task CacheKeyedByFolder()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("sub-source");
        var repo = await sandbox.MakeRepoAsync("super");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        await sandbox.GitAsync(["config", "filter.evil.clean", sandbox.EvilCommand], sub);
        // Past the 2 s race margin, so the superproject's entry is cached and a shared key would be a stale hit.
        await Task.Delay(RaceMargin, Token);
        var (counted, count) = sandbox.CountingRunner();
        var cache = new ReadEnvironmentCache();
        Task<Dictionary<string, string>> Read(string cwd) =>
            GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, counted, cwd, cache, Token);
        var superEnv = await Read(repo);
        Assert.False(superEnv.ContainsValue("filter.evil.clean"));
        var processes = count();
        GitInvocationTests.AssertSameEnvironment(superEnv, await Read(repo), "a hit returns the same environment");
        Assert.True(count() == processes, "the superproject's second read is a hit");
        Assert.True((await Read(sub)).ContainsValue("filter.evil.clean"));
    }

    // A nested repo whose git dir breaks after the fill gives the drivers of the repo git falls back to.
    [Fact]
    public async Task CacheMissesWhenGitDirBreaks()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var outer = await sandbox.MakeRepoAsync("outer");
        await sandbox.GitAsync(["config", "filter.evil.clean", sandbox.EvilCommand], outer);
        var inner = await sandbox.MakeRepoAsync(Path.Combine("outer", "inner"));
        // Past the 2 s race margin, so the inner repo's entry is cached.
        await Task.Delay(RaceMargin, Token);
        var cache = new ReadEnvironmentCache();
        Task<Dictionary<string, string>> Read() =>
            GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, inner, cache, Token);
        Assert.False((await Read()).ContainsValue("filter.evil.clean"));
        // Without HEAD the folder is no git dir, so git searches the parent folders and finds the outer repo.
        File.Delete(Path.Combine(inner, ".git", "HEAD"));
        Assert.True((await Read()).ContainsValue("filter.evil.clean"));
    }

    // A folder symlink repointed to another repo after the fill gives that repo's drivers.
    [Fact]
    public async Task CacheFollowsRepointedSymlink()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var first = await sandbox.MakeRepoAsync("first");
        var second = await sandbox.MakeRepoAsync("second");
        await sandbox.GitAsync(["config", "filter.evil.clean", sandbox.EvilCommand], second);
        var link = Path.Combine(sandbox.Root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, first);
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Windows refused a folder symlink (no Developer Mode or admin): {error.Message}");
        }

        // Past the 2 s race margin, so the first read is cached and the second would be a stale hit.
        await Task.Delay(RaceMargin, Token);
        var (counted, count) = sandbox.CountingRunner();
        var cache = new ReadEnvironmentCache();
        Task<Dictionary<string, string>> Read() =>
            GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, counted, link, cache, Token);
        Assert.False((await Read()).ContainsValue("filter.evil.clean"));
        var processes = count();
        await Read();
        Assert.True(count() == processes, "the second read through the link is a hit");
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, second);
        Assert.True((await Read()).ContainsValue("filter.evil.clean"));
    }

    /// <summary>
    /// Listings a fake <c>git config --show-origin --list</c> prints, and the error the read must fail with (none: it
    /// lists <c>filter.bare</c> from a key without a value and <c>diff.d</c> from the record after it).
    /// </summary>
    public static TheoryData<string, GitInvocation.ReadSafetyErrorKind?> Listings => new()
    {
        { "file:.git/config\0filter.bare.required\0file:.git/config\0diff.d.textconv\nx\0", null },
        { "file:.git/config\0filter.cut.clean\nx", GitInvocation.ReadSafetyErrorKind.ConfigListingMalformed },
        { "file:.git/config\0filter.odd.clean\nx\0file:.git/config\0", GitInvocation.ReadSafetyErrorKind.ConfigListingMalformed },
    };

    // The cache reads its config listing as whole records and fails closed on anything else.
    [Theory]
    [MemberData(nameof(Listings))]
    public async Task CacheListingRecords(string listing, GitInvocation.ReadSafetyErrorKind? kind)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake git is a shell script, which Windows cannot run as git.exe.");
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var output = Path.Combine(sandbox.Root, "listing");
        await File.WriteAllBytesAsync(output, Encoding.UTF8.GetBytes(listing), Token);
        var script = Path.Combine(sandbox.Root, "bin", "listing-git");
        var git = await Fixtures.GitAsync();
        Fixtures.WriteScript(
            $"if [ \"$1\" = config ] && [ \"$3\" = --show-origin ]; then cat '{output}'; exit 0; fi\n"
            + $"exec '{git}' \"$@\"", script);
        Task<Dictionary<string, string>> Read() =>
            GitInvocation.ReadEnvironmentAsync(
                null, sandbox.Base, new GitRunner(script), repo, new ReadEnvironmentCache(), Token);
        if (kind is { } expected)
        {
            var error = await Assert.ThrowsAsync<GitInvocation.ReadSafetyError>(Read);
            Assert.Equal(expected, error.Kind);
        }
        else
        {
            var env = await Read();
            Assert.True(env.ContainsValue("filter.bare.clean"));
            Assert.True(env.ContainsValue("diff.d.textconv"));
        }
    }

    // A read environment whose config includes a path the cache cannot resolve is never cached.
    [Fact]
    public async Task UnresolvableIncludeIsNotCached()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var (counted, count) = sandbox.CountingRunner();
        var repo = await sandbox.MakeRepoAsync("repo");
        // Git expands `%(prefix)/` to its own install folder; the cache does not resolve it.
        await sandbox.GitAsync(["config", "include.path", "%(prefix)/histq-absent.cfg"], repo);
        // Past the 2 s race margin, so only the include keeps it out of the cache.
        await Task.Delay(RaceMargin, Token);
        var cache = new ReadEnvironmentCache();
        Task<Dictionary<string, string>> Read() =>
            GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, counted, repo, cache, Token);
        await Read();
        var processes = count();
        await Read();
        Assert.True(count() > processes, "the second read listed again");
    }
}

/// <summary>A repo built for a marker test and the revisions its commands use.</summary>
internal sealed record Built(string Repo, IReadOnlyList<string> Revs)
{
    public Built(string repo)
        : this(repo, [])
    {
    }
}

/// <summary>
/// A temp folder with its own HOME, hermetic environment and marker script (<c>bin/evil.sh</c>, which touches
/// <c>marker</c> and exits 1). Dispose it to remove it.
/// </summary>
internal sealed class Sandbox : IDisposable
{
    public static readonly int[] AnyExit = Enumerable.Range(0, 256).ToArray();

    private Sandbox(string root, Dictionary<string, string> @base, GitRunner runner)
    {
        Root = root;
        Base = @base;
        Runner = runner;
    }

    public string Root { get; }

    public IReadOnlyDictionary<string, string> Base { get; }

    public GitRunner Runner { get; }

    /// <summary><see cref="Fixtures.Unguarded"/>, of the same git.</summary>
    public GitRunner Unguarded => Fixtures.Unguarded(Runner.Executable);

    public string Marker => Path.Combine(Root, "marker");

    public string Evil => Path.Combine(Root, "bin", "evil.sh");

    /// <summary><see cref="Evil"/> as a config value git runs (forward slashes on Windows, for git's sh).</summary>
    public string EvilCommand => Fixtures.ShellPath(Evil);

    public bool MarkerExists => File.Exists(Marker);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<Sandbox> CreateAsync()
    {
        var root = Fixtures.MakeTempDirectory("HistqInvocation");
        try
        {
            var home = Path.Combine(root, "home");
            Directory.CreateDirectory(home);
            var sandbox = new Sandbox(root, Fixtures.HermeticEnvironment(home), new GitRunner(await Fixtures.GitAsync()));
            Fixtures.WriteScript($"touch '{Fixtures.ShellPath(sandbox.Marker)}'\nexit 1", sandbox.Evil);
            return sandbox;
        }
        catch
        {
            Fixtures.RemoveTempDirectory(root);
            throw;
        }
    }

    public void Dispose() => Fixtures.RemoveTempDirectory(Root);

    /// <summary>A runner of the same git, without the guard, that counts the processes it started, and the number started
    /// so far.</summary>
    public (GitRunner Runner, Func<int> Count) CountingRunner()
    {
        var count = 0;
        var runner = new GitRunner(
            new GitExecutable(Runner.Executable, GitExecutable.MinimumVersion), _ => Interlocked.Increment(ref count),
            PathFlavor.Posix);
        return (runner, () => Volatile.Read(ref count));
    }

    /// <summary>Runs a setup command with the hermetic environment and without the guard; returns its trimmed stdout. A
    /// failure names the command, its folder and git's stderr.</summary>
    public async Task<string> GitAsync(IReadOnlyList<string> args, string dir, byte[]? stdin = null)
    {
        try
        {
            var result = await Unguarded.RunAsync(args, dir, Base, stdin, TimeSpan.FromSeconds(30), ct: Token);
            return result.Text.Trim();
        }
        catch (GitError error)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} in {dir}: {error.Message}\n{error.StderrTail}", error);
        }
    }

    /// <summary>A repo with a repo-local identity and one commit of <c>tracked.txt</c>.</summary>
    public async Task<string> MakeRepoAsync(string name)
    {
        var repo = Path.Combine(Root, name);
        await GitAsync(["init", "-q", "-b", "main", repo], Root);
        await GitAsync(["config", "user.name", "Repo Local"], repo);
        await GitAsync(["config", "user.email", "local@histq.invalid"], repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "hello\n", Token);
        await GitAsync(["add", "tracked.txt"], repo);
        await GitAsync(["commit", "-q", "-m", "initial"], repo);
        return repo;
    }

    /// <summary>Clones <paramref name="source"/> as the populated submodule <paramref name="path"/> of <paramref name="repo"/> and commits it; returns its folder.
    /// The URL in <c>.gitmodules</c> is relative to <paramref name="repo"/> (<c>../sub-source</c>), one Histq's update and sync accept.
    /// The clone gets the same repo-local identity as <see cref="MakeRepoAsync"/>, so a test can commit in it where git
    /// cannot guess one (the Windows runners).</summary>
    public async Task<string> AddSubmoduleAsync(string source, string path, string repo)
    {
        var url = Path.GetRelativePath(repo, source).Replace('\\', '/');
        await GitAsync(["-c", "protocol.file.allow=always", "submodule", "add", "-q", url.StartsWith("../", StringComparison.Ordinal) ? url : "./" + url, path], repo);
        await GitAsync(["commit", "-q", "-m", $"add {path}"], repo);
        var sub = Path.Combine(repo, path);
        await GitAsync(["config", "user.name", "Repo Local"], sub);
        await GitAsync(["config", "user.email", "local@histq.invalid"], sub);
        return sub;
    }

    /// <summary>Changes the file's mtime but not its content, so git must re-read it to know it is unchanged.</summary>
    public static void MakeStatDirty(string file) =>
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeSeconds(1_000_000_000).UtcDateTime);
}

/// <summary>The tests that change <see cref="GitInvocation.AskPassOverride"/>, a process-wide value: never in parallel with any other.</summary>
[CollectionDefinition(AskPassOverrideTests.Collection, DisableParallelization = true)]
public sealed class AskPassOverrideCollection;

/// <summary>A network environment fails closed when its askpass program is missing; reads and writes never need one.</summary>
[Collection(Collection)]
public sealed class AskPassOverrideTests
{
    public const string Collection = "AskPass override";

    // A network access whose askpass program is missing throws AskPassMissingError instead of building an environment
    // in which git could prompt.
    [Fact]
    public void MissingAskPassFailsClosed()
    {
        var saved = GitInvocation.AskPassOverride;
        var missing = Path.Combine(Path.GetTempPath(), $"HistqNoAskPass-{Guid.NewGuid():N}", "histq-askpass.exe");
        var @base = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["HOME"] = "/tmp" };
        try
        {
            GitInvocation.AskPassOverride = missing;
            GitInvocation.Access[] network =
            [
                GitInvocation.Access.Network(new GitInvocation.NetworkKind.Fetch()),
                GitInvocation.Access.Network(new GitInvocation.NetworkKind.Push(Path.GetTempPath())),
                GitInvocation.Access.BackgroundFetch([]),
            ];
            foreach (var access in network)
            {
                var error = Assert.Throws<AskPassMissingError>(() => GitInvocation.Environment(
                    GitInvocationTests.TokenProfile, @base, access, GitInvocationTests.Credentials));
                Assert.Equal(missing, error.Path);
            }

            foreach (var access in new[] { GitInvocation.Access.Write, GitInvocation.Access.Read([]) })
            {
                var env = GitInvocation.Environment(GitInvocationTests.TokenProfile, @base, access);
                Assert.False(env.ContainsKey("GIT_ASKPASS"));
            }
        }
        finally
        {
            GitInvocation.AskPassOverride = saved;
        }
    }
}
