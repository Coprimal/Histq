// The command palette's Settings rows (ported from PaletteSettings.swift at d4ecc67): every app-wide switch of the
// Settings pages as one row that flips it, and every choice of 4 options or fewer as one row per option, the stored one
// marked "(current)". The palette closes after a row runs and reads the rows again on its next open, so the titles and
// marks never go stale.
//
// Windows:
// - The rows are the AI chat's settings catalog's (AISettingsCatalog), which holds each row's allowed values and its
//   write through the same path as the Settings pages: the WindowManager setters where one exists (avatars, row height,
//   lane colors, fading, graph columns), AISetup for Show AI features, else WindowManager.SetPreference. A row writes
//   through AISettingsCatalog.Apply, which checks the value against the row's allowed set again.
// - Only the catalog's changeable switches and choices of at most 4 options become rows (checked here, not assumed):
//   a locked row (the git executable, the merge tool, the terminal shell, the chat's repository reading, ...) never
//   does. The Mac's Sidebar section switches have no Windows row yet (the Appearance page has none).
// - The current values are the catalog's snapshot (read off the UI thread at startup and after each write): nothing is
//   read from the preferences here. A row whose value is not read yet is left out.
// - The tab position and the layout presets are the app rows' (PaletteCommands), as on the Mac.
using Histq.App.AI.Chat;
using Histq.App.Settings;
using Histq.Core;

namespace Histq.App.Palette;

internal static class PaletteSettings
{
    /// <summary>One row: its title, detail ("Settings › Appearance › Commit list", "(current)" added) and the value it
    /// writes to its catalog row.</summary>
    internal sealed record Row(string Title, string Detail, string Glyph, string Id, string Value);

    /// <summary>A catalog row, the name its palette rows use, and whether a switch reads "Show / Hide" (else "Turn On /
    /// Off"), in the Mac's order (General, Appearance, AI, Terminal).</summary>
    private static readonly (string Id, string Name, bool Show)[] Specs =
    [
        ("pull", "Pull", false),
        ("uncommitted_changes", "Uncommitted Changes", false),
        ("prune_on_fetch", "Prune on Fetch", false),
        ("update_submodules_automatically", "Update Submodules Automatically", false),
        ("operation_toasts", "Operation Toasts", false),
        ("card_borders", "Card Borders", true),
        ("commit_avatars", "Commit Avatars", false),
        ("row_height", "Row Height", false),
        ("text_size", "Text Size", false),
        ("commit_order", "Commit Order", false),
        ("lane_colors", "Lane Colors", false),
        ("fade_other_worktrees", "Fade Other Worktrees", false),
        ("commit_message_column", "Commit Message Column", true),
        ("author_column", "Author Column", true),
        ("time_column", "Time Column", true),
        ("file_list_layout", "File List Layout", false),
        ("file_sizes", "File Sizes", true),
        ("commit_box", "Commit Box", false),
        ("staged_card", "Staged Card", false),
        ("diff_default_view", "Diff Default View", false),
        ("ignore_whitespace", "Ignore Whitespace", false),
        ("wrap_long_lines", "Wrap Long Lines", false),
        ("show_ai_features", "AI Features", true),
        ("summary_only", "Summary-Only Commit Messages", false),
        ("read_repository", "Repository Reading in Chat", false),
        ("catch_up_warning", "Catch Up Warning", false),
        ("terminal_cursor", "Terminal Cursor", false),
        ("terminal_scrollback", "Terminal Scrollback", false),
        ("terminal_bold_text", "Terminal Bold Text", false),
        ("open_terminal_with_each_new_tab", "Open Terminal with Each New Tab", false),
    ];

    /// <summary>The most options a choice may have to become rows.</summary>
    private const int MaxOptions = 4;

    /// <summary>The rows now, from the catalog's snapshot (no preference read). Any thread.</summary>
    internal static List<Row> Rows()
    {
        var rows = new List<Row>();
        foreach ((string id, string name, bool show) in Specs)
        {
            if (AISettingsCatalog.RowOf(id) is not { Write: not null } row || AISettingsCatalog.CurrentLabel(id) is not { } current)
                continue;
            AISettingsCatalog.Location location = row.Location;
            SettingsPane? pane = SettingsPanes.Find(location.PaneId);
            string detail = string.Join(" › ",
                new[] { "Settings", pane?.Title ?? location.PaneId, location.Group }.OfType<string>());
            string glyph = pane?.Glyph ?? "";
            switch (row.Descriptor.Kind)
            {
                case AISettingDescriptor.SettingKind.Toggle:
                    bool on = string.Equals(current, row.Label("on"), StringComparison.Ordinal);
                    string verb = show ? (on ? "Hide" : "Show") : (on ? "Turn Off" : "Turn On");
                    rows.Add(new Row($"{verb} {name}", detail, glyph, id, on ? "off" : "on"));
                    break;
                case AISettingDescriptor.SettingKind.Choice { Options.Count: <= MaxOptions } choice:
                    foreach (AISettingOption option in choice.Options)
                    {
                        bool isCurrent = string.Equals(row.Label(option.Value), current, StringComparison.Ordinal);
                        rows.Add(new Row($"{name}: {option.Label}", isCurrent ? detail + " (current)" : detail, glyph, id,
                            option.Value));
                    }

                    break;
            }
        }

        return rows;
    }

    /// <summary>Writes <paramref name="row"/>'s value through the catalog (its allowed values checked again, the
    /// setter of its Settings page). UI thread.</summary>
    internal static void Apply(Row row) => AISettingsCatalog.Apply(row.Id, row.Value);
}
