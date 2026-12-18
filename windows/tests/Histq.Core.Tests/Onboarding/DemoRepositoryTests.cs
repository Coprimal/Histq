// Key feature and security tests for the onboarding demo repository: CreateAsync builds the full demo (merge, tag,
// stash, linked worktree, uncommitted changes) even under a hostile global config (signing on with a bogus gpg, failing
// hooks, another default branch) and with an inherited GIT_DIR / GIT_WORK_TREE that point at another repo, which stays
// untouched; Remove deletes a real demo base, unlinking a folder link inside it without touching its target, but
// refuses a folder without the marker, under another parent, reached through a link, or whose base or marker is a link,
// leaving it in place; RemoveLeftovers removes only marked demo-* folders. Ported from DemoRepositoryTests.swift at
// dc864cb, with the Windows link and isolation cases added (folder links are junctions on Windows, symlinks elsewhere).
namespace Histq.Core.Tests;

public sealed class DemoRepositoryTests
{
    [Fact]
    public async Task CreateWorksUnderAHostileConfigAndRemoveDeletesTheBase()
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Fixtures.MakeTempDirectory("HistqDemo");
        try
        {
            var git = await Fixtures.GitAsync();
            var runner = new GitRunner(git);
            var home = Path.Combine(temp, "home");
            Directory.CreateDirectory(home);
            var readEnv = Fixtures.HermeticEnvironment(home);

            // Another repo that an inherited GIT_DIR / GIT_WORK_TREE points at.
            var other = Path.Combine(temp, "other");
            Directory.CreateDirectory(other);
            await runner.RunAsync(["init", "-q", "-b", "main", other], temp, readEnv, ct: ct);
            await File.WriteAllTextAsync(Path.Combine(other, "keep.txt"), "keep\n", ct);
            await runner.RunAsync(
                ["-c", "user.name=T", "-c", "user.email=t@example.invalid", "add", "-A"], other, readEnv, ct: ct);
            await runner.RunAsync(
                ["-c", "user.name=T", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "keep"], other, readEnv, ct: ct);

            var hooks = Path.Combine(temp, "hooks");
            Fixtures.WriteScript("exit 1", Path.Combine(hooks, "pre-commit"));
            Fixtures.WriteScript("exit 1", Path.Combine(hooks, "commit-msg"));
            Fixtures.WriteScript("exit 1", Path.Combine(hooks, "post-checkout"));
            var hostile = Path.Combine(temp, "hostile.gitconfig");
            await File.WriteAllTextAsync(hostile, $"""
                [commit]
                	gpgsign = true
                [tag]
                	gpgsign = true
                [gpg]
                	program = {Fixtures.ShellPath(Path.Combine(temp, "no-such-gpg"))}
                [init]
                	defaultBranch = trunk
                [core]
                	hooksPath = {Fixtures.ShellPath(hooks)}

                """, ct);
            var baseEnv = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
            foreach (var (key, value) in readEnv)
            {
                if (!key.StartsWith("GIT_CONFIG_", StringComparison.Ordinal))
                {
                    baseEnv[key] = value;
                }
            }

            baseEnv["GIT_CONFIG_GLOBAL"] = hostile;
            // The hostile file is really read by git under that env.
            var signing = (await runner.RunAsync(["config", "--get", "commit.gpgsign"], temp, baseEnv, ct: ct)).Text;
            Assert.Equal("true", signing.Trim());

            baseEnv["GIT_DIR"] = Path.Combine(other, ".git");
            baseEnv["GIT_WORK_TREE"] = other;
            baseEnv["GIT_INDEX_FILE"] = Path.Combine(other, ".git", "index");
            baseEnv["XDG_CONFIG_HOME"] = Path.Combine(temp, "xdg");
            var before = Fixtures.Snapshot(other);

            var parent = Path.Combine(temp, "onboarding");
            var demo = await DemoRepository.CreateAsync(parent, runner, baseEnv, ct);
            Assert.Equal(parent, Path.GetDirectoryName(demo.Base));
            Assert.StartsWith(DemoRepository.BasePrefix, Path.GetFileName(demo.Base), StringComparison.Ordinal);
            Assert.Equal(Path.Combine(demo.Base, DemoRepository.RepoName), demo.Repo);
            Assert.Equal(before, Fixtures.Snapshot(other));

            async Task<string[]> Lines(params string[] args) =>
                (await runner.RunAsync(args, demo.Repo, readEnv, ct: ct)).Text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);

            Assert.True(File.Exists(Path.Combine(demo.Base, DemoRepository.Marker)));
            Assert.Equal(["main"], await Lines("rev-parse", "--abbrev-ref", "HEAD"));
            Assert.NotEmpty(await Lines("rev-list", "--merges", "main"));
            Assert.Equal(["v1.0"], await Lines("tag", "-l", "v1.0"));
            Assert.Single(await Lines("stash", "list"));
            var worktrees = await Lines("worktree", "list", "--porcelain");
            Assert.Equal(2, worktrees.Count(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
            Assert.Contains("branch refs/heads/fix/typo", worktrees);
            Assert.NotEmpty(await Lines("status", "--porcelain"));
            Assert.Equal(["src/app.swift"], await Lines("diff", "--cached", "--name-only"));
            Assert.Equal(
                ["Ada Moreno <ada@example.invalid>", "Ben Okafor <ben@example.invalid>",
                 "Chloe Tran <chloe@example.invalid>"],
                (await Lines("log", "--all", "--format=%an <%ae>")).Distinct().Order(StringComparer.Ordinal));

            DemoRepository.Remove(demo.Base, parent);
            Assert.False(Path.Exists(demo.Base));
            Assert.Equal(before, Fixtures.Snapshot(other));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Fact]
    public async Task ACancelledCreateLeavesNoFolder()
    {
        var temp = Fixtures.MakeTempDirectory("HistqDemoCancel");
        try
        {
            var parent = Path.Combine(temp, "onboarding");
            var runner = new GitRunner(await Fixtures.GitAsync());
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DemoRepository.CreateAsync(
                parent, runner, Fixtures.HermeticEnvironment(temp), cancelled.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(parent));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Fact]
    public void RemoveRefusesAFolderWithoutTheMarker() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var unmarked = Path.Combine(parent, "demo-unmarked");
            Directory.CreateDirectory(unmarked);
            AssertRefused(DemoRepository.RemoveErrorKind.NotADemo, unmarked, parent);
            Assert.True(Directory.Exists(unmarked));
        });

    [Fact]
    public void RemoveRefusesAMarkedFolderOutsideTheParent() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            Directory.CreateDirectory(parent);
            var elsewhere = MakeDemo(Path.Combine(temp, "other", "demo-marked"));
            AssertRefused(DemoRepository.RemoveErrorKind.WrongParent, elsewhere, parent);
            Assert.True(File.Exists(Path.Combine(elsewhere, DemoRepository.Marker)));
        });

    [Fact]
    public void RemoveRefusesAMarkedFolderNestedDeeper() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var nested = MakeDemo(Path.Combine(parent, "sub", "demo-nested"));
            AssertRefused(DemoRepository.RemoveErrorKind.WrongParent, nested, parent);
            Assert.True(File.Exists(Path.Combine(nested, DemoRepository.Marker)));
        });

    [Fact]
    public void RemoveRefusesABaseThatIsAFolderLink() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            Directory.CreateDirectory(parent);
            var target = MakeDemo(Path.Combine(temp, "target"));
            File.WriteAllText(Path.Combine(target, "keep.txt"), "keep\n");
            var link = Path.Combine(parent, "demo-link");
            Fixtures.MakeFolderLink(link, target);
            AssertRefused(DemoRepository.RemoveErrorKind.NotADemo, link, parent);
            Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
            Assert.True(File.Exists(Path.Combine(target, DemoRepository.Marker)));
        });

    [Fact]
    public void RemoveRefusesAParentReachedThroughALink() =>
        InTemp(temp =>
        {
            var realParent = Path.Combine(temp, "real");
            var demo = MakeDemo(Path.Combine(realParent, "demo-x"));
            var linkedParent = Path.Combine(temp, "linked");
            Fixtures.MakeFolderLink(linkedParent, realParent);
            AssertRefused(
                DemoRepository.RemoveErrorKind.LinkOnPath, Path.Combine(linkedParent, "demo-x"), linkedParent);
            Assert.True(File.Exists(Path.Combine(demo, DemoRepository.Marker)));
        });

    [Fact]
    public void RemoveRefusesAMarkerThatIsAFolderLink() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var demo = Path.Combine(parent, "demo-x");
            Directory.CreateDirectory(demo);
            var target = Path.Combine(temp, "target");
            Directory.CreateDirectory(target);
            Fixtures.MakeFolderLink(Path.Combine(demo, DemoRepository.Marker), target);
            AssertRefused(DemoRepository.RemoveErrorKind.NotADemo, demo, parent);
            Assert.True(Directory.Exists(demo));
            Assert.True(Directory.Exists(target));
        });

    [Fact]
    public void RemoveRefusesAMarkerThatIsAFileSymlink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "File symlinks need a privilege on Windows.");
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var demo = Path.Combine(parent, "demo-x");
            Directory.CreateDirectory(demo);
            var target = Path.Combine(temp, "marker-target");
            File.WriteAllText(target, "");
            File.CreateSymbolicLink(Path.Combine(demo, DemoRepository.Marker), target);
            AssertRefused(DemoRepository.RemoveErrorKind.NotADemo, demo, parent);
            Assert.True(Directory.Exists(demo));
            Assert.True(File.Exists(target));
        });
    }

    [Fact]
    public void RemoveUnlinksAFolderLinkInsideWithoutTouchingItsTarget() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var demo = MakeDemo(Path.Combine(parent, "demo-x"));
            var pack = Path.Combine(demo, "repo", ".git", "objects", "pack", "pack-1.pack");
            Directory.CreateDirectory(Path.GetDirectoryName(pack)!);
            File.WriteAllText(pack, "pack");
            File.SetAttributes(pack, FileAttributes.ReadOnly);
            var target = Path.Combine(temp, "target");
            Directory.CreateDirectory(Path.Combine(target, "inner"));
            File.WriteAllText(Path.Combine(target, "inner", "keep.txt"), "keep\n");
            var before = Fixtures.Snapshot(target);
            Fixtures.MakeFolderLink(Path.Combine(demo, "repo", "link"), target);
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(demo, "file-link"), Path.Combine(target, "inner", "keep.txt"));
            }

            DemoRepository.Remove(demo, parent);
            Assert.False(Path.Exists(demo));
            Assert.Equal(before, Fixtures.Snapshot(target));
        });

    [Fact]
    public void RemoveLeftoversRemovesOnlyMarkedDemoFolders() =>
        InTemp(temp =>
        {
            var parent = Path.Combine(temp, "onboarding");
            var marked = MakeDemo(Path.Combine(parent, "demo-1"));
            var unmarked = Path.Combine(parent, "demo-2");
            Directory.CreateDirectory(unmarked);
            var otherName = MakeDemo(Path.Combine(parent, "keep-me"));
            var target = MakeDemo(Path.Combine(temp, "target"));
            Fixtures.MakeFolderLink(Path.Combine(parent, "demo-link"), target);

            DemoRepository.RemoveLeftovers(parent);
            Assert.False(Path.Exists(marked));
            Assert.True(Directory.Exists(unmarked));
            Assert.True(File.Exists(Path.Combine(otherName, DemoRepository.Marker)));
            Assert.True(File.Exists(Path.Combine(target, DemoRepository.Marker)));

            DemoRepository.RemoveLeftovers(Path.Combine(temp, "missing"));
        });

    private static void InTemp(Action<string> body)
    {
        var temp = Fixtures.MakeTempDirectory("HistqDemoRemove");
        try
        {
            body(temp);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    /// <summary>Makes <paramref name="folder"/> with an empty marker file in it.</summary>
    private static string MakeDemo(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, DemoRepository.Marker), []);
        return folder;
    }

    private static void AssertRefused(DemoRepository.RemoveErrorKind kind, string @base, string parent)
    {
        var error = Assert.Throws<DemoRepository.RemoveError>(() => DemoRepository.Remove(@base, parent));
        Assert.Equal(kind, error.Kind);
    }
}
