// Remembers the filter and diff driver names `GitInvocation.ReadEnvironmentAsync` lists in a folder, so a repeated read
// there runs no `git config` process. Those names are a security guard (a read must never run a filter or textconv the
// repo configures), so every doubt is a miss. The core decides that: see histq_core.h ("read_env.drivers").

namespace Histq.Core;

/// <summary>
/// The driver names of recent read environments, one entry per folder, git and listing environment. Safe to share
/// between tasks; pass it to <see cref="GitInvocation.ReadEnvironmentAsync"/>.
/// </summary>
public sealed class ReadEnvironmentCache
{
    private readonly CoreHandle _handle = NativeCore.Call(
        CoreMessage.Request("read_env.cache", new { }), reply => new CoreHandle(reply.Decode<Created>().Cache));

    private sealed record Created(ulong Cache);

    /// <summary>The filter and diff driver names git lists in <paramref name="cwd"/> with <paramref name="env"/>.
    /// Throws as <see cref="GitInvocation.DriversAsync"/> does.</summary>
    internal async Task<(IReadOnlyList<string> Filters, IReadOnlyList<string> Diffs)> DriversAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        using var open = _handle.Open();
        return await GitInvocation.CachedDriversAsync(open.Id, runner, cwd, env, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether <paramref name="root"/>, the root of a drive, is that of a local volume (fixed, removable, RAM or CD,
    /// not a mapped network drive) that is there. Asks for the drive's type first, which never reaches a share.
    /// </summary>
    internal static bool IsLocal(string root)
    {
        if (PathFlavor.Host.IsUncOrDevice(root))
        {
            return false;
        }

        try
        {
            return new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram
                       or DriveType.CDRom
                   && Directory.Exists(root);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or NotSupportedException)
        {
            return false;
        }
    }
}
