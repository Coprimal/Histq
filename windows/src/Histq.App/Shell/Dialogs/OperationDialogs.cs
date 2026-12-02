// The forms of the branch, tag and reset operations (OperationDialogView, App/Repo/OperationDialogs.swift at 52c12c9):
// Create Branch (its name and "Check out the new branch"), Rename Branch, Create Tag (lightweight, or annotated with a
// message) and the reset mode chooser. Each is a ContentDialog through DialogGate that returns what the user chose (null
// on Cancel, or while another dialog is up in the window); the caller runs the write. A name box holds at most 255
// characters and the action stays disabled while it is empty (the Mac's canSubmit); the Core checks the name itself
// (check-ref-format) and its refusal shows in the runner's toast. Enter in a name box presses the action, Esc cancels.
// The mainline chooser of a merge's cherry-pick or revert is Windows-only (the Mac always takes parent 1).
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI;

namespace Histq.App.Shell.Dialogs;

/// <summary>Create Branch's answer: the trimmed <paramref name="Name"/>, and whether to check the new branch out.</summary>
internal sealed record CreateBranchResult(string Name, bool Checkout);

/// <summary>Create Tag's answer: the trimmed <paramref name="Name"/>, and the trimmed message of an annotated tag (null
/// for a lightweight one).</summary>
internal sealed record CreateTagResult(string Name, string? Message);

/// <summary>The branch, tag and reset forms. Texts given are raw names: they are sanitized here for display.</summary>
internal static class OperationDialogs
{
    /// <summary>The longest name a name box takes (follow-up #54).</summary>
    public const int NameMaxLength = 255;

    /// <summary>
    /// "Create a branch at <paramref name="label"/>" (a short sha, a branch's name or HEAD: the place the caller's
    /// revision names): the new branch's name and "Check out the new branch" (on). Null when cancelled or busy.
    /// </summary>
    public static async Task<CreateBranchResult?> CreateBranchAsync(XamlRoot root, string label)
    {
        TextBox name = NameBox("Branch name", "feature/name", null);
        var checkout = new CheckBox { Content = "Check out the new branch", IsChecked = true };
        var dialog = new OperationFormDialog(root, new DialogText($"Create a branch at {label}"), "Create Branch",
            () => name.Text.Trim().Length > 0, name, name, checkout);
        return await dialog.AskAsync() ? new CreateBranchResult(name.Text.Trim(), checkout.IsChecked == true) : null;
    }

    /// <summary>"Rename branch <paramref name="name"/>": the new name (the current one filled in and selected; empty,
    /// with a note, when sanitizing would change it: hidden or control characters, or too long, so Rename never renames
    /// to an altered name the user did not type). Null when cancelled or busy.</summary>
    public static async Task<string?> RenameBranchAsync(XamlRoot root, string name)
    {
        string shown = DisplayText.Sanitize(name, NameMaxLength);
        bool altered = !string.Equals(shown, name, StringComparison.Ordinal);
        TextBox field = NameBox("New name", "Name", altered ? null : shown);
        UIElement[] fields = altered
            ? [field, new TextBlock
            {
                Text = "This name has hidden or special characters; type the new name.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.7,
                MaxWidth = 340,
            }]
            : [field];
        var dialog = new OperationFormDialog(root, new DialogText($"Rename branch {name}"), "Rename",
            () => field.Text.Trim().Length > 0, field, fields);
        return await dialog.AskAsync() ? field.Text.Trim() : null;
    }

    /// <summary>
    /// "Create a tag at <paramref name="label"/>": the tag's name and "Annotated, with a message", which shows the
    /// message box; an annotated tag needs a message. Null when cancelled or busy.
    /// </summary>
    public static async Task<CreateTagResult?> CreateTagAsync(XamlRoot root, string label)
    {
        TextBox name = NameBox("Tag name", "v1.0", null);
        var annotated = new CheckBox { Content = "Annotated, with a message" };
        var message = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 80,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(message, "Message");
        var dialog = new OperationFormDialog(root, new DialogText($"Create a tag at {label}"), "Create Tag",
            () => name.Text.Trim().Length > 0 && (annotated.IsChecked != true || message.Text.Trim().Length > 0),
            name, name, annotated, message);
        annotated.Checked += (_, _) => message.Visibility = Visibility.Visible;
        annotated.Unchecked += (_, _) => message.Visibility = Visibility.Collapsed;
        message.TextChanged += (_, _) => dialog.Refresh();
        if (!await dialog.AskAsync())
            return null;
        return new CreateTagResult(name.Text.Trim(), annotated.IsChecked == true ? message.Text.Trim() : null);
    }

    /// <summary>
    /// "Reset <paramref name="branch"/> (HEAD when null: a detached HEAD) to <paramref name="label"/>": Soft, Mixed or
    /// Hard, <paramref name="mode"/> preselected. Hard shows its warning, turns the Reset button red and takes it off
    /// Enter (a hard reset is never one Enter away). The mode chosen; null when cancelled or busy.
    /// </summary>
    public static async Task<GitOperations.ResetMode?> ResetAsync(
        XamlRoot root, string label, string? branch, GitOperations.ResetMode mode)
    {
        string target = branch is null ? "HEAD" : Shown(branch);
        var modes = new RadioButtons
        {
            Items =
            {
                "Soft: keep the index and the files",
                "Mixed: keep the files, unstage the changes",
                "Hard: discard every change of the index and the files",
            },
            SelectedIndex = Index(mode),
        };
        AutomationProperties.SetName(modes, "Mode");
        var warning = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var tone = TabColors.Brush(TabColors.Lane(HardWarningLane));
        warning.Children.Add(new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 12,
            Foreground = tone,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });
        warning.Children.Add(new TextBlock
        {
            Text = $"A hard reset discards the uncommitted changes of {target}. This cannot be undone.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = tone,
            MaxWidth = 340,
        });

        // The branch and the place as inline code, as the confirmations name them (a hard reset is destructive too).
        var title = new DialogText("Reset ").Code(branch ?? "HEAD").Text(" to ").Code(label);
        var dialog = new OperationFormDialog(root, title, "Reset", () => true, null, modes, warning)
        {
            DestructivePrimary = true,
        };
        void Apply()
        {
            bool hard = modes.SelectedIndex == Index(GitOperations.ResetMode.Hard);
            warning.Visibility = hard ? Visibility.Visible : Visibility.Collapsed;
            dialog.DefaultButton = hard ? ContentDialogButton.None : ContentDialogButton.Primary;
        }

        Apply();
        modes.SelectionChanged += (_, _) => Apply();
        // No text box: the chosen mode takes the focus, so arrows move between the modes.
        dialog.Opened += (_, _) =>
            (modes.ContainerFromIndex(modes.SelectedIndex) as Control)?.Focus(FocusState.Programmatic);
        if (!await dialog.AskAsync())
            return null;
        return modes.SelectedIndex switch
        {
            0 => GitOperations.ResetMode.Soft,
            2 => GitOperations.ResetMode.Hard,
            _ => GitOperations.ResetMode.Mixed,
        };
    }

    /// <summary>
    /// "Cherry-pick merge abc1234" or "Revert merge abc1234" (<paramref name="revert"/>; <paramref name="label"/> the
    /// merge's short hash): which of its <paramref name="parents"/> (each a hash and its subject when the graph has
    /// it, raw) is the mainline, parent 1 preselected. Windows-only wording: the Mac always takes parent 1 ("Cherry-pick
    /// Merge (parent 1)", GraphMenus.swift 357-361 at 52c12c9). The parent's number (1-based); null when cancelled or
    /// busy.
    /// </summary>
    public static async Task<int?> MainlineAsync(
        XamlRoot root, bool revert, string label, IReadOnlyList<(string Hash, string? Subject)> parents)
    {
        var choices = new RadioButtons();
        for (int i = 0; i < parents.Count; i++)
        {
            (string hash, string? subject) = parents[i];
            string text = $"Parent {i + 1}: {Shown(hash[..Math.Min(7, hash.Length)])}";
            choices.Items.Add(subject is null ? text : $"{text} {DisplayText.Sanitize(subject, SubjectMaxLength)}");
        }

        choices.SelectedIndex = 0;

        AutomationProperties.SetName(choices, "Parent");
        var note = new TextBlock
        {
            Text = revert
                ? "A merge has more than one parent. Revert keeps the side of the parent you pick and takes out what "
                    + "the merge brought in from the others."
                : "A merge has more than one parent. Cherry-pick applies the changes the merge made relative to the "
                    + "parent you pick.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340,
        };
        string verb = revert ? "Revert" : "Cherry-pick";
        var dialog = new OperationFormDialog(root, new DialogText($"{verb} merge {label}"), verb, () => true, null, note,
            choices);
        dialog.Opened += (_, _) =>
            (choices.ContainerFromIndex(choices.SelectedIndex) as Control)?.Focus(FocusState.Programmatic);
        if (!await dialog.AskAsync() || choices.SelectedIndex < 0)
            return null;
        return choices.SelectedIndex + 1;
    }

    /// <summary>The longest parent subject the mainline chooser shows (text elements, ellipsis included).</summary>
    private const int SubjectMaxLength = 60;

    /// <summary>The hard reset warning's color: the Mac's <c>Palette.graphLanes[6]</c>.</summary>
    private const int HardWarningLane = 6;

    private static int Index(GitOperations.ResetMode mode) => mode switch
    {
        GitOperations.ResetMode.Soft => 0,
        GitOperations.ResetMode.Hard => 2,
        _ => 1,
    };

    private static string Shown(string text) => DisplayText.Sanitize(text);

    /// <summary>A name box: its caption, placeholder and text, capped at <see cref="NameMaxLength"/>.</summary>
    private static TextBox NameBox(string header, string placeholder, string? text) => new()
    {
        Header = header,
        PlaceholderText = placeholder,
        Text = text ?? string.Empty,
        MaxLength = NameMaxLength,
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
    };
}

/// <summary>
/// One form of <see cref="OperationDialogs"/>: its title, the fields stacked, Cancel (Esc) and the action, disabled while
/// <c>canSubmit</c> is false. The name box (when given) has the focus, its text selected, and Enter in it presses the
/// action. With <see cref="DestructivePrimary"/>, the action is red whenever it is not the default button (a hard reset).
/// </summary>
internal sealed partial class OperationFormDialog : ContentDialog
{
    private readonly Func<bool> _canSubmit;
    private bool _submitted;

    public OperationFormDialog(XamlRoot root, DialogText title, string action, Func<bool> canSubmit, TextBox? nameBox,
        params UIElement[] fields)
    {
        _canSubmit = canSubmit;
        XamlRoot = root;
        if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out object? style) && style is Style dialogStyle)
            Style = dialogStyle;
        Title = title.TitleBlock();
        // A TextBlock title gives the dialog no name of its own.
        AutomationProperties.SetName(this, title.ToString());
        PrimaryButtonText = action;
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;

        var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
        foreach (UIElement field in fields)
        {
            panel.Children.Add(field);
            if (field is CheckBox box)
            {
                box.Checked += (_, _) => Refresh();
                box.Unchecked += (_, _) => Refresh();
            }
        }

        Content = panel;
        PrimaryButtonClick += (_, _) => _submitted = true;
        if (nameBox is not null)
        {
            nameBox.TextChanged += (_, _) => Refresh();
            nameBox.KeyDown += OnNameKeyDown;
            Opened += (_, _) =>
            {
                nameBox.Focus(FocusState.Programmatic);
                nameBox.SelectAll();
            };
        }

        Refresh();
    }

    /// <summary>The action is red when it is not the default button (set before the dialog shows).</summary>
    public bool DestructivePrimary { get; init; }

    /// <summary>Enables the action as <c>canSubmit</c> says; a field's change calls it.</summary>
    public void Refresh() => IsPrimaryButtonEnabled = _canSubmit();

    /// <summary>Shows the form through <see cref="DialogGate"/>: true when the action was pressed, false when cancelled
    /// or while another dialog is up in the window.</summary>
    public async Task<bool> AskAsync()
    {
        XamlRoot root = XamlRoot;
        if (!DialogGate.TryEnter(root))
            return false;
        try
        {
            await ShowAsync();
            return _submitted;
        }
        finally
        {
            DialogGate.Exit(root);
        }
    }

    /// <summary>
    /// With <see cref="DestructivePrimary"/>, gives the action button the red of a destructive one through its own
    /// lightweight Button resources: they count while it has the plain button style (DefaultButton None, a hard reset),
    /// and the accent style it takes as the default button reads other keys, so Soft and Mixed keep the accent.
    /// </summary>
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (!DestructivePrimary || GetTemplateChild("PrimaryButton") is not Button button)
            return;
        Color red = PaletteResources.Color("DestructiveFillColor");
        Color onRed = PaletteResources.Color("OnAccentColor");
        (string State, double Opacity)[] states = [("", 1), ("PointerOver", 0.9), ("Pressed", 0.8)];
        foreach ((string state, double opacity) in states)
        {
            button.Resources["ButtonBackground" + state] = TabColors.Brush(red, opacity);
            button.Resources["ButtonBorderBrush" + state] = TabColors.Brush(red, opacity);
            button.Resources["ButtonForeground" + state] = TabColors.Brush(onRed);
        }
    }

    /// <summary>Enter in the name box presses the action when it is enabled, as the Mac's Return does.</summary>
    private void OnNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        if (!_canSubmit())
            return;
        _submitted = true;
        Hide();
    }
}
