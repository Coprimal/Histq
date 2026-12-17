// The forms of the branch, tag and reset operations (OperationDialogView, App/Repo/OperationDialogs.swift at 52c12c9):
// Create Branch (its name and "Check out the new branch"), Rename Branch, Create Tag (lightweight, or annotated with a
// message) and the reset mode chooser. Each is a ContentDialog through DialogGate that returns what the user chose (null
// on Cancel, or while another dialog is up in the window); the caller runs the write. A name box holds at most 255
// characters and the action stays disabled while it is empty (the Mac's canSubmit); the Core checks the name itself
// (check-ref-format) and its refusal shows in the runner's toast. Enter in a name box presses the action, Esc cancels.
// The mainline chooser of a merge's cherry-pick or revert is Windows-only (the Mac always takes parent 1). The first-push
// form (Push <branch> to a remote) is ported from pushNewBranch in App/Repo/OperationDialogs.swift at 888c259, its name
// checked as a branch name in the form (submit's validate(.branch), 354-374 at d4ecc67). The remote
// forms (Add a remote, Rename remote <name>, Set the URL of <name>) are ported from addRemote, renameRemote and
// setRemoteURL in App/Repo/OperationDialogs.swift at 888c259 (20-22, 41-43, 213-231, 270-275, and submit's checks): a
// URL is checked as typed (GitOperations.ValidateRemoteUrl), a remote name as typed and again on submit (the session's
// RemoteNameProblemAsync, Core's ValidateRemoteNameAsync); a refused value shows under the fields and keeps the form open.
// The submodule forms (Add a submodule, Set the URL of <path>, Set the branch of <path>) are ported from addSubmodule,
// setSubmoduleURL and setSubmoduleBranch in App/Repo/OperationDialogs.swift at 888c259 (23-28, 44-46, 216-218, 231-233,
// 273-280, 317-318 and submit's checks, 352-402): the URL and the folder checked as typed with Core's own rules and words
// (GitOperations.ValidateSubmoduleUrl, ValidateSubmodulePath), a branch (empty: the remote's default) on submit (the
// session's check, Core's ValidateBranchNameAsync).
using Histq.App.Repo;
using Histq.App.Settings;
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

/// <summary>Add Remote's answer: the trimmed <paramref name="Name"/> and <paramref name="Url"/>, as typed (raw).</summary>
internal sealed record AddRemoteResult(string Name, string Url);

/// <summary>Add Submodule's answer, trimmed as typed (raw): its <paramref name="Url"/>, its <paramref name="Path"/> (the
/// folder, from the top of the repository), its <paramref name="Branch"/> (null: the remote's default) and whether its own
/// submodules are fetched too (<paramref name="Recursive"/>).</summary>
internal sealed record AddSubmoduleResult(string Url, string Path, string? Branch, bool Recursive);

/// <summary>The branch, tag, reset, first-push and remote forms. Texts given are raw names: they are sanitized here for
/// display.</summary>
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

    /// <summary>
    /// "Push <paramref name="branch"/> to a remote" (the first push of a branch without an upstream, or whose upstream
    /// is gone; pushNewBranch, OperationDialogs.swift 219, 282-288, 320-322, 347 and 443-446 at 888c259): the remote,
    /// picked from <paramref name="remotes"/> (<paramref name="defaultRemote"/> preselected), the remote branch's name
    /// (prefilled with <paramref name="branch"/>; empty, with a note, when sanitizing would change it, so Push never
    /// pushes to an altered name the user did not type) and "Set as the upstream of &lt;branch&gt;" (on; the Mac always
    /// sets it). Push is enabled with a remote and a name and no problem known. The name is checked as a branch name
    /// with <paramref name="checkName"/> as typed (after a short pause) and again on submit (the Mac's submit,
    /// validate(.branch), OperationDialogs.swift 354-374 at d4ecc67): a refused name shows under the fields and keeps
    /// the form open (M6 follow-up); the push's own failure is the runner's toast, once the form closed. Every name is
    /// raw: shown sanitized, answered raw (the remote as listed, the name trimmed as typed; the Core checks both again
    /// before git runs). Null when cancelled or busy.
    /// </summary>
    public static async Task<PushNewBranchAnswer?> PushNewBranchAsync(
        XamlRoot root, string branch, IReadOnlyList<string> remotes, string? defaultRemote,
        Func<string, Task<string?>>? checkName = null)
    {
        var remote = new ComboBox { Header = "Remote", PlaceholderText = "Remote", MinWidth = 200 };
        foreach (string each in remotes)
            remote.Items.Add(Shown(each));
        remote.SelectedIndex = defaultRemote is null
            ? -1
            : remotes.ToList().FindIndex(each => string.Equals(each, defaultRemote, StringComparison.Ordinal));
        string shown = DisplayText.Sanitize(branch, NameMaxLength);
        bool altered = !string.Equals(shown, branch, StringComparison.Ordinal);
        TextBox name = NameBox("Branch", shown, altered ? null : branch);
        var upstream = new CheckBox { Content = $"Set as the upstream of {shown}", IsChecked = true };
        var checks = new RemoteChecks(name, null, checkName);
        UIElement[] fields = altered
            ? [remote, name, new TextBlock
            {
                Text = "This branch's name has hidden or special characters; type the remote branch's name.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.7,
                MaxWidth = 340,
            }, upstream, checks.Error]
            : [remote, name, upstream, checks.Error];
        var dialog = new OperationFormDialog(root, new DialogText($"Push {branch} to a remote"), "Push",
            () => checks.CanSubmit() && remote.SelectedIndex >= 0 && remote.SelectedIndex < remotes.Count,
            name, fields)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        remote.SelectionChanged += (_, _) => dialog.Refresh();
        if (!await dialog.AskAsync() || remote.SelectedIndex < 0 || remote.SelectedIndex >= remotes.Count)
            return null;
        return new PushNewBranchAnswer(remotes[remote.SelectedIndex], name.Text.Trim(), upstream.IsChecked == true);
    }

    /// <summary>
    /// "Add a remote": its Name ("origin") and URL ("git@github.com:owner/repo.git"); Add Remote is enabled with both
    /// and no problem known. The URL is checked as typed, the name as typed (after a short pause) and again on submit
    /// with <paramref name="checkName"/> (null: valid; else why, raw). Null when cancelled or busy.
    /// </summary>
    public static async Task<AddRemoteResult?> AddRemoteAsync(XamlRoot root, Func<string, Task<string?>> checkName)
    {
        TextBox name = NameBox("Name", "origin", null);
        TextBox url = UrlBox(null);
        var checks = new RemoteChecks(name, url, checkName);
        var dialog = new OperationFormDialog(root, new DialogText("Add a remote"), "Add Remote", checks.CanSubmit, name,
            name, url, checks.Error)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        return await dialog.AskAsync() ? new AddRemoteResult(name.Text.Trim(), url.Text.Trim()) : null;
    }

    /// <summary>"Rename remote <paramref name="name"/>": the new name (the current one filled in and selected; empty,
    /// with a note, when sanitizing would change it), checked as Add Remote checks it, but for the current name itself,
    /// which is never refused ("already exists") and closes the form as Cancel does: a rename to the same name is a
    /// no-op (M6 follow-up). The trimmed new name; null when unchanged, cancelled or busy.</summary>
    public static async Task<string?> RenameRemoteAsync(XamlRoot root, string name, Func<string, Task<string?>> checkName)
    {
        string shown = DisplayText.Sanitize(name, NameMaxLength);
        bool altered = !string.Equals(shown, name, StringComparison.Ordinal);
        TextBox field = NameBox("New name", "Name", altered ? null : shown);
        var checks = new RemoteChecks(field, null, checkName, unchanged: name);
        UIElement[] fields = altered
            ? [field, Note("This name has hidden or special characters; type the new name."), checks.Error]
            : [field, checks.Error];
        var dialog = new OperationFormDialog(root, new DialogText($"Rename remote {name}"), "Rename", checks.CanSubmit,
            field, fields)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        if (!await dialog.AskAsync())
            return null;
        string typed = field.Text.Trim();
        return string.Equals(typed, name, StringComparison.Ordinal) ? null : typed;
    }

    /// <summary>"Set the URL of <paramref name="name"/>": the URL, prefilled with <paramref name="url"/> (its raw
    /// value, the one being edited; empty when it is unknown, and with a note when sanitizing would change it), checked
    /// as typed. The trimmed URL; null when cancelled or busy.</summary>
    public static async Task<string?> SetRemoteUrlAsync(XamlRoot root, string name, string? url)
    {
        string shown = DisplayText.Sanitize(url, int.MaxValue);
        bool altered = url is not null && !string.Equals(shown, url, StringComparison.Ordinal);
        TextBox field = UrlBox(altered ? null : url);
        var checks = new RemoteChecks(null, field, null);
        UIElement[] fields = altered
            ? [field, Note("This URL has hidden or special characters; type the new URL."), checks.Error]
            : [field, checks.Error];
        var dialog = new OperationFormDialog(root, new DialogText($"Set the URL of {name}"), "Set URL", checks.CanSubmit,
            field, fields)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        return await dialog.AskAsync() ? field.Text.Trim() : null;
    }

    /// <summary>
    /// "Add a submodule": its URL ("git@github.com:owner/repo.git"), its Folder ("vendor/repo"), its Branch (optional;
    /// empty: the remote's default) and "Also fetch nested submodules" (on). Add Submodule is enabled with a URL and a
    /// folder and no problem known. The URL and the folder are checked as typed with Core's rules; the branch on submit
    /// with <paramref name="checkBranch"/> (null: valid; else why, raw). Null when cancelled or busy.
    /// </summary>
    public static async Task<AddSubmoduleResult?> AddSubmoduleAsync(XamlRoot root, Func<string, Task<string?>> checkBranch)
    {
        TextBox url = UrlBox(null);
        var path = new TextBox
        {
            Header = "Folder",
            PlaceholderText = "vendor/repo",
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(path, "Folder");
        TextBox branch = NameBox("Branch (optional)", DefaultBranchPlaceholder, null);
        AutomationProperties.SetName(branch, "Branch");
        var recursive = new CheckBox { Content = "Also fetch nested submodules", IsChecked = true };
        var checks = new SubmoduleChecks(url, path, branch, checkBranch);
        var dialog = new OperationFormDialog(root, new DialogText("Add a submodule"), "Add Submodule", checks.CanSubmit, url,
            url, path, branch, recursive, checks.Error)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        if (!await dialog.AskAsync())
            return null;
        string typed = branch.Text.Trim();
        return new AddSubmoduleResult(url.Text.Trim(), path.Text.Trim(), typed.Length == 0 ? null : typed,
            recursive.IsChecked == true);
    }

    /// <summary>"Set the URL of <paramref name="path"/>": the URL, prefilled with <paramref name="url"/> (its raw value
    /// in <c>.gitmodules</c>; empty when it is unknown, and with a note when sanitizing would change it), checked as typed
    /// with Core's rule for a typed submodule URL. The trimmed URL; null when cancelled or busy.</summary>
    public static async Task<string?> SetSubmoduleUrlAsync(XamlRoot root, string path, string? url)
    {
        string shown = DisplayText.Sanitize(url, int.MaxValue);
        bool altered = url is not null && !string.Equals(shown, url, StringComparison.Ordinal);
        TextBox field = UrlBox(altered ? null : url);
        var checks = new SubmoduleChecks(field, null, null, null);
        UIElement[] fields = altered
            ? [field, Note("This URL has hidden or special characters; type the new URL."), checks.Error]
            : [field, checks.Error];
        var dialog = new OperationFormDialog(root, new DialogText($"Set the URL of {path}"), "Set URL", checks.CanSubmit,
            field, fields)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        return await dialog.AskAsync() ? field.Text.Trim() : null;
    }

    /// <summary>"Set the branch of <paramref name="path"/>": the branch it follows, prefilled with
    /// <paramref name="branch"/> (raw, from <c>.gitmodules</c>; empty, with a note, when sanitizing would change it);
    /// empty is the remote's default branch, so Set Branch is always enabled. A branch is checked on submit with
    /// <paramref name="checkBranch"/>. The trimmed branch (empty for the default); null when cancelled or busy.</summary>
    public static async Task<string?> SetSubmoduleBranchAsync(
        XamlRoot root, string path, string? branch, Func<string, Task<string?>> checkBranch)
    {
        string shown = DisplayText.Sanitize(branch, NameMaxLength);
        bool altered = branch is not null && !string.Equals(shown, branch, StringComparison.Ordinal);
        TextBox field = NameBox("Branch", DefaultBranchPlaceholder, altered ? null : branch);
        var checks = new SubmoduleChecks(null, null, field, checkBranch);
        UIElement[] fields = altered
            ? [field, Note("This branch's name has hidden or special characters; type the branch."), checks.Error]
            : [field, checks.Error];
        var dialog = new OperationFormDialog(root, new DialogText($"Set the branch of {path}"), "Set Branch",
            checks.CanSubmit, field, fields)
        {
            Check = checks.SubmitAsync,
        };
        checks.Watch(dialog);
        return await dialog.AskAsync() ? field.Text.Trim() : null;
    }

    /// <summary>The submodule forms' branch placeholder.</summary>
    private const string DefaultBranchPlaceholder = "Empty: the remote's default branch";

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

    /// <summary>A remote's URL box (no length cap: a URL is no ref name).</summary>
    private static TextBox UrlBox(string? text)
    {
        var box = new TextBox
        {
            Header = "URL",
            PlaceholderText = "git@github.com:owner/repo.git",
            Text = text ?? string.Empty,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(box, "URL");
        return box;
    }

    /// <summary>A form's small note under a field.</summary>
    private static TextBlock Note(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Opacity = 0.7,
        MaxWidth = 340,
    };

    /// <summary>
    /// The remote forms' checks (the Mac's submit: "That is not a valid remote URL.", then validate(.remote)), and the
    /// first-push form's (validate(.branch)): the URL box (when given) with
    /// <see cref="GitOperations.ValidateRemoteUrl"/> as typed, the name box (when given) with the session's check as
    /// typed, once typing paused, and again on submit (a newer text drops an older answer); Rename's <c>unchanged</c>
    /// current name is never checked. <see cref="Error"/> shows the first problem known, sanitized. UI thread.
    /// </summary>
    private sealed class RemoteChecks(
        TextBox? name, TextBox? url, Func<string, Task<string?>>? checkName, string? unchanged = null)
    {
        /// <summary>The pause after the last key before the name is checked as typed.</summary>
        private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

        private OperationFormDialog? _dialog;
        private string? _nameProblem;
        private string? _urlProblem;
        private int _nameTurn;

        /// <summary>The problem line under the fields; collapsed while there is none.</summary>
        public TextBlock Error { get; } = Hidden(SettingsRows.ErrorText());

        /// <summary>Both boxes given have text and no known problem.</summary>
        public bool CanSubmit() =>
            (name is null || (name.Text.Trim().Length > 0 && _nameProblem is null))
            && (url is null || (url.Text.Trim().Length > 0 && _urlProblem is null));

        /// <summary>Checks as typed from now; the URL box presses the action on Enter too.</summary>
        public void Watch(OperationFormDialog dialog)
        {
            _dialog = dialog;
            if (url is not null)
            {
                if (!ReferenceEquals(url, dialog.NameBox))
                    dialog.Watch(url);
                url.TextChanged += (_, _) =>
                {
                    _urlProblem = UrlProblem(url.Text.Trim());
                    Show();
                };
                _urlProblem = UrlProblem(url.Text.Trim());
            }

            if (name is not null)
                name.TextChanged += (_, _) => _ = CheckNameAsTypedAsync();
            Show();
        }

        /// <summary>The submit's checks: the URL, then the name with the session's check. True when both pass.</summary>
        public async Task<bool> SubmitAsync()
        {
            if (url is not null && (_urlProblem = UrlProblem(url.Text.Trim())) is not null)
            {
                Show();
                return false;
            }

            if (name is null || checkName is null)
                return true;
            int turn = ++_nameTurn;
            string text = name.Text.Trim();
            // Rename's current name: nothing to check, the form closes and nothing is renamed.
            if (IsUnchanged(text))
            {
                _nameProblem = null;
                Show();
                return true;
            }

            string? problem = await checkName(text);
            if (turn != _nameTurn)
                return false;
            _nameProblem = problem;
            Show();
            return problem is null;
        }

        private async Task CheckNameAsTypedAsync()
        {
            int turn = ++_nameTurn;
            _nameProblem = null;
            Show();
            if (name is null || checkName is null || name.Text.Trim().Length == 0 || IsUnchanged(name.Text.Trim()))
                return;
            await Task.Delay(TypingPause);
            if (turn != _nameTurn)
                return;
            string? problem = await checkName(name.Text.Trim());
            if (turn != _nameTurn)
                return;
            _nameProblem = problem;
            Show();
        }

        /// <summary><paramref name="text"/> is the remote's current name (Rename's form only).</summary>
        private bool IsUnchanged(string text) =>
            unchanged is not null && string.Equals(text, unchanged, StringComparison.Ordinal);

        /// <summary>Core's refusal of a typed URL, in the Mac's words; null for a valid or empty one.</summary>
        private static string? UrlProblem(string text)
        {
            if (text.Length == 0)
                return null;
            try
            {
                GitOperations.ValidateRemoteUrl(text);
                return null;
            }
            catch (GitOperationError)
            {
                return "That is not a valid remote URL.";
            }
        }

        private void Show()
        {
            string? problem = _urlProblem ?? _nameProblem;
            Error.Text = problem is null ? string.Empty : DisplayText.Sanitize(problem, NameMaxLength);
            Error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            _dialog?.Refresh();
        }

        private static TextBlock Hidden(TextBlock block)
        {
            block.Visibility = Visibility.Collapsed;
            block.MaxWidth = 340;
            return block;
        }
    }

    /// <summary>
    /// The submodule forms' checks (the Mac's submit: submoduleProblem, then validate(.branch)): the URL box (when given)
    /// with <see cref="GitOperations.ValidateSubmoduleUrl"/> and the folder box (when given) with
    /// <see cref="GitOperations.ValidateSubmodulePath"/>, both as typed, in Core's words; the branch box (when given) with
    /// <paramref name="checkBranch"/> on submit, when not empty (typing clears its problem; a newer submit drops an older
    /// answer). <see cref="Error"/> shows the first problem known, its URL userinfo removed and sanitized. UI thread.
    /// </summary>
    private sealed class SubmoduleChecks(
        TextBox? url, TextBox? path, TextBox? branch, Func<string, Task<string?>>? checkBranch)
    {
        private OperationFormDialog? _dialog;
        private string? _urlProblem;
        private string? _pathProblem;
        private string? _branchProblem;
        private int _branchTurn;

        /// <summary>The problem line under the fields; collapsed while there is none.</summary>
        public TextBlock Error { get; } = HiddenError();

        /// <summary>The URL and folder boxes given have text, and no problem is known.</summary>
        public bool CanSubmit() =>
            (url is null || (url.Text.Trim().Length > 0 && _urlProblem is null))
            && (path is null || (path.Text.Trim().Length > 0 && _pathProblem is null))
            && _branchProblem is null;

        /// <summary>Checks as typed from now; every box presses the action on Enter.</summary>
        public void Watch(OperationFormDialog dialog)
        {
            _dialog = dialog;
            foreach (TextBox? box in new[] { url, path, branch })
            {
                if (box is not null && !ReferenceEquals(box, dialog.NameBox))
                    dialog.Watch(box);
            }

            if (url is not null)
            {
                url.TextChanged += (_, _) =>
                {
                    _urlProblem = UrlProblem(url.Text.Trim());
                    Show();
                };
                _urlProblem = UrlProblem(url.Text.Trim());
            }

            if (path is not null)
            {
                path.TextChanged += (_, _) =>
                {
                    _pathProblem = PathProblem(path.Text.Trim());
                    Show();
                };
            }

            if (branch is not null)
            {
                branch.TextChanged += (_, _) =>
                {
                    _branchTurn++;
                    _branchProblem = null;
                    Show();
                };
            }

            Show();
        }

        /// <summary>The submit's checks: the URL and the folder again, then a branch that is not empty with the
        /// session's check. True when all pass.</summary>
        public async Task<bool> SubmitAsync()
        {
            if (url is not null)
                _urlProblem = UrlProblem(url.Text.Trim());
            if (path is not null)
                _pathProblem = PathProblem(path.Text.Trim());
            if (_urlProblem is not null || _pathProblem is not null)
            {
                Show();
                return false;
            }

            string text = branch?.Text.Trim() ?? "";
            if (text.Length == 0 || checkBranch is null)
                return true;
            int turn = ++_branchTurn;
            string? problem = await checkBranch(text);
            if (turn != _branchTurn)
                return false;
            _branchProblem = problem;
            Show();
            return problem is null;
        }

        /// <summary>Core's refusal of a typed submodule URL, in its words; null for a valid or empty one.</summary>
        private static string? UrlProblem(string text)
        {
            if (text.Length == 0)
                return null;
            try
            {
                GitOperations.ValidateSubmoduleUrl(text);
                return null;
            }
            catch (SubmoduleOperationError error)
            {
                return error.Message;
            }
        }

        /// <summary>Core's refusal of a typed submodule folder, in its words; null for a valid or empty one.</summary>
        private static string? PathProblem(string text)
        {
            if (text.Length == 0)
                return null;
            try
            {
                GitOperations.ValidateSubmodulePath(text);
                return null;
            }
            catch (SubmoduleOperationError error)
            {
                return error.Message;
            }
        }

        private void Show()
        {
            string? problem = _urlProblem ?? _pathProblem ?? _branchProblem;
            Error.Text = problem is null
                ? string.Empty
                : DisplayText.Sanitize(DisplayText.RedactUrlCredentials(problem), NameMaxLength);
            Error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            _dialog?.Refresh();
        }

        private static TextBlock HiddenError()
        {
            TextBlock block = SettingsRows.ErrorText();
            block.Visibility = Visibility.Collapsed;
            block.MaxWidth = 340;
            return block;
        }
    }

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

    /// <summary>The submit's <see cref="Check"/> runs; the action is disabled meanwhile.</summary>
    private bool _checking;
    private bool _closed;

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
        NameBox = nameBox;
        PrimaryButtonClick += OnPrimaryClick;
        Closed += (_, _) => _closed = true;
        if (nameBox is not null)
        {
            Watch(nameBox);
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

    /// <summary>The box focused when the form opens; null for none.</summary>
    public TextBox? NameBox { get; }

    /// <summary>The submit's own check (the Mac's submit, which checks a new name before it runs the write): true lets
    /// the form close with the action; false keeps it open (the check shows why). Null: the action closes it.</summary>
    public Func<Task<bool>>? Check { get; init; }

    /// <summary>Enables the action as <c>canSubmit</c> says (never while the submit's check runs); a field's change
    /// calls it.</summary>
    public void Refresh() => IsPrimaryButtonEnabled = !_checking && _canSubmit();

    /// <summary>A change in <paramref name="box"/> refreshes the action, and Enter in it presses the action.</summary>
    public void Watch(TextBox box)
    {
        box.TextChanged += (_, _) => Refresh();
        box.KeyDown += OnNameKeyDown;
    }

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

    /// <summary>Enter in a watched box presses the action when it is enabled, as the Mac's Return does.</summary>
    private void OnNameKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        if (_checking || !_canSubmit())
            return;
        if (Check is not null)
        {
            _ = CheckThenSubmitAsync();
            return;
        }

        _submitted = true;
        Hide();
    }

    /// <summary>The action: closes the form, or with a <see cref="Check"/> keeps it open until the check passed.</summary>
    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (Check is null)
        {
            _submitted = true;
            return;
        }

        args.Cancel = true;
        _ = CheckThenSubmitAsync();
    }

    /// <summary>Runs <see cref="Check"/> (one at a time, the action disabled meanwhile), then closes the form with the
    /// action when it passed and the form is still open. Never throws.</summary>
    private async Task CheckThenSubmitAsync()
    {
        if (_checking || Check is not { } check)
            return;
        _checking = true;
        Refresh();
        bool passed = false;
        try
        {
            passed = await check();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Operation form check (not run)", error);
        }
        finally
        {
            _checking = false;
        }

        if (_closed)
            return;
        Refresh();
        if (!passed || !_canSubmit())
            return;
        _submitted = true;
        Hide();
    }
}
