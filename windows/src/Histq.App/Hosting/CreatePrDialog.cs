// The Create Pull Request form (ported from App/GitHub/CreatePRView.swift at 76522de), opened from a branch's menu or a
// remote branch's (RefMenus.PullRequestEntry). Head and base are branches of the tab's hosting remote (the host opens a
// pull request only between branches it has); the head is the clicked branch (or, from another branch's menu, the
// checked-out branch, pushed first when the host lacks it or some of its commits), the base that other branch or the
// repository's default branch. The title starts as the head's name made readable, then becomes the commit's subject
// when the head has exactly one commit past the base (read with git from the remote-tracking branches, the commits the
// host compares), while the user has not typed one. The body starts as the repository's template (the default
// branch's, PullRequestTemplate with GitLab's Default.md alone), while it is empty. Reviewers, assignees and labels come
// from the API off the UI thread; a list the token may not read (403, 404) only leaves its reason. Create opens the
// pull request off the UI thread, then asks for the reviewers, labels and assignees; a refused create stays in the form
// with the host's reason. A follow-up that failed shows in a warning toast.
// Generate (AI; CreatePRView.swift 175-190 and 368-400 at ee39bcc, seam `pr-describe`) opens the result card over the
// form in the click's call with the pull request job: the base and the head as the remote-tracking refs the host
// compares (`refs/remotes/<remote>/<branch>`) and the template at the default branch's (else the base's); the session
// reads the last 50 commit messages, the branch diff and the template off the UI thread. Its Apply puts the answer's
// first line in the title and the rest in the description, as plain text. Create never runs while the card is open
// (the Mac's rule: Enter in a field that kept the focus must not create the pull request).
// Differences from the Mac:
// - A ContentDialog (OperationFormDialog: Cancel is Esc, Enter in the title presses Create, the button is off while the
//   create runs) in place of the in-window ModalCard; the description is a plain multi-line box with no Write / Preview
//   tabs (the Mac's local inline-markdown preview is not ported) and a fixed height; why Create is off shows as a line
//   under the fields (the Mac's button tooltip: a disabled WinUI button shows none).
// - On success the new pull request opens in panel 2 (RepoTabSession.SelectHosted) besides the lists' refresh; the Mac
//   only refreshes them (the head's badge then shows it).
// - Generate sits on the right of the description's own "Description" caption (the box's header is that caption, so
//   the button has a row of its own above the box). In place of the Mac's DEBUG `-HistqCreatePRSubmit`,
//   `-HistqPrRun stub` (task 10.6) reads and submits the shown form through the HISTQ_QA hook QaShown.
// - The Mac reads one template (the host's default) and has no template picker: neither has this form.
// Every host string shown (repository, remote, branch names, logins, labels, the host's error) goes through
// DisplayText.Sanitize; the body stays raw (the user's text, sent as typed). UI thread.
using Histq.App.AI;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Hosting;

/// <summary>What the form opens with (the Mac's <c>PullRequestForm</c>): branch names on the hosting remote; a null
/// <paramref name="Base"/> takes the default branch. Raw.</summary>
internal sealed record PullRequestForm(string Head, string? Base);

internal static class CreatePrDialog
{
    /// <summary>The description box's height: the Mac's editor at full height (96) under its "Description"
    /// header.</summary>
    private const double BodyHeight = 96 + 24;

    /// <summary>
    /// Shows the form for <paramref name="form"/> in <paramref name="root"/> at once (its lists and template load
    /// behind it); once a pull request was created the lists refresh, it opens in panel 2 (its dates in
    /// <paramref name="dateFormat"/>) and a follow-up that failed shows as a warning toast. Nothing while another dialog
    /// is up in the window. UI thread; never throws.
    /// </summary>
    public static async Task OpenAsync(XamlRoot? root, RepoTabSession session, PullRequestForm form, string? dateFormat)
    {
        if (root is null)
            return;
        try
        {
            var model = new Form(session, form);
            HostingKind kind = session.Hosting.Kind;
            var dialog = new OperationFormDialog(
                root,
                new DialogText($"Create a {kind.PullRequestNoun.ToLowerInvariant()}"),
                model.ActionText,
                model.CanSubmit,
                model.Title,
                model.Fields())
            {
                Check = model.SubmitAsync,
            };
            model.Watch(dialog);
#if HISTQ_QA
            bool opened = false;
            dialog.Opened += (_, _) => opened = true;
            QaShown = new QaForm(
                dialog, () => opened, () => model.QaDescription, () => model.QaTemplateRead, () => model.Result?.Number);
            bool created;
            try
            {
                created = await dialog.AskAsync();
            }
            finally
            {
                QaShown = null;
            }
#else
            bool created = await dialog.AskAsync();
#endif
            model.Close();
            if (!created || model.Result is not { } result)
                return;
            Finish(session, result, dateFormat);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Create pull request form", error);
        }
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun stub</c>, task 10.6): the form shown now, set as it is made and cleared once it
    /// closed; null otherwise. UI thread.</summary>
    internal static QaForm? QaShown { get; private set; }

    /// <summary>What the stub probe reads of the shown form: its dialog (Create through
    /// <c>OperationFormDialog.QaPressPrimary</c>), whether it opened, the description's text, whether the template's
    /// read ended, and the created pull request's number once Create went through.</summary>
    internal sealed record QaForm(
        OperationFormDialog Dialog, Func<bool> Opened, Func<string> Description, Func<bool> TemplateRead,
        Func<int?> Created);

#endif
    /// <summary>After a create (the Mac's success branch): the lists refresh, the pull request opens, and the
    /// follow-ups that failed show in one warning ("Created #12").</summary>
    private static void Finish(RepoTabSession session, Created result, string? dateFormat)
    {
        _ = session.Hosting.RefreshNow();
        session.SelectHosted(new HostedItem.PullRequest(result.Number), dateFormat);
        if (result.Problems.Count > 0)
        {
            string reference = result.Kind.Reference(new HostedItem.PullRequest(result.Number));
            session.WarnHosted($"Created {reference}", string.Join("; ", result.Problems));
        }
    }

    /// <summary>
    /// <c>feature/add-login_page</c> → "Add login page": the last path part, dashes and underscores as spaces (runs
    /// of spaces as one), the first letter capitalized (CreatePRView.humanized).
    /// </summary>
    internal static string Humanized(string branch)
    {
        string last = branch.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts ? parts[^1] : branch;
        string words = string.Join(' ', last.Replace('-', ' ').Replace('_', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words.Length == 0 ? words : words[..1].ToUpperInvariant() + words[1..];
    }

    /// <summary>A created pull request: its number, its host's kind, and the follow-ups that failed ("the reviewers
    /// were not requested: &lt;reason&gt;").</summary>
    private sealed record Created(int Number, HostingKind Kind, IReadOnlyList<string> Problems);

    /// <summary>The reviewers, assignees and labels picked, for the follow-ups.</summary>
    private sealed record Extras(IReadOnlyList<HostedUser> Reviewers, IReadOnlyList<HostedUser> Assignees, IReadOnlyList<string> Labels);

    /// <summary>A picker's list: its items once read, or why it is left out (<paramref name="Reason"/>); both null
    /// while loading.</summary>
    private sealed record Choice<T>(IReadOnlyList<T>? Items, string? Reason)
    {
        public static Choice<T> Loading { get; } = new(null, null);

        public static Choice<T> Failed(string reason) => new(null, reason);
    }

    /// <summary>The API's lists, read once when the form opens (CreatePRView.Choices).</summary>
    private sealed record Choices(Choice<HostedUser> Reviewers, Choice<HostedUser> Assignees, Choice<string> Labels);

    /// <summary>The form's fields and state. UI thread.</summary>
    private sealed class Form
    {
        private readonly RepoTabSession _session;
        private readonly PullRequestForm _form;
        private readonly (IHostingProvider Client, HostedRepository Repository, string Remote)? _api;
        private readonly HostingKind _kind;
        private readonly CancellationTokenSource _closing = new();

        /// <summary>The hosting remote's branches by their names there, sorted; the pickers' items.</summary>
        private readonly List<string> _branches;

        private readonly ComboBox _base = new() { Header = "Base", PlaceholderText = "Base", MinWidth = 200 };
        private readonly ComboBox _head = new() { Header = "Head (compare)", PlaceholderText = "Head", MinWidth = 200 };
        private readonly TextBox _body = new()
        {
            PlaceholderText = "Describe the change (markdown)",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = BodyHeight,
            IsSpellCheckEnabled = true,
        };
        private readonly ToggleSwitch _draft = new() { OnContent = null, OffContent = null, MinWidth = 0 };
        private readonly Picker _reviewers = new("Reviewers");
        private readonly Picker _assignees = new("Assignees");
        private readonly Picker _labels = new("Labels");
        private readonly TextBlock _error = SettingsRows.ErrorText();

        private OperationFormDialog? _dialog;

        /// <summary>Generate (AI): off with <see cref="GenerateUnavailable"/>'s reason.</summary>
        private readonly AIHookButton _generate;

        /// <summary>The repository's default branch once read (the template's ref); null before, or when it could not
        /// be read.</summary>
        private string? _defaultBranch;

        /// <summary>Generate opened a result card over this form (closed with the form).</summary>
        private bool _openedAI;

        /// <summary>Why Create is off (<see cref="UpdateHelp"/>), under the fields.</summary>
        private readonly TextBlock _help = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };

        /// <summary>The user picked a base: the default branch, once read, no longer replaces it.</summary>
        private bool _baseTouched;

        /// <summary>The title as the form last proposed it: replaced when the head or base changes, until the user
        /// types one.</summary>
        private string _proposedTitle = "";

        /// <summary>The newest title proposal: an older one's commit read is dropped.</summary>
        private int _titleTurn;

        /// <summary>Set while the form sets a picker itself (its change is not the user's).</summary>
        private bool _settingPickers;

        private Choices _choices = new(Choice<HostedUser>.Loading, Choice<HostedUser>.Loading, Choice<string>.Loading);

#if HISTQ_QA
        /// <summary>The default branch's and the template's read (<see cref="LoadTemplateAsync"/>), for the probe.</summary>
        private Task? _templateRead;

        /// <summary>The description box's text now (QA: compared, never written to a probe file).</summary>
        internal string QaDescription => _body.Text;

        /// <summary>The template's read ended (filled or not).</summary>
        internal bool QaTemplateRead => _templateRead?.IsCompleted == true;
#endif

        public Form(RepoTabSession session, PullRequestForm form)
        {
            _session = session;
            _form = form;
            _api = session.Hosting.Api;
            _kind = session.Hosting.Kind;
            _branches = _api is { Remote: var remote }
                ? [.. (session.ShownRefs?.RemoteBranches ?? [])
                    .Where(branch => string.Equals(branch.Remote, remote, StringComparison.Ordinal))
                    .Select(CheckoutFlow.LocalName)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)]
                : [];
            // A head the refs do not list yet (pushed just now) still shows as picked.
            if (form.Head.Length > 0 && !_branches.Contains(form.Head, StringComparer.Ordinal))
                _branches.Add(form.Head);
            foreach (string branch in _branches)
            {
                _base.Items.Add(DisplayText.Sanitize(branch));
                _head.Items.Add(DisplayText.Sanitize(branch));
            }

            Title = new TextBox
            {
                Header = "Title",
                PlaceholderText = "Title",
                IsSpellCheckEnabled = true,
                IsTextPredictionEnabled = false,
            };
            AutomationProperties.SetName(Title, "Title");
            AutomationProperties.SetName(_base, "Base");
            AutomationProperties.SetName(_head, "Head");
            AutomationProperties.SetName(_body, "Description");
            AutomationProperties.SetName(_draft, "Draft");
            ScrollViewer.SetVerticalScrollBarVisibility(_body, ScrollBarVisibility.Auto);
            _generate = new AIHookButton(
                "Generate", "Write the title and description with AI", "pr-describe", Generate,
                AIHookButton.SparklesGlyph, small: true);
            _error.Visibility = Visibility.Collapsed;
            _error.MaxWidth = 480;
            Prefill();
            _generate.Unavailable = GenerateUnavailable();
        }

        /// <summary>The title box: focused when the form opens; Enter in it presses Create.</summary>
        public TextBox Title { get; }

        /// <summary>The created pull request, once Create went through.</summary>
        public Created? Result { get; private set; }

        /// <summary>"Create Draft" with the draft switch on, else "Create Pull Request" ("Create Merge Request").</summary>
        public string ActionText => _draft.IsOn ? "Create Draft" : "Create " + Capitalized(_kind.PullRequestNoun);

        private string HeadName => Selected(_head);

        private string BaseName => Selected(_base);

        private string TrimmedTitle => Title.Text.Trim();

        public UIElement[] Fields()
        {
            var subtitle = new TextBlock
            {
                Text = DisplayText.Sanitize(_api is { } api
                    ? $"On {api.Repository.FullName}, from branches of {api.Remote}."
                    : "No account is connected for this tab."),
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 480,
            };
            var branches = new Grid { ColumnSpacing = 8 };
            branches.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            branches.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            branches.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var arrow = new TextBlock
            {
                Text = "←",
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 6),
            };
            AutomationProperties.SetAccessibilityView(arrow, AccessibilityView.Raw);
            branches.Children.Add(_base);
            Grid.SetColumn(arrow, 1);
            branches.Children.Add(arrow);
            Grid.SetColumn(_head, 2);
            branches.Children.Add(_head);

            // The description's caption with Generate on its right, then the box.
            var bodyHeader = new Grid { ColumnSpacing = 8 };
            bodyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bodyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bodyHeader.Children.Add(new TextBlock { Text = "Description", VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(_generate, 1);
            bodyHeader.Children.Add(_generate);
            var body = new StackPanel { Spacing = 4 };
            body.Children.Add(bodyHeader);
            body.Children.Add(_body);

            var fields = new List<UIElement> { subtitle, branches, Title, body };
            if (_session.Hosting.Offers(HostingCapabilities.Draft))
            {
                var draft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                draft.Children.Add(new TextBlock { Text = "Draft", VerticalAlignment = VerticalAlignment.Center });
                draft.Children.Add(_draft);
                draft.Children.Add(new TextBlock
                {
                    Text = "Create as a draft",
                    Opacity = 0.7,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                fields.Add(draft);
            }

            var pickers = new StackPanel { Spacing = 10 };
            if (_session.Hosting.Offers(HostingCapabilities.ReviewRequests))
                pickers.Children.Add(_reviewers.Row);
            if (_session.Hosting.Offers(HostingCapabilities.Assignees))
                pickers.Children.Add(_assignees.Row);
            if (_session.Hosting.Offers(HostingCapabilities.Labels))
                pickers.Children.Add(_labels.Row);
            if (pickers.Children.Count > 0)
                fields.Add(pickers);
            fields.Add(_help);
            fields.Add(_error);
            return [.. fields];
        }

        /// <summary>A connected account, a head and a base that differ, and a title (CreatePRView.canSubmit).</summary>
        public bool CanSubmit() =>
            _api is not null && HeadName.Length > 0 && BaseName.Length > 0
            && !string.Equals(HeadName, BaseName, StringComparison.Ordinal) && TrimmedTitle.Length > 0;

        /// <summary>From now: the pickers, the draft switch and the title refresh Create; the template, the default
        /// branch and the lists load off the UI thread; the title is proposed.</summary>
        public void Watch(OperationFormDialog dialog)
        {
            _dialog = dialog;
            _base.SelectionChanged += (_, _) =>
            {
                if (!_settingPickers)
                    _baseTouched = true;
                PickersChanged();
            };
            _head.SelectionChanged += (_, _) => PickersChanged();
            _draft.Toggled += (_, _) =>
            {
                dialog.PrimaryButtonText = ActionText;
                Refresh();
            };
            Title.TextChanged += (_, _) => UpdateHelp();
            UpdateHelp();
            _reviewers.Changed += Refresh;
            _assignees.Changed += Refresh;
            _labels.Changed += Refresh;
#if HISTQ_QA
            _templateRead = LoadTemplateAsync();
#else
            _ = LoadTemplateAsync();
#endif
            _ = LoadChoicesAsync();
            _ = ProposeTitleAsync();
        }

        /// <summary>The form closed: a load still on its way is dropped, and a result card over it closes.</summary>
        public void Close()
        {
            if (!_closing.IsCancellationRequested)
                _closing.Cancel();
            // Only a card this form opened: a refused open (another dialog held the window) leaves another's card.
            if (_openedAI && _session.AIResultRun is not null)
                _session.CloseAI();
        }

        /// <summary>
        /// Create (CreatePRView.submit): the pull request is created off the UI thread, then its reviewers, labels and
        /// assignees. True once created (<see cref="Result"/>: the form closes); a refused create keeps the form open
        /// with "&lt;host&gt; did not create it: &lt;reason&gt;". A create that ends after Cancel still refreshes the
        /// lists.
        /// </summary>
        public async Task<bool> SubmitAsync()
        {
            // Never while the AI card is over the form: Enter in a field that kept the focus must not create it.
            if (_session.AIResultRun is not null || !CanSubmit() || _api is not { } api)
                return false;
            Show(null);
            string body = _body.Text.Trim();
            var request = new NewPullRequest(TrimmedTitle, HeadName, BaseName, body.Length == 0 ? null : body, _draft.IsOn);
            var extras = new Extras(
                _reviewers.Picked(_choices.Reviewers.Items),
                _assignees.Picked(_choices.Assignees.Items),
                _labels.Picked(_choices.Labels.Items));
            (Created? created, Exception? failure) = await Task.Run(() => CreateAsync(request, extras, api.Client, api.Repository));
            if (created is null)
            {
                HostingKind kind = api.Client.Kind;
                Show($"{HostingStore.KindName(kind)} did not create it: "
                    + PullRequestPage.Message(failure ?? new InvalidOperationException("Unknown failure."), kind));
                return false;
            }

            Result = created;
            if (_closing.IsCancellationRequested)
                _ = _session.Hosting.RefreshNow();
            return true;
        }

        /// <summary>The menu's head, and its base or (until the default branch is read) <c>main</c>, <c>master</c>, or
        /// the first other branch (CreatePRView.prefill).</summary>
        private void Prefill()
        {
            List<string> others = [.. _branches.Where(branch => !string.Equals(branch, _form.Head, StringComparison.Ordinal))];
            string @base = _form.Base
                ?? new[] { "main", "master" }.FirstOrDefault(name => others.Contains(name, StringComparer.Ordinal))
                ?? others.FirstOrDefault()
                ?? "";
            _settingPickers = true;
            _head.SelectedIndex = IndexOf(_form.Head);
            _base.SelectedIndex = IndexOf(@base);
            _settingPickers = false;
            _baseTouched = _form.Base is not null;
        }

        /// <summary>A new head or base proposes a new title; Create and Generate follow.</summary>
        private void PickersChanged()
        {
            _ = ProposeTitleAsync();
            Refresh();
        }

        /// <summary>Why Generate can't run now (CreatePRView.generateUnavailable at ee39bcc); null when it can.</summary>
        private string? GenerateUnavailable()
        {
            if (HeadName.Length == 0 || BaseName.Length == 0)
                return "Pick a head and a base branch.";
            if (string.Equals(HeadName, BaseName, StringComparison.Ordinal))
                return "The head and the base are the same branch.";
            return null;
        }

        /// <summary>
        /// Generate's click (CreatePRView.generate at ee39bcc): the result card opens over the form in this call with the
        /// pull request job (the base and the head as the hosting remote's tracking refs, the template at the default
        /// branch's, else the base's). Apply puts the answer's first line in the title and the rest in the description,
        /// as plain text; nothing once the form closed.
        /// </summary>
        private void Generate()
        {
            if (GenerateUnavailable() is not null || _api is not { Remote: var remote } || _dialog is not { } dialog
                || dialog.XamlRoot is not { } root || _closing.IsCancellationRequested)
            {
                return;
            }

            string baseRef = $"refs/remotes/{remote}/{BaseName}";
            string templateRef = _defaultBranch is { } branch ? $"refs/remotes/{remote}/{branch}" : baseRef;
            var job = new AIJob.PullRequest(baseRef, $"refs/remotes/{remote}/{HeadName}", templateRef, _kind);
            _openedAI = true;
            _session.StartAI(job, root, answer =>
            {
                if (_closing.IsCancellationRequested)
                    return;
                (string title, string description) = AIJob.MessageParts(answer);
                Title.Text = title;
                _body.Text = description;
                Refresh();
            }, dialog);
        }

        /// <summary>The head's name made readable, then (when the head has exactly one commit past the base, read off
        /// the UI thread) that commit's subject, as long as the title is still the proposed one
        /// (CreatePRView.proposeTitle).</summary>
        private async Task ProposeTitleAsync()
        {
            int turn = ++_titleTurn;
            string head = HeadName, @base = BaseName;
            string humanized = Humanized(head);
            if (string.Equals(Title.Text, _proposedTitle, StringComparison.Ordinal))
                Title.Text = humanized;
            _proposedTitle = humanized;
            if (_api is not { Remote: var remote } || head.Length == 0 || @base.Length == 0
                || string.Equals(head, @base, StringComparison.Ordinal))
            {
                return;
            }

            IReadOnlyList<string>? subjects = await _session.CommitSubjectsAsync(
                $"refs/remotes/{remote}/{@base}", $"refs/remotes/{remote}/{head}", 2);
            if (turn != _titleTurn || _closing.IsCancellationRequested || subjects is not { Count: 1 }
                || !string.Equals(Title.Text, _proposedTitle, StringComparison.Ordinal))
            {
                return;
            }

            _proposedTitle = subjects[0];
            Title.Text = subjects[0];
        }

        /// <summary>The default branch (the base, while the user has not picked one), then the template read from it,
        /// without waiting for the pickers' lists (CreatePRView.loadTemplate and fillTemplate).</summary>
        private async Task LoadTemplateAsync()
        {
            if (_api is not { } api)
                return;
            CancellationToken ct = _closing.Token;
            string? defaultBranch = await Task.Run(async () =>
            {
                try
                {
                    return (await api.Client.RepositoryInfoAsync(api.Repository, ct).ConfigureAwait(false)).DefaultBranch;
                }
                catch (Exception)
                {
                    // As the Mac's `try?`: without the default branch the base stays and the template is read from it.
                    return null;
                }
            }, CancellationToken.None);
            if (ct.IsCancellationRequested)
                return;
            _defaultBranch = defaultBranch;
            if (!_baseTouched && defaultBranch is { } found && _branches.Contains(found, StringComparer.Ordinal)
                && !string.Equals(found, HeadName, StringComparison.Ordinal))
            {
                _settingPickers = true;
                _base.SelectedIndex = IndexOf(found);
                _settingPickers = false;
            }

            string? branch = defaultBranch ?? (BaseName.Length == 0 ? null : BaseName);
            if (branch is null)
                return;
            string? template = await _session.PullRequestTemplateAsync($"refs/remotes/{api.Remote}/{branch}", _kind);
            if (template is null || ct.IsCancellationRequested || _body.Text.Length > 0)
                return;
            _body.Text = template;
        }

        /// <summary>The collaborators (reviewers, without the token's own user), the assignable users and the labels,
        /// all at once off the UI thread; each picker shows its loading line until they are in
        /// (CreatePRView.loadChoices).</summary>
        private async Task LoadChoicesAsync()
        {
            if (_api is not { } api)
            {
                const string reason = "No account is connected.";
                SetChoices(new Choices(Choice<HostedUser>.Failed(reason), Choice<HostedUser>.Failed(reason),
                    Choice<string>.Failed(reason)));
                return;
            }

            CancellationToken ct = _closing.Token;
            Choices loaded = await Task.Run(() => FetchChoicesAsync(api.Client, api.Repository, ct), CancellationToken.None);
            if (!ct.IsCancellationRequested)
                SetChoices(loaded);
        }

        private void SetChoices(Choices choices)
        {
            _choices = choices;
            _reviewers.Show(Logins(choices.Reviewers));
            _assignees.Show(Logins(choices.Assignees));
            _labels.Show(choices.Labels);
            Refresh();
        }

        /// <summary>Create's state, then why it is off, and Generate's.</summary>
        private void Refresh()
        {
            _dialog?.Refresh();
            UpdateHelp();
            _generate.Unavailable = GenerateUnavailable();
        }

        /// <summary>Why Create is off (CreatePRView.submitHelp), as a line under the fields: the Mac's button tooltip,
        /// which a disabled WinUI button never shows; collapsed when it can run.</summary>
        private void UpdateHelp()
        {
            string? help = _api is null ? "No account is connected for this tab."
                : HeadName.Length > 0 && string.Equals(HeadName, BaseName, StringComparison.Ordinal)
                    ? "The head and the base are the same branch."
                    : TrimmedTitle.Length == 0
                        ? $"A {_kind.PullRequestNoun.ToLowerInvariant()} needs a title."
                        : null;
            _help.Text = help ?? string.Empty;
            _help.Visibility = help is null ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>The problem line under the fields (sanitized); collapsed for none.</summary>
        private void Show(string? problem)
        {
            _error.Text = problem is null ? string.Empty : DisplayText.Sanitize(problem, 400);
            _error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private string Selected(ComboBox box) =>
            box.SelectedIndex >= 0 && box.SelectedIndex < _branches.Count ? _branches[box.SelectedIndex] : "";

        private int IndexOf(string branch) => _branches.FindIndex(each => string.Equals(each, branch, StringComparison.Ordinal));

        private static Choice<string> Logins(Choice<HostedUser> users) =>
            new(users.Items?.Select(user => user.Login).ToList(), users.Reason);
    }

    /// <summary>
    /// The pickers' lists (CreatePRView.fetchChoices): the token's user, the collaborators, the assignable users and the
    /// labels at once. GitLab's collaborators are its assignable users (the same request): read once for both; the
    /// reviewers leave out the token's own user. Never throws.
    /// </summary>
    private static async Task<Choices> FetchChoicesAsync(IHostingProvider client, HostedRepository repo, CancellationToken ct)
    {
        bool shared = client.Kind == HostingKind.GitLab;
        Task<HostedUser?> me = CurrentUserAsync(client, ct);
        Task<Choice<HostedUser>> collaborators = shared
            ? Task.FromResult(Choice<HostedUser>.Loading)
            : ChoiceAsync(client.Kind, () => client.CollaboratorsAsync(repo, ct));
        Task<Choice<HostedUser>> assignable = ChoiceAsync(client.Kind, () => client.AssignableUsersAsync(repo, ct));
        Task<Choice<string>> labels = ChoiceAsync<string>(client.Kind, async () =>
            [.. (await client.LabelsAsync(repo, ct).ConfigureAwait(false)).Select(label => label.Name)]);
        await Task.WhenAll(me, collaborators, assignable, labels).ConfigureAwait(false);
        Choice<HostedUser> reviewers = shared ? assignable.Result : collaborators.Result;
        string? login = me.Result?.Login;
        Choice<HostedUser> others = reviewers.Items is { } users
            ? new Choice<HostedUser>([.. users.Where(user => !string.Equals(user.Login, login, StringComparison.Ordinal))], null)
            : reviewers;
        return new Choices(others, assignable.Result, labels.Result);
    }

    private static async Task<HostedUser?> CurrentUserAsync(IHostingProvider client, CancellationToken ct)
    {
        try
        {
            return await client.CurrentUserAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // As the Mac's `try?`: the reviewers then keep the token's own user.
            return null;
        }
    }

    /// <summary>A list, or why it is left out: a 403 or 404 means this token may not read it, which is not an error of
    /// the form ("Not available to this account."); another failure gives the host's reason
    /// (CreatePRView.choice).</summary>
    private static async Task<Choice<T>> ChoiceAsync<T>(HostingKind kind, Func<Task<IReadOnlyList<T>>> read)
    {
        try
        {
            return new Choice<T>(await read().ConfigureAwait(false), null);
        }
        catch (HostingError error) when (error.Kind is HostingErrorKind.Forbidden or HostingErrorKind.NotFound)
        {
            return Choice<T>.Failed("Not available to this account.");
        }
        catch (Exception error)
        {
            return Choice<T>.Failed(PullRequestPage.Message(error, kind));
        }
    }

    /// <summary>
    /// Creates the pull request, then asks for its reviewers, labels and assignees (CreatePRView.create): the created
    /// one with the follow-ups that failed, or the create's failure. Off the UI thread; never throws, never cancelled
    /// once started (a create the host accepted is kept).
    /// </summary>
    private static async Task<(Created? Created, Exception? Failure)> CreateAsync(
        NewPullRequest request, Extras extras, IHostingProvider client, HostedRepository repo)
    {
        HostedPullRequest pull;
        try
        {
            pull = await client.CreatePullRequestAsync(request, repo).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            return (null, error);
        }

        var problems = new List<string>();
        async Task FollowUp(string what, Func<Task> body)
        {
            try
            {
                await body().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                problems.Add($"{what}: {PullRequestPage.Message(error, client.Kind)}");
            }
        }

        var item = new HostedItem.PullRequest(pull.Number);
        if (extras.Reviewers.Count > 0)
            await FollowUp("the reviewers were not requested", () => client.RequestReviewersAsync(extras.Reviewers, pull.Number, repo)).ConfigureAwait(false);
        if (extras.Labels.Count > 0)
            await FollowUp("the labels were not added", () => client.AddLabelsAsync(extras.Labels, item, repo)).ConfigureAwait(false);
        if (extras.Assignees.Count > 0)
            await FollowUp("the assignees were not added", () => client.AddAssigneesAsync(extras.Assignees, item, repo)).ConfigureAwait(false);
        return (new Created(pull.Number, client.Kind, problems), null);
    }

    /// <summary>"Pull request" → "Pull Request": each word's first letter in upper case (Swift's
    /// <c>capitalized</c>).</summary>
    internal static string Capitalized(string text) =>
        string.Join(' ', text.Split(' ').Select(word => word.Length == 0 ? word : word[..1].ToUpperInvariant() + word[1..].ToLowerInvariant()));

    /// <summary>
    /// A row of choices the API gave (CreatePRView.multiPicker): the title, then a loading line, the reason a list is
    /// left out, "None on this repository", or the picked ones ("None") and an Edit menu that checks and unchecks them.
    /// UI thread.
    /// </summary>
    private sealed class Picker
    {
        private readonly string _title;
        private readonly TextBlock _summary = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        private readonly DropDownButton _edit = new() { Content = "Edit", Visibility = Visibility.Collapsed };
        private readonly SortedSet<string> _picked = new(StringComparer.Ordinal);

        public Picker(string title)
        {
            _title = title;
            Row = new Grid { ColumnSpacing = 8, MinHeight = 24 };
            Row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            Row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Row.Children.Add(new TextBlock { Text = title, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(_summary, 1);
            Row.Children.Add(_summary);
            Grid.SetColumn(_edit, 2);
            Row.Children.Add(_edit);
            AutomationProperties.SetName(_edit, "Edit " + title.ToLowerInvariant());
            Show(Choice<string>.Loading);
        }

        public Grid Row { get; }

        /// <summary>The picked items changed.</summary>
        public event Action? Changed;

        /// <summary>Shows <paramref name="list"/>: its loading line, its reason, or its items in the Edit menu.</summary>
        public void Show(Choice<string> list)
        {
            _summary.FontSize = 14;
            _summary.Opacity = 0.7;
            _summary.TextWrapping = TextWrapping.NoWrap;
            _summary.MaxLines = 1;
            _edit.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(_summary, null);
            _summary.ClearValue(AutomationProperties.NameProperty);
            if (list.Items is not { } items)
            {
                _summary.Text = list.Reason is { } reason ? DisplayText.Sanitize(reason, 300) : "Loading…";
                if (list.Reason is not null)
                {
                    _summary.FontSize = 12;
                    _summary.TextWrapping = TextWrapping.Wrap;
                    _summary.MaxLines = 2;
                    ToolTipService.SetToolTip(_summary, _summary.Text);
                }

                AutomationProperties.SetName(_summary, list.Reason is null ? _title + ": Loading" : _summary.Text);
                return;
            }

            if (items.Count == 0)
            {
                _summary.FontSize = 12;
                _summary.Text = "None on this repository";
                return;
            }

            var menu = new MenuFlyout();
            foreach (string item in items.Distinct(StringComparer.Ordinal))
            {
                var toggle = new ToggleMenuFlyoutItem { Text = DisplayText.Sanitize(item), IsChecked = _picked.Contains(item) };
                toggle.Click += (_, _) =>
                {
                    if (toggle.IsChecked)
                        _picked.Add(item);
                    else
                        _picked.Remove(item);
                    ShowPicked();
                    Changed?.Invoke();
                };
                menu.Items.Add(toggle);
            }

            _edit.Flyout = menu;
            _edit.Visibility = Visibility.Visible;
            ShowPicked();
        }

        /// <summary>The picked users of <paramref name="users"/> (by login, sorted), for the follow-ups.</summary>
        public IReadOnlyList<HostedUser> Picked(IReadOnlyList<HostedUser>? users) =>
            [.. _picked.Select(login => users?.FirstOrDefault(user => string.Equals(user.Login, login, StringComparison.Ordinal)))
                .OfType<HostedUser>()];

        /// <summary>The picked labels of <paramref name="labels"/>, sorted.</summary>
        public IReadOnlyList<string> Picked(IReadOnlyList<string>? labels) =>
            [.. _picked.Where(label => labels?.Contains(label, StringComparer.Ordinal) == true)];

        private void ShowPicked()
        {
            string joined = string.Join(", ", _picked);
            _summary.Text = _picked.Count == 0 ? "None" : DisplayText.Sanitize(joined);
            _summary.Opacity = _picked.Count == 0 ? 0.7 : 1;
            ToolTipService.SetToolTip(_summary, _picked.Count == 0 ? null : DisplayText.Sanitize(joined));
        }
    }
}
