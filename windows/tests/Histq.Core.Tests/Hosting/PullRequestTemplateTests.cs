// Security and core tests for the pull request template reader, each on a private temp repo (a repo-local identity,
// the hermetic environment with `user.useConfigOnly`) read with the read environment: a template in `.github/` is
// found whatever its name's case, a GitLab repo's `Default.md` is preferred among its merge request templates, Azure
// DevOps searches its own folders in order, a symlink named like a template is never followed, a template the ignore
// rule matches is skipped, and a ref without a template (or no such ref) gives null.
// Ported from PullRequestTemplateTests.swift at 76522de, plus Windows rows for the 64 KB blob limit, the 8 KB cut and
// Bitbucket (no template file). The `.aiignore` matcher is not ported yet: its rows pass a path predicate.
using System.Text;

namespace Histq.Core.Tests;

public sealed class PullRequestTemplateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Commits <paramref name="files"/> (path → text, written as these exact bytes) on top of the sandbox repo's first
    /// commit, and <paramref name="links"/> (path → target) as symlink entries (made in the index, so no file system
    /// link is needed on any OS); returns the template <paramref name="kind"/> reads at <paramref name="ref"/>,
    /// skipping what <paramref name="ignore"/> matches.
    /// </summary>
    private static async Task<string?> Read(
        IReadOnlyDictionary<string, string>? files = null, IReadOnlyDictionary<string, string>? links = null,
        string @ref = "HEAD", Func<string, bool>? ignore = null, HostingKind kind = HostingKind.GitHub,
        bool defaultOnly = false)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        foreach (var (path, text) in files ?? new Dictionary<string, string>())
        {
            var full = Path.Combine(repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllBytesAsync(full, Encoding.UTF8.GetBytes(text), Token);
        }

        await sandbox.GitAsync(["add", "-A"], repo);
        foreach (var (path, target) in links ?? new Dictionary<string, string>())
        {
            var oid = await sandbox.GitAsync(["hash-object", "-w", "--stdin"], repo, Encoding.UTF8.GetBytes(target));
            await sandbox.GitAsync(["update-index", "--add", "--cacheinfo", $"120000,{oid},{path}"], repo);
        }

        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "files"], repo);
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, repo, ct: Token);
        return await PullRequestTemplate.ReadAsync(@ref, sandbox.Runner, repo, env, ignore, kind, defaultOnly, Token);
    }

    // A template in .github/ is found whatever its name's case.
    [Fact]
    public async Task FoundWhateverItsNamesCaseInTheGitHubFolder()
    {
        const string Text = "## Summary\n\n## Testing\n";
        Assert.Equal(
            Text,
            await Read(new Dictionary<string, string> { [".github/Pull_Request_TEMPLATE.md"] = Text, ["docs/notes.md"] = "x\n" }));
    }

    // The root comes before .github/, which comes before docs/.
    [Fact]
    public async Task GitHubSearchesTheRootThenGitHubThenDocs()
    {
        var files = new Dictionary<string, string>
        {
            ["docs/pull_request_template.md"] = "## Docs\n",
            [".github/pull_request_template.md"] = "## GitHub\n",
            ["PULL_REQUEST_TEMPLATE.md"] = "## Root\n",
        };
        Assert.Equal("## Root\n", await Read(files));
        files.Remove("PULL_REQUEST_TEMPLATE.md");
        Assert.Equal("## GitHub\n", await Read(files));
        // Only directly in a folder: one below it is not a template.
        Assert.Null(await Read(new Dictionary<string, string> { [".github/sub/pull_request_template.md"] = "## Sub\n" }));
    }

    // A GitLab repo's Default.md is preferred over its other merge request templates.
    [Fact]
    public async Task AGitLabReposDefaultTemplateIsPreferred()
    {
        var files = new Dictionary<string, string>
        {
            [".gitlab/merge_request_templates/Bug.md"] = "## Bug\n",
            [".gitlab/merge_request_templates/Default.md"] = "## Default\n",
            [".github/pull_request_template.md"] = "## GitHub\n",
        };
        Assert.Equal("## Default\n", await Read(files, kind: HostingKind.GitLab));
    }

    // Without Default.md, the prefill (defaultOnly) gets no GitLab template; the AI prompt still gets the first.
    [Fact]
    public async Task WithoutDefaultTheGitLabPrefillGetsNone()
    {
        var files = new Dictionary<string, string>
        {
            [".gitlab/merge_request_templates/Bug.md"] = "## Bug\n",
            [".gitlab/merge_request_templates/Feature.md"] = "## Feature\n",
        };
        Assert.Null(await Read(files, kind: HostingKind.GitLab, defaultOnly: true));
        Assert.Equal("## Bug\n", await Read(files, kind: HostingKind.GitLab));
        files[".gitlab/merge_request_templates/default.MD"] = "## Default\n";
        Assert.Equal("## Default\n", await Read(files, kind: HostingKind.GitLab, defaultOnly: true));
    }

    // An Azure DevOps repo's template is searched in .azuredevops/, .vsts/, docs/, then the root, .md before .txt.
    [Fact]
    public async Task AzureDevOpsSearchesItsFoldersInOrder()
    {
        var files = new Dictionary<string, string>
        {
            ["pull_request_template.md"] = "## Root\n",
            ["docs/Pull_Request_Template.txt"] = "## Docs\n",
            [".vsts/pull_request_template.txt"] = "## Vsts txt\n",
            [".vsts/PULL_REQUEST_TEMPLATE.md"] = "## Vsts\n",
            [".github/pull_request_template.md"] = "## GitHub\n",
        };
        Assert.Equal(
            "## Azure\n",
            await Read(
                new Dictionary<string, string>(files) { [".azuredevops/pull_request_template.txt"] = "## Azure\n" },
                kind: HostingKind.AzureDevOps));
        Assert.Equal("## Vsts\n", await Read(files, kind: HostingKind.AzureDevOps));
        Assert.Equal(
            "## Docs\n",
            await Read(
                files.Where(pair => !pair.Key.StartsWith(".vsts/", StringComparison.Ordinal)).ToDictionary(),
                kind: HostingKind.AzureDevOps));
        Assert.Null(await Read(
            new Dictionary<string, string> { [".github/pull_request_template.md"] = "## GitHub\n" }, kind: HostingKind.AzureDevOps));
        Assert.Null(await Read(
            new Dictionary<string, string> { [".azuredevops/pull_request_template.md"] = "## Azure\n" }, kind: HostingKind.GitHub));
    }

    // Bitbucket keeps a repository's default description in its settings: no file is read.
    [Theory]
    [InlineData(HostingKind.BitbucketCloud)]
    [InlineData(HostingKind.BitbucketDataCenter)]
    public async Task BitbucketReadsNoTemplateFile(HostingKind kind) =>
        Assert.Null(await Read(new Dictionary<string, string> { [".github/pull_request_template.md"] = "## GitHub\n" }, kind: kind));

    // A symlink named like a template is ignored, never followed.
    [Fact]
    public async Task ASymlinkEntryIsIgnored()
    {
        var template = await Read(
            new Dictionary<string, string> { ["secret.txt"] = "pangolin secret\n" },
            new Dictionary<string, string> { [".github/PULL_REQUEST_TEMPLATE.md"] = "../secret.txt" });
        Assert.Null(template);
        // Positive control: a regular file there is read.
        Assert.Equal(
            "## Real\n",
            await Read(
                new Dictionary<string, string> { ["docs/pull_request_template.md"] = "## Real\n" },
                new Dictionary<string, string> { [".github/PULL_REQUEST_TEMPLATE.md"] = "../secret.txt" }));
    }

    // A template the ignore rule (the worktree's `.aiignore`) matches is skipped, and the search goes on.
    [Fact]
    public async Task AnIgnoredTemplateIsSkipped()
    {
        static bool IgnoreGitHub(string path) => path.StartsWith(".github/", StringComparison.Ordinal);
        Assert.Null(await Read(new Dictionary<string, string> { [".github/pull_request_template.md"] = "## Summary\n" }, ignore: IgnoreGitHub));
        Assert.Equal(
            "## Docs\n",
            await Read(
                new Dictionary<string, string>
                {
                    [".github/pull_request_template.md"] = "## Summary\n", ["docs/pull_request_template.md"] = "## Docs\n",
                },
                ignore: IgnoreGitHub));
    }

    // A ref without a template, or a missing ref, gives null.
    [Fact]
    public async Task AMissingTemplateOrRefGivesNull()
    {
        Assert.Null(await Read(new Dictionary<string, string> { ["docs/readme.md"] = "x\n" }));
        Assert.Null(await Read(@ref: "no-such-branch"));
    }

    // A blob over 64 KB is skipped unread and the search goes on; a long template is cut to 8 KB after its last line
    // break that fits.
    [Fact]
    public async Task ABigBlobIsSkippedAndALongTemplateIsCut()
    {
        var big = new string('x', PullRequestTemplate.MaxBlobBytes) + "\n";
        Assert.Equal(
            "## Docs\n",
            await Read(new Dictionary<string, string>
            {
                [".github/pull_request_template.md"] = big, ["docs/pull_request_template.md"] = "## Docs\n",
            }));

        var line = new string('y', 99) + "\n";
        var text = string.Concat(Enumerable.Repeat(line, 100));
        var cut = await Read(new Dictionary<string, string> { [".github/pull_request_template.md"] = text });
        Assert.NotNull(cut);
        Assert.Equal(PullRequestTemplate.MaxBytes / 100 * 100, cut.Length);
        Assert.StartsWith(cut, text, StringComparison.Ordinal);
        Assert.EndsWith("\n", cut, StringComparison.Ordinal);
    }
}
