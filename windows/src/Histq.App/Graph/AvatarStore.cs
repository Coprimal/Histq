// Real avatars for the app's views, ported from AvatarStore.swift at 76522de (avatar, gitHubAvatar, hostedAvatar,
// load, loaded, AvatarImages): the authors' pictures in "real" mode (Gravatar, GitHub's for a noreply address) and
// GitHub's bots' in every mode, the GitHub accounts' of github.com and the avatar URLs a hosting API gave (GitLab,
// Bitbucket Cloud) in every mode. Nothing here waits: a picture not loaded yet starts its load and the caller draws its
// local avatar (AvatarRenderer); its arrival tells Changed. The URL rules, the disk cache and the anonymous fetch are
// Core's AvatarSources.
//
// Windows:
// - The store holds no mode: the caller passes the avatarMode it draws with (the graph's renderer is made again when
//   the mode changes), so the mode never has two owners.
// - Changed is coalesced: the identities that arrived are told together, once per UI-thread turn, not one event per
//   picture.
// - Pictures are kept decoded (premultiplied BGRA, at most the asked size a side; ImageDecode off the UI thread) and
//   made into Win2D bitmaps by the views on their own canvas device, so a lost device never loses them.
// - At most four loads run at once (the Mac session's httpMaximumConnectionsPerHost).
// - The disk cache is `%LOCALAPPDATA%\Histq\Avatars`, `<stateDir>\Avatars` under `-HistqStateDir` (or
//   HISTQ_DATA_ROOT), as HostedHtmlView's WebView2 folder, so a QA run never reads or writes the real profile's.
// - An AI coding agent's address (CodingAgent: Claude, Codex, Cursor, Copilot, ...) shows the agent's bundled logo in
//   every mode, its GitHub bot account included, and is never loaded (AvatarStore.avatar and agentAvatar at ee39bcc):
//   AgentAvatar draws it once per agent and size (AgentLogos).
// - The disk cache has a size cap (M11 task 13.3; the Mac's has none): once its pictures pass DiskCap, the oldest
//   written go until they are under DiskTarget, and 404 markers older than AvatarSources.NotFoundTtl go too (Core's
//   AvatarDiskCache.Trim). The trim runs off the UI thread when the store is made and after every TrimEvery pictures
//   that arrived; it lists only the cache folder's own files (no subfolder, no link) and deletes only names the cache
//   writes (<hash>-<pixels>.img, <hash>.404). A picture trimmed is loaded again when next asked.
// - A code host account known only by its login (a reviewer, an assignee the API gave without a picture URL) gets the
//   picture URL the same host gave for that login elsewhere on the page or in the lists (RememberHosted /
//   HostedUrl, M11 task 13.3; the Mac draws the login's local avatar). Only URLs AvatarSources.HostedIdentity accepts
//   for that host are kept, by host and login, so nothing new is ever fetched from another host.
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Histq.App.Graph;

/// <summary>
/// The real avatars, by identity and size (<see cref="AvatarSources.Identity"/>, the pixels a side). Each getter returns
/// the picture when it is in memory, else null at once and, unless that picture already failed this session, starts its
/// load off the UI thread (one per identity and size at a time): the disk cache, then the network through
/// <see cref="HostingHttp.Client"/> with no token (<see cref="AvatarSources.LoadAsync{T}"/>). A load that ends with a
/// picture tells <see cref="Changed"/>; one that ends without (a 404, offline, an error, bytes that do not decode) keeps
/// the caller's local avatar for the session. Ported from AvatarStore.swift at 76522de. UI thread.
/// </summary>
internal sealed class AvatarStore
{
    /// <summary>The pictures kept in memory: past it the cache starts over (AvatarImages.limit).</summary>
    private const int Limit = 1000;

    /// <summary>Windows: loads at once.</summary>
    private const int MaxLoads = 4;

    /// <summary>Windows: the only types an avatar is decoded from (TIFF, ICO and BMP are a miss): fewer codecs read
    /// bytes from the network.</summary>
    private static readonly ImageKind[] AvatarKinds = [ImageKind.Png, ImageKind.Jpeg, ImageKind.Gif, ImageKind.WebP];

    /// <summary>The agents' avatars kept at most (20 agents at a few sizes); past it they start over.</summary>
    private const int AgentLimit = 256;

    /// <summary>Windows: the disk cache's pictures past this many bytes are trimmed to <see cref="DiskTarget"/>.</summary>
    internal const long DiskCap = 64L * 1024 * 1024;

    /// <summary>Windows: what a trim leaves at most.</summary>
    internal const long DiskTarget = 48L * 1024 * 1024;

    /// <summary>Windows: pictures arrived between two trims.</summary>
    private const int TrimEvery = 200;

    /// <summary>Windows: logins whose picture URL is kept, per host, at most; past it they start over.</summary>
    private const int HostedUrlLimit = 2000;

    private static AvatarStore? s_shared;

    /// <summary>The agents' drawn avatars, by <c>raw value|pixels</c>; null: it could not be drawn (not tried again this
    /// session, but after a lost device: tried again once Win2D recovered).</summary>
    private static readonly Dictionary<string, DecodedImage?> s_agents = new(StringComparer.Ordinal);

    /// <summary>The agents whose logo drew nothing, logged once each (crash.log).</summary>
    private static readonly HashSet<CodingAgent> s_agentsBlank = [];

    private readonly DispatcherQueue _dispatcher;
    private readonly AvatarDiskCache _disk;
    private readonly SemaphoreSlim _loads = new(MaxLoads);

    /// <summary>The loaded pictures, by <c>identity|pixels</c>. Not a cache that drops entries on its own (the Mac's
    /// note on NSCache): they stay until <see cref="Limit"/>, then all go.</summary>
    private readonly Dictionary<string, DecodedImage> _images = new(StringComparer.Ordinal);

    /// <summary>Keys whose load ended without a picture: the local avatar stays this session.</summary>
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

    /// <summary>Keys being loaded.</summary>
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);

    /// <summary>The identities whose picture arrived since <see cref="Changed"/> was last told.</summary>
    private HashSet<string> _arrived = new(StringComparer.Ordinal);

    private bool _flushQueued;

    /// <summary>Pictures arrived since the last trim; a trim is running.</summary>
    private int _sinceTrim;
    private bool _trimming;

    /// <summary>Windows: the picture URLs code hosts gave, by <see cref="AvatarSources.HostedAccountKey"/> (the lowercased login; Bitbucket Cloud's
    /// account id): an account known only by its login gets its picture from them
    /// (<see cref="HostedUrl"/>). UI thread.</summary>
    private readonly Dictionary<string, string> _hostedUrls = new(StringComparer.Ordinal);

    internal AvatarStore(DispatcherQueue dispatcher, string directory)
    {
        _dispatcher = dispatcher;
        _disk = new AvatarDiskCache(directory);
        Trim();
    }

    /// <summary>The app's store, made on first use on the UI thread.</summary>
    internal static AvatarStore Shared => s_shared ??= new AvatarStore(
        DispatcherQueue.GetForCurrentThread(), Folder(((App)Application.Current).StatePaths));

    /// <summary>Windows: the disk cache's folder: <c>&lt;stateDir&gt;\Avatars</c> in a QA state-dir run, else
    /// <c>%LOCALAPPDATA%\HistqData\Avatars</c> (outside the Velopack root, which an update replaces). Created on the
    /// first write.</summary>
    internal static string Folder(StatePaths paths) =>
        paths.IsStateDirMode
            ? Path.Combine(paths.Root, "Avatars")
            : Path.Combine(paths.DataRoot, "Avatars");

    /// <summary>
    /// Pictures arrived (the Mac's <c>didChange</c> with its email): the identities whose picture is now in memory
    /// (<see cref="AvatarSources.Identity"/> of an author, <see cref="AvatarSources.GitHubIdentity"/>, or
    /// <see cref="AvatarSources.HostedIdentity"/>), told together on the UI thread, at most once per UI-thread turn. A
    /// view drops what it drew for those identities and redraws (<see cref="Matches"/>).
    /// </summary>
    internal event Action<IReadOnlySet<string>>? Changed;

    /// <summary>Whether the author (<paramref name="email"/>, <paramref name="name"/>, raw) is one of
    /// <paramref name="changed"/> (AvatarStore.matches).</summary>
    internal static bool Matches(string email, string name, IReadOnlySet<string> changed) =>
        changed.Contains(AvatarSources.Identity(email, name));

    /// <summary>
    /// The author's picture at <paramref name="pixels"/> a side (the node's diameter in device pixels) when
    /// <paramref name="mode"/> is <see cref="AvatarMode.Real"/>, and a GitHub bot's (<c>[bot]@users.noreply.github.com</c>)
    /// in every mode; null otherwise, and while it loads. Never for an author without an email, a provider's own
    /// address, or an email that spells an <c>owner:</c> or <c>avatar:</c> identity
    /// (<see cref="AvatarSources.IsAuthorLoadable"/>). An author's emoji wins over it: the caller asks only when none is
    /// set (AvatarStore.avatar).
    /// </summary>
    internal DecodedImage? Author(string email, string name, int pixels, AvatarMode mode)
    {
        string identity = AvatarSources.Identity(email, name);
        // An agent shows its logo (AgentAvatar), its bot account too: nothing is loaded for it.
        if (!AvatarSources.IsAuthorLoadable(identity) || CodingAgent.Of(identity) is not null)
            return null;
        // A bot's avatar sends only the bot's login to GitHub.
        return mode == AvatarMode.Real || AvatarSources.IsGitHubBot(identity) ? Picture(identity, pixels) : null;
    }

    /// <summary>The AI coding agent the author (<paramref name="email"/>, <paramref name="name"/>, raw) is, by email only
    /// (<see cref="CodingAgents"/>); null for anyone else. Its avatar is <see cref="AgentAvatar"/> in every mode, before
    /// an emoji or the mode's (AvatarStore.avatar at ee39bcc).</summary>
    internal static CodingAgent? AgentOf(string email, string name) =>
        CodingAgent.Of(AvatarSources.Identity(email, name));

    /// <summary>
    /// The avatar of <paramref name="agent"/> at <paramref name="pixels"/> a side (agentAvatar at ee39bcc: its logo in its
    /// color on the dark disc, <see cref="AgentLogos.Render"/>), drawn on first use and kept by agent and size; null when it
    /// could not be drawn (the caller shows the plain dark disc, never a generated or initials avatar). UI thread.
    /// </summary>
    internal static DecodedImage? AgentAvatar(CodingAgent agent, int pixels)
    {
        pixels = Math.Clamp(pixels, 1, 512);
        string key = agent.RawValue + "|" + pixels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (s_agents.TryGetValue(key, out DecodedImage? made))
            return made;
        DecodedImage? image = null;
        CanvasDevice? device = null;
        try
        {
            // The device Render draws on (the shared one), kept to ask after a failure: a lost one is replaced.
            device = CanvasDevice.GetSharedDevice();
            image = AgentLogos.Render(agent, pixels);
            // A document that parses but draws nothing (or is not read back) is logged once per agent.
            if (image is null && s_agentsBlank.Add(agent))
                CrashLog.Recovered("Agent avatar (not drawn)",
                    new InvalidOperationException($"the {agent.RawValue} logo drew nothing"));
        }
        catch (Exception error)
        {
            // A lost device is not the logo's fault: neither kept nor logged (each frame would), so it is drawn again
            // once Win2D recovered.
            if (IsDeviceLost(device, error))
                return null;
            CrashLog.Recovered("Agent avatar (not drawn)", error);
        }

        if (s_agents.Count >= AgentLimit)
            s_agents.Clear();
        s_agents[key] = image;
        return image;
    }

    /// <summary>Whether <paramref name="error"/> is <paramref name="device"/> lost (no device, or its check throwing:
    /// not).</summary>
    private static bool IsDeviceLost(CanvasDevice? device, Exception error)
    {
        if (device is null)
            return false;
        try
        {
            return device.IsDeviceLost(error.HResult);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The GitHub avatar of the account <paramref name="login"/> of github.com (<paramref name="id"/>: its user
    /// id, when known), in every mode; null while it loads (AvatarStore.gitHubAvatar). Only for github.com's accounts:
    /// for the stub and Enterprise hosts, draw the local avatar of the login, which sends nothing.</summary>
    internal DecodedImage? GitHub(string login, long? id, int pixels) =>
        Picture(AvatarSources.GitHubIdentity(login, id), pixels);

    /// <summary>The avatar at <paramref name="url"/>, the avatar URL a hosting API gave for an account of a repository
    /// on <paramref name="host"/>, in every mode, when <see cref="AvatarSources.HostedIdentity"/> accepts it; null
    /// otherwise and while it loads (AvatarStore.hostedAvatar). Never for Azure DevOps, whose pictures need the
    /// token.</summary>
    internal DecodedImage? Hosted(string? url, string host, int pixels) =>
        AvatarSources.HostedIdentity(url, host) is { } identity ? Picture(identity, pixels) : null;

    /// <summary>Windows: keeps <paramref name="url"/>, the picture URL <paramref name="host"/>'s API gave for
    /// <paramref name="login"/>, when <see cref="AvatarSources.HostedIdentity"/> accepts it for that host, so the same
    /// login shown elsewhere without one gets it (<see cref="HostedUrl"/>). UI thread.</summary>
    internal void RememberHosted(string host, string login, long? id, string? url)
    {
        if (url is null || AvatarSources.HostedIdentity(url, host) is null
            || AvatarSources.HostedAccountKey(host, login, id) is not { } key)
            return;
        if (_hostedUrls.TryGetValue(key, out string? known) && string.Equals(known, url, StringComparison.Ordinal))
            return;
        if (_hostedUrls.Count >= HostedUrlLimit && !_hostedUrls.ContainsKey(key))
            _hostedUrls.Clear();
        _hostedUrls[key] = url;
    }

    /// <summary>Windows: the picture URL <paramref name="host"/> gave for <paramref name="login"/> elsewhere
    /// (<see cref="RememberHosted"/>); null when none was seen. UI thread.</summary>
    internal string? HostedUrl(string host, string login, long? id) =>
        AvatarSources.HostedAccountKey(host, login, id) is { } key && _hostedUrls.TryGetValue(key, out string? url)
            ? url
            : null;

    private DecodedImage? Picture(string identity, int pixels)
    {
        string key = identity + "|" + pixels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_images.TryGetValue(key, out DecodedImage? image))
            return image;
        if (!_missing.Contains(key))
            Load(identity, key, pixels);
        return null;
    }

    /// <summary>Starts the load of <paramref name="key"/> unless it runs.</summary>
    private void Load(string identity, string key, int pixels)
    {
        if (!_inFlight.Add(key))
            return;
        _ = Task.Run(async () =>
        {
            DecodedImage? image = null;
            try
            {
                await _loads.WaitAsync().ConfigureAwait(false);
                try
                {
                    image = await AvatarSources.LoadAsync(
                        identity, pixels, _disk,
                        (data, ct) => ImageDecode.DecodeAsync(data, AvatarSources.MaxBytes, ct, pixels, AvatarKinds))
                        .ConfigureAwait(false);
                }
                finally
                {
                    _loads.Release();
                }
            }
            catch (Exception error)
            {
                CrashLog.Recovered("AvatarStore.Load", error);
            }

            _dispatcher.TryEnqueue(() => Loaded(key, identity, image));
        });
    }

    /// <summary>A load ended: the picture is kept and its identity told (coalesced), or the key is a miss for the
    /// session and nothing redraws.</summary>
    private void Loaded(string key, string identity, DecodedImage? image)
    {
        _inFlight.Remove(key);
        if (image is null)
        {
            _missing.Add(key);
            return;
        }

        if (_images.Count >= Limit && !_images.ContainsKey(key))
            _images.Clear();
        _images[key] = image;
        _arrived.Add(identity);
        if (++_sinceTrim >= TrimEvery)
            Trim();
        if (_flushQueued)
            return;
        _flushQueued = true;
        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Flush))
            _flushQueued = false;
    }

    /// <summary>Trims the disk cache off the UI thread (<see cref="AvatarDiskCache.Trim"/>), one trim at a time. UI
    /// thread.</summary>
    private void Trim()
    {
        if (_trimming)
            return;
        _trimming = true;
        _sinceTrim = 0;
        AvatarDiskCache disk = _disk;
        _ = Task.Run(() =>
        {
            try
            {
                disk.Trim(DiskCap, DiskTarget, DateTimeOffset.UtcNow);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("AvatarStore.Trim", error);
            }

            _dispatcher.TryEnqueue(() => _trimming = false);
        });
    }

    private void Flush()
    {
        _flushQueued = false;
        if (_arrived.Count == 0)
            return;
        HashSet<string> arrived = _arrived;
        _arrived = new HashSet<string>(StringComparer.Ordinal);
        Changed?.Invoke(arrived);
    }
}
