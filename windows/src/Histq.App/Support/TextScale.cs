// Ported from App/Support/TextSize.swift at d4ecc67: the app-wide text size (PrefKey.TextSize: "small", "regular" or
// "large"; anything else reads as regular) of the graph rows, the sidebar and PR list rows, the file lists and the
// detail panels. Body text is 12 / 13 / 15 at Small / Regular / Large and every other size scales with it (Scaled:
// rounded to the half point, so 11 gives 10 / 11 / 12.5); a line of body text is 15 / 16 / 18 for row heights (the
// Mac's numbers, so a row is the Mac's height at every size). Regular gives the sizes the app had before the setting
// existed. The preference is read once on the UI thread, then followed through WindowManager.PreferenceChanged (read on
// the write worker, applied on the UI thread, where Changed is raised).
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Support;

/// <summary>The Mac's TextSize cases.</summary>
internal enum TextSize
{
    Small,
    Regular,
    Large,
}

internal static class TextScale
{
    /// <summary>The Regular body size, which <see cref="Scaled(double)"/> scales from.</summary>
    private const double RegularBody = 13;

    /// <summary>The Regular size of a text <see cref="Apply"/> scaled (NaN: not seen yet), kept on the element itself
    /// (not on its managed wrapper, which can be made again), so a second change scales from it again.</summary>
    private static DependencyProperty? s_regularProperty;

    private static int s_started;

    /// <summary>A text was scaled once: from then on <see cref="Apply"/> also walks at Regular (to put it
    /// back).</summary>
    private static bool s_scaledOnce;

    /// <summary>The size now. UI thread.</summary>
    internal static TextSize Size { get; private set; } = TextSize.Regular;

    /// <summary>The size changed (<see cref="Size"/> is the new one). UI thread; a subscriber unsubscribes when it
    /// goes.</summary>
    internal static event Action? Changed;

    /// <summary>Body text in points: 12 / 13 / 15.</summary>
    internal static double BodySize => Body(Size);

    /// <summary>One line of body text in points, for row heights: 15 / 16 / 18.</summary>
    internal static double LineHeight => Size switch
    {
        TextSize.Small => 15,
        TextSize.Large => 18,
        _ => 16,
    };

    /// <summary>Reads the preference and follows it from now on; only the first call counts. UI thread.</summary>
    internal static void Start(Preferences preferences)
    {
        if (Interlocked.Exchange(ref s_started, 1) != 0)
            return;
        Size = Parse(preferences.Get<string>(PrefKey.TextSize));
        DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
        WindowManager.PreferenceChanged += key =>
        {
            if (key != PrefKey.TextSize)
                return;
            // Read here, on the write worker; applied on the UI thread.
            TextSize size = Parse(preferences.Get<string>(PrefKey.TextSize));
            queue.TryEnqueue(() =>
            {
                if (size == Size)
                    return;
                Size = size;
                Changed?.Invoke();
            });
        };
    }

    /// <summary>The stored value's size; anything unknown (or null) reads as Regular (TextSize.current).</summary>
    internal static TextSize Parse(string? value) => value switch
    {
        "small" => TextSize.Small,
        "large" => TextSize.Large,
        _ => TextSize.Regular,
    };

    /// <summary>A size the app uses at Regular (<paramref name="points"/>), at the current size.</summary>
    internal static double Scaled(double points) => Scaled(points, BodySize);

    /// <summary><paramref name="points"/> scaled with a body of <paramref name="bodySize"/> and rounded to the half
    /// point (TextSize.scaled); the same at Regular's 13.</summary>
    internal static double Scaled(double points, double bodySize) =>
        bodySize == RegularBody
            ? points
            : Math.Round(points * bodySize / RegularBody * 2, MidpointRounding.AwayFromZero) / 2;

    /// <summary>A row at least <paramref name="least"/> tall, or one line of body text and 5 above and below it
    /// (FileListView.rowHeight, SidebarMetrics.rowHeight, GraphMetrics' rowHeight).</summary>
    internal static double RowHeight(double least) => Math.Max(least, LineHeight + 10);

    /// <summary>
    /// The texts and icons under <paramref name="element"/> at the current size: each one's Regular size (its size when
    /// first seen here) scaled. A row made at Regular sizes takes the current size; a second call scales from the same
    /// Regular sizes. Nothing walks while every text is still at Regular. UI thread.
    /// </summary>
    internal static void Apply(DependencyObject element)
    {
        if (Size == TextSize.Regular && !s_scaledOnce)
            return;
        s_scaledOnce = true;
        Walk(element, BodySize);
    }

    private static void Walk(DependencyObject node, double body)
    {
        switch (node)
        {
            case TextBlock text:
                text.FontSize = Scaled(Regular(text, text.FontSize), body);
                return;
            case FontIcon icon:
                // Its own text inside follows its size.
                icon.FontSize = Scaled(Regular(icon, icon.FontSize), body);
                return;
            case TextBox:
                return;
        }

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int index = 0; index < count; index++)
            Walk(VisualTreeHelper.GetChild(node, index), body);
    }

    /// <summary>The Regular size of <paramref name="element"/>: <paramref name="current"/> the first time it is
    /// seen.</summary>
    private static double Regular(DependencyObject element, double current)
    {
        DependencyProperty property = s_regularProperty ??= DependencyProperty.RegisterAttached(
            "RegularFontSize", typeof(double), typeof(TextScale), new PropertyMetadata(double.NaN));
        if (element.GetValue(property) is double regular && !double.IsNaN(regular))
            return regular;
        element.SetValue(property, current);
        return current;
    }

    private static double Body(TextSize size) => size switch
    {
        TextSize.Small => 12,
        TextSize.Large => 15,
        _ => RegularBody,
    };
}
