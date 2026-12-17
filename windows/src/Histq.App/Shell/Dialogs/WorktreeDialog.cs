// The Add Worktree form (WorktreeForm and AddWorktreeView, App/Repo/OperationDialogs.swift 453-696 at 888c259): a local
// branch or a commit to start from, an optional new branch, the parent folder (chosen with the folder picker; the
// repo's own parent at first) and the new folder's name, proposed as <repo>-<branch> until the user types one. The
// folder is checked as typed, off the UI thread (RepoTabSession.WorktreePathProblemAsync: the Mac's folder checks and
// GitOperations.ValidateWorktreePath); Add Worktree checks it all again with the new branch and the revision
// (RepoTabSession.PrepareAddWorktreeAsync) and keeps the form open on a problem. Windows deviations: the start is a
// radio pair in place of the Mac's capsule tabs, and the picker cannot open on the current folder (WinRT's
// FolderPicker takes no start path).
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Shell.Dialogs;

/// <summary>What the Add Worktree form is opened with: the start the menu asked for (<paramref name="Source"/>: a branch
/// or a commit; null from the Worktrees card) and its <paramref name="Label"/> for the title, the repo's local
/// <paramref name="Branches"/> and its <paramref name="Worktrees"/> (which branch each has checked out), the tab's
/// <paramref name="Folder"/> (its name starts the proposed folder name), the folder picker and the session's checks.
/// Raw: the form sanitizes what it shows.</summary>
internal sealed record WorktreeDialogRequest(
    GitOperations.WorktreeSource? Source,
    string? Label,
    IReadOnlyList<string> Branches,
    IReadOnlyList<WorktreeInfo> Worktrees,
    string Folder,
    Func<Task<string?>> PickFolder,
    Func<string, string, WorktreeStart, string?, Task<(WorktreeAdd? Add, string? Problem)>> Prepare);

internal static class WorktreeDialog
{
    /// <summary>The pause after the last key before the folder is checked as typed.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// "Add a worktree for &lt;label&gt;" (or "Add a worktree"): the checked write once Add Worktree passed its checks;
    /// null when cancelled or while another dialog is up in the window. UI thread.
    /// </summary>
    public static async Task<WorktreeAdd?> AskAsync(XamlRoot root, WorktreeDialogRequest request)
    {
        var form = new Form(request);
        var dialog = new OperationFormDialog(
            root,
            new DialogText(request.Label is { } label ? $"Add a worktree for {label}" : "Add a worktree"),
            "Add Worktree",
            form.CanSubmit,
            form.Name,
            form.Fields())
        {
            Check = form.SubmitAsync,
        };
        form.Watch(dialog);
        return await dialog.AskAsync() ? form.Result : null;
    }

    /// <summary>The form's fields and state. UI thread.</summary>
    private sealed class Form
    {
        private readonly WorktreeDialogRequest _request;
        private readonly RadioButtons _mode = new() { Header = "Start from", MaxColumns = 2, Items = { "Branch", "Commit" } };
        private readonly ComboBox _branch = new() { Header = "Branch", PlaceholderText = "Branch", MinWidth = 240 };
        private readonly TextBlock _noBranch = new() { Text = "No local branch", Opacity = 0.6 };
        private readonly StackPanel _branchField = new() { Spacing = 4 };
        private readonly TextBox _revision = Box("Commit", "sha, tag or HEAD~2");
        private readonly TextBox _newBranch = Box("New branch from it (optional)", "feature/name");
        private readonly TextBlock _location = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Button _choose = new() { Content = "Choose" };
        private readonly TextBlock _error = SettingsRows.ErrorText();

        private OperationFormDialog? _dialog;
        private string _parent = "";
        private string _proposed = "";
        private string? _folderProblem;
        private int _folderTurn;
        private bool _picking;

        public Form(WorktreeDialogRequest request)
        {
            _request = request;
            Name = Box("Folder name", "repo-branch");
            _error.Visibility = Visibility.Collapsed;
            _error.MaxWidth = 380;
            foreach (string branch in request.Branches)
                _branch.Items.Add(DisplayText.Sanitize(CheckedOut(branch) is { } other ? $"{branch} (in {other})" : branch));
            AutomationProperties.SetName(_mode, "Start from");
            AutomationProperties.SetName(_branch, "Branch");
            AutomationProperties.SetName(_choose, "Choose the location");
            Prefill();
        }

        /// <summary>The folder name box: focused when the form opens.</summary>
        public TextBox Name { get; }

        /// <summary>The checked write, once the submit passed.</summary>
        public WorktreeAdd? Result { get; private set; }

        private bool IsBranchMode => _mode.SelectedIndex != 1;

        private string? SelectedBranch =>
            _branch.SelectedIndex >= 0 && _branch.SelectedIndex < _request.Branches.Count
                ? _request.Branches[_branch.SelectedIndex]
                : null;

        private string? TrimmedNewBranch => _newBranch.Text.Trim() is { Length: > 0 } text ? text : null;

        public UIElement[] Fields()
        {
            _branchField.Children.Add(_request.Branches.Count == 0 ? _noBranch : _branch);
            var location = new Grid { ColumnSpacing = 8 };
            location.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            location.Children.Add(_location);
            Grid.SetColumn(_choose, 1);
            location.Children.Add(_choose);
            var locationField = new StackPanel { Spacing = 4 };
            locationField.Children.Add(new TextBlock { Text = "Location", FontSize = 12, Opacity = 0.7 });
            locationField.Children.Add(location);
            return [_mode, _branchField, _revision, _newBranch, locationField, Name, _error];
        }

        /// <summary>A start, a location and a folder name, and no folder problem known (the Mac's canSubmit).</summary>
        public bool CanSubmit()
        {
            bool hasStart = IsBranchMode ? SelectedBranch is not null : _revision.Text.Trim().Length > 0;
            return hasStart && _parent.Length > 0 && Name.Text.Trim().Length > 0 && _folderProblem is null;
        }

        /// <summary>From now: Enter in each box presses Add Worktree, a change refreshes it, and the folder is checked as
        /// typed.</summary>
        public void Watch(OperationFormDialog dialog)
        {
            _dialog = dialog;
            dialog.Watch(_revision);
            dialog.Watch(_newBranch);
            _mode.SelectionChanged += (_, _) =>
            {
                ShowMode();
                ProposeName();
                dialog.Refresh();
            };
            _branch.SelectionChanged += (_, _) =>
            {
                ProposeName();
                dialog.Refresh();
            };
            _newBranch.TextChanged += (_, _) => ProposeName();
            Name.TextChanged += (_, _) => _ = CheckFolderAsTypedAsync();
            _choose.Click += (_, _) => _ = ChooseParentAsync();
            _ = CheckFolderAsTypedAsync();
        }

        /// <summary>Add Worktree (the Mac's submit): a branch checked out in a worktree needs a new branch; then the
        /// session checks it all off the UI thread. True when the write may run (<see cref="Result"/>); a problem shows
        /// under the fields and keeps the form open.</summary>
        public async Task<bool> SubmitAsync()
        {
            // A check still pending from typing must not clear the submit's problem (Prepare checks the folder again).
            ++_folderTurn;
            Show(null);
            string? newBranch = TrimmedNewBranch;
            if (IsBranchMode && newBranch is null && SelectedBranch is { } branch && CheckedOut(branch) is { } other)
            {
                Show($"{branch} is checked out in {other}: name a new branch to start from it.");
                return false;
            }

            WorktreeStart start = IsBranchMode
                ? new WorktreeStart.Branch(SelectedBranch ?? "")
                : new WorktreeStart.Revision(_revision.Text);
            (WorktreeAdd? add, string? problem) = await _request.Prepare(_parent, Name.Text.Trim(), start, newBranch);
            if (add is null)
            {
                Show(problem ?? "The repository could not be read.");
                return false;
            }

            Result = add;
            return true;
        }

        /// <summary>The start the menu asked for, else the first branch not checked out anywhere; the main worktree's
        /// parent folder (the tab's own parent before the worktrees are read).</summary>
        private void Prefill()
        {
            int Index(string? name) =>
                name is null ? -1 : _request.Branches.ToList().FindIndex(each => string.Equals(each, name, StringComparison.Ordinal));
            string? free = _request.Branches.FirstOrDefault(branch => CheckedOut(branch) is null)
                ?? _request.Branches.FirstOrDefault();
            switch (_request.Source)
            {
                case GitOperations.WorktreeSource.Branch named:
                    _mode.SelectedIndex = 0;
                    _branch.SelectedIndex = Index(named.Name);
                    break;
                case GitOperations.WorktreeSource.Commit commit:
                    _mode.SelectedIndex = 1;
                    _revision.Text = commit.Id;
                    _branch.SelectedIndex = Index(free);
                    break;
                default:
                    _mode.SelectedIndex = 0;
                    _branch.SelectedIndex = Index(free);
                    break;
            }

            string main = _request.Worktrees.FirstOrDefault(info => info.Worktree.IsMain)?.Path ?? _request.Folder;
            SetParent(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(main)) ?? "");
            ShowMode();
            ProposeName();
        }

        /// <summary>The fields of the start chosen: the branch picker, or the commit box; the new branch's caption.</summary>
        private void ShowMode()
        {
            _branchField.Visibility = IsBranchMode ? Visibility.Visible : Visibility.Collapsed;
            _revision.Visibility = IsBranchMode ? Visibility.Collapsed : Visibility.Visible;
            _newBranch.Header = IsBranchMode ? "New branch from it (optional)" : "New branch (optional, else detached)";
        }

        /// <summary><c>&lt;repo&gt;-&lt;branch&gt;</c> (or <c>-&lt;short sha&gt;</c>), with <c>/</c> made <c>-</c>, while
        /// the name is still the proposed one.</summary>
        private void ProposeName()
        {
            if (!string.Equals(Name.Text, _proposed, StringComparison.Ordinal))
                return;
            string repo = PathFlavor.Host.LastComponent(_request.Folder);
            string revision = _revision.Text.Trim();
            string start = TrimmedNewBranch
                ?? (IsBranchMode ? SelectedBranch ?? "" : revision[..Math.Min(7, revision.Length)]);
            _proposed = start.Length == 0
                ? repo + "-worktree"
                : repo + "-" + start.Replace("/", "-", StringComparison.Ordinal);
            // Set after _proposed: the change it raises checks the folder.
            Name.Text = _proposed;
        }

        /// <summary>Choose: the folder picker; the folder picked becomes the location (raw), checked again.</summary>
        private async Task ChooseParentAsync()
        {
            if (_picking)
                return;
            _picking = true;
            try
            {
                if (await _request.PickFolder() is { } folder)
                {
                    SetParent(folder);
                    _ = CheckFolderAsTypedAsync();
                }
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Add Worktree folder picker", error);
            }
            finally
            {
                _picking = false;
            }
        }

        private void SetParent(string parent)
        {
            // A drive root keeps its separator.
            _parent = Path.TrimEndingDirectorySeparator(parent);
            _location.Text = _parent.Length == 0 ? "No folder chosen" : DisplayText.Sanitize(KeyPaths.Abbreviated(_parent));
            _location.Opacity = _parent.Length == 0 ? 0.6 : 1;
            ToolTipService.SetToolTip(_location, _parent.Length == 0 ? null : DisplayText.Sanitize(_parent));
            _dialog?.Refresh();
        }

        /// <summary>The folder (location and name) checked once typing paused, off the UI thread; a newer change drops
        /// an older answer. Add Worktree stays off while a problem is known.</summary>
        private async Task CheckFolderAsTypedAsync()
        {
            int turn = ++_folderTurn;
            _folderProblem = null;
            Show(null);
            string name = Name.Text.Trim();
            if (_parent.Length == 0 || name.Length == 0)
                return;
            await Task.Delay(TypingPause);
            if (turn != _folderTurn)
                return;
            string? problem = await RepoTabSession.WorktreePathProblemAsync(_parent, name);
            if (turn != _folderTurn)
                return;
            _folderProblem = problem;
            Show(problem);
        }

        /// <summary>The problem line under the fields (sanitized); collapsed for none.</summary>
        private void Show(string? problem)
        {
            _error.Text = problem is null ? string.Empty : DisplayText.Sanitize(problem, 400);
            _error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            _dialog?.Refresh();
        }

        /// <summary>The worktree that has <paramref name="branch"/> checked out, by folder name; null for none.</summary>
        private string? CheckedOut(string branch) =>
            _request.Worktrees.FirstOrDefault(info =>
                string.Equals(info.Worktree.Branch, "refs/heads/" + branch, StringComparison.Ordinal))?.Name;

        private static TextBox Box(string header, string placeholder)
        {
            var box = new TextBox
            {
                Header = header,
                PlaceholderText = placeholder,
                // Follow-up #54: a folder name, a branch name or a revision, capped as the other name boxes are.
                MaxLength = OperationDialogs.NameMaxLength,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
            };
            AutomationProperties.SetName(box, header);
            return box;
        }
    }
}
