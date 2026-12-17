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
