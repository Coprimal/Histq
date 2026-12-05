// One running read per pull request and list, shared by every caller that asks while it runs, as GitLab's
// `threadLoads`: the reads of one detail load (the comments, the threads, the history) make one request (one paging),
// and nothing is kept once it finished.
// Ported from InFlightLoads.swift at 76522de. The Mac runs the read in an unstructured `Task`, which no caller's
// cancellation reaches, and a caller waits for its value; here the read runs through Task.Run and takes no
// cancellation token, so one caller giving up never fails the others.
namespace Histq.Core;

/// <summary>
/// The running read of each pull request (its key: the pull request's percent-encoded URL path): a read still running
/// for the key is joined, else a new one starts, and it leaves when it finishes (only itself, never a newer read that
/// replaced it after a write), so a later detail load fetches again. <see cref="Forget"/> drops the reads of a pull
/// request after a write under its path, so the re-read after an action is fresh. Held by a client's memo, shared by
/// copies.
/// </summary>
internal sealed class InFlightLoads<TValue>
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (object Token, Task<TValue> Task)> _loads = new(StringComparer.Ordinal);

    /// <summary>The value of the read running for <paramref name="key"/>, else of <paramref name="load"/> started now
    /// (outside the caller's context, not cancelled by any caller). Its failure reaches every caller that joined
    /// it.</summary>
    internal Task<TValue> SharedAsync(string key, Func<Task<TValue>> load)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(load);
        lock (_lock)
        {
            if (_loads.TryGetValue(key, out var running))
                return running.Task;
            var token = new object();
            var task = Task.Run(async () =>
            {
                try
                {
                    return await load().ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock)
                    {
                        if (_loads.TryGetValue(key, out var entry) && entry.Token == token)
                            _loads.Remove(key);
                    }
                }
            });
            _loads[key] = (token, task);
            return task;
        }
    }

    /// <summary>Drops the read of every pull request whose path is <paramref name="written"/>'s path or a parent of
    /// it.</summary>
    internal void Forget(Uri written)
    {
        ArgumentNullException.ThrowIfNull(written);
        var path = written.AbsolutePath;
        lock (_lock)
        {
            var dropped = _loads.Keys
                .Where(key => path == key || path.StartsWith(key + "/", StringComparison.Ordinal))
                .ToList();
            foreach (var key in dropped)
                _loads.Remove(key);
        }
    }

    /// <summary>Drops every running read, after a write whose path names no pull request (GitLab's applied
    /// suggestions).</summary>
    internal void ForgetAll()
    {
        lock (_lock)
        {
            _loads.Clear();
        }
    }
}
