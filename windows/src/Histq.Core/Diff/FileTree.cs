// The changed files of a commit or a stash, and the two ways a files card lists them: one row per path, or a folder
// tree (folders first, a chain of single-child folders joined as `a/b/c`, then the files, each level sorted by name as
// Finder does). Pure (no I/O, no UI), so the Mac tests it and the app can build the rows off the UI thread; both the
// list and the tree are bounded for a hostile commit. The paths are git's, root-relative with `/`, kept raw: the app
// makes them safe to show where it draws them. Ported from FileChange, FileSearch and FileTree in
// App/Detail/FileListView.swift and parseRaw in App/Repo/RepoSession.swift at fa39b0c; the bounds are Windows additions.
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>How a <see cref="FileChange"/> changed its file.</summary>
public enum FileChangeKind
{
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    TypeChanged,
    Untracked,
    Conflicted,

    /// <summary>A file of the commit's tree it did not change.</summary>
    Unchanged,
}

/// <summary>One changed file of a list.</summary>
/// <param name="Path">Root-relative, with <c>/</c> (raw: from the repo, untrusted).</param>
/// <param name="OriginalPath">The path before a rename or copy.</param>
/// <param name="IsSubmodule">A submodule's pointer (a gitlink, mode 160000, on either side).</param>
public sealed record FileChange(
    FileChangeKind Kind, string Path, string? OriginalPath = null, bool IsSubmodule = false)
{
    /// <summary>From git's one-letter status (<c>M</c>, <c>A</c>, <c>D</c>, <c>R</c>, <c>C</c>, <c>T</c>, <c>U</c>;
    /// anything else reads as modified).</summary>
    public static FileChange FromLetter(char letter, string path, string? originalPath = null, bool isSubmodule = false)
    {
        FileChangeKind kind = letter switch
        {
            'A' => FileChangeKind.Added,
            'D' => FileChangeKind.Deleted,
            'R' => FileChangeKind.Renamed,
            'C' => FileChangeKind.Copied,
            'T' => FileChangeKind.TypeChanged,
            'U' => FileChangeKind.Conflicted,
            _ => FileChangeKind.Modified,
        };
        return new FileChange(kind, path, originalPath, isSubmodule);
    }

    /// <summary>The last component.</summary>
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    /// <summary>The folder part, empty at the root.</summary>
    public string Folder => Path.LastIndexOf('/') is var slash and > 0 ? Path[..slash] : "";

    /// <summary>"Added", "Modified", …; a submodule's "Submodule added", ….</summary>
    public string KindName
    {
        get
        {
            string title = Kind switch
            {
                FileChangeKind.Added => "Added",
                FileChangeKind.Modified => "Modified",
                FileChangeKind.TypeChanged => "Type changed",
                FileChangeKind.Deleted => "Deleted",
                FileChangeKind.Renamed => "Renamed",
                FileChangeKind.Copied => "Copied",
                FileChangeKind.Untracked => "Untracked",
                FileChangeKind.Conflicted => "Conflicted",
                _ => "Unchanged",
            };
            return IsSubmodule ? "Submodule " + title.ToLowerInvariant() : title;
        }
    }
}

/// <summary>
/// git's <c>--raw -z</c> file list, read one NUL-separated field at a time (<see cref="Add"/>): <c>:&lt;old mode&gt;
/// &lt;new mode&gt; &lt;old sha&gt; &lt;new sha&gt; &lt;status&gt;</c>, then the path; a rename or copy gives the old
/// path, then the new one. A gitlink (mode 160000) on either side is a submodule. Paths are decoded as UTF-8 (an invalid
/// byte shows as U+FFFD). Reading stops at the first record that does not read as one.
/// <para>
/// Bounded for a hostile commit: a field is read at most <see cref="MaxFieldBytes"/> long, and a file whose path was cut
/// is left out (no row stands for a path that is not the file's); at most <see cref="MaxFiles"/> files and
/// <see cref="MaxPathChars"/> characters of paths in all are kept. Every file left out is counted
/// (<see cref="Omitted"/>), and once a limit is reached every later one is. A stash's untracked files are read into the
/// same list after <see cref="StartUntracked"/>, under the same limits.
/// </para>
/// </summary>
public sealed class RawFileList
{
    /// <summary>The most files kept.</summary>
    public const int MaxFiles = 100_000;

    /// <summary>The longest field read (a record, a path), a deliberate bound: Git for Windows with core.longpaths
    /// accepts longer paths, and such a file is counted in <see cref="Omitted"/> ("N more files are not shown"), never
    /// listed with a cut path.</summary>
    public const int MaxFieldBytes = 4 * 1024;

    /// <summary>The most path characters kept in all (a file's path and its old path); real repos stay far below.</summary>
    public const long MaxPathChars = 8_000_000;

    private readonly List<FileChange> _files = [];

    // The record being read: its status letter and submodule flag, its first path and whether one was cut.
    private char? _letter;
    private bool _isSubmodule;
    private string? _first;
    private bool _cut;
    private bool _broken;

    /// <summary>The path characters kept so far; a limit was reached (everything after it is counted only).</summary>
    private long _chars;
    private bool _full;

    /// <summary>After <see cref="StartUntracked"/>: the paths the list already has (an untracked file among them is
    /// not listed twice).</summary>
    private HashSet<string>? _known;

    /// <summary>The files read, in git's order (at most <see cref="MaxFiles"/>).</summary>
    public IReadOnlyList<FileChange> Files => _files;

    /// <summary>The files read but not kept: past a limit, or with a path cut at <see cref="MaxFieldBytes"/>.</summary>
    public int Omitted { get; private set; }

    /// <summary>The path characters of <see cref="Files"/> (their paths and old paths).</summary>
    public long PathChars => _chars;

    /// <summary>The fields from now on are a stash's untracked-files commit: each file the list does not have yet is
    /// added as <see cref="FileChangeKind.Untracked"/>.</summary>
    public void StartUntracked()
    {
        _known = _files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        (_letter, _first, _cut, _broken) = (null, null, false, false);
    }

    /// <summary>Reads the next field (<paramref name="truncated"/>: it was longer than <see cref="MaxFieldBytes"/>);
    /// false once the output stops reading as a file list (the rest is ignored).</summary>
    public bool Add(string field, bool truncated = false)
    {
        if (_broken)
            return false;
        if (_letter is not { } letter)
        {
            string[] parts = truncated ? [] : field.Split(' ', 6);
            if (field.Length < 2 || field[0] != ':' || parts.Length < 5 || parts[4].Length == 0)
            {
                _broken = true;
                return false;
            }

            _letter = parts[4][0];
            _isSubmodule = parts[0] == ":160000" || parts[1] == "160000";
            return true;
        }

        _cut |= truncated;
        if (letter is 'R' or 'C' && _first is null)
        {
            _first = field;
            return true;
        }

        Keep(letter, field);
        (_letter, _first, _cut) = (null, null, false);
        return true;
    }

    private void Keep(char letter, string path)
    {
        if (_known is not null && _known.Contains(path))
            return;
        string? original = _known is null ? _first : null;
        long cost = path.Length + (long)(original?.Length ?? 0);
        _full |= _files.Count >= MaxFiles || _chars + cost > MaxPathChars;
        if (_cut || _full)
        {
            Omitted++;
            return;
        }

        _chars += cost;
        _files.Add(_known is null
            ? FileChange.FromLetter(letter, path, original, _isSubmodule)
            : new FileChange(FileChangeKind.Untracked, path));
        _known?.Add(path);
    }
}

/// <summary>
/// A files card's search: the files whose path holds every word of the query, in any order (case- and
/// diacritic-insensitive; spaces, "-", "_" and "/" alike, as the commit search).
/// </summary>
public static class FileSearch
{
    /// <summary>Each file's folded path, made once (a query typed letter by letter filters the same files again).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FileChange, string> Folds = new();

    public static IReadOnlyList<FileChange> Filter(IReadOnlyList<FileChange> files, string query)
    {
        string[] words = Folded(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return files;
        return [.. files.Where(file =>
        {
            string path = Folds.GetValue(file, static changed => Folded(changed.Path));
            return words.All(word => path.Contains(word, StringComparison.Ordinal));
        })];
    }

    /// <summary><paramref name="text"/> folded as the commit search folds it, each run of separators one space.</summary>
    private static string Folded(string text)
    {
        string folded = CommitSearch.Fold(text);
        var builder = new StringBuilder(folded.Length);
        bool afterSeparator = false;
        foreach (char character in folded)
        {
            if (character is '-' or '_' or '/' || char.IsWhiteSpace(character))
            {
                if (!afterSeparator)
                    builder.Append(' ');
                afterSeparator = true;
            }
            else
            {
                builder.Append(character);
                afterSeparator = false;
            }
        }

        return builder.ToString();
    }
}

/// <summary>
/// The tree view's rows: each folder once (a chain of single-child folders joined as <c>a/b/c</c>), then its files,
/// folders first and each sorted by name as Finder sorts (case-insensitive, numbers by value). Bounded for a hostile
/// commit and built without recursion: a file deeper than <see cref="MaxDepth"/> folders, past
/// <see cref="MaxPathLength"/> characters of folders, or met once <see cref="MaxFolders"/> folders exist, is listed
/// under the deepest folder it reached, its row named by the rest of its path.
/// </summary>
public static class FileTree
{
    /// <summary>The most folder levels a file is nested in.</summary>
    public const int MaxDepth = 256;

    /// <summary>The longest folder path a file is nested in, in characters.</summary>
    public const int MaxPathLength = 4096;

    /// <summary>The most folders of one tree (with the joined chains).</summary>
    public const int MaxFolders = 100_000;

    /// <summary>A row: a folder (<see cref="File"/> null) or a file.</summary>
    /// <param name="Id"><c>dir:</c> and the folder's path, or the file's path.</param>
    /// <param name="Name">A folder's label (single-child folders joined); a file's name (the rest of its path under the
    /// deepest folder it was listed in, past the limits).</param>
    /// <param name="Path">The folder's or the file's root-relative path.</param>
    public sealed record Row(string Id, int Depth, string Name, string Path, FileChange? File)
    {
        public bool IsFolder => File is null;
    }

    private sealed class Node
    {
        public Dictionary<string, Node>? Folders { get; set; }

        public List<(string Name, FileChange File)>? Files { get; set; }

        public int FolderCount => Folders?.Count ?? 0;

        public int FileCount => Files?.Count ?? 0;
    }

    /// <summary>A folder whose rows are being listed: its child folders in order, and the next one.</summary>
    private sealed class Frame(Node node, string path, int depth)
    {
        public Node Node { get; } = node;
        public string Path { get; } = path;
        public int Depth { get; } = depth;
        public string[] Names { get; } = node.Folders is { } folders ? [.. folders.Keys.Order(NameComparer.Instance)] : [];
        public int Next { get; set; }
    }

    public static IReadOnlyList<Row> Rows(IReadOnlyList<FileChange> files)
    {
        var root = new Node();
        int folders = 0;
        foreach (FileChange file in files)
        {
            string folder = file.Folder;
            Node node = root;
            int depth = 0;
            int used = 0;
            int start = 0;
            while (start < folder.Length)
            {
                int slash = folder.IndexOf('/', start);
                int end = slash < 0 ? folder.Length : slash;
                if (end > start)
                {
                    string part = folder[start..end];
                    if (depth >= MaxDepth || end > MaxPathLength)
                        break;
                    node.Folders ??= new Dictionary<string, Node>(StringComparer.Ordinal);
                    if (!node.Folders.TryGetValue(part, out Node? next))
                    {
                        if (folders >= MaxFolders)
                            break;
                        next = new Node();
                        node.Folders[part] = next;
                        folders++;
                    }

                    node = next;
                    depth++;
                }

                start = end + 1;
                used = Math.Min(start, folder.Length + 1);
            }

            // Past a limit, the rest of the path names the row under the deepest folder reached.
            string name = used == 0 ? file.Path : file.Path[used..];
            (node.Files ??= []).Add((name, file));
        }

        var rows = new List<Row>();
        var stack = new Stack<Frame>();
        stack.Push(new Frame(root, "", 0));
        while (stack.TryPeek(out Frame? frame))
        {
            if (frame.Next < frame.Names.Length)
            {
                string first = frame.Names[frame.Next++];
                Node child = frame.Node.Folders![first];
                var label = new List<string> { first };
                while (child.FileCount == 0 && child.FolderCount == 1)
                {
                    (string next, Node grandchild) = child.Folders!.First();
                    label.Add(next);
                    child = grandchild;
                }

                string joined = string.Join('/', label);
                string folderPath = frame.Path.Length == 0 ? joined : frame.Path + "/" + joined;
                rows.Add(new Row("dir:" + folderPath, frame.Depth, joined, folderPath, null));
                stack.Push(new Frame(child, folderPath, frame.Depth + 1));
                continue;
            }

            stack.Pop();
            if (frame.Node.Files is { } shown)
            {
                foreach ((string name, FileChange file) in shown.OrderBy(entry => entry.Name, NameComparer.Instance))
                    rows.Add(new Row(file.Path, frame.Depth, name, file.Path, file));
            }
        }

        return rows;
    }

    /// <summary>Finder's order (localizedStandardCompare): the current culture, case-insensitive, digits by value;
    /// names equal that way in ordinal order, so the rows never depend on the input's order.</summary>
    private sealed class NameComparer : IComparer<string>
    {
        public static readonly NameComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            int order = CultureInfo.CurrentCulture.CompareInfo.Compare(
                x, y, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
            return order != 0 ? order : string.CompareOrdinal(x, y);
        }
    }
}
