using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Histq.App.Support;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace Histq.App.Graph;

/// <summary>
/// The commit nodes' avatars (the drawing part of AvatarStore in App/Graph/AvatarStore.swift at 6fa6d40; the colored
/// mode and real avatars ported from it at 76522de): the avatarMode preference's "generated" (a 5x5 mirrored pattern in
/// a lane color on a dark disc, from the SHA-256 of the author's identity, the default), "initials" (the author's
/// initials, light on a neutral disc), "colored" (the initials on one of 12 muted fills, picked by the identity's
/// SHA-256: the same author, the same color) or "real" (the author's picture from <see cref="AvatarStore"/>, given one,
/// the generated avatar standing in until it is loaded and when it cannot be; a GitHub bot's picture shows in every
/// mode). An AI coding agent's address (<see cref="CodingAgent"/>, its GitHub bot account included) shows the agent's
/// logo in its color on the dark disc in every mode, before anything else (<see cref="AvatarStore.AgentAvatar"/>; agentAvatar
/// at ee39bcc): never a generated or initials avatar, an emoji or a picture. An author's emoji (authorEmojis, by
/// identity) wins over the mode, but never for an author without an email, a provider's no-reply address, an agent or a
/// GitHub bot.
/// <para>
/// Each avatar is drawn once into a round render target of the node's inner size on the canvas's device, kept by
/// author and by drawing (identity, initials or emoji), so a frame only draws images. The caches start again past a few
/// thousand entries, and on a new size or device (<see cref="Reset"/>). An author drawn before its picture arrived
/// keeps its local avatar until <see cref="Forget"/> drops it (on <see cref="AvatarStore.Changed"/>). UI thread only.
/// </para>
/// </summary>
internal sealed class AvatarRenderer : IDisposable
{
    /// <summary>The cached drawings kept at most.</summary>
    private const int MaxDrawn = 2048;

    /// <summary>An emoji's glyph box, as a part of the disc's diameter.</summary>
    private const float EmojiFill = 0.9f;

    // The generated avatar's background, darker than the card (#1C1C1E); lane 0's blue gives way to the app's accent.
    private static readonly Color Background = ColorHelper.FromArgb(0xFF, 0x1C, 0x1C, 0x1E);
    private static readonly Color Accent = ColorHelper.FromArgb(0xFF, 0x2F, 0x86, 0xFB);

    // The initials avatar's disc (#48484A) and letters (white 0.92).
    private static readonly Color InitialsFill = ColorHelper.FromArgb(0xFF, 0x48, 0x48, 0x4A);
    private static readonly Color InitialsText = ColorHelper.FromArgb(0xEB, 0xFF, 0xFF, 0xFF);

    /// <summary>The colored mode's fills (AvatarStore.authorFills at 76522de): 12 muted mid-tones, far apart in hue,
    /// soft beside the bright lane rings, the light initials readable on each.</summary>
    private static readonly Color[] AuthorFills =
    [
        .. new uint[]
        {
            0x5B7DB8, 0x4E9A97, 0x5E9A68, 0x8C8F4E, 0xB08A4A, 0xB9714F,
            0xB5616E, 0xA8619A, 0x8467B0, 0x6670B5, 0x6E8597, 0x8F7360,
        }.Select(rgb => ColorHelper.FromArgb(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)),
    ];

    private readonly AvatarMode _mode;
    private readonly IReadOnlyDictionary<string, string> _emojis;
    private readonly AvatarStore? _store;
    private readonly Dictionary<(string Email, string Name), CanvasRenderTarget> _byAuthor = [];
    private readonly Dictionary<string, CanvasRenderTarget> _drawn = new(StringComparer.Ordinal);

    /// <summary>The authors in <see cref="_byAuthor"/> by identity (Windows, M11 task 13.3): <see cref="Forget"/> looks up
    /// only the identities that arrived, not every author drawn.</summary>
    private readonly Dictionary<string, List<(string Email, string Name)>> _authorsByIdentity = new(StringComparer.Ordinal);
    private float _size;

    /// <param name="mode">The avatarMode preference (<see cref="AvatarModes.Parse"/>: anything unknown is
    /// generated).</param>
    /// <param name="emojis">The authorEmojis preference: an emoji by identity (the lowercased email).</param>
    /// <param name="store">Where real avatars come from; null: none are drawn (bots included).</param>
    public AvatarRenderer(string mode, IReadOnlyDictionary<string, string> emojis, AvatarStore? store = null)
    {
        _mode = AvatarModes.Parse(mode);
        _emojis = emojis;
        _store = store;
    }

    /// <summary>
    /// The avatar of the author (<paramref name="email"/>, <paramref name="name"/>, raw) as a round image
    /// <paramref name="diameter"/> epx wide, drawn on <paramref name="ds"/>'s device on first use.
    /// </summary>
    public ICanvasImage Avatar(CanvasDrawingSession ds, string email, string name, float diameter)
    {
        if (diameter != _size)
        {
            Reset();
            _size = diameter;
        }

        if (_byAuthor.TryGetValue((email, name), out CanvasRenderTarget? cached))
            return cached;
        if (_drawn.Count >= MaxDrawn || _byAuthor.Count >= 4 * MaxDrawn)
            Reset();

        string identity = Identity(email, name);
        CodingAgent? agent = AvatarStore.AgentOf(email, name);
        // Never set for an agent (AllowsEmoji).
        string? emoji = EmojiOf(email, name);
        // Real avatars are fetched, and agents' logos drawn, at the node's size in device pixels.
        int pixels = ds.ConvertDipsToPixels(diameter, CanvasDpiRounding.Ceiling);
        DecodedImage? picture = agent is { } logo ? AvatarStore.AgentAvatar(logo, pixels)
            : emoji is null ? _store?.Author(email, name, pixels, _mode)
            : null;
        string key = agent is { } shown ? "a|" + shown.RawValue
            : emoji is not null ? "e|" + emoji
            : picture is not null ? "r|" + identity
            : _mode == AvatarMode.Initials ? "i||" + Initials(name)
            : _mode == AvatarMode.Colored ? $"i|{AuthorColor(identity)}|{Initials(name)}"
            : "g|" + identity;
        if (!_drawn.TryGetValue(key, out CanvasRenderTarget? target))
        {
            target = new CanvasRenderTarget(ds, diameter, diameter);
            using CanvasBitmap? bitmap = picture is null
                ? null
                : CanvasBitmap.CreateFromBytes(ds, picture.Pixels, picture.Width, picture.Height,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
            using (CanvasDrawingSession drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                using var disc = CanvasGeometry.CreateCircle(drawing, diameter / 2, diameter / 2, diameter / 2);
                using (drawing.CreateLayer(1f, disc))
                {
                    if (emoji is not null)
                        DrawEmoji(drawing, emoji, diameter);
                    else if (bitmap is not null)
                        DrawPicture(drawing, bitmap, diameter);
                    else if (agent is not null)
                        drawing.FillRectangle(0, 0, diameter, diameter, Background); // The logo could not be drawn.
                    else if (_mode == AvatarMode.Initials)
                        DrawInitials(drawing, Initials(name), InitialsFill, diameter);
                    else if (_mode == AvatarMode.Colored)
                        DrawInitials(drawing, Initials(name), AuthorFills[AuthorColor(identity)], diameter);
                    else
                        DrawGenerated(drawing, identity, diameter);
                }
            }

            _drawn[key] = target;
#if HISTQ_QA
            if (agent is { } drawn)
                QaAgentLogos.Add((bitmap is not null ? "agent:" : "agent-missing:") + drawn.RawValue);
            else if (bitmap is not null)
                QaPictures++;
            else if (emoji is null && _mode == AvatarMode.Colored)
                QaColored++;
#endif
        }

        if (_byAuthor.TryAdd((email, name), target))
        {
            if (!_authorsByIdentity.TryGetValue(identity, out List<(string Email, string Name)>? authors))
                _authorsByIdentity[identity] = authors = [];
            authors.Add((email, name));
        }
        else
        {
            _byAuthor[(email, name)] = target;
        }

        return target;
    }

    /// <summary>The emoji the author's avatar shows (sanitized, one text element); null when none is set or the author
    /// cannot have one (<see cref="AllowsEmoji"/>).</summary>
    public string? EmojiOf(string email, string name) => EmojiOf(_emojis, email, name);

    /// <summary>The emoji <paramref name="emojis"/> (authorEmojis) gives the author's avatar, as
    /// <see cref="EmojiOf(string, string)"/> reads it: the detail panels' avatars use the same rule.</summary>
    internal static string? EmojiOf(IReadOnlyDictionary<string, string> emojis, string email, string name)
    {
        string identity = Identity(email, name);
        return AllowsEmoji(identity) && emojis.TryGetValue(identity, out string? stored)
            && DisplayText.Sanitize(stored, 1) is { Length: > 0 } shown
            ? shown
            : null;
    }

    /// <summary>Forgets what was drawn for the authors whose identity is in <paramref name="identities"/> (their picture
    /// arrived: <see cref="AvatarStore.Changed"/>), so their next draw asks the store again. The drawings stay. True when
    /// one was drawn here (the caller redraws). Windows: through the identities' own authors
    /// (<see cref="_authorsByIdentity"/>), so its cost follows the pictures that arrived, not the authors drawn.</summary>
    public bool Forget(IReadOnlySet<string> identities)
    {
        if (identities.Count == 0 || _byAuthor.Count == 0)
            return false;
        bool forgot = false;
        foreach (string identity in identities)
        {
            if (!_authorsByIdentity.Remove(identity, out List<(string Email, string Name)>? authors))
                continue;
            foreach ((string Email, string Name) author in authors)
                forgot |= _byAuthor.Remove(author);
        }

        return forgot;
    }

#if HISTQ_QA
    /// <summary>The mode this renderer draws (the avatar probe).</summary>
    internal AvatarMode QaMode => _mode;

    /// <summary>Loaded pictures drawn into an avatar so far (the avatar probe).</summary>
    internal int QaPictures { get; private set; }

    /// <summary>Colored initials avatars drawn so far (the avatar probe).</summary>
    internal int QaColored { get; private set; }

    /// <summary>The agents whose avatar was drawn so far: <c>agent:&lt;raw value&gt;</c> with its logo,
    /// <c>agent-missing:&lt;raw value&gt;</c> when the logo could not be drawn (the plain disc; the avatar probe).</summary>
    internal HashSet<string> QaAgentLogos { get; } = new(StringComparer.Ordinal);

#endif
    /// <summary>Drops every drawing (a new device or node size); they are drawn again on use.</summary>
    public void Reset()
    {
        foreach (CanvasRenderTarget target in _drawn.Values)
            target.Dispose();
        _drawn.Clear();
        _byAuthor.Clear();
        _authorsByIdentity.Clear();
    }

    public void Dispose() => Reset();

    /// <summary>The trimmed, lowercased email (the name when there is none): what the pattern and the emojis key on
    /// (<see cref="AvatarSources.Identity"/>).</summary>
    internal static string Identity(string email, string name) => AvatarSources.Identity(email, name);

    /// <summary>Up to two letters: the first of the name's first and last words (<c>Ada Lovelace</c> gives
    /// <c>AL</c>).</summary>
    internal static string Initials(string name)
    {
        string[] words = name.Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return "";
        string first = FirstElement(words[0]);
        return (words.Length > 1 ? first + FirstElement(words[^1]) : first).ToUpperInvariant();
    }

    /// <summary>Whether the author can have an emoji: not without an email, nor a provider's no-reply address, an AI
    /// coding agent, a GitHub bot or an owner identity (allowsEmoji at ee39bcc).</summary>
    internal static bool AllowsEmoji(string identity) =>
        !identity.StartsWith("name:", StringComparison.Ordinal) && !identity.StartsWith("owner:", StringComparison.Ordinal)
        && !AvatarSources.IsGitHubBot(identity) && !AvatarSources.IsProviderAddress(identity)
        && CodingAgent.Of(identity) is null;

    /// <summary>The first text element of <paramref name="word"/> (never half a surrogate pair), safe to show.</summary>
    private static string FirstElement(string word) =>
        DisplayText.Sanitize(System.Globalization.StringInfo.GetNextTextElement(word), 1);

    /// <summary>The 5x5 pattern: byte 0 of the hash picks the lane color, bits 0 to 14 of bytes 1 and 2 the cells of
    /// the 3 left columns; the right 2 mirror them.</summary>
    private static void DrawGenerated(CanvasDrawingSession ds, string identity, float size)
    {
        (Color color, uint bits) = Pattern(identity);
        ds.FillRectangle(0, 0, size, size, Background);
        float inset = size * GeneratedInset;
        float cell = (size - 2 * inset) / 5;
        for (int column = 0; column < 3; column++)
        {
            for (int row = 0; row < 5; row++)
            {
                if ((bits & (1u << (column * 5 + row))) == 0)
                    continue;
                ds.FillRectangle(inset + column * cell, inset + row * cell, cell, cell, color);
                if (column != 2)
                    ds.FillRectangle(inset + (4 - column) * cell, inset + row * cell, cell, cell, color);
            }
        }
    }

    /// <summary>The generated pattern's margin, as a part of the disc's diameter.</summary>
    internal const float GeneratedInset = 0.18f;

    /// <summary>The generated avatar's background disc.</summary>
    internal static Color DiscColor => Background;

    /// <summary>The initials avatar's neutral disc and its letters' color.</summary>
    internal static Color InitialsDiscColor => InitialsFill;

    internal static Color InitialsTextColor => InitialsText;

    /// <summary>The emoji's glyph box, as a part of the disc's diameter.</summary>
    internal static float EmojiPart => EmojiFill;

    /// <summary>The colored mode's fill of <paramref name="identity"/>.</summary>
    internal static Color AuthorFill(string identity) => AuthorFills[AuthorColor(identity)];

    /// <summary>The generated avatar of <paramref name="identity"/>: its color (byte 0 of the hash picks the lane
    /// color) and its cells (bits 0 to 14 of bytes 1 and 2, the 3 left columns, 5 rows each; the right 2 mirror
    /// them).</summary>
    internal static (Color Color, uint Bits) Pattern(string identity)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        int lane = hash[0] % 8;
        return (lane == 0 ? Accent : GraphPalette.Lane(lane, gradient: false), hash[1] | (uint)hash[2] << 8);
    }

    /// <summary>The author's index in <see cref="AuthorFills"/>, from the identity's SHA-256 (AvatarStore.authorColor at
    /// 76522de).</summary>
    internal static int AuthorColor(string identity) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(identity))[0] % AuthorFills.Length;

    /// <summary>A loaded picture over the dark disc (a transparent one stays opaque), its centered square scaled to the
    /// disc.</summary>
    private static void DrawPicture(CanvasDrawingSession ds, CanvasBitmap bitmap, float size)
    {
        ds.FillRectangle(0, 0, size, size, Background);
        Windows.Foundation.Rect bounds = bitmap.Bounds;
        double side = Math.Min(bounds.Width, bounds.Height);
        var source = new Windows.Foundation.Rect(
            bounds.X + (bounds.Width - side) / 2, bounds.Y + (bounds.Height - side) / 2, side, side);
        ds.DrawImage(bitmap, new Windows.Foundation.Rect(0, 0, size, size), source, 1, CanvasImageInterpolation.HighQualityCubic);
    }

    /// <summary>The initials, light on <paramref name="fill"/> (the neutral disc, or the author's color).</summary>
    private static void DrawInitials(CanvasDrawingSession ds, string initials, Color fill, float size)
    {
        ds.FillRectangle(0, 0, size, size, fill);
        if (initials.Length == 0)
            return;
        using var format = new CanvasTextFormat
        {
            FontFamily = "Segoe UI Variable Text",
            FontSize = MathF.Round(size * 0.46f),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };
        ds.DrawText(initials, new Windows.Foundation.Rect(0, 0, size, size), InitialsText, format);
    }

    /// <summary>The emoji in color on the dark disc, scaled and centered by its glyph's own box.</summary>
    private static void DrawEmoji(CanvasDrawingSession ds, string emoji, float size)
    {
        ds.FillRectangle(0, 0, size, size, Background);
        using var format = new CanvasTextFormat
        {
            FontFamily = "Segoe UI Emoji",
            FontSize = size,
            WordWrapping = CanvasWordWrapping.NoWrap,
            Options = CanvasDrawTextOptions.EnableColorFont,
        };
        // The layout draws with its own options (not the format's): color glyphs need EnableColorFont on it.
        using var layout = new CanvasTextLayout(ds, emoji, format, 10 * size, 10 * size)
        {
            Options = CanvasDrawTextOptions.EnableColorFont,
        };
        Windows.Foundation.Rect glyph = layout.DrawBounds;
        if (glyph.Width <= 0 || glyph.Height <= 0)
            return;
        float scale = size * EmojiFill / (float)Math.Max(glyph.Width, glyph.Height);
        Matrix3x2 saved = ds.Transform;
        ds.Transform = Matrix3x2.CreateTranslation(
                (float)-(glyph.X + glyph.Width / 2), (float)-(glyph.Y + glyph.Height / 2))
            * Matrix3x2.CreateScale(scale)
            * Matrix3x2.CreateTranslation(size / 2, size / 2)
            * saved;
        ds.DrawTextLayout(layout, 0, 0, Colors.White);
        ds.Transform = saved;
    }
}
