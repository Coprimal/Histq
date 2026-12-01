// Key feature and security tests for the file editor's codec and open gate: unedited text round-trips byte exact
// (LF, CRLF, mixed, lone CR, no trailing newline, BOM), edits keep CRLF files CRLF and the BOM once, and the open gate
// refuses a symlink, binary and non-UTF-8 content, and a missing folder without creating it. Ported from
// EditableFileTests.swift at 52c12c9. Windows additions: the round trip through the disk read, EndingsKeepable on each
// break RichEditBox cannot keep, and a folder link (a junction on Windows, made without admin rights) refused as a
// parent and as the file itself. The save (RepoSession+Editor.swift writeEditedFile): bytes kept for a CRLF+BOM file
// with one line edited (its mode kept off Windows), the base contract (Modified, Deleted, Keep Mine), and a target
// that became a link between the read and the save refused with the link's target and the folders untouched.
using System.Text;

namespace Histq.Core.Tests;

public sealed class EditableFileTests
{
    private const long Limit = 1 << 20;

    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static EditableText Decode(byte[] data) => Assert.IsType<EditableText>(EditableText.Decode(data));

    private static void AssertRefused(EditableFileRefusalKind kind, string cwd, string path) =>
        Assert.Equal(kind, Assert.Throws<EditableFileRefusal>(() => EditableFile.Read(cwd, path, Limit)).Kind);

    private static void AssertSaveRefused(
        EditableFileRefusalKind kind, string cwd, string path, EditableText original, byte[]? baseBytes) =>
        Assert.Equal(kind, Assert.Throws<EditableFileRefusal>(
            () => EditableFile.Write(cwd, path, "edited\n", original, baseBytes)).Kind);

    /// <summary>The names in <paramref name="folder"/>, so a refusal can show no temp file was left.</summary>
    private static string[] Names(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    [Fact]
    public void UneditedTextRoundTripsByteExact()
    {
        (string Name, byte[] Data, EditableLineEnding Ending)[] table =
        [
            ("LF", Bytes("one\ntwo\n"), EditableLineEnding.Verbatim),
            ("CRLF", Bytes("one\r\ntwo\r\n"), EditableLineEnding.Crlf),
            ("mixed", Bytes("one\r\ntwo\nthree\r\n"), EditableLineEnding.Verbatim),
            ("lone CR", Bytes("one\rtwo\r\n"), EditableLineEnding.Verbatim),
            ("no trailing newline", Bytes("one\r\ntwo"), EditableLineEnding.Crlf),
            ("BOM", [.. Bom, .. Bytes("one\r\ntwo\r\n")], EditableLineEnding.Crlf),
            ("empty", [], EditableLineEnding.Verbatim),
        ];
        foreach (var row in table)
        {
            var codec = Decode(row.Data);
            Assert.True(codec.LineEnding == row.Ending, row.Name);
            Assert.True(codec.Encode(codec.Text).AsSpan().SequenceEqual(row.Data), row.Name);
        }

        Assert.Equal("a\nb\n", Decode(Bytes("a\r\nb\r\n")).Text);
        var bom = Decode([.. Bom, .. Bytes("x")]);
        Assert.True(bom.HasBom);
        Assert.Equal("x", bom.Text);
    }

    [Fact]
    public void EditsEncodeAsExpected()
    {
        // A CRLF file with an inserted line and a pasted CRLF line: CRLF everywhere, never CR CR LF.
        var crlf = Decode(Bytes("one\r\ntwo\r\n"));
        var edited = crlf.Encode("one\ninserted\npasted\r\ntwo\n");
        Assert.Equal(Bytes("one\r\ninserted\r\npasted\r\ntwo\r\n"), edited);
        Assert.True(edited.AsSpan().IndexOf(Bytes("\r\r\n")) < 0);

        // Text typed at the start of a BOM file, and a stray U+FEFF pasted there: the BOM leads, exactly once.
        var bom = Decode([.. Bom, .. Bytes("body\n")]);
        Assert.Equal([.. Bom, .. Bytes("typed body\n")], bom.Encode("typed body\n"));
        Assert.Equal([.. Bom, .. Bytes("typed body\n")], bom.Encode("\uFEFFtyped body\n"));

        // A file with no line break, edited with a Return: LF.
        var single = Decode(Bytes("one line"));
        Assert.Equal(EditableLineEnding.Verbatim, single.LineEnding);
        Assert.Equal(Bytes("one\nline"), single.Encode("one\nline"));
    }

    // Security: a symlink is refused, not followed; binary and non-UTF-8 content is refused; a missing folder is
    // refused and not created. The symlink case is skipped where Windows refuses to make a file symlink.
    [Fact]
    public void OpenGateRefusesUnsafeFiles()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        try
        {
            File.WriteAllBytes(Path.Combine(root, "target.txt"), Bytes("target\n"));
            File.WriteAllBytes(Path.Combine(root, "binary.bin"), [0x61, 0x00, 0x62]);
            File.WriteAllBytes(Path.Combine(root, "latin.txt"), [0x61, 0xC3, 0x28]);

            Assert.Equal(Bytes("target\n"), EditableFile.Read(root, "target.txt", Limit).Data);
            AssertRefused(EditableFileRefusalKind.Binary, root, "binary.bin");
            AssertRefused(EditableFileRefusalKind.NotUtf8, root, "latin.txt");
            AssertRefused(EditableFileRefusalKind.Missing, root, "gone/deeper/file.txt");
            Assert.False(Path.Exists(Path.Combine(root, "gone")));

            var link = Path.Combine(root, "link.txt");
            try
            {
                File.CreateSymbolicLink(link, Path.Combine(root, "target.txt"));
            }
            catch (Exception error) when (OperatingSystem.IsWindows()
                                          && error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip($"Windows refused a file symlink (no Developer Mode or admin): {error.Message}");
            }

            AssertRefused(EditableFileRefusalKind.Symlink, root, "link.txt");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    // The gate's byte-exact contract through the disk read: what Read returns is the file's bytes, and encoding its
    // unedited text gives them back.
    [Theory]
    [InlineData(true, "one\r\ntwo\r\nthree")]
    [InlineData(false, "one\ntwo\n")]
    public void DiskReadRoundTripsByteExact(bool bom, string body)
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        try
        {
            byte[] bytes = bom ? [.. Bom, .. Bytes(body)] : Bytes(body);
            File.WriteAllBytes(Path.Combine(root, "file.txt"), bytes);
            var (data, text) = EditableFile.Read(root, "file.txt", Limit);
            Assert.Equal(bytes, data);
            Assert.Equal(bom, text.HasBom);
            Assert.Equal(bytes, text.Encode(text.Text));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("one\ntwo\n", true)]
    [InlineData("one\r\ntwo\r\n", true)]
    [InlineData("one\r\ntwo\n", false)]
    [InlineData("one\rtwo", false)]
    [InlineData("one\u2028two", false)]
    [InlineData("one\u0085two", false)]
    [InlineData("one\vtwo", false)]
    [InlineData("one\ftwo", false)]
    public void EndingsKeepableOnlyForOneKindOfBreak(string text, bool keepable) =>
        Assert.Equal(keepable, EditableText.EndingsKeepable(Bytes(text)));

    // Security: a folder link (a junction on Windows, a symlink elsewhere) to a folder outside the worktree is never
    // followed: a file below it is an unsafe path, and the link itself is refused as a link.
    [Fact]
    public void FolderLinkIsRefused()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        var outside = Fixtures.MakeTempDirectory("HistqEditableOutside");
        try
        {
            File.WriteAllBytes(Path.Combine(outside, "secret.txt"), Bytes("secret\n"));
            Fixtures.MakeFolderLink(Path.Combine(root, "linked"), outside);

            AssertRefused(EditableFileRefusalKind.UnsafePath, root, "linked/secret.txt");
            AssertRefused(EditableFileRefusalKind.Symlink, root, "linked");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
            Fixtures.RemoveTempDirectory(outside);
        }
    }

    // The save keeps the file's bytes: a CRLF file with a BOM and no final newline, one line edited, is written CRLF
    // with the BOM once and still no final newline (an executable mode kept off Windows); the bytes returned are the new
    // base, and no temp file is left.
    [Fact]
    public void SaveKeepsBomEndingsAndFinalNewline()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        try
        {
            byte[] bytes = [.. Bom, .. Bytes("one\r\ntwo\r\nthree")];
            File.WriteAllBytes(Path.Combine(root, "file.txt"), bytes);
            const UnixFileMode Executable = (UnixFileMode)0b111_101_101;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(root, "file.txt"), Executable);
            }

            var (data, text) = EditableFile.Read(root, "file.txt", Limit);

            var written = EditableFile.Write(root, "file.txt", text.Text.Replace("two", "TWO", StringComparison.Ordinal), text, data);

            byte[] expected = [.. Bom, .. Bytes("one\r\nTWO\r\nthree")];
            Assert.Equal(expected, written);
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(root, "file.txt")));
            Assert.Equal(["file.txt"], Names(root));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(Executable, File.GetUnixFileMode(Path.Combine(root, "file.txt")));
            }

            // The returned bytes are the base of the next save.
            EditableFile.Write(root, "file.txt", "again", text, written);
            Assert.Equal([.. Bom, .. Bytes("again")], File.ReadAllBytes(Path.Combine(root, "file.txt")));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    // The Mac contract: with a base, a file changed on disk is Modified and left as it is, a removed file is Deleted
    // and not made again; Keep Mine (no base) overwrites a changed file, but a removed file or folder is still Deleted
    // and nothing is created. A NUL that Read would take as binary is refused before the disk.
    [Fact]
    public void SaveChecksTheBase()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        try
        {
            var file = Path.Combine(root, "file.txt");
            File.WriteAllBytes(file, Bytes("base\n"));
            var (data, text) = EditableFile.Read(root, "file.txt", Limit);

            File.WriteAllBytes(file, Bytes("theirs\n"));
            AssertSaveRefused(EditableFileRefusalKind.Modified, root, "file.txt", text, data);
            Assert.Equal(Bytes("theirs\n"), File.ReadAllBytes(file));
            File.WriteAllBytes(file, Bytes("base\nmore"));
            AssertSaveRefused(EditableFileRefusalKind.Modified, root, "file.txt", text, data);
            Assert.Equal(["file.txt"], Names(root));

            EditableFile.Write(root, "file.txt", "mine\n", text, baseBytes: null);
            Assert.Equal(Bytes("mine\n"), File.ReadAllBytes(file));

            Assert.Equal(
                EditableFileRefusalKind.Binary,
                Assert.Throws<EditableFileRefusal>(() => EditableFile.Write(root, "file.txt", "a\0b", text, null)).Kind);
            Assert.Equal(Bytes("mine\n"), File.ReadAllBytes(file));
            // Past the probe Read reopens it, so it saves.
            var late = new string('a', EditableFile.BinaryProbe) + "\0";
            EditableFile.Write(root, "file.txt", late, text, baseBytes: null);
            Assert.Equal(Bytes(late), File.ReadAllBytes(file));

            File.Delete(file);
            AssertSaveRefused(EditableFileRefusalKind.Deleted, root, "file.txt", text, data);
            AssertSaveRefused(EditableFileRefusalKind.Deleted, root, "file.txt", text, null);
            AssertSaveRefused(EditableFileRefusalKind.Deleted, root, "gone/file.txt", text, null);
            Assert.Empty(Names(root));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    // Security: between the read and the save, the file's folder became a folder link (a junction on Windows) to a
    // folder outside the worktree holding the same bytes: the save is refused, the link's target keeps its bytes, and
    // no temp file is left in either folder.
    [Fact]
    public void SaveRefusesAFolderThatBecameALink()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        var outside = Fixtures.MakeTempDirectory("HistqEditableOutside");
        try
        {
            var secret = Path.Combine(outside, "file.txt");
            File.WriteAllBytes(secret, Bytes("same\n"));
            Directory.CreateDirectory(Path.Combine(root, "dir"));
            File.WriteAllBytes(Path.Combine(root, "dir", "file.txt"), Bytes("same\n"));
            var (data, text) = EditableFile.Read(root, "dir/file.txt", Limit);

            Directory.Delete(Path.Combine(root, "dir"), recursive: true);
            Fixtures.MakeFolderLink(Path.Combine(root, "dir"), outside);
            AssertSaveRefused(EditableFileRefusalKind.UnsafePath, root, "dir/file.txt", text, data);
            AssertSaveRefused(EditableFileRefusalKind.UnsafePath, root, "dir/file.txt", text, null);
            AssertSaveRefused(EditableFileRefusalKind.Symlink, root, "dir", text, null);
            Assert.Equal(Bytes("same\n"), File.ReadAllBytes(secret));
            Assert.Equal(["file.txt"], Names(outside));
            Assert.Equal(["dir"], Names(root));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
            Fixtures.RemoveTempDirectory(outside);
        }
    }

    // Security: between the read and the save, the file became a symlink to a file outside the worktree holding the
    // same bytes: the save is refused, the link's target keeps its bytes, and no temp file is left in either folder.
    // Skipped where Windows refuses to make a file symlink.
    [Fact]
    public void SaveRefusesAFileThatBecameASymlink()
    {
        var root = Fixtures.MakeTempDirectory("HistqEditableFile");
        var outside = Fixtures.MakeTempDirectory("HistqEditableOutside");
        try
        {
            var secret = Path.Combine(outside, "file.txt");
            File.WriteAllBytes(secret, Bytes("same\n"));
            File.WriteAllBytes(Path.Combine(root, "file.txt"), Bytes("same\n"));
            var (data, text) = EditableFile.Read(root, "file.txt", Limit);

            File.Delete(Path.Combine(root, "file.txt"));
            try
            {
                File.CreateSymbolicLink(Path.Combine(root, "file.txt"), secret);
            }
            catch (Exception error) when (OperatingSystem.IsWindows()
                                          && error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip($"Windows refused a file symlink (no Developer Mode or admin): {error.Message}");
            }

            AssertSaveRefused(EditableFileRefusalKind.Symlink, root, "file.txt", text, data);
            AssertSaveRefused(EditableFileRefusalKind.Symlink, root, "file.txt", text, null);
            Assert.Equal(Bytes("same\n"), File.ReadAllBytes(secret));
            Assert.Equal(["file.txt"], Names(outside));
            Assert.Equal(["file.txt"], Names(root));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
            Fixtures.RemoveTempDirectory(outside);
        }
    }
}
