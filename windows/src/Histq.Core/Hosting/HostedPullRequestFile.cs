// A file a pull request changes (`GET .../pulls/<n>/files`, and what GitOperations.PullRequestFilesAsync returns), and
// the files of a git diff read the way the code hosts list them. One of the hosting models (HostedModels.cs has the
// mapping rules).
//
// Ported from HostedModels.swift at 888c259 (HostedPullRequestFile 677) and BitbucketCloudClient.swift at 888c259
// (files(fromDiff:) 1155-1185); the JSON names, `Id` and `Diff` from HostedModels.swift at 76522de.
using System.Text;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>
/// A file a pull request changes. <see cref="Patch"/> is the file's unified diff without its header, only the <c>@@</c>
/// hunks; null for a binary file (and, from a host, for a diff too large to show). Names are raw: sanitize them to
/// show them.
/// </summary>
/// <param name="Status"><c>added</c>, <c>removed</c>, <c>modified</c>, <c>renamed</c>, <c>copied</c>, <c>changed</c> or
/// <c>unchanged</c>.</param>
/// <param name="PreviousFilename">A renamed or copied file's old path; null otherwise.</param>
public sealed record HostedPullRequestFile(
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("additions")] int Additions,
    [property: JsonPropertyName("deletions")] int Deletions,
    [property: JsonPropertyName("patch")] string? Patch = null,
    [property: JsonPropertyName("previous_filename")] string? PreviousFilename = null)
{
    private static ReadOnlySpan<byte> DiffGit => "diff --git "u8;

    [JsonIgnore]
    public string Id => Filename;

    /// <summary>
    /// <see cref="Patch"/> parsed with git's diff parser, read-only (it has no header lines, so PatchBuilder cannot
    /// replay it); null without a patch. The change comes from <see cref="Status"/> (<c>added</c>, <c>removed</c>,
    /// <c>renamed</c>, <c>copied</c>, anything else modified); the old path is <see cref="PreviousFilename"/>, else
    /// <see cref="Filename"/>.
    /// </summary>
    [JsonIgnore]
    public FileDiff? Diff
    {
        get
        {
            if (Patch is null)
            {
                return null;
            }

            var change = Status switch
            {
                "added" => FileDiffChange.Added,
                "removed" => FileDiffChange.Deleted,
                "renamed" => FileDiffChange.Renamed,
                "copied" => FileDiffChange.Copied,
                _ => FileDiffChange.Modified,
            };
            var newPath = Encoding.UTF8.GetBytes(Filename);
            var oldPath = PreviousFilename is null ? newPath : Encoding.UTF8.GetBytes(PreviousFilename);
            return new FileDiff(
                change, change == FileDiffChange.Added ? null : oldPath, change == FileDiffChange.Deleted ? null : newPath,
                oldMode: null, newMode: null, similarity: null, isBinary: false, isCombined: false,
                ignoresWhitespace: false, DiffReader.ParseHunks(Encoding.UTF8.GetBytes(Patch)), headerLines: []);
        }
    }

    private static ReadOnlySpan<byte> HunkMarker => "@@"u8;

    /// <summary>
    /// The files of the git diff <paramref name="diff"/>, split at its <c>diff --git</c> lines (a hunk line never starts
    /// that way), on LF bytes as <see cref="DiffReader"/> reads it (a CRLF line stays one line), each parsed by
    /// <see cref="DiffReader"/> for its paths, change and line counts. The patch is the file's lines from its first
    /// <c>@@</c> (trailing empty lines dropped), null for a binary file or one without a hunk; the previous name only for
    /// a rename or a copy. Lines before the first <c>diff --git</c> are skipped.
    /// </summary>
    public static IReadOnlyList<HostedPullRequestFile> FromDiff(byte[] diff)
    {
        var chunks = new List<List<ReadOnlyMemory<byte>>>();
        foreach (var range in ReadParsing.Split(diff.AsSpan(), (byte)'\n', omitEmpty: false))
        {
            var line = diff.AsMemory(range);
            if (line.Span.StartsWith(DiffGit))
            {
                chunks.Add([line]);
            }
            else if (chunks.Count > 0)
            {
                chunks[^1].Add(line);
            }
        }

        var files = new List<HostedPullRequestFile>();
        foreach (var lines in chunks)
        {
            if (DiffReader.Parse(Joined(lines)).FirstOrDefault() is not { } file)
            {
                continue;
            }

            var start = lines.FindIndex(line => line.Span.StartsWith(HunkMarker));
            var body = start < 0 ? [] : lines[start..];
            while (body.Count > 0 && body[^1].IsEmpty)
            {
                body.RemoveAt(body.Count - 1);
            }

            var status = file.Change switch
            {
                FileDiffChange.Added => "added",
                FileDiffChange.Deleted => "removed",
                FileDiffChange.Renamed => "renamed",
                FileDiffChange.Copied => "copied",
                _ => "modified",
            };
            var moved = file.Change is FileDiffChange.Renamed or FileDiffChange.Copied;
            files.Add(new HostedPullRequestFile(
                file.Path, status, file.Additions, file.Deletions,
                file.IsBinary || body.Count == 0 ? null : Encoding.UTF8.GetString(Joined(body)),
                moved ? file.OldPath : null));
        }

        return files;
    }

    /// <summary><paramref name="lines"/> joined with LF.</summary>
    private static byte[] Joined(List<ReadOnlyMemory<byte>> lines)
    {
        var joined = new List<byte>(lines.Sum(line => line.Length + 1));
        for (var index = 0; index < lines.Count; index++)
        {
            if (index > 0)
            {
                joined.Add((byte)'\n');
            }

            joined.AddRange(lines[index].Span);
        }

        return [.. joined];
    }
}
