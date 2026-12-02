using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// A XamlRoot (a window) shows one ContentDialog at a time: every dialog of the app takes this gate for its root first,
/// so a dialog up in one window never blocks a dialog in another (#57). Undo and Redo ask <see cref="IsShowing"/> (the
/// Mac's <c>hasModal</c>: an undo would change the state a confirmation or form describes). UI thread (each window's
/// own; the set is locked, as the windows may run on their own threads).
/// </summary>
internal static class DialogGate
{
    private static readonly HashSet<XamlRoot> Showing = new(ReferenceEqualityComparer.Instance);

    /// <summary>A dialog came up in, or left, the window of the root given: raised on that window's UI thread, after
    /// the gate changed. A handler checks the root is its own (Undo/Redo's enabled state, phase 10.2).</summary>
    public static event Action<XamlRoot>? Changed;

    /// <summary>True, and the gate of <paramref name="root"/> is held, when no dialog is up in it; release it with
    /// <see cref="Exit"/> in a <c>finally</c>.</summary>
    public static bool TryEnter(XamlRoot root)
    {
        bool entered;
        lock (Showing)
            entered = Showing.Add(root);
        if (entered)
            Raise(root);
        return entered;
    }

    public static void Exit(XamlRoot root)
    {
        bool removed;
        lock (Showing)
            removed = Showing.Remove(root);
        if (removed)
            Raise(root);
    }

    /// <summary>Tells <see cref="Changed"/>; a handler's failure is logged, never thrown into the dialog's gate (it would
    /// stay held).</summary>
    private static void Raise(XamlRoot root)
    {
        try
        {
            Changed?.Invoke(root);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("DialogGate.Changed", error);
        }
    }

    /// <summary>A dialog of the app is up in <paramref name="root"/>'s window.</summary>
    public static bool IsShowing(XamlRoot root)
    {
        lock (Showing)
            return Showing.Contains(root);
    }
}

/// <summary>
/// A dialog's title or message as words and inline code (a branch, tag, ref, file name or path), built part by part:
/// <c>new DialogText("Delete branch ").Code(name).Text("?")</c>. Every part is sanitized as it is added
/// (<see cref="DisplayText.Sanitize"/>), so callers pass raw names; a name is never found by parsing backticks, as a
/// ref name may hold one. Shown as one TextBlock of Runs, so UI Automation reads the whole text as one string.
/// </summary>
internal sealed class DialogText
{
    // Ported from GlassStyle.swift at 24127bc (ModalCard.inlineCode): code is mono, a little smaller than the words
    // around it (13 pt in the 15 pt title3 title, 11.5 pt in the 13 pt body), in Palette.inlineCodeText, which is the
    // links' lifted blue (LinkTextColor), with no fill. The sizes keep those ratios on ContentDialog's 20 and 14.
    private const double TitleCodeFontSize = 20.0 * 13 / 15;
    private const double MessageCodeFontSize = 14.0 * 11.5 / 13;
    private const string CodeFont = "Cascadia Mono, Consolas";

    private readonly List<(string Text, bool IsCode)> _parts = [];

    public DialogText(string text = "") => Text(text);

    public DialogText Text(string text) => Add(text, isCode: false);

    public DialogText Code(string name) => Add(name, isCode: true);

    /// <summary>The whole text, as shown (what UI Automation reads).</summary>
    public override string ToString() => string.Concat(_parts.Select(part => part.Text));

    /// <summary>A dialog title: two lines at most, as ContentDialog shows a string title.</summary>
    public TextBlock TitleBlock()
    {
        TextBlock block = Block(TitleCodeFontSize);
        block.MaxLines = 2;
        return block;
    }

    /// <summary>A dialog message, wrapped.</summary>
    public TextBlock MessageBlock() => Block(MessageCodeFontSize);

    private DialogText Add(string text, bool isCode)
    {
        string shown = DisplayText.Sanitize(text);
        if (shown.Length > 0)
            _parts.Add((shown, isCode));
        return this;
    }

    private TextBlock Block(double codeFontSize)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        SolidColorBrush? codeBrush = null;
        foreach ((string text, bool isCode) in _parts)
        {
            var run = new Run { Text = text };
            if (isCode)
            {
                run.FontFamily = new FontFamily(CodeFont);
                run.FontSize = codeFontSize;
                run.Foreground = codeBrush ??= new SolidColorBrush(PaletteResources.Color("LinkTextColor"));
            }

            block.Inlines.Add(run);
        }

        AutomationProperties.SetName(block, ToString());
        return block;
    }
}

/// <summary>
/// A destructive action's confirmation (the Mac's ModalConfirmation): a title, one line, the action's button and
/// Cancel, which is the default (Enter and Esc both keep things as they are). Plain string texts are shown as given:
/// callers pass sanitized names; a <see cref="DialogText"/> sanitizes its own parts and shows names as inline code.
/// </summary>
internal static class ConfirmDialog
{
    /// <summary>True when the user picks <paramref name="button"/>; false when cancelled or while another dialog is up in
    /// <paramref name="root"/>'s window.</summary>
    public static Task<bool> AskAsync(XamlRoot root, string title, string message, string button) =>
        ShowAsync(root, title, null, Plain(message), button);

    /// <inheritdoc cref="AskAsync(XamlRoot, string, string, string)"/>
    /// <remarks>The message stays as given (it may hold a paragraph break).</remarks>
    public static Task<bool> AskAsync(XamlRoot root, DialogText title, string message, string button) =>
        ShowAsync(root, title.TitleBlock(), title.ToString(), Plain(message), button);

    /// <inheritdoc cref="AskAsync(XamlRoot, string, string, string)"/>
    public static Task<bool> AskAsync(XamlRoot root, DialogText title, DialogText message, string button) =>
        ShowAsync(root, title.TitleBlock(), title.ToString(), message.MessageBlock(), button);

    private static TextBlock Plain(string message) => new() { Text = message, TextWrapping = TextWrapping.Wrap };

    /// <summary><paramref name="name"/>: the dialog's automation name when its title is not a string (which
    /// ContentDialog would read itself).</summary>
    private static async Task<bool> ShowAsync(
        XamlRoot root, object title, string? name, UIElement content, string button)
    {
        if (!DialogGate.TryEnter(root))
            return false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title,
                Content = content,
                PrimaryButtonText = button,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (name is not null)
                AutomationProperties.SetName(dialog, name);
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style)
                && style is Style dialogStyle)
                dialog.Style = dialogStyle;
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }
}
