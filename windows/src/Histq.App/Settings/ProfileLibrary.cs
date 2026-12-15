// The app's profiles: the ProfileStore in `<state folder>\profiles.json`, read once off the UI thread and saved off it
// after each change. Ported from App/Settings/ProfileLibrary.swift at 24127bc (state, saveError, loaded(), update and
// its versioned writer); the Mac's page helpers (add, duplicate, key files) come with the Settings panes. Unlike the
// Mac, deleting a profile also deletes its credentials (every Credential Manager target of its id), once a save
// without the profile worked.
using System.ComponentModel;
using System.Diagnostics;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Dispatching;

namespace Histq.App.Settings;

/// <summary>Where the profiles file read is.</summary>
internal enum ProfileLibraryState
{
    /// <summary>Not read yet.</summary>
    Idle,

    Loading,

    Loaded,

    /// <summary>The file exists but cannot be read or decoded: nothing is saved, so the user's profiles are never
    /// replaced by an empty store (<see cref="ProfileLibrary.LoadError"/> says why).</summary>
    Failed,
}

/// <summary>
/// The profiles every window shares (one per app, owned by WindowManager). Its members may be used from any thread:
/// the state is guarded and <see cref="Store"/> is an immutable snapshot. <see cref="Changed"/> is raised on the UI
/// thread after the read, each change and each save outcome. Settings edits the store with <see cref="UpdateAsync"/>;
/// each change is saved at once, in the background.
/// </summary>
internal sealed class ProfileLibrary
{
    private readonly Lock _gate = new();
    private readonly DispatcherQueue _dispatcher;

    /// <summary>Held by the save in progress, so saves run one at a time (on a worker).</summary>
    private readonly Lock _writeGate = new();

    private ProfileLibraryState _state = ProfileLibraryState.Idle;
    private ProfileStore? _store;
    private string? _loadError;
    private string? _saveError;

    /// <summary>The read in flight or done, so <see cref="LoadedAsync"/> can wait for it.</summary>
    private Task<ProfileStore?>? _read;

    /// <summary>Numbers the changes, so a save never replaces a newer one with an older store.</summary>
    private int _version;

    /// <summary>The version last written (under <see cref="_writeGate"/>).</summary>
    private int _written;

    /// <summary>The profiles a change removed and the version that removed them (under <see cref="_gate"/>): their
    /// credentials are deleted once a save of that version or a newer one worked, never before (a failed save leaves
    /// the profile on disk, so its sign-ins stay too).</summary>
    private readonly List<(Guid Id, int Version)> _removed = [];

    /// <summary>The saves started and not known to have ended (under <see cref="_gate"/>), for
    /// <see cref="WaitForSaves"/>.</summary>
    private Task _saves = Task.CompletedTask;

    /// <param name="file">The profiles file, <see cref="ProfileStore.FileFor"/> of the state root.</param>
    /// <param name="dispatcher">The UI thread's queue, where <see cref="Changed"/> is raised.</param>
    /// <param name="credentials">Where the profiles' account tokens are; a deleted profile's are deleted there.</param>
    public ProfileLibrary(string file, DispatcherQueue dispatcher, ICredentialStore credentials)
    {
        File = file;
        _dispatcher = dispatcher;
        Credentials = credentials;
    }

    /// <summary>The read finished, the store changed, or <see cref="SaveError"/> changed. Raised on the UI thread.</summary>
    public event EventHandler? Changed;

    public string File { get; }

    /// <summary>The account tokens of the profiles (<see cref="Support.HostingTokens.CredentialsAsync"/>). Blocking:
    /// call it off the UI thread.</summary>
    public ICredentialStore Credentials { get; }

    public ProfileLibraryState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>The store once read; null before, while reading again and after a failed read.</summary>
    public ProfileStore? Store
    {
        get { lock (_gate) return _store; }
    }

    /// <summary>Every profile, in the user's order; empty until the store is read.</summary>
    public IReadOnlyList<Profile> Profiles => Store?.Profiles ?? [];

    /// <summary>The profile of new tabs (the store's <c>defaultProfileID</c>); null for none.</summary>
    public Profile? DefaultProfile => Store?.DefaultProfile;

    /// <summary>Why the file could not be read (state <see cref="ProfileLibraryState.Failed"/>), for the Profiles page.</summary>
    public string? LoadError
    {
        get { lock (_gate) return _loadError; }
    }

    /// <summary>The last failed save, for the Profiles page; null once a save works again.</summary>
    public string? SaveError
    {
        get { lock (_gate) return _saveError; }
    }

    /// <summary>Starts reading the file the first time; later calls do nothing.</summary>
    public void LoadIfNeeded()
    {
        lock (_gate)
        {
            if (_state != ProfileLibraryState.Idle) return;
        }
        Reload();
    }

    /// <summary>Reads the file again after a failed read (the Try Again button); does nothing while reading or once
    /// read.</summary>
    public void Reload()
    {
        lock (_gate)
        {
            if (_state is ProfileLibraryState.Loading or ProfileLibraryState.Loaded) return;
            _state = ProfileLibraryState.Loading;
            _loadError = null;
            _read = Task.Run(Read);
        }
        RaiseChanged();
    }

    /// <summary>
    /// The store once the file is read (starting the read if nobody did); null when it could not be read. A tab whose
    /// profile is not resolved yet waits here before a write, so it never commits as nobody by accident. Never faults.
    /// </summary>
    public Task<ProfileStore?> LoadedAsync()
    {
        LoadIfNeeded();
        lock (_gate) return _read!;
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the loaded store, raises <see cref="Changed"/> and saves a copy off the UI
    /// thread; the profiles the change removed lose their credentials once a save without them worked (after a failed
    /// save, at the next one that works). Does nothing before the store is read, after a failed read, or when the change
    /// leaves the store as it was. <paramref name="change"/> runs on the calling thread (again if another change won the
    /// race), so a change that reads the disk (<see cref="ProfileStore.Remember"/>) is called off the UI thread. The task
    /// ends once the save and the credential deletes it allowed ran; it never faults.
    /// </summary>
    public Task UpdateAsync(Func<ProfileStore, ProfileStore> change)
    {
        while (true)
        {
            ProfileStore current;
            lock (_gate)
            {
                if (_state != ProfileLibraryState.Loaded || _store is null) return Task.CompletedTask;
                current = _store;
            }
            var next = change(current);
            if (next.Equals(current)) return Task.CompletedTask;
            var kept = next.Profiles.Select(profile => profile.Id).ToHashSet();
            var removed = current.Profiles.Select(profile => profile.Id).Where(id => !kept.Contains(id)).ToList();
            lock (_gate)
            {
                if (!ReferenceEquals(_store, current)) continue;
                _store = next;
                _version++;
                foreach (var id in removed) _removed.Add((id, _version));
                break;
            }
        }
        RaiseChanged();

        var save = Task.Run(() =>
        {
            foreach (var id in Write()) DeleteCredentials(id);
        });
        lock (_gate) _saves = _saves.IsCompleted ? save : Task.WhenAll(_saves, save);
        return save;
    }

    /// <summary>
    /// Quitting: blocks until every save started so far (and its credential deletes) ended, or
    /// <paramref name="timeout"/> passed, so a change made just before the quit is on disk. False when one still runs.
    /// Never throws.
    /// </summary>
    public bool WaitForSaves(TimeSpan timeout)
    {
        Task saves;
        lock (_gate) saves = _saves;
        try
        {
            return saves.Wait(timeout);
        }
        catch (AggregateException)
        {
            // A save never faults (Write and DeleteCredentials catch); ended all the same.
            return true;
        }
    }

    /// <summary>Deletes profile <paramref name="id"/> (repos that remembered it fall back to the default) and its
    /// credentials.</summary>
    public Task DeleteAsync(Guid id) => UpdateAsync(store => store.Delete(id));

    private ProfileStore? Read()
    {
        ProfileStore? store = null;
        string? error = null;
        try
        {
            store = ProfileStore.Load(File);
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Histq: profiles.json not read: {failure.Message}");
            error = $"Histq could not read its profiles file ({File}), so it leaves it untouched. {failure.Message}";
        }

        lock (_gate)
        {
            _state = store is null ? ProfileLibraryState.Failed : ProfileLibraryState.Loaded;
            _store = store;
            _loadError = error;
        }
        RaiseChanged();
        return store;
    }

    /// <summary>
    /// Saves the store as it is now unless that version was written already (worker thread), so an older store never
    /// replaces a newer one, even after a failed save. Reports what the save allows: the removed profiles whose
    /// credentials may go now (removed by a version on disk, and not in the store written, as a profile imported again
    /// with its id is). Empty when the save failed: those wait for the next save that works.
    /// </summary>
    private List<Guid> Write()
    {
        string? error;
        List<Guid> deletable;
        lock (_writeGate)
        {
            ProfileStore? store;
            int version;
            lock (_gate)
            {
                store = _store;
                version = _version;
            }
            if (store is null || version <= _written) return TakeRemoved(store);
            try
            {
                store.Save(File);
                _written = version;
                error = null;
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: profiles.json not saved: {failure.Message}");
                error = $"Profiles could not be saved: {failure.Message}";
            }

            deletable = error is null ? TakeRemoved(store) : [];
        }

        bool changed;
        lock (_gate)
        {
            changed = _saveError != error;
            _saveError = error;
        }
        if (changed) RaiseChanged();
        return deletable;
    }

    /// <summary>Takes the removed profiles of the versions written so far (<see cref="_written"/>, under
    /// <see cref="_writeGate"/>), keeping out any that <paramref name="written"/>, the store on disk, has again.</summary>
    private List<Guid> TakeRemoved(ProfileStore? written)
    {
        var deletable = new List<Guid>();
        lock (_gate)
        {
            for (int index = _removed.Count - 1; index >= 0; index--)
            {
                var (id, version) = _removed[index];
                if (version > _written) continue;
                _removed.RemoveAt(index);
                if (written?.ProfileById(id) is null && !deletable.Contains(id)) deletable.Add(id);
            }
        }
        return deletable;
    }

    /// <summary>Deletes every credential of profile <paramref name="id"/> (worker thread); a failure is only logged, by
    /// its Win32 code. The OAuth refresher forgets each of its account targets before (a renewal in flight saves
    /// nothing over the delete) and after, as HostingTokens.DeleteAsync does.</summary>
    private void DeleteCredentials(Guid id)
    {
        List<string> targets = [];
        try
        {
            targets = [.. Credentials.List().Where(target => target.ProfileId == id).Select(target => target.Name)];
            targets.ForEach(Support.HostingTokens.Refresher.Forget);
            Credentials.DeleteProfile(id);
        }
        catch (Win32Exception failure)
        {
            Trace.WriteLine($"Histq: a deleted profile's credentials not deleted: Win32 error {failure.NativeErrorCode}");
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Histq: a deleted profile's credentials not deleted: {failure.GetType().Name}");
        }
        finally
        {
            targets.ForEach(Support.HostingTokens.Refresher.Forget);
        }
    }

    private void RaiseChanged() => _dispatcher.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));
}
