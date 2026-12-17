// Key feature tests for the conflict editor's model on a private copy of the `conflict` fixture (main merging feature;
// A = :2 = main, B = :3 = feature): long.txt has as many conflicts as `git merge-file` reports; the initial Output
// applies one-sided changes and shows the base for unresolved conflicts; A for #1, B for #2 and A+B for #3 gives the
// expected file byte for byte; the line map links conflict starts across panes; a manual edit survives ticks in another
// region; modify/delete and add/add load as their own cases; a Latin-1 conflict keeps its bytes in Output; a binary
// conflict is never text; a stage over the size limit loads as too large, with its stages, before any blob is read.
// Conflict chunks: unresolved conflicts are written as git's markers (byte for byte as `git merge` left long.txt), also
// for a conflict on a last line without a line break, and Reset() undoes every choice.
// Ported from ThreeWayMergeTests.swift at d4011a0 (ThreeWayMergeTests and ThreeWayMergeChunksTests, 47-261). Windows:
// the Swift struct copy (`var merge = fresh`) is Clone(), and the reset case also checks that the clone's ticks never
// reach the original and that a ticked merge is not equal to it (so the final equality is not vacuous).
using System.Text;

namespace Histq.Core.Tests;

public sealed class ThreeWayMergeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A fixture copy and its <c>conflict</c> repo (a merge stopped on conflicts), with the read
    /// environment.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy, string folder, IReadOnlyDictionary<string, string> readEnv)
        {
            Copy = copy;
            Folder = folder;
            ReadEnv = readEnv;
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public IReadOnlyDictionary<string, string> ReadEnv { get; }

        public static async Task<Repo> CreateAsync()
        {
            var copy = await Fixtures.CopyAsync();
            var folder = copy.Repo("conflict");
            var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, folder, ct: Token);
            return new Repo(copy, folder, env);
        }

        public Task<ConflictSource> LoadAsync(string path, long? sizeLimit = null) =>
            ConflictSource.LoadAsync(
                path, new ConflictLabels("main", "feature"), Copy.Runner, Folder, ReadEnv, sizeLimit, Token);

        public async Task<ThreeWayMerge> LongMergeAsync() =>
            Assert.IsType<ThreeWayMerge>((await LoadAsync("long.txt")).Merge());

        /// <summary>Adds unmerged index entries for <paramref name="path"/>: stage 1 = <paramref name="base"/> (when
        /// given), 2 = <paramref name="a"/>, 3 = <paramref name="b"/>.</summary>
        public async Task StageConflictAsync(string path, byte[]? @base, byte[] a, byte[] b)
        {
            var info = new StringBuilder();
            foreach (var (stage, blob) in new[] { (1, @base), (2, a), (3, b) })
            {
                if (blob is null)
                {
                    continue;
                }

                var hash = await Copy.GitAsync(["hash-object", "-w", "--stdin"], Folder, blob, Token);
                info.Append($"100644 {hash.Trim()} {stage}\t{path}\n");
            }

            await Copy.GitAsync(["update-index", "--index-info"], Folder, Utf8(info.ToString()), Token);
        }

        public void Dispose() => Copy.Dispose();
    }

    // long.txt has as many conflicts as git merge-file reports (3) (Swift 47).
    [Fact]
    public async Task ConflictCountMatchesGit()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        var git = await fx.Copy.Runner.RunAsync(
            ["merge-file", "-p", "--object-id", ":2:long.txt", ":1:long.txt", ":3:long.txt"], fx.Folder, fx.Copy.Base,
            allowedExitCodes: Enumerable.Range(0, 128).ToArray(), ct: Token);
        Assert.Equal(3, git.ExitCode);
        Assert.Equal(git.ExitCode, merge.ConflictCount);
    }

    // The initial Output applies one-sided changes and shows the base for unresolved conflicts (Swift 59).
    [Fact]
    public async Task InitialOutput()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        var output = merge.OutputLines;
        Assert.Equal(100, output.Count);
        Assert.Equal("line 20: nội dung feature\n", output[19]);
        Assert.Equal("line 55: nội dung main\n", output[54]);
        Assert.Equal(3, merge.UnresolvedCount);
        foreach (var (k, line) in new[] { 10, 40, 70 }.Select((line, k) => (k, line)))
        {
            var region = merge.Regions[merge.ConflictRegions[k]];
            Assert.True(region.IsUnresolved);
            Assert.Equal([$"line {line}: nội dung gốc\n"], output.Skip(region.Output.Start).Take(region.Output.Count));
            Assert.Equal([$"line {line}: nội dung main\n"], merge.ALines.Skip(region.A.Start).Take(region.A.Count));
            Assert.Equal([$"line {line}: nội dung feature\n"], merge.BLines.Skip(region.B.Start).Take(region.B.Count));
        }
    }

    // A for #1, B for #2 and A+B for #3 equals expected/long-A1-B2-AB3.txt (Swift 78).
    [Fact]
    public async Task CompositionMatchesExpected()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        merge.SetTicked(true, ThreeWayMerge.Side.A, 0);
        merge.SetTicked(true, ThreeWayMerge.Side.B, 1);
        merge.SetTicked(true, ThreeWayMerge.Side.A, 2);
        merge.SetTicked(true, ThreeWayMerge.Side.B, 2);
        var expected = await File.ReadAllBytesAsync(Path.Combine(fx.Copy.Root, "expected", "long-A1-B2-AB3.txt"), Token);
        Assert.Equal(0, merge.UnresolvedCount);
        Assert.Equal(expected, merge.OutputData);
    }

    // The line map takes conflict k's start in A to its start in B and Output (Swift 92).
    [Fact]
    public async Task LineMapLinksConflictStarts()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        // A+B for #1 shifts every later Output line by one, so Output no longer shares A's numbering.
        merge.SetTicked(true, ThreeWayMerge.Side.A, 0);
        merge.SetTicked(true, ThreeWayMerge.Side.B, 0);
        for (var k = 0; k < merge.ConflictCount; k++)
        {
            var startA = merge.ConflictStart(k, ThreeWayMerge.Pane.A);
            Assert.Equal(merge.ConflictStart(k, ThreeWayMerge.Pane.B), merge.MapLine(startA, ThreeWayMerge.Pane.A, ThreeWayMerge.Pane.B));
            Assert.Equal(
                merge.ConflictStart(k, ThreeWayMerge.Pane.Output),
                merge.MapLine(startA, ThreeWayMerge.Pane.A, ThreeWayMerge.Pane.Output));
        }

        Assert.Equal(merge.ConflictStart(1, ThreeWayMerge.Pane.A) + 1, merge.ConflictStart(1, ThreeWayMerge.Pane.Output));
    }

    // A manual edit in one region survives a checkbox change in another (Swift 108).
    [Fact]
    public async Task ManualEditSurvivesTickElsewhere()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        var first = merge.ConflictRegions[0];
        var laterStart = merge.ConflictStart(2, ThreeWayMerge.Pane.Output);
        merge.SetManualText("hand merged 10\nand one more line\n", first);
        merge.SetTicked(true, ThreeWayMerge.Side.B, 1);

        var region = merge.Regions[first];
        Assert.True(region.IsManual && !region.IsUnresolved);
        Assert.Equal(
            ["hand merged 10\n", "and one more line\n"], merge.OutputLines.Skip(region.Output.Start).Take(region.Output.Count));
        var second = merge.Regions[merge.ConflictRegions[1]].Output;
        Assert.Equal(["line 40: nội dung feature\n"], merge.OutputLines.Skip(second.Start).Take(second.Count));
        Assert.Equal(laterStart + 1, merge.ConflictStart(2, ThreeWayMerge.Pane.Output));
        Assert.Equal(1, merge.UnresolvedCount);
    }

    // MatchesOutput is true only when nothing outside the edited regions changed (ThreeWayMergeTests.swift, 1b35df3).
    // Windows: the merge edited is a Clone() of the one shown (the Swift struct's copy), and the edit restamps only its
    // region, so the Output rows rebuild that region alone.
    [Fact]
    public async Task MatchesOutputOutsideEditedRegions()
    {
        using var fx = await Repo.CreateAsync();
        var shown = await fx.LongMergeAsync();
        var first = shown.ConflictRegions[0];

        var edited = shown.Clone();
        // No final newline: the merge adds it back, so the line after the region keeps its bytes.
        edited.SetManualText("hand merged 10\nand one more line", first);
        Assert.True(edited.MatchesOutput(shown, first, first));
        Assert.Equal(new LineRange(first, first + 1), edited.ChangedRegions(shown));

        // A change in another region breaks the match for the first region alone, not for the span over both.
        var second = shown.ConflictRegions[1];
        edited.SetTicked(true, ThreeWayMerge.Side.B, 1);
        Assert.False(edited.MatchesOutput(shown, first, first));
        Assert.True(edited.MatchesOutput(shown, first, second));

        Assert.False(edited.MatchesOutput(shown, first, shown.Regions.Count));
    }

    // gone.txt loads as modify/delete and add.txt as add/add without a base (Swift 126).
    [Fact]
    public async Task OtherConflictKinds()
    {
        using var fx = await Repo.CreateAsync();
        var gone = await fx.LoadAsync("gone.txt");
        var modifyDelete = Assert.IsType<ConflictContent.ModifyDelete>(gone.Content);
        Assert.True(modifyDelete.Base is not null && modifyDelete.A is not null && modifyDelete.B is null);
        Assert.Null(gone.Merge());

        var add = await fx.LoadAsync("add.txt");
        var text = Assert.IsType<ConflictContent.Text>(add.Content);
        Assert.Null(text.Base);
        Assert.Equal(1, add.Merge()?.ConflictCount);
    }

    // A Latin-1 conflict keeps its original bytes in Output, and a change of one invalid byte counts (Swift 147).
    [Fact]
    public async Task NonUTF8BytesRoundTrip()
    {
        using var fx = await Repo.CreateAsync();
        // Latin-1: 0xE8/0xE9/0xEA all decode to U+FFFD, so only a byte comparison sees line 2 change.
        byte[][] @base = [[.. Utf8("caf"), 0xE9, 0x0A], [0x78, 0xE9, 0x0A], [0x6D, 0xE0, 0x0A], [0x74, 0xFF]];
        byte[][] a = [@base[0], [0x78, 0xE8, 0x0A], @base[2], @base[3]];
        byte[][] b = [@base[0], [0x78, 0xEA, 0x0A], @base[2], [0x74, 0xFE]];
        await fx.StageConflictAsync("latin1.txt", Join(@base), Join(a), Join(b));
        var source = await fx.LoadAsync("latin1.txt");
        Assert.IsType<ConflictContent.Text>(source.Content);
        var merge = Assert.IsType<ThreeWayMerge>(source.Merge());
        Assert.Equal(1, merge.ConflictCount);
        Assert.Equal(
            [MergeRegionKind.Unchanged, MergeRegionKind.Conflict, MergeRegionKind.Unchanged, MergeRegionKind.ChangedInB],
            merge.Regions.Select(region => region.Kind));
        // Unresolved: the base bytes for the conflict, B's bytes for B's one-sided change.
        Assert.Equal(Join([@base[0], @base[1], @base[2], b[3]]), merge.OutputData);
        merge.SetTicked(true, ThreeWayMerge.Side.A, 0);
        Assert.Equal(Join([a[0], a[1], a[2], b[3]]), merge.OutputData);
    }

    // A conflict with a NUL byte in a stage loads as binary, never as a text merge (Swift 171).
    [Fact]
    public async Task BinaryConflictIsNotText()
    {
        using var fx = await Repo.CreateAsync();
        await fx.StageConflictAsync("image.png", [0x89, 0x50, 0x00, 0x01], [0x89, 0x50, 0x00, 0x02], [0x89, 0x50, 0x00, 0x03]);
        var source = await fx.LoadAsync("image.png");
        var binary = Assert.IsType<ConflictContent.Binary>(source.Content);
        Assert.Equal([0x89, 0x50, 0x00, 0x01], binary.Base);
        Assert.Equal([0x89, 0x50, 0x00, 0x02], binary.A);
        Assert.Equal([0x89, 0x50, 0x00, 0x03], binary.B);
        Assert.Null(source.Merge());
    }

    // A stage over the size limit loads as too large with its stages and size, before any blob is read (Swift 188).
    [Fact]
    public async Task OverSizeLimitIsTooLarge()
    {
        using var fx = await Repo.CreateAsync();
        // A NUL in A: had the blobs been read, this would load as binary.
        byte[] a = [.. Enumerable.Repeat((byte)0x61, 99), 0x00];
        await fx.StageConflictAsync("big.bin", Utf8("base\n"), a, Utf8("b\n"));
        var source = await fx.LoadAsync("big.bin", sizeLimit: 50);
        var tooLarge = Assert.IsType<ConflictContent.TooLarge>(source.Content);
        Assert.Equal(100, tooLarge.Size);
        Assert.Equal([1, 2, 3], tooLarge.Stages.Order());
        Assert.Null(source.Merge());
        // At the limit is not over it: the stages are read.
        Assert.IsType<ConflictContent.Binary>((await fx.LoadAsync("big.bin", sizeLimit: 100)).Content);
        // Modify/delete over the limit: only the stages that exist (gone.txt has no B).
        var gone = Assert.IsType<ConflictContent.TooLarge>((await fx.LoadAsync("gone.txt", sizeLimit: 1)).Content);
        Assert.True(gone.Size > 1);
        Assert.Equal([1, 2], gone.Stages.Order());
    }

    // An unresolved conflict is written with git's markers while a resolved one keeps its chosen lines (Swift 216).
    [Fact]
    public async Task ConflictMarkersKeepResolvedLines()
    {
        using var fx = await Repo.CreateAsync();
        var merge = await fx.LongMergeAsync();
        var labels = new ConflictLabels("HEAD", "feature");
        // Nothing resolved: the file exactly as `git merge` left it in the working tree.
        var gitFile = await File.ReadAllBytesAsync(Path.Combine(fx.Folder, "long.txt"), Token);
        Assert.Equal(gitFile, merge.OutputDataWithConflictMarkers(labels));

        // A for #1: its chunk becomes main's line, #2 and #3 keep their markers byte for byte.
        merge.SetTicked(true, ThreeWayMerge.Side.A, 0);
        const string chunk1 =
            "<<<<<<< HEAD\nline 10: nội dung main\n=======\nline 10: nội dung feature\n>>>>>>> feature\n";
        var text = Encoding.UTF8.GetString(gitFile);
        var expected = text.Replace(chunk1, "line 10: nội dung main\n", StringComparison.Ordinal);
        Assert.NotEqual(text, expected);
        Assert.Equal(Utf8(expected), merge.OutputDataWithConflictMarkers(labels));
    }

    // A conflict on a last line without a line break gets one before each marker, and the last marker ends the file
    // (Swift 235).
    [Fact]
    public void ConflictMarkersAtEndWithoutFinalBreak()
    {
        var merge = new ThreeWayMerge(["x\n", "old"], ["x\n", "a"], ["x\n", "b"]);
        Assert.Equal(1, merge.UnresolvedCount);
        Assert.Equal(Utf8("x\nold"), merge.OutputData);
        var data = merge.OutputDataWithConflictMarkers(new ConflictLabels("HEAD", "feature"));
        Assert.Equal(Utf8("x\n<<<<<<< HEAD\na\n=======\nb\n>>>>>>> feature\n"), data);
    }

    // Reset() gives back the freshly loaded output (Swift 244).
    [Fact]
    public async Task ResetGivesFreshOutput()
    {
        using var fx = await Repo.CreateAsync();
        var fresh = await fx.LongMergeAsync();
        Assert.False(fresh.HasResolutions);
        var merge = fresh.Clone();
        merge.SetTicked(true, ThreeWayMerge.Side.A, 0);
        merge.SetTicked(true, ThreeWayMerge.Side.B, 1);
        merge.SetManualText("hand merged 70\n", merge.ConflictRegions[2]);
        Assert.True(merge.HasResolutions && merge.UnresolvedCount == 0);
        // Windows: the copy is independent and a ticked merge differs from the fresh one.
        Assert.False(fresh.HasResolutions);
        Assert.Equal(3, fresh.UnresolvedCount);
        Assert.NotEqual(fresh, merge);
        merge.Reset();
        Assert.False(merge.HasResolutions);
        Assert.Equal(3, merge.UnresolvedCount);
        Assert.Equal(fresh.OutputData, merge.OutputData);
        Assert.Equal(fresh, merge);
    }

    private static byte[] Join(byte[][] lines) => [.. lines.SelectMany(line => line)];
}
