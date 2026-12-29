// The repository's pull request template (a GitLab merge request template), read from a commit (the host reads it
// from the default branch), never from the working tree. Its text is repo content: it prefills the Create Pull Request
// form's description (the user sees and edits it) and goes into an AI prompt only as a data block. A symlink entry is
// refused (its target could be any path, or point outside the repository), and so is anything but a regular file; a
// big file is skipped, and the text is cut to `MaxBytes`. The blob is read by the object id `ls-tree` listed, so the
// bytes are those whose mode and size were checked.
//
// Ported from PullRequestTemplate.swift at 76522de. Differences from the Swift enum:
// - The `.aiignore` matcher (AIIgnore) is not ported yet (the AI milestone): `ignore` is a predicate on the
//   root-relative path, true to skip the candidate.
// - A failed git read gives null as on the Mac, but only a GitError does: a cancelled `ct` still throws.
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static class PullRequestTemplate
{
    /// <summary>The file name GitHub looks for, compared case-insensitively.</summary>
    internal const string FileName = "pull_request_template.md";

    /// <summary>GitLab's folder of merge request templates: every <c>.md</c> file in it is one, <c>Default.md</c> (any
    /// case) the default.</summary>
    internal const string GitLabFolder = ".gitlab/merge_request_templates/";

    /// <summary>A larger blob is skipped, not read.</summary>
    internal const int MaxBlobBytes = 64 * 1024;

    /// <summary>The longest text returned, cut at a line break (or at least between UTF-8 characters).</summary>
    internal const int MaxBytes = 8 * 1024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The folders searched, in order: the root, then <c>.github/</c>, then <c>docs/</c> (as GitHub
    /// does).</summary>
    internal static readonly string[] Folders = ["", ".github/", "docs/"];

    /// <summary>Azure DevOps's folders, in the order it searches them (the first match wins): <c>.azuredevops/</c>,
    /// <c>.vsts/</c>, <c>docs/</c>, then the root; the file is <c>pull_request_template.md</c> or <c>.txt</c>, in any
    /// case.</summary>
    internal static readonly string[] AzureFolders = [".azuredevops/", ".vsts/", "docs/", ""];

    internal static readonly string[] AzureNames = ["pull_request_template.md", "pull_request_template.txt"];

    /// <summary>
    /// The template's text at <paramref name="ref"/> (a branch, tag or commit), from the first regular file named
    /// <c>pull_request_template.md</c> in any case in the root, <c>.github/</c> or <c>docs/</c> (GitLab:
    /// <c>Default.md</c> in any case in <c>.gitlab/merge_request_templates/</c>, else that folder's first <c>.md</c>
    /// file by name; Bitbucket Cloud and Data Center: none, the default description is a repository setting; Azure
    /// DevOps: <c>pull_request_template.md</c> or <c>.txt</c> in any case in <c>.azuredevops/</c>, <c>.vsts/</c>,
    /// <c>docs/</c>, then the root); null when there is none or the read fails (a missing ref, too). A candidate whose
    /// root-relative path <paramref name="ignore"/> matches (the worktree's <c>.aiignore</c>) is skipped, and the search
    /// goes on. <paramref name="defaultOnly"/>: only the template the host's own form starts with (GitLab's
    /// <c>Default.md</c>, no other file of the folder), for the Create form's description; the AI prompt takes any.
    /// <paramref name="env"/> must be the read environment for <paramref name="cwd"/>.
    /// </summary>
    public static async Task<string?> ReadAsync(
        string @ref, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        Func<string, bool>? ignore = null, HostingKind kind = HostingKind.GitHub, bool defaultOnly = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(@ref);
        ArgumentNullException.ThrowIfNull(runner);
        string[] paths = kind switch
        {
            HostingKind.GitHub => [".", .. Folders.Where(folder => folder.Length > 0)],
            HostingKind.GitLab => [GitLabFolder],
            HostingKind.AzureDevOps => [".", .. AzureFolders.Where(folder => folder.Length > 0)],
            // Bitbucket keeps a repository's default description in its settings, not in a file.
            _ => [],
        };
        if (paths.Length == 0)
            return null;
        GitResult listing;
        try
        {
            listing = await runner.RunAsync(
                ["ls-tree", "-z", "-l", "--full-tree", "--end-of-options", @ref, "--", .. paths], cwd, env,
                timeout: Timeout, ct: ct).ConfigureAwait(false);
        }
        catch (GitError)
        {
            return null;
        }

        foreach (var oid in Candidates(listing.Stdout, ignore, kind, defaultOnly))
        {
            GitResult blob;
            try
            {
                // Not `git show`: a tree can name a commit as a file, which `show` prints as the repo's config says.
                blob = await runner.RunAsync(
                    ["cat-file", "blob", "--end-of-options", oid], cwd, env, timeout: Timeout, ct: ct).ConfigureAwait(false);
            }
            catch (GitError)
            {
                continue;
            }

            return Text(blob.Stdout);
        }

        return null;
    }

    /// <summary>
    /// The object ids of the template files <c>ls-tree -z -l</c> lists, in search order: regular files (mode 100644 or
    /// 100755) of at most <see cref="MaxBlobBytes"/>, directly in one of <see cref="Folders"/> (GitLab: in
    /// <see cref="GitLabFolder"/>, <c>Default.md</c> first, alone with <paramref name="defaultOnly"/>), and not matched
    /// by <paramref name="ignore"/>.
    /// </summary>
    internal static IReadOnlyList<string> Candidates(
        byte[] listing, Func<string, bool>? ignore = null, HostingKind kind = HostingKind.GitHub,
        bool defaultOnly = false)
    {
        ArgumentNullException.ThrowIfNull(listing);
        var found = new List<(int Rank, string Oid)>();
        var start = 0;
        while (start < listing.Length)
        {
            var end = Array.IndexOf(listing, (byte)0, start);
            if (end < 0)
                end = listing.Length;
            var record = listing.AsSpan(start, end - start);
            start = end + 1;
            if (record.IsEmpty)
                continue;
            // `<mode> SP <type> SP <oid> SP <padded size> TAB <path>`: the path can hold any byte but NUL.
            var tab = record.IndexOf((byte)0x09);
            if (tab < 0)
                continue;
            var meta = Encoding.UTF8.GetString(record[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var path = Encoding.UTF8.GetString(record[(tab + 1)..]);
            if (meta.Length != 4 || meta[0] is not ("100644" or "100755") || meta[1] != "blob"
                || !int.TryParse(meta[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var size)
                || size > MaxBlobBytes)
            {
                continue;
            }

            var slash = path.LastIndexOf('/') + 1;
            var name = path[slash..].ToLowerInvariant();
            var folder = path[..slash];
            int? rank = kind switch
            {
                HostingKind.GitHub => name == FileName ? IndexOf(Folders, folder) : null,
                HostingKind.GitLab => folder != GitLabFolder || !name.EndsWith(".md", StringComparison.Ordinal) ? null
                    : name == "default.md" ? 0
                    : defaultOnly ? null : 1,
                HostingKind.AzureDevOps => IndexOf(AzureNames, name) is { } file && IndexOf(AzureFolders, folder) is { } at
                    ? at * AzureNames.Length + file
                    : null,
                _ => null,
            };
            if (rank is not { } candidateRank || ignore?.Invoke(path) == true)
                continue;
            found.Add((candidateRank, meta[2]));
        }

        // Stable: within a rank, ls-tree's own order (by name).
        return found.OrderBy(candidate => candidate.Rank).Select(candidate => candidate.Oid).ToList();
    }

    /// <summary><paramref name="data"/> as text, cut to <see cref="MaxBytes"/> after its last line break that fits, or
    /// between UTF-8 characters when no line break fits. Invalid UTF-8 shows as U+FFFD.</summary>
    internal static string Text(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length <= MaxBytes)
            return Encoding.UTF8.GetString(data);
        var end = MaxBytes;
        var newline = Array.LastIndexOf(data, (byte)0x0A, end - 1, end);
        if (newline >= 0)
        {
            end = newline + 1;
        }
        else
        {
            while (end > 0 && (data[end] & 0xC0) == 0x80)
                end -= 1;
        }

        return Encoding.UTF8.GetString(data, 0, end);
    }

    private static int? IndexOf(string[] list, string value)
    {
        var index = Array.IndexOf(list, value);
        return index < 0 ? null : index;
    }
}
