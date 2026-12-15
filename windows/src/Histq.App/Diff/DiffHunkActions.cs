using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Histq.App.Diff;

/// <summary>
/// What a diff table's hunk header buttons and line menu can do with its lines (DiffLineTable.swift's actions(_:),
/// buttons(forHunk:) and menu(at:), 2226-2313 at fa39b0c): Stage and Discard for the unstaged side, Unstage for the
/// staged side, Revert for a commit's diff (not in Full file, whose one hunk has the whole file as context), nothing
/// for a read-only diff (a stash's, a compare's, an untracked file's, a merge's combined diff, a diff read with
/// whitespace ignored). A hunk's buttons read "Stage Hunk", or "Stage 2 Lines" while lines of that hunk are selected.
/// <para>
/// The labels are made when the selection changes, never in a draw, and the buttons' places are a pure function of the
/// row and the labels, so a draw, a hit test and UI Automation agree without a stored layout. The labels are drawn in
/// the hunk header's monospaced font: a label is its length in columns wide.
/// </para>
/// </summary>
internal sealed class DiffHunkActions
{
    /// <summary>A button's height (the hunk header is <see cref="DiffMetrics.HunkHeight"/> high, 36 epx at least).</summary>
    public const float ButtonHeight = 22;

    /// <summary>Room left and right of a button's label.</summary>
    public const float ButtonPadding = 9;

    public const float ButtonGap = 6;

    /// <summary>The buttons end this far from the viewport's right edge: clear of the scroll bar's zone.</summary>
    public const float TrailingMargin = (float)OverlayScrollBar.ZoneWidth + 6;

    private static readonly PatchBuilder.Action[] NoActions = [];
    private static readonly string[] NoLabels = [];

    private PatchBuilder.Action[] _actions = NoActions;

    /// <summary>The labels of a hunk with no selected line ("Stage Hunk").</summary>
    private string[] _hunkLabels = NoLabels;

    /// <summary>Per hunk: its labels while lines of it are selected; null for <see cref="_hunkLabels"/>.</summary>
    private string[]?[] _labels = [];

    /// <summary>Per hunk: its selected changed lines.</summary>
    private int[] _counts = [];

    /// <summary>The actions offered now, in the buttons' order.</summary>
    public IReadOnlyList<PatchBuilder.Action> Actions => _actions;

    /// <summary>The selected changed lines of <paramref name="hunk"/>.</summary>
    public int CountOf(int hunk) => hunk >= 0 && hunk < _counts.Length ? _counts[hunk] : 0;

    /// <summary>
    /// The actions of <paramref name="section"/> in <paramref name="mode"/> (DiffLineTable.swift's actions(_:)):
    /// <paramref name="readOnly"/> (read with whitespace ignored) has none, nor has a combined or binary diff; a commit's
    /// diff the user can revert (<paramref name="reverts"/>: a commit's, not a stash's or a compare's) has Revert outside
    /// Full file; otherwise the side's own.
    /// </summary>
    public static PatchBuilder.Action[] For(DiffSection? section, DiffMode mode, bool readOnly, bool reverts)
    {
        if (section is null || readOnly || section.IsBinary)
            return NoActions;
        FileDiff file = section.File(mode);
        if (file.IsCombined || file.IgnoresWhitespace)
            return NoActions;
        return section.Side switch
        {
            DiffSide.Unstaged => [PatchBuilder.Action.Stage, PatchBuilder.Action.Discard],
            DiffSide.Staged => [PatchBuilder.Action.Unstage],
            DiffSide.Commit when reverts && mode != DiffMode.Full => [PatchBuilder.Action.Revert],
            _ => NoActions,
        };
    }

    public static string Verb(PatchBuilder.Action action) => action switch
    {
        PatchBuilder.Action.Stage => "Stage",
        PatchBuilder.Action.Unstage => "Unstage",
        PatchBuilder.Action.Discard => "Discard",
        _ => "Revert",
    };

    /// <summary>"1 Line" or "2 Lines" (a button, a menu item); <paramref name="lower"/>: "1 line" (a title).</summary>
    public static string LineCount(int count, bool lower = false) =>
        count == 1
            ? lower ? "1 line" : "1 Line"
            : count.ToString(System.Globalization.CultureInfo.CurrentCulture) + (lower ? " lines" : " Lines");

    /// <summary>How many of <paramref name="lines"/> are added or removed lines of <paramref name="file"/> (the count a
    /// title or a confirmation names).</summary>
    public static int ChangedCount(FileDiff file, IEnumerable<DiffLineID> lines) => lines.Count(id =>
        id.Hunk >= 0 && id.Hunk < file.Hunks.Count && id.Line >= 0 && id.Line < file.Hunks[id.Hunk].Lines.Count
        && file.Hunks[id.Hunk].Lines[id.Line].IsChange);

    /// <summary>A new table, mode or diff: its actions, <paramref name="hunks"/> hunks, nothing selected.</summary>
    public void Reset(PatchBuilder.Action[] actions, int hunks)
    {
        _actions = actions;
        _hunkLabels = Labels(actions, 0);
        _labels = new string[]?[hunks];
        _counts = new int[hunks];
    }

    /// <summary>The selection changed: each hunk's selected changed lines (<paramref name="counts"/>, as long as the
    /// hunks); the labels of the hunks whose count changed are made again.</summary>
    public void SetCounts(int[] counts)
    {
        for (int hunk = 0; hunk < _counts.Length && hunk < counts.Length; hunk++)
        {
            if (counts[hunk] == _counts[hunk])
                continue;
            _counts[hunk] = counts[hunk];
            _labels[hunk] = counts[hunk] == 0 ? null : Labels(_actions, counts[hunk]);
        }
    }

    /// <summary>The labels of <paramref name="hunk"/>'s buttons, in <see cref="Actions"/>' order.</summary>
    public string[] LabelsOf(int hunk) =>
        hunk >= 0 && hunk < _labels.Length ? _labels[hunk] ?? _hunkLabels : _hunkLabels;

    /// <summary>The width the buttons of <paramref name="hunk"/> take at the row's right, margins included (0 for
    /// none), at <paramref name="charWidth"/> per column.</summary>
    public float TrailingWidth(int hunk, float charWidth)
    {
        string[] labels = LabelsOf(hunk);
        if (labels.Length == 0)
            return 0;
        float width = TrailingMargin;
        for (int i = 0; i < labels.Length; i++)
            width += ButtonWidth(labels[i], charWidth) + (i > 0 ? ButtonGap : 0);
        return width + ButtonGap;
    }

    /// <summary>Button <paramref name="index"/> of <paramref name="hunk"/>'s header row (<paramref name="top"/>,
    /// <paramref name="height"/>, the viewport <paramref name="width"/>): laid out from the right edge, the first action
    /// leftmost. Empty for none.</summary>
    public Rect ButtonRect(int hunk, int index, float width, float top, float height, float charWidth)
    {
        string[] labels = LabelsOf(hunk);
        if (index < 0 || index >= labels.Length)
            return Rect.Empty;
        float right = width - TrailingMargin;
        for (int i = labels.Length - 1; i > index; i--)
            right -= ButtonWidth(labels[i], charWidth) + ButtonGap;
        float w = ButtonWidth(labels[index], charWidth);
        float h = Math.Min(ButtonHeight, Math.Max(1, height - 6));
        return new Rect(right - w, top + (height - h) / 2, w, h);
    }

    /// <summary>The button of <paramref name="hunk"/>'s header row under (<paramref name="x"/>, <paramref name="y"/>);
    /// -1 for none.</summary>
    public int ButtonAt(int hunk, double x, double y, float width, float top, float height, float charWidth)
    {
        int count = LabelsOf(hunk).Length;
        for (int i = 0; i < count; i++)
        {
            Rect rect = ButtonRect(hunk, i, width, top, height, charWidth);
            if (x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// The line menu for <paramref name="lines"/> selected changed lines of <paramref name="file"/>
    /// (DiffLineTable.swift's menu(at:)): one item per action ("Stage 2 Lines", "Discard 2 Lines…", "Revert 1 Line…"),
    /// disabled while <paramref name="busy"/>; null when there is nothing to offer. A picked item calls
    /// <paramref name="apply"/> once the menu has closed.
    /// </summary>
    public MenuFlyout? Menu(FileDiff file, IReadOnlyCollection<DiffLineID> lines, bool busy,
        Action<PatchBuilder.Action, IReadOnlyCollection<DiffLineID>, FileDiff> apply)
    {
        if (_actions.Length == 0 || lines.Count == 0)
            return null;
        string what = LineCount(lines.Count);
        var menu = new MenuFlyout();
        var actions = new TabContextMenu.MenuActions(menu);
        foreach (PatchBuilder.Action action in _actions)
        {
            // Discard and Revert ask first: their titles end with an ellipsis, as on the Mac.
            bool asks = action is PatchBuilder.Action.Discard or PatchBuilder.Action.Revert;
            menu.Items.Add(actions.Item(Verb(action) + " " + what + (asks ? "…" : ""), () => apply(action, lines, file),
                enabled: !busy, destructive: action == PatchBuilder.Action.Discard));
        }

        return menu;
    }

    private static float ButtonWidth(string label, float charWidth) => label.Length * charWidth + 2 * ButtonPadding;

    private static string[] Labels(PatchBuilder.Action[] actions, int count)
    {
        if (actions.Length == 0)
            return NoLabels;
        string what = count == 0 ? "Hunk" : LineCount(count);
        return Array.ConvertAll(actions, action => Verb(action) + " " + what);
    }
}
