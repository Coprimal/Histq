// The saved profiles, the default profile for new repos, and the last profile each repo was opened with, kept in one
// JSON file under the app's state folder (`StatePaths.Root\profiles.json`, see FileFor; the file path is passed in so
// tests use a temp folder). The store is a value: the app loads it once off the UI thread, resolves new tabs from
// memory without waiting, and saves a copy in the background after each change. Its JSON is the Mac's profiles.json,
// key for key (`profiles`, `defaultProfileID`, `repoProfiles`). Repos are keyed by RepoKeys.RepoKey (the real path,
// each name in its case on disk), so two spellings of one folder remember one profile. Ported from ProfileStore.swift
// at 24127bc.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>
/// The profiles, the default profile and each repo's remembered profile. A value: the change methods return a new store.
/// Equal when the profiles (in order), the default and the remembered repos are equal.
/// </summary>
public sealed record ProfileStore
{
    public const string FileName = "profiles.json";

    public ProfileStore(IEnumerable<Profile>? profiles = null, Guid? defaultProfileId = null)
    {
        Profiles = profiles?.ToList() ?? [];
        DefaultProfileId = defaultProfileId;
        RepoProfiles = new Dictionary<string, Guid>(StringComparer.Ordinal);
    }

    /// <summary>Every profile, in the order the user sees them.</summary>
    public IReadOnlyList<Profile> Profiles { get; private init; }

    /// <summary>
    /// The profile of repos that have none remembered. Null, or an id no profile has, means no profile: git then uses
    /// the user's own config.
    /// </summary>
    public Guid? DefaultProfileId { get; init; }

    /// <summary>Repo key (<see cref="RepoKey"/>) to the id of the profile the repo was last used with.</summary>
    public IReadOnlyDictionary<string, Guid> RepoProfiles { get; private init; }

    /// <summary><c>&lt;stateRoot&gt;\profiles.json</c>, the app's store file (<see cref="StatePaths.Root"/>).</summary>
    public static string FileFor(string stateRoot) => Path.Combine(stateRoot, FileName);

    // File.

    /// <summary>
    /// The store saved in <paramref name="file"/>; an empty store when the file or its folder does not exist. A file that
    /// cannot be read or decoded throws <see cref="ProfileStoreError"/> instead of returning an empty store, so the next
    /// save never wipes the user's profiles.
    /// </summary>
    public static ProfileStore Load(string file)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(file);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ProfileStore();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            throw ProfileStoreError.Unreadable(error);
        }

        StoreFile saved;
        try
        {
            saved = SwiftJson.Deserialize<StoreFile>(data);
        }
        catch (JsonException error)
        {
            throw ProfileStoreError.Undecodable(error);
        }

        return new ProfileStore(saved.Profiles, saved.DefaultProfileID)
        {
            RepoProfiles = new Dictionary<string, Guid>(saved.RepoProfiles, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Writes the store to <paramref name="file"/> atomically (a temp file in the same folder, then a replace), so a
    /// crash or a concurrent load never sees half a file; mode 600 off Windows, the folder created if missing. Throws
    /// <see cref="ProfileStoreError"/> when <paramref name="file"/> is a reparse point (a symlink or junction): the write
    /// would replace the link, or land where it points.
    /// </summary>
    public void Save(string file)
    {
        try
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            {
                throw ProfileStoreError.ReparsePoint();
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
        }

        var saved = new StoreFile(Profiles, RepoProfiles, DefaultProfileId);
        AtomicFile.Write(file, SwiftJson.Serialize(saved, SwiftJsonFormatting.PrettyPrinted | SwiftJsonFormatting.SortedKeys));
    }

    // Resolving.

    /// <summary>The default profile, or null when none is set or it no longer exists.</summary>
    public Profile? DefaultProfile => DefaultProfileId is { } id ? ProfileById(id) : null;

    public Profile? ProfileById(Guid id) => Profiles.FirstOrDefault(profile => profile.Id == id);

    /// <summary>
    /// The profile <paramref name="repo"/> was last used with; the default profile when the repo has none remembered or
    /// its profile was deleted (an id read from disk may name a profile that is gone). Reads the disk (<see cref="RepoKey"/>):
    /// call it off the UI thread.
    /// </summary>
    public Profile? ProfileForRepo(string repo) =>
        (RepoProfiles.TryGetValue(RepoKey(repo), out var id) ? ProfileById(id) : null) ?? DefaultProfile;

    // Changing.

    /// <summary>This store with <paramref name="profile"/> added, or put in place of the profile with the same id.</summary>
    public ProfileStore Upsert(Profile profile)
    {
        var profiles = Profiles.ToList();
        var index = profiles.FindIndex(existing => existing.Id == profile.Id);
        if (index < 0)
        {
            profiles.Add(profile);
        }
        else
        {
            profiles[index] = profile;
        }

        return this with { Profiles = profiles };
    }

    /// <summary>
    /// This store with the profiles of <paramref name="profiles"/> whose id is not known yet (locally, or earlier in
    /// <paramref name="profiles"/>: the first wins), and those added profiles. Never replaces a local profile and never
    /// touches <see cref="DefaultProfileId"/> or <see cref="RepoProfiles"/>.
    /// </summary>
    public (ProfileStore Store, IReadOnlyList<Profile> Added) ImportProfiles(IEnumerable<Profile> profiles)
    {
        var known = Profiles.Select(profile => profile.Id).ToHashSet();
        var added = profiles.Where(profile => known.Add(profile.Id)).ToList();
        return (this with { Profiles = [.. Profiles, .. added] }, added);
    }

    /// <summary>
    /// This store without the profile, without the repos that remembered it (they fall back to the default) and, when it
    /// was the default, without a default.
    /// </summary>
    public ProfileStore Delete(Guid id) => this with
    {
        Profiles = Profiles.Where(profile => profile.Id != id).ToList(),
        RepoProfiles = RepoProfiles.Where(entry => entry.Value != id)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
        DefaultProfileId = DefaultProfileId == id ? null : DefaultProfileId,
    };

    /// <summary>
    /// This store with <paramref name="id"/> remembered as <paramref name="repo"/>'s profile, or the repo's profile
    /// forgotten when <paramref name="id"/> is null. Reads the disk (<see cref="RepoKey"/>): call it off the UI thread.
    /// </summary>
    public ProfileStore Remember(Guid? id, string repo)
    {
        var repoProfiles = new Dictionary<string, Guid>(RepoProfiles, StringComparer.Ordinal);
        var key = RepoKey(repo);
        if (id is { } value)
        {
            repoProfiles[key] = value;
        }
        else
        {
            repoProfiles.Remove(key);
        }

        return this with { RepoProfiles = repoProfiles };
    }

    /// <summary><paramref name="repo"/>'s key: its real path, or its standardized path when it cannot be resolved
    /// (<see cref="RepoKeys.RepoKey(string)"/>, which reads the disk).</summary>
    public static string RepoKey(string repo) => RepoKeys.RepoKey(repo);

    public bool Equals(ProfileStore? other) =>
        other is not null
        && Profiles.SequenceEqual(other.Profiles)
        && DefaultProfileId == other.DefaultProfileId
        && RepoProfiles.Count == other.RepoProfiles.Count
        && RepoProfiles.All(entry => other.RepoProfiles.TryGetValue(entry.Key, out var id) && id == entry.Value);

    public override int GetHashCode() => HashCode.Combine(Profiles.Count, DefaultProfileId, RepoProfiles.Count);

    /// <summary>The file's shape, as Swift's synthesized coding of ProfileStore writes it: <c>defaultProfileID</c> left
    /// out when null, the other two keys required.</summary>
    private sealed record StoreFile(
        [property: JsonPropertyName("profiles")] IReadOnlyList<Profile> Profiles,
        [property: JsonPropertyName("repoProfiles")] IReadOnlyDictionary<string, Guid> RepoProfiles,
        [property: JsonPropertyName("defaultProfileID")] Guid? DefaultProfileID = null);
}

/// <summary>What went wrong with the profiles file.</summary>
public enum ProfileStoreErrorKind
{
    /// <summary>The file exists but cannot be read.</summary>
    Unreadable,

    /// <summary>The file is not a profile store (invalid JSON, a missing key, a value of the wrong type).</summary>
    Undecodable,

    /// <summary>The file is a reparse point (a symlink or junction), which a save refuses.</summary>
    ReparsePoint,
}

/// <summary>The profiles file cannot be read, decoded or written. Equal when the kinds are equal.</summary>
public sealed class ProfileStoreError : Exception, IEquatable<ProfileStoreError>
{
    private ProfileStoreError(ProfileStoreErrorKind kind, string message, Exception? inner)
        : base(message, inner)
    {
        Kind = kind;
    }

    public ProfileStoreErrorKind Kind { get; }

    public static ProfileStoreError Unreadable(Exception inner) =>
        new(ProfileStoreErrorKind.Unreadable, "The profiles file cannot be read.", inner);

    public static ProfileStoreError Undecodable(Exception inner) =>
        new(ProfileStoreErrorKind.Undecodable, "The profiles file is damaged.", inner);

    public static ProfileStoreError ReparsePoint() =>
        new(ProfileStoreErrorKind.ReparsePoint, "The profiles file is a link; it is not replaced.", null);

    public bool Equals(ProfileStoreError? other) => other is not null && Kind == other.Kind;

    public override bool Equals(object? obj) => Equals(obj as ProfileStoreError);

    public override int GetHashCode() => Kind.GetHashCode();
}
