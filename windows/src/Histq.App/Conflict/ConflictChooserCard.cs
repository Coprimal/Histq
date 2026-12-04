// A conflict without a line merge, in the conflict editor's place of panes A, B and Output: a file deleted on one side
// (Keep File or Delete File), a binary file (Take A or Take B), or a file over the size limit (Take A, Take B or the
// external merge tool; deleted on one side: Keep File, Delete File or the merge tool). Ported from
// ConflictEditorView.swift at d4011a0 (512-643: ConflictChooserCard).
using Histq.App.Detail;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Conflict;

/// <summary>
/// The chooser card (ConflictChooserCard at d4011a0) of a loaded conflict whose content is not text
/// (<see cref="Show"/>): its title, why there is no line merge (labels sanitized), its buttons, and a caption line under
/// them with the running write's label or why a button is off. Each button calls the session's write at once (the
/// footer shows it running; a failure is its toast); a too large file's side is read when clicked. Only Delete File
/// deletes the file. UI thread.
/// </summary>
internal sealed partial class ConflictChooserCard : Grid
{
    private const string DeletedGlyph = "";
    private const string BinaryGlyph = "";
    private const string LargeGlyph = "";

    /// <summary>The most text elements of a side's label on a button.</summary>
    private const int LabelLength = 60;

    private readonly RepoTabSession _session;
    private readonly Grid _header;
    private readonly FontIcon _icon;
    private readonly TextBlock _title;
    private readonly TextBlock _text;
    private readonly StackPanel _buttons;
    private readonly TextBlock _caption;

    internal ConflictChooserCard(RepoTabSession session)
    {
        _session = session;

        var column = new StackPanel();
        _header = FilesCard.Header("", "", 3);
        _icon = (FontIcon)_header.Children[0];
        _title = (TextBlock)_header.Children[1];
        column.Children.Add(_header);
        var body = new StackPanel { Padding = new Thickness(12, 4, 12, 12), Spacing = 10 };
        _text = new TextBlock
        {
            FontSize = 13,
            Foreground = SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        body.Children.Add(_text);
        _buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        body.Children.Add(_buttons);
        _caption = new TextBlock
        {
            FontSize = SettingsRows.CaptionSize,
            Foreground = SettingsRows.Secondary,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_caption);
        column.Children.Add(body);
        // Fills panel 2 like the panes it stands in for.
        Children.Add(FilesCard.Card(column));
    }

    /// <summary>The choices of <paramref name="document"/> (its content is not text), with the session's running
    /// write's label and the buttons off while it runs. Called again on each <see cref="RepoTabSession.ConflictChanged"/>.
    /// UI thread.</summary>
    internal void Show(ConflictDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        string? busy = _session.ConflictBusy;
        ConflictLabels labels = document.Source.Labels;
        string a = DisplayText.Sanitize(labels.A, LabelLength);
        string b = DisplayText.Sanitize(labels.B, LabelLength);
        _buttons.Children.Clear();
        string? reason = null;
        switch (document.Source.Content)
        {
            case ConflictContent.ModifyDelete { A: var sideA, B: var sideB }:
                ShowTitle(DeletedGlyph, "Deleted on one side");
                _text.Text = ModifyDeleteText(sideA is not null, sideB is not null, a, b);
                byte[]? kept = sideA ?? sideB;
                Add("Keep File", prominent: true, enabled: kept is not null,
                    () => kept is null ? Task.FromResult(false) : _session.KeepConflictAsync(kept, "Keeping…"));
                Add("Delete File", prominent: false, enabled: true, () => _session.DeleteConflictFileAsync());
                if (kept is null)
                    reason = "Keep File is off: both sides deleted this file, so there is nothing to keep.";
                break;
            case ConflictContent.Binary { A: var binaryA, B: var binaryB }:
                ShowTitle(BinaryGlyph, "Binary file");
                _text.Text = "Histq cannot merge binary files line by line. Keep one side's version.";
                Add($"Take A ({a})", prominent: false, enabled: true, () => _session.KeepConflictAsync(binaryA, "Saving…"));
                Add($"Take B ({b})", prominent: false, enabled: true, () => _session.KeepConflictAsync(binaryB, "Saving…"));
                break;
            case ConflictContent.TooLarge { Size: var size, Stages: var stages }
                when !stages.Contains(2) || !stages.Contains(3):
            {
                bool hasA = stages.Contains(2);
                bool hasB = stages.Contains(3);
                ShowTitle(DeletedGlyph, "Deleted on one side");
                _text.Text = TooLargeText(size) + " " + ModifyDeleteText(hasA, hasB, a, b);
                Add("Keep File", prominent: true, enabled: hasA || hasB,
                    () => _session.KeepConflictStageAsync(hasA ? 2 : 3, "Keeping…"));
                Add("Delete File", prominent: false, enabled: true, () => _session.DeleteConflictFileAsync());
                AddMergeTool();
                if (!hasA && !hasB)
                    reason = "Keep File is off: both sides deleted this file, so there is nothing to keep.";
                break;
            }

            case ConflictContent.TooLarge { Size: var size }:
                ShowTitle(LargeGlyph, "Large file");
                _text.Text = TooLargeText(size) + " Keep one side's version, or merge it in the external merge tool.";
                Add($"Take A ({a})", prominent: false, enabled: true, () => _session.KeepConflictStageAsync(2, "Saving…"));
                Add($"Take B ({b})", prominent: false, enabled: true, () => _session.KeepConflictStageAsync(3, "Saving…"));
                AddMergeTool();
                break;
            default:
                _text.Text = "";
                break;
        }

        foreach (UIElement child in _buttons.Children)
        {
            if (child is Button button && busy is not null)
                button.IsEnabled = false;
        }

        string? caption = busy ?? reason;
        _caption.Text = caption ?? "";
        _caption.Visibility = caption is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>"Open in external merge tool", as in the editor's header.</summary>
    private void AddMergeTool()
    {
        Button tool = Add("Open in external merge tool", prominent: false, enabled: true,
            () => _session.OpenMergeToolAsync());
        ToolTipService.SetToolTip(tool, MergeToolHelp);
    }

    private Button Add(string title, bool prominent, bool enabled, Func<Task<bool>> action)
    {
        Button button = TextButton(title, prominent);
        button.IsEnabled = enabled;
        button.Click += (_, _) => _ = RunAsync(action, title);
        _buttons.Children.Add(button);
        return button;
    }

    private void ShowTitle(string glyph, string title)
    {
        _icon.Glyph = glyph;
        _title.Text = title;
        AutomationProperties.SetName(this, title);
    }

    /// <summary>The merge tool button's tooltip (the Mac's help).</summary>
    internal const string MergeToolHelp =
        "Runs git mergetool on this file (the tool set in Settings, else git's merge.tool)";

    /// <summary>Runs a button's write; it reports its own failure (a toast), an unexpected one is logged. Never
    /// throws.</summary>
    internal static async Task RunAsync(Func<Task<bool>> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception error)
        {
            CrashLog.Recovered($"Conflict editor {what} (not done)", error);
        }
    }

    /// <summary>A text button of the editor (the banner's look): the accent fill when <paramref name="prominent"/>.</summary>
    internal static Button TextButton(string title, bool prominent)
    {
        var button = new Button
        {
            Content = title,
            FontSize = 13,
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (prominent)
        {
            button.Background = PaletteResources.Brush("BrandAccentBrush");
            button.Foreground = new SolidColorBrush(PaletteResources.Color("OnAccentColor"));
        }

        AutomationProperties.SetName(button, title);
        return button;
    }

    /// <summary>Why a file over the size limit has no line merge.</summary>
    private static string TooLargeText(long size) =>
        "This file is too large to merge here (" + FileListView.FormatSize(size) + ", over the "
        + FileListView.FormatLimit(RepoTabSession.FileSizeLimit) + " limit).";

    /// <summary>Which side changed the file and which deleted it ("main changed this file; feature deleted it. …"), the
    /// labels already sanitized.</summary>
    private static string ModifyDeleteText(bool hasA, bool hasB, string a, string b) => (hasA, hasB) switch
    {
        (true, false) => $"{a} changed this file; {b} deleted it. Keep it with {a}'s changes, or delete it.",
        (false, true) => $"{a} deleted this file; {b} changed it. Keep it with {b}'s changes, or delete it.",
        _ => "Both sides deleted or renamed this file.",
    };
}
