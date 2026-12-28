// A workspace file (`*.histqws`): a working set of windows, their app tabs, the profiles those tabs use and each
// repo's graph view. Paths are stored twice: `path` relative to the file's folder and `home` in the `~/...` form, so
// the file opens on another machine or after a move. The app works with absolute paths: `Resolve` maps the file to
// them, `Build` maps them back, reusing the stored strings of every path the file already had, so an unchanged
// workspace encodes to the same model on every launch and every machine. Files can come from a download or a cloned
// repo: nothing read here is trusted, and a path only counts when the caller's `isRepository` holds. The Rust core
// (core/histq-core/src/state/workspace.rs) reads the JSON and maps the paths. What it must know of the disk it asks, and
// `Ask` answers. On Windows a stored `path` or `home` that is a UNC or device path counts as missing without any
// file-system call (no SMB access, so no automatic NTLM authentication to a share a received file names); the user can
// still open such a folder explicitly. Path rules come from an explicit PathFlavor; the file-system calls besides
// `isRepository` (a file's own symlinks, real paths) go through a WorkspaceDisk. The write and the identity key are done
// here. The Swift side is HistqCore's Workspace/WorkspaceFile.swift.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed record WorkspaceFile
{
    /// <summary>The file format; a file of another version is refused.</summary>
    public const int CurrentVersion = 1;

    public WorkspaceFile(IReadOnlyList<Window> windows, IReadOnlyList<Repo>? repos = null, IReadOnlyList<Profile>? profiles = null)
        : this(CurrentVersion, windows, repos ?? [], profiles ?? [])
    {
    }

    [JsonConstructor]
    public WorkspaceFile(int version, IReadOnlyList<Window> windows, IReadOnlyList<Repo> repos, IReadOnlyList<Profile> profiles)
    {
        Version = version;
        Windows = windows;
        Repos = repos;
        Profiles = profiles;
    }

    [JsonPropertyName("version")]
    public int Version { get; init; }

    [JsonPropertyName("windows")]
    public IReadOnlyList<Window> Windows { get; init; }

    [JsonPropertyName("repos")]
    public IReadOnlyList<Repo> Repos { get; init; }

    [JsonPropertyName("profiles")]
    public IReadOnlyList<Profile> Profiles { get; init; }

    public bool Equals(WorkspaceFile? other) =>
        other is not null && Version == other.Version && Windows.SequenceEqual(other.Windows)
        && Repos.SequenceEqual(other.Repos) && Profiles.SequenceEqual(other.Profiles);

    public override int GetHashCode() => HashCode.Combine(Version, Windows.Count, Repos.Count, Profiles.Count);

    /// <summary>A window: its manual tab groups (null when none), its app tabs, archived ones last, and its closed
    /// groups (null when none).</summary>
    public sealed record Window(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("tabs")] IReadOnlyList<Tab> Tabs,
        [property: JsonPropertyName("tabGroups")] IReadOnlyList<TabGroup>? TabGroups = null,
        [property: JsonPropertyName("closedTabGroups")] IReadOnlyList<ClosedTabGroup>? ClosedTabGroups = null)
    {
        public bool Equals(Window? other) =>
            other is not null && Id == other.Id && Tabs.SequenceEqual(other.Tabs)
            && SequenceEquality.Equal(TabGroups, other.TabGroups)
            && SequenceEquality.Equal(ClosedTabGroups, other.ClosedTabGroups);

        public override int GetHashCode() => HashCode.Combine(Id, Tabs.Count);
    }

    /// <summary>A manual tab group stowed by its Close Group, as <see cref="SavedClosedTabGroup"/>, with its tabs
    /// stored as <see cref="Tab"/>.</summary>
    /// <param name="Color">0 is grey, 1-8 a lane color, as <see cref="SavedTabGroup.Color"/>.</param>
    public sealed record ClosedTabGroup(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("color")] int Color,
        [property: JsonPropertyName("tabs")] IReadOnlyList<Tab> Tabs,
        [property: JsonPropertyName("name")] string? Name = null)
    {
        public bool Equals(ClosedTabGroup? other) =>
            other is not null && Id == other.Id && Color == other.Color && Tabs.SequenceEqual(other.Tabs)
            && string.Equals(Name, other.Name, StringComparison.Ordinal);

        public override int GetHashCode() => HashCode.Combine(Id, Color, Tabs.Count);
    }

    /// <summary>A manual tab group. Whether it is collapsed is machine-local
    /// (<see cref="WorkspaceLayout.Window.CollapsedGroups"/>).</summary>
    /// <param name="Color">0 is grey, 1-8 a lane color, as <see cref="SavedTabGroup.Color"/>.</param>
    public sealed record TabGroup(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("color")] int Color,
        [property: JsonPropertyName("name")] string? Name = null);

    /// <summary>An app tab, as <see cref="SavedTab"/> with the repo stored as <c>path</c> / <c>home</c>; both null for
    /// a Welcome tab.</summary>
    /// <param name="Icon">The uploaded image's file name, set instead of <paramref name="Emoji"/>; null for none.</param>
    /// <param name="Group">The id of its window's manual tab group; null for none.</param>
    public sealed record Tab(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("home")] string? Home = null,
        [property: JsonPropertyName("profile")] SavedProfile? Profile = null,
        [property: JsonPropertyName("alias")] string? Alias = null,
        [property: JsonPropertyName("emoji")] string? Emoji = null,
        [property: JsonPropertyName("icon")] string? Icon = null,
        [property: JsonPropertyName("pinned")] bool? Pinned = null,
        [property: JsonPropertyName("iconColor")] int? IconColor = null,
        [property: JsonPropertyName("archived")] bool? Archived = null,
        [property: JsonPropertyName("group")] Guid? Group = null);

    /// <summary>A repo's graph view.</summary>
    public sealed record Repo(
        [property: JsonPropertyName("path")] string? Path = null,
        [property: JsonPropertyName("home")] string? Home = null,
        [property: JsonPropertyName("view")] RepoViewState? View = null);

    /// <summary>A window with absolute paths, as the app holds it: what <see cref="Resolve"/> returns and
    /// <see cref="Build"/> takes.</summary>
    /// <param name="Tabs">The tabs with absolute repo paths (<see cref="SavedTab.TabGroup"/> is the tab's group).</param>
    /// <param name="ClosedTabGroups">The closed groups, their tabs with absolute repo paths.</param>
    public sealed record LiveWindow(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("tabs")] IReadOnlyList<SavedTab> Tabs,
        [property: JsonPropertyName("tabGroups")] IReadOnlyList<TabGroup>? TabGroups = null,
        [property: JsonPropertyName("closedTabGroups")] IReadOnlyList<SavedClosedTabGroup>? ClosedTabGroups = null)
    {
        public bool Equals(LiveWindow? other) =>
            other is not null && Id == other.Id && Tabs.SequenceEqual(other.Tabs)
            && SequenceEquality.Equal(TabGroups, other.TabGroups)
            && SequenceEquality.Equal(ClosedTabGroups, other.ClosedTabGroups);

        public override int GetHashCode() => HashCode.Combine(Id, Tabs.Count);
    }

    /// <summary>The <c>path</c> / <c>home</c> strings a tab or repo was stored with.</summary>
    public sealed record Original(
        [property: JsonPropertyName("path")] string? Path = null, [property: JsonPropertyName("home")] string? Home = null);

    // Identity.

    /// <summary>
    /// The one key of a workspace file (an absolute path): its real path when it exists, else the real path of its
    /// folder plus its name, so a symlink and the file before and after it is created share one key. On Windows a real
    /// path has the case of each name on disk, so <c>C:\Repo\team.histqws</c> and <c>C:\repo\team.histqws</c> share
    /// one key too (as realpath(3) gives on the Mac).
    /// </summary>
    public static string IdentityKey(string path)
    {
        var flavor = PathFlavor.Host;
        var disk = new GuardedDisk(flavor, WorkspaceDisk.Host);
        var standardized = flavor.Standardized(path);
        if (disk.RealPath(standardized) is { } real)
        {
            return WorkspaceDisk.OnDiskCase(real);
        }

        var folder = flavor.Parent(standardized);
        var realFolder = disk.RealPath(folder) is { } existing ? WorkspaceDisk.OnDiskCase(existing) : folder;
        return flavor.Resolve(realFolder, flavor.LastComponent(standardized));
    }

    // Reading.

    /// <summary>A decoded file and whether this build keeps everything in it.</summary>
    /// <param name="IsLossless">False when re-encoding drops a key the file has (a later build's field): the workspace
    /// opens read-only.</param>
    public sealed record ReadResult(WorkspaceFile File, bool IsLossless);

    /// <summary>Reads the file at <paramref name="path"/> (see <see cref="Decode"/>) with the cap of
    /// <see cref="WorkspaceDocument.Open"/>: throws <see cref="WorkspaceTooLargeException"/> past
    /// <see cref="WorkspaceDocument.MaxFileSize"/> bytes, and a read failure its IO error.</summary>
    internal static ReadResult Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Decode(WorkspaceDocument.ReadCapped(stream));
    }

    /// <summary>
    /// Decodes a workspace. Throws <see cref="WorkspaceFileError"/> of kind
    /// <see cref="WorkspaceFileErrorKind.UnsupportedVersion"/> for another version and
    /// <see cref="WorkspaceFileErrorKind.Undecodable"/> for anything else that is not a workspace. Duplicate ids in the
    /// file are gone: the first profile of an id stays, a window whose id an earlier window has gets another one, and in a
    /// window the first tab group and the first closed group of an id stay.
    /// </summary>
    public static ReadResult Decode(ReadOnlySpan<byte> data)
    {
        try
        {
            return NativeCore.Call("""{"workspace.read":{}}"""u8, data, reply =>
            {
                var read = FromCore<Decoded>(reply);
                return new ReadResult(read.File, read.Lossless);
            });
        }
        catch (CoreException error) when (error.Kind == "unsupported_version")
        {
            var failure = CoreMessage.Decode<OtherVersion>(Encoding.UTF8.GetBytes(error.Json));
            throw WorkspaceFileError.UnsupportedVersion(failure.Fields.Version);
        }
        catch (Exception error) when (error is CoreException or JsonException)
        {
            throw WorkspaceFileError.Undecodable();
        }
    }

    // Resolving.

    /// <summary>The file in absolute paths. Every key is standardized; dictionaries and sets compare keys as the
    /// flavor does (case-insensitively on Windows).</summary>
    public sealed class Resolved
    {
        /// <summary>The windows in file order.</summary>
        public required IReadOnlyList<LiveWindow> Windows { get; init; }

        /// <summary>The views of the repos that resolved, by absolute path; a repo stored without a view reads as empty.</summary>
        public required IReadOnlyDictionary<string, RepoViewState> Views { get; init; }

        /// <summary>The absolute paths of the tabs that did not resolve ("Repo not found").</summary>
        public required IReadOnlySet<string> Missing { get; init; }

        /// <summary>The <c>repos[]</c> entries that did not resolve, by absolute path, written back verbatim.</summary>
        public required IReadOnlyDictionary<string, Repo> Carried { get; init; }

        /// <summary>The stored strings of every tab and repo by the absolute path it resolved to, or its missing key.</summary>
        public required IReadOnlyDictionary<string, Original> Originals { get; init; }

        /// <summary>The absolute path of each <c>repos[]</c> entry, in file order.</summary>
        public required IReadOnlyList<string> RepoOrder { get; init; }

        /// <summary>The profile ids in file order.</summary>
        public required IReadOnlyList<Guid> ProfileOrder { get; init; }
    }

    /// <summary>
    /// Maps the file saved at <paramref name="filePath"/> to absolute paths: <c>path</c> first (relative to the file's
    /// folder), then <c>home</c> (<c>~</c> meaning <paramref name="homePath"/>); a candidate counts only when
    /// <paramref name="isRepository"/> holds. A tab or repo where neither holds is missing, keyed by its expanded
    /// <c>home</c> when it has one, else by its <c>path</c> against the file's folder. On Windows a stored UNC or device
    /// string is never a candidate, so <paramref name="isRepository"/> and <paramref name="disk"/> never see it.
    /// <paramref name="flavor"/> defaults to the host's; <paramref name="disk"/> to the real file system for the host
    /// flavor, none for another.
    /// </summary>
    public Resolved Resolve(
        string filePath, string homePath, Func<string, bool> isRepository, PathFlavor? flavor = null, WorkspaceDisk? disk = null)
    {
        var found = Ask<Found>("resolve", new() { File = this }, filePath, homePath, flavor, disk, isRepository);
        var comparer = (flavor ?? PathFlavor.Host).KeyComparer;
        return new Resolved
        {
            Windows = found.Windows,
            Views = ByPath(found.Views, comparer),
            Missing = new HashSet<string>(found.Missing, comparer),
            Carried = ByPath(found.Carried, comparer),
            Originals = ByPath(found.Originals, comparer),
            RepoOrder = found.RepoOrder,
            ProfileOrder = found.ProfileOrder,
        };
    }

    /// <summary>The core gives each key once, but the comparer takes a few Greek letters for one that the core tells
    /// apart: then the first counts.</summary>
    private static Dictionary<string, T> ByPath<T>(Dictionary<string, T> found, StringComparer comparer)
    {
        var entries = new Dictionary<string, T>(comparer);
        foreach (var (path, value) in found)
        {
            entries.TryAdd(path, value);
        }

        return entries;
    }

    // Building.

    /// <summary>
    /// Builds the file saved at <paramref name="filePath"/> from absolute paths. A path in <paramref name="originals"/>
    /// keeps its stored strings; any other gets fresh ones: <c>path</c> relative to the file's folder (written with
    /// <c>/</c>; the absolute path when no relative one exists, as for another drive), <c>home</c> as <c>~/...</c>
    /// under <paramref name="homePath"/>, else absolute. <c>repos</c> holds one entry per key of
    /// <paramref name="views"/> and <paramref name="carried"/> (a live view wins), in <paramref name="repoOrder"/>, new
    /// ones appended sorted by <c>path</c>; <c>profiles</c> follow <paramref name="profileOrder"/>, new ones appended
    /// sorted by id.
    /// </summary>
    public static WorkspaceFile Build(
        IReadOnlyList<LiveWindow> windows, IReadOnlyDictionary<string, RepoViewState> views, IReadOnlyList<Profile> profiles,
        IReadOnlyDictionary<string, Repo> carried, IReadOnlyDictionary<string, Original> originals,
        IReadOnlyList<string> repoOrder, IReadOnlyList<Guid> profileOrder, string filePath, string homePath,
        PathFlavor? flavor = null, WorkspaceDisk? disk = null)
    {
        var live = new Live(windows, views, profiles, carried, originals, repoOrder, profileOrder);
        return Ask<WorkspaceFile>("build", new() { Live = live }, filePath, homePath, flavor, disk);
    }

    /// <summary>
    /// The stored strings for a workspace saved again at <paramref name="filePath"/> (Save As): the entries of resolved
    /// paths are dropped (they get fresh strings), and each missing tab and carried repo keeps its <c>home</c> and gets
    /// a <c>path</c> from its absolute path relative to the new folder. Only the keys in <paramref name="missing"/> stay
    /// in <c>Originals</c>.
    /// </summary>
    public static (IReadOnlyDictionary<string, Original> Originals, IReadOnlyDictionary<string, Repo> Carried) Rebased(
        IReadOnlyDictionary<string, Original> originals, IReadOnlySet<string> missing, IReadOnlyDictionary<string, Repo> carried,
        string filePath, string homePath, PathFlavor? flavor = null, WorkspaceDisk? disk = null)
    {
        var fields = new Request { Originals = originals, Missing = [.. missing], Carried = carried };
        var rebased = Ask<Rebasing>("rebase", fields, filePath, homePath, flavor, disk);
        var comparer = (flavor ?? PathFlavor.Host).KeyComparer;
        return (ByPath(rebased.Originals, comparer), ByPath(rebased.Carried, comparer));
    }

    // Writing.

    /// <summary>
    /// Writes the file to <paramref name="path"/>, or to its target when it is a symlink, atomically (a temp file in the
    /// same folder, then a rename over it), with mode 600 off Windows. Throws <see cref="WorkspaceFileError"/> of kind
    /// <see cref="WorkspaceFileErrorKind.Empty"/> for no window or a window with no tab.
    /// </summary>
    public void Write(string path)
    {
        if (Windows.Count == 0 || Windows.Any(window => window.Tabs.Count == 0))
        {
            throw WorkspaceFileError.Empty();
        }

        var data = SwiftJson.Serialize(this, SwiftJsonFormatting.PrettyPrinted | SwiftJsonFormatting.SortedKeys);
        var flavor = PathFlavor.Host;
        var file = IdentityKey(path);
        var temp = flavor.Resolve(
            flavor.Parent(file), $".{flavor.LastComponent(file)}.{Guid.NewGuid().ToString("D").ToUpperInvariant()}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    // The calls "workspace.*" of histq_core.h.

    /// <summary>The files' own coding, and snake case for the names of the messages around them.</summary>
    private static readonly JsonSerializerOptions CoreOptions =
        new(SwiftJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>The core needs a round for each link the file is behind, 16 at most, and up to three for the
    /// paths.</summary>
    private const int MaxRounds = 24;

    private static T FromCore<T>(CoreView reply) =>
        JsonSerializer.Deserialize<T>(reply.Json, CoreOptions) ?? throw new JsonException("null instead of a reply");

    /// <summary>Sends a call again with every answer so far until it is done. In the last round the core asks nothing
    /// more, so a result always comes.</summary>
    private static T Ask<T>(
        string call, Request request, string filePath, string homePath, PathFlavor? flavor, WorkspaceDisk? disk,
        Func<string, bool>? isRepository = null)
        where T : class
    {
        var rules = flavor ?? PathFlavor.Host;
        var guarded = new GuardedDisk(rules, disk ?? (rules == PathFlavor.Host ? WorkspaceDisk.Host : WorkspaceDisk.None));
        var answers = new Answers();
        // The core always asks for this one. Known up front, it saves the first round, which would send all of `request`.
        answers.LinkTarget[filePath] = guarded.LinkTarget(filePath);
        request = request with
        {
            Place = new(filePath, homePath, rules == PathFlavor.Windows ? "windows" : "posix"), Answers = answers,
        };
        for (var round = 1; round <= MaxRounds; round++)
        {
            answers.IsLast = round == MaxRounds;
            var message = JsonSerializer.SerializeToUtf8Bytes(
                new Dictionary<string, Request> { ["workspace." + call] = request }, CoreOptions);
            var reply = NativeCore.Call(message, [], FromCore<Reply<T>>);
            if (reply.Done is { } done)
            {
                return done;
            }

            foreach (var path in reply.Needs?.IsRepository ?? [])
            {
                answers.IsRepository[path] = !rules.IsUncOrDevice(path) && isRepository?.Invoke(path) == true;
            }

            foreach (var path in reply.Needs?.RealPath ?? [])
            {
                answers.RealPath[path] = guarded.RealPath(path);
            }

            foreach (var path in reply.Needs?.LinkTarget ?? [])
            {
                answers.LinkTarget[path] = guarded.LinkTarget(path);
            }
        }

        throw new InvalidOperationException($"The Rust core gave no result in the last round of workspace.{call}.");
    }

    /// <summary>What a call sends: "place", "answers", and of the others only its own.</summary>
    private sealed record Request
    {
        public WorkspaceFile? File { get; init; }

        public Live? Live { get; init; }

        public IReadOnlyDictionary<string, Original>? Originals { get; init; }

        public IReadOnlyList<string>? Missing { get; init; }

        public IReadOnlyDictionary<string, Repo>? Carried { get; init; }

        public Place? Place { get; init; }

        public Answers? Answers { get; init; }
    }

    private sealed record Live(
        IReadOnlyList<LiveWindow> Windows, IReadOnlyDictionary<string, RepoViewState> Views, IReadOnlyList<Profile> Profiles,
        IReadOnlyDictionary<string, Repo> Carried, IReadOnlyDictionary<string, Original> Originals,
        IReadOnlyList<string> RepoOrder, IReadOnlyList<Guid> ProfileOrder);

    private sealed record Place(string File, string Home, string Rules);

    /// <summary>A null in one of the maps is an answer, and is sent.</summary>
    private sealed class Answers
    {
        public Dictionary<string, bool> IsRepository { get; } = [];

        public Dictionary<string, string?> RealPath { get; } = [];

        public Dictionary<string, string?> LinkTarget { get; } = [];

        public bool IsLast { get; set; }
    }

    private sealed record Reply<T>(T? Done = null, Needs? Needs = null)
        where T : class;

    private sealed record Needs(string[] IsRepository, string[] RealPath, string[] LinkTarget);

    private sealed record Found(
        IReadOnlyList<LiveWindow> Windows, Dictionary<string, RepoViewState> Views, string[] Missing,
        Dictionary<string, Repo> Carried, Dictionary<string, Original> Originals, IReadOnlyList<string> RepoOrder,
        IReadOnlyList<Guid> ProfileOrder);

    private sealed record Rebasing(Dictionary<string, Original> Originals, Dictionary<string, Repo> Carried);

    private sealed record Decoded(WorkspaceFile File, bool Lossless);

    private sealed record OtherVersion(VersionField Fields);

    private sealed record VersionField(long Version);

    /// <summary>A <see cref="WorkspaceDisk"/> that never sees a UNC or device path on Windows.</summary>
    private sealed class GuardedDisk(PathFlavor flavor, WorkspaceDisk disk)
    {
        public string? RealPath(string path) => flavor.IsUncOrDevice(path) ? null : disk.RealPath(path);

        public string? LinkTarget(string path) => flavor.IsUncOrDevice(path) ? null : disk.LinkTarget(path);
    }
}

/// <summary>
/// The file-system calls workspace paths make besides the existence check: the real path of an existing path (every
/// symlink in it resolved; null when it does not exist) and the target of a symlink as stored (null when the path is
/// not one). <see cref="Host"/> is the real file system, <see cref="None"/> makes no call.
/// </summary>
public sealed record WorkspaceDisk(Func<string, string?> RealPath, Func<string, string?> LinkTarget)
{
    public static WorkspaceDisk Host { get; } = new(HostRealPath, HostLinkTarget);

    public static WorkspaceDisk None { get; } = new(_ => null, _ => null);

    /// <summary>
    /// The target a <see cref="LinkTarget"/> gives for a link it will not resolve (a Windows link to a share, a device,
    /// another volume, or one it cannot read): a device path, so every UNC and device check refuses it.
    /// </summary>
    public const string RefusedLink = @"\\?\refused-link";

    /// <summary>
    /// On Windows, reads the raw reparse data of a path that is a reparse point, without following it
    /// (FSCTL_GET_REPARSE_POINT; Histq.Platform's <c>ReparsePoint.Read</c>, set by the app at launch); null when it
    /// cannot be read. Unset, every reparse point is refused.
    /// </summary>
    public static Func<string, byte[]?>? WindowsReparseReader { get; set; }

    /// <summary>
    /// The target of the link <paramref name="path"/> as stored (null when it is not a link). On Windows the reparse
    /// point is read and parsed (<see cref="ReparseData.Target"/>), never <see cref="FileSystemInfo.LinkTarget"/>, whose
    /// string loses what tells a local link from one to a share; a link it will not resolve gives
    /// <see cref="RefusedLink"/>.
    /// </summary>
    private static string? HostLinkTarget(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsLinkTarget(path);
        }

        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Windows: no link when the entry is not a reparse point (its attributes, read without following it) or
    /// is not there; else the parsed reparse data, or <see cref="RefusedLink"/> when it cannot be read.</summary>
    private static string? WindowsLinkTarget(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return RefusedLink;
        }

        if (!attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return null;
        }

        return WindowsReparseReader?.Invoke(path) is { } data ? ReparseData.Target(data) : RefusedLink;
    }

    /// <summary>
    /// The real path of <paramref name="path"/> (<see cref="ResolveLinks"/>), null when it does not exist. A UNC or
    /// device path, and a path whose links lead to one, is null before any call that could reach it: the existence
    /// check runs last, on the resolved local path.
    /// </summary>
    private static string? HostRealPath(string path)
    {
        var flavor = PathFlavor.Host;
        if (flavor.IsUncOrDevice(path))
        {
            return null;
        }

        return ResolveLinks(path, flavor, HostLinkTarget) is { } real && Path.Exists(real) ? real : null;
    }

    /// <summary>
    /// Resolves the links of <paramref name="path"/> component by component, as realpath(3), without following any:
    /// each component's own target is read with <paramref name="linkTarget"/> (no follow; null when it is not a link)
    /// and put in its place, at most 40 links. Null for a UNC or device path, when a link leads to one (refused before
    /// anything under it is touched) or there are too many links. Never checks that the result exists. With
    /// <paramref name="isLocalRoot"/> (received paths on Windows: <see cref="HostIsLocalRoot"/>), a root it refuses (a
    /// mapped network drive), the path's own or one a link leads to, is refused too.
    /// </summary>
    internal static string? ResolveLinks(
        string path, PathFlavor flavor, Func<string, string?> linkTarget, Func<string, bool>? isLocalRoot = null)
    {
        if (flavor.IsUncOrDevice(path))
        {
            return null;
        }

        var pending = flavor.Standardized(path);
        for (var hops = 0; hops <= 40; hops++)
        {
            var (root, parts) = flavor.RootAndParts(pending);
            if (isLocalRoot is not null && root.Length > 0 && !isLocalRoot(root))
            {
                return null;
            }

            var current = root;
            string? relinked = null;
            for (var index = 0; index < parts.Count && relinked is null; index++)
            {
                current = flavor.Resolve(current, parts[index]);
                if (linkTarget(current) is { } target)
                {
                    // An NT form (\??\UNC\server\share, \??\C:\x) names a device or a share as well, and so does
                    // one whose \??\ prefix was stripped (UNC\server\share, GLOBALROOT\Device\...): never relative.
                    if (flavor.IsUncOrDevice(target) || (flavor == PathFlavor.Windows && IsStrippedNtTarget(target)))
                    {
                        return null;
                    }

                    var rest = string.Join('/', parts.Skip(index + 1));
                    relinked = flavor.Resolve(flavor.Resolve(flavor.Parent(current), target), rest);
                    if (flavor.IsUncOrDevice(relinked))
                    {
                        return null;
                    }
                }
            }

            if (relinked is null)
            {
                return flavor.Standardized(current);
            }

            pending = relinked;
        }

        return null;
    }

    /// <summary>Whether the drive <paramref name="root"/> (<c>C:\</c>) is a local volume: fixed, removable, RAM or CD
    /// (<see cref="ReadEnvironmentCache.IsLocal"/>); a mapped network drive is not. Asks Windows for the drive's type
    /// only, which never reaches the share.</summary>
    internal static bool HostIsLocalRoot(string root) => ReadEnvironmentCache.IsLocal(root);

    /// <summary>A link target that is an NT path without its <c>\??\</c> prefix: <c>UNC\...</c> or
    /// <c>GLOBALROOT\...</c>, any case, either separator.</summary>
    private static bool IsStrippedNtTarget(string target) =>
        new[] { "UNC", "GLOBALROOT" }.Any(prefix =>
            target.Length > prefix.Length && target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && target[prefix.Length] is '\\' or '/');

    /// <summary>
    /// On Windows, <paramref name="real"/> (a real path: no link in it) with each name in its case on disk, read from
    /// its folder's listing; a name that cannot be read stays as written. Unchanged elsewhere, where names are
    /// case-sensitive, and for a UNC or device path, which is never listed.
    /// </summary>
    internal static string OnDiskCase(string real)
    {
        var flavor = PathFlavor.Host;
        if (flavor != PathFlavor.Windows || flavor.IsUncOrDevice(real))
        {
            return real;
        }

        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
        };
        var (root, parts) = flavor.RootAndParts(real);
        var current = root;
        foreach (var part in parts)
        {
            string name;
            try
            {
                name = new DirectoryInfo(current).EnumerateFileSystemInfos(part, options)
                    .FirstOrDefault(entry => string.Equals(entry.Name, part, StringComparison.OrdinalIgnoreCase))?.Name ?? part;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                name = part;
            }

            current = flavor.Resolve(current, name);
        }

        return flavor.Standardized(current);
    }
}

/// <summary>Why a workspace file was refused.</summary>
public enum WorkspaceFileErrorKind
{
    /// <summary>The file is not a workspace this build can decode.</summary>
    Undecodable,

    /// <summary>The file has another <c>version</c> (<see cref="WorkspaceFileError.Version"/>).</summary>
    UnsupportedVersion,

    /// <summary>A workspace is never written with no window, or with a window that has no tab.</summary>
    Empty,
}

/// <summary>A workspace file that cannot be read or written. Equal when the kind and version are equal.</summary>
public sealed class WorkspaceFileError : Exception, IEquatable<WorkspaceFileError>
{
    private WorkspaceFileError(WorkspaceFileErrorKind kind, long? version, string message)
        : base(message)
    {
        Kind = kind;
        Version = version;
    }

    public WorkspaceFileErrorKind Kind { get; }

    /// <summary>The file's version for <see cref="WorkspaceFileErrorKind.UnsupportedVersion"/>, else null.</summary>
    public long? Version { get; }

    public static WorkspaceFileError Undecodable() =>
        new(WorkspaceFileErrorKind.Undecodable, null, "The file is not a workspace.");

    public static WorkspaceFileError UnsupportedVersion(long version) =>
        new(WorkspaceFileErrorKind.UnsupportedVersion, version, $"The workspace has version {version}; this build reads version {WorkspaceFile.CurrentVersion}.");

    public static WorkspaceFileError Empty() =>
        new(WorkspaceFileErrorKind.Empty, null, "A workspace needs a window with a tab.");

    public bool Equals(WorkspaceFileError? other) => other is not null && Kind == other.Kind && Version == other.Version;

    public override bool Equals(object? obj) => Equals(obj as WorkspaceFileError);

    public override int GetHashCode() => HashCode.Combine(Kind, Version);
}

/// <summary>
/// The machine-local layout of an open or recently closed workspace, kept in <c>session.json</c>: window frames, native
/// tab groups, selection and collapsed manual groups, so arranging windows never rewrites the shared file.
/// </summary>
/// <param name="Path">The workspace file's identity key (<see cref="WorkspaceFile.IdentityKey"/>).</param>
/// <param name="Open">The workspace was open when the app quit, so the next launch reopens it.</param>
public sealed record WorkspaceLayout(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("open")] bool Open,
    [property: JsonPropertyName("windows")] IReadOnlyList<WorkspaceLayout.Window> Windows)
{
    /// <summary>Equal when every field is; <see cref="Path"/> compares as a key of this OS (case-insensitively on
    /// Windows), so one file opened with another case is one layout.</summary>
    public bool Equals(WorkspaceLayout? other) =>
        other is not null && PathFlavor.Host.KeysEqual(Path, other.Path) && Open == other.Open
        && Windows.SequenceEqual(other.Windows);

    public override int GetHashCode() => HashCode.Combine(PathFlavor.Host.KeyComparer.GetHashCode(Path), Open, Windows.Count);

    /// <summary>A workspace window by its id in the file.</summary>
    /// <param name="X">Screen points, as <see cref="SavedWindow"/>.</param>
    /// <param name="Group">The native tab group, numbered with the Untitled windows' groups.</param>
    /// <param name="SelectedPath">The selected tab's absolute repo path; null for a Welcome tab or none.</param>
    /// <param name="CollapsedGroups">The ids of the window's collapsed manual tab groups; null when none.</param>
    public sealed record Window(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("x")] double X,
        [property: JsonPropertyName("y")] double Y,
        [property: JsonPropertyName("width")] double Width,
        [property: JsonPropertyName("height")] double Height,
        [property: JsonPropertyName("group")] int Group,
        [property: JsonPropertyName("tabIndex")] int TabIndex,
        [property: JsonPropertyName("isSelectedInGroup")] bool IsSelectedInGroup,
        [property: JsonPropertyName("selectedPath")] string? SelectedPath = null,
        [property: JsonPropertyName("collapsedGroups")] IReadOnlyList<Guid>? CollapsedGroups = null)
    {
        public bool Equals(Window? other) =>
            other is not null && Id == other.Id && X.Equals(other.X) && Y.Equals(other.Y) && Width.Equals(other.Width)
            && Height.Equals(other.Height) && Group == other.Group && TabIndex == other.TabIndex
            && IsSelectedInGroup == other.IsSelectedInGroup
            && string.Equals(SelectedPath, other.SelectedPath, StringComparison.Ordinal)
            && SequenceEquality.Equal(CollapsedGroups, other.CollapsedGroups);

        public override int GetHashCode() => HashCode.Combine(Id, X, Y, Width, Height, Group, TabIndex);
    }
}
