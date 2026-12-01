// Tests for the reflog reader: a real reflog of the `graph` fixture after a reset lists every entry of git's own
// `git reflog`, newest first, split into action and message, with the commit the reset left behind. Ported from
// ReflogReaderTests.swift at 52c12c9.
namespace Histq.Core.Tests;

public sealed class ReflogReaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // After a reset the reflog lists git's entries in order, the reset first and the orphaned commit next.
    [Fact]
    public async Task ReflogAfterReset()
    {
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        var orphan = await copy.GitAsync(["rev-parse", "HEAD"], repo, ct: Token);
        await copy.GitAsync(["reset", "--hard", "HEAD~2"], repo, ct: Token);
        var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, repo, ct: Token);

        var entries = await ReflogReader.ReadAsync(copy.Runner, repo, env, Token);

        var expected = (await copy.GitAsync(["reflog", "--format=%H%x1f%gs"], repo, ct: Token))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, entries.Select(entry => $"{entry.Hash}\u001F{entry.Action}: {entry.Message}"));
        Assert.Equal(Enumerable.Range(0, entries.Count), entries.Select(entry => entry.Index));
        Assert.Equal("reset", entries[0].Action);
        Assert.Equal("moving to HEAD~2", entries[0].Message);
        Assert.Equal(orphan, entries[1].Hash);
        Assert.All(entries.Zip(entries.Skip(1)), pair => Assert.True(pair.First.Date >= pair.Second.Date));
    }
}
