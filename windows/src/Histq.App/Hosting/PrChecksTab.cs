// The Checks tab of an open pull request: the head commit's check runs under a summary line. Ported from
// PRDetailView.swift at 76522de (PRChecksTab 6924, PRCheckRow 6967). Differences from the Mac:
// - The runs are what the host reads as check runs (GitHub's check-runs of the head commit; other hosts map their
//   pipelines and statuses into them in their phases); GitHub's older commit statuses are not read, as on the Mac.
// - A run's open button takes its details page only when it is an absolute https URL without userinfo, on any host (a
//   CI provider's page may be elsewhere); the Mac opens http too. The button is disabled when the run has no such URL
//   (the Mac's does nothing then).
// - The icons are Segoe Fluent glyphs in the Mac's tones: a gold clock while a run is unfinished (circle.dotted), a red
//   cross, a green check, a gray minus for any other conclusion.
// Every host string (name, status, conclusion) goes through DisplayText.Sanitize. UI thread.
using System.Globalization;
using Histq.App.Repo;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Hosting;

/// <summary>
/// The Checks of the tab's open pull request (PRChecksTab): <see cref="Show"/> with its detail at every refresh of the
/// view while the tab is selected; the rows are made again only when the checks part or the host changed. UI thread.
/// </summary>
internal sealed class PrChecksTab
{
    /// <summary>The tab's icon (checkmark.seal).</summary>
    internal const string ChecksGlyph = "";

    private const string PendingGlyph = "";
    private const string FailureGlyph = "";
    private const string SuccessGlyph = "";
    private const string NeutralGlyph = "";
    private const string OpenGlyph = "";

    /// <summary>A run's row: the sidebar's row height.</summary>
    private const double RowHeight = 28;

    /// <summary>The conclusions counted as failed (ChecksStates' and PRCheckRow.isFailure's).</summary>
    private static readonly HashSet<string> s_failed =
        new(["failure", "timed_out", "cancelled", "action_required", "startup_failure"], StringComparer.Ordinal);

    private readonly RepoTabSession _session;
    private readonly PrPartCard _card;
    private readonly TextBlock _summary;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _rows;
    private readonly Brush _clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private readonly Brush _hover = PaletteResources.Brush("HoverFillBrush");

    private Loadable<IReadOnlyList<HostedCheckRun>>? _shown;
    private HostingKind _shownKind;

    public PrChecksTab(RepoTabSession session)
    {
        _session = session;
        _summary = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.6,
            Margin = new Thickness(8, 2, 8, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        _rows = new StackPanel { Spacing = 2 };
        AutomationProperties.SetName(_rows, "Checks");
        _scroll = new ScrollViewer
        {
            Content = _rows,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var content = new Grid { RowSpacing = 4 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(_summary);
        Grid.SetRow(_scroll, 1);
        content.Children.Add(_scroll);
        _card = new PrPartCard(ChecksGlyph, content);
    }

    public FrameworkElement Element => _card.Element;

    /// <summary>Shows <paramref name="detail"/>'s check runs: the summary and the rows, the part's spinner while it
    /// loads, or why it is not there (the host's failure, or "Not loaded.").</summary>
    public void Show(PullRequestDetail detail)
    {
        Loadable<IReadOnlyList<HostedCheckRun>> checks = detail.Checks;
        HostingKind kind = _session.Hosting.Kind;
        if (ReferenceEquals(checks, _shown) && kind == _shownKind)
            return;
        _shown = checks;
        _shownKind = kind;
        string title = PrTab.Checks.Title();
        _rows.Children.Clear();
        switch (checks.State)
        {
            case LoadableState.Loaded when checks.Value is { } runs:
                _summary.Text = Summary(runs);
                string host = HostingStore.KindName(kind);
                foreach (HostedCheckRun run in runs)
                    _rows.Children.Add(Row(run, host));
                _card.ShowLoaded(title, runs.Count);
                break;
            case LoadableState.Failed:
                _card.ShowNotice(title, DisplayText.Sanitize(checks.Message));
                break;
            case LoadableState.Loading:
                _card.ShowLoading(title);
                break;
            default:
                _card.ShowNotice(title, "Not loaded.");
                break;
        }
    }

    /// <summary>Another pull request opens: its checks are shown anew, from the top.</summary>
    public void Reset()
    {
        _shown = null;
        _rows.Children.Clear();
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>The view is dropped: the rows go.</summary>
    public void Release()
    {
        Reset();
        _card.Release();
    }

    private static string Summary(IReadOnlyList<HostedCheckRun> runs) => ChecksStates.From(runs) switch
    {
        null => "No checks ran on the head commit.",
        ChecksState.Success => "All checks passed.",
        ChecksState.Failure => "Some checks failed.",
        _ => "Some checks are still running.",
    };

    /// <summary>A run's row (PRCheckRow): its state icon, name, "success · 4m 0s" (or its status while unfinished), and
    /// the button that opens its details page; a capsule hover fill.</summary>
    private Grid Row(HostedCheckRun run, string host)
    {
        string name = DisplayText.Sanitize(run.Name);
        string detail = DisplayText.Sanitize(Detail(run));
        (string glyph, Brush? tone) = State(run);

        var row = new Grid
        {
            ColumnSpacing = 8,
            MinHeight = RowHeight,
            Padding = new Thickness(8, 0, 4, 0),
            CornerRadius = new CornerRadius(RowHeight / 2),
            Background = _clear,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        if (tone is null)
            icon.Opacity = 0.6;
        else
            icon.Foreground = tone;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);

        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        ToolTipService.SetToolTip(nameText, name);
        Grid.SetColumn(nameText, 1);
        row.Children.Add(nameText);

        var detailText = new TextBlock
        {
            Text = detail,
            FontSize = 11,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(detailText, 2);
        row.Children.Add(detailText);

        Button open = PrUi.IconButton(OpenGlyph, $"Open this check on {host}", $"Open {name} on {host}", size: 13);
        string? url = DetailsUrl(run.HtmlURL);
        open.IsEnabled = url is not null;
        open.Click += (_, _) => BrowserLaunch.Open(url);
        Grid.SetColumn(open, 3);
        row.Children.Add(open);

        row.PointerEntered += (_, _) => row.Background = _hover;
        PointerEventHandler leave = (_, _) => row.Background = _clear;
        row.PointerExited += leave;
        row.PointerCanceled += leave;
        row.PointerCaptureLost += leave;
        return row;
    }

    /// <summary>A run's details page when it is an absolute https URL without userinfo, on any host; null
    /// otherwise.</summary>
    private static string? DetailsUrl(string? text) =>
        WebLink.WebUri(text) is { } uri && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            ? uri.AbsoluteUri
            : null;

    /// <summary>The run's icon and tone: unfinished gold, failed red, passed green, any other conclusion gray (null:
    /// the secondary opacity).</summary>
    private static (string Glyph, Brush? Tone) State(HostedCheckRun run)
    {
        if (!string.Equals(run.Status, "completed", StringComparison.Ordinal))
            return (PendingGlyph, new SolidColorBrush(PaletteResources.Color("ConflictToneColor")));
        if (s_failed.Contains(run.Conclusion ?? ""))
            return (FailureGlyph, PaletteResources.Brush("DiffRemovedSignBrush"));
        return string.Equals(run.Conclusion, "success", StringComparison.Ordinal)
            ? (SuccessGlyph, PaletteResources.Brush("DiffAddedSignBrush"))
            : (NeutralGlyph, null);
    }

    /// <summary>"success · 4m 0s", "in progress", "queued": the status while unfinished, else the conclusion with the
    /// run's duration when its start and end are known.</summary>
    private static string Detail(HostedCheckRun run)
    {
        if (!string.Equals(run.Status, "completed", StringComparison.Ordinal))
            return run.Status.Replace('_', ' ');
        string conclusion = (run.Conclusion ?? "completed").Replace('_', ' ');
        if (run.StartedAt is not { } start || run.CompletedAt is not { } end || end < start)
            return conclusion;
        long seconds = (long)(end - start).TotalSeconds;
        string duration = seconds >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}m {seconds % 60}s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
        return $"{conclusion} · {duration}";
    }
}
