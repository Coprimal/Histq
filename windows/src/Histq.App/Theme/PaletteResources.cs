using System.Globalization;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Histq.App.Theme;

/// <summary>
/// Theme/Palette.xaml values for code that cannot use <c>{StaticResource}</c> (Win2D draws, AppWindow caption colors,
/// brushes made in code). Reads <c>Application.Current.Resources</c>: call it on the UI thread, after the App's
/// InitializeComponent, never from a static field initializer.
/// </summary>
internal static class PaletteResources
{
    public static Color Color(string key) => (Color)Application.Current.Resources[key];

    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];

    public static double Double(string key) => (double)Application.Current.Resources[key];

    /// <summary>The running operation's title and spinner in the footer (Palette.runningStatusText, GlassStyle.swift 111
    /// at 888c259): the links' lifted blue (LinkTextColor), so it stands out from the footer's grey text. Made on first
    /// use (UI thread).</summary>
    public static Brush RunningStatusText => s_runningStatusText ??= new SolidColorBrush(Color("LinkTextColor"));

    private static Brush? s_runningStatusText;

    /// <summary>A motion resource (an x:String time span such as "00:00:00.250").</summary>
    public static TimeSpan TimeSpan(string key) =>
        System.TimeSpan.Parse((string)Application.Current.Resources[key], CultureInfo.InvariantCulture);

    private static int s_followingCardBorders;

    /// <summary>
    /// Follows PrefKey.CardBorders from now on (ported from MainView.swift 83 at d4ecc67, which clears the cards' 1 pt
    /// edge, GlassStyle.swift cardBorder): off, the one SheetCardBorderBrush every card's outline shares turns clear in
    /// every window at once; on (the default) it is SheetCardBorderColor again, and a brush never turned off is never
    /// touched. Read now, then on the write worker at each change, applied on the UI thread. Only the first call counts.
    /// UI thread.
    /// </summary>
    public static void FollowCardBorders(Preferences preferences)
    {
        if (Interlocked.Exchange(ref s_followingCardBorders, 1) != 0)
            return;
        if (!preferences.Get<bool>(PrefKey.CardBorders))
            SetCardBorders(false);
        DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
        WindowManager.PreferenceChanged += key =>
        {
            if (key != PrefKey.CardBorders)
                return;
            bool shown = preferences.Get<bool>(PrefKey.CardBorders);
            queue.TryEnqueue(() => SetCardBorders(shown));
        };
    }

    /// <summary>The cards' outline brush clear (<paramref name="shown"/> false) or its palette color. UI thread.</summary>
    private static void SetCardBorders(bool shown)
    {
        var brush = (SolidColorBrush)Brush("SheetCardBorderBrush");
        Color color = shown ? Color("SheetCardBorderColor") : Microsoft.UI.Colors.Transparent;
        if (brush.Color != color)
            brush.Color = color;
    }
}

/// <summary>
/// The conflict editor's colours (GlassStyle.swift Palette.conflict* at d4ecc67, 231-242), from Theme/Palette.xaml: A
/// (ours, stage 2) blue, B (theirs, stage 3) gold; each side's edge bar, a conflict line's band and a ticked line's band
/// in panes A and B and in Output; a tick box's check mark; Output's unresolved conflict and edited region. Read once
/// from the palette on first use (the UI thread, a draw or a card made), so no draw call looks a resource up.
/// </summary>
internal sealed class ConflictPalette
{
    private static ConflictPalette? s_current;

    private readonly Color _a = PaletteResources.Color("ConflictAColor");
    private readonly Color _b = PaletteResources.Color("ConflictBColor");
    private readonly Color _check = PaletteResources.Color("ConflictCheckColor");
    private readonly Color _unresolved = PaletteResources.Color("ConflictUnresolvedColor");
    private readonly Color _unresolvedFill = PaletteResources.Color("ConflictUnresolvedFillColor");
    private readonly Color _edited = PaletteResources.Color("ConflictEditedColor");
    private readonly Color _editedFill = PaletteResources.Color("ConflictEditedFillColor");
    private readonly Color _aFill;
    private readonly Color _aTickedFill;
    private readonly Color _bFill;
    private readonly Color _bTickedFill;

    private ConflictPalette()
    {
        _aFill = WithAlpha(_a, 0.16);
        _aTickedFill = WithAlpha(_a, 0.34);
        _bFill = WithAlpha(_b, 0.14);
        _bTickedFill = WithAlpha(_b, 0.32);
    }

    /// <summary>#5E9CF0.</summary>
    public static Color A => Current._a;

    /// <summary>A at 0.16.</summary>
    public static Color AFill => Current._aFill;

    /// <summary>#F2B630.</summary>
    public static Color B => Current._b;

    /// <summary>B at 0.14.</summary>
    public static Color BFill => Current._bFill;

    /// <summary>A tick box's check mark, on the side colour.</summary>
    public static Color Check => Current._check;

    /// <summary>An unresolved conflict in Output (#E260B0) and its band (at 0.22).</summary>
    public static Color Unresolved => Current._unresolved;

    public static Color UnresolvedFill => Current._unresolvedFill;

    /// <summary>An edited region in Output: its edge (white 0.5) and its band (white 0.07).</summary>
    public static Color Edited => Current._edited;

    public static Color EditedFill => Current._editedFill;

    private static ConflictPalette Current => s_current ??= new ConflictPalette();

    public static Color Edge(ThreeWayMerge.Side side) => side == ThreeWayMerge.Side.A ? A : B;

    /// <summary>A conflict line's band on <paramref name="side"/>, stronger once <paramref name="ticked"/>.</summary>
    public static Color Fill(ThreeWayMerge.Side side, bool ticked) => side == ThreeWayMerge.Side.A
        ? ticked ? Current._aTickedFill : Current._aFill
        : ticked ? Current._bTickedFill : Current._bFill;

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);
}
