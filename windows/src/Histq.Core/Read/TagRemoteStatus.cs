// Where each tag lives: compares the local tags with the remotes' tag listings (`git ls-remote --tags`, peeled) and
// names the tags only a remote has. A remote without a listing is unknown, never guessed. Ported from
// TagRemoteStatus.swift at 24127bc.
namespace Histq.Core;

/// <summary>The remote status of one tag (<see cref="Classify"/>). Names are raw: sanitize them to show them.</summary>
public abstract record TagRemoteStatus
{
    private TagRemoteStatus()
    {
    }

    /// <summary>No listed remote has the tag while some remote has no listing, or no remote is listed at all.</summary>
    public sealed record Unknown : TagRemoteStatus;

    /// <summary>The listed remotes that have the tag (sorted by name) all have it at the local object.</summary>
    public sealed record Synced(IReadOnlyList<string> Remotes) : TagRemoteStatus
    {
        public bool Equals(Synced? other) => other is not null && Remotes.SequenceEqual(other.Remotes, StringComparer.Ordinal);

        public override int GetHashCode() => Remotes.Count;
    }

    /// <summary>Every remote in <paramref name="Checked"/> is listed (sorted by name) and none has the tag: not pushed,
    /// or deleted there.</summary>
    public sealed record LocalOnly(IReadOnlyList<string> Checked) : TagRemoteStatus
    {
        public bool Equals(LocalOnly? other) => other is not null && Checked.SequenceEqual(other.Checked, StringComparer.Ordinal);

        public override int GetHashCode() => Checked.Count;
    }

    /// <summary>One entry per listed remote that has the tag at another object, sorted by remote name.</summary>
    public sealed record Mismatch(IReadOnlyList<MismatchEntry> Entries) : TagRemoteStatus
    {
        public bool Equals(Mismatch? other) => other is not null && Entries.SequenceEqual(other.Entries);

        public override int GetHashCode() => Entries.Count;
    }

    /// <summary>Not a local tag; the listed remotes that have it, sorted by name.</summary>
    public sealed record RemoteOnly(IReadOnlyList<string> Remotes) : TagRemoteStatus
    {
        public bool Equals(RemoteOnly? other) => other is not null && Remotes.SequenceEqual(other.Remotes, StringComparer.Ordinal);

        public override int GetHashCode() => Remotes.Count;
    }

    /// <summary>A remote that has the tag at another object.</summary>
    /// <param name="Remote">The remote's name.</param>
    /// <param name="RemoteObject">The peeled object id the remote lists for the tag.</param>
    /// <param name="LocalObject">The local tag's peeled object: its commit, else its target (a tag of a tree or blob).</param>
    public sealed record MismatchEntry(string Remote, string RemoteObject, string LocalObject);

    /// <summary>A tag only remotes have, and those remotes sorted by name.</summary>
    public sealed record RemoteOnlyTag(string Name, IReadOnlyList<string> Remotes);

    /// <summary>
    /// Classifies <paramref name="local"/> against <paramref name="listed"/> (remote name to tag name to peeled object
    /// id). <paramref name="remotes"/> is every remote of the repo whose listing can tell (not those that push elsewhere
    /// than they fetch); a key of <paramref name="listed"/> that is not in <paramref name="remotes"/> is ignored. Returns
    /// the status of each local tag by name and the tags only a remote has, sorted by name, each with its remotes sorted
    /// by name.
    /// </summary>
    public static (IReadOnlyDictionary<string, TagRemoteStatus> Local, IReadOnlyList<RemoteOnlyTag> RemoteOnly) Classify(
        IReadOnlyList<TagRef> local, IReadOnlyList<string> remotes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> listed)
    {
        var @checked = remotes.Where(listed.ContainsKey).Order(StringComparer.Ordinal).ToList();
        var allListed = remotes.Count > 0 && @checked.ToHashSet(StringComparer.Ordinal).SetEquals(remotes);
        var statuses = new Dictionary<string, TagRemoteStatus>(StringComparer.Ordinal);
        foreach (var tag in local)
        {
            var @object = tag.Commit ?? tag.Target;
            var having = new List<string>();
            var mismatches = new List<MismatchEntry>();
            foreach (var remote in @checked)
            {
                if (!listed[remote].TryGetValue(tag.Name, out var remoteObject))
                {
                    continue;
                }

                having.Add(remote);
                if (remoteObject != @object)
                {
                    mismatches.Add(new MismatchEntry(remote, remoteObject, @object));
                }
            }

            statuses[tag.Name] = mismatches.Count > 0
                ? new Mismatch(mismatches)
                : having.Count > 0
                    ? new Synced(having)
                    : allListed
                        ? new LocalOnly(@checked)
                        : new Unknown();
        }

        var remoteOnly = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var remote in @checked)
        {
            foreach (var name in listed[remote].Keys.Where(name => !statuses.ContainsKey(name)))
            {
                if (!remoteOnly.TryGetValue(name, out var having))
                {
                    remoteOnly[name] = having = [];
                }

                having.Add(remote);
            }
        }

        return (statuses, remoteOnly.Select(pair => new RemoteOnlyTag(pair.Key, pair.Value)).ToList());
    }
}
