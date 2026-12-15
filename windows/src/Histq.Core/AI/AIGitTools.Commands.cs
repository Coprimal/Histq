// The six commands of the read-only git tools (`git_log`, `git_show`/`git_diff`, `git_grep`, `read_file`,
// `git_blame`): see AIGitTools.cs for the contract. Ported from AIGitTools.swift at ee39bcc. Windows: each piece of
// output is redacted (`Redacted`) before it is measured against the cap or cut.
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static partial class AIGitTools
{
    /// <summary><c>git log</c> from <paramref name="commit"/>, each commit with its changed files (<c>-z --name-only</c>,
    /// ignored paths dropped). A header carries a per-call random token, so a path can never pass for one. With
    /// <paramref name="pickaxe"/> (<c>-S…</c>/<c>-G…</c>), git lists only the matching files (with
    /// <paramref name="path"/>, only the files under it), and a commit whose listed files are all ignored (or
    /// unparseable) is dropped silently; the count and the cap apply to the commits kept, so neither tells whether one
    /// was dropped.</summary>
    private static async Task<(string, string)> LogAsync(
        string commit, string? path, string? pickaxe, int count, Git git, AIIgnore? ignore)
    {
        var token = AIPrompts.RandomToken();
        List<string> args =
        [
            "--literal-pathspecs", "log", "--no-color", "--no-show-signature", "--no-notes", "--no-follow",
            "--no-diff-merges", "--no-renames", "--no-relative", "--no-ext-diff", "--no-textconv", "-z",
            "--name-only", "--date=short", $"--format={token}%H%n%ad%n%an%n%s",
            .. Optional(pickaxe), "--end-of-options", commit, "--", .. Optional(path),
        ];

        var list = new LogList(count, needsVisibleFile: pickaxe is not null || path is not null);
        // A record cut at `RawLimit` is dropped with the commit it belongs to.
        if (await git.ReadAsync(args, 0, record =>
            {
                if (record.StartsWith(token, StringComparison.Ordinal))
                {
                    if (!list.Finish())
                        return false;
                    list.Start(record[token.Length..]);
                    return true;
                }

                list.Add(record, ignore);
                return true;
            }).ConfigureAwait(false))
        {
            list.Cut = true;
        }

        if (!list.Cut)
            list.Finish();
        if (list.Output.Length == 0)
            return (list.Cut ? CutNote : "No commits found.", "0 commits");
        var text = list.Output.ToString();
        return (list.Cut ? text + "\n" + CutNote : text, Counted(list.Kept, "commit"));
    }

    /// <summary>The commits <see cref="LogAsync"/> keeps, rendered as they are read.</summary>
    private sealed class LogList(int limit, bool needsVisibleFile)
    {
        private sealed class Entry(string[] header)
        {
            public string[] Header { get; } = header;
            public List<string> Paths { get; } = [];
            public bool FirstPath { get; set; } = true;
            public bool Broken { get; set; }
        }

        private Entry? _current;
        private int _bytes;

        public StringBuilder Output { get; } = new();
        public int Kept { get; private set; }
        public bool Cut { get; set; }

        /// <summary>A new commit from its header (<c>%H</c>, <c>%ad</c>, <c>%an</c>, <c>%s</c> on lines, the token
        /// removed).</summary>
        public void Start(string header)
        {
            var fields = header.Split('\n');
            _current = new Entry(fields)
            {
                Broken = fields.Length < 3 || !GitOperations.IsObjectID(fields[0]),
            };
        }

        /// <summary>One file of the current commit, unless <c>.aiignore</c> excludes it or it can't be read for
        /// sure.</summary>
        public void Add(string record, AIIgnore? ignore)
        {
            if (_current is not { } entry)
                return;
            var name = record;
            if (entry.FirstPath)
            {
                // git starts a commit's file list with a newline; without it the record can't be read for sure.
                if (!name.StartsWith('\n'))
                {
                    entry.Broken = true;
                    return;
                }

                name = name[1..];
                entry.FirstPath = false;
            }

            if (VisiblePath(name, ignore) is { } visible)
                entry.Paths.Add(visible);
        }

        /// <summary>Adds the finished current commit (with a pickaxe or a path, only when one of its files is shown);
        /// false once the count or the cap is reached.</summary>
        public bool Finish()
        {
            if (_current is not { } entry)
                return true;
            _current = null;
            if (entry.Broken || (needsVisibleFile && entry.Paths.Count == 0))
                return true;
            var subject = entry.Header.Length > 3 ? entry.Header[3] : "";
            var more = entry.Paths.Count - MaxLogFiles;
            var text = new StringBuilder($"{entry.Header[0]} {entry.Header[1]} {entry.Header[2]}\n    {subject}\n");
            foreach (var file in entry.Paths.Take(MaxLogFiles))
                text.Append($"    file: {file}\n");
            if (more > 0)
                text.Append($"    [Histq: {more} more files]\n");
            var rendered = Redacted(text.ToString());
            var size = AIPrompts.Utf8(rendered);
            if (_bytes + size + 1 > Room)
            {
                Cut = true;
                return false;
            }

            if (Output.Length > 0)
            {
                Output.Append('\n');
                _bytes++;
            }

            Output.Append(rendered);
            _bytes += size;
            Kept++;
            return Kept < limit;
        }
    }

    /// <summary>A patch-producing command (<c>show</c>/<c>diff</c> with <c>DiffReader.FormatOptions</c>): read up to
    /// <see cref="RawLimit"/>, filtered with <c>.aiignore</c> (<see cref="AIPrompts.Filtered"/>), redacted, then cut at
    /// line boundaries to <see cref="MaxOutputBytes"/>.</summary>
    private static async Task<(string, string)> DiffAsync(IReadOnlyList<string> args, Git git, AIIgnore? ignore)
    {
        var raw = new StringBuilder();
        var rawBytes = 0;
        var cut = false;
        if (await git.ReadAsync(args, (byte)'\n', line =>
            {
                var size = AIPrompts.Utf8(line) + 1;
                if (rawBytes + size > RawLimit)
                {
                    cut = true;
                    return false;
                }

                raw.Append(line).Append('\n');
                rawBytes += size;
                return true;
            }).ConfigureAwait(false))
        {
            cut = true;
        }

        // Windows: redacted after the filter (which reads the paths as git wrote them), before the cut.
        var kept = Redacted(AIPrompts.Filtered(raw.ToString(), ignore));
        var text = AIPrompts.Budgeted(kept, Room);
        if (cut)
            text += CutNote + "\n";
        var files = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(line =>
            line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("diff --cc ", StringComparison.Ordinal)
            || line.StartsWith("diff --combined ", StringComparison.Ordinal));
        return (text.Length == 0 ? "No changes." : text, Counted(files, "file"));
    }

    /// <summary><c>git grep --null</c> in <paramref name="commit"/>: each record is
    /// <c>&lt;commit&gt;:&lt;path&gt;\0&lt;line&gt;\0&lt;text&gt;</c>, read verbatim; a record that is not exactly that,
    /// or whose path is ignored, is dropped silently.</summary>
    private static async Task<(string, string)> GrepAsync(
        string pattern, bool isFixed, string commit, string? path, Git git, AIIgnore? ignore)
    {
        List<string> args =
        [
            "--literal-pathspecs", "grep", "--null", "--no-color", "--full-name", "--no-column",
            "--no-recurse-submodules", "--no-textconv", "-n", "-I", isFixed ? "-F" : "-E", "-e", pattern, commit, "--",
            .. Optional(path),
        ];
        var prefix = commit + ":";
        var output = new StringBuilder();
        var bytes = 0;
        var matches = 0;
        var cut = false;
        if (await git.ReadAsync(args, (byte)'\n', line =>
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
                var pathEnd = line.IndexOf('\0', prefix.Length);
                var numberEnd = pathEnd < 0 ? -1 : line.IndexOf('\0', pathEnd + 1);
                if (numberEnd <= pathEnd + 1 || line.AsSpan(pathEnd + 1, numberEnd - pathEnd - 1).ContainsAnyExcept(Digits))
                    return true;
                if (VisiblePath(line[prefix.Length..pathEnd], ignore) is not { } name)
                    return true;

                var number = line[(pathEnd + 1)..numberEnd];
                var entry = Redacted($"{name}:{number}: {Shortened(Redacted(line[(numberEnd + 1)..]))}\n");
                var size = AIPrompts.Utf8(entry);
                if (bytes + size > Room)
                {
                    cut = true;
                    return false;
                }

                output.Append(entry);
                bytes += size;
                matches++;
                return true;
            }, noMatchIsEmpty: true, stopAtCutLine: false).ConfigureAwait(false))
        {
            cut = true;
        }

        if (output.Length == 0)
            return (cut ? CutNote : "No matches.", "0 matches");
        return (cut ? output + CutNote + "\n" : output.ToString(), Counted(matches, "match", "matches"));
    }

    private static readonly System.Buffers.SearchValues<char> Digits =
        System.Buffers.SearchValues.Create("0123456789");

    /// <summary>The lines <paramref name="range"/> of the blob <c>&lt;commit&gt;:&lt;path&gt;</c> (checked to be a
    /// blob), numbered.</summary>
    private static async Task<(string, string)> ReadFileAsync(
        string commit, string path, (int Start, int End) range, Git git)
    {
        var output = new StringBuilder();
        var bytes = 0;
        var number = 0;
        var shown = 0;
        var cut = false;
        var binary = false;
        if (await git.ReadAsync(["--literal-pathspecs", "cat-file", "blob", $"{commit}:{path}"], (byte)'\n', line =>
            {
                if (line.Contains('\0', StringComparison.Ordinal))
                {
                    binary = true;
                    return false;
                }

                number++;
                if (number < range.Start)
                    return true;
                if (number > range.End)
                    return false;
                var entry = $"{number}\t{Shortened(Redacted(line))}\n";
                var size = AIPrompts.Utf8(entry);
                if (bytes + size > Room)
                {
                    cut = true;
                    return false;
                }

                output.Append(entry);
                bytes += size;
                shown++;
                return true;
            }, stopAtCutLine: false).ConfigureAwait(false))
        {
            cut = true;
        }

        if (binary)
            throw new ToolRefusal(ToolError.Binary);
        if (shown == 0 && !cut)
            return (number == 0 ? "The file is empty." : $"The file has only {Counted(number, "line")}.", "0 lines");
        return (cut ? output + CutNote + "\n" : output.ToString(), Counted(shown, "line"));
    }

    /// <summary><c>git blame --porcelain</c> of <paramref name="path"/> at <paramref name="commit"/> (checked to be a
    /// blob), parsed by <c>BlameReader.Parse</c> and rendered as commit, date, author and summary per run of lines: the
    /// porcelain <c>filename</c>/<c>previous</c> lines, which may name an older (ignored) path, are never shown.
    /// Porcelain output has no color; <c>--no-color</c> is ambiguous for blame (git 2.54), so its two color options are
    /// turned off by name.</summary>
    private static async Task<(string, string)> BlameAsync(
        string commit, string path, (int Start, int End) range, Git git)
    {
        var lines = $"-L{range.Start}," + (range.End == MaxLineNumber ? "" : $"{range.End}");
        // No `--end-of-options`: blame then reads `--` as a path (see `BlameReader.BlameArguments`); `commit` is an id.
        string[] args =
        [
            "--literal-pathspecs", "blame", "--porcelain", "--no-textconv", "--no-color-lines", "--no-color-by-age",
            lines, commit, "--", path,
        ];
        var raw = new MemoryStream();
        var cut = false;
        if (await git.ReadAsync(args, (byte)'\n', line =>
            {
                var data = Encoding.UTF8.GetBytes(line);
                if (raw.Length + data.Length + 1 > RawLimit)
                {
                    cut = true;
                    return false;
                }

                raw.Write(data);
                raw.WriteByte((byte)'\n');
                return true;
            }).ConfigureAwait(false))
        {
            cut = true;
        }

        var output = new StringBuilder();
        var bytes = 0;
        var shown = 0;
        foreach (var group in BlameReader.Parse(raw.ToArray()))
        {
            var date = group.AuthorDate.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var header = Redacted($"{group.Hash[..Math.Min(12, group.Hash.Length)]} {date} {group.AuthorName}: "
                                  + $"{group.Summary}\n");
            if (bytes + AIPrompts.Utf8(header) > Room)
            {
                cut = true;
                break;
            }

            output.Append(header);
            bytes += AIPrompts.Utf8(header);
            var full = false;
            foreach (var line in group.Lines)
            {
                var entry = $"{line.FinalLine}\t{Shortened(Redacted(line.Text))}\n";
                var size = AIPrompts.Utf8(entry);
                if (bytes + size > Room)
                {
                    full = true;
                    break;
                }

                output.Append(entry);
                bytes += size;
                shown++;
            }

            if (full)
            {
                cut = true;
                break;
            }
        }

        if (output.Length == 0)
            return (cut ? CutNote : "No lines.", "0 lines");
        return (cut ? output + CutNote + "\n" : output.ToString(), Counted(shown, "line"));
    }
}
