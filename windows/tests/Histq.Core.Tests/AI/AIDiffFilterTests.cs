// Ported from AIDiffFilterTests.swift at ee39bcc (gate C2). Security tests for the AI diff filter: a file matched by
// `.aiignore` never reaches an AI request, not its contents nor its header, whichever of its paths matches (a rename's
// old path, a C-quoted path, the header of a binary or mode-only entry, where any way to split an ambiguous header that
// matches drops it). Key core tests: folder and anchored patterns match as in gitignore, `**` spans folders, case is
// ignored only to over-exclude (a negated class matches when any case of the character is outside it), a symlinked or
// folder `.aiignore` throws and a missing one is null, a diff whose every file is ignored is reported as nothing left,
// and a lock file is cut to its header unless it is the only change.
//
// Windows rows (the Mac reads with O_NOFOLLOW, Windows checks the entry's attributes first): a junction `.aiignore` (a
// folder link, Windows only), a symlink one (made on the Mac too, skipped where Windows refuses to make one) and an
// over-64 KB one are refused; a file at the limit is read. A decomposed (NFD) name matches a composed pattern. A
// UTF-16 `.aiignore` (Windows PowerShell 5.1) is read by its BOM; invalid text or a NUL throws. A symlink `.aiignore`
// tracked in the index (checked out as a plain file under `core.symlinks=false`) throws, and an ignored
// `* Unmerged path` line of a conflicted file is dropped (not on the Mac at ee39bcc).
using System.Text;

namespace Histq.Core.Tests;

public sealed class AIDiffFilterTests
{
    private const string Readme =
        "diff --git a/README.md b/README.md\n"
        + "index 1111111..2222222 100644\n"
        + "--- a/README.md\n"
        + "+++ b/README.md\n"
        + "@@ -1 +1 @@\n"
        + "-Old title\n"
        + "+New title\n";

    // MARK: - .aiignore

    [Fact]
    public void IgnoredFileIsDroppedWhole()
    {
        const string secret = "diff --git a/secrets/key.pem b/secrets/key.pem\n"
                              + "index 1111111..2222222 100644\n"
                              + "--- a/secrets/key.pem\n"
                              + "+++ b/secrets/key.pem\n"
                              + "@@ -1 +1 @@\n"
                              + "-OLD-KEY\n"
                              + "+NEW-KEY\n";
        var result = AIPrompts.Filtered(secret + Readme, new AIIgnore("secrets/\n"));

        Assert.Equal(Readme + "[Histq: 1 files left out by .aiignore]\n", result);
    }

    [Fact]
    public void RenameMatchedByOldPath()
    {
        const string rename = "diff --git a/secrets/key.pem b/public/key.pem\n"
                              + "similarity index 100%\n"
                              + "rename from secrets/key.pem\n"
                              + "rename to public/key.pem\n";
        var result = AIPrompts.Filtered(rename + Readme, new AIIgnore("/secrets\n"));

        Assert.Equal(Readme + "[Histq: 1 files left out by .aiignore]\n", result);
    }

    [Fact]
    public void QuotedPathIsUnquoted()
    {
        const string quoted = "diff --git \"a/caf\\303\\251/key.pem\" \"b/caf\\303\\251/key.pem\"\n"
                              + "index 1111111..2222222 100644\n"
                              + "--- \"a/caf\\303\\251/key.pem\"\n"
                              + "+++ \"b/caf\\303\\251/key.pem\"\n"
                              + "@@ -1 +1 @@\n"
                              + "-OLD-KEY\n"
                              + "+NEW-KEY\n";
        var result = AIPrompts.Filtered(quoted + Readme, new AIIgnore("/café/\n"));

        Assert.Equal(Readme + "[Histq: 1 files left out by .aiignore]\n", result);
    }

    [Fact]
    public void HeaderOnlyEntriesFailClosed()
    {
        const string diff = "diff --git a/secret keys/id rsa b/secret keys/id rsa\n"
                            + "index 1111111..2222222 100644\n"
                            + "Binary files a/secret keys/id rsa and b/secret keys/id rsa differ\n"
                            + "diff --git a/secret keys/run me.sh b/secret keys/run me.sh\n"
                            + "old mode 100644\n"
                            + "new mode 100755\n"
                            + "diff --git a/x b/secret keys/y b/x b/secret keys/y\n"
                            + "old mode 100644\n"
                            + "new mode 100755\n"
                            + "diff --git a/my notes.bin b/my notes.bin\n"
                            + "index 1111111..2222222 100644\n"
                            + "Binary files a/my notes.bin and b/my notes.bin differ\n";
        var result = AIPrompts.Filtered(diff, new AIIgnore("/secret keys/\n"));

        Assert.Equal("diff --git a/my notes.bin b/my notes.bin\n"
                     + "index 1111111..2222222 100644\n"
                     + "Binary files a/my notes.bin and b/my notes.bin differ\n"
                     + "[Histq: 3 files left out by .aiignore]\n", result);
    }

    [Fact]
    public void FolderAndAnchoredPatterns()
    {
        var ignore = new AIIgnore("# keys\n\nsecrets/\n/config/keys\n!secrets/public.pem\n");

        Assert.True(ignore.Matches("secrets/a/key.pem"));
        Assert.True(ignore.Matches("lib/secrets/b.pem"));
        Assert.True(ignore.Matches("secrets/public.pem"));
        Assert.True(ignore.Matches("config/keys/x.json"));
        Assert.False(ignore.Matches("src/secrets.swift"));
        Assert.False(ignore.Matches("secrets"));
        Assert.False(ignore.Matches("app/config/keys/x.json"));
    }

    [Fact]
    public void GlobPatterns()
    {
        var ignore = new AIIgnore("**/build/*.log\ndocs/**\na/**/b\n/root.txt\nnotes-?.md\n");

        Assert.True(ignore.Matches("build/x.log"));
        Assert.True(ignore.Matches("x/y/build/x.log"));
        Assert.False(ignore.Matches("build/sub/x.log"));
        Assert.True(ignore.Matches("docs/a/b.md"));
        Assert.False(ignore.Matches("docs"));
        Assert.True(ignore.Matches("a/b"));
        Assert.True(ignore.Matches("a/x/y/b"));
        Assert.True(ignore.Matches("root.txt"));
        Assert.False(ignore.Matches("sub/root.txt"));
        Assert.True(ignore.Matches("deep/notes-1.md"));
        Assert.False(ignore.Matches("notes-12.md"));
    }

    [Fact]
    public void ClassesEscapesAndCase()
    {
        var ignore = new AIIgnore(string.Join("\n",
            "*.[pk]em", "id_[!d]sa*", "v[0-9].txt", "w[!0-9].txt", "\\#notes", "\\!important", "trail\\ ", "Secret.TXT"));

        Assert.True(ignore.Matches("keys/a.pem"));
        Assert.True(ignore.Matches("a.kem"));
        Assert.False(ignore.Matches("a.xem"));
        Assert.True(ignore.Matches("id_rsa.pub"));
        // `D` is outside `[!d]`: a negated class matches any letter that has another case.
        Assert.True(ignore.Matches("id_dsa"));
        Assert.False(ignore.Matches("w7.txt"));
        Assert.True(ignore.Matches("wx.txt"));
        Assert.True(ignore.Matches("v7.txt"));
        Assert.False(ignore.Matches("vx.txt"));
        Assert.True(ignore.Matches("#notes"));
        Assert.True(ignore.Matches("!important"));
        Assert.False(ignore.Matches("important"));
        Assert.True(ignore.Matches("trail "));
        Assert.False(ignore.Matches("trail"));
        Assert.True(ignore.Matches("docs/secret.txt"));
        Assert.True(ignore.Matches("KEY.PEM"));
    }

    [Fact]
    public void NegatedClassIgnoresCaseOnlyToExclude()
    {
        Assert.True(new AIIgnore("[!a]*").Matches("Apple"));
        Assert.True(new AIIgnore("[!A-Z]*").Matches("foo"));
        Assert.True(new AIIgnore("secret-[!a]*").Matches("secret-Apple.txt"));
    }

    // MARK: - Loading .aiignore and nothing left

    /// <summary>A fresh temporary worktree folder; <paramref name="body"/> gets it and it is removed afterwards.</summary>
    private static void WithWorktree(Action<string> body)
    {
        var dir = Fixtures.MakeTempDirectory("histq-aiignore");
        try
        {
            body(dir);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(dir);
        }
    }

    [Fact]
    public void MissingAIIgnoreIsNull()
    {
        WithWorktree(dir =>
        {
            Assert.Null(AIIgnore.Load(dir));
            File.WriteAllBytes(Path.Combine(dir, ".aiignore"), "secrets/\n"u8.ToArray());
            Assert.Equal(new AIIgnore("secrets/\n"), AIIgnore.Load(dir));
        });
    }

    [Fact]
    public void SymlinkedAIIgnoreThrows()
    {
        WithWorktree(dir =>
        {
            var target = Path.Combine(dir, "patterns.txt");
            File.WriteAllBytes(target, "secrets/\n"u8.ToArray());
            try
            {
                File.CreateSymbolicLink(Path.Combine(dir, ".aiignore"), target);
            }
            catch (Exception error) when (OperatingSystem.IsWindows()
                                          && error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip($"Windows refused a file symlink (no Developer Mode or admin): {error.Message}");
            }

            Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
        });
    }

    [Fact]
    public void FolderAIIgnoreThrows()
    {
        WithWorktree(dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, ".aiignore"));
            Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
        });
    }

    [Fact]
    public void EveryFileIgnoredIsNothingLeft()
    {
        var ignore = new AIIgnore("README.md\n");

        Assert.Null(AIPrompts.FilteredUnlessAllIgnored(Readme, ignore));
        Assert.Equal(Readme, AIPrompts.FilteredUnlessAllIgnored(Readme, null));
        Assert.Equal("", AIPrompts.FilteredUnlessAllIgnored("", ignore));
    }

    // MARK: - Skip list

    [Fact]
    public void LockFileIsCutUnlessAlone()
    {
        const string lockFile = "diff --git a/web/package-lock.json b/web/package-lock.json\n"
                                + "index 1111111..2222222 100644\n"
                                + "--- a/web/package-lock.json\n"
                                + "+++ b/web/package-lock.json\n"
                                + "@@ -1 +1 @@\n"
                                + "-\"version\": \"1.0.0\"\n"
                                + "+\"version\": \"1.0.1\"\n";

        Assert.Equal("diff --git a/web/package-lock.json b/web/package-lock.json\n"
                     + "[Histq: contents of this generated or lock file left out]\n" + Readme,
            AIPrompts.Filtered(lockFile + Readme, null));
        Assert.Equal(lockFile, AIPrompts.Filtered(lockFile, null));
    }

    // MARK: - Windows rows

    /// <summary>Windows: a junction named <c>.aiignore</c> (a folder link git and Windows walk as a plain folder) is
    /// refused, even when it points at a folder holding patterns. Junctions exist on Windows only.</summary>
    [Fact]
    public void JunctionAIIgnoreThrows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist on Windows only.");
        WithWorktree(dir =>
        {
            var target = Path.Combine(dir, "patterns");
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(target, "x"), "secrets/\n"u8.ToArray());
            var link = Path.Combine(dir, ".aiignore");
            Fixtures.MakeFolderLink(link, target);
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));

            Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
        });
    }

    /// <summary>A symlink <c>.aiignore</c> to a file outside the worktree is refused, so a link never brings in rules
    /// (or reads) from elsewhere; the attributes of the entry itself, not of its target, decide.</summary>
    [Fact]
    public void SymlinkOutsideTheWorktreeThrows()
    {
        WithWorktree(dir =>
        {
            var outside = Fixtures.MakeTempDirectory("histq-aiignore-outside");
            try
            {
                var target = Path.Combine(outside, "patterns.txt");
                File.WriteAllBytes(target, "secrets/\n"u8.ToArray());
                try
                {
                    File.CreateSymbolicLink(Path.Combine(dir, ".aiignore"), target);
                }
                catch (Exception error) when (OperatingSystem.IsWindows()
                                              && error is IOException or UnauthorizedAccessException)
                {
                    Assert.Skip($"Windows refused a file symlink (no Developer Mode or admin): {error.Message}");
                }

                Assert.True(File.GetAttributes(Path.Combine(dir, ".aiignore")).HasFlag(FileAttributes.ReparsePoint));
                Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
            }
            finally
            {
                Fixtures.RemoveTempDirectory(outside);
            }
        });
    }

    [Fact]
    public void OversizedAIIgnoreThrows()
    {
        WithWorktree(dir =>
        {
            var path = Path.Combine(dir, ".aiignore");
            var atLimit = Encoding.UTF8.GetBytes("secrets/\n" + new string('#', AIIgnore.LoadLimit - 9));
            Assert.Equal(AIIgnore.LoadLimit, atLimit.Length);
            File.WriteAllBytes(path, atLimit);
            Assert.Equal(new AIIgnore("secrets/\n"), AIIgnore.Load(dir));

            File.WriteAllBytes(path, [.. atLimit, (byte)'\n']);
            Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
        });
    }

    /// <summary>Windows: <c>Matches</c> reads a path written with <c>\</c> as a <c>/</c> path too, and ignores case
    /// (over-excluding is the safe error).</summary>
    [Theory]
    [InlineData("secrets\\key.pem")]
    [InlineData("SECRETS/Key.txt")]
    [InlineData("config\\keys\\x.json")]
    [InlineData("Config/Keys/x.json")]
    public void IgnoreMatchesWindowsPathForms(string path)
    {
        var ignore = new AIIgnore("secrets/\n/config/keys\n");
        Assert.True(ignore.Matches(path));
    }

    /// <summary>Windows: a <c>.aiignore</c> written by Windows PowerShell 5.1 (UTF-16LE with a BOM) or in UTF-16BE is
    /// read by its BOM, so its rules hold.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Utf16AIIgnoreIsReadByItsBom(bool bigEndian)
    {
        WithWorktree(dir =>
        {
            var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
            File.WriteAllBytes(Path.Combine(dir, ".aiignore"),
                [.. encoding.GetPreamble(), .. encoding.GetBytes("secrets/\r\n")]);

            var ignore = AIIgnore.Load(dir);

            Assert.NotNull(ignore);
            Assert.True(ignore.Matches("secrets/x"));
            Assert.False(ignore.Matches("other/x"));
        });
    }

    /// <summary>Windows: a UTF-8 BOM is dropped; invalid UTF-8, a NUL, a UTF-32 BOM or a cut UTF-16 file throws, so
    /// misread patterns never let an ignored file through.</summary>
    [Fact]
    public void UnreadableAIIgnoreTextThrows()
    {
        WithWorktree(dir =>
        {
            var path = Path.Combine(dir, ".aiignore");
            File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. "secrets/\n"u8]);
            Assert.Equal(new AIIgnore("secrets/\n"), AIIgnore.Load(dir));

            byte[][] unreadable =
            [
                [.. "secrets/\n"u8, 0xC3, 0x28, (byte)'\n'],
                [.. "secrets/\0\n"u8],
                [0xFF, 0xFE, 0x00, 0x00, (byte)'s', 0, 0, 0],
                [0xFF, 0xFE, (byte)'s', 0, (byte)'/'],
            ];
            foreach (var bytes in unreadable)
            {
                File.WriteAllBytes(path, bytes);
                Assert.Throws<AIIgnore.LoadError>(() => AIIgnore.Load(dir));
            }
        });
    }

    /// <summary>A temp repo (hermetic environment, no commits) for <see cref="AIIgnore.LoadAsync"/>.</summary>
    private static async Task WithRepoAsync(
        Func<string, GitRunner, Dictionary<string, string>, Func<string[], byte[]?, Task<string>>, Task> body)
    {
        var folder = Fixtures.MakeTempDirectory("histq-aiignore-repo");
        try
        {
            var repo = Path.Combine(folder, "repo");
            var home = Path.Combine(folder, "home");
            Directory.CreateDirectory(repo);
            Directory.CreateDirectory(home);
            var env = Fixtures.HermeticEnvironment(home);
            env["GIT_CEILING_DIRECTORIES"] = folder;
            var runner = new GitRunner(await Fixtures.GitAsync());
            async Task<string> Git(string[] args, byte[]? stdin) =>
                (await runner.RunAsync(args, repo, env, stdin, TimeSpan.FromSeconds(30),
                    ct: TestContext.Current.CancellationToken)).Text.Trim();
            await body(repo, runner, env, Git);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    /// <summary>Windows: with <c>core.symlinks=false</c> (Git for Windows' default) a committed symlink
    /// <c>.aiignore</c> is checked out as a plain file holding the link's target path; its index entry (mode 120000, in
    /// either case) makes <see cref="AIIgnore.LoadAsync"/> throw instead of reading that path as the rules.</summary>
    [Theory]
    [InlineData(".aiignore")]
    [InlineData(".AIIGNORE")]
    public async Task TrackedSymlinkAIIgnoreThrows(string entry)
    {
        await WithRepoAsync(async (repo, runner, env, git) =>
        {
            await git(["init", "-q"], null);
            await git(["config", "core.symlinks", "false"], null);
            var blob = await git(["hash-object", "-w", "--stdin"], "patterns.txt"u8.ToArray());
            await git(["update-index", "--add", "--cacheinfo", $"120000,{blob},{entry}"], null);
            File.WriteAllBytes(Path.Combine(repo, ".aiignore"), "patterns.txt"u8.ToArray());

            Assert.NotNull(AIIgnore.Load(repo));
            await Assert.ThrowsAsync<AIIgnore.LoadError>(() =>
                AIIgnore.LoadAsync(repo, runner, env, TestContext.Current.CancellationToken));
        });
    }

    /// <summary>A missing <c>.aiignore</c> is null; an untracked or tracked regular one is read; outside a repo (git
    /// fails) one throws.</summary>
    [Fact]
    public async Task LoadAsyncReadsRegularAIIgnore()
    {
        await WithRepoAsync(async (repo, runner, env, git) =>
        {
            var ct = TestContext.Current.CancellationToken;
            File.WriteAllBytes(Path.Combine(repo, ".aiignore"), "secrets/\n"u8.ToArray());
            await Assert.ThrowsAsync<AIIgnore.LoadError>(() => AIIgnore.LoadAsync(repo, runner, env, ct));

            await git(["init", "-q"], null);
            Assert.Equal(new AIIgnore("secrets/\n"), await AIIgnore.LoadAsync(repo, runner, env, ct));
            await git(["add", ".aiignore"], null);
            Assert.Equal(new AIIgnore("secrets/\n"), await AIIgnore.LoadAsync(repo, runner, env, ct));
            File.Delete(Path.Combine(repo, ".aiignore"));
            Assert.Null(await AIIgnore.LoadAsync(repo, runner, env, ct));
        });
    }

    /// <summary>Windows: git's diff writes <c>* Unmerged path &lt;path&gt;</c> (raw, or read C-quoted) for a conflicted
    /// file outside any entry; an ignored one is dropped and counted, another one kept, and a diff of unmerged paths
    /// whose one path is not ignored is not reported as all ignored.</summary>
    [Fact]
    public void IgnoredUnmergedPathIsDropped()
    {
        var ignore = new AIIgnore("secrets/\n/café/\n");
        const string diff = "* Unmerged path secrets/key one.pem\n"
                            + "* Unmerged path \"caf\\303\\251/x.txt\"\n"
                            + "* Unmerged path notes/todo.txt\n"
                            + Readme;

        var result = AIPrompts.Filtered(diff, ignore);

        Assert.Equal("* Unmerged path notes/todo.txt\n" + Readme + "[Histq: 2 files left out by .aiignore]\n", result);
        Assert.Equal("* Unmerged path notes/todo.txt\n[Histq: 1 files left out by .aiignore]\n",
            AIPrompts.FilteredUnlessAllIgnored(
                "* Unmerged path secrets/a.txt\n* Unmerged path notes/todo.txt\n", ignore));
        Assert.Null(AIPrompts.FilteredUnlessAllIgnored("* Unmerged path secrets/a.txt\n", ignore));
    }

    /// <summary>Windows: a <c>Submodule &lt;path&gt; ...</c> summary (<c>diff.submodule=log</c>, outside any entry) is an
    /// entry of its own with its log lines: an ignored one (its raw path with spaces, a quoted one, or one only a
    /// folders-only rule matches) is dropped and counted, another one kept; one whose path is all that is ignored is
    /// reported as all ignored.</summary>
    [Fact]
    public void IgnoredSubmoduleSummaryIsDropped()
    {
        var ignore = new AIIgnore("vendor/secret/\nsecrets/\n/café/\n");
        const string diff = "Submodule vendor/secret 1234567..89abcde:\n"
                            + "  > Rotate the keys\n"
                            + "Submodule secrets/key store contains modified content\n"
                            + "Submodule \"caf\\303\\251/x y\" 1234567...89abcde (commits not present)\n"
                            + "Submodule my sub 0000000...89abcde (new submodule)\n"
                            + Readme;

        var result = AIPrompts.Filtered(diff, ignore);

        Assert.Equal("Submodule my sub 0000000...89abcde (new submodule)\n" + Readme
                     + "[Histq: 3 files left out by .aiignore]\n", result);
        Assert.Null(AIPrompts.FilteredUnlessAllIgnored("Submodule vendor/secret 1234567..89abcde:\n", ignore));
    }

    /// <summary>A decomposed (NFD) file name matches a composed (NFC) pattern, as Swift compares Characters.</summary>
    [Fact]
    public void DecomposedNameMatchesComposedPattern()
    {
        var ignore = new AIIgnore("/café/\nrésumé.txt\n");
        Assert.True(ignore.Matches("café/key.pem"));
        Assert.True(ignore.Matches("docs/résumé.txt"));
    }

    /// <summary>The digest is the Mac's (the AI chat JSON carries it across systems): "none" without a file, a
    /// SHA-256 of the length-prefixed rules otherwise, comments and blank lines not counted.</summary>
    [Fact]
    public void DigestIsTheMacs()
    {
        Assert.Equal("none", AIIgnore.Digest(null));
        var digest = AIIgnore.Digest(new AIIgnore("secrets/\n"));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("011;7:secrets"u8)), digest);
        Assert.Equal(digest, AIIgnore.Digest(new AIIgnore("# keys\n\nsecrets/\n")));
    }

    // MARK: - Bounded matching (Windows, phase 4 carried)

    /// <summary>100 rules, half anchored with a <c>**</c> (the costly kind), none matching the paths below.</summary>
    private static AIIgnore HundredRules() => new(string.Join("\n", Enumerable.Range(0, 100).Select(index =>
        index % 2 == 0 ? $"conf{index}/**/key{index}/*.pem" : $"secret{index}.txt")));

    /// <summary>A path over 4096 characters or 512 parts is treated as ignored without being read; one at the limits
    /// is read as usual.</summary>
    [Fact]
    public void MatchesTreatsAPathOverTheCapsAsIgnored()
    {
        var ignore = new AIIgnore("secret.txt\n");
        var atParts = string.Concat(Enumerable.Repeat("a/", 511)) + "b";
        var overParts = string.Concat(Enumerable.Repeat("a/", 512)) + "b";
        var overPartsBackslash = string.Concat(Enumerable.Repeat("a\\", 512)) + "b";
        var atLength = new string('q', 4096);
        var overLength = new string('q', 4097);

        Assert.False(ignore.Matches(atParts));
        Assert.True(ignore.Matches(overParts));
        Assert.True(ignore.Matches(overPartsBackslash));
        Assert.False(ignore.Matches(atLength));
        Assert.True(ignore.Matches(overLength));
    }

    /// <summary>One match is charged to a work budget (quadratic in a path's folders; a 512-folder path under 100
    /// rules took about 9 s unbounded): a 256- or 512-folder path is treated as ignored at once, a 25-folder one is read
    /// as usual.</summary>
    [Fact]
    public void MatchesBoundsTheWorkPerPath()
    {
        var ignore = HundredRules();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.True(ignore.Matches(string.Concat(Enumerable.Repeat("aaaaaaa/", 255)) + "f.txt"));
        Assert.True(ignore.Matches(string.Concat(Enumerable.Repeat("aaaaaaa/", 511)) + "f.txt", orFolder: true));

        // Generous, so a busy machine never fails it.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
        Assert.False(ignore.Matches(string.Concat(Enumerable.Repeat("folder/", 25)) + "f.txt"));
        Assert.True(ignore.Matches("conf4/" + string.Concat(Enumerable.Repeat("folder/", 25)) + "key4/x.pem"));
    }

    /// <summary>A word is charged for the folders it is actually read from, not for every folder a <c>\</c> makes (that
    /// overcharged a Windows path about twice), so a 25-folder <c>C:\...</c> path under 100 rules stays.</summary>
    [Fact]
    public void ADeepWindowsPathUnderAHundredRulesIsKept()
    {
        var folders = string.Concat(Enumerable.Range(1, 25).Select(index => $"folder{index:D2}\\"));
        var line = $"C:\\{folders}file.ts(3,1): error TS1005";

        Assert.Equal(line, AIPrompts.DroppingIgnoredLines(line, HundredRules()));
        Assert.StartsWith("(1 line naming", AIPrompts.DroppingIgnoredLines(
            $"C:\\{folders}secret7.txt(3,1): error TS1005", HundredRules()), StringComparison.Ordinal);
    }

    /// <summary>The rule count a cost charges is clamped and the cost saturates, so it never overflows; a budget spent
    /// past zero stays spent.</summary>
    [Fact]
    public void WorkCostNeverOverflows()
    {
        var ignore = new AIIgnore(string.Join("\n", Enumerable.Range(0, 20_000).Select(index => $"r{index}.txt")));

        Assert.Equal(AIIgnore.MaxChargedRules * (1L * 1 * (16 + 1) + 256), ignore.Cost(1, 1, 1));
        Assert.Equal(long.MaxValue, ignore.Cost(1_000_000, 1_000_000, 1_000_000));
        var budget = new AIPrompts.WorkBudget(AIPrompts.MaxLineWork);
        Assert.False(budget.Spend(long.MaxValue));
        Assert.False(budget.Spend(long.MaxValue));
        Assert.False(budget.Spend(1));
        Assert.True(AIPrompts.NamesIgnored(Enumerable.Repeat("a", 2_000).ToArray(), ignore));
    }
}
