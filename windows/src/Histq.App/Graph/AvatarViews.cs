// The avatars of the XAML views: the commit detail's author and committer, the multi-selection's rows (AvatarImage in
// App/Detail/CommitDetailPanel.swift at 76522de) and the pull request pages' accounts (HostAvatars and
// GitHubUserAvatar in App/GitHub/PRDetailView.swift at 76522de). Each shows its local avatar at once and its real one
// from AvatarStore once loaded; nothing waits.
//
// Windows:
// - The local avatar is drawn in XAML here, as AvatarRenderer draws the graph's (the same colors, initials, emoji and
//   generated pattern, the pattern made as a bitmap on the CPU), since a XAML view has no canvas of its own.
// - A view follows AvatarStore.Changed only while it is loaded and its picture has not come (no leak from the app-wide
//   event), and asks for the picture at its own scale once loaded.
// - The pull request pages' local avatar stays the login's initials on the neutral disc (Windows' look since phase 8,
//   the Mac draws the mode's), with the account's picture over it as HostAvatars says.
// - An AI coding agent's avatar is its logo on the dark disc in every mode (agentAvatar in AvatarStore.swift at
//   ee39bcc), the same bitmap the graph draws (AvatarStore.AgentAvatar), made again at the view's scale once loaded.
// - A disc follows its window's display scale while loaded (XamlRoot.Changed, M11 task 13.3): moved to a monitor with
//   another scale, its generated pattern and agent logo are made again at the new scale and its picture asked again at
//   the new size (the old one stays until the new one is in).
// - On GitLab and Bitbucket Cloud (HostAvatarSource.Hosted), an account the API gave without a picture URL, or known
//   only by its login, gets the URL the same host gave for that login elsewhere (AvatarStore.HostedUrl, M11 task 13.3);
//   the Mac draws its local avatar.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Histq.App.Graph;

/// <summary>The bitmaps of the XAML avatars: a loaded picture (<see cref="DecodedImage"/>, made once per picture) and a
/// generated pattern. UI thread.</summary>
internal static class AvatarImages
{
    /// <summary>The generated bitmaps kept at most; past it they start over.</summary>
    private const int GeneratedLimit = 512;

    private static readonly ConditionalWeakTable<DecodedImage, ImageSource> s_pictures = new();
    private static readonly Dictionary<string, ImageSource> s_generated = new(StringComparer.Ordinal);

    /// <summary><paramref name="image"/> (premultiplied BGRA) as an image source; null when it cannot be made.</summary>
    internal static ImageSource? Source(DecodedImage image)
    {
        if (s_pictures.TryGetValue(image, out ImageSource? made))
            return made;
        if (Bitmap(image.Pixels, image.Width, image.Height) is not { } bitmap)
            return null;
        s_pictures.AddOrUpdate(image, bitmap);
        return bitmap;
    }

    /// <summary>The avatar of <paramref name="agent"/> (its logo on the dark disc, <see cref="AvatarStore.AgentAvatar"/>),
    /// <paramref name="pixels"/> a side; null when it cannot be made.</summary>
    internal static ImageSource? Agent(CodingAgent agent, int pixels) =>
        AvatarStore.AgentAvatar(agent, Math.Clamp(pixels, 5, 512)) is { } image ? Source(image) : null;

    /// <summary>The generated avatar of <paramref name="identity"/> (<see cref="AvatarRenderer.Pattern"/>) on its dark
    /// disc, <paramref name="pixels"/> a side; null when it cannot be made.</summary>
    internal static ImageSource? Generated(string identity, int pixels)
    {
        pixels = Math.Clamp(pixels, 5, 512);
        string key = identity + "|" + pixels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (s_generated.TryGetValue(key, out ImageSource? made))
            return made;
        (Color color, uint bits) = AvatarRenderer.Pattern(identity);
        Color disc = AvatarRenderer.DiscColor;
        double inset = pixels * AvatarRenderer.GeneratedInset;
        double cell = (pixels - 2 * inset) / 5;
        byte[] data = new byte[pixels * pixels * 4];
        for (int y = 0; y < pixels; y++)
        {
            int row = (int)Math.Floor((y + 0.5 - inset) / cell);
            for (int x = 0; x < pixels; x++)
            {
                int column = (int)Math.Floor((x + 0.5 - inset) / cell);
                // The right 2 columns mirror the left 2.
                int source = column > 2 ? 4 - column : column;
                bool on = row is >= 0 and < 5 && column is >= 0 and < 5 && (bits & (1u << (source * 5 + row))) != 0;
                Color shown = on ? color : disc;
                int at = (y * pixels + x) * 4;
                data[at] = shown.B;
                data[at + 1] = shown.G;
                data[at + 2] = shown.R;
                data[at + 3] = 0xFF;
            }
        }

        if (Bitmap(data, pixels, pixels) is not { } bitmap)
            return null;
        if (s_generated.Count >= GeneratedLimit)
            s_generated.Clear();
        s_generated[key] = bitmap;
        return bitmap;
    }

    private static WriteableBitmap? Bitmap(byte[] pixels, int width, int height)
    {
        try
        {
            var bitmap = new WriteableBitmap(width, height);
            using (Stream stream = bitmap.PixelBuffer.AsStream())
                stream.Write(pixels, 0, Math.Min(pixels.Length, width * height * 4));
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Avatar bitmap (not made)", error);
            return null;
        }
    }
}

/// <summary>What an <see cref="AvatarDisc"/> shows now.</summary>
internal enum AvatarLook
{
    None,
    Picture,
    Emoji,
    Generated,
    Initials,
    Colored,

    /// <summary>An AI coding agent's logo (<see cref="AvatarDisc.Agent"/> names it).</summary>
    Agent,
}

/// <summary>
/// A round avatar <c>size</c> wide: the local avatar at once (an author's emoji, generated pattern, initials or colored
/// initials as the avatarMode says; an account's initials), then the real picture once <see cref="AvatarStore"/> has it
/// (AvatarImage, GitHubUserAvatar). Read as nothing by UI Automation (the text beside it names the person). UI thread.
/// </summary>
internal sealed partial class AvatarDisc : Grid
{
    private readonly double _size;
    private readonly TextBlock _text;

    /// <summary>The picture at a size in pixels (null while it loads); null: this avatar loads none.</summary>
    private Func<int, DecodedImage?>? _picture;

    /// <summary>Whether <see cref="AvatarStore.Changed"/>'s identities hold this avatar's.</summary>
    private Func<IReadOnlySet<string>, bool>? _matches;

    /// <summary>Where this avatar's picture comes from (kept once it shows, to ask again at another scale); null: none
    /// is loaded.</summary>
    private Func<int, DecodedImage?>? _source;
    private Func<IReadOnlySet<string>, bool>? _sourceMatches;

    /// <summary>The window whose scale it follows while loaded, and the scale it was made at.</summary>
    private XamlRoot? _root;
    private double _scale;

    private bool _following;

    /// <summary>The identity whose generated pattern shows (made again at the view's scale once loaded).</summary>
    private string? _generated;

    /// <summary>The agent whose logo shows (made again at the view's scale once loaded).</summary>
    private CodingAgent? _agent;

    /// <summary>Whether the agent's logo was drawn (else the plain disc stands in).</summary>
    private bool _agentLogo;

    /// <param name="size">The disc's diameter in epx.</param>
    internal AvatarDisc(double size)
    {
        _size = size;
        Width = size;
        Height = size;
        CornerRadius = new CornerRadius(size / 2);
        _text = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        Children.Add(_text);
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) =>
        {
            FollowRoot();
            if (Look == AvatarLook.Generated && _generated is { } identity)
                ShowGenerated(identity);
            else if (Look == AvatarLook.Agent && _agent is { } agent)
                ShowAgent(agent);
            Ask();
        };
        Unloaded += (_, _) =>
        {
            // A move to another parent can load the element again before this: it stays followed then.
            if (!IsLoaded)
            {
                Unfollow();
                UnfollowRoot();
            }
        };
    }

    /// <summary>What it shows now.</summary>
    internal AvatarLook Look { get; private set; }

    /// <summary>The agent whose logo shows (<see cref="AvatarLook.Agent"/>); null otherwise.</summary>
    internal CodingAgent? Agent => Look == AvatarLook.Agent ? _agent : null;

    /// <summary>Whether <see cref="Agent"/>'s logo shows, not the plain disc standing in when it could not be drawn.</summary>
    internal bool ShowsAgentLogo => Look == AvatarLook.Agent && _agentLogo;

    /// <summary>
    /// The author's avatar (AvatarImage): an AI coding agent's logo in every mode (nothing loaded); else their emoji when
    /// <paramref name="emojis"/> sets one, else the <paramref name="mode"/>'s local avatar (generated in real mode), and in
    /// real mode (a GitHub bot's in every mode) the picture once loaded (<see cref="AvatarStore.Author"/>).
    /// </summary>
    internal void ShowAuthor(string email, string name, AvatarMode mode, IReadOnlyDictionary<string, string> emojis)
    {
        if (AvatarStore.AgentOf(email, name) is { } agent)
        {
            ShowAgent(agent);
            Target(null, null);
            return;
        }

        string identity = AvatarSources.Identity(email, name);
        string? emoji = AvatarRenderer.EmojiOf(emojis, email, name);
        if (emoji is not null)
            ShowText(emoji, AvatarRenderer.DiscColor, AvatarLook.Emoji);
        else if (mode == AvatarMode.Initials)
            ShowText(AvatarRenderer.Initials(name), AvatarRenderer.InitialsDiscColor, AvatarLook.Initials);
        else if (mode == AvatarMode.Colored)
            ShowText(AvatarRenderer.Initials(name), AvatarRenderer.AuthorFill(identity), AvatarLook.Colored);
        else
            ShowGenerated(identity);

        bool loads = emoji is null && AvatarSources.IsAuthorLoadable(identity)
            && (mode == AvatarMode.Real || AvatarSources.IsGitHubBot(identity));
        Target(loads ? pixels => AvatarStore.Shared.Author(email, name, pixels, mode) : null,
            changed => AvatarStore.Matches(email, name, changed));
    }

    /// <summary>
    /// A code host account's avatar (GitHubUserAvatar): the login's initials on the neutral disc, then the picture
    /// <paramref name="avatars"/> loads for it (<see cref="HostAvatars"/>: none when drawn). <paramref name="login"/> is
    /// shown sanitized; <paramref name="user"/> (its raw login, id and avatar URL) is what a load uses.
    /// </summary>
    internal void ShowAccount(string login, HostAvatars avatars, HostedUser? user)
    {
        ShowText(AvatarRenderer.Initials(login), AvatarRenderer.InitialsDiscColor, AvatarLook.Initials, 0.4, 7);
        // Only a hosted account may be known by its login alone (its picture URL seen elsewhere on the same host).
        if (avatars.Source == HostAvatarSource.Drawn || (user is null && avatars.Source != HostAvatarSource.Hosted))
        {
            Target(null, null);
            return;
        }

        string account = user?.Login ?? login;
        long? id = user is { Id: > 0 } ? user.Id : null;
        string? url = user?.AvatarURL;
        avatars.Remember(account, id, url);
        Target(pixels => avatars.Image(account, id, url, pixels),
            changed => avatars.Matches(changed, account, id, url));
    }

    private void ShowText(string text, Color fill, AvatarLook look, double part = 0.46, double least = 1)
    {
        Background = new SolidColorBrush(fill);
        _generated = null;
        _agent = null;
        _text.Text = text;
        bool emoji = look == AvatarLook.Emoji;
        _text.FontFamily = new FontFamily(emoji ? "Segoe UI Emoji" : "Segoe UI Variable Text");
        _text.FontSize = Math.Max(least, Math.Round(_size * (emoji ? AvatarRenderer.EmojiPart * 0.75 : part)));
        _text.FontWeight = FontWeights.SemiBold;
        _text.Foreground = new SolidColorBrush(AvatarRenderer.InitialsTextColor);
        Look = look;
    }

    private void ShowGenerated(string identity)
    {
        _text.Text = "";
        _generated = identity;
        _agent = null;
        double scale = XamlRoot?.RasterizationScale ?? 1;
        Background = AvatarImages.Generated(identity, (int)Math.Ceiling(_size * scale)) is { } pattern
            ? new ImageBrush { ImageSource = pattern, Stretch = Stretch.Fill }
            : new SolidColorBrush(AvatarRenderer.DiscColor);
        Look = AvatarLook.Generated;
    }

    /// <summary>The agent's logo on the dark disc, at the view's scale (the plain disc when it cannot be drawn).</summary>
    private void ShowAgent(CodingAgent agent)
    {
        _text.Text = "";
        _generated = null;
        _agent = agent;
        double scale = XamlRoot?.RasterizationScale ?? 1;
        ImageSource? logo = AvatarImages.Agent(agent, (int)Math.Ceiling(_size * scale));
        _agentLogo = logo is not null;
        Background = logo is not null
            ? new ImageBrush { ImageSource = logo, Stretch = Stretch.Fill }
            : new SolidColorBrush(AvatarRenderer.DiscColor);
        Look = AvatarLook.Agent;
    }

    /// <summary>Stops following <see cref="AvatarStore.Changed"/> and loads nothing more: for a view being thrown away
    /// (its Release), which may never get its Unloaded.</summary>
    internal void Release()
    {
        Target(null, null);
        UnfollowRoot();
    }

    /// <summary>Loads the picture with <paramref name="picture"/> (none: null), following the store while it is
    /// loaded.</summary>
    private void Target(Func<int, DecodedImage?>? picture, Func<IReadOnlySet<string>, bool>? matches)
    {
        _picture = picture;
        _matches = matches;
        _source = picture;
        _sourceMatches = matches;
        if (picture is null)
            Unfollow();
        else if (IsLoaded)
            Ask();
    }

    /// <summary>Follows the window's scale while loaded (its XamlRoot, which a move to another window changes).</summary>
    private void FollowRoot()
    {
        XamlRoot? root = XamlRoot;
        if (!ReferenceEquals(root, _root))
        {
            UnfollowRoot();
            _root = root;
            if (root is not null)
                root.Changed += OnRootChanged;
        }

        _scale = root?.RasterizationScale ?? 1;
    }

    private void UnfollowRoot()
    {
        if (_root is { } root)
            root.Changed -= OnRootChanged;
        _root = null;
    }

    /// <summary>The window's scale changed (moved to another monitor, the display's scale changed): what is drawn at a
    /// pixel size is made again at the new one.</summary>
    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double scale = sender.RasterizationScale;
        if (scale == _scale || !IsLoaded)
            return;
        _scale = scale;
        if (Look == AvatarLook.Generated && _generated is { } identity)
        {
            ShowGenerated(identity);
        }
        else if (Look == AvatarLook.Agent && _agent is { } agent)
        {
            ShowAgent(agent);
        }
        else if (Look == AvatarLook.Picture && _source is { } source)
        {
            // The picture at the new size; the old one shows until it is in.
            _picture = source;
            _matches = _sourceMatches;
        }

        Ask();
    }

    /// <summary>The picture now if the store has it (else its load starts and the store is followed); only once
    /// loaded, so it is asked at the view's own scale.</summary>
    private void Ask()
    {
        if (_picture is null || XamlRoot is not { } root)
            return;
        int pixels = (int)Math.Ceiling(_size * root.RasterizationScale);
        if (_picture(pixels) is { } image && AvatarImages.Source(image) is { } source)
        {
            _text.Text = "";
            _generated = null;
            _agent = null;
            Background = new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill };
            Look = AvatarLook.Picture;
            _picture = null;
            Unfollow();
            return;
        }

        if (!_following)
        {
            AvatarStore.Shared.Changed += OnAvatarsChanged;
            _following = true;
        }
    }

    private void Unfollow()
    {
        if (!_following)
            return;
        AvatarStore.Shared.Changed -= OnAvatarsChanged;
        _following = false;
    }

    private void OnAvatarsChanged(IReadOnlySet<string> changed)
    {
        if (_matches?.Invoke(changed) == true)
            Ask();
    }
}

/// <summary>Where a <see cref="HostAvatars"/> account's picture comes from.</summary>
internal enum HostAvatarSource
{
    /// <summary>Drawn from the login, no request: a stub run, Enterprise and Data Center hosts, Azure DevOps, a tab
    /// still connecting.</summary>
    Drawn,

    /// <summary>The account's GitHub avatar whatever the commit avatars' mode: github.com.</summary>
    GitHub,

    /// <summary>The API's avatar URL of the account whatever the commit avatars' mode, from the repository's host
    /// (<see cref="AvatarStore.Hosted"/>): GitLab and Bitbucket Cloud.</summary>
    Hosted,
}

/// <summary>
/// Where the accounts of a repository's pull request and issue pages get their avatars (HostAvatars in
/// App/GitHub/PRDetailView.swift at 76522de). UI thread.
/// </summary>
/// <param name="Host">The repository's host (<see cref="HostAvatarSource.Hosted"/> only).</param>
internal readonly record struct HostAvatars(HostAvatarSource Source, string Host = "")
{
    /// <summary>No request: the login's drawn avatar.</summary>
    internal static HostAvatars Drawn => default;

    /// <summary>The avatars of <paramref name="store"/>'s repository. Drawn in a stub run (any hosting stub flag),
    /// whose repository names a real host but must not reach it.</summary>
    internal static HostAvatars Of(HostingStore store)
    {
#if HISTQ_QA
        if (GitHubStub.IsEnabled)
            return Drawn;
#endif
        // The connection first: Kind reads GitHub while none is connected.
        if (store.Connection is not HostingConnection.Connected { Repository: { } repository })
            return Drawn;
        return store.Kind switch
        {
            HostingKind.GitHub => repository.Host == "github.com" ? new(HostAvatarSource.GitHub) : Drawn,
            // AvatarSources.HostedIdentity takes Bitbucket's links.avatar.href on bitbucket.org, Atlassian's avatar
            // service or Gravatar, as GitLab's.
            HostingKind.GitLab or HostingKind.BitbucketCloud => new(HostAvatarSource.Hosted, repository.Host),
            // Data Center: not loaded from the host until its client maps avatars. Azure DevOps's pictures need the
            // token: never fetched.
            _ => Drawn,
        };
    }

    /// <summary>The account's picture if loaded (null while it loads, and always when drawn). A hosted account without
    /// a picture URL takes the one its host gave for its login elsewhere (<see cref="AvatarStore.HostedUrl"/>).</summary>
    internal DecodedImage? Image(string login, long? id, string? avatarUrl, int pixels) => Source switch
    {
        HostAvatarSource.GitHub => AvatarStore.Shared.GitHub(login, id, pixels),
        HostAvatarSource.Hosted => AvatarStore.Shared.Hosted(HostedUrl(login, id, avatarUrl), Host, pixels),
        _ => null,
    };

    /// <summary>Whether <paramref name="changed"/> (<see cref="AvatarStore.Changed"/>) holds the account's
    /// picture.</summary>
    internal bool Matches(IReadOnlySet<string> changed, string login, long? id, string? avatarUrl) => Source switch
    {
        HostAvatarSource.GitHub => changed.Contains(AvatarSources.GitHubIdentity(login, id)),
        HostAvatarSource.Hosted => AvatarSources.HostedIdentity(HostedUrl(login, id, avatarUrl), Host) is { } identity
            && changed.Contains(identity),
        _ => false,
    };

    /// <summary>Keeps a hosted account's picture URL by its login (<see cref="AvatarStore.RememberHosted"/>); nothing
    /// for another source.</summary>
    internal void Remember(string login, long? id, string? avatarUrl)
    {
        if (Source == HostAvatarSource.Hosted)
            AvatarStore.Shared.RememberHosted(Host, login, id, avatarUrl);
    }

    private string? HostedUrl(string login, long? id, string? avatarUrl) =>
        avatarUrl ?? AvatarStore.Shared.HostedUrl(Host, login, id);
}
