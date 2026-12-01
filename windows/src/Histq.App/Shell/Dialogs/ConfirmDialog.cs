using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
/// A destructive action's confirmation (the Mac's ModalConfirmation): a title, one line, the action's button and
/// Cancel, which is the default (Enter and Esc both keep things as they are). Texts are shown as given: callers pass
/// sanitized names.
/// </summary>
internal static class ConfirmDialog
{
    /// <summary>True when the user picks <paramref name="button"/>; false when cancelled or while another dialog is up in
    /// <paramref name="root"/>'s window.</summary>
    public static async Task<bool> AskAsync(XamlRoot root, string title, string message, string button)
    {
        if (!DialogGate.TryEnter(root))
            return false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = button,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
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
