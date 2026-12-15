// The checkout of a branch with uncommitted changes when PrefKey.AutoStash is "ask" (checkoutAskingIfDirty,
// App/Graph/GraphMenus.swift 1404-1424 at 52c12c9, shown by ConfirmationModal with its "Always do this" checkbox and
// stored as in App/Window/ModalHost.swift 257-266): Stash & Checkout, Carry Changes or Cancel. With "Always do this"
// ticked, Stash & Checkout stores "always" and Carry Changes "never" (Cancel stores nothing). The rebase of the
// checked-out branch with uncommitted changes (RepoSession.rebase(onto:title:), App/Repo/RepoActionBar.swift 160-174 at
// 52c12c9): Stash & Rebase or Cancel, "Always do this" storing "always". The checkout of a remote branch whose local
// branch has diverged from it (checkout(_:catchingUpTo:_:), GraphMenus.swift 1392-1400 at 52c12c9): Merge (the
// checked-out branch) or Checkout & Merge and Checkout Only, or Cancel. Reading the preference and the clean-tree
// check are the callers' (the checkout flow, the ref menus).
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

internal static class CheckoutPrompt
{
    /// <summary>What the diverged prompt's user picked.</summary>
    internal enum DivergedChoice
    {
        /// <summary>Merge (the checked-out branch) or Checkout &amp; Merge.</summary>
        Merge,

        /// <summary>Checkout Only: the branch is checked out as it is.</summary>
        CheckoutOnly,
    }

    /// <summary>
    /// Asks how to check out <paramref name="name"/> (raw: shown as sanitized inline code) with the local changes:
    /// <see cref="GitOperations.AutostashMode.Stash"/> (Stash &amp; Checkout, Enter's: it loses nothing),
    /// <see cref="GitOperations.AutostashMode.Carry"/> (Carry Changes), or null (Cancel, Esc, or another dialog up in
    /// <paramref name="root"/>'s window). With "Always do this" ticked, the answer is queued as
    /// <see cref="PrefKey.AutoStash"/> on <paramref name="manager"/>'s write worker.
    /// </summary>
    public static async Task<GitOperations.AutostashMode?> AskAsync(XamlRoot root, WindowManager manager, string name)
    {
        if (!DialogGate.TryEnter(root))
            return null;
        try
        {
            var title = new DialogText("Checkout ").Code(name).Text(" with uncommitted changes?");
            var always = new CheckBox { Content = "Always do this" };
            var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
            panel.Children.Add(new DialogText("Stash & Checkout puts your changes in a stash and brings them back on ")
                .Code(name)
                .Text(". Carry Changes takes them along as they are; if they conflict with ")
                .Code(name)
                .Text(", the checkout stops and nothing changes.")
                .MessageBlock());
            panel.Children.Add(always);
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title.TitleBlock(),
                Content = panel,
                PrimaryButtonText = "Stash & Checkout",
                SecondaryButtonText = "Carry Changes",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            // A TextBlock title gives the dialog no name of its own.
            AutomationProperties.SetName(dialog, title.ToString());
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style)
                && style is Style dialogStyle)
                dialog.Style = dialogStyle;
            GitOperations.AutostashMode? answer = await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => GitOperations.AutostashMode.Stash,
                ContentDialogResult.Secondary => GitOperations.AutostashMode.Carry,
                _ => null,
            };
            if (answer is { } mode && always.IsChecked == true)
            {
                _ = manager.SetPreference(
                    PrefKey.AutoStash, mode == GitOperations.AutostashMode.Stash ? "always" : "never");
            }
            return answer;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>
    /// "&lt;title&gt; with uncommitted changes?" (<paramref name="title"/> raw, "Rebase main onto origin/main":
    /// sanitized here): true for Stash &amp; Rebase (Enter's: it loses nothing), false for Cancel, Esc, or another
    /// dialog up in <paramref name="root"/>'s window. With "Always do this" ticked, Stash &amp; Rebase queues "always"
    /// as <see cref="PrefKey.AutoStash"/> on <paramref name="manager"/>'s write worker.
    /// </summary>
    public static async Task<bool> AskRebaseAsync(XamlRoot root, WindowManager manager, string title)
    {
        if (!DialogGate.TryEnter(root))
            return false;
        try
        {
            var always = new CheckBox { Content = "Always do this" };
            var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
            panel.Children.Add(new TextBlock
            {
                Text = "Stash & Rebase puts your changes in a stash, rebases, then brings them back. If the rebase "
                    + "or your changes would conflict, nothing is changed.",
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(always);
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = $"{DisplayText.Sanitize(title)} with uncommitted changes?",
                Content = panel,
                PrimaryButtonText = "Stash & Rebase",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            Styled(dialog);
            bool stash = await dialog.ShowAsync() == ContentDialogResult.Primary;
            if (stash && always.IsChecked == true)
                _ = manager.SetPreference(PrefKey.AutoStash, "always");
            return stash;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>
    /// "&lt;local&gt; and &lt;remote&gt; have diverged" (names raw: shown as sanitized inline code, numbered remote (1)
    /// and local (2) in the message as the Mac's 2e50910 does), with how many commits each side has
    /// (<paramref name="behind"/>: the remote's that the local branch lacks; <paramref name="ahead"/>: its own):
    /// <see cref="DivergedChoice.Merge"/> (the button reads Merge when <paramref name="isCurrent"/>, else Checkout
    /// &amp; Merge, which is Enter's), <see cref="DivergedChoice.CheckoutOnly"/> (only for a branch that is not
    /// checked out), or null (Cancel, Esc, or another dialog up in <paramref name="root"/>'s window).
    /// </summary>
    public static async Task<DivergedChoice?> AskDivergedAsync(
        XamlRoot root, string local, string remote, int behind, int ahead, bool isCurrent)
    {
        if (!DialogGate.TryEnter(root))
            return null;
        try
        {
            static string Commits(int count) => count == 1 ? "1 commit" : $"{count} commits";
            var title = new DialogText().Code(local).Text(" and ").Code(remote).Text(" have diverged");
            var message = new DialogText().Code(remote)
                .Text($" (1) has {Commits(behind)} that ").Code(local)
                .Text($" (2) does not have, and (2) has {Commits(ahead)} of its own, so it cannot be fast-forwarded. "
                    + "Merge brings (1) into (2) with a merge commit"
                    + (isCurrent ? "." : "; Checkout Only checks (2) out as it is."));
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title.TitleBlock(),
                Content = message.MessageBlock(),
                PrimaryButtonText = isCurrent ? "Merge" : "Checkout & Merge",
                SecondaryButtonText = isCurrent ? "" : "Checkout Only",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            AutomationProperties.SetName(dialog, title.ToString());
            Styled(dialog);
            return await dialog.ShowAsync() switch
            {
                ContentDialogResult.Primary => DivergedChoice.Merge,
                ContentDialogResult.Secondary when !isCurrent => DivergedChoice.CheckoutOnly,
                _ => null,
            };
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    private static void Styled(ContentDialog dialog)
    {
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style)
            && style is Style dialogStyle)
            dialog.Style = dialogStyle;
    }
}
