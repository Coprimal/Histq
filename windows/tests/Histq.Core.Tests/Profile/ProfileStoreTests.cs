// Key-feature tests for ProfileStore, in a temp folder (never the app's state folder): a store survives a save and a
// load in the Mac's file shape; a remembered repo resolves to its profile, any other repo to the default; deleting the
// default clears it; importing only adds unknown ids; a damaged file throws and stays as it was. Ported from
// ProfileStoreTests.swift at 24127bc (the cases above only).
using System.Text;
using System.Text.Json;

namespace Histq.Core.Tests;

public sealed class ProfileStoreTests
{
    private static readonly Profile Personal =
        new("Personal", "#E5B13A", new ProfileIdentity("Me", "me@histq.invalid"));

    private static readonly Profile Work = new("Work", "#3A8EE5", new ProfileIdentity("Me", "me@work.invalid"));

    // A saved store loads back equal, with the Mac's top-level keys, owner-only off Windows; a missing file is empty.
    [Fact]
    public void SaveAndLoadRoundTrip()
    {
        using var sandbox = new Sandbox();
        Assert.Equal(new ProfileStore(), ProfileStore.Load(sandbox.File));
        var store = new ProfileStore([Personal, Work], Personal.Id).Remember(Work.Id, sandbox.Repo("repo-a"));

        store.Save(sandbox.File);

        var loaded = ProfileStore.Load(sandbox.File);
        Assert.Equal(store, loaded);
        Assert.Equal(Work, loaded.ProfileForRepo(sandbox.Repo("repo-a")));
        using var json = JsonDocument.Parse(File.ReadAllBytes(sandbox.File));
        Assert.Equal(
            ["defaultProfileID", "profiles", "repoProfiles"],
            json.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(Personal.Id.ToString("D").ToUpperInvariant(), json.RootElement.GetProperty("defaultProfileID").GetString());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(sandbox.File));
        }
    }

    // A remembered repo resolves to its profile under another spelling of its path; any other repo gets the default.
    [Fact]
    public void RememberedRepoResolvesAndOthersGetTheDefault()
    {
        using var sandbox = new Sandbox();
        var store = new ProfileStore([Personal, Work], Work.Id).Remember(Personal.Id, sandbox.Repo("repo-a"));

        Assert.Equal(Personal, store.ProfileForRepo(sandbox.Repo("repo-a") + Path.DirectorySeparatorChar));
        Assert.Equal(Work, store.ProfileForRepo(sandbox.Repo("repo-b")));
    }

    // Deleting the default profile clears the default and forgets the repos remembered with it.
    [Fact]
    public void DeleteClearsTheDefault()
    {
        using var sandbox = new Sandbox();
        var store = new ProfileStore([Personal, Work], Work.Id).Remember(Work.Id, sandbox.Repo("repo-a"));

        var deleted = store.Delete(Work.Id);

        Assert.Null(deleted.DefaultProfileId);
        Assert.Empty(deleted.RepoProfiles);
        Assert.Equal([Personal], deleted.Profiles);
        Assert.Null(deleted.ProfileForRepo(sandbox.Repo("repo-a")));
    }

    // Importing adds unknown ids once (the first of a repeated id) and never replaces a local profile of the same id,
    // the default or the repos' profiles.
    [Fact]
    public void ImportAddsUnknownIdsAndKeepsLocalProfiles()
    {
        using var sandbox = new Sandbox();
        var store = new ProfileStore([Personal, Work], Personal.Id).Remember(Work.Id, sandbox.Repo("repo-a"));
        var shared = new Profile("Shared", "#55AA55", new ProfileIdentity("Team", "team@histq.invalid"));
        var foreignWork = Work with { Name = "Work (from a workspace)", Identity = new ProfileIdentity("Me", "someone@else.invalid") };

        var (imported, added) = store.ImportProfiles([foreignWork, shared, shared with { Name = "Shared (later copy)" }]);

        Assert.Equal([shared], added);
        Assert.Equal([Personal, Work, shared], imported.Profiles);
        Assert.Equal(Personal.Id, imported.DefaultProfileId);
        Assert.Equal(store.RepoProfiles, imported.RepoProfiles);
    }

    // A damaged file throws a typed error instead of loading empty, and the load leaves it as it was.
    [Fact]
    public void CorruptFileThrowsAndIsKept()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.File)!);
        var damaged = Encoding.UTF8.GetBytes("""{"profiles": [{"name": "Personal""");
        File.WriteAllBytes(sandbox.File, damaged);

        var error = Assert.Throws<ProfileStoreError>(() => ProfileStore.Load(sandbox.File));

        Assert.Equal(ProfileStoreErrorKind.Undecodable, error.Kind);
        Assert.Equal(damaged, File.ReadAllBytes(sandbox.File));
    }

    /// <summary>A temp folder with a store file path (its folder not made yet) and two repo folders.</summary>
    private sealed class Sandbox : IDisposable
    {
        private readonly string _folder = Fixtures.MakeTempDirectory("HistqProfileStore");

        public Sandbox()
        {
            Directory.CreateDirectory(Repo("repo-a"));
            Directory.CreateDirectory(Repo("repo-b"));
        }

        public string File => Path.Combine(_folder, "state", ProfileStore.FileName);

        public string Repo(string name) => Path.Combine(_folder, name);

        public void Dispose() => Fixtures.RemoveTempDirectory(_folder);
    }
}
